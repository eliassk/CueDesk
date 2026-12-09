using CueDeck.Core.Model;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace CueDeck.Core.Persistence;

/// <summary>Writes a demo show with generated tones, so it needs no third-party media.</summary>
public static class SampleShow
{
    public static string Create(string folder)
    {
        var media = Path.Combine(folder, "media");
        Directory.CreateDirectory(media);
        Tone(Path.Combine(media, "walk-in.wav"), [220, 277.18, 329.63], 8);
        Tone(Path.Combine(media, "sting.wav"), [440, 554.37, 659.25, 880], 3);
        Tone(Path.Combine(media, "outro.wav"), [196, 246.94, 293.66], 6);

        var walkIn = new AudioCue { Name = "Walk-in music", FilePath = "media/walk-in.wav", Loop = true, FadeIn = 2, VolumeDb = -6,
            Notes = "Loops until the fade cue." };
        var show = new Show
        {
            Name = "Sample show",
            Cues =
            {
                new MemoCue { Name = "House open: press GO for walk-in music" },
                walkIn,
                new FadeCue { Target = walkIn, TargetVolumeDb = -60, FadeTime = 3, StopAtEnd = true, Continue = ContinueMode.AutoFollow,
                    Notes = "Fades the walk-in, then auto-follows into the sting." },
                new AudioCue { Name = "Opening sting", FilePath = "media/sting.wav", FadeOut = 0.5, Continue = ContinueMode.AutoContinue, PostWait = 1 },
                new WaitCue { Name = "Hold", WaitTime = 2, Continue = ContinueMode.AutoFollow },
                new AudioCue { Name = "Outro bed", FilePath = "media/outro.wav", FadeIn = 1, FadeOut = 1.5, VolumeDb = -3 },
                new GroupCue
                {
                    Name = "Go live (needs OBS and ATEM)",
                    Children =
                    {
                        new ObsCue { Connection = "Stream PC", Action = ObsAction.SetProgramScene, SceneName = "Camera" },
                        new AtemCue { Connection = "ATEM", Action = AtemAction.CutToProgram, Source = 1 },
                    },
                },
                new StopCue { Name = "Stop everything", FadeTime = 2 },
            },
            ObsConnections = { new ObsConnectionConfig { Name = "Stream PC", Host = "127.0.0.1", Port = 4455 } },
            AtemConnections = { new AtemConnectionConfig { Name = "ATEM", Host = "192.168.10.240" } },
        };
        show.BaseDirectory = folder;
        show.Renumber();
        var path = Path.Combine(folder, "Sample show" + ShowFile.Extension);
        ShowFile.Save(show, path);
        return path;
    }

    private static void Tone(string path, double[] freqs, double seconds)
    {
        const int rate = 48000;
        var mix = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(rate, 1));
        foreach (var f in freqs)
            mix.AddMixerInput(new SignalGenerator(rate, 1) { Type = SignalGeneratorType.Sin, Frequency = f, Gain = 0.2 / freqs.Length * 2 }
                .Take(TimeSpan.FromSeconds(seconds)));
        WaveFileWriter.CreateWaveFile16(path, mix);
    }
}
