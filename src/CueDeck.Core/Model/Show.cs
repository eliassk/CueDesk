using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CueDeck.Core.Model;

public sealed class Show
{
    public int FormatVersion { get; set; } = 1;
    public string Name { get; set; } = "Untitled show";
    public ObservableCollection<Cue> Cues { get; set; } = [];
    public ObservableCollection<ObsConnectionConfig> ObsConnections { get; set; } = [];
    public ObservableCollection<AtemConnectionConfig> AtemConnections { get; set; } = [];
    public ObservableCollection<SongConnectionConfig> SongConnections { get; set; } = [];
    public ObservableCollection<LightConnectionConfig> LightConnections { get; set; } = [];
    public ObservableCollection<Preset> Presets { get; set; } = [];
    public ObservableCollection<Category> Categories { get; set; } = new(Category.Defaults());
    public ObservableCollection<RunPlan> Plans { get; set; } = [];
    public double PanicFadeSeconds { get; set; } = 1.5;

    /// <summary>Folder of the show file. Relative media paths resolve against it.</summary>
    [JsonIgnore] public string? BaseDirectory { get; set; }

    public IEnumerable<Cue> AllCues() => Walk(Cues);

    /// <summary>The cue list plus the actions inside presets. Use it for media files and targets.</summary>
    public IEnumerable<Cue> AllCuesAndPresets() => AllCues().Concat(Presets.SelectMany(p => Walk(p.Cues)));

    /// <summary>The cues and everything inside their groups, in list order.</summary>
    public static IEnumerable<Cue> Walk(IEnumerable<Cue> cues)
    {
        foreach (var c in cues)
        {
            yield return c;
            if (c is GroupCue g)
                foreach (var child in Walk(g.Children))
                    yield return child;
        }
    }

    public Cue? Find(Guid id) => AllCues().FirstOrDefault(c => c.Id == id);

    /// <summary>The group that directly contains the cue, or null at the top level.</summary>
    public GroupCue? ParentOf(Cue cue) => AllCues().OfType<GroupCue>().FirstOrDefault(g => g.Children.Contains(cue));

    /// <summary>True when the cue or a group around it is switched off.</summary>
    public bool IsSkipped(Cue cue)
    {
        for (Cue? at = cue; at is not null; at = ParentOf(at))
            if (at.Disabled) return true;
        return false;
    }

    /// <summary>The list that directly contains the cue: the show's top level or a group's children.</summary>
    public IList<Cue>? ContainerOf(Cue cue)
    {
        if (Cues.Contains(cue)) return Cues;
        return AllCues().OfType<GroupCue>().FirstOrDefault(g => g.Children.Contains(cue))?.Children;
    }

    public string ResolveMedia(string path) =>
        Path.IsPathRooted(path) || BaseDirectory is null ? path : Path.GetFullPath(Path.Combine(BaseDirectory, path));

    public void ResolveTargets()
    {
        foreach (var t in AllCuesAndPresets().OfType<TargetedCue>())
            if (t.TargetId is { } id)
                t.Target = AllCuesAndPresets().FirstOrDefault(c => c.Id == id);
        foreach (var c in AllCues())
            c.Category = c.CategoryId is { } category ? Categories.FirstOrDefault(x => x.Id == category) : null;
        foreach (var p in AllCues().OfType<PresetCue>())
            if (p.PresetId is { } id)
                p.Preset = Presets.FirstOrDefault(x => x.Id == id);
    }

    /// <summary>Renumbers top-level cues 1..n and children as parent.n.</summary>
    public void Renumber()
    {
        void Number(IList<Cue> list, string prefix)
        {
            for (var i = 0; i < list.Count; i++)
            {
                list[i].Number = prefix + (i + 1);
                if (list[i] is GroupCue g) Number(g.Children, list[i].Number + ".");
            }
        }
        Number(Cues, "");
    }
}

public sealed partial class ObsConnectionConfig : ObservableObject
{
    [ObservableProperty] private string _name = "OBS";
    [ObservableProperty] private string _host = "127.0.0.1";
    [ObservableProperty] private int _port = 4455;

    /// <summary>Kept in the local secret store, never in the show file.</summary>
    [ObservableProperty][property: JsonIgnore] private string _password = "";
}

public sealed partial class AtemConnectionConfig : ObservableObject
{
    [ObservableProperty] private string _name = "ATEM";
    [ObservableProperty] private string _host = "192.168.10.240";
}

public sealed partial class SongConnectionConfig : ObservableObject
{
    [ObservableProperty] private string _name = "Lyrics";
    [ObservableProperty] private string _host = "127.0.0.1";
    [ObservableProperty] private int _port = 4000;
}

public sealed partial class LightConnectionConfig : ObservableObject
{
    [ObservableProperty] private string _name = "QuickQ";
    [ObservableProperty] private string _host = "192.168.1.50";
    [ObservableProperty] private LightProtocol _protocol = LightProtocol.Osc;
}

/// <summary>Known ATEM Television Studio HD sources. Names update from the switcher when connected.</summary>
public static class AtemSources
{
    public static IReadOnlyList<int> TelevisionStudioHd { get; } =
        [0, 1, 2, 3, 4, 5, 6, 7, 8, 1000, 2001, 2002, 3010, 3020];

    private static readonly ConcurrentDictionary<int, string> Names = new()
    {
        [0] = "Black", [1000] = "Color bars", [2001] = "Color 1", [2002] = "Color 2",
        [3010] = "Media player 1", [3020] = "Media player 2",
    };

    public static event Action? NamesChanged;

    public static string NameOf(int id) => Names.TryGetValue(id, out var n) ? n : $"Input {id}";

    public static void SetName(int id, string name)
    {
        Names[id] = name;
        NamesChanged?.Invoke();
    }
}
