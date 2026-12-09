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
        Converters.Shared.Rows = Rows;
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
        var live = Rows.Where(c => c.State is CueState.Running or CueState.PreWait && c is not GroupCue).ToList();
        for (var i = ActiveCues.Count - 1; i >= 0; i--)
            if (!live.Contains(ActiveCues[i])) ActiveCues.RemoveAt(i);
        foreach (var c in live)
            if (!ActiveCues.Contains(c)) ActiveCues.Add(c);
        HasActive = ActiveCues.Count > 0;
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

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StandbyText), nameof(HasSelection))]
    private Cue? _selectedCue;

    public bool HasSelection => SelectedCue is not null;

    public string StandbyText => SelectedCue?.DisplayName ?? "End of cue list";

    public string Title => $"{Show.Name}{(IsDirty ? " •" : "")} — CueDeck";

    public IEnumerable<string> ObsSceneNames => Connections.Obs.SelectMany(o => o.Scenes).Distinct();

    public void Attach(TopLevel top) => _top = top;

    partial void OnSelectedCueChanged(Cue? oldValue, Cue? newValue)
    {
        if (oldValue is not null) oldValue.IsStandby = false;
        if (newValue is not null) newValue.IsStandby = true;
    }

    partial void OnIsDirtyChanged(bool value) => OnPropertyChanged(nameof(Title));

    // ---- Show control ----

    [RelayCommand]
    private void Go()
    {
        if (SelectedCue is not { } cue) return;
        var next = Engine.NextAfterGo(cue, Rows);
        Engine.Go(cue);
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
        Cue cue = kind switch
        {
            "Audio" => new AudioCue(),
            "Fade" => new FadeCue { Target = SelectedCue is AudioCue or GroupCue ? SelectedCue : null },
            "Stop" => new StopCue(),
            "Wait" => new WaitCue(),
            "Group" => new GroupCue(),
            "OBS" => new ObsCue { Connection = Show.ObsConnections.FirstOrDefault()?.Name ?? "" },
            "ATEM" => new AtemCue { Connection = Show.AtemConnections.FirstOrDefault()?.Name ?? "" },
            "Song" => new SongCue { Connection = Show.SongConnections.FirstOrDefault()?.Name ?? "" },
            _ => new MemoCue(),
        };

        if (SelectedCue is GroupCue g) g.Children.Add(cue);
        else if (SelectedCue is { } sel && Show.ContainerOf(sel) is { } list) list.Insert(list.IndexOf(sel) + 1, cue);
        else Show.Cues.Add(cue);

        Changed();
        SelectedCue = cue;
        if (cue is AudioCue a) _ = BrowseAudioAsync(a);
    }

    [RelayCommand]
    private void DeleteCue()
    {
        if (SelectedCue is not { } cue || Show.ContainerOf(cue) is not { } list) return;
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
        if (SelectedCue is not { } cue || Show.ContainerOf(cue) is not IList<Cue> list) return;
        var i = list.IndexOf(cue);
        var j = i + delta;
        if (j < 0 || j >= list.Count) return;
        list.RemoveAt(i);
        list.Insert(j, cue);
        Changed();
        SelectedCue = cue;
    }

    [RelayCommand]
    private void Renumber()
    {
        Show.Renumber();
        IsDirty = true;
    }

    [RelayCommand]
    private Task BrowseAudio() => SelectedCue is AudioCue a ? BrowseAudioAsync(a) : Task.CompletedTask;

    private async Task BrowseAudioAsync(AudioCue cue)
    {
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

    private void Changed()
    {
        if (Show.AllCues().Any(c => string.IsNullOrEmpty(c.Number))) Show.Renumber();
        RebuildRows();
        IsDirty = true;
    }

    private void RebuildRows()
    {
        var keep = SelectedCue;
        Rows.Clear();
        void Add(IEnumerable<Cue> cues, int depth)
        {
            foreach (var c in cues)
            {
                c.Depth = depth;
                Rows.Add(c);
                if (c is GroupCue g) Add(g.Children, depth + 1);
            }
        }
        Add(Show.Cues, 0);
        SelectedCue = keep is not null && Rows.Contains(keep) ? keep : Rows.FirstOrDefault();
    }

    // ---- Connections ----

    [RelayCommand]
    private void AddObsConnection()
    {
        Show.ObsConnections.Add(new ObsConnectionConfig { Name = $"OBS {Show.ObsConnections.Count + 1}" });
        IsDirty = true;
    }

    [RelayCommand]
    private void AddAtemConnection()
    {
        Show.AtemConnections.Add(new AtemConnectionConfig { Name = Show.AtemConnections.Count == 0 ? "ATEM" : $"ATEM {Show.AtemConnections.Count + 1}" });
        IsDirty = true;
    }

    [RelayCommand]
    private void AddSongConnection()
    {
        Show.SongConnections.Add(new SongConnectionConfig { Name = Show.SongConnections.Count == 0 ? "Lyrics" : $"Lyrics {Show.SongConnections.Count + 1}" });
        IsDirty = true;
    }

    [RelayCommand]
    private void RemoveConnection(object? config)
    {
        if (config is SongConnectionConfig sc) Show.SongConnections.Remove(sc);
        if (config is ObsConnectionConfig o) Show.ObsConnections.Remove(o);
        if (config is AtemConnectionConfig a) Show.AtemConnections.Remove(a);
        IsDirty = true;
    }

    [RelayCommand]
    private async Task Reconnect()
    {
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
        Engine.StopAll();
        LoadShow(new Show(), null);
    }

    [RelayCommand]
    private async Task OpenShow()
    {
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

    private void Save(string path)
    {
        try
        {
            if (Show.Name == "Untitled show") Show.Name = Path.GetFileNameWithoutExtension(path);
            ShowFile.Save(Show, path);
            ShowPath = path;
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
        // Share one collection instance with the pickers for the whole session.
        Sync(Converters.Shared.ObsConnections, show.ObsConnections);
        show.ObsConnections = Converters.Shared.ObsConnections;
        Sync(Converters.Shared.AtemConnections, show.AtemConnections);
        show.AtemConnections = Converters.Shared.AtemConnections;
        Sync(Converters.Shared.SongConnections, show.SongConnections);
        show.SongConnections = Converters.Shared.SongConnections;
        Show = show;
        ShowPath = path;
        Engine.Show = show;
        SelectedCue = null;
        RebuildRows();
        IsDirty = false;
        OnPropertyChanged(nameof(Title));

        foreach (var a in show.AllCues().OfType<AudioCue>().Where(a => a.FilePath.Length > 0))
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
        _timer.Stop();
        Engine.StopAll();
        _ = Connections.DisposeAsync().AsTask();
        _audio?.Dispose();
    }
}
