using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CueDeck.Core.Model;
using CueDeck.Core.Persistence;

namespace CueDeck.App.ViewModels;

// Show lock, undo and keeping the computer awake.
public sealed partial class MainViewModel
{
    private readonly UndoHistory _history = new();
    private readonly KeepAwake _awake = new();

    /// <summary>Locked: GO, stop and playback work, and nothing can change the show.</summary>
    [ObservableProperty] private bool _isLocked;

    partial void OnIsLockedChanged(bool value) =>
        StatusText = value ? "Locked: GO and stop work, editing is off" : "Unlocked";

    /// <summary>Every edit MUST call this first. It refuses while locked, and marks the point undo returns to.</summary>
    public bool BeginEdit()
    {
        if (IsLocked)
        {
            StatusText = "The show is locked. Unlock it at the top to make changes.";
            return false;
        }
        _history.Record(UndoHistory.TextOf(Show));
        return true;
    }

    [RelayCommand]
    private void Undo() => Step(_history.Undo, "Undone", "Nothing to undo");

    [RelayCommand]
    private void Redo() => Step(_history.Redo, "Redone", "Nothing to redo");

    private void Step(Func<string, string?> step, string done, string none)
    {
        if (IsLocked)
        {
            StatusText = "The show is locked. Unlock it at the top to make changes.";
            return;
        }
        // Undo replaces the cues, and a playing cue would lose its Stop button.
        if (Engine.IsAnythingRunning)
        {
            StatusText = "Stop what is playing first, then undo or redo";
            return;
        }
        if (step(UndoHistory.TextOf(Show)) is not { } text)
        {
            StatusText = none;
            return;
        }
        var standby = SelectedCue?.Id;
        var preset = SelectedPreset?.Id;
        var plan = SelectedPlan?.Id;
        SelectedCue = null;
        SelectedPreset = null;
        SelectedPlan = null;
        UndoHistory.Restore(Show, text);
        Changed();
        if (standby is { } s && View.Find(s) is { } cue) SelectedCue = cue;
        SelectedPreset = Show.Presets.FirstOrDefault(p => p.Id == preset);
        SelectedPlan = Show.Plans.FirstOrDefault(p => p.Id == plan);
        StatusText = done;
    }
}
