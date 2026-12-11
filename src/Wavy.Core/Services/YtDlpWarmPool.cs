using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Wavy.Core.Services;

/// <summary>
/// Keeps yt-dlp processes started ahead of time, waiting for a URL on standard input.
/// yt-dlp.exe unpacks itself on every launch, which costs about two seconds; a waiting
/// process has already paid that, so a lookup only spends the time on the network.
/// </summary>
internal sealed class YtDlpWarmPool
{
    private const int Spares = 3;
    private static readonly TimeSpan MaxSpareAge = TimeSpan.FromMinutes(20);

    private readonly ConcurrentQueue<Spare> _spares = new();
    private readonly object _gate = new();
    private int _starting;

    private sealed record Spare(Process Process, string Key, DateTime Started, StringBuilder Output, TaskCompletionSource Exited);

    public void Fill(string exe, IReadOnlyList<string> args, TimeSpan delay = default)
    {
        var key = Key(exe, args);
        lock (_gate)
        {
            var have = _spares.Count(s => s.Key == key && !s.Process.HasExited) + _starting;
            for (var i = have; i < Spares; i++)
            {
                _starting++;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (delay > TimeSpan.Zero)
                            await Task.Delay(delay).ConfigureAwait(false);
                        if (Start(exe, args, key, ProcessPriorityClass.Normal) is { } spare)
                            _spares.Enqueue(spare);
                    }
                    finally
                    {
                        lock (_gate) _starting--;
                    }
                });
            }
        }
    }

    public async Task<(bool Success, string StdOut)> ResolveAsync(string exe, IReadOnlyList<string> args, string url, CancellationToken ct, bool keepOne = false)
    {
        var key = Key(exe, args);
        // Background prefetching runs its own low-priority yt-dlp and leaves the ready ones for
        // clicks; a replacement for a used one starts a moment later so it does not compete.
        var spare = (keepOne ? Start(exe, args, key, ProcessPriorityClass.BelowNormal) : Take(key) ?? Start(exe, args, key, ProcessPriorityClass.Normal))
                    ?? throw new InvalidOperationException("yt-dlp could not be started.");
        if (!keepOne)
            Fill(exe, args, TimeSpan.FromSeconds(1.5));

        try
        {
            await spare.Process.StandardInput.WriteLineAsync(url.AsMemory(), ct).ConfigureAwait(false);
            spare.Process.StandardInput.Close();
            await spare.Exited.Task.WaitAsync(TimeSpan.FromSeconds(40), ct).ConfigureAwait(false);
            spare.Process.WaitForExit();
            lock (spare.Output)
                return (spare.Process.ExitCode == 0, spare.Output.ToString());
        }
        catch
        {
            try { spare.Process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        finally
        {
            spare.Process.Dispose();
        }
    }

    private int Ready(string key) => _spares.Count(s => s.Key == key && !s.Process.HasExited);

    private Spare? Take(string key)
    {
        var skipped = new List<Spare>();
        Spare? found = null;
        while (_spares.TryDequeue(out var spare))
        {
            if (spare.Process.HasExited || DateTime.UtcNow - spare.Started > MaxSpareAge)
            {
                Discard(spare);
                continue;
            }
            if (spare.Key == key)
            {
                found = spare;
                break;
            }
            skipped.Add(spare);
        }

        foreach (var other in skipped)
            _spares.Enqueue(other);
        return found;
    }

    private static void Discard(Spare spare)
    {
        try { spare.Process.StandardInput.Close(); } catch { }
        try { if (!spare.Process.HasExited) spare.Process.Kill(); } catch { }
        try { spare.Process.Dispose(); } catch { }
    }

    private static Spare? Start(string exe, IReadOnlyList<string> args, string key, ProcessPriorityClass priority)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        psi.ArgumentList.Add("--batch-file");
        psi.ArgumentList.Add("-");

        var output = new StringBuilder();
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, _) => { };
        process.Exited += (_, _) => exited.TrySetResult();
        try
        {
            if (!process.Start())
                return null;
            // yt-dlp.exe relaunches itself as a child, which inherits this priority.
            try { process.PriorityClass = priority; } catch { }
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            if (process.HasExited)
                exited.TrySetResult();
            return new Spare(process, key, DateTime.UtcNow, output, exited);
        }
        catch
        {
            process.Dispose();
            return null;
        }
    }

    private static string Key(string exe, IReadOnlyList<string> args) => exe + "\0" + string.Join("\0", args);
}
