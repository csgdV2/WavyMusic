using System.Collections.Concurrent;
using NAudio.Wave;
using NAudio.Dsp;
using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Media.Core;
using Windows.Media.MediaProperties;

namespace Wavy.Services;

// Plays audio through Wavy's own processing: the ten-band equalizer and loudness normalization.
// Both are applied live, so moving an EQ slider or toggling normalization changes the song that is
// already playing. Loudness is measured in the background and never delays the start of a song.
public sealed class LoudnessNormalizationService
{
    private readonly SettingsService _settings;
    private readonly CacheService? _cache;
    public LoudnessNormalizationService(SettingsService settings, CacheService? cache = null)
    {
        _settings = settings;
        _cache = cache;
    }
    public bool IsEnabled => _settings.AudioNormalization || _settings.EqualizerBands.Any(x => Math.Abs(x) > 0.01);
    public const double TargetLufs = -16.0;

    // YouTube's loudness figures are relative to this level.
    private const double YouTubeReferenceLufs = -14.0;

    private static readonly ConcurrentDictionary<string, LoudnessResult> Measurements = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Plays a local file. Starts straight away, using a saved measurement when there is one.</summary>
    public async Task<MediaSource> CreateSourceAsync(string sourcePath, CancellationToken ct = default, double? youTubeLoudnessDb = null)
    {
        var audio = await OpenAudioAsync(sourcePath, waitForAnalysis: false, ct).ConfigureAwait(false);
        if (youTubeLoudnessDb is { } db)
            audio.SetEstimate(YouTubeReferenceLufs + db);
        try { return CreatePlaybackSource(audio); }
        catch { audio.Dispose(); throw; }
    }

    internal Task<PlaybackAudio> OpenAudioAsync(string sourcePath, CancellationToken ct = default) =>
        OpenAudioAsync(sourcePath, waitForAnalysis: true, ct);

    internal async Task<PlaybackAudio> OpenAudioAsync(string sourcePath, bool waitForAnalysis, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        LoudnessResult? loudness = TryGetSavedLoudness(sourcePath);

        if (loudness is null && waitForAnalysis && _settings.AudioNormalization)
            loudness = await MeasureCachedAsync(sourcePath, ct).ConfigureAwait(false);
        else if (loudness is null && _settings.AudioNormalization)
        {
            // Measure before the first sample plays so the level never jumps mid-song.
            try { loudness = await MeasureCachedAsync(sourcePath, ct, quick: true).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        ct.ThrowIfCancellationRequested();
        var audio = new PlaybackAudio(
            new MediaFoundationReader(sourcePath, new MediaFoundationReader.MediaFoundationReaderSettings { RequestFloatOutput = true }),
            null, this, null);
        if (loudness is { } known)
            audio.SetLoudness(known, immediate: true);
        else
            _ = Task.Run(async () =>
            {
                try { audio.SetLoudness(await MeasureCachedAsync(sourcePath, CancellationToken.None, quick: true).ConfigureAwait(false)); }
                catch { }
            });
        return audio;
    }

    private static string Signature(string path)
    {
        var file = new FileInfo(path);
        return "v2:" + path + ":" + file.LastWriteTimeUtc.Ticks + ":" + file.Length;
    }

    private LoudnessResult? TryGetSavedLoudness(string path)
    {
        try
        {
            var signature = Signature(path);
            if (Measurements.TryGetValue(signature, out var known))
                return known;
            if (_cache?.GetAudioAnalysis(path, signature) is { } saved)
            {
                var result = new LoudnessResult(saved.IntegratedLufs, saved.Peak);
                Measurements[signature] = result;
                return result;
            }
        }
        catch
        {
        }
        return null;
    }

    private async Task<LoudnessResult> MeasureCachedAsync(string path, CancellationToken ct, bool quick = false)
    {
        if (TryGetSavedLoudness(path) is { } known)
            return known;

        var signature = Signature(path);
        var loudness = await Task.Run(() => Measure(path, ct, quick), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        _cache?.SaveAudioAnalysis(path, signature, loudness.IntegratedLufs, loudness.Peak);
        Measurements[signature] = loudness;
        return loudness;
    }

    internal sealed class PlaybackAudio : ISampleProvider, IDisposable
    {
        private const float LimiterThreshold = 0.95f;

        private readonly MediaFoundationReader _reader;
        private readonly ISampleProvider _source;
        private readonly IDisposable? _owner;
        private readonly LoudnessNormalizationService _service;
        private readonly LiveEqualizer _equalizer;
        private readonly TimeSpan _duration;
        private readonly float _rampStep;
        private long _framePosition;
        private float _gain = float.NaN;
        private LoudnessResult? _loudness;
        private double? _estimateLufs;
        private int _disposed;

        public WaveFormat WaveFormat => _source.WaveFormat;
        public TimeSpan Duration => _duration;
        public TimeSpan Position => TimeSpan.FromSeconds((double)Interlocked.Read(ref _framePosition) / WaveFormat.SampleRate);
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public PlaybackAudio(MediaFoundationReader reader, IDisposable? owner, LoudnessNormalizationService service, TimeSpan? fallbackDuration)
        {
            _reader = reader;
            _owner = owner;
            _service = service;
            _source = reader.ToSampleProvider();
            _equalizer = new LiveEqualizer(_source.WaveFormat.SampleRate, _source.WaveFormat.Channels, service._settings.EqualizerBands);
            _duration = reader.TotalTime > TimeSpan.Zero ? reader.TotalTime : fallbackDuration ?? TimeSpan.Zero;
            // Gain changes glide (time constant ~150 ms) instead of jumping.
            _rampStep = 1f / (0.15f * _source.WaveFormat.SampleRate);
        }

        public void SetEstimate(double integratedLufs)
        {
            if (_loudness is null)
                _estimateLufs = integratedLufs;
        }

        public void SetLoudness(LoudnessResult loudness, bool immediate = false)
        {
            _loudness = loudness;
            if (immediate)
                _gain = TargetGain();
        }

        private float TargetGain()
        {
            if (!_service._settings.AudioNormalization)
                return 1f;

            if (_loudness is { } measured)
            {
                var desired = Math.Clamp(TargetLufs - measured.IntegratedLufs, -24.0, 18.0);
                var peakRoom = measured.Peak > 0 ? -2.0 - 20 * Math.Log10(measured.Peak) : 0;
                return (float)Math.Pow(10, Math.Min(desired, peakRoom) / 20.0);
            }

            // Before the measurement is ready only turn loud songs down, never boost.
            if (_estimateLufs is { } estimate)
                return (float)Math.Pow(10, Math.Clamp(TargetLufs - estimate, -24.0, 0) / 20.0);

            return 1f;
        }

        public void Seek(TimeSpan position)
        {
            _reader.CurrentTime = position;
            _equalizer.Reset();
            Interlocked.Exchange(ref _framePosition, _reader.Position / _reader.WaveFormat.BlockAlign);
        }

        public int Read(float[] buffer, int offset, int count)
        {
            var read = _source.Read(buffer, offset, count);
            if (read <= 0)
                return read;

            _equalizer.Update(_service._settings.EqualizerBands);
            _equalizer.Process(buffer, offset, read);

            var target = TargetGain();
            if (float.IsNaN(_gain))
                _gain = target;

            var channels = WaveFormat.Channels;
            var gain = _gain;
            for (var i = offset; i < offset + read; i++)
            {
                if ((i - offset) % channels == 0 && gain != target)
                {
                    // Move a small fraction of the remaining distance every frame.
                    var delta = target - gain;
                    gain = Math.Abs(delta) < 1e-5f ? target : gain + delta * _rampStep;
                }

                var value = buffer[i] * gain;
                var magnitude = Math.Abs(value);
                if (magnitude > LimiterThreshold)
                {
                    // Soft limiter: EQ boosts can push peaks past full scale, so round them off
                    // smoothly instead of letting them clip.
                    var over = (magnitude - LimiterThreshold) / (1f - LimiterThreshold);
                    value = Math.Sign(value) * (LimiterThreshold + (1f - LimiterThreshold) * MathF.Tanh(over));
                }
                buffer[i] = value;
            }
            _gain = gain;

            Interlocked.Add(ref _framePosition, read / channels);
            return read;
        }

        /// <summary>Unblocks a read that is waiting for network data so the source can close.</summary>
        public void Abort()
        {
            if (_owner is Wavy.Core.Services.ProgressiveHttpStream progressive)
                progressive.Abort();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            try { _reader.Dispose(); } catch { }
            try { _owner?.Dispose(); } catch { }
        }
    }

    private static MediaSource CreatePlaybackSource(PlaybackAudio audio)
    {
        var rate = audio.WaveFormat.SampleRate;
        var channels = audio.WaveFormat.Channels;
        var properties = AudioEncodingProperties.CreatePcm((uint)rate, (uint)channels, 32);
        properties.Subtype = MediaEncodingSubtypes.Float;
        var stream = new MediaStreamSource(new AudioStreamDescriptor(properties))
        {
            CanSeek = true,
            Duration = audio.Duration,
            BufferTime = TimeSpan.FromMilliseconds(250),
        };
        var gate = new object();
        var closed = false;
        var buffer = new float[Math.Max(1, rate / 50) * channels];
        stream.Starting += (_, args) =>
        {
            var request = args.Request;
            var deferral = request.GetDeferral();
            Task.Run(() =>
            {
                try
                {
                    lock (gate)
                    {
                        if (closed) return;
                        if (request.StartPosition is { } position) audio.Seek(position);
                        request.SetActualStartPosition(audio.Position);
                    }
                }
                catch { try { stream.NotifyError(MediaStreamSourceErrorStatus.Other); } catch { } }
                finally { deferral.Complete(); }
            });
        };
        stream.SampleRequested += (_, args) =>
        {
            // Reading may wait for audio that is still downloading, so it runs off the media thread.
            var request = args.Request;
            var deferral = request.GetDeferral();
            Task.Run(() =>
            {
                try
                {
                    lock (gate)
                    {
                        if (closed) return;
                        var start = audio.Position;
                        var read = audio.Read(buffer, 0, buffer.Length);
                        if (read == 0) return;
                        var bytes = new byte[read * sizeof(float)];
                        Buffer.BlockCopy(buffer, 0, bytes, 0, bytes.Length);
                        var sample = MediaStreamSample.CreateFromBuffer(bytes.AsBuffer(), start);
                        sample.Duration = audio.Position - start;
                        request.Sample = sample;
                    }
                }
                catch { try { stream.NotifyError(MediaStreamSourceErrorStatus.Other); } catch { } }
                finally { deferral.Complete(); }
            });
        };
        stream.Closed += (_, _) =>
        {
            audio.Abort();
            lock (gate)
            {
                if (closed) return;
                closed = true;
                audio.Dispose();
            }
        };
        return MediaSource.CreateFromMediaStreamSource(stream);
    }

    private static LoudnessResult Measure(string path, CancellationToken ct, bool quick = false)
    {
        using var reader = new MediaFoundationReader(path, new MediaFoundationReader.MediaFoundationReaderSettings { RequestFloatOutput = true });
        var samples = reader.ToSampleProvider();
        var channels = samples.WaveFormat.Channels;
        var rate = samples.WaveFormat.SampleRate;
        var blockSamples = Math.Max(1, (int)(rate * 0.4));
        var hopSamples = Math.Max(1, (int)(rate * 0.1));
        var frame = new float[Math.Max(1, channels) * hopSamples];
        var filters = Enumerable.Range(0, channels).Select(_ => new KWeightingFilter(rate)).ToArray();
        var blockEnergy = new List<double>();
        var ring = new double[blockSamples];
        var ringIndex = 0;
        var windowFrames = 0;
        var hopFrames = 0;
        var rollingEnergy = 0.0;
        var peak = 0.0;

        // Quick mode listens to eight 4-second slices spread over the song (~0.15 s of work)
        // instead of decoding all of it, so leveling is right from the first second.
        var total = reader.TotalTime;
        var segments = quick && total > TimeSpan.FromSeconds(48)
            ? Enumerable.Range(0, 8).Select(i => (Start: TimeSpan.FromTicks((long)(total.Ticks * (0.06 + 0.11 * i))), Frames: (long)rate * 4)).ToList()
            : new List<(TimeSpan Start, long Frames)> { (TimeSpan.Zero, long.MaxValue) };

        foreach (var segment in segments)
        {
        if (segment.Start > TimeSpan.Zero)
        {
            reader.CurrentTime = segment.Start;
            filters = Enumerable.Range(0, channels).Select(_ => new KWeightingFilter(rate)).ToArray();
            Array.Clear(ring);
            ringIndex = 0; windowFrames = 0; hopFrames = 0; rollingEnergy = 0;
        }
        var framesLeft = segment.Frames;
        while (framesLeft > 0)
        {
            ct.ThrowIfCancellationRequested();
            var want = framesLeft >= frame.Length ? frame.Length : (int)Math.Min(frame.Length, framesLeft * channels);
            var read = samples.Read(frame, 0, want);
            if (read == 0) break;
            framesLeft -= read / channels;
            for (var i = 0; i + channels <= read; i += channels)
            {
                var frameEnergy = 0.0;
                for (var ch = 0; ch < channels; ch++)
                {
                    peak = Math.Max(peak, Math.Abs(frame[i + ch]));
                    var value = filters[ch].Process(frame[i + ch]);
                    frameEnergy += value * value;
                }
                if (windowFrames == blockSamples)
                {
                    rollingEnergy -= ring[ringIndex];
                    windowFrames--;
                }
                ring[ringIndex] = frameEnergy;
                rollingEnergy += frameEnergy;
                ringIndex = (ringIndex + 1) % blockSamples;
                windowFrames++;
                hopFrames++;

                if (windowFrames == blockSamples && hopFrames >= hopSamples)
                {
                    if (rollingEnergy > 0) blockEnergy.Add(rollingEnergy / blockSamples);
                    hopFrames = 0;
                }
            }
        }
        }

        if (blockEnergy.Count == 0)
            throw new InvalidDataException("The track has no measurable audio samples.");

        var absoluteGate = Math.Pow(10, (-70.0 + 0.691) / 10.0);
        var absolute = blockEnergy.Where(e => e >= absoluteGate).ToArray();
        if (absolute.Length == 0) absolute = blockEnergy.ToArray();
        var ungatedLufs = -0.691 + 10 * Math.Log10(absolute.Average());
        var relativeGate = Math.Pow(10, (ungatedLufs - 10 + 0.691) / 10.0);
        var gated = absolute.Where(e => e >= relativeGate).ToArray();
        if (gated.Length == 0) gated = absolute;
        var energySum = gated.Average();
        return new LoudnessResult(-0.691 + 10 * Math.Log10(energySum), peak);
    }

    internal readonly record struct LoudnessResult(double IntegratedLufs, double Peak);

    private sealed class KWeightingFilter
    {
        private readonly Biquad _shelf;
        private readonly Biquad _highPass;

        public KWeightingFilter(int sampleRate)
        {
            _shelf = Biquad.HighShelf(sampleRate, 1681.974, 4.0, 0.707);
            _highPass = Biquad.HighPass(sampleRate, 38.135, 0.5003);
        }

        public double Process(double value) => _highPass.Process(_shelf.Process(value));
    }

    private sealed class Biquad
    {
        private readonly double b0, b1, b2, a1, a2;
        private double x1, x2, y1, y2;
        private Biquad(double b0, double b1, double b2, double a0, double a1, double a2)
        {
            this.b0 = b0 / a0; this.b1 = b1 / a0; this.b2 = b2 / a0;
            this.a1 = a1 / a0; this.a2 = a2 / a0;
        }
        public double Process(double x)
        {
            var y = b0 * x + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2;
            x2 = x1; x1 = x; y2 = y1; y1 = y;
            return y;
        }
        public static Biquad HighPass(int sr, double frequency, double q)
        {
            var w = 2 * Math.PI * frequency / sr; var c = Math.Cos(w); var a = Math.Sin(w) / (2 * q);
            return new Biquad((1+c)/2, -(1+c), (1+c)/2, 1+a, -2*c, 1-a);
        }
        public static Biquad HighShelf(int sr, double frequency, double gainDb, double slope)
        {
            var a = Math.Pow(10, gainDb / 40); var w = 2 * Math.PI * frequency / sr;
            var c = Math.Cos(w); var s = Math.Sin(w);
            var alpha = s / 2 * Math.Sqrt((a + 1 / a) * (1 / slope - 1) + 2);
            var beta = 2 * Math.Sqrt(a) * alpha;
            var b0 = a * ((a + 1) + (a - 1) * c + beta);
            var b1 = -2 * a * ((a - 1) + (a + 1) * c);
            var b2 = a * ((a + 1) + (a - 1) * c - beta);
            var a0 = (a + 1) - (a - 1) * c + beta;
            var a1 = 2 * ((a - 1) - (a + 1) * c);
            var a2 = (a + 1) - (a - 1) * c - beta;
            return new Biquad(b0, b1, b2, a0, a1, a2);
        }
    }

    // Ten peaking filters per channel whose gains follow the settings while the song plays.
    private sealed class LiveEqualizer
    {
        private static readonly float[] Frequencies = { 32, 64, 125, 250, 500, 1000, 2000, 4000, 8000, 16000 };
        private const float Q = 1.4f;

        private readonly int _sampleRate;
        private readonly int _channels;
        private readonly double[] _bands = new double[Frequencies.Length];
        private BiQuadFilter[][] _filters = Array.Empty<BiQuadFilter[]>();
        private int[] _active = Array.Empty<int>();

        public LiveEqualizer(int sampleRate, int channels, double[] bands)
        {
            _sampleRate = sampleRate;
            _channels = Math.Max(1, channels);
            Build(bands);
        }

        private bool Usable(int band) => Frequencies[band] < _sampleRate / 2f;

        private void Build(double[] bands)
        {
            for (var i = 0; i < _bands.Length; i++)
                _bands[i] = i < bands.Length ? bands[i] : 0;

            _filters = Enumerable.Range(0, _channels)
                .Select(_ => Frequencies.Select((f, i) => BiQuadFilter.PeakingEQ(_sampleRate, Usable(i) ? f : _sampleRate / 4f, Q, (float)_bands[i])).ToArray())
                .ToArray();
            _active = Enumerable.Range(0, _bands.Length).Where(i => Usable(i) && Math.Abs(_bands[i]) > 0.01).ToArray();
        }

        public void Update(double[] bands)
        {
            var changed = false;
            for (var i = 0; i < _bands.Length; i++)
            {
                var value = i < bands.Length ? bands[i] : 0;
                if (Math.Abs(value - _bands[i]) < 1e-9 || !Usable(i))
                    continue;

                var wasActive = Math.Abs(_bands[i]) > 0.01;
                _bands[i] = value;
                foreach (var channel in _filters)
                {
                    if (wasActive)
                        channel[i].SetPeakingEq(_sampleRate, Frequencies[i], Q, (float)value);
                    else
                        channel[i] = BiQuadFilter.PeakingEQ(_sampleRate, Frequencies[i], Q, (float)value);
                }
                changed = true;
            }

            if (changed)
                _active = Enumerable.Range(0, _bands.Length).Where(i => Usable(i) && Math.Abs(_bands[i]) > 0.01).ToArray();
        }

        public void Reset() => Build(_bands.ToArray());

        public void Process(float[] buffer, int offset, int count)
        {
            var active = _active;
            if (active.Length == 0)
                return;

            var channel = 0;
            for (var i = offset; i < offset + count; i++)
            {
                var filters = _filters[channel];
                var value = buffer[i];
                foreach (var band in active)
                    value = filters[band].Transform(value);
                buffer[i] = value;
                if (++channel == _channels)
                    channel = 0;
            }
        }
    }
}
