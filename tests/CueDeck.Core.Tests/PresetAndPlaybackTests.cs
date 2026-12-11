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
