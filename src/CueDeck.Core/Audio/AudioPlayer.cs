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
    private volatile bool _cut;
    // Position asked for by SeekTo, in seconds; negative when none. Guarded by _gate.
    private double _seekTo = -1;

    public AudioPlayer(string path, PlaybackSettings settings, int busRate, AudioPlayer? after = null)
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
        if (after is not null) TakeLevelFrom(after);
    }

    public WaveFormat WaveFormat { get; }

    public Task Completed => _completed.Task;

    /// <summary>Playable length in seconds, after trimming.</summary>
    public double Length => _trimmed.LengthSeconds;

    /// <summary>True when a stop or a fade to silence ended it, not the end of the file.</summary>
    public bool WasStopped { get; private set; }

    // The next track of a playlist goes on with the level, and with a fade that still runs.
    private void TakeLevelFrom(AudioPlayer p)
    {
        lock (p._gate)
        {
            _db = p._db;
            _fromDb = p._fromDb;
            _toDb = p._toDb;
            _fadeFrames = p._fadeFrames;
            _fadePos = p._fadePos;
            _stopWhenFaded = p._stopWhenFaded;
        }
    }

    /// <summary>Ends the track now, as if the file were over. The next track keeps the level.</summary>
    public void Cut() => _cut = true;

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

    /// <summary>Moves playback to a position, in seconds after the start trim. The level stays.</summary>
    public void SeekTo(double seconds)
    {
        lock (_gate) _seekTo = Math.Max(0, seconds);
    }

    private void ApplySeek()
    {
        double to;
        lock (_gate)
        {
            if (_seekTo < 0) return;
            to = _seekTo;
            _seekTo = -1;
            if (_autoFadeOutStarted)
            {
                // The end fade had begun, so bring the level back.
                _autoFadeOutStarted = false;
                if (!_stopWhenFaded)
                {
                    _db = _fromDb;
                    _fadeFrames = _fadePos = 0;
                }
            }
        }
        _trimmed.Seek(to);
    }

    /// <summary>Stops with a short fade. A fade of zero still ramps over 10 ms to avoid a click.</summary>
    public void Stop(double fadeSeconds = 0) => FadeTo(SilenceDb, Math.Max(0.01, fadeSeconds), stopAtEnd: true);

    public int Read(float[] buffer, int offset, int count)
    {
        if (_finished) return Finish(0);
        ApplySeek();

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
                        WasStopped = true;
                        return Finish(i);
                    }
                }
                var gain = _db <= SilenceDb ? 0f : (float)Math.Pow(10, _db / 20);
                buffer[offset + i] *= gain;
                buffer[offset + i + 1] *= gain;
            }
        }

        if (_cut)
        {
            // Ramp the last block down to avoid a click.
            for (var i = 0; i < filled; i++) buffer[offset + i] *= 1f - (float)i / filled;
            return Finish(filled);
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

        public double LengthSeconds => (double)_lengthSamples / WaveFormat.Channels / WaveFormat.SampleRate;

        public double RemainingSeconds =>
            (double)(_lengthSamples - _position) / WaveFormat.Channels / WaveFormat.SampleRate;

        public void Seek(double seconds)
        {
            var frame = Math.Clamp((long)(seconds * WaveFormat.SampleRate), 0, _lengthSamples / WaveFormat.Channels);
            _stream.Position = _startByte + frame * _stream.WaveFormat.BlockAlign;
            _position = frame * WaveFormat.Channels;
        }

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
