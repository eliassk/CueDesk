using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CueDeck.Core.Persistence;

namespace CueDeck.Core.Model;

/// <summary>
/// A named set of actions that fire together. Preset cues point to it, so an edit here
/// changes every place that uses it. Text fields MAY hold blanks such as {scene}.
/// </summary>
public sealed partial class Preset : ObservableObject
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [ObservableProperty] private string _name = "Preset";

    public ObservableCollection<Cue> Cues { get; set; } = [];

    /// <summary>Names of the blanks used in the actions, in order of first use.</summary>
    public IReadOnlyList<string> Blanks() => PresetExpander.Blanks(this);
}

public sealed partial class PresetValue : ObservableObject
{
    public string Name { get; set; } = "";
    [ObservableProperty] private string _value = "";
}

/// <summary>Fires a preset. It holds only the reference and the values for the preset's blanks.</summary>
public sealed partial class PresetCue : Cue
{
    [JsonIgnore] public override string Kind => "Preset";

    public Guid? PresetId { get; set; }

    [ObservableProperty][property: JsonIgnore] private Preset? _preset;

    public ObservableCollection<PresetValue> Values { get; set; } = [];

    [JsonIgnore] public override double? Duration => Preset is null ? 0 : GroupCue.Longest(Preset.Cues);

    protected override string DefaultName()
    {
        if (Preset is null) return "Preset not found";
        var values = string.Join(", ", Values.Where(v => v.Value.Length > 0).Select(v => v.Value));
        return values.Length == 0 ? Preset.Name : $"{Preset.Name}: {values}";
    }

    partial void OnPresetChanged(Preset? oldValue, Preset? newValue)
    {
        if (oldValue is not null) oldValue.PropertyChanged -= OnPresetEdited;
        if (newValue is not null)
        {
            newValue.PropertyChanged += OnPresetEdited;
            PresetId = newValue.Id;
            SyncValues();
        }
        NotifyDisplay();
    }

    private void OnPresetEdited(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => NotifyDisplay();

    /// <summary>Matches the value list to the preset's blanks. Values of kept blanks stay.</summary>
    public void SyncValues()
    {
        if (Preset is null) return;
        var blanks = Preset.Blanks();
        for (var i = Values.Count - 1; i >= 0; i--)
            if (!blanks.Contains(Values[i].Name)) Values.RemoveAt(i);
        foreach (var b in blanks)
            if (Values.All(v => v.Name != b)) Values.Add(new PresetValue { Name = b });
        foreach (var v in Values)
        {
            v.PropertyChanged -= OnPresetEdited;
            v.PropertyChanged += OnPresetEdited;
        }
        NotifyDisplay();
    }
}

public static partial class PresetExpander
{
    // Only free-text fields take blanks. File paths MUST NOT: save and export rewrite them.
    private static readonly HashSet<string> TextFields = ["name", "sceneName", "sourceName", "setlistName", "songNumber", "cueNumber"];

    [GeneratedRegex(@"\{([^{}]+)\}")]
    private static partial Regex BlankPattern();

    public static IReadOnlyList<string> Blanks(Preset preset)
    {
        var found = new List<string>();
        foreach (var cue in preset.Cues)
            Visit(ToJson(cue), text =>
            {
                foreach (Match m in BlankPattern().Matches(text))
                    if (!found.Contains(m.Groups[1].Value)) found.Add(m.Groups[1].Value);
                return text;
            });
        return found;
    }

    /// <summary>The text with the cue's values in its blanks. Null when a value is empty; its name is in <paramref name="blank"/>.</summary>
    public static string? Fill(string text, PresetCue cue, out string? blank)
    {
        string? empty = null;
        var filled = BlankPattern().Replace(text, m =>
        {
            var name = m.Groups[1].Value;
            var value = cue.Values.FirstOrDefault(v => v.Name == name)?.Value;
            if (string.IsNullOrWhiteSpace(value)) empty ??= name;
            return value ?? "";
        });
        blank = empty;
        return empty is null ? filled : null;
    }

    /// <summary>True when the cues hold a preset cue, which presets MUST NOT contain.</summary>
    public static bool HasNestedPreset(IEnumerable<Cue> cues) => Show.Walk(cues).Any(c => c is PresetCue);

    /// <summary>Copies cues with new ids. Targets inside the set follow the copies.</summary>
    public static List<Cue> Copy(IEnumerable<Cue> cues) => Copy(cues, null);

    /// <summary>Builds the actions one preset cue fires, with its blanks filled in.</summary>
    public static IReadOnlyList<Cue> Expand(Show show, PresetCue cue)
    {
        var preset = cue.Preset ?? throw new InvalidOperationException("Its preset no longer exists. Pick another one.");
        if (HasNestedPreset(preset.Cues)) throw new InvalidOperationException("A preset cannot contain another preset.");

        var copies = Copy(preset.Cues, text => Fill(text, cue, out var blank) ?? throw new InvalidOperationException($"Fill in \"{blank}\"."));

        var all = Show.Walk(copies).ToList();
        foreach (var t in all.OfType<TargetedCue>())
        {
            if (t.TargetId is not { } id) continue;
            // An empty target means "everything", so a lost one MUST fail instead.
            t.Target = all.FirstOrDefault(c => c.Id == id) ?? show.Find(id)
                ?? throw new InvalidOperationException($"The target of \"{t.Kind}\" no longer exists.");
        }
        foreach (var c in all) c.Number = cue.Number;
        return copies;
    }

    /// <summary>True when a play-all group does exactly what the preset does.</summary>
    public static bool Matches(Preset preset, GroupCue group)
    {
        if (group.Mode != GroupMode.PlayAll || group.Children.Count != preset.Cues.Count || group.Children.Count == 0) return false;
        // Targets between the actions have other ids in each copy, so such sets are never matched.
        return group.Children.Zip(preset.Cues).All(p => Essence(p.First) == Essence(p.Second));
    }

    private static string Essence(Cue cue)
    {
        var node = ToJson(cue);
        Strip(node);
        return node.ToJsonString();

        static void Strip(JsonObject n)
        {
            // These do not change what an action does inside a group.
            foreach (var key in new[] { "id", "number", "notes", "categoryId", "collapsed", "continue", "postWait" }) n.Remove(key);
            foreach (var child in n["children"] as JsonArray ?? [])
                if (child is JsonObject c) Strip(c);
        }
    }

    private static List<Cue> Copy(IEnumerable<Cue> cues, Func<string, string>? text)
    {
        var nodes = cues.Select(ToJson).ToList();
        var ids = new Dictionary<string, string>();
        foreach (var n in nodes) CueCloner.Reid(n, ids);
        foreach (var n in nodes)
        {
            CueCloner.RemapTargets(n, ids);
            if (text is not null) Visit(n, text);
        }
        return nodes.Select(n => JsonSerializer.Deserialize<Cue>(n.ToJsonString(), ShowFile.Options)!).ToList();
    }

    private static JsonObject ToJson(Cue cue) => JsonSerializer.SerializeToNode<Cue>(cue, ShowFile.Options)!.AsObject();

    private static void Visit(JsonObject cue, Func<string, string> text)
    {
        foreach (var key in TextFields)
            if (cue[key] is JsonValue v && v.TryGetValue<string>(out var s)) cue[key] = text(s);
        foreach (var child in cue["children"] as JsonArray ?? [])
            if (child is JsonObject c) Visit(c, text);
    }
}
