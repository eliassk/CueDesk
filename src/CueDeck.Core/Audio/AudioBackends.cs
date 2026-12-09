using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Silk.NET.OpenAL;

namespace CueDeck.Core.Audio;

public sealed record AudioDeviceInfo(string Id, string Name);

public interface IAudioBackend
{
    IReadOnlyList<AudioDeviceInfo> GetDevices();

    /// <param name="deviceId">Device id from <see cref="GetDevices"/>, or null for the system default.</param>
    IAudioOutput Open(string? deviceId);
}

public interface IAudioOutput : IDisposable
{
    int SampleRate { get; }

    /// <summary>Starts pulling stereo IEEE float samples at <see cref="SampleRate"/>.</summary>
    void Start(ISampleProvider source);
}

public static class AudioBackend
{
    public static IAudioBackend CreateDefault() =>
        OperatingSystem.IsWindows() ? new WindowsAudioBackend() : new OpenAlAudioBackend();
}

/// <summary>WASAPI shared-mode devices and ASIO drivers.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsAudioBackend : IAudioBackend
{
    private const string WasapiPrefix = "wasapi:";
    private const string AsioPrefix = "asio:";

    public IReadOnlyList<AudioDeviceInfo> GetDevices()
    {
        var list = new List<AudioDeviceInfo>();
        using (var en = new MMDeviceEnumerator())
            foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                list.Add(new AudioDeviceInfo(WasapiPrefix + d.ID, d.FriendlyName));
        try
        {
            foreach (var name in AsioOut.GetDriverNames())
                list.Add(new AudioDeviceInfo(AsioPrefix + name, $"ASIO: {name}"));
        }
        catch (Exception)
        {
            // No ASIO drivers installed. That is fine.
        }
        return list;
    }

    public IAudioOutput Open(string? deviceId)
    {
        if (deviceId?.StartsWith(AsioPrefix) == true)
            return new AsioOutput(deviceId[AsioPrefix.Length..]);
        return new WasapiOutput(deviceId?.StartsWith(WasapiPrefix) == true ? deviceId[WasapiPrefix.Length..] : null);
    }

    private sealed class WasapiOutput : IAudioOutput
    {
        private readonly MMDevice _device;
        private readonly WasapiOut _out;

        public WasapiOutput(string? id)
        {
            using var en = new MMDeviceEnumerator();
            _device = id is null ? en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia) : en.GetDevice(id);
            SampleRate = _device.AudioClient.MixFormat.SampleRate;
            _out = new WasapiOut(_device, AudioClientShareMode.Shared, true, 20);
        }

        public int SampleRate { get; }

        public void Start(ISampleProvider source)
        {
            _out.Init(new SampleToWaveProvider(source));
            _out.Play();
        }

        public void Dispose()
        {
            _out.Dispose();
            _device.Dispose();
        }
    }

    private sealed class AsioOutput(string driver) : IAudioOutput
    {
        private readonly AsioOut _out = new(driver);

        // ASIO drivers MUST be set to 48 kHz in their control panel.
        public int SampleRate => 48000;

        public void Start(ISampleProvider source)
        {
            _out.Init(new SampleToWaveProvider(source));
            _out.Play();
        }

        public void Dispose() => _out.Dispose();
    }
}

/// <summary>Default output through OpenAL Soft. Used on macOS and Linux for development.</summary>
public sealed class OpenAlAudioBackend : IAudioBackend
{
    public IReadOnlyList<AudioDeviceInfo> GetDevices() => [new("openal:default", "System default")];

    public IAudioOutput Open(string? deviceId) => new OpenAlOutput();

    private sealed unsafe class OpenAlOutput : IAudioOutput
    {
        private const int FramesPerBuffer = 1024;
        private const int BufferCount = 4;

        private readonly ALContext _alc = ALContext.GetApi(true);
        private readonly AL _al = AL.GetApi(true);
        private readonly CancellationTokenSource _cts = new();
        private Device* _device;
        private Context* _context;
        private Thread? _thread;

        public int SampleRate => 48000;

        public void Start(ISampleProvider source)
        {
            _device = _alc.OpenDevice("");
            if (_device == null) throw new InvalidOperationException("OpenAL could not open the default device.");
            _context = _alc.CreateContext(_device, null);
            _thread = new Thread(() => Pump(source, _cts.Token)) { IsBackground = true, Name = "CueDeck OpenAL", Priority = ThreadPriority.Highest };
            _thread.Start();
        }

        private void Pump(ISampleProvider source, CancellationToken ct)
        {
            _alc.MakeContextCurrent(_context);
            var src = _al.GenSource();
            var buffers = new uint[BufferCount];
            var floats = new float[FramesPerBuffer * 2];
            var shorts = new short[FramesPerBuffer * 2];

            void Fill(uint buffer)
            {
                var n = source.Read(floats, 0, floats.Length);
                if (n < floats.Length) Array.Clear(floats, n, floats.Length - n);
                for (var i = 0; i < floats.Length; i++)
                    shorts[i] = (short)(Math.Clamp(floats[i], -1f, 1f) * short.MaxValue);
                fixed (short* p = shorts)
                    _al.BufferData(buffer, BufferFormat.Stereo16, p, shorts.Length * sizeof(short), SampleRate);
            }

            for (var i = 0; i < BufferCount; i++)
            {
                buffers[i] = _al.GenBuffer();
                Fill(buffers[i]);
            }
            fixed (uint* b = buffers) _al.SourceQueueBuffers(src, BufferCount, b);
            _al.SourcePlay(src);

            while (!ct.IsCancellationRequested)
            {
                _al.GetSourceProperty(src, GetSourceInteger.BuffersProcessed, out var processed);
                while (processed-- > 0)
                {
                    uint buf;
                    _al.SourceUnqueueBuffers(src, 1, &buf);
                    Fill(buf);
                    _al.SourceQueueBuffers(src, 1, &buf);
                }
                _al.GetSourceProperty(src, GetSourceInteger.SourceState, out var state);
                if (state != (int)SourceState.Playing) _al.SourcePlay(src);
                Thread.Sleep(2);
            }

            _al.SourceStop(src);
            _al.DeleteSource(src);
            fixed (uint* b = buffers) _al.DeleteBuffers(BufferCount, b);
        }

        public void Dispose()
        {
            _cts.Cancel();
            _thread?.Join(500);
            if (_context != null) _alc.DestroyContext(_context);
            if (_device != null) _alc.CloseDevice(_device);
        }
    }
}
