using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CueDeck.Core.Engine;
using CueDeck.Core.Model;

namespace CueDeck.App.ViewModels;

/// <summary>A view button above the cue list. No plan means the full show.</summary>
public sealed record ViewChoice(string Name, RunPlan? Plan, bool IsOpen);

// Rehearsal plans: another running order over the show's own cues.
public sealed partial class MainViewModel
{
    private Show? _planView;

    /// <summary>What the list, GO, timing and the plan page follow: the open plan, or the show itself.</summary>
    public Show View => _planView ?? Show;

    public RunPlan? ActivePlan { get; private set; }
    public bool IsPlanOpen => ActivePlan is not null;
    public bool HasPlans => Show.Plans.Count > 0;

    public ObservableCollection<ViewChoice> ViewChoices { get; } = [];

    // Clicking the open view again MUST NOT reset its timing.
    [RelayCommand]
    private void PickView(ViewChoice? choice)
    {
        if (choice is not null && choice.Plan != ActivePlan) OpenPlan(choice.Plan);
    }

    /// <summary>Shows a plan in the list, or the full show for null. Timing starts again.</summary>
    public void OpenPlan(RunPlan? plan)
    {
        ActivePlan = plan;
        LastFired = null;
        Schedule.Reset();
        SelectedCue = null;
        RebuildRows();
        StatusText = plan is null ? "Showing the full show" : $"Showing {plan.Name}";
    }

    /// <summary>Puts a cue on standby. A cue outside the open plan brings the full show back.</summary>
    public void StandBy(Cue cue)
    {
        if (View.Find(cue.Id) is null) OpenPlan(null);
        SelectedCue = cue;
    }

    private void RebuildView()
    {
        if (ActivePlan is { } p) ActivePlan = Show.Plans.FirstOrDefault(x => x.Id == p.Id);
        _planView = ActivePlan?.View(Show, _planView);
        // Undo and plan changes replace row objects, so find them again by id.
        if (LastFired is { } fired) LastFired = View.Find(fired.Id);
        Schedule.Rebind(View);

        var want = Show.Plans.Select(x => new ViewChoice(x.Name, x, x == ActivePlan)).Prepend(new ViewChoice("Full show", null, ActivePlan is null)).ToList();
        if (!want.SequenceEqual(ViewChoices)) Sync(ViewChoices, want);
        var used = ActivePlan?.Entries.SelectMany(e => e.Cues).ToHashSet() ?? [];
        Sync(PlanChoices, ActivePlan is null ? [] : PlanView.Items(Show).Where(c => !used.Contains(c.Id)));
        OnPropertyChanged(nameof(HasPlans));
        OnPropertyChanged(nameof(IsPlanOpen));
    }

    /// <summary>The row standby moves to after this one. Headings are passed over.</summary>
    private Cue? NextStandby(Cue cue)
    {
        var next = cue is PlanItemCue ? RowAfter(cue) : Engine.NextAfterGo(cue, _allRows);
        while (next is PlanItemCue { IsHeading: true }) next = RowAfter(next);
        return next;
    }

    private Cue? RowAfter(Cue cue) => _allRows.SkipWhile(c => c != cue).Skip(1).FirstOrDefault();

    /// <summary>The plan item that holds the cue directly, so moving or deleting it changes only the plan.</summary>
    private PlanItemCue? PlanItemOf(Cue cue) =>
        ActivePlan is null ? null : View.AllCues().OfType<PlanItemCue>().FirstOrDefault(i => !i.IsHeading && i.Children.Contains(cue));

    private bool IsPlanRow(Cue cue) => cue is PlanItemCue || PlanItemOf(cue) is not null;

    private bool NeedsFullShow(Cue? cue)
    {
        if (ActivePlan is null || cue is not null && !IsPlanRow(cue)) return false;
        StatusText = "Switch to the full show above the list to do that";
        return true;
    }

    // ---- Editing a plan ----

    /// <summary>Items of the show that the open plan does not have yet.</summary>
    public ObservableCollection<Cue> PlanChoices { get; } = [];

    [ObservableProperty] private Cue? _planPick;
    [ObservableProperty] private RunPlan? _selectedPlan;
    [ObservableProperty] private string _planText = "";

    [RelayCommand]
    private void AddToPlanItem(PlanItemCue? item)
    {
        if (ActivePlan is not { } plan || item?.Entry is not { IsHeading: false } entry || PlanPick is not { } cue || !BeginEdit()) return;
        plan.Place(cue.Id, entry, entry.Cues.Count);
        PlanPick = null;
        Changed();
    }

    [RelayCommand]
    private void AddPlanItem()
    {
        if (ActivePlan is not { } plan || !BeginEdit()) return;
        var after = (SelectedCue as PlanItemCue ?? (SelectedCue is { } c ? PlanItemOf(c) : null))?.Entry;
        var entry = new PlanEntry { Name = "New item" };
        plan.Entries.Insert(after is null ? plan.Entries.Count : plan.Entries.IndexOf(after) + 1, entry);
        Changed();
        SelectedCue = View.Find(entry.Id);
    }

    [RelayCommand]
    private void CreatePlan()
    {
        if (!BeginEdit()) return;
        var plan = RunPlan.FromText(PlanText);
        if (plan.Entries.Count == 0) plan.Entries.Add(new PlanEntry { Name = "New item" });
        Show.Plans.Add(plan);
        SelectedPlan = plan;
        PlanText = "";
        IsDirty = true;
        OpenPlan(plan);
    }

    [RelayCommand]
    private void ShowPlan(RunPlan? plan) => OpenPlan(plan);

    [RelayCommand]
    private void DeletePlan()
    {
        if (SelectedPlan is not { } plan || !BeginEdit()) return;
        Show.Plans.Remove(plan);
        SelectedPlan = null;
        IsDirty = true;
        if (ActivePlan == plan) OpenPlan(null);
        else RebuildRows();
        StatusText = $"Deleted the plan {plan.Name}. The cues stay in the show";
    }

    [ObservableProperty] private bool _isAddOpen;

    // A new cue on a plan's line goes into the plan and into the show. A group takes it as in the full show.
    private bool InsertInPlan(Cue cue)
    {
        if (ActivePlan is null || SelectedCue is not { } at || !IsPlanRow(at) || at is GroupCue and not PlanItemCue) return false;
        var item = at as PlanItemCue ?? PlanItemOf(at)!;
        if (item.Entry is not { IsHeading: false } entry)
        {
            StatusText = "Select an item of the plan first, not a heading";
            return true;
        }
        // In the show it goes after the cue it follows here, or to the end when the item is empty.
        var after = at is PlanItemCue ? item.Children.LastOrDefault() : at;
        if (after is not null && Show.ContainerOf(after) is { } list) list.Insert(list.IndexOf(after) + 1, cue);
        else Show.Cues.Add(cue);
        entry.Cues.Insert(after is null ? entry.Cues.Count : entry.Cues.IndexOf(after.Id) + 1, cue.Id);
        if (View.Find(item.Id) is { } row) row.Collapsed = false;
        Changed();
        SelectedCue = cue;
        StatusText = after is null ? "Added here and at the end of the full show" : $"Added here and in the full show, after {after.DisplayName}";
        return true;
    }

    // Takes a line or a cue out of the plan. The show keeps the cue.
    private bool RemoveFromPlan(Cue cue)
    {
        if (ActivePlan is not { } plan || !IsPlanRow(cue)) return false;
        var next = RowAfter(Show.Walk([cue]).Last())?.Id;
        if (cue is PlanItemCue { Entry: { } entry }) plan.Entries.Remove(entry);
        else if (PlanItemOf(cue)?.Entry is { } from) from.Cues.Remove(cue.Id);
        else return true;
        Changed();
        if (next is { } id && View.Find(id) is { } row) SelectedCue = row;
        StatusText = $"Took {cue.DisplayName} out of {plan.Name}. The show keeps its cues";
        return true;
    }

    private bool MoveInPlan(Cue cue, int delta)
    {
        if (ActivePlan is not { } plan || !IsPlanRow(cue)) return false;
        if (cue is PlanItemCue { Entry: { } entry })
        {
            var i = plan.Entries.IndexOf(entry);
            if (i + delta >= 0 && i + delta < plan.Entries.Count) plan.Entries.Move(i, i + delta);
        }
        else if (PlanItemOf(cue)?.Entry is { } from)
        {
            var i = from.Cues.IndexOf(cue.Id) + delta;
            if (i >= 0 && i < from.Cues.Count)
            {
                from.Cues.Remove(cue.Id);
                from.Cues.Insert(i, cue.Id);
            }
            else
            {
                // At the edge of an item the cue goes on into the one beside it.
                var items = plan.Entries.Where(e => !e.IsHeading).ToList();
                if (items.ElementAtOrDefault(items.IndexOf(from) + delta) is { } to) plan.Place(cue.Id, to, delta > 0 ? 0 : to.Cues.Count);
            }
        }
        Changed();
        SelectedCue = View.Find(cue.Id);
        return true;
    }

    private bool CanMoveInPlan(Cue cue, Cue target, DropPlace place)
    {
        if (cue is PlanItemCue { Entry: not null }) return place != DropPlace.Into && target is PlanItemCue { Entry: not null };
        if (cue is PlanItemCue) return false;
        return place == DropPlace.Into ? target is PlanItemCue { IsHeading: false } : PlanItemOf(target) is not null;
    }

    private void DropInPlan(Cue cue, Cue target, DropPlace place)
    {
        if (ActivePlan is not { } plan) return;
        var after = place == DropPlace.After ? 1 : 0;
        if (cue is PlanItemCue { Entry: { } moved } && target is PlanItemCue { Entry: { } anchor })
        {
            plan.Entries.Remove(moved);
            plan.Entries.Insert(plan.Entries.IndexOf(anchor) + after, moved);
        }
        else if (target is PlanItemCue { Entry: { } into }) plan.Place(cue.Id, into, into.Cues.Count);
        else if (PlanItemOf(target)?.Entry is { } entry) plan.Place(cue.Id, entry, entry.Cues.IndexOf(target.Id) + after);
        Changed();
        SelectedCue = View.Find(cue.Id);
    }
}
