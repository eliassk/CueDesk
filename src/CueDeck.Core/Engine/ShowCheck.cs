using CueDeck.Core.Audio;
using CueDeck.Core.Model;

namespace CueDeck.Core.Engine;

/// <summary>One thing to fix and the cues it stops.</summary>
public sealed record Problem(string Text, IReadOnlyList<Cue> Cues)
{
    public bool IsConnection => Text.Contains(ShowCheck.AddConnection);
    public string Count => Cues.Count == 1 ? "1 cue" : $"{Cues.Count} cues";

    public bool Equals(Problem? other) => other is not null && Text == other.Text && Cues.SequenceEqual(other.Cues);
    public override int GetHashCode() => HashCode.Combine(Text, Cues.Count);
}

/// <summary>Finds cues that would fail: missing audio, missing connections, and OBS scenes that do not exist.</summary>
public static class ShowCheck
{
    internal const string AddConnection = "Add it in the Connections tab";

    /// <summary>A planner's own mark in a name or notes for something still to decide.</summary>
    public const string Mark = "[MISSING]";

    /// <summary>Everything to fix, the problem that stops most cues first. It reads the warnings <see cref="Apply"/> left.</summary>
    public static List<Problem> Problems(Show view)
    {
        var all = view.AllCues().ToList();
        var problems = ByProblem(all.Where(c => c is not GroupCue && c.Warning is not null));
        var marked = all.Where(c => c.Name.Contains(Mark, StringComparison.OrdinalIgnoreCase) || c.Notes.Contains(Mark, StringComparison.OrdinalIgnoreCase)).ToList();
        if (marked.Count > 0) problems.Add(new Problem($"Marked {Mark} by you. Take the mark out of the name or notes when it is done", marked));
        return problems;
    }

    private static List<Problem> ByProblem(IEnumerable<Cue> cues) =>
        cues.SelectMany(c => c.Warning!.Split('\n').Select(text => (text, c)))
            .GroupBy(x => x.text, x => x.c)
            .Select(g => new Problem(g.Key, g.ToList()))
            .OrderByDescending(p => p.Cues.Count)
            .ToList();

    /// <summary>Full paths the show needs. True marks a music folder.</summary>
    public static Dictionary<string, bool> Paths(Show show)
    {
        var paths = new Dictionary<string, bool>();
        foreach (var c in show.AllCuesAndPresets())
        {
            if (c is AudioCue { FilePath.Length: > 0 } a) paths[show.ResolveMedia(a.FilePath)] = false;
            if (c is PlaylistCue { Folder.Length: > 0 } p) paths[show.ResolveMedia(p.Folder)] = true;
        }
        return paths;
    }

    /// <summary>Problem per path, only for paths that have one. It reads the disk, so run it off the UI thread.</summary>
    public static Dictionary<string, string> Probe(Dictionary<string, bool> paths)
    {
        var bad = new Dictionary<string, string>();
        foreach (var (path, isFolder) in paths)
        {
            if (!isFolder)
            {
                if (!File.Exists(path)) bad[path] = $"File not found: {Path.GetFileName(path)}";
            }
            else if (!Directory.Exists(path)) bad[path] = $"Folder not found: {Path.GetFileName(path)}";
            else if (AudioFiles.InFolder(path).Count == 0) bad[path] = $"No music in the folder {Path.GetFileName(path)}";
        }
        return bad;
    }

    /// <summary>Sets <see cref="Cue.Warning"/> on every cue. A group tells about the cues inside it.</summary>
    /// <param name="scenes">Scenes of an OBS by connection name, or null while they are unknown.</param>
    /// <param name="offline">Names of connections that are set up but not connected now.</param>
    public static void Apply(Show show, Dictionary<string, string> badPaths, Func<string, IReadOnlyList<string>?> scenes,
        IReadOnlySet<string> offline)
    {
        var obs = show.ObsConnections.Select(c => c.Name).ToList();
        var atem = show.AtemConnections.Select(c => c.Name).ToList();
        var songs = show.SongConnections.Select(c => c.Name).ToList();
        var lights = show.LightConnections.Select(c => c.Name).ToList();

        string? Check(Cue cue, PresetCue? values) => cue switch
        {
            AudioCue { FilePath: "" } => "No audio file chosen",
            AudioCue a => badPaths.GetValueOrDefault(show.ResolveMedia(a.FilePath)),
            PlaylistCue { Folder: "" } => "No music folder chosen",
            PlaylistCue p => badPaths.GetValueOrDefault(show.ResolveMedia(p.Folder)),
            ObsCue o => Link("OBS", o.Connection, obs, false) ?? CheckScene(o, values),
            AtemCue a => Link("ATEM", a.Connection, atem, true),
            SongCue s => Link("SongPresentation", s.Connection, songs, true),
            LightCue l => Link("QuickQ", l.Connection, lights, true),
            PresetCue { Preset: null } => "Its preset no longer exists",
            PresetCue p => Join(Show.Walk(p.Preset!.Cues).Select(c => Check(c, p))),
            _ => null,
        };

        // ATEM, lyrics and light cues without a name use the only connection there is.
        string? Link(string kind, string name, List<string> known, bool mayOmit)
        {
            if (mayOmit && name.Length == 0 && known.Count == 1) name = known[0];
            if (name.Length == 0) return $"No {kind} connection chosen";
            if (!known.Contains(name)) return $"{kind} connection \"{name}\" is not set up. {AddConnection}";
            return offline.Contains(name) ? $"{name} is not connected" : null;
        }

        string? CheckScene(ObsCue cue, PresetCue? values)
        {
            if (cue.Action is not (ObsAction.SetProgramScene or ObsAction.SetPreviewScene or ObsAction.ShowSource or ObsAction.HideSource))
                return null;
            var name = cue.SceneName;
            if (values is not null)
            {
                if (PresetExpander.Fill(name, values, out var blank) is not { } filled) return $"Fill in \"{blank}\"";
                name = filled;
            }
            // Each cue fills in the blanks, so inside the preset itself there is nothing to check yet.
            else if (name.Contains('{')) return null;
            if (name.Length == 0) return "No scene chosen";
            return scenes(cue.Connection) is { } known && !known.Contains(name) ? $"{cue.Connection} has no scene \"{name}\"" : null;
        }

        // Returns the cues with a problem, for the groups around them.
        List<Cue> Visit(IEnumerable<Cue> cues)
        {
            var found = new List<Cue>();
            foreach (var c in cues)
            {
                if (c is GroupCue g)
                {
                    var inside = Visit(g.Children);
                    c.Warning = Summary(inside);
                    found.AddRange(inside);
                    continue;
                }
                c.Warning = Check(c, null);
                if (c.Warning is not null) found.Add(c);
            }
            return found;
        }

        Visit(show.Cues);
        foreach (var p in show.Presets) Visit(p.Cues);
    }

    // One missing connection can stop many cues, so each problem is told once, with the cues it stops.
    private static string? Summary(List<Cue> cues)
    {
        if (cues.Count == 0) return null;
        return string.Join("\n\n", ByProblem(cues).Select(p =>
            $"{p.Text}\n{(p.Cues.Count == 1 ? "Cue" : $"{p.Count}:")} {string.Join(", ", p.Cues.Take(6).Select(c => c.Number))}"
            + (p.Cues.Count > 6 ? $" and {p.Cues.Count - 6} more" : "")));
    }

    private static string? Join(IEnumerable<string?> problems)
    {
        var text = string.Join("\n", problems.Where(p => p is not null).Distinct());
        return text.Length == 0 ? null : text;
    }
}
