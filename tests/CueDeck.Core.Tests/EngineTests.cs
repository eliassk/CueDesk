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

    [Fact]
    public void Package_carries_media_and_rewrites_paths()
    {
        var src = Directory.CreateTempSubdirectory().FullName;
        Directory.CreateDirectory(Path.Combine(src, "a"));
        Directory.CreateDirectory(Path.Combine(src, "b"));
        File.WriteAllText(Path.Combine(src, "a", "x.wav"), "one");
        File.WriteAllText(Path.Combine(src, "b", "x.wav"), "two");
        var show = new Show
        {
            BaseDirectory = src,
            Cues =
            {
                new AudioCue { FilePath = "a/x.wav" },
                new GroupCue { Children = { new AudioCue { FilePath = "b/x.wav" } } },
                new AudioCue { FilePath = "missing.wav" },
            },
        };

        var pkg = Path.Combine(src, "Event" + ShowPackage.Extension);
        var missing = ShowPackage.Export(show, pkg);
        var dest = Directory.CreateTempSubdirectory().FullName;
        var loaded = ShowFile.Load(ShowPackage.Import(pkg, dest));

        Assert.Single(missing);
        Assert.Equal("a/x.wav", show.Cues.OfType<AudioCue>().First().FilePath);
        var first = Assert.IsType<AudioCue>(loaded.Cues[0]);
        var nested = Assert.IsType<AudioCue>(Assert.IsType<GroupCue>(loaded.Cues[1]).Children[0]);
        Assert.Equal("one", File.ReadAllText(loaded.ResolveMedia(first.FilePath)));
        Assert.Equal("two", File.ReadAllText(loaded.ResolveMedia(nested.FilePath)));
        Assert.True(File.Exists(Path.Combine(dest, "Event" + ShowFile.Extension)));
    }

    [Fact]
    public void Show_file_holds_no_runtime_or_computed_fields()
    {
        var audio = new AudioCue { FilePath = "a.wav", FileLength = 3, State = CueState.Running, Elapsed = 1 };
        var show = new Show { Cues = { audio, new FadeCue { Target = audio }, new LightCue { Playback = 2 } } };

        var json = ShowFile.Serialize(show);

        foreach (var key in new[] { "\"state\"", "\"elapsed\"", "\"progress\"", "\"kind\"", "\"duration\"", "\"target\"", "\"fileLength\"", "\"isStandby\"", "\"displayName\"" })
            Assert.DoesNotContain(key, json);
        Assert.Contains("\"targetId\"", json);
    }

    [Fact]
    public void Duplicate_copies_after_original_with_free_number()
    {
        var a = new AudioCue { Name = "Sting", FilePath = "s.wav", VolumeDb = -4 };
        var (_, show) = Make(a, new MemoCue());

        var copy = Assert.IsType<AudioCue>(CueCloner.Duplicate(show, a));
        var again = CueCloner.Duplicate(show, a);

        Assert.Equal(new[] { "1", "1b", "1a", "2" }, show.Cues.Select(c => c.Number));
        Assert.NotEqual(a.Id, copy.Id);
        Assert.Equal(-4, copy.VolumeDb);
        Assert.Equal("1b", again.Number);
    }

    [Fact]
    public void Duplicate_group_remaps_inner_targets_only()
    {
        var outside = new AudioCue { Name = "Bed" };
        var inner = new AudioCue { Name = "Inner" };
        var g = new GroupCue { Children = { inner, new FadeCue { Target = inner }, new StopCue { Target = outside } } };
        var (_, show) = Make(outside, g);

        var copy = Assert.IsType<GroupCue>(CueCloner.Duplicate(show, g));

        Assert.Equal("2a", copy.Number);
        Assert.Equal(new[] { "2a.1", "2a.2", "2a.3" }, copy.Children.Select(c => c.Number));
        Assert.Same(copy.Children[0], ((FadeCue)copy.Children[1]).Target);
        Assert.Same(outside, ((StopCue)copy.Children[2]).Target);
        Assert.Same(inner, ((FadeCue)g.Children[1]).Target);
        Assert.Equal(show.AllCues().Count(), show.AllCues().Select(c => c.Id).Distinct().Count());
    }

    [Fact]
    public void Step_through_group_enters_and_steps()
    {
        var a = new MemoCue(); var b = new MemoCue();
        var g = new GroupCue { Mode = GroupMode.StepThrough, Children = { a, b } };
        var after = new MemoCue();
        var (engine, show) = Make(g, after);
        var rows = show.AllCues().ToList();

        Assert.Same(a, CueEngine.EntryCue(g));
        Assert.Same(b, engine.NextAfterGo(g, rows));
        Assert.Same(after, engine.NextAfterGo(b, rows));
        g.Mode = GroupMode.PlayAll;
        Assert.Same(g, CueEngine.EntryCue(g));
        Assert.Same(after, engine.NextAfterGo(g, rows));
    }

    [Fact]
    public async Task Light_fade_sends_rising_levels_and_ends_on_target()
    {
        using var rx = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        var port = ((System.Net.IPEndPoint)rx.Client.LocalEndPoint!).Port;
        using var q = new CueDeck.Core.Control.QuickQClient("Q", "127.0.0.1", LightProtocol.EthernetRemote) { RemotePortOverride = port };

        await q.RunAsync(new LightCue { Action = LightAction.FadeLevel, Playback = 2, FadeFrom = 0, Level = 60, FadeTime = 0.3 }, default);

        var got = new List<string>();
        while (rx.Available > 0) got.Add(System.Text.Encoding.ASCII.GetString((await rx.ReceiveAsync()).Buffer));
        Assert.True(got.Count >= 5, $"only {got.Count} steps");
        Assert.Equal("2,60L", got[^1]);
        var levels = got.Select(x => int.Parse(x[2..^1])).ToList();
        Assert.Equal(levels.OrderBy(x => x), levels);
    }

    [Fact]
    public void Connection_store_fills_a_new_show()
    {
        CueDeck.Core.Persistence.ConnectionStore.FilePath = Path.Combine(Path.GetTempPath(), $"cd-conn-{Guid.NewGuid()}.json");
        var old = new Show { AtemConnections = { new AtemConnectionConfig { Name = "ATEM", Host = "10.0.0.5" } } };
        CueDeck.Core.Persistence.ConnectionStore.Save(old);

        var fresh = new Show();
        CueDeck.Core.Persistence.ConnectionStore.FillIfEmpty(fresh);
        var own = new Show { LightConnections = { new LightConnectionConfig { Name = "Q" } } };
        CueDeck.Core.Persistence.ConnectionStore.FillIfEmpty(own);

        Assert.Equal("10.0.0.5", Assert.Single(fresh.AtemConnections).Host);
        Assert.Empty(own.AtemConnections);
    }

    [Fact]
    public async Task Disabled_cue_is_passed_over_but_its_chain_still_plays()
    {
        var a = new MemoCue { Continue = ContinueMode.AutoContinue, Disabled = true };
        var b = new MemoCue();
        var (engine, _) = Make(a, b);

        engine.Go(a);
        await WaitFor(() => b.State == CueState.Done);
        Assert.Equal(CueState.Idle, a.State);
    }

    [Fact]
    public void Standby_skips_disabled_cues_and_groups()
    {
        var a = new MemoCue();
        var off = new MemoCue { Disabled = true };
        var group = new GroupCue { Disabled = true };
        group.Children.Add(new MemoCue());
        var c = new MemoCue();
        var (engine, show) = Make(a, off, group, c);

        Assert.Same(c, engine.NextAfterGo(a, show.AllCues().ToList()));
    }

    [Fact]
    public void Step_through_group_enters_at_first_cue_that_is_on()
    {
        var group = new GroupCue { Mode = GroupMode.StepThrough };
        group.Children.Add(new MemoCue { Disabled = true });
        var on = new MemoCue();
        group.Children.Add(on);

        Assert.Same(on, CueEngine.EntryCue(group));
    }
}
