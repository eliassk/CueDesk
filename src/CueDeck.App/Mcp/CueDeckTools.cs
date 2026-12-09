using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using CueDeck.App.ViewModels;
using CueDeck.Core.Model;
using CueDeck.Core.Persistence;
using ModelContextProtocol.Server;

namespace CueDeck.App.Mcp;

/// <summary>
/// MCP tools that read and edit the show open in CueDeck. Every tool runs on the UI thread,
/// so edits appear in the window at once and never race the operator.
/// </summary>
[McpServerToolType]
public sealed class CueDeckTools(MainViewModel vm)
{
    private const string FieldsHelp =
        "Fields use the show file's camelCase names. Common: name, notes, preWait, postWait (seconds), " +
        "continue (DoNotContinue | AutoContinue | AutoFollow). " +
        "audio: filePath, outputDevice, volumeDb, fadeIn, fadeOut, loop, startTrim, endTrim. " +
        "fade: targetNumber, targetVolumeDb, fadeTime, stopAtEnd. stop: targetNumber (omit for all), fadeTime. " +
        "wait: waitTime. obs: connection, action (SetProgramScene | SetPreviewScene | StudioTransition | ShowSource | HideSource | " +
        "MuteInput | UnmuteInput | SetInputVolume | StartStream | StopStream | StartRecord | StopRecord), sceneName, sourceName, volumeDb. " +
        "atem: connection, action (CutToProgram | SetPreview | Cut | Auto), source (int: 1-8 inputs, 1000 bars, 3010 MP1), mixEffect. " +
        "song: connection, action (ShowSong | GoToNumber | NextSlide | PreviousSlide | NextSetlistSong | PreviousSetlistSong | " +
        "LoadSetlist | Blank | Unblank | Clear), songId, songTitle, slide, collection, songNumber, setlistName. " +
        "light: connection, action (Go | Activate | Release | SetLevel | Pause | Back), playback, level (percent).";

    [McpServerTool(Name = "get_show"), Description("Returns the open show: every cue with its number, type and settings, plus the OBS, ATEM, SongPresentation and QuickQ connections and the cue on standby.")]
    public Task<string> GetShow() => OnUi(() =>
    {
        var cues = new JsonArray();
        foreach (var c in vm.Show.Cues) cues.Add(Describe(c));
        var result = new JsonObject
        {
            ["name"] = vm.Show.Name,
            ["path"] = vm.ShowPath,
            ["standby"] = vm.SelectedCue?.Number,
            ["cues"] = cues,
            ["obs"] = new JsonArray(vm.Connections.Obs.Select(o => (JsonNode)new JsonObject
            {
                ["name"] = o.Name, ["status"] = o.Status.ToString(), ["scenes"] = new JsonArray(o.Scenes.Select(s => (JsonNode)s).ToArray()),
            }).ToArray()),
            ["atem"] = new JsonArray(vm.Show.AtemConnections.Select(a => (JsonNode)a.Name).ToArray()),
            ["songPresentation"] = new JsonArray(vm.Show.SongConnections.Select(s => (JsonNode)s.Name).ToArray()),
            ["quickq"] = new JsonArray(vm.Show.LightConnections.Select(l => (JsonNode)l.Name).ToArray()),
            ["audioOutputs"] = new JsonArray(vm.AudioDevices.Select(d => (JsonNode)new JsonObject { ["id"] = d.Id, ["name"] = d.Name }).ToArray()),
        };
        return result.ToJsonString(Pretty);
    });

    [McpServerTool(Name = "find_songs"), Description("Searches the SongPresentation library by title, number or collection. Use the returned id as songId in a song cue.")]
    public Task<string> FindSongs([Description("Text to look for. Empty lists the first 50 songs.")] string query = "") => OnUi(() =>
    {
        var hits = Converters.Shared.Songs
            .Where(s => query.Length == 0 || s.Display.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Take(50)
            .Select(s => (JsonNode)new JsonObject { ["id"] = s.Id, ["title"] = s.Title, ["collection"] = s.Collection, ["number"] = s.Number });
        return new JsonArray(hits.ToArray()).ToJsonString(Pretty);
    });

    [McpServerTool(Name = "add_cue"), Description("Adds a cue and returns it. " + FieldsHelp)]
    public Task<string> AddCue(
        [Description("Cue type: audio, fade, stop, wait, group, memo, obs, atem, song or light.")] string type,
        [Description("Cue settings as a JSON object, e.g. {\"name\":\"Walk-in\",\"filePath\":\"media/walkin.wav\",\"loop\":true}.")] JsonObject? fields = null,
        [Description("Put the new cue after the cue with this number. Omit to add at the end.")] string? after = null,
        [Description("Put the new cue inside the group with this number.")] string? intoGroup = null) => OnUi(() =>
    {
        var cue = Build(type, fields ?? []);
        if (intoGroup is not null)
        {
            if (Find(intoGroup) is not GroupCue g) throw new ArgumentException($"No group cue numbered {intoGroup}.");
            g.Children.Add(cue);
        }
        else if (after is not null && Find(after) is { } anchor && vm.Show.ContainerOf(anchor) is { } list)
            list.Insert(list.IndexOf(anchor) + 1, cue);
        else
            vm.Show.Cues.Add(cue);

        vm.StructureChanged();
        return Describe(cue).ToJsonString(Pretty);
    });

    [McpServerTool(Name = "update_cue"), Description("Changes settings of an existing cue; fields not given stay as they are. " + FieldsHelp)]
    public Task<string> UpdateCue(
        [Description("Number of the cue to change.")] string number,
        [Description("Settings to change, as a JSON object.")] JsonObject fields) => OnUi(() =>
    {
        var cue = Find(number) ?? throw new ArgumentException($"No cue numbered {number}.");
        var json = JsonSerializer.SerializeToNode<Cue>(cue, ShowFile.Options)!.AsObject();
        foreach (var (key, value) in fields)
            if (key != "type" && key != "targetNumber") json[key] = value?.DeepClone();
        if (fields["targetNumber"] is { } t) json["targetId"] = TargetId(t);

        var updated = JsonSerializer.Deserialize<Cue>(json.ToJsonString(), ShowFile.Options)!;
        var list = vm.Show.ContainerOf(cue)!;
        var wasStandby = vm.SelectedCue == cue;
        list[list.IndexOf(cue)] = updated;
        vm.Show.ResolveTargets();
        ProbeAudio(updated);
        vm.StructureChanged();
        if (wasStandby) vm.SelectedCue = updated;
        return Describe(updated).ToJsonString(Pretty);
    });

    [McpServerTool(Name = "duplicate_cue"), Description("Copies a cue (a group with everything inside it) to just after the original and returns the copy. The copy gets the next free number, e.g. 5a.")]
    public Task<string> DuplicateCue([Description("Number of the cue to copy.")] string number) => OnUi(() =>
    {
        var cue = Find(number) ?? throw new ArgumentException($"No cue numbered {number}.");
        var copy = CueCloner.Duplicate(vm.Show, cue);
        vm.StructureChanged();
        return Describe(copy).ToJsonString(Pretty);
    });

    [McpServerTool(Name = "delete_cue"), Description("Deletes a cue (and everything inside it, for a group).")]
    public Task<string> DeleteCue([Description("Number of the cue to delete.")] string number) => OnUi(() =>
    {
        var cue = Find(number) ?? throw new ArgumentException($"No cue numbered {number}.");
        vm.Show.ContainerOf(cue)!.Remove(cue);
        foreach (var t in vm.Show.AllCues().OfType<TargetedCue>().Where(t => t.Target == cue)) t.Target = null;
        vm.StructureChanged();
        return $"Deleted cue {number}.";
    });

    [McpServerTool(Name = "move_cue"), Description("Moves a cue to just after another cue, or to the top with after empty.")]
    public Task<string> MoveCue(
        [Description("Number of the cue to move.")] string number,
        [Description("Number of the cue it goes after. Empty moves it to the top of the list.")] string? after = null) => OnUi(() =>
    {
        var cue = Find(number) ?? throw new ArgumentException($"No cue numbered {number}.");
        vm.Show.ContainerOf(cue)!.Remove(cue);
        if (string.IsNullOrEmpty(after)) vm.Show.Cues.Insert(0, cue);
        else
        {
            var anchor = Find(after) ?? throw new ArgumentException($"No cue numbered {after}.");
            var list = vm.Show.ContainerOf(anchor)!;
            list.Insert(list.IndexOf(anchor) + 1, cue);
        }
        vm.StructureChanged();
        return $"Moved cue {number}.";
    });

    [McpServerTool(Name = "renumber"), Description("Renumbers all cues 1, 2, 3… with children as 3.1, 3.2.")]
    public Task<string> Renumber() => OnUi(() =>
    {
        vm.Show.Renumber();
        vm.IsDirty = true;
        return "Renumbered.";
    });

    [McpServerTool(Name = "save_show"), Description("Saves the show to its file. Fails if the show was never saved; the operator MUST save it once from the app first.")]
    public Task<string> SaveShow() => OnUi(() =>
    {
        if (vm.ShowPath is null) throw new InvalidOperationException("The show has no file yet. Save it once from CueDeck.");
        vm.Save(vm.ShowPath);
        return $"Saved {vm.ShowPath}.";
    });

    [McpServerTool(Name = "go"), Description("Fires a cue like pressing GO, for rehearsal. Without a number it fires the standby cue.")]
    public Task<string> Go([Description("Cue number to put on standby and fire.")] string? number = null) => OnUi(() =>
    {
        if (vm.IsPlanning) throw new InvalidOperationException("CueDeck is in planning mode; GO is off.");
        if (number is not null) vm.SelectedCue = Find(number) ?? throw new ArgumentException($"No cue numbered {number}.");
        var fired = vm.SelectedCue?.Number ?? throw new InvalidOperationException("No cue on standby.");
        vm.GoCommand.Execute(null);
        return $"Fired cue {fired}.";
    });

    [McpServerTool(Name = "stop_all"), Description("Stops every running cue at once.")]
    public Task<string> StopAll() => OnUi(() =>
    {
        vm.StopAllCommand.Execute(null);
        return "Stopped all.";
    });

    // ---- helpers ----

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    private Cue? Find(string number) => vm.Show.AllCues().FirstOrDefault(c => c.Number == number);

    private string? TargetId(JsonNode t)
    {
        var n = t.ToString();
        return n.Length == 0 ? null : (Find(n) ?? throw new ArgumentException($"No target cue numbered {n}.")).Id.ToString();
    }

    private Cue Build(string type, JsonObject fields)
    {
        var json = new JsonObject { ["type"] = type.ToLowerInvariant() };
        foreach (var (key, value) in fields)
            if (key != "type" && key != "targetNumber" && key != "children") json[key] = value?.DeepClone();
        if (fields["targetNumber"] is { } t) json["targetId"] = TargetId(t);
        var cue = JsonSerializer.Deserialize<Cue>(json.ToJsonString(), ShowFile.Options)
                  ?? throw new ArgumentException($"Could not build a {type} cue.");
        vm.Show.ResolveTargets();
        if (cue is TargetedCue tc && tc.TargetId is { } id) tc.Target = vm.Show.Find(id);
        ProbeAudio(cue);
        return cue;
    }

    private void ProbeAudio(Cue cue)
    {
        if (cue is not AudioCue { FilePath.Length: > 0 } a) return;
        var full = vm.Show.ResolveMedia(a.FilePath);
        _ = Task.Run(() => CueDeck.Core.Audio.AudioFiles.ProbeLength(full))
            .ContinueWith(t => Dispatcher.UIThread.Post(() => a.FileLength = t.Result), TaskScheduler.Default);
    }

    private static JsonNode Describe(Cue c)
    {
        var node = JsonSerializer.SerializeToNode<Cue>(c, ShowFile.Options)!.AsObject();
        node.Remove("id");
        node["displayName"] = c.DisplayName;
        node["state"] = c.State.ToString();
        if (c.Error is not null) node["error"] = c.Error;
        if (c is TargetedCue { Target: { } target }) { node.Remove("targetId"); node["targetNumber"] = target.Number; }
        if (c is GroupCue g)
        {
            node.Remove("children");
            node["children"] = new JsonArray(g.Children.Select(Describe).ToArray());
        }
        return node;
    }

    private static async Task<string> OnUi(Func<string> work)
    {
        try
        {
            return await Dispatcher.UIThread.InvokeAsync(work);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or JsonException)
        {
            // MCP clients show this text to the model so it can correct the call.
            return $"Error: {ex.Message}";
        }
    }
}
