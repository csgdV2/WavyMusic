using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace Wavy.Core.Services;

/// <summary>
/// A seekable read-only stream over an HTTP file that is downloaded in parallel ranged chunks
/// into memory. Reads return as soon as the bytes they need have arrived, so a decoder can start
/// playing while the rest of the file is still downloading. Chunks the reader is waiting on are
/// fetched first, which keeps seeking responsive.
/// </summary>
public sealed class ProgressiveHttpStream : Stream
{
    private const int ChunkSize = 256 * 1024;
    private const int Workers = 4;
    private const int MaxAttempts = 3;
    private const long MaxBytes = 256L * 1024 * 1024;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);

    private static readonly HttpClient Http = new(Ipv4Http.CreateHandler()) { Timeout = TimeSpan.FromSeconds(30) };

    private readonly string _url;
    private readonly byte[] _data;
    private readonly int _headerLength;
    private readonly bool[] _have;
    private readonly bool[] _claimed;
    private readonly int[] _failures;
    private readonly object _lock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource<byte[]> _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private long _position;
    private int _wanted = -1;
    private int _remaining;
    private Exception? _failure;
    private bool _disposed;

    private ProgressiveHttpStream(string url, long length, byte[] header)
    {
        _url = url;
        _data = new byte[length];
        _headerLength = (int)Math.Min(header.Length, length);
        Buffer.BlockCopy(header, 0, _data, 0, _headerLength);

        var chunks = (int)((length + ChunkSize - 1) / ChunkSize);
        _have = new bool[chunks];
        _claimed = new bool[chunks];
        _failures = new int[chunks];
        _remaining = chunks;

        // Chunks fully covered by the header we already have need no download.
        for (var i = 0; i < chunks; i++)
        {
            if (ChunkEnd(i) <= _headerLength)
            {
                _have[i] = true;
                _remaining--;
            }
        }

        if (_remaining == 0)
            _completed.TrySetResult(_data);
    }

    /// <summary>Completes with the whole file once every byte has been downloaded.</summary>
    public Task<byte[]> Completion => _completed.Task;

    public static async Task<ProgressiveHttpStream> OpenAsync(string url, byte[]? header, long? totalBytes, CancellationToken ct = default)
    {
        if (header is not { Length: > 0 } || totalBytes is not > 0)
            (header, totalBytes) = await ProbeAsync(url, ct).ConfigureAwait(false);

        if (totalBytes is not > 0 || totalBytes > MaxBytes)
            throw new IOException("The audio stream did not report a usable length.");

        var stream = new ProgressiveHttpStream(url, totalBytes.Value, header);
        for (var i = 0; i < Workers; i++)
            _ = Task.Run(stream.WorkerAsync);
        return stream;
    }

    private static async Task<(byte[] Header, long? Total)> ProbeAsync(string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(0, YouTubeStreamClient.HeaderBytes - 1);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.PartialContent)
            throw new IOException($"The audio server answered {(int)response.StatusCode}.");
        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return (bytes, response.Content.Headers.ContentRange?.Length);
    }

    private long ChunkStart(int chunk) => (long)chunk * ChunkSize;
    private long ChunkEnd(int chunk) => Math.Min(_data.LongLength, ChunkStart(chunk) + ChunkSize);

    private async Task WorkerAsync()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            int chunk;
            lock (_lock)
            {
                chunk = NextChunk();
                if (chunk < 0)
                    return;
                _claimed[chunk] = true;
            }

            var ok = false;
            try
            {
                ok = await DownloadChunkAsync(chunk, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch
            {
            }

            lock (_lock)
            {
                _claimed[chunk] = false;
                if (ok)
                {
                    _have[chunk] = true;
                    if (--_remaining == 0)
                        _completed.TrySetResult(_data);
                }
                else if (++_failures[chunk] >= MaxAttempts)
                {
                    _failure ??= new IOException("The audio stream stopped downloading.");
                    _completed.TrySetException(_failure);
                    _cts.Cancel();
                }
                Monitor.PulseAll(_lock);
            }
        }
    }

    // Called under _lock. The chunk a reader is blocked on comes first, then chunks from the
    // current read position onward, then anything left before it.
    private int NextChunk()
    {
        if (_failure is not null)
            return -1;

        if (_wanted >= 0 && !_have[_wanted] && !_claimed[_wanted])
            return _wanted;

        var start = (int)Math.Min(_have.Length - 1, _position / ChunkSize);
        for (var i = 0; i < _have.Length; i++)
        {
            var chunk = (start + i) % _have.Length;
            if (!_have[chunk] && !_claimed[chunk])
                return chunk;
        }

        return -1;
    }

    private async Task<bool> DownloadChunkAsync(int chunk, CancellationToken token)
    {
        var start = ChunkStart(chunk);
        var end = ChunkEnd(chunk);

        using var request = new HttpRequestMessage(HttpMethod.Get, _url);
        request.Headers.Range = new RangeHeaderValue(start, end - 1);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.PartialContent)
            return false;

        await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var offset = start;
        while (offset < end)
        {
            var read = await body.ReadAsync(_data.AsMemory((int)offset, (int)(end - offset)), token).ConfigureAwait(false);
            if (read <= 0)
                return false;
            offset += read;
        }

        return true;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var total = 0;
        while (count > 0)
        {
            int got;
            lock (_lock)
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(ProgressiveHttpStream));
                if (_position >= _data.LongLength)
                    break;

                got = AvailableAt(_position, count);
                if (got == 0)
                {
                    WaitFor((int)(_position / ChunkSize));
                    continue;
                }

                Buffer.BlockCopy(_data, (int)_position, buffer, offset, got);
                _position += got;
            }

            total += got;
            offset += got;
            count -= got;
        }

        return total;
    }

    // Called under _lock: how many bytes from position can be copied right now.
    private int AvailableAt(long position, int count)
    {
        if (position < _headerLength)
            return (int)Math.Min(count, _headerLength - position);

        var chunk = (int)(position / ChunkSize);
        if (!_have[chunk])
            return 0;
        return (int)Math.Min(count, ChunkEnd(chunk) - position);
    }

    // Called under _lock: blocks until the chunk arrives, the download fails or the stream closes.
    private void WaitFor(int chunk)
    {
        var deadline = DateTime.UtcNow + ReadTimeout;
        _wanted = chunk;
        try
        {
            while (!_have[chunk])
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(ProgressiveHttpStream));
                if (_failure is not null)
                    throw new IOException(_failure.Message, _failure);
                if (DateTime.UtcNow > deadline)
                    throw new IOException("The audio stream timed out.");
                Monitor.Wait(_lock, 250);
            }
        }
        finally
        {
            if (_wanted == chunk)
                _wanted = -1;
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        lock (_lock)
        {
            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _data.LongLength + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            _position = Math.Clamp(target, 0, _data.LongLength);
            return _position;
        }
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _data.LongLength;

    public override long Position
    {
        get { lock (_lock) return _position; }
        set => Seek(value, SeekOrigin.Begin);
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_lock)
            {
                if (_disposed)
                    return;
                _disposed = true;
                Monitor.PulseAll(_lock);
            }
            // Downloads keep going only while someone still waits for the complete file to cache it.
            if (_completed.Task.IsCompleted)
                _cts.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>Stops downloading. Readers that are waiting fail straight away.</summary>
    public void Abort()
    {
        lock (_lock)
        {
            _failure ??= new OperationCanceledException("The audio stream was closed.");
            _completed.TrySetCanceled();
            Monitor.PulseAll(_lock);
        }
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
    }
}
