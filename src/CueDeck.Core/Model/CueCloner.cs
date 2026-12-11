using System.Text.Json;
using System.Text.Json.Nodes;
using CueDeck.Core.Persistence;

namespace CueDeck.Core.Model;

public static class CueCloner
{
    /// <summary>
    /// Inserts a copy of the cue right after it and returns the copy. A copied group copies its children.
    /// Targets inside the copied group point to the copies; targets outside stay as they were.
    /// </summary>
    public static Cue Duplicate(Show show, Cue original)
    {
        var list = show.ContainerOf(original) ?? throw new ArgumentException("The cue is not in this show.", nameof(original));
        var json = JsonSerializer.SerializeToNode<Cue>(original, ShowFile.Options)!.AsObject();

        var newIds = new Dictionary<string, string>();
        Reid(json, newIds);
        RemapTargets(json, newIds);

        var copy = JsonSerializer.Deserialize<Cue>(json.ToJsonString(), ShowFile.Options)!;
        list.Insert(list.IndexOf(original) + 1, copy);
        Number(copy, FreeNumber(show, original.Number));
        show.ResolveTargets();
        if (original is AudioCue a && copy is AudioCue b) b.FileLength = a.FileLength;
        return copy;
    }

    internal static void Reid(JsonObject cue, Dictionary<string, string> map)
    {
        var fresh = Guid.NewGuid().ToString();
        if (cue["id"]?.GetValue<string>() is { } old) map[old] = fresh;
        cue["id"] = fresh;
        foreach (var child in cue["children"]?.AsArray() ?? [])
            if (child is JsonObject c) Reid(c, map);
    }

    internal static void RemapTargets(JsonObject cue, Dictionary<string, string> map)
    {
        if (cue["targetId"]?.GetValue<string>() is { } t && map.TryGetValue(t, out var mapped)) cue["targetId"] = mapped;
        foreach (var child in cue["children"]?.AsArray() ?? [])
            if (child is JsonObject c) RemapTargets(c, map);
    }

    private static void Number(Cue cue, string number)
    {
        cue.Number = number;
        if (cue is GroupCue g)
            for (var i = 0; i < g.Children.Count; i++)
                Number(g.Children[i], $"{number}.{i + 1}");
    }

    /// <summary>Next unused number after the original: 5 gives 5a, then 5b; empty stays empty.</summary>
    internal static string FreeNumber(Show show, string original)
    {
        if (string.IsNullOrEmpty(original)) return "";
        var taken = show.AllCues().Select(c => c.Number).ToHashSet();
        for (var c = 'a'; c <= 'z'; c++)
            if (!taken.Contains(original + c)) return original + c;
        for (var i = 2; ; i++)
            if (!taken.Contains($"{original}-{i}")) return $"{original}-{i}";
    }
}
