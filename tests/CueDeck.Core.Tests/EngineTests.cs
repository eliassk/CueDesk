using Xunit;
using CueDeck.Core.Control;
using CueDeck.Core.Engine;
using CueDeck.Core.Model;
using CueDeck.Core.Persistence;

namespace CueDeck.Core.Tests;

public class EngineTests
{
    private static (CueEngine engine, Show show) Make(params Cue[] cues)
    {
        var show = new Show();
        foreach (var c in cues) show.Cues.Add(c);
        show.Renumber();
        return (new CueEngine(null, new Connections()) { Show = show }, show);
    }

    private static async Task WaitFor(Func<bool> condition, int ms = 3000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException();
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task AutoFollow_fires_next_after_finish()
    {
        var a = new WaitCue { WaitTime = 0.2, Continue = ContinueMode.AutoFollow };
        var b = new MemoCue();
        var (engine, _) = Make(a, b);

        engine.Go(a);
        await Task.Delay(100);
        Assert.Equal(CueState.Idle, b.State);
        await WaitFor(() => b.State == CueState.Done);
        Assert.Equal(CueState.Done, a.State);
    }

    [Fact]
    public async Task AutoContinue_fires_next_after_post_wait_while_first_runs()
    {
        var a = new WaitCue { WaitTime = 1, Continue = ContinueMode.AutoContinue, PostWait = 0.1 };
        var b = new MemoCue();
        var (engine, _) = Make(a, b);

        engine.Go(a);
        await WaitFor(() => b.State == CueState.Done, 500);
        Assert.Equal(CueState.Running, a.State);
    }

    [Fact]
    public async Task StopAll_cancels_pending_chain()
    {
        var a = new WaitCue { WaitTime = 0.3, Continue = ContinueMode.AutoFollow };
        var b = new MemoCue();
        var (engine, _) = Make(a, b);

        engine.Go(a);
        await Task.Delay(50);
        engine.StopAll();
        await Task.Delay(400);
        Assert.Equal(CueState.Idle, a.State);
        Assert.Equal(CueState.Idle, b.State);
    }

    [Fact]
    public async Task Group_fires_children_without_their_chains()
    {
        var c1 = new WaitCue { WaitTime = 0.1, Continue = ContinueMode.AutoFollow };
        var c2 = new MemoCue();
        var g = new GroupCue { Children = { c1, c2 } };
        var (engine, _) = Make(g);

        engine.Go(g);
        await WaitFor(() => g.State == CueState.Done);
        Assert.Equal(CueState.Done, c1.State);
        Assert.Equal(CueState.Done, c2.State);
    }

    [Fact]
    public void Playhead_skips_the_continue_chain()
    {
        var a = new MemoCue { Continue = ContinueMode.AutoFollow };
        var b = new MemoCue { Continue = ContinueMode.AutoContinue };
        var c = new MemoCue();
        var d = new MemoCue();
        var (engine, show) = Make(a, b, c, d);

        Assert.Same(d, engine.NextAfterGo(a, show.AllCues().ToList()));
        Assert.Same(d, engine.NextAfterGo(c, show.AllCues().ToList()));
    }

    [Fact]
    public void Show_roundtrips_with_relative_paths_and_targets()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var audio = new AudioCue { FilePath = Path.Combine(dir, "media", "a.wav"), Loop = true };
        var fade = new FadeCue { Target = audio };
        var show = new Show { Cues = { audio, fade, new AtemCue { Source = 3 }, new ObsCue { SceneName = "Cam" } } };

        var path = Path.Combine(dir, "test" + ShowFile.Extension);
        ShowFile.Save(show, path);
        var loaded = ShowFile.Load(path);

        var a2 = Assert.IsType<AudioCue>(loaded.Cues[0]);
        Assert.Equal(Path.Combine("media", "a.wav"), a2.FilePath);
        Assert.True(a2.Loop);
        Assert.Same(a2, Assert.IsType<FadeCue>(loaded.Cues[1]).Target);
        Assert.Equal(3, Assert.IsType<AtemCue>(loaded.Cues[2]).Source);
        Assert.Equal("Cam", Assert.IsType<ObsCue>(loaded.Cues[3]).SceneName);
    }
}
