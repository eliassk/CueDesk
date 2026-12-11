using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CueDeck.Core.Engine;
using CueDeck.Core.Model;

namespace CueDeck.App.ViewModels;

// The "to fix" view: every problem with its cues, and a walk through them.
public sealed partial class MainViewModel
{
    // Cues with a problem, each once, in the order of the list.
    private List<Cue> _toFix = [];

    public ObservableCollection<Problem> Problems { get; } = [];

    [ObservableProperty] private bool _isFixOpen;
    [ObservableProperty] private string _fixCount = "";
    [ObservableProperty] private string _fixPosition = "";

    /// <summary>Follows the open view, so a rehearsal lists only what it needs.</summary>
    private void ShowProblems()
    {
        var now = ShowCheck.Problems(View);
        // Rebuilding the same list would make the buttons flicker under the mouse.
        if (!now.SequenceEqual(Problems)) Sync(Problems, now);
        var bad = now.SelectMany(p => p.Cues).ToHashSet();
        _toFix = _allRows.Where(bad.Contains).ToList();
        FixCount = _toFix.Count == 0 ? "" : $"⚠  {_toFix.Count} to fix";
        if (_toFix.Count == 0) IsFixOpen = false;
        ShowFixPosition();
    }

    private void ShowFixPosition()
    {
        var at = SelectedCue is { } c ? _toFix.IndexOf(c) : -1;
        FixPosition = at < 0 ? "" : $"{at + 1} of {_toFix.Count}";
    }

    [RelayCommand]
    private void FixNext() => FixStep(1);

    [RelayCommand]
    private void FixPrevious() => FixStep(-1);

    // Starts from the selected row, so the walk goes on from a cue that was just fixed.
    private void FixStep(int by)
    {
        if (_toFix.Count == 0) return;
        var order = _allRows.Select((c, i) => (c, i)).ToDictionary(x => x.c, x => x.i);
        var here = SelectedCue is { } s && order.TryGetValue(s, out var i) ? i : -1;
        ShowToFix(by > 0
            ? _toFix.FirstOrDefault(c => order[c] > here) ?? _toFix[0]
            : _toFix.LastOrDefault(c => order[c] < here) ?? _toFix[^1]);
    }

    [RelayCommand]
    private void ShowToFix(Cue? cue)
    {
        if (cue is null || View.Find(cue.Id) is null) return;
        SelectedCue = cue;
        Tab = 0;
    }

    [RelayCommand]
    private void OpenConnections() => Tab = 3;
}
