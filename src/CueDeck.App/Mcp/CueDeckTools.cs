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
        "Fields use the show file's camelCase names. Common: name, notes, plannedTime (\"11:07\" or \"11:07–11:22\"; empty uses a time at the start of the notes), preWait, postWait (seconds), " +
        "continue (DoNotContinue | AutoContinue | AutoFollow). " +
        "audio: filePath, outputDevice, volumeDb, fadeIn, fadeOut, loop, startTrim, endTrim. " +
        "playlist (plays a folder of audio files in name order): folder, loop, shuffle, outputDevice, volumeDb, fadeIn. " +
        "fade: targetNumber, targetVolumeDb, fadeTime, stopAtEnd. stop: targetNumber (omit for all), fadeTime. " +
        "wait: waitTime. obs: connection, action (SetProgramScene | SetPreviewScene | StudioTransition | ShowSource | HideSource | " +
        "MuteInput | UnmuteInput | SetInputVolume | RestartMedia | PlayMedia | PauseMedia | SeekMedia | StartStream | StopStream | StartRecord | StopRecord), sceneName, sourceName, volumeDb, mediaTime (seconds, for SeekMedia). " +
        "atem: connection, action (CutToProgram | SetPreview | Cut | Auto | SetAux), source (int: 1-8 inputs, 1000 bars, 3010 MP1), mixEffect, aux (from 1, for SetAux). " +
        "song: connection, action (ShowSong | GoToNumber | NextSlide | PreviousSlide | NextSetlistSong | PreviousSetlistSong | " +
        "LoadSetlist | Blank | Unblank | Clear), songId, songTitle, slide, collection, songNumber, setlistName. " +
        "light: connection, action (Go | Activate | Release | SetLevel | FadeLevel | FlashOn | FlashOff | JumpToCue | Pause | Back), playback, level (percent), fadeTime, fadeFrom, cueNumber. " +
        "group: mode (PlayAll | StepThrough), collapsed. " +
        "preset: preset (name of a saved preset), values (object filling the preset's blanks, e.g. {\"scene\":\"Quiz\"}). " +
        "Any cue: category (name of a category, empty for none; children take their group's category).";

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
            ["openPlan"] = vm.ActivePlan?.Name,
            ["plans"] = new JsonArray(vm.Show.Plans.Select(DescribePlan).ToArray()),
            ["presets"] = new JsonArray(vm.Show.Presets.Select(DescribePreset).ToArray()),
            ["categories"] = new JsonArray(vm.Show.Categories.Select(c => (JsonNode)new JsonObject { ["name"] = c.Name, ["color"] = c.Color }).ToArray()),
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
        [Description("Cue type: audio, playlist, fade, stop, wait, group, memo, obs, atem, song, light or preset.")] string type,
        [Description("Cue settings as a JSON object, e.g. {\"name\":\"Walk-in\",\"filePath\":\"media/walkin.wav\",\"loop\":true}.")] JsonObject? fields = null,
        [Description("Put the new cue after the cue with this number. Omit to add at the end.")] string? after = null,
        [Description("Put the new cue inside the group with this number.")] string? intoGroup = null) => Edit(() =>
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

        vm.Show.ResolveTargets();
        vm.StructureChanged();
        return Describe(cue).ToJsonString(Pretty);
    });

    [McpServerTool(Name = "update_cue"), Description("Changes settings of an existing cue; fields not given stay as they are. " + FieldsHelp)]
    public Task<string> UpdateCue(
        [Description("Number of the cue to change.")] string number,
        [Description("Settings to change, as a JSON object.")] JsonObject fields) => Edit(() =>
    {
        var cue = Find(number) ?? throw new ArgumentException($"No cue numbered {number}.");
        var json = JsonSerializer.SerializeToNode<Cue>(cue, ShowFile.Options)!.AsObject();
        foreach (var (key, value) in fields)
            if (key is not ("type" or "targetNumber" or "preset" or "values" or "category")) json[key] = value?.DeepClone();
        ApplyReferences(json, fields);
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
    public Task<string> DuplicateCue([Description("Number of the cue to copy.")] string number) => Edit(() =>
    {
        var cue = Find(number) ?? throw new ArgumentException($"No cue numbered {number}.");
        var copy = CueCloner.Duplicate(vm.Show, cue);
        vm.StructureChanged();
        return Describe(copy).ToJsonString(Pretty);
    });

    [McpServerTool(Name = "delete_cue"), Description("Deletes a cue (and everything inside it, for a group).")]
    public Task<string> DeleteCue([Description("Number of the cue to delete.")] string number) => Edit(() =>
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
        [Description("Number of the cue it goes after. Empty moves it to the top of the list.")] string? after = null) => Edit(() =>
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

    [McpServerTool(Name = "save_preset"), Description("Creates a preset, or replaces the actions of the preset with this name; every preset cue using it changes too. " +
        "All actions fire together when a preset cue runs. Text fields (name, sceneName, sourceName, setlistName, songNumber, cueNumber) may hold blanks such as {scene}, filled in by each preset cue's values.")]
    public Task<string> SavePreset(
        [Description("Preset name.")] string name,
        [Description("Actions as a JSON array of cue objects, each with type and its fields, e.g. [{\"type\":\"obs\",\"connection\":\"OBS Films\",\"sceneName\":\"{scene}\"}].")] JsonArray actions) => Edit(() =>
    {
        var built = actions.OfType<JsonObject>().Select(a =>
            Build(a["type"]?.ToString() ?? throw new ArgumentException("Every action needs a type."), a)).ToList();
        if (built.Count == 0) throw new ArgumentException("Give at least one action.");
        if (PresetExpander.HasNestedPreset(built)) throw new ArgumentException("A preset cannot contain another preset.");
        var preset = vm.Show.Presets.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (preset is null) vm.Show.Presets.Add(preset = new Preset { Name = name });
        if (vm.SelectedPreset == preset) vm.SelectedPreset = null;
        preset.Cues.Clear();
        foreach (var c in built) preset.Cues.Add(c);
        vm.Show.ResolveTargets();
        foreach (var c in vm.Show.AllCues().OfType<PresetCue>().Where(c => c.Preset == preset)) c.SyncValues();
        vm.StructureChanged();
        return DescribePreset(preset).ToJsonString(Pretty);
    });

    [McpServerTool(Name = "delete_preset"), Description("Deletes a preset that no cue uses.")]
    public Task<string> DeletePreset([Description("Preset name.")] string name) => Edit(() =>
    {
        var preset = FindPreset(name);
        var used = vm.Show.AllCues().OfType<PresetCue>().Where(c => c.PresetId == preset.Id).Select(c => c.Number).ToList();
        if (used.Count > 0) throw new ArgumentException($"Cues {string.Join(", ", used)} use this preset.");
        if (vm.SelectedPreset == preset) vm.SelectedPreset = null;
        vm.Show.Presets.Remove(preset);
        vm.StructureChanged();
        return $"Deleted preset {preset.Name}.";
    });

    [McpServerTool(Name = "save_category"), Description("Creates a category or changes its colour. Rows of cues in the category show the colour.")]
    public Task<string> SaveCategory(
        [Description("Category name, e.g. Song or Film.")] string name,
        [Description("Colour as #RRGGBB.")] string color) => Edit(() =>
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(color, "^#[0-9A-Fa-f]{6}$")) throw new ArgumentException("Give the colour as #RRGGBB.");
        var category = vm.Show.Categories.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (category is null) vm.Show.Categories.Add(category = new Category { Name = name });
        category.Color = color;
        vm.IsDirty = true;
        return $"Saved category {category.Name}.";
    });

    [McpServerTool(Name = "save_plan"), Description("Creates a plan, such as a rehearsal, or replaces the one with this name. A plan is another running order over the show's own cues; it copies nothing.")]
    public Task<string> SavePlan(
        [Description("Plan name.")] string name,
        [Description("Lines in order, as a JSON array. Item: {\"name\":\"Band\",\"time\":\"16:10–16:30\",\"notes\":\"\",\"cues\":[\"4.2\"]}, where cues are cue numbers and may be left out. Heading: {\"heading\":\"Children\"}.")] JsonArray items) => Edit(() =>
    {
        var entries = items.OfType<JsonObject>().Select(i => i["heading"] is { } h
            ? new PlanEntry { IsHeading = true, Name = h.ToString() }
            : new PlanEntry
            {
                Name = i["name"]?.ToString() ?? "", PlannedTime = i["time"]?.ToString() ?? "", Notes = i["notes"]?.ToString() ?? "",
                Cues = (i["cues"] as JsonArray ?? []).Select(n => (Find(n!.ToString()) ?? throw new ArgumentException($"No cue numbered {n}.")).Id).ToList(),
            }).ToList();
        // A group brings the cues inside it, so those count as well.
        var all = Show.Walk(entries.SelectMany(e => e.Cues).Select(id => vm.Show.Find(id)!)).ToList();
        if (all.Distinct().Count() != all.Count) throw new ArgumentException("A cue can be in a plan only once, alone or inside its group.");
        var plan = vm.Show.Plans.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (plan is null) vm.Show.Plans.Add(plan = new RunPlan { Name = name });
        plan.Entries.Clear();
        foreach (var e in entries) plan.Entries.Add(e);
        vm.StructureChanged();
        return DescribePlan(plan).ToJsonString(Pretty);
    });

    [McpServerTool(Name = "open_plan"), Description("Shows a plan in the cue list. Leave the name empty for the full show. Timing starts again.")]
    public Task<string> OpenPlan([Description("Plan name, or empty.")] string name = "") => OnUi(() =>
    {
        if (vm.IsLocked) throw new InvalidOperationException("The show is locked. The operator MUST unlock it in CueDeck first.");
        vm.OpenPlan(name.Length == 0 ? null : vm.Show.Plans.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"No plan named {name}."));
        return name.Length == 0 ? "The full show is open." : $"{name} is open.";
    });

    [McpServerTool(Name = "jump"), Description("Moves a playing audio cue to a time. 0 restarts it. A cue that is not playing starts from that time.")]
    public Task<string> Jump(
        [Description("Cue number.")] string number,
        [Description("Seconds from the start of the cue.")] double seconds) => OnUi(() =>
    {
        if (vm.IsPlanning) throw new InvalidOperationException("CueDeck is in planning mode; GO is off.");
        var cue = Find(number) ?? throw new ArgumentException($"No cue numbered {number}.");
        if (!vm.Engine.Seek(cue, seconds)) vm.Engine.GoFrom(cue, seconds);
        return $"Cue {number} plays from {seconds} s.";
    });

    [McpServerTool(Name = "renumber"), Description("Renumbers all cues 1, 2, 3… with children as 3.1, 3.2.")]
    public Task<string> Renumber() => Edit(() =>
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
        if (number is not null) vm.StandBy(Find(number) ?? throw new ArgumentException($"No cue numbered {number}."));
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
            if (key is not ("type" or "targetNumber" or "children" or "preset" or "values" or "category")) json[key] = value?.DeepClone();
        ApplyReferences(json, fields);
        if (fields["targetNumber"] is { } t) json["targetId"] = TargetId(t);
        var cue = JsonSerializer.Deserialize<Cue>(json.ToJsonString(), ShowFile.Options)
                  ?? throw new ArgumentException($"Could not build a {type} cue.");
        vm.Show.ResolveTargets();
        if (cue is TargetedCue tc && tc.TargetId is { } id) tc.Target = vm.Show.Find(id);
        ProbeAudio(cue);
        return cue;
    }

    private Preset FindPreset(string name) =>
        vm.Show.Presets.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"No preset named {name}.");

    // Names stand in for ids in tool calls, like targetNumber does.
    private void ApplyReferences(JsonObject json, JsonObject fields)
    {
        if (fields["preset"] is { } p) json["presetId"] = FindPreset(p.ToString()).Id.ToString();
        if (fields["values"] is JsonObject values)
            json["values"] = new JsonArray(values.Select(v => (JsonNode)new JsonObject { ["name"] = v.Key, ["value"] = v.Value?.ToString() ?? "" }).ToArray());
        if (fields.ContainsKey("category"))
        {
            var name = fields["category"]?.ToString() ?? "";
            json["categoryId"] = name.Length == 0 ? null
                : (vm.Show.Categories.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                   ?? throw new ArgumentException($"No category named {name}. Create it with save_category.")).Id.ToString();
        }
    }

    private JsonNode DescribePlan(RunPlan p) => new JsonObject
    {
        ["name"] = p.Name,
        ["items"] = new JsonArray(p.Entries.Select(e => (JsonNode)(e.IsHeading ? new JsonObject { ["heading"] = e.Name } : new JsonObject
        {
            ["name"] = e.Name, ["time"] = e.PlannedTime, ["notes"] = e.Notes,
            ["cues"] = new JsonArray(e.Cues.Select(id => (JsonNode?)vm.Show.Find(id)?.Number).ToArray()),
        })).ToArray()),
    };

    private static JsonNode DescribePreset(Preset p) => new JsonObject
    {
        ["name"] = p.Name,
        ["blanks"] = new JsonArray(p.Blanks().Select(b => (JsonNode)b).ToArray()),
        ["actions"] = new JsonArray(p.Cues.Select(Describe).ToArray()),
    };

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
        if (c.Warning is not null) node["warning"] = c.Warning;
        if (c is TargetedCue { Target: { } target }) { node.Remove("targetId"); node["targetNumber"] = target.Number; }
        node.Remove("categoryId");
        if (c.Category is not null) node["category"] = c.Category.Name;
        if (c is PresetCue pc)
        {
            node.Remove("presetId");
            node["preset"] = pc.Preset?.Name;
            node["values"] = new JsonObject(pc.Values.Select(v => KeyValuePair.Create(v.Name, (JsonNode?)v.Value)));
        }
        if (c is GroupCue g)
        {
            node.Remove("children");
            node["children"] = new JsonArray(g.Children.Select(Describe).ToArray());
        }
        return node;
    }

    private Task<string> Edit(Func<string> work) => OnUi(() =>
        vm.BeginEdit() ? work() : throw new InvalidOperationException("The show is locked. The operator MUST unlock it in CueDeck first."));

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
