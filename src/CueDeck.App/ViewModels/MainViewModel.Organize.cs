using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CueDeck.Core.Control;
using CueDeck.Core.Engine;
using CueDeck.Core.Model;

namespace CueDeck.App.ViewModels;

// Presets, categories, folding, and moving around in what is playing.
public sealed partial class MainViewModel
{
    /// <summary>Every cue in list order, also those hidden in folded groups.</summary>
    private IReadOnlyList<Cue> _allRows = [];

    private List<GroupCue> Ancestors(Cue cue)
    {
        var path = new List<GroupCue>();
        for (var at = cue; View.AllCues().OfType<GroupCue>().FirstOrDefault(g => g.Children.Contains(at)) is { } parent; at = parent)
            path.Insert(0, parent);
        return path;
    }

    // ---- What the next GO does ----

    /// <summary>Plain words for the standby panel: what Space plays, and where standby goes after it.</summary>
    [ObservableProperty] private string _goPlays = "";
    [ObservableProperty] private string _goThen = "";

    private void ShowNextGo()
    {
        var fired = SelectedCue is null or PlanItemCue ? [] : Engine.CuesOnGo(SelectedCue);
        var next = SelectedCue is null ? null : NextStandby(SelectedCue);
        var marked = fired.SelectMany(c => Show.Walk([c])).ToHashSet();
        foreach (var c in _allRows.Union(Show.AllCues()))
        {
            c.PlaysOnGo = marked.Contains(c);
            c.IsAfterGo = c == next;
        }

        static string Label(Cue c) => c is GroupCue { Children.Count: > 0 } g
            ? $"{c.Number} {c.DisplayName} ({g.Children.Count} at once)" : $"{c.Number} {c.DisplayName}";
        GoPlays = SelectedCue is null ? ""
            : SelectedCue is PlanItemCue item ? item.IsHeading ? "Space moves to the first item" : $"Space starts the clock of {item.DisplayName}, without playing anything"
            : "Space plays: " + string.Join("  ·  ", fired.Select(Label));
        GoThen = SelectedCue is null ? "" : next is null ? "Then: end of the list" : $"Then waits at: {next.Number} {next.DisplayName}";
    }

    // ---- Claude (MCP) ----

    private Mcp.McpHost? _mcp;

    [ObservableProperty] private bool _isMcpOnNetwork;

    /// <summary>Starts the MCP server the way it was left last time.</summary>
    public void AttachMcp(Mcp.McpHost mcp)
    {
        // Set before _mcp, so the change handler does not restart the server.
        IsMcpOnNetwork = mcp.OnNetwork;
        _mcp = mcp;
        _ = StartMcpAsync(mcp.StartAsync());
    }

    partial void OnIsMcpOnNetworkChanged(bool value)
    {
        if (_mcp is not null) _ = StartMcpAsync(_mcp.RestartAsync(value));
    }

    private async Task StartMcpAsync(Task start)
    {
        try
        {
            await start;
            McpStatus = $"MCP {_mcp!.Url}";
        }
        catch (Exception ex)
        {
            McpStatus = $"MCP off: {ex.Message}";
        }
    }

    // ---- Plan page for colleagues ----

    /// <summary>Cue of the last GO. Cues played from their row button do not move the plan.</summary>
    public Cue? LastFired { get; private set; }

    private Plan.PlanHost? _plan;

    /// <summary>The page's address while it is on, else null.</summary>
    [ObservableProperty] private string? _planUrl;
    [ObservableProperty] private bool _isPlanShared;

    /// <summary>Turns the page on again after a restart, so a link already sent keeps working.</summary>
    public void ResumePlanPage()
    {
        _plan = new Plan.PlanHost(this);
        if (_plan.WasEnabled) IsPlanShared = true;
    }

    async partial void OnIsPlanSharedChanged(bool value)
    {
        if (_plan is null) return;
        try
        {
            if (value)
            {
                await _plan.StartAsync();
                PlanUrl = _plan.Url;
            }
            else
            {
                await _plan.StopAsync();
                PlanUrl = null;
            }
        }
        catch (Exception ex)
        {
            PlanUrl = null;
            StatusText = $"Could not share the plan: {ex.Message}";
        }
    }

    /// <summary>Opens the projector page in the browser. It needs the plan page, so that goes on too.</summary>
    [RelayCommand]
    private async Task OpenScreen()
    {
        if (_plan is null) return;
        try
        {
            await _plan.StartAsync();
            IsPlanShared = true;
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_plan.ScreenUrl) { UseShellExecute = true });
            StatusText = "Opened the big screen in the browser";
        }
        catch (Exception ex)
        {
            StatusText = $"Could not open the big screen: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task CopyPlanUrl()
    {
        if (PlanUrl is null || _top?.Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(PlanUrl);
        StatusText = "Copied the plan address";
    }

    // ---- Warnings ----

    private bool _checking;

    private async Task CheckShowAsync()
    {
        // A slow network drive MUST NOT stack up checks.
        if (_checking) return;
        _checking = true;
        // Edits to continue and group modes change what GO plays.
        ShowNextGo();
        try
        {
            var show = Show;
            var paths = ShowCheck.Paths(show);
            var bad = await Task.Run(() => ShowCheck.Probe(paths));
            if (show != Show) return;
            ShowCheck.Apply(show, bad, name =>
                Connections.Obs.FirstOrDefault(o => o.Name == name) is { Status: LinkStatus.Connected, Scenes.Count: > 0 } obs ? obs.Scenes : null,
                OfflineLinks());
            ShowProblems();
        }
        catch (Exception ex)
        {
            StatusText = $"Could not check the show: {ex.Message}";
        }
        finally
        {
            _checking = false;
        }
    }

    // Planning mode disconnects everything on purpose. QuickQ never answers, so its state is unknown.
    private HashSet<string> OfflineLinks() => IsPlanning ? [] :
    [
        .. Connections.Obs.Where(c => c.Status != LinkStatus.Connected).Select(c => c.Name),
        .. Connections.Atem.Where(c => c.Status != LinkStatus.Connected).Select(c => c.Name),
        .. Connections.Songs.Where(c => c.Status != LinkStatus.Connected).Select(c => c.Name),
    ];

    // ---- Folding ----

    // Rows change in place here: clearing the list would drop the selection.
    private void Reveal(Cue cue)
    {
        if (Rows.Contains(cue)) return;
        foreach (var g in Ancestors(cue).Where(g => g.Collapsed)) Unfold(g);
    }

    private void Unfold(GroupCue group)
    {
        group.Collapsed = false;
        var at = Rows.IndexOf(group);
        if (at < 0) return;
        void Add(IEnumerable<Cue> cues, int depth)
        {
            foreach (var c in cues)
            {
                c.Depth = depth;
                Rows.Insert(++at, c);
                if (c is GroupCue { Collapsed: false } g) Add(g.Children, depth + 1);
            }
        }
        Add(group.Children, group.Depth + 1);
    }

    private bool Fold(GroupCue group)
    {
        if (SelectedCue is { } s && s != group && IsInside(s, group)) return false;
        group.Collapsed = true;
        var at = Rows.IndexOf(group);
        while (at >= 0 && at + 1 < Rows.Count && Rows[at + 1].Depth > group.Depth) Rows.RemoveAt(at + 1);
        return true;
    }

    [RelayCommand]
    private void ToggleFold(GroupCue? group)
    {
        if (group is null) return;
        if (group.Collapsed) Unfold(group);
        else if (!Fold(group)) StatusText = "Standby is inside this group, so it stays open";
    }

    [RelayCommand]
    private void FoldAll()
    {
        foreach (var g in View.AllCues().OfType<GroupCue>().Reverse().Where(g => !g.Collapsed).ToList()) Fold(g);
    }

    [RelayCommand]
    private void UnfoldAll()
    {
        foreach (var g in View.AllCues().OfType<GroupCue>().Where(g => g.Collapsed).ToList()) Unfold(g);
    }

    // ---- Categories ----

    private void ShowCategories()
    {
        void Apply(IEnumerable<Cue> cues, Category? outer)
        {
            foreach (var c in cues)
            {
                c.ShownCategory = c.Category ?? outer;
                if (c is GroupCue g) Apply(g.Children, c.ShownCategory);
            }
        }
        Apply(Show.Cues, null);
    }

    /// <summary>Category of the selected cue, for the picker.</summary>
    public Category? SelectedCategory
    {
        get => SelectedCue?.Category;
        // The picker also sends null when its list changes, so only the Clear button takes a category away.
        set
        {
            if (value is not null && value != SelectedCue?.Category) SetCategory(value);
        }
    }

    /// <summary>Puts the selected cue in a category. Null takes it out.</summary>
    [RelayCommand]
    private void SetCategory(Category? category)
    {
        if (!BeginEdit()) return;
        if (SelectedCue is not { } cue || cue is PlanItemCue) return;
        cue.CategoryId = category?.Id;
        cue.Category = category;
        OnPropertyChanged(nameof(SelectedCategory));
        ShowCategories();
        IsDirty = true;
    }

    [RelayCommand]
    private void AddCategory()
    {
        if (!BeginEdit()) return;
        Show.Categories.Add(new Category { Name = "New category", Color = Category.Palette[Show.Categories.Count % Category.Palette.Count] });
        IsDirty = true;
    }

    [RelayCommand]
    private void RemoveCategory(Category? category)
    {
        if (!BeginEdit()) return;
        if (category is null || !Show.Categories.Remove(category)) return;
        foreach (var c in Show.AllCues().Where(c => c.CategoryId == category.Id))
        {
            c.CategoryId = null;
            c.Category = null;
        }
        ShowCategories();
        IsDirty = true;
    }

    // ---- Presets ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreset))]
    private Preset? _selectedPreset;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPresetAction))]
    private Cue? _selectedAction;

    /// <summary>Tab open in the right panel: 0 inspector, 1 presets, 2 categories, 3 connections, 4 plans.</summary>
    [ObservableProperty] private int _tab;

    public bool HasPreset => SelectedPreset is not null;
    public bool HasPresetAction => SelectedAction is not null;

    partial void OnSelectedPresetChanged(Preset? value) => SelectedAction = value?.Cues.FirstOrDefault();

    /// <summary>Target pickers offer list cues and preset actions. Items leave one by one, so open pickers keep their choice.</summary>
    private void SyncPickers()
    {
        var want = Show.AllCuesAndPresets().ToList();
        var have = Converters.Shared.Rows;
        var keep = want.ToHashSet();
        for (var i = have.Count - 1; i >= 0; i--)
            if (!keep.Contains(have[i])) have.RemoveAt(i);
        for (var i = 0; i < want.Count; i++)
        {
            if (i < have.Count && have[i] == want[i]) continue;
            var at = have.IndexOf(want[i]);
            if (at < 0) have.Insert(i, want[i]);
            else have.Move(at, i);
        }
    }

    private string FreePresetName(string wanted)
    {
        var name = wanted;
        for (var i = 2; Show.Presets.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)); i++) name = $"{wanted} {i}";
        return name;
    }

    [RelayCommand]
    private void NewPreset()
    {
        if (!BeginEdit()) return;
        var preset = new Preset { Name = FreePresetName("New preset") };
        Show.Presets.Add(preset);
        SelectedPreset = preset;
        IsDirty = true;
    }

    [RelayCommand]
    private void DeletePreset()
    {
        if (!BeginEdit()) return;
        if (SelectedPreset is not { } preset) return;
        var used = Show.AllCues().OfType<PresetCue>().Where(c => c.PresetId == preset.Id).ToList();
        if (used.Count > 0)
        {
            StatusText = $"{preset.Name} is used by {used.Count} cue(s), first in {used[0].Number}. Delete those first.";
            return;
        }
        SelectedPreset = null;
        Show.Presets.Remove(preset);
        SyncPickers();
        IsDirty = true;
    }

    [RelayCommand]
    private void UsePreset(Preset? preset)
    {
        if (preset is not null && BeginEdit()) Insert(new PresetCue { Preset = preset });
    }

    [RelayCommand]
    private void AddPresetAction(string kind)
    {
        if (!BeginEdit()) return;
        if (SelectedPreset is not { } preset) return;
        var action = NewCue(kind);
        if (action is TargetedCue t) t.Target = null;
        preset.Cues.Add(action);
        SyncPickers();
        SelectedAction = action;
        IsDirty = true;
        if (action is AudioCue a) _ = BrowseAudioAsync(a);
        if (action is PlaylistCue p) _ = BrowseFolder(p);
    }

    [RelayCommand]
    private void DeletePresetAction()
    {
        if (!BeginEdit()) return;
        if (SelectedPreset is not { } preset || SelectedAction is not { } action) return;
        var i = preset.Cues.IndexOf(action);
        preset.Cues.Remove(action);
        foreach (var t in Show.AllCuesAndPresets().OfType<TargetedCue>().Where(t => t.Target == action)) t.Target = null;
        SyncPickers();
        SelectedAction = preset.Cues.Count == 0 ? null : preset.Cues[Math.Clamp(i, 0, preset.Cues.Count - 1)];
        IsDirty = true;
    }

    [RelayCommand]
    private void EditPreset(Preset? preset)
    {
        if (preset is null) return;
        SelectedPreset = preset;
        Tab = 1;
    }

    /// <summary>Turns the selected play-all group, or a single cue, into a preset and uses it in that place.</summary>
    [RelayCommand]
    private void SaveAsPreset()
    {
        if (!BeginEdit()) return;
        if (SelectedCue is not { } cue || NeedsFullShow(cue)) return;
        if (cue is PresetCue || PresetExpander.HasNestedPreset([cue]))
        {
            StatusText = "A preset cannot contain another preset";
            return;
        }
        if (cue is GroupCue { Mode: GroupMode.StepThrough })
        {
            StatusText = "Only a group that plays all at once can become a preset";
            return;
        }
        if (cue is GroupCue { Children.Count: 0 })
        {
            StatusText = "This group is empty";
            return;
        }
        var actions = cue is GroupCue g ? g.Children.ToList() : [cue];
        var preset = new Preset { Name = FreePresetName(cue.DisplayName) };
        foreach (var c in PresetExpander.Copy(actions)) preset.Cues.Add(c);
        Show.Presets.Add(preset);
        Show.ResolveTargets();

        var placed = Replace(cue, preset);
        var same = SameGroups(preset).Count;
        Changed();
        // The list drops a selection it does not hold yet, so select after the rows are built.
        if (placed is not null) SelectedCue = placed;
        SelectedPreset = preset;
        StatusText = placed is null ? $"Saved preset {preset.Name}. The cue stays, because another cue targets it"
            : same > 0 ? $"Saved preset {preset.Name}. {same} other group(s) do the same: use Replace identical groups"
            : $"Saved preset {preset.Name}";
    }

    private List<GroupCue> SameGroups(Preset preset) =>
        Show.AllCues().OfType<GroupCue>().Where(g => PresetExpander.Matches(preset, g)).ToList();

    [RelayCommand]
    private void ReplaceSameGroups()
    {
        if (!BeginEdit()) return;
        if (SelectedPreset is not { } preset) return;
        var standby = SelectedCue;
        var done = 0;
        foreach (var g in SameGroups(preset))
        {
            var holdsStandby = standby is not null && (standby == g || IsInside(standby, g));
            if (Replace(g, preset) is not { } placed) continue;
            done++;
            if (holdsStandby) standby = placed;
        }
        Changed();
        SelectedCue = standby;
        StatusText = done == 0 ? "No other group does exactly the same" : $"Replaced {done} group(s) with {preset.Name}";
    }

    // Returns null and changes nothing when a cue elsewhere targets the old one.
    private PresetCue? Replace(Cue old, Preset preset)
    {
        bool Within(Cue c) => c == old || old is GroupCue g && IsInside(c, g);
        if (Show.AllCuesAndPresets().OfType<TargetedCue>().Any(t => t.Target is { } to && Within(to) && !Within(t))) return null;
        if (Show.ContainerOf(old) is not { } list) return null;
        var cue = new PresetCue
        {
            Preset = preset, Number = old.Number, Name = old.Name == preset.Name ? "" : old.Name, Notes = old.Notes,
            PreWait = old is GroupCue ? old.PreWait : 0, PostWait = old.PostWait, Continue = old.Continue,
            CategoryId = old.CategoryId, Category = old.Category,
        };
        list[list.IndexOf(old)] = cue;
        return cue;
    }

    // ---- Moving in what plays ----

    [ObservableProperty] private string _playFromText = "0:00";

    /// <summary>Reads "90", "1:30" or "1:02:30" as seconds.</summary>
    public static double? ParseTime(string? text)
    {
        double total = 0;
        foreach (var part in (text ?? "").Trim().Replace(',', '.').Split(':'))
        {
            if (!double.TryParse(part, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n)) return null;
            total = total * 60 + n;
        }
        return total;
    }

    /// <summary>Plays the cue from the typed time. A cue that already plays jumps there.</summary>
    [RelayCommand]
    private void PlayFrom(Cue? cue)
    {
        if (cue is null) return;
        if (ParseTime(PlayFromText) is not { } seconds)
        {
            StatusText = "Type a time such as 1:30";
            return;
        }
        if (IsPlanning)
        {
            StatusText = "Planning mode: GO is off";
            return;
        }
        if (!Engine.Seek(cue, seconds)) Engine.GoFrom(cue, seconds);
        StatusText = $"{cue.Number} {cue.DisplayName} from {PlayFromText}";
    }

    [RelayCommand]
    private void RestartPlaying(object? item) => Jump(item, _ => 0);

    [RelayCommand]
    private void NextTrack(Cue? cue)
    {
        if (cue is not null) Engine.SkipTrack(cue, 1);
    }

    [RelayCommand]
    private void PreviousTrack(Cue? cue)
    {
        if (cue is not null) Engine.SkipTrack(cue, -1);
    }

    [RelayCommand]
    private void BackPlaying(object? item) => Jump(item, at => at - 10);

    [RelayCommand]
    private void ForwardPlaying(object? item) => Jump(item, at => at + 10);

    /// <summary>Jumps to a share of the length, 0 to 1. It does nothing for endless items.</summary>
    public void JumpToFraction(object? item, double fraction)
    {
        var length = item switch { ObsMedia m => m.Length, Cue c => c.Duration ?? 0, _ => 0 };
        if (length > 0) Jump(item, _ => length * Math.Clamp(fraction, 0, 1));
    }

    private async void Jump(object? item, Func<double, double> to)
    {
        try
        {
            switch (item)
            {
                case Cue cue:
                    Engine.Seek(cue, to(cue.Elapsed));
                    break;
                case ObsMedia film:
                    var at = Math.Max(0, to(film.Position));
                    if (at == 0) await film.Client.MediaAsync(film.Input, "RESTART");
                    else await film.Client.SeekMediaAsync(film.Input, film.Length > 0 ? Math.Min(at, film.Length) : at);
                    break;
            }
        }
        catch (Exception ex)
        {
            StatusText = $"Could not move playback: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task PauseFilm(ObsMedia? film)
    {
        if (film is null) return;
        try
        {
            await film.Client.MediaAsync(film.Input, film.IsPlaying ? "PAUSE" : "PLAY");
        }
        catch (Exception ex)
        {
            StatusText = $"Could not pause {film.Input}: {ex.Message}";
        }
    }
}
