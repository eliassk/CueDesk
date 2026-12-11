using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CueDeck.Core.Audio;
using CueDeck.Core.Control;
using CueDeck.Core.Engine;
using CueDeck.Core.Model;
using CueDeck.Core.Persistence;

namespace CueDeck.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private static readonly FilePickerFileType ShowType = new("CueDeck show") { Patterns = ["*" + ShowFile.Extension] };
    private static readonly FilePickerFileType AudioType = new("Audio") { Patterns = AudioFiles.Extensions.Select(e => "*" + e).ToList() };

    private readonly AudioRouter? _audio;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _checkTimer;
    private TopLevel? _top;

    public MainViewModel()
    {
        try
        {
            _audio = new AudioRouter(AudioBackend.CreateDefault());
            AudioDevices = [new AudioDeviceInfo("", "Default output"), .. _audio.Backend.GetDevices()];
        }
        catch (Exception ex)
        {
            AudioDevices = [];
            StatusText = $"Audio unavailable: {ex.Message}";
        }

        Converters.DeviceConverter.Devices = AudioDevices;
        Engine = new CueEngine(_audio, Connections);
        Engine.CueFailed += (cue, ex) => Ui.Post(() => StatusText = $"Cue {cue.Number} failed: {ex.Message}");
        AtemSources.NamesChanged += () => Ui.Post(() => OnPropertyChanged(nameof(AtemSourceIds)));

        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, _) =>
        {
            Engine.UpdateProgress();
            SyncActive();
            Clock = DateTime.Now.ToString("HH:mm:ss");
        });
        _timer.Start();
        _checkTimer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) =>
        {
            _ = CheckShowAsync();
            _ = AutoSaveAsync();
        });
        _checkTimer.Start();
        _awake.Set(true);

        LoadShow(new Show(), null);
    }

    public CueEngine Engine { get; }
    public Connections Connections { get; } = new();
    public IReadOnlyList<AudioDeviceInfo> AudioDevices { get; }
    public ObservableCollection<Cue> Rows { get; } = [];
    public ObservableCollection<Cue> ActiveCues { get; } = [];

    [ObservableProperty] private bool _hasActive;

    private void SyncActive()
    {
        // A cue outside the open plan can play too, so look through the whole show.
        var live = Show.AllCues().Where(c => c.State is CueState.Running or CueState.PreWait && c is not GroupCue).ToList();
        for (var i = ActiveCues.Count - 1; i >= 0; i--)
            if (!live.Contains(ActiveCues[i])) ActiveCues.RemoveAt(i);
        foreach (var c in live)
            if (!ActiveCues.Contains(c)) ActiveCues.Add(c);
        // Groups stay running while they step, so only the current item counts among them.
        var item = PlanView.ItemOf(View, LastFired);
        foreach (var c in _allRows.Union(Show.AllCues()))
            c.IsLive = c == item || c == LastFired || live.Contains(c);
        HasActive = ActiveCues.Count > 0 || Connections.Obs.Any(o => o.Media.Count > 0);
    }

    [RelayCommand]
    private void StopCue(Cue? cue)
    {
        if (cue is not null) Engine.Stop(cue, 0.3);
    }
    public IReadOnlyList<int> AtemSourceIds => AtemSources.TelevisionStudioHd.ToList();

    [ObservableProperty] private Show _show = new();
    [ObservableProperty] private string? _showPath;
    [ObservableProperty] private string _statusText = "Ready";
    [ObservableProperty] private string _clock = "";
    [ObservableProperty] private bool _isDirty;
    [ObservableProperty] private string _mcpStatus = "MCP starting…";

    /// <summary>Planning mode: no connections to gear and no GO, for building a show away from the venue.</summary>
    [ObservableProperty] private bool _isPlanning;

    async partial void OnIsPlanningChanged(bool value)
    {
        Engine.StopAll();
        _awake.Set(!value);
        if (value)
        {
            await Connections.DisposeAsync();
            StatusText = "Planning mode: gear is disconnected and GO is off";
        }
        else
        {
            await Reconnect();
        }
        GoCommand.NotifyCanExecuteChanged();
    }

    private bool CanGo() => !IsPlanning;

    private static readonly FilePickerFileType PackageType = new("Show with music (zip)") { Patterns = ["*" + ShowPackage.Extension, "*" + ShowPackage.OldExtension] };

    [RelayCommand]
    private async Task ExportPackage()
    {
        if (_top is null) return;
        var file = await _top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export the show with its music",
            SuggestedFileName = Show.Name + ShowPackage.Extension,
            DefaultExtension = ShowPackage.Extension,
            FileTypeChoices = [new("Zip archive") { Patterns = ["*" + ShowPackage.Extension] }],
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        try
        {
            StatusText = "Exporting…";
            var missing = await Task.Run(() => ShowPackage.Export(Show, path));
            StatusText = missing.Count == 0
                ? $"Exported {Path.GetFileName(path)} with all its music, {new FileInfo(path).Length / 1e6:0} MB"
                : $"Exported {Path.GetFileName(path)}, but {missing.Count} audio file(s) were missing: {string.Join(", ", missing.Select(Path.GetFileName))}";
        }
        catch (Exception ex)
        {
            StatusText = $"Could not export: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ImportPackage()
    {
        if (!BeginEdit()) return;
        if (_top is null) return;
        var files = await _top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import a show from a zip",
            FileTypeFilter = [PackageType],
        });
        if (files is not [var f] || f.TryGetLocalPath() is not { } package) return;
        var folders = await _top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose a folder for the show and its media",
        });
        if (folders is not [var folder] || folder.TryGetLocalPath() is not { } dir) return;
        try
        {
            var showPath = await Task.Run(() => ShowPackage.Import(package, dir));
            await OpenPathAsync(showPath);
        }
        catch (Exception ex)
        {
            StatusText = $"Could not import: {ex.Message}";
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StandbyText), nameof(HasSelection), nameof(SelectedCategory))]
    private Cue? _selectedCue;

    public bool HasSelection => SelectedCue is not null;

    public string StandbyText => SelectedCue?.DisplayName ?? "End of cue list";

    public string Title => $"{Show.Name}{(IsDirty ? " •" : "")} — CueDeck";

    public IEnumerable<string> ObsSceneNames => Connections.Obs.SelectMany(o => o.Scenes).Distinct();

    public void Attach(TopLevel top) => _top = top;

    partial void OnSelectedCueChanged(Cue? oldValue, Cue? newValue)
    {
        // Standby MUST stay visible, so a folded group around it opens.
        if (newValue is not null) Reveal(newValue);
        (newValue as PresetCue)?.SyncValues();
        if (oldValue is not null) oldValue.IsStandby = false;
        if (newValue is not null) newValue.IsStandby = true;
        ShowNextGo();
        ShowFixPosition();
    }

    partial void OnIsDirtyChanged(bool value) => OnPropertyChanged(nameof(Title));

    // ---- Show control ----

    [RelayCommand(CanExecute = nameof(CanGo))]
    private void Go()
    {
        // Space calls Execute directly, so the planning check MUST live here too.
        if (IsPlanning || SelectedCue is not { } cue) return;
        var next = NextStandby(cue);
        if (cue is PlanItemCue item)
        {
            // A plan's line only starts its clock. Its cues wait for their own GO.
            if (!item.IsHeading)
            {
                LastFired = item;
                Schedule.Enter(View, item, DateTime.Now);
            }
            SelectedCue = next;
            StatusText = $"Started {item.DisplayName}";
            return;
        }
        cue = CueEngine.EntryCue(cue);
        Engine.Go(cue);
        LastFired = cue;
        Schedule.Enter(View, PlanView.ItemOf(View, cue), DateTime.Now);
        SelectedCue = next;
        StatusText = $"GO {cue.Number} {cue.DisplayName}";
    }

    [RelayCommand]
    private void StopAll()
    {
        Engine.StopAll();
        StatusText = "Stopped all";
    }

    [RelayCommand]
    private void Panic()
    {
        Engine.Panic();
        StatusText = $"Panic: fading out over {Show.PanicFadeSeconds:0.#} s";
    }

    // ---- Editing ----

    [RelayCommand]
    private void AddCue(string kind)
    {
        if (!BeginEdit()) return;
        var cue = NewCue(kind);
        Insert(cue);
        // A plan's heading takes no cues.
        if (Show.Find(cue.Id) is null) return;
        IsAddOpen = false;
        if (cue is AudioCue a) _ = BrowseAudioAsync(a);
        if (cue is PlaylistCue p) _ = BrowseFolder(p);
    }

    private Cue NewCue(string kind)
    {
        return kind switch
        {
            "Audio" => new AudioCue(),
            "Playlist" => new PlaylistCue(),
            "Fade" => new FadeCue { Target = SelectedCue is AudioCue or PlaylistCue or GroupCue ? SelectedCue : null },
            "Stop" => new StopCue(),
            "Wait" => new WaitCue(),
            "Group" => new GroupCue(),
            "OBS" => new ObsCue { Connection = Show.ObsConnections.FirstOrDefault()?.Name ?? "" },
            "ATEM" => new AtemCue { Connection = Show.AtemConnections.FirstOrDefault()?.Name ?? "" },
            "Light" => new LightCue { Connection = Show.LightConnections.FirstOrDefault()?.Name ?? "" },
            "Song" => new SongCue { Connection = Show.SongConnections.FirstOrDefault()?.Name ?? "" },
            _ => new MemoCue(),
        };
    }

    /// <summary>Adds a cue after the selected one, or inside a selected group.</summary>
    private void Insert(Cue cue)
    {
        if (InsertInPlan(cue)) return;
        if (SelectedCue is GroupCue g)
        {
            // The new cue MUST be in sight.
            g.Collapsed = false;
            g.Children.Add(cue);
        }
        else if (SelectedCue is { } sel && Show.ContainerOf(sel) is { } list) list.Insert(list.IndexOf(sel) + 1, cue);
        else Show.Cues.Add(cue);

        Changed();
        SelectedCue = cue;
    }

    [RelayCommand]
    private void DeleteCue()
    {
        if (!BeginEdit()) return;
        if (SelectedCue is not { } cue || RemoveFromPlan(cue) || Show.ContainerOf(cue) is not { } list) return;
        var i = Rows.IndexOf(cue);
        list.Remove(cue);
        foreach (var t in Show.AllCues().OfType<TargetedCue>().Where(t => t.Target == cue)) t.Target = null;
        Changed();
        SelectedCue = Rows.Count == 0 ? null : Rows[Math.Clamp(i, 0, Rows.Count - 1)];
    }

    [RelayCommand]
    private void MoveUp() => Move(-1);

    [RelayCommand]
    private void MoveDown() => Move(1);

    private void Move(int delta)
    {
        if (!BeginEdit()) return;
        if (SelectedCue is not { } cue || MoveInPlan(cue, delta) || Show.ContainerOf(cue) is not IList<Cue> list) return;
        var i = list.IndexOf(cue);
        var j = i + delta;
        if (j < 0 || j >= list.Count) return;
        list.RemoveAt(i);
        list.Insert(j, cue);
        Changed();
        SelectedCue = cue;
    }

    public enum DropPlace { Before, After, Into }

    /// <summary>
    /// Where a drop lands from the pointer's height in the row (0 top, 1 bottom).
    /// The middle half of a group row drops into the group.
    /// </summary>
    public static DropPlace PlaceFor(Cue target, double y) =>
        target is GroupCue && y is > 0.25 and < 0.75 ? DropPlace.Into
        : y < 0.5 ? DropPlace.Before : DropPlace.After;

    /// <summary>True when the cue may land at the target: never onto itself or inside its own group.</summary>
    public bool CanMove(Cue cue, Cue target, DropPlace place)
    {
        if (cue == target) return false;
        if (IsPlanRow(cue)) return CanMoveInPlan(cue, target, place);
        if (IsPlanRow(target) && (target is PlanItemCue || place != DropPlace.Into)) return false;
        if (cue is GroupCue g && g.Children.Count > 0 && IsInside(target, g)) return false;
        return place != DropPlace.Into || target is GroupCue;
    }

    private bool IsInside(Cue c, GroupCue group) =>
        group.Children.Contains(c) || group.Children.OfType<GroupCue>().Any(sub => IsInside(c, sub));

    /// <summary>Moves a cue before or after another cue, or to the end of a group.</summary>
    public void MoveCue(Cue cue, Cue target, DropPlace place)
    {
        if (!BeginEdit()) return;
        if (!CanMove(cue, target, place)) return;
        if (IsPlanRow(cue))
        {
            DropInPlan(cue, target, place);
            return;
        }
        if (Show.ContainerOf(cue) is not { } from) return;
        from.Remove(cue);
        if (place == DropPlace.Into && target is GroupCue g)
        {
            g.Children.Add(cue);
        }
        else if (Show.ContainerOf(target) is { } to)
        {
            to.Insert(to.IndexOf(target) + (place == DropPlace.After ? 1 : 0), cue);
        }
        Changed();
        SelectedCue = cue;
    }

    [RelayCommand]
    private void DuplicateCue()
    {
        if (NeedsFullShow(SelectedCue) || !BeginEdit()) return;
        if (SelectedCue is not { } cue) return;
        var copy = CueCloner.Duplicate(Show, cue);
        RebuildRows();
        IsDirty = true;
        SelectedCue = copy;
        StatusText = $"Duplicated {cue.Number} as {copy.Number}";
    }

    /// <summary>Fires one cue now, from its row button, without moving standby.</summary>
    [RelayCommand]
    private void PlayCue(Cue? cue)
    {
        if (cue is null or PlanItemCue) return;
        if (IsPlanning)
        {
            StatusText = "Planning mode: GO is off";
            return;
        }
        if (cue.State is CueState.Running or CueState.PreWait)
        {
            Engine.Stop(cue, 0.3);
            StatusText = $"Stopped {cue.Number} {cue.DisplayName}";
            return;
        }
        Engine.Go(cue);
        StatusText = $"Played {cue.Number} {cue.DisplayName}";
    }

    [RelayCommand]
    private void MoveIntoGroupAbove()
    {
        if (NeedsFullShow(SelectedCue)) return;
        if (SelectedCue is not { } cue || Show.ContainerOf(cue) is not { } list) return;
        var i = list.IndexOf(cue);
        var group = list.Take(i).Reverse().OfType<GroupCue>().FirstOrDefault();
        if (group is null)
        {
            StatusText = "There is no group above this cue";
            return;
        }
        MoveCue(cue, group, DropPlace.Into);
    }

    [RelayCommand]
    private void ToggleDisabled()
    {
        if (SelectedCue is not { } cue || cue is PlanItemCue || !BeginEdit()) return;
        cue.Disabled = !cue.Disabled;
        MarkSkipped();
        ShowNextGo();
        IsDirty = true;
        StatusText = cue.Disabled ? $"{cue.Number} is off: GO passes over it" : $"{cue.Number} is on again";
    }

    private void MarkSkipped()
    {
        foreach (var c in _allRows) c.IsSkipped = Show.IsSkipped(c);
    }

    [RelayCommand]
    private void MoveOutOfGroup()
    {
        if (NeedsFullShow(SelectedCue)) return;
        if (SelectedCue is not { } cue) return;
        var parent = Show.AllCues().OfType<GroupCue>().FirstOrDefault(g => g.Children.Contains(cue));
        if (parent is null)
        {
            StatusText = "This cue is not in a group";
            return;
        }
        MoveCue(cue, parent, DropPlace.After);
    }

    [RelayCommand]
    private void Renumber()
    {
        if (!BeginEdit()) return;
        Show.Renumber();
        IsDirty = true;
    }

    [RelayCommand]
    private Task BrowseAudio(AudioCue? cue) => cue is { } a ? BrowseAudioAsync(a) : Task.CompletedTask;

    [RelayCommand]
    private async Task BrowseFolder(PlaylistCue? cue)
    {
        if (!BeginEdit()) return;
        if (_top is null || cue is null) return;
        var picked = await _top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose the music folder" });
        if (picked is not [var folder] || folder.TryGetLocalPath() is not { } path) return;
        cue.Folder = Show.BaseDirectory is { } b ? Path.GetRelativePath(b, path) : path;
        IsDirty = true;
        StatusText = AudioFiles.InFolder(path) is { Count: > 0 } files ? $"{files.Count} track(s) in {Path.GetFileName(path)}" : $"No audio files in {path}";
    }

    private async Task BrowseAudioAsync(AudioCue cue)
    {
        if (!BeginEdit()) return;
        if (_top is null) return;
        var files = await _top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose audio file",
            FileTypeFilter = [AudioType],
        });
        if (files is not [var file] || file.TryGetLocalPath() is not { } path) return;
        cue.FilePath = Show.BaseDirectory is { } b ? Path.GetRelativePath(b, path) : path;
        cue.FileLength = await Task.Run(() => AudioFiles.ProbeLength(path));
        IsDirty = true;
    }

    /// <summary>Call after cues are added, removed or moved outside the UI.</summary>
    public void StructureChanged() => Changed();

    private void Changed()
    {
        if (Show.AllCues().Any(c => string.IsNullOrEmpty(c.Number))) Show.Renumber();
        RebuildRows();
        IsDirty = true;
    }

    private void RebuildRows()
    {
        RebuildView();
        // Plan lines are built anew each time, so find the selected one by its id.
        var keep = SelectedCue is { } was ? View.Find(was.Id) : null;
        // A cue moved into a folded group MUST stay on standby, so open the groups around it.
        if (keep is not null)
            foreach (var g in Ancestors(keep)) g.Collapsed = false;
        Rows.Clear();
        void Add(IEnumerable<Cue> cues, int depth)
        {
            foreach (var c in cues)
            {
                c.Depth = depth;
                Rows.Add(c);
                if (c is GroupCue { Collapsed: false } g) Add(g.Children, depth + 1);
            }
        }
        Add(View.Cues, 0);
        _allRows = View.AllCues().ToList();
        MarkSkipped();
        ShowCategories();
        SyncPickers();
        ShowProblems();
        SelectedCue = keep is not null && Rows.Contains(keep) ? keep : Rows.FirstOrDefault(c => c is not PlanItemCue { IsHeading: true });
    }

    // ---- Connections ----

    [RelayCommand]
    private void AddObsConnection()
    {
        if (!BeginEdit()) return;
        Show.ObsConnections.Add(new ObsConnectionConfig { Name = $"OBS {Show.ObsConnections.Count + 1}" });
        IsDirty = true;
        ConnectionStore.Save(Show);
    }

    [RelayCommand]
    private void AddAtemConnection()
    {
        if (!BeginEdit()) return;
        Show.AtemConnections.Add(new AtemConnectionConfig { Name = Show.AtemConnections.Count == 0 ? "ATEM" : $"ATEM {Show.AtemConnections.Count + 1}" });
        IsDirty = true;
        ConnectionStore.Save(Show);
    }

    [RelayCommand]
    private void AddLightConnection()
    {
        if (!BeginEdit()) return;
        Show.LightConnections.Add(new LightConnectionConfig { Name = Show.LightConnections.Count == 0 ? "QuickQ" : $"QuickQ {Show.LightConnections.Count + 1}" });
        IsDirty = true;
        ConnectionStore.Save(Show);
    }

    [RelayCommand]
    private void AddSongConnection()
    {
        if (!BeginEdit()) return;
        Show.SongConnections.Add(new SongConnectionConfig { Name = Show.SongConnections.Count == 0 ? "Lyrics" : $"Lyrics {Show.SongConnections.Count + 1}" });
        IsDirty = true;
        ConnectionStore.Save(Show);
    }

    [RelayCommand]
    private void RemoveConnection(object? config)
    {
        if (!BeginEdit()) return;
        if (config is SongConnectionConfig sc) Show.SongConnections.Remove(sc);
        if (config is LightConnectionConfig lc) Show.LightConnections.Remove(lc);
        if (config is ObsConnectionConfig o) Show.ObsConnections.Remove(o);
        if (config is AtemConnectionConfig a) Show.AtemConnections.Remove(a);
        IsDirty = true;
        ConnectionStore.Save(Show);
    }

    [RelayCommand]
    private async Task Reconnect()
    {
        if (IsPlanning)
        {
            StatusText = "Planning mode: connections stay off";
            return;
        }
        foreach (var o in Connections.Obs) o.PropertyChanged -= OnObsChanged;
        foreach (var sp in Connections.Songs) sp.PropertyChanged -= OnSongsChanged;
        await Connections.ApplyAsync(Show);
        foreach (var o in Connections.Obs) o.PropertyChanged += OnObsChanged;
        foreach (var sp in Connections.Songs) sp.PropertyChanged += OnSongsChanged;
        StatusText = "Connecting to OBS and ATEM…";
    }

    private void OnSongsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SongPresentationClient.Songs))
            Sync(Converters.Shared.Songs, Connections.Songs.SelectMany(c => c.Songs));
        if (e.PropertyName is nameof(SongPresentationClient.SetlistNames))
            Sync(Converters.Shared.Setlists, Connections.Songs.SelectMany(c => c.SetlistNames).Distinct());
    }

    private void OnObsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ObsClient.Scenes)) OnPropertyChanged(nameof(ObsSceneNames));
    }

    // ---- Files ----

    [RelayCommand]
    private void NewShow()
    {
        if (!BeginEdit()) return;
        FlushAutoSave();
        Engine.StopAll();
        LoadShow(new Show(), null);
    }

    [RelayCommand]
    private async Task OpenShow()
    {
        if (!BeginEdit()) return;
        if (_top is null) return;
        var files = await _top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open show",
            FileTypeFilter = [ShowType],
        });
        if (files is [var f] && f.TryGetLocalPath() is { } path) await OpenPathAsync(path);
    }

    public async Task OpenPathAsync(string path)
    {
        try
        {
            FlushAutoSave();
            Engine.StopAll();
            LoadShow(ShowFile.Load(path), path);
            await Reconnect();
            StatusText = $"Opened {Path.GetFileName(path)}";
        }
        catch (Exception ex)
        {
            StatusText = $"Could not open show: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task SaveShow()
    {
        if (ShowPath is null) await SaveShowAs();
        else Save(ShowPath);
    }

    [RelayCommand]
    private async Task SaveShowAs()
    {
        if (_top is null) return;
        var file = await _top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save show",
            SuggestedFileName = Show.Name + ShowFile.Extension,
            DefaultExtension = ShowFile.Extension,
            FileTypeChoices = [ShowType],
        });
        if (file?.TryGetLocalPath() is { } path) Save(path);
    }

    public void Save(string path)
    {
        try
        {
            if (Show.Name == "Untitled show") Show.Name = Path.GetFileNameWithoutExtension(path);
            foreach (var p in Show.AllCues().OfType<PresetCue>()) p.SyncValues();
            ShowFile.Save(Show, path);
            ShowPath = path;
            MarkSaved();
            _history.Record(UndoHistory.TextOf(Show));
            IsDirty = false;
            OnPropertyChanged(nameof(Title));
            StatusText = $"Saved {Path.GetFileName(path)}";
        }
        catch (Exception ex)
        {
            StatusText = $"Could not save: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task CreateSampleShow()
    {
        if (!BeginEdit()) return;
        if (_top is null) return;
        var folders = await _top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose an empty folder for the sample show",
        });
        if (folders is not [var folder] || folder.TryGetLocalPath() is not { } dir) return;
        var path = await Task.Run(() => SampleShow.Create(dir));
        await OpenPathAsync(path);
    }

    private void LoadShow(Show show, string? path)
    {
        // Keep this computer's connections when switching shows; a show with its own wins.
        if (ConnectionStore.HasAny(Show)) ConnectionStore.Save(Show);
        ConnectionStore.FillIfEmpty(show);
        // Share one collection instance with the pickers for the whole session.
        Sync(Converters.Shared.ObsConnections, show.ObsConnections);
        show.ObsConnections = Converters.Shared.ObsConnections;
        Sync(Converters.Shared.AtemConnections, show.AtemConnections);
        show.AtemConnections = Converters.Shared.AtemConnections;
        Sync(Converters.Shared.SongConnections, show.SongConnections);
        show.SongConnections = Converters.Shared.SongConnections;
        Sync(Converters.Shared.LightConnections, show.LightConnections);
        show.LightConnections = Converters.Shared.LightConnections;
        SelectedPreset = null;
        SelectedPlan = null;
        ActivePlan = null;
        _planView = null;
        LastFired = null;
        Schedule.Reset();
        Show = show;
        ShowPath = path;
        Engine.Show = show;
        SelectedCue = null;
        RebuildRows();
        MarkSaved();
        _history.Reset(UndoHistory.TextOf(show));
        IsDirty = false;
        OnPropertyChanged(nameof(Title));

        foreach (var a in show.AllCuesAndPresets().OfType<AudioCue>().Where(a => a.FilePath.Length > 0))
        {
            var full = show.ResolveMedia(a.FilePath);
            _ = Task.Run(() => AudioFiles.ProbeLength(full)).ContinueWith(
                t => Ui.Post(() => a.FileLength = t.Result), TaskScheduler.Default);
        }
    }

    private static void Sync<T>(ObservableCollection<T> target, IEnumerable<T> source)
    {
        var items = source.ToList();
        target.Clear();
        foreach (var i in items) target.Add(i);
    }

    public void Shutdown()
    {
        FlushAutoSave();
        _awake.Dispose();
        ConnectionStore.Save(Show);
        _timer.Stop();
        _checkTimer.Stop();
        Engine.StopAll();
        _ = Connections.DisposeAsync().AsTask();
        _audio?.Dispose();
    }
}
