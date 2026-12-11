using CueDeck.Core.Model;

namespace CueDeck.Core.Persistence;

/// <summary>Earlier and later versions of the show as text. Folding a group is not a step.</summary>
public sealed class UndoHistory
{
    private const int Limit = 100;

    private readonly List<string> _undo = [];
    private readonly List<string> _redo = [];
    private string _now = "";

    /// <summary>What undo covers: cues, presets, categories and plans. Connections belong to the place, so they stay.</summary>
    public static string TextOf(Show show) => ShowFile.Serialize(new Show
    {
        Name = show.Name, Cues = show.Cues, Presets = show.Presets, Categories = show.Categories, Plans = show.Plans, PanicFadeSeconds = show.PanicFadeSeconds,
    });

    public void Reset(string text)
    {
        _undo.Clear();
        _redo.Clear();
        _now = text;
    }

    /// <summary>Notes the show as it is. A changed show makes one step.</summary>
    public void Record(string text)
    {
        if (!Same(text, _now))
        {
            _undo.Add(_now);
            if (_undo.Count > Limit) _undo.RemoveAt(0);
            _redo.Clear();
        }
        _now = text;
    }

    /// <summary>Takes the text of the show now. Returns the version before it, or null.</summary>
    public string? Undo(string text)
    {
        Record(text);
        return Step(_undo, _redo);
    }

    public string? Redo(string text)
    {
        Record(text);
        return Step(_redo, _undo);
    }

    private string? Step(List<string> from, List<string> to)
    {
        if (from.Count == 0) return null;
        to.Add(_now);
        _now = from[^1];
        from.RemoveAt(from.Count - 1);
        return _now;
    }

    /// <summary>Puts a version back into the open show. Cues with the same id keep their fold state and file length.</summary>
    public static void Restore(Show show, string text)
    {
        var old = show.AllCuesAndPresets().ToLookup(c => c.Id);
        var back = ShowFile.Deserialize(text, show.BaseDirectory);
        foreach (var c in back.AllCuesAndPresets())
        {
            var was = old[c.Id].FirstOrDefault();
            if (c is GroupCue g && was is GroupCue wasGroup) g.Collapsed = wasGroup.Collapsed;
            if (c is AudioCue a && was is AudioCue wasAudio && wasAudio.FilePath == a.FilePath) a.FileLength = wasAudio.FileLength;
        }
        show.Name = back.Name;
        show.PanicFadeSeconds = back.PanicFadeSeconds;
        Replace(show.Categories, back.Categories);
        Replace(show.Presets, back.Presets);
        Replace(show.Plans, back.Plans);
        Replace(show.Cues, back.Cues);
    }

    private static void Replace<T>(System.Collections.ObjectModel.ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (var i in items) target.Add(i);
    }

    private static bool Same(string a, string b) => a == b || Lines(a).SequenceEqual(Lines(b));

    private static IEnumerable<string> Lines(string text) => text.Split('\n').Where(l => !l.TrimStart().StartsWith("\"collapsed\":"));
}
