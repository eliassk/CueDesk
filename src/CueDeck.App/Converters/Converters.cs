using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using CueDeck.Core.Control;
using CueDeck.Core.Model;

namespace CueDeck.App.Converters;

/// <summary>Seconds as m:ss.f. Null shows as an infinity sign.</summary>
public sealed class TimeConverter : IValueConverter
{
    public static readonly TimeConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        null => "∞",
        double d when d <= 0 && parameter is "blank" => "",
        double d => Format(d),
        _ => "",
    };

    public static string Format(double s)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, s));
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss\.f");
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class StateBrushConverter : IValueConverter
{
    public static readonly StateBrushConverter Instance = new();

    private static readonly IBrush Running = new SolidColorBrush(Color.Parse("#3D8BF2"));
    private static readonly IBrush PreWait = new SolidColorBrush(Color.Parse("#9B6BF2"));
    private static readonly IBrush Error = new SolidColorBrush(Color.Parse("#D9433F"));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        CueState.Running => Running,
        CueState.PreWait => PreWait,
        CueState.Error => Error,
        _ => Brushes.Transparent,
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class LinkBrushConverter : IValueConverter
{
    public static readonly LinkBrushConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        LinkStatus.Connected => new SolidColorBrush(Color.Parse("#1FA35B")),
        LinkStatus.Connecting => new SolidColorBrush(Color.Parse("#F2B33D")),
        LinkStatus.Failed => new SolidColorBrush(Color.Parse("#D9433F")),
        _ => new SolidColorBrush(Color.Parse("#5A6070")),
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class ContinueGlyphConverter : IValueConverter
{
    public static readonly ContinueGlyphConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        ContinueMode.AutoContinue => "↳ continue",
        ContinueMode.AutoFollow => "↓ follow",
        _ => "",
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class KindBrushConverter : IValueConverter
{
    public static readonly KindBrushConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        "Audio" => new SolidColorBrush(Color.Parse("#3D8BF2")),
        "Playlist" => new SolidColorBrush(Color.Parse("#3DBE7A")),
        "Fade" => new SolidColorBrush(Color.Parse("#6BC5F2")),
        "Stop" => new SolidColorBrush(Color.Parse("#D9433F")),
        "Wait" => new SolidColorBrush(Color.Parse("#9B6BF2")),
        "Group" => new SolidColorBrush(Color.Parse("#F2B33D")),
        "Item" or "Plan" => new SolidColorBrush(Color.Parse("#E8EBF2")),
        "OBS" => new SolidColorBrush(Color.Parse("#B4BCCC")),
        "ATEM" => new SolidColorBrush(Color.Parse("#F27B3D")),
        "Lyrics" => new SolidColorBrush(Color.Parse("#E36FD6")),
        "Light" => new SolidColorBrush(Color.Parse("#F2E14C")),
        "Preset" => new SolidColorBrush(Color.Parse("#3CC5C9")),
        _ => new SolidColorBrush(Color.Parse("#5A6070")),
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>A #RRGGBB text as a brush. The parameter "tint" makes it faint for row backgrounds.</summary>
public sealed class HexBrushConverter : IValueConverter
{
    public static readonly HexBrushConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string s || !Color.TryParse(s, out var c)) return Brushes.Transparent;
        return new SolidColorBrush(parameter is "tint" ? Color.FromArgb(0x26, c.R, c.G, c.B) : c);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class PauseGlyphConverter : IValueConverter
{
    public static readonly PauseGlyphConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is true ? "❚❚" : "▶";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>True for rows that hold other rows.</summary>
public sealed class FoldsConverter : IValueConverter
{
    public static readonly FoldsConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is CueDeck.Core.Model.GroupCue;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class FoldGlyphConverter : IValueConverter
{
    public static readonly FoldGlyphConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is true ? "▸" : "▾";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class DepthIndentConverter : IValueConverter
{
    public static readonly DepthIndentConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        new Avalonia.Thickness(value is int d ? d * 22 : 0, 0, 0, 0);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class AtemSourceNameConverter : IValueConverter
{
    public static readonly AtemSourceNameConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int id ? $"{AtemSources.NameOf(id)}  ({id})" : "";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public static class Lists
{
    public static ContinueMode[] ContinueModes { get; } = Enum.GetValues<ContinueMode>();
    public static ObsAction[] ObsActions { get; } = Enum.GetValues<ObsAction>();
    public static AtemAction[] AtemActions { get; } = Enum.GetValues<AtemAction>();
    public static GroupMode[] GroupModes { get; } = Enum.GetValues<GroupMode>();
    public static SongAction[] SongActions { get; } = Enum.GetValues<SongAction>();
    public static LightAction[] LightActions { get; } = Enum.GetValues<LightAction>();
    public static LightProtocol[] LightProtocols { get; } = Enum.GetValues<LightProtocol>();
    public static IReadOnlyList<int> AtemSourceIds => AtemSources.TelevisionStudioHd;
}

public sealed class KindTintConverter : IValueConverter
{
    public static readonly KindTintConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var c = ((SolidColorBrush)KindBrushConverter.Instance.Convert(value, targetType, parameter, culture)).Color;
        return new SolidColorBrush(Color.FromArgb(0x2E, c.R, c.G, c.B));
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class KindGlyphConverter : IValueConverter
{
    public static readonly KindGlyphConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        "Audio" => "♪",
        "Fade" => "◢",
        "Stop" => "■",
        "Wait" => "◷",
        "Group" => "▤",
        "OBS" => "◉",
        "ATEM" => "⇄",
        _ => "✎",
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class RemainingConverter : IValueConverter
{
    public static readonly RemainingConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is double d ? "−" + TimeConverter.Format(d) : "loop";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class ContinueLabelConverter : IValueConverter
{
    public static readonly ContinueLabelConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        ContinueMode.AutoContinue => "Auto-continue: start the next cue after post-wait",
        ContinueMode.AutoFollow => "Auto-follow: start the next cue when this one ends",
        _ => "Do not continue: wait for GO",
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Maps a device id to its entry in the device list and back.</summary>
public sealed class DeviceConverter : IValueConverter
{
    public static readonly DeviceConverter Instance = new();

    public static IReadOnlyList<CueDeck.Core.Audio.AudioDeviceInfo> Devices { get; set; } = [];

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Devices.FirstOrDefault(d => d.Id == ((value as string) ?? "")) ?? Devices.FirstOrDefault();

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        (value as CueDeck.Core.Audio.AudioDeviceInfo)?.Id ?? "";
}

/// <summary>
/// Stable lists for pickers inside inspector templates. A ComboBox MUST have its items
/// before its selection binds, or it drops the selection.
/// </summary>
public static class Shared
{
    public static System.Collections.ObjectModel.ObservableCollection<Cue> Rows { get; } = [];
    public static System.Collections.ObjectModel.ObservableCollection<ObsConnectionConfig> ObsConnections { get; } = [];
    public static System.Collections.ObjectModel.ObservableCollection<AtemConnectionConfig> AtemConnections { get; } = [];
    public static System.Collections.ObjectModel.ObservableCollection<SongConnectionConfig> SongConnections { get; } = [];
    public static System.Collections.ObjectModel.ObservableCollection<LightConnectionConfig> LightConnections { get; } = [];
    public static System.Collections.ObjectModel.ObservableCollection<CueDeck.Core.Control.SongInfo> Songs { get; } = [];
    public static System.Collections.ObjectModel.ObservableCollection<string> Setlists { get; } = [];
}

public sealed class SongActionLabelConverter : IValueConverter
{
    public static readonly SongActionLabelConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        SongAction.ShowSong => "Show a song",
        SongAction.GoToNumber => "Show song by collection and number",
        SongAction.NextSlide => "Next slide",
        SongAction.PreviousSlide => "Previous slide",
        SongAction.NextSetlistSong => "Next song in setlist",
        SongAction.PreviousSetlistSong => "Previous song in setlist",
        SongAction.LoadSetlist => "Load a saved setlist",
        SongAction.Blank => "Blank the displays",
        SongAction.Unblank => "Show the displays again",
        SongAction.Clear => "Clear the live song",
        _ => value?.ToString() ?? "",
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class LightActionLabelConverter : IValueConverter
{
    public static readonly LightActionLabelConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        LightAction.Go => "Go: next cue on the playback",
        LightAction.Activate => "Activate playback",
        LightAction.Release => "Release playback",
        LightAction.SetLevel => "Set playback level",
        LightAction.FadeLevel => "Fade playback level over time",
        LightAction.FlashOn => "Flash on (OSC only)",
        LightAction.FlashOff => "Flash off (OSC only)",
        LightAction.JumpToCue => "Jump to cue on the playback",
        LightAction.Pause => "Pause playback (OSC only)",
        LightAction.Back => "Back one cue (Ethernet Remote only)",
        _ => value?.ToString() ?? "",
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Row button glyph: play when idle, stop while the cue runs.</summary>
public sealed class PlayGlyphConverter : IValueConverter
{
    public static readonly PlayGlyphConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is CueState.Running or CueState.PreWait ? "■" : "▶";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Shows the level field for the actions that use it.</summary>
/// <summary>Tells which fields an OBS action uses, so the inspector shows only those.</summary>
public sealed class ObsFieldConverter(Func<ObsAction, bool> uses) : IValueConverter
{
    public static readonly ObsFieldConverter Scene = new(a => a is ObsAction.SetProgramScene or ObsAction.SetPreviewScene or ObsAction.ShowSource or ObsAction.HideSource);
    public static readonly ObsFieldConverter Source = new(a => a is ObsAction.ShowSource or ObsAction.HideSource or ObsAction.MuteInput or ObsAction.UnmuteInput
        or ObsAction.SetInputVolume or ObsAction.RestartMedia or ObsAction.PlayMedia or ObsAction.PauseMedia or ObsAction.SeekMedia);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is ObsAction a && uses(a);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Shows an action such as SetProgramScene as "Set program scene".</summary>
public sealed class ActionLabelConverter : IValueConverter
{
    public static readonly ActionLabelConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var words = System.Text.RegularExpressions.Regex.Replace(value?.ToString() ?? "", "(?<=[a-z])(?=[A-Z])", " ");
        return words.Length == 0 ? "" : words[0] + words[1..].ToLowerInvariant();
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class LightFieldConverter : IValueConverter
{
    public static readonly LightFieldConverter Level = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is LightAction.SetLevel or LightAction.FadeLevel;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class GroupModeLabelConverter : IValueConverter
{
    public static readonly GroupModeLabelConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is GroupMode.StepThrough ? "Step through, one cue per GO" : "Play all at once";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
