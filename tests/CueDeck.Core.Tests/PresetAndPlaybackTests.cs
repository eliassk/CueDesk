using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using CueDeck.Core.Audio;
using CueDeck.Core.Control;
using CueDeck.Core.Engine;
using CueDeck.Core.Model;
using CueDeck.Core.Persistence;
using NAudio.Wave;
using Xunit;
using Cue = CueDeck.Core.Model.Cue;

namespace CueDeck.Core.Tests;

public class PresetAndPlaybackTests
{
    /// <summary>A sound card that plays only when the test pumps it.</summary>
    private sealed class FakeBackend : IAudioBackend, IAudioOutput
    {
        private ISampleProvider? _source;
        public IReadOnlyList<AudioDeviceInfo> GetDevices() => [];
        public IAudioOutput Open(string? deviceId) => this;
        public int SampleRate => 48000;
        public void Start(ISampleProvider source) => _source = source;
        public void Dispose() { }

        public float Pump(double seconds)
        {
            var buffer = new float[960];
            var peak = 0f;
            for (var left = (int)(seconds * 48000) * 2; left > 0; left -= buffer.Length)
            {
                _source!.Read(buffer, 0, buffer.Length);
                peak = buffer.Max(Math.Abs);
            }
            return peak;
        }
    }

    private static string TempDir() => Directory.CreateTempSubdirectory("cuedeck").FullName;

    // The sample value grows through the file, so the output level tells the position.
    private static string Ramp(string dir, string name, int seconds, float from = 0, float to = 1)
    {
        var path = Path.Combine(dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var w = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(48000, 1));
        for (var i = 0; i < seconds * 48000; i++) w.WriteSample(from + (to - from) * i / (seconds * 48000f));
        return path;
    }

    private static (CueEngine, Show, FakeBackend) Make(params Cue[] cues)
    {
        var show = new Show();
        foreach (var c in cues) show.Cues.Add(c);
        show.Renumber();
        var card = new FakeBackend();
        return (new CueEngine(new AudioRouter(card), new Connections()) { Show = show }, show, card);
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    [Fact]
    public void Blanks_are_found_and_filled()
    {
        var preset = new Preset { Name = "Play film" };
        preset.Cues.Add(new ObsCue { Connection = "OBS", SceneName = "{scene}" });
        preset.Cues.Add(new GroupCue { Children = { new ObsCue { Action = ObsAction.RestartMedia, SourceName = "film {scene} {take}" } } });
        var cue = new PresetCue { Preset = preset };

        Assert.Equal(["scene", "take"], cue.Values.Select(v => v.Name));
        Assert.Throws<InvalidOperationException>(() => PresetExpander.Expand(new Show(), cue));
        cue.Values[0].Value = "Quiz";
        cue.Values[1].Value = "2";
        var actions = PresetExpander.Expand(new Show(), cue);
        Assert.Equal("Quiz", ((ObsCue)actions[0]).SceneName);
        Assert.Equal("film Quiz 2", ((ObsCue)((GroupCue)actions[1]).Children[0]).SourceName);
        Assert.Equal("{scene}", ((ObsCue)preset.Cues[0]).SceneName);
        Assert.Equal("Play film: Quiz, 2", cue.DisplayName);
    }

    [Fact]
    public async Task Preset_runs_chains_and_reports_failures()
    {
        var preset = new Preset();
        preset.Cues.Add(new ObsCue { Connection = "nowhere" });
        var bad = new PresetCue { Preset = preset, Continue = ContinueMode.AutoFollow };
        var after = new MemoCue();
        var (engine, show, _) = Make(bad, after);
        show.Presets.Add(preset);

        engine.Go(bad);
        await Until(() => after.State == CueState.Done);
        Assert.Equal(CueState.Error, bad.State);
        Assert.Contains("nowhere", bad.Error);
    }

    [Fact]
    public async Task Stop_all_in_a_preset_spares_its_own_actions()
    {
        var preset = new Preset();
        preset.Cues.Add(new StopCue());
        preset.Cues.Add(new WaitCue { WaitTime = 0.3 });
        var other = new WaitCue { WaitTime = 20 };
        var cue = new PresetCue { Preset = preset };
        var (engine, _, _) = Make(other, cue);
        engine.Go(other);
        await Until(() => other.State == CueState.Running);
        engine.Go(cue);
        await Until(() => cue.State == CueState.Done);
        Assert.Equal(CueState.Idle, other.State);
    }

    [Fact]
    public void Presets_categories_and_folders_survive_save_and_package()
    {
        var dir = TempDir();
        Ramp(dir, "music/10.wav", 1);
        Ramp(dir, "music/2.wav", 1);
        var sting = Ramp(dir, "sting.wav", 1);
        var preset = new Preset { Name = "P" };
        preset.Cues.Add(new AudioCue { FilePath = sting });
        preset.Cues.Add(new FadeCue { Target = preset.Cues[0] });
        preset.Cues.Add(new ObsCue { SceneName = "{scene}" });
        var show = new Show();
        show.Presets.Add(preset);
        var cue = new PresetCue { Preset = preset, CategoryId = show.Categories[1].Id };
        cue.Values[0].Value = "Quiz";
        show.Cues.Add(cue);
        show.Cues.Add(new PlaylistCue { Folder = Path.Combine(dir, "music") });
        var path = Path.Combine(dir, "a.cueshow");
        ShowFile.Save(show, path);

        void Check(Show s)
        {
            var c = (PresetCue)s.Cues[0];
            Assert.Same(s.Presets[0], c.Preset);
            Assert.Equal("Quiz", c.Values.Single().Value);
            Assert.Equal("Film", c.Category!.Name);
            Assert.Same(s.Presets[0].Cues[0], ((FadeCue)s.Presets[0].Cues[1]).Target);
            Assert.True(File.Exists(s.ResolveMedia(((AudioCue)s.Presets[0].Cues[0]).FilePath)));
            var files = AudioFiles.InFolder(s.ResolveMedia(((PlaylistCue)s.Cues[1]).Folder));
            Assert.Equal(["2.wav", "10.wav"], files.Select(Path.GetFileName));
            // The expanded fade MUST act on the expanded audio cue.
            var actions = PresetExpander.Expand(s, c);
            Assert.Same(actions[0], ((FadeCue)actions[1]).Target);
        }

        var json = File.ReadAllText(path);
        Assert.DoesNotContain("nowPlaying", json);
        Assert.DoesNotContain("shownCategory", json);
        Assert.Equal("sting.wav", ((AudioCue)preset.Cues[0]).FilePath);
        Check(ShowFile.Load(path));
        var package = Path.Combine(dir, "a.cuedeck");
        Assert.Empty(ShowPackage.Export(show, package));
        Check(ShowFile.Load(ShowPackage.Import(package, Path.Combine(dir, "out"))));
    }

    [Fact]
    public void Missing_files_scenes_and_connections_give_warnings()
    {
        var dir = TempDir();
        Directory.CreateDirectory(Path.Combine(dir, "music"));
        Ramp(dir, "here.wav", 1);
        var preset = new Preset();
        preset.Cues.Add(new ObsCue { Connection = "OBS", SceneName = "{scene}" });
        var blank = new PresetCue { Preset = preset };
        var filled = new PresetCue { Preset = preset };
        filled.Values[0].Value = "Nope";
        var here = new AudioCue { FilePath = "here.wav" };
        var gone = new AudioCue { FilePath = "gone.wav" };
        var music = new PlaylistCue { Folder = "music" };
        var good = new ObsCue { Connection = "OBS", SceneName = "Quiz" };
        var bad = new ObsCue { Connection = "OBS", SceneName = "quiz" };
        var atem = new AtemCue { Connection = "ATEM" };
        var light = new LightCue();
        var song = new SongCue { Connection = "Lyrics" };
        var inner = new GroupCue { Children = { here, gone } };
        var outer = new GroupCue { Children = { inner } };
        var fine = new GroupCue { Children = { good } };
        var show = new Show
        {
            BaseDirectory = dir, Presets = { preset },
            ObsConnections = { new ObsConnectionConfig { Name = "OBS" } },
            SongConnections = { new SongConnectionConfig { Name = "Lyrics" } },
            LightConnections = { new LightConnectionConfig { Name = "QuickQ" } },
        };
        foreach (var c in new Cue[] { outer, fine, music, bad, atem, light, song, blank, filled }) show.Cues.Add(c);
        show.Renumber();

        ShowCheck.Apply(show, ShowCheck.Probe(ShowCheck.Paths(show)), _ => ["Quiz"], new HashSet<string> { "Lyrics" });
        Assert.Null(here.Warning);
        Assert.Contains("gone.wav", gone.Warning);
        Assert.Contains("gone.wav", inner.Warning);
        Assert.Contains("1.1.2", outer.Warning);
        Assert.Null(fine.Warning);
        Assert.Contains("No music", music.Warning);
        Assert.Contains("\"quiz\"", bad.Warning);
        Assert.Contains("not set up", atem.Warning);
        Assert.Null(light.Warning);
        Assert.Contains("not connected", song.Warning);
        Assert.Contains("Fill in \"scene\"", blank.Warning);
        Assert.Contains("\"Nope\"", filled.Warning);
        Assert.Null(preset.Cues[0].Warning);

        // Scenes are unknown while OBS is offline, so nothing is claimed about them.
        Ramp(dir, "gone.wav", 1);
        ShowCheck.Apply(show, ShowCheck.Probe(ShowCheck.Paths(show)), _ => null, new HashSet<string>());
        Assert.Null(bad.Warning);
        Assert.Null(filled.Warning);
        Assert.Null(outer.Warning);
        Assert.Null(song.Warning);
        Assert.DoesNotContain("warning", ShowFile.Serialize(show));
    }

    [Fact]
    public void Plan_shows_the_item_on_now_and_the_next_one()
    {
        GroupCue Item(string name) => new() { Name = name, Mode = GroupMode.StepThrough, Children = { new MemoCue { Name = name + "1" }, new MemoCue { Name = name + "2" } } };
        var a = Item("A");
        var b = new GroupCue { Name = "B", Children = { new MemoCue() } };
        var c = Item("C");
        var part1 = new GroupCue { Name = "Part 1", Mode = GroupMode.StepThrough, Children = { a, b } };
        var part2 = new GroupCue { Name = "Part 2", Mode = GroupMode.StepThrough, Children = { c } };
        var show = new Show { Cues = { part1, part2 } };
        show.Renumber();
        (string?, string?) At(Cue? fired, Cue? standby)
        {
            var v = PlanView.Build(show, fired, standby);
            return (v.Now?.Name, v.Next?.Name);
        }

        Assert.Equal((null, "A"), At(null, part1));
        Assert.Equal(("A", "B"), At(a.Children[0], a.Children[1]));
        Assert.Equal(("A", "B"), At(a.Children[1], b));
        Assert.Equal(("B", "C"), At(b, part2));
        Assert.Equal(("C", null), At(c.Children[1], null));
        var view = PlanView.Build(show, a, b);
        Assert.Equal(["Part 1", "Part 2"], view.Sections.Select(s => s.Name));
        Assert.Equal(["1.1", "1.2"], view.Sections[0].Items.Select(i => i.Number));
        Assert.True(view.Sections[0].Items[1].IsNext);
    }

    [Fact]
    public void Cues_on_go_lists_the_chain_and_enters_step_groups()
    {
        var a = new MemoCue { Continue = ContinueMode.AutoContinue };
        var b = new GroupCue { Children = { new MemoCue(), new MemoCue() } };
        var c = new MemoCue();
        var step = new GroupCue { Mode = GroupMode.StepThrough, Children = { a, b, c } };
        var (engine, _, _) = Make(step);
        Assert.Equal([a, b], engine.CuesOnGo(step));
        Assert.Equal([b], engine.CuesOnGo(b));
        Assert.Equal([c], engine.CuesOnGo(c));
    }

    [Theory]
    [InlineData("v1.2.0", "1.1.9.0", "sha256:ab", true)]
    [InlineData("v1.10.0", "1.9.0.0", "sha256:ab", true)]
    [InlineData("v1.2.0", "1.2.0.0", "sha256:ab", false)]
    [InlineData("v1.1.0", "1.2.0.0", "sha256:ab", false)]
    [InlineData("v1.2.0", "1.1.0.0", null, false)]
    [InlineData("nightly", "1.1.0.0", "sha256:ab", false)]
    public void Update_feed_offers_only_newer_checked_releases(string tag, string current, string? digest, bool offered)
    {
        var json = new JsonObject
        {
            ["tag_name"] = tag, ["body"] = "Notes", ["html_url"] = "https://github.com/x",
            ["assets"] = new JsonArray(new JsonObject { ["name"] = "a.zip", ["digest"] = digest, ["browser_download_url"] = "https://github.com/x/a.zip" }),
        }.ToJsonString();
        Assert.Equal(offered, UpdateFeed.Newer(json, Version.Parse(current), "a.zip") is not null);
        Assert.Null(UpdateFeed.Newer(json, Version.Parse(current), "other.zip"));
    }

    [Theory]
    [InlineData("11:07–11:22 (0:15) · Stage", "11:07–11:22")]
    [InlineData(" 9:05 - 9:10", "09:05–09:10")]
    [InlineData("14:00", "14:00")]
    [InlineData("to be decided (1:45)", "")]
    [InlineData("25:00", "")]
    [InlineData("", "")]
    public void Planned_time_comes_from_the_notes_or_its_own_field(string text, string expected)
    {
        Assert.Equal(expected, new MemoCue { Notes = text }.PlannedText);
        Assert.Equal(expected.Length > 0 ? expected : "", new MemoCue { PlannedTime = text }.PlannedText);
        Assert.Equal("12:00", new MemoCue { Notes = text, PlannedTime = "12:00" }.PlannedText);
    }

    [Fact]
    public void Schedule_tells_how_far_behind_or_ahead_the_show_is()
    {
        var a = new MemoCue { PlannedTime = "11:00–11:10" };
        var b = new MemoCue { PlannedTime = "11:10–11:20" };
        var untimed = new MemoCue();
        var d = new MemoCue { PlannedTime = "11:30" };
        var show = new Show { Cues = { a, b, untimed, d } };
        var s = new Schedule();
        double? Off(string at, Cue? next = null) => s.Offset(show, next, DateTime.Parse("2026-01-01 " + at))?.TotalMinutes;
        void Enter(Cue c, string at) => s.Enter(show, c, DateTime.Parse("2026-01-01 " + at));

        Assert.Equal(-5, Off("10:55", a));
        Assert.Equal(2, Off("11:02", a));
        Assert.Null(Off("18:00", a));
        Enter(a, "11:04");
        Assert.Equal(4, Off("11:08"));
        Assert.Equal(6, Off("11:16"));
        // Another GO inside the item changes nothing.
        Enter(a, "11:09");
        Assert.Equal(4, Off("11:10"));
        Enter(b, "11:07");
        Assert.Equal(-3, Off("11:08"));
        Assert.Equal(-1, Off("11:19"));
        Enter(untimed, "11:22");
        Assert.Equal(2, Off("11:25"));
        Assert.Equal(5, Off("11:35"));
        Enter(d, "11:30");
        Assert.Equal(0, Off("11:45"));

        s.Reset();
        d.PlannedTime = "23:50";
        Enter(d, "00:10");
        Assert.Equal(20, Off("00:11"));
    }

    [Fact]
    public void Saving_replaces_the_file_and_keeps_the_version_before()
    {
        var dir = TempDir();
        var before = ShowFile.BackupFolder;
        ShowFile.BackupFolder = Path.Combine(dir, "backups");
        try
        {
            var path = Path.Combine(dir, "show.cueshow");
            ShowFile.Write(path, "one");
            ShowFile.Write(path, "two");
            ShowFile.Write(path, "three");
            Assert.Equal("three", File.ReadAllText(path));
            Assert.False(File.Exists(path + ".tmp"));
            var copy = Assert.Single(Directory.GetFiles(ShowFile.BackupFolder, "*.cueshow", SearchOption.AllDirectories));
            Assert.Equal("one", File.ReadAllText(copy));
        }
        finally
        {
            ShowFile.BackupFolder = before;
        }
    }

    [Fact]
    public void Undo_brings_back_a_deleted_cue_with_its_targets()
    {
        var preset = new Preset { Name = "P" };
        var category = new Category { Name = "C" };
        var music = new AudioCue { Name = "Music", FilePath = "a.wav", FileLength = 12 };
        var fade = new FadeCue { Target = music };
        var group = new GroupCue { Children = { music, new PresetCue { Preset = preset } } };
        music.CategoryId = category.Id;
        var show = new Show { Cues = { group, fade }, Presets = { preset }, Categories = new([category]), ObsConnections = { new ObsConnectionConfig() } };
        show.ResolveTargets();
        var history = new UndoHistory();
        history.Reset(UndoHistory.TextOf(show));
        Assert.Null(history.Undo(UndoHistory.TextOf(show)));

        // Folding alone is not a step.
        group.Collapsed = true;
        Assert.Null(history.Undo(UndoHistory.TextOf(show)));

        show.Cues.Remove(group);
        fade.Target = null;
        UndoHistory.Restore(show, history.Undo(UndoHistory.TextOf(show))!);
        var back = Assert.IsType<AudioCue>(show.Find(music.Id));
        Assert.Same(back, Assert.IsType<FadeCue>(show.Cues[1]).Target);
        Assert.Same(show.Categories[0], back.Category);
        Assert.Same(show.Presets[0], show.AllCues().OfType<PresetCue>().Single().Preset);
        Assert.Single(show.ObsConnections);

        UndoHistory.Restore(show, history.Redo(UndoHistory.TextOf(show))!);
        Assert.Null(show.Find(music.Id));
        Assert.Null(history.Redo(UndoHistory.TextOf(show)));
        UndoHistory.Restore(show, history.Undo(UndoHistory.TextOf(show))!);
        Assert.NotNull(show.Find(music.Id));

        // A new change drops the redo steps.
        show.Cues.Add(new MemoCue());
        Assert.Null(history.Redo(UndoHistory.TextOf(show)));
    }

    [Fact]
    public void A_pasted_plan_becomes_headings_and_timed_items()
    {
        var plan = RunPlan.FromText("REHEARSAL \nFRIDAY 11.12.2026\n\n16:00 - get in band\n16:10-16:30 - sound\n\nChildren \n\n17:00 Medley \n17.30 poems");
        Assert.Equal("REHEARSAL · FRIDAY 11.12.2026", plan.Name);
        Assert.Equal(["16:00", "16:10–16:30", "", "17:00", "17:30"], plan.Entries.Select(e => e.PlannedTime));
        Assert.Equal(["get in band", "sound", "Children", "Medley", "poems"], plan.Entries.Select(e => e.Name));
        Assert.True(plan.Entries[2].IsHeading);
    }

    [Fact]
    public void A_plan_shows_the_real_cues_in_its_own_order()
    {
        var a = new GroupCue { Name = "A", Mode = GroupMode.StepThrough, Children = { new MemoCue(), new MemoCue() } };
        var b = new MemoCue { Name = "B" };
        var show = new Show { Cues = { new GroupCue { Mode = GroupMode.StepThrough, Children = { a, b } } } };
        show.Renumber();
        var plan = RunPlan.FromText("Rehearsal\n16:00 band\nChildren\n17:00 first\n17:30 second");
        plan.Place(b.Id, plan.Entries[2], 0);
        plan.Place(a.Id, plan.Entries[3], 0);
        show.Plans.Add(plan);

        show = ShowFile.Deserialize(ShowFile.Serialize(show), null);
        plan = show.Plans[0];
        var view = plan.View(show);
        Assert.Equal(["Rehearsal", "Children"], view.Cues.Select(c => c.Name));
        Assert.Same(show.Find(b.Id), view.AllCues().First(c => c.Name == "B"));
        Assert.Equal(["P1", "P2", "P3"], PlanView.Items(view).Select(c => c.Number));
        Assert.Equal("second", PlanView.ItemOf(view, ((GroupCue)show.Find(a.Id)!).Children[1])!.Name);
        Assert.Equal("first", PlanView.Build(view, show.Find(b.Id), null).Now!.Name);

        // Typing in a line changes the plan. Placing a cue again moves it.
        PlanView.Items(view)[0].PlannedTime = "16:05";
        Assert.Equal("16:05", plan.Entries[0].PlannedTime);
        plan.Place(b.Id, plan.Entries[3], 1);
        Assert.Empty(plan.Entries[2].Cues);
        Assert.Equal([a.Id, b.Id], plan.Entries[3].Cues);
        plan.Place(a.Id, plan.Entries[3], 2);
        Assert.Equal([b.Id, a.Id], plan.Entries[3].Cues);

        // A cue deleted from the show just leaves the plan.
        ((GroupCue)show.Cues[0]).Children.RemoveAt(1);
        Assert.Null(plan.View(show).Find(b.Id));
    }

    [Fact]
    public void The_plan_page_gets_the_times_of_the_running_item()
    {
        var a = new MemoCue { Name = "A", PlannedTime = "16:00" };
        var b = new MemoCue { Name = "B", PlannedTime = "16:10-16:30" };
        var show = new Show { Cues = { a, b } };
        var schedule = new Schedule();
        Assert.Null(PlanView.Build(show, null, a).With(schedule, show, null).StartedAt);

        schedule.Enter(show, a, new DateTime(2026, 12, 11, 16, 2, 0));
        var view = PlanView.Build(show, a, b).With(schedule, show, 2);
        Assert.Equal("16:10", view.PlannedEnd);
        Assert.Equal(("16:10", "16:30"), (view.Next!.Start, view.Next.End));
        Assert.Equal(new DateTimeOffset(schedule.Started).ToUnixTimeMilliseconds(), view.StartedAt);
    }

    [Fact]
    public void A_group_tells_each_problem_once_with_its_cues()
    {
        var group = new GroupCue();
        for (var i = 0; i < 8; i++) group.Children.Add(new ObsCue { Connection = "LED", SceneName = "a" });
        group.Children.Add(new AudioCue());
        var show = new Show { Cues = { group } };
        show.Renumber();
        ShowCheck.Apply(show, [], _ => null, new HashSet<string>());
        Assert.Equal("OBS connection \"LED\" is not set up. Add it in the Connections tab\n8 cues: 1.1, 1.2, 1.3, 1.4, 1.5, 1.6 and 2 more\n\nNo audio file chosen\nCue 1.9", group.Warning);

        group.Children[8].Name = "Song [MISSING]";
        var problems = ShowCheck.Problems(show);
        Assert.Equal([8, 1, 1], problems.Select(p => p.Cues.Count));
        Assert.Equal([true, false, false], problems.Select(p => p.IsConnection));
        Assert.Same(group.Children[8], problems[2].Cues[0]);
        Assert.Equal(problems, ShowCheck.Problems(show));
    }

    [Fact]
    public void Identical_groups_match_a_preset()
    {
        GroupCue Group(string scene) => new() { Children = { new ObsCue { SceneName = scene, Number = scene }, new SongCue { Action = SongAction.Clear } } };
        var preset = new Preset();
        foreach (var c in PresetExpander.Copy(Group("Tlo").Children)) preset.Cues.Add(c);
        Assert.True(PresetExpander.Matches(preset, Group("Tlo")));
        Assert.False(PresetExpander.Matches(preset, Group("Inne")));
        var step = Group("Tlo");
        step.Mode = GroupMode.StepThrough;
        Assert.False(PresetExpander.Matches(preset, step));
    }

    [Fact]
    public async Task Audio_restarts_jumps_and_starts_part_way()
    {
        var dir = TempDir();
        var cue = new AudioCue { FilePath = Ramp(dir, "r.wav", 10), FileLength = 10, FadeOut = 2, Continue = ContinueMode.AutoContinue };
        var next = new WaitCue { WaitTime = 0 };
        var fired = 0;
        var (engine, _, card) = Make(cue, next);
        next.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(Cue.State) && next.State == CueState.Done) fired++; };

        engine.GoFrom(cue, 5);
        await Until(() => cue.State == CueState.Running && fired == 1);
        Assert.InRange(card.Pump(0.1), 0.49, 0.53);
        Assert.True(engine.Seek(cue, 0));
        Assert.InRange(card.Pump(0.1), 0, 0.03);
        engine.UpdateProgress();
        Assert.True(cue.CanSeek);
        Assert.InRange(cue.Elapsed, 0, 1);

        // The end fade has begun at 9 s; a jump back MUST restore the level.
        engine.Seek(cue, 9);
        card.Pump(0.5);
        engine.Seek(cue, 5);
        Assert.InRange(card.Pump(0.1), 0.49, 0.53);
        Assert.Equal(1, fired);

        engine.Stop(cue);
        card.Pump(0.1);
        await Until(() => cue.State == CueState.Idle);
        Assert.False(engine.Seek(cue, 1));
    }

    [Fact]
    public async Task Playlist_plays_in_order_loops_and_skips()
    {
        var dir = TempDir();
        Ramp(dir, "1.wav", 1, 0.1f, 0.1f);
        Ramp(dir, "2.wav", 1, 0.2f, 0.2f);
        File.WriteAllText(Path.Combine(dir, "3.wav"), "broken");
        File.WriteAllText(Path.Combine(dir, "._1.wav"), "junk");
        var cue = new PlaylistCue { Folder = dir, Loop = true };
        var (engine, _, card) = Make(cue);

        engine.Go(cue);
        await Until(() => cue.NowPlaying == "1");
        Assert.InRange(card.Pump(0.5), 0.09, 0.11);
        card.Pump(0.6);
        await Until(() => cue.NowPlaying == "2");
        Assert.InRange(card.Pump(0.5), 0.19, 0.21);
        card.Pump(0.6);
        // The broken third file is skipped and the list starts again.
        await Until(() => cue.NowPlaying == "1");
        engine.SkipTrack(cue, 1);
        card.Pump(0.05);
        await Until(() => cue.NowPlaying == "2");
        engine.SkipTrack(cue, -1);
        card.Pump(0.05);
        await Until(() => cue.NowPlaying == "1");

        engine.Stop(cue);
        card.Pump(0.1);
        await Until(() => cue.State == CueState.Idle && cue.NowPlaying is null && cue.TrackLength is null);
    }

    [Fact]
    public async Task Playlist_keeps_a_faded_level_and_ends_when_played_once()
    {
        var dir = TempDir();
        Ramp(dir, "1.wav", 1, 0.5f, 0.5f);
        Ramp(dir, "2.wav", 1, 0.5f, 0.5f);
        var cue = new PlaylistCue { Folder = dir, Loop = false };
        var duck = new FadeCue { Target = cue, TargetVolumeDb = -20, FadeTime = 0.1, StopAtEnd = false };
        var (engine, _, card) = Make(cue, duck);
        engine.Go(cue);
        await Until(() => cue.NowPlaying == "1");
        engine.Go(duck);
        await Until(() => duck.State == CueState.Done);
        card.Pump(1.1);
        await Until(() => cue.NowPlaying == "2");
        Assert.InRange(card.Pump(0.2), 0.045, 0.055);
        card.Pump(1);
        await Until(() => cue.State == CueState.Done);
    }

    [Fact]
    public async Task Obs_films_are_listed_and_moved()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var http = new HttpListener();
        http.Prefixes.Add($"http://127.0.0.1:{port}/");
        http.Start();
        var state = "OBS_MEDIA_STATE_PLAYING";
        var asked = new List<string>();
        _ = Task.Run(async () =>
        {
            var ws = (await (await http.GetContextAsync()).AcceptWebSocketAsync(null)).WebSocket;
            Task Send(JsonObject o) => ws.SendAsync(Encoding.UTF8.GetBytes(o.ToJsonString()), WebSocketMessageType.Text, true, default);
            await Send(new() { ["op"] = 0, ["d"] = new JsonObject() });
            var buffer = new byte[65536];
            while (true)
            {
                var r = await ws.ReceiveAsync(buffer, default);
                if (r.MessageType == WebSocketMessageType.Close) return;
                var m = JsonNode.Parse(buffer.AsSpan(0, r.Count).ToArray())!;
                if ((int)m["op"]! == 1) { await Send(new() { ["op"] = 2, ["d"] = new JsonObject() }); continue; }
                var type = (string)m["d"]!["requestType"]!;
                var data = m["d"]!["requestData"];
                if (type is "TriggerMediaInputAction" or "SetMediaInputCursor") lock (asked) asked.Add($"{type} {data!["mediaAction"] ?? data["mediaCursor"]}");
                JsonObject reply = type switch
                {
                    "GetSceneList" => new() { ["scenes"] = new JsonArray() },
                    "GetCurrentProgramScene" => new() { ["currentProgramSceneName"] = "Quiz" },
                    "GetSceneItemList" => new() { ["sceneItems"] = new JsonArray(
                        new JsonObject { ["sourceName"] = "Film", ["sceneItemEnabled"] = true, ["inputKind"] = "ffmpeg_source", ["sourceType"] = "OBS_SOURCE_TYPE_INPUT", ["isGroup"] = null },
                        new JsonObject { ["sourceName"] = "Hidden", ["sceneItemEnabled"] = false, ["inputKind"] = "ffmpeg_source" },
                        new JsonObject { ["sourceName"] = "Text", ["sceneItemEnabled"] = true, ["inputKind"] = "text" }) },
                    "GetMediaInputStatus" => new() { ["mediaState"] = state, ["mediaDuration"] = 60000, ["mediaCursor"] = 15000 },
                    _ => new(),
                };
                await Send(new() { ["op"] = 7, ["d"] = new JsonObject
                {
                    ["requestType"] = type, ["requestId"] = (string)m["d"]!["requestId"]!,
                    ["requestStatus"] = new JsonObject { ["result"] = true, ["code"] = 100 }, ["responseData"] = reply,
                } });
            }
        });

        await using var obs = new ObsClient("OBS Films", "127.0.0.1", port, "");
        obs.Start();
        await Until(() => obs.Media.Count == 1);
        Assert.Equal("Film", obs.Media[0].Input);
        Assert.Equal(0.25, obs.Media[0].Progress);
        await obs.SeekMediaAsync("Film", 30);
        state = "OBS_MEDIA_STATE_ENDED";
        await obs.SeekMediaAsync("Film", 12.5);
        Assert.Equal(["SetMediaInputCursor 30000", "TriggerMediaInputAction OBS_WEBSOCKET_MEDIA_INPUT_ACTION_RESTART", "SetMediaInputCursor 12500"], asked);
    }
}
