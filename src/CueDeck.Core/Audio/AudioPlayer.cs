using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace CueDeck.Core.Audio;

public sealed record PlaybackSettings(double VolumeDb, double FadeIn, double FadeOut, bool Loop, double StartTrim, double EndTrim);

/// <summary>
/// One playing instance of an audio cue, as stereo float at the bus rate.
/// Read runs on the audio thread; fade and stop calls come from other threads.
/// </summary>
public sealed class AudioPlayer : ISampleProvider, IDisposable
{
    public const double SilenceDb = -60;

    private readonly WaveStream _reader;
    private readonly TrimLoopSource _trimmed;
    private readonly ISampleProvider _chain;
    private readonly PlaybackSettings _settings;
    private readonly int _rate;
    private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();

    // Fade state, in dB, guarded by _gate.
    private double _db = SilenceDb;
    private double _fromDb, _toDb;
    private long _fadeFrames, _fadePos;
    private bool _stopWhenFaded;
    private bool _autoFadeOutStarted;
    private volatile bool _finished;

    public AudioPlayer(string path, PlaybackSettings settings, int busRate)
    {
        _settings = settings;
        _rate = busRate;
        _reader = AudioFiles.Open(path);
        _trimmed = new TrimLoopSource(_reader, settings.StartTrim, settings.EndTrim, settings.Loop);

        ISampleProvider s = _trimmed;
        s = s.WaveFormat.Channels switch
        {
            1 => new MonoToStereoSampleProvider(s),
            2 => s,
            _ => new FirstTwoChannels(s),
        };
        if (s.WaveFormat.SampleRate != busRate) s = new WdlResamplingSampleProvider(s, busRate);
        _chain = s;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(busRate, 2);

        if (settings.FadeIn > 0) FadeTo(settings.VolumeDb, settings.FadeIn);
        else _db = settings.VolumeDb;
    }

    public WaveFormat WaveFormat { get; }

    public Task Completed => _completed.Task;

    public double CurrentDb { get { lock (_gate) return _db; } }

    public void FadeTo(double db, double seconds, bool stopAtEnd = false)
    {
        lock (_gate)
        {
            _fromDb = _db;
            _toDb = Math.Max(db, SilenceDb);
            _fadeFrames = Math.Max(1, (long)(seconds * _rate));
            _fadePos = 0;
            _stopWhenFaded = stopAtEnd;
        }
    }

    /// <summary>Stops with a short fade. A fade of zero still ramps over 10 ms to avoid a click.</summary>
    public void Stop(double fadeSeconds = 0) => FadeTo(SilenceDb, Math.Max(0.01, fadeSeconds), stopAtEnd: true);

    public int Read(float[] buffer, int offset, int count)
    {
        if (_finished) return Finish(0);

        var filled = 0;
        while (filled < count)
        {
            var n = _chain.Read(buffer, offset + filled, count - filled);
            if (n == 0) break;
            filled += n;
        }

        if (!_settings.Loop && _settings.FadeOut > 0 && !_autoFadeOutStarted && _trimmed.RemainingSeconds <= _settings.FadeOut)
        {
            _autoFadeOutStarted = true;
            FadeTo(SilenceDb, _trimmed.RemainingSeconds);
        }

        lock (_gate)
        {
            for (var i = 0; i < filled; i += 2)
            {
                if (_fadePos < _fadeFrames)
                {
                    _fadePos++;
                    _db = _fromDb + (_toDb - _fromDb) * _fadePos / _fadeFrames;
                    if (_fadePos == _fadeFrames && _stopWhenFaded)
                    {
                        Array.Clear(buffer, offset + i, filled - i);
                        _finished = true;
                        return Finish(i);
                    }
                }
                var gain = _db <= SilenceDb ? 0f : (float)Math.Pow(10, _db / 20);
                buffer[offset + i] *= gain;
                buffer[offset + i + 1] *= gain;
            }
        }

        return filled < count ? Finish(filled) : filled;
    }

    private int Finish(int n)
    {
        _finished = true;
        _completed.TrySetResult();
        return n;
    }

    public void Dispose() => _reader.Dispose();

    /// <summary>Applies start/end trim and looping on the source stream.</summary>
    private sealed class TrimLoopSource : ISampleProvider
    {
        private readonly WaveStream _stream;
        private readonly ISampleProvider _samples;
        private readonly bool _loop;
        private readonly long _startByte;
        private readonly long _lengthSamples;
        private long _position;

        public TrimLoopSource(WaveStream stream, double start, double end, bool loop)
        {
            _stream = stream;
            _loop = loop;
            var total = stream.TotalTime.TotalSeconds;
            var endSec = end > 0 ? Math.Min(end, total) : total;
            var startSec = Math.Clamp(start, 0, endSec);
            stream.CurrentTime = TimeSpan.FromSeconds(startSec);
            _startByte = stream.Position;
            _samples = stream.ToSampleProvider();
            _lengthSamples = (long)((endSec - startSec) * stream.WaveFormat.SampleRate) * stream.WaveFormat.Channels;
        }

        public WaveFormat WaveFormat => _samples.WaveFormat;

        public double RemainingSeconds =>
            (double)(_lengthSamples - _position) / WaveFormat.Channels / WaveFormat.SampleRate;

        public int Read(float[] buffer, int offset, int count)
        {
            var total = 0;
            while (total < count)
            {
                var want = (int)Math.Min(count - total, _lengthSamples - _position);
                var n = want > 0 ? _samples.Read(buffer, offset + total, want) : 0;
                total += n;
                _position += n;
                if (n > 0) continue;
                if (!_loop || _lengthSamples == 0) break;
                _stream.Position = _startByte;
                _position = 0;
            }
            return total;
        }
    }

    private sealed class FirstTwoChannels(ISampleProvider source) : ISampleProvider
    {
        private float[] _scratch = [];

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 2);

        public int Read(float[] buffer, int offset, int count)
        {
            var ch = source.WaveFormat.Channels;
            var frames = count / 2;
            if (_scratch.Length < frames * ch) _scratch = new float[frames * ch];
            var n = source.Read(_scratch, 0, frames * ch) / ch;
            for (var f = 0; f < n; f++)
            {
                buffer[offset + f * 2] = _scratch[f * ch];
                buffer[offset + f * 2 + 1] = _scratch[f * ch + 1];
            }
            return n * 2;
        }
    }
}
