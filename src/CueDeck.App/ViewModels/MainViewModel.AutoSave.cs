using CueDeck.Core.Model;
using CueDeck.Core.Persistence;

namespace CueDeck.App.ViewModels;

public sealed partial class MainViewModel
{
    private string _savedText = "";
    private string _seenText = "";
    private Task _writing = Task.CompletedTask;

    // Passwords are not in the show file, but a changed one MUST be saved too.
    private static string Snapshot(Show show) =>
        ShowFile.Serialize(show) + string.Join('\n', show.ObsConnections.Select(c => c.Password));

    private void MarkSaved() => _savedText = _seenText = Snapshot(Show);

    /// <summary>Runs every two seconds. Saves once the show has stayed the same between two looks, so not in the middle of typing.</summary>
    private async Task AutoSaveAsync()
    {
        if (!_writing.IsCompleted) return;
        var show = Show;
        var text = Snapshot(show);
        if (text == _savedText) return;
        IsDirty = true;
        var settled = text == _seenText;
        _seenText = text;
        // Typing in a field has no edit command, so a pause makes the undo step.
        if (settled) _history.Record(UndoHistory.TextOf(show));
        // A new show has no file until the operator picks one.
        if (!settled || ShowPath is not { } path) return;
        try
        {
            var content = ShowFile.Prepare(show, path);
            var saved = Snapshot(show);
            // A slow drive MUST NOT hold up GO.
            _writing = Task.Run(() => ShowFile.Write(path, content));
            await _writing;
            if (show != Show) return;
            _savedText = saved;
            IsDirty = Snapshot(show) != saved;
        }
        catch (Exception ex)
        {
            StatusText = $"Could not autosave: {ex.Message}";
        }
    }

    /// <summary>Saves what is left before the show closes.</summary>
    private void FlushAutoSave()
    {
        try
        {
            _writing.Wait(TimeSpan.FromSeconds(3));
        }
        catch (AggregateException) { /* The save below tries again. */ }
        if (ShowPath is { } path && Snapshot(Show) != _savedText) Save(path);
    }
}
