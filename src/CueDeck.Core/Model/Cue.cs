using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CueDeck.Core.Model;

public enum ContinueMode
{
    DoNotContinue,
    /// <summary>Next cue fires post-wait seconds after this cue's action starts.</summary>
    AutoContinue,
    /// <summary>Next cue fires when this cue's action has finished.</summary>
    AutoFollow,
}

public enum CueState { Idle, PreWait, Running, Done, Error }

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(AudioCue), "audio")]
[JsonDerivedType(typeof(PlaylistCue), "playlist")]
[JsonDerivedType(typeof(FadeCue), "fade")]
[JsonDerivedType(typeof(StopCue), "stop")]
[JsonDerivedType(typeof(WaitCue), "wait")]
[JsonDerivedType(typeof(GroupCue), "group")]
[JsonDerivedType(typeof(MemoCue), "memo")]
[JsonDerivedType(typeof(ObsCue), "obs")]
[JsonDerivedType(typeof(AtemCue), "atem")]
[JsonDerivedType(typeof(SongCue), "song")]
[JsonDerivedType(typeof(LightCue), "light")]
[JsonDerivedType(typeof(PresetCue), "preset")]
public abstract partial class Cue : ObservableObject
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [ObservableProperty] private string _number = "";
    [ObservableProperty] private string _name = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlannedText))]
    private string _notes = "";

    /// <summary>Planned start, or start and end: "11:07" or "11:07–11:22". Empty uses a time at the start of the notes.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlannedText))]
    private string _plannedTime = "";

    [JsonIgnore] public Engine.PlannedTime? Planned => Engine.PlannedTime.Parse(string.IsNullOrWhiteSpace(PlannedTime) ? Notes : PlannedTime);

    [JsonIgnore] public string PlannedText => Planned?.ToString() ?? "";

    [ObservableProperty] private double _preWait;
    [ObservableProperty] private double _postWait;
    [ObservableProperty] private ContinueMode _continue;

    /// <summary>Switched off: GO passes over it, and it does nothing when it fires in a chain.</summary>
    [ObservableProperty] private bool _disabled;

    public Guid? CategoryId { get; set; }

    [ObservableProperty][property: JsonIgnore] private Category? _category;

    /// <summary>The cue's own category, or the nearest one of the groups around it.</summary>
    [ObservableProperty][property: JsonIgnore] private Category? _shownCategory;

    [JsonIgnore] public abstract string Kind { get; }

    /// <summary>Length of the cue's action in seconds. Zero means instant; null means unknown or endless.</summary>
    [JsonIgnore] public virtual double? Duration => 0;

    // Runtime state. It MUST NOT be saved.
    [ObservableProperty][property: JsonIgnore] private CueState _state;
    [ObservableProperty][property: JsonIgnore] private double _elapsed;
    [ObservableProperty][property: JsonIgnore] private double _progress;
    [ObservableProperty][property: JsonIgnore] private string? _error;
    [ObservableProperty][property: JsonIgnore] private int _depth;
    [ObservableProperty][property: JsonIgnore] private bool _isStandby;

    /// <summary>True when the cue or a group around it is switched off.</summary>
    [ObservableProperty][property: JsonIgnore] private bool _isSkipped;

    /// <summary>True when the next GO plays this cue.</summary>
    [ObservableProperty][property: JsonIgnore] private bool _playsOnGo;

    /// <summary>The item the show is in, the cue of the last GO, and every cue still playing.</summary>
    [ObservableProperty][property: JsonIgnore] private bool _isLive;

    /// <summary>True when standby moves here after the next GO.</summary>
    [ObservableProperty][property: JsonIgnore] private bool _isAfterGo;

    /// <summary>Why this cue would fail if it fired now, or null.</summary>
    [ObservableProperty][property: JsonIgnore] private string? _warning;

    /// <summary>Title of the track a playlist plays now.</summary>
    [ObservableProperty][property: JsonIgnore] private string? _nowPlaying;

    /// <summary>True while the cue plays audio that can be restarted or moved.</summary>
    [ObservableProperty][property: JsonIgnore] private bool _canSeek;

    /// <summary>Seconds left in the action, or null when the length is unknown.</summary>
    [JsonIgnore] public double? Remaining => Duration is { } d ? Math.Max(0, d - Elapsed) : null;

    partial void OnElapsedChanged(double value) => OnPropertyChanged(nameof(Remaining));

    [JsonIgnore] public string DisplayName => string.IsNullOrWhiteSpace(Name) ? DefaultName() : Name;

    protected virtual string DefaultName() => Kind;

    partial void OnNameChanged(string value) => OnPropertyChanged(nameof(DisplayName));

    protected void NotifyDisplay()
    {
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(Duration));
    }
}

public partial class AudioCue : Cue
{
    [JsonIgnore] public override string Kind => "Audio";

    [ObservableProperty] private string _filePath = "";
    /// <summary>Output device id from the audio backend. Null uses the default device.</summary>
    [ObservableProperty] private string? _outputDevice = "";
    [ObservableProperty] private double _volumeDb;
    [ObservableProperty] private double _fadeIn;
    [ObservableProperty] private double _fadeOut;
    [ObservableProperty] private bool _loop;
    [ObservableProperty] private double _startTrim;
    /// <summary>End point in seconds from file start. Zero plays to the end of the file.</summary>
    [ObservableProperty] private double _endTrim;

    [ObservableProperty][property: JsonIgnore] private double? _fileLength;

    [JsonIgnore] public override double? Duration
    {
        get
        {
            if (Loop || FileLength is null) return null;
            var end = EndTrim > 0 ? Math.Min(EndTrim, FileLength.Value) : FileLength.Value;
            return Math.Max(0, end - StartTrim);
        }
    }

    protected override string DefaultName() =>
        string.IsNullOrEmpty(FilePath) ? "Audio" : Path.GetFileNameWithoutExtension(FilePath);

    partial void OnFilePathChanged(string value) => NotifyDisplay();

    // Older show files store null for the default device.
    partial void OnOutputDeviceChanged(string? value)
    {
        if (value is null) OutputDevice = "";
    }
    partial void OnFileLengthChanged(double? value) => NotifyDisplay();
    partial void OnLoopChanged(bool value) => NotifyDisplay();
    partial void OnStartTrimChanged(double value) => NotifyDisplay();
    partial void OnEndTrimChanged(double value) => NotifyDisplay();
}

/// <summary>Plays every audio file in a folder, one after another.</summary>
public partial class PlaylistCue : Cue
{
    [JsonIgnore] public override string Kind => "Playlist";

    [ObservableProperty] private string _folder = "";
    /// <summary>Output device id from the audio backend. Empty uses the default device.</summary>
    [ObservableProperty] private string? _outputDevice = "";
    [ObservableProperty] private double _volumeDb;
    /// <summary>Fade-in of the first track.</summary>
    [ObservableProperty] private double _fadeIn;
    [ObservableProperty] private bool _loop = true;
    [ObservableProperty] private bool _shuffle;

    /// <summary>Length of the track playing now. Null while nothing plays.</summary>
    [ObservableProperty][property: JsonIgnore] private double? _trackLength;

    [JsonIgnore] public override double? Duration => TrackLength;

    protected override string DefaultName() =>
        string.IsNullOrEmpty(Folder) ? "Playlist" : Path.GetFileName(Path.TrimEndingDirectorySeparator(Folder));

    partial void OnFolderChanged(string value) => NotifyDisplay();
    partial void OnTrackLengthChanged(double? value) => NotifyDisplay();
}

/// <summary>Base for cues that act on another cue.</summary>
public abstract partial class TargetedCue : Cue
{
    [ObservableProperty] private Guid? _targetId;

    [ObservableProperty][property: JsonIgnore] private Cue? _target;

    partial void OnTargetChanged(Cue? value)
    {
        TargetId = value?.Id;
        NotifyDisplay();
    }
}

public partial class FadeCue : TargetedCue
{
    [JsonIgnore] public override string Kind => "Fade";

    /// <summary>Target level in dB. -60 or lower is treated as silence.</summary>
    [ObservableProperty] private double _targetVolumeDb = -60;
    [ObservableProperty] private double _fadeTime = 3;
    [ObservableProperty] private bool _stopAtEnd = true;

    [JsonIgnore] public override double? Duration => FadeTime;

    protected override string DefaultName() => Target is null ? "Fade" : $"Fade {Target.DisplayName}";

    partial void OnFadeTimeChanged(double value) => NotifyDisplay();
}

public partial class StopCue : TargetedCue
{
    [JsonIgnore] public override string Kind => "Stop";

    [ObservableProperty] private double _fadeTime;

    [JsonIgnore] public override double? Duration => FadeTime;

    protected override string DefaultName() => Target is null ? "Stop all" : $"Stop {Target.DisplayName}";

    partial void OnFadeTimeChanged(double value) => NotifyDisplay();
}

public partial class WaitCue : Cue
{
    [JsonIgnore] public override string Kind => "Wait";

    [ObservableProperty] private double _waitTime = 1;

    [JsonIgnore] public override double? Duration => WaitTime;

    partial void OnWaitTimeChanged(double value) => NotifyDisplay();
}

public enum GroupMode { PlayAll, StepThrough }

public partial class GroupCue : Cue
{
    [JsonIgnore] public override string Kind => "Group";

    /// <summary>
    /// PlayAll fires every child at once. StepThrough makes GO enter the group:
    /// it fires the first child, and each further GO fires the next one.
    /// </summary>
    [ObservableProperty] private GroupMode _mode;

    /// <summary>Hides the children in the list. It changes nothing about playback.</summary>
    [ObservableProperty] private bool _collapsed;

    public ObservableCollection<Cue> Children { get; set; } = [];

    [JsonIgnore] public override double? Duration => Longest(Children);

    /// <summary>Length of cues that start together. Null when one is endless or unknown.</summary>
    internal static double? Longest(IEnumerable<Cue> cues)
    {
        double max = 0;
        foreach (var c in cues)
        {
            var d = c.Duration;
            if (d is null) return null;
            max = Math.Max(max, c.PreWait + d.Value);
        }
        return max;
    }
}

public partial class MemoCue : Cue
{
    [JsonIgnore] public override string Kind => "Memo";
}

public enum ObsAction
{
    SetProgramScene,
    SetPreviewScene,
    StudioTransition,
    ShowSource,
    HideSource,
    MuteInput,
    UnmuteInput,
    SetInputVolume,
    StartStream,
    StopStream,
    StartRecord,
    StopRecord,
    RestartMedia,
    PlayMedia,
    PauseMedia,
    SeekMedia,
}

public partial class ObsCue : Cue
{
    [JsonIgnore] public override string Kind => "OBS";

    [ObservableProperty] private string _connection = "";
    [ObservableProperty] private ObsAction _action;
    [ObservableProperty] private string _sceneName = "";
    [ObservableProperty] private string _sourceName = "";
    [ObservableProperty] private double _volumeDb;
    /// <summary>Position in seconds for <see cref="ObsAction.SeekMedia"/>.</summary>
    [ObservableProperty] private double _mediaTime;

    protected override string DefaultName() => Action switch
    {
        ObsAction.SetProgramScene or ObsAction.SetPreviewScene => $"{Connection}: {SceneName}",
        ObsAction.ShowSource or ObsAction.HideSource or ObsAction.MuteInput or ObsAction.UnmuteInput
            or ObsAction.SetInputVolume or ObsAction.RestartMedia or ObsAction.PlayMedia
            or ObsAction.PauseMedia or ObsAction.SeekMedia => $"{Connection}: {Action} {SourceName}",
        _ => $"{Connection}: {Action}",
    };

    partial void OnConnectionChanged(string value) => NotifyDisplay();
    partial void OnActionChanged(ObsAction value) => NotifyDisplay();
    partial void OnSceneNameChanged(string value) => NotifyDisplay();
    partial void OnSourceNameChanged(string value) => NotifyDisplay();
}

public enum AtemAction { CutToProgram, SetPreview, Cut, Auto, SetAux }

public partial class AtemCue : Cue
{
    [JsonIgnore] public override string Kind => "ATEM";

    [ObservableProperty] private string _connection = "";
    [ObservableProperty] private AtemAction _action;
    /// <summary>ATEM video source id, e.g. 1-8 inputs, 1000 bars, 3010 media player 1.</summary>
    [ObservableProperty] private int _source = 1;
    [ObservableProperty] private int _mixEffect;
    /// <summary>AUX output, numbered from 1 as on the switcher, for <see cref="AtemAction.SetAux"/>.</summary>
    [ObservableProperty] private int _aux = 1;

    protected override string DefaultName() => Action switch
    {
        AtemAction.SetAux => $"ATEM AUX {Aux} {AtemSources.NameOf(Source)}",
        AtemAction.CutToProgram => $"ATEM program {AtemSources.NameOf(Source)}",
        AtemAction.SetPreview => $"ATEM preview {AtemSources.NameOf(Source)}",
        _ => $"ATEM {Action}",
    };

    partial void OnActionChanged(AtemAction value) => NotifyDisplay();
    partial void OnSourceChanged(int value) => NotifyDisplay();
    partial void OnAuxChanged(int value) => NotifyDisplay();
}

public enum SongAction
{
    ShowSong,
    GoToNumber,
    NextSlide,
    PreviousSlide,
    NextSetlistSong,
    PreviousSetlistSong,
    LoadSetlist,
    Blank,
    Unblank,
    Clear,
}

/// <summary>Controls SongPresentation lyrics.</summary>
public partial class SongCue : Cue
{
    [JsonIgnore] public override string Kind => "Lyrics";

    [ObservableProperty] private string _connection = "";
    [ObservableProperty] private SongAction _action;
    [ObservableProperty] private string _songId = "";
    /// <summary>Title shown in the list. The song is found by <see cref="SongId"/>.</summary>
    [ObservableProperty] private string _songTitle = "";
    /// <summary>Zero-based slide to open the song on.</summary>
    [ObservableProperty] private int _slide;
    [ObservableProperty] private string _collection = "";
    [ObservableProperty] private string _songNumber = "";
    [ObservableProperty] private string _setlistName = "";

    protected override string DefaultName() => Action switch
    {
        SongAction.ShowSong => string.IsNullOrEmpty(SongTitle) ? "Show song" : $"Lyrics: {SongTitle}",
        SongAction.GoToNumber => $"Lyrics: {Collection} {SongNumber}".TrimEnd(),
        SongAction.LoadSetlist => $"Load setlist {SetlistName}",
        SongAction.NextSlide => "Lyrics: next slide",
        SongAction.PreviousSlide => "Lyrics: previous slide",
        SongAction.NextSetlistSong => "Lyrics: next song",
        SongAction.PreviousSetlistSong => "Lyrics: previous song",
        SongAction.Blank => "Lyrics: blank",
        SongAction.Unblank => "Lyrics: show",
        _ => "Lyrics: clear",
    };

    partial void OnActionChanged(SongAction value) => NotifyDisplay();
    partial void OnSongTitleChanged(string value) => NotifyDisplay();
    partial void OnCollectionChanged(string value) => NotifyDisplay();
    partial void OnSongNumberChanged(string value) => NotifyDisplay();
    partial void OnSetlistNameChanged(string value) => NotifyDisplay();
}

public enum LightProtocol { Osc, EthernetRemote }

public enum LightAction { Go, Activate, Release, SetLevel, FadeLevel, FlashOn, FlashOff, JumpToCue, Pause, Back }

/// <summary>Triggers a playback on a ChamSys QuickQ lighting console.</summary>
public partial class LightCue : Cue
{
    [JsonIgnore] public override string Kind => "Light";

    [ObservableProperty] private string _connection = "";
    [ObservableProperty] private LightAction _action;
    [ObservableProperty] private int _playback = 1;
    /// <summary>Level in percent, for <see cref="LightAction.SetLevel"/>.</summary>
    [ObservableProperty] private double _level = 100;
    /// <summary>Seconds, for <see cref="LightAction.FadeLevel"/>.</summary>
    [ObservableProperty] private double _fadeTime = 3;
    /// <summary>Start level in percent. Null starts from the last level CueDeck sent to the playback.</summary>
    [ObservableProperty] private double? _fadeFrom;
    /// <summary>Cue on the playback's cue stack, for <see cref="LightAction.JumpToCue"/>. MAY have a decimal part.</summary>
    [ObservableProperty] private string _cueNumber = "1";

    [JsonIgnore] public override double? Duration => Action == LightAction.FadeLevel ? FadeTime : 0;

    protected override string DefaultName() => Action switch
    {
        LightAction.SetLevel => $"Light PB {Playback} to {Level:0}%",
        LightAction.FadeLevel => $"Light PB {Playback} fade to {Level:0}% in {FadeTime:0.#}s",
        LightAction.JumpToCue => $"Light PB {Playback} cue {CueNumber}",
        LightAction.FlashOn => $"Light PB {Playback} flash on",
        LightAction.FlashOff => $"Light PB {Playback} flash off",
        _ => $"Light PB {Playback} {Action.ToString().ToLowerInvariant()}",
    };

    partial void OnActionChanged(LightAction value) { NotifyDisplay(); OnPropertyChanged(nameof(Duration)); }
    partial void OnFadeTimeChanged(double value) { NotifyDisplay(); OnPropertyChanged(nameof(Duration)); }
    partial void OnCueNumberChanged(string value) => NotifyDisplay();
    partial void OnPlaybackChanged(int value) => NotifyDisplay();
    partial void OnLevelChanged(double value) => NotifyDisplay();
}
