using System.Collections.Concurrent;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace CueDeck.Core.Audio;

/// <summary>Keeps one always-running mixer per output device and adds players to it.</summary>
public sealed class AudioRouter(IAudioBackend backend) : IDisposable
{
    private readonly ConcurrentDictionary<string, Bus> _buses = new();

    public IAudioBackend Backend => backend;

    public AudioPlayer Play(string path, PlaybackSettings settings, string? deviceId, double startAt = 0, AudioPlayer? after = null)
    {
        var bus = _buses.GetOrAdd(deviceId ?? "", _ => Bus.Create(backend, string.IsNullOrEmpty(deviceId) ? null : deviceId));
        var player = new AudioPlayer(path, settings, bus.Output.SampleRate, after);
        if (startAt > 0) player.SeekTo(startAt);
        player.Completed.ContinueWith(_ => player.Dispose(), TaskScheduler.Default);
        bus.Mixer.AddMixerInput(player);
        return player;
    }

    public void Dispose()
    {
        foreach (var b in _buses.Values) b.Output.Dispose();
        _buses.Clear();
    }

    private sealed record Bus(IAudioOutput Output, MixingSampleProvider Mixer)
    {
        public static Bus Create(IAudioBackend backend, string? deviceId)
        {
            var output = backend.Open(deviceId);
            // ReadFully keeps the device running with silence when no cue plays.
            var mixer = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(output.SampleRate, 2)) { ReadFully = true };
            output.Start(mixer);
            return new Bus(output, mixer);
        }
    }
}
