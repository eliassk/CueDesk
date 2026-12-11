using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CueDeck.Core.Model;

/// <summary>One line of a plan: a heading, or an item with a time and cues of the show.</summary>
public sealed class PlanEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public bool IsHeading { get; set; }
    public string Name { get; set; } = "";
    public string PlannedTime { get; set; } = "";
    public string Notes { get; set; } = "";

    /// <summary>Cues of the show in the order they run here. The cues themselves stay in the show.</summary>
    public List<Guid> Cues { get; set; } = [];
}

/// <summary>Another running order over the same cues, such as a rehearsal. A cue appears in it at most once.</summary>
public sealed partial class RunPlan : ObservableObject
{
    public Guid Id { get; set; } = Guid.NewGuid();
    [ObservableProperty] private string _name = "Rehearsal";
    public ObservableCollection<PlanEntry> Entries { get; set; } = [];

    [GeneratedRegex(@"^(\d{1,2})[:.](\d{2})(?:\s*[-–—]\s*(\d{1,2})[:.](\d{2}))?(?!\d)\s*[-–—:]?\s*(.*)$")]
    private static partial Regex TimedLine();

    /// <summary>
    /// Reads a pasted plan. A line that starts with a time is an item; any other line is a heading.
    /// Lines before the first time name the plan.
    /// </summary>
    public static RunPlan FromText(string text)
    {
        var plan = new RunPlan();
        var title = new List<string>();
        foreach (var line in text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
        {
            var m = TimedLine().Match(line);
            if (m.Success)
            {
                var end = m.Groups[3].Success ? $"–{m.Groups[3].Value}:{m.Groups[4].Value}" : "";
                plan.Entries.Add(new PlanEntry { PlannedTime = $"{m.Groups[1].Value}:{m.Groups[2].Value}{end}", Name = m.Groups[5].Value });
            }
            else if (plan.Entries.Count == 0) title.Add(line);
            else plan.Entries.Add(new PlanEntry { IsHeading = true, Name = line });
        }
        if (title.Count > 0) plan.Name = string.Join(" · ", title);
        return plan;
    }

    public PlanEntry? EntryOf(Guid cue) => Entries.FirstOrDefault(e => e.Cues.Contains(cue));

    /// <summary>Puts a cue into an item, and takes it out of the one it was in.</summary>
    public void Place(Guid cue, PlanEntry entry, int index)
    {
        if (EntryOf(cue) is { } from)
        {
            if (from == entry && from.Cues.IndexOf(cue) < index) index--;
            from.Cues.Remove(cue);
        }
        entry.Cues.Insert(Math.Clamp(index, 0, entry.Cues.Count), cue);
    }

    /// <summary>
    /// The plan as a list of groups to show: headings on top, items in them, and the show's own cues in the items.
    /// Pass the list shown before, so folded items stay folded.
    /// </summary>
    public Show View(Show show, Show? before = null)
    {
        var known = show.AllCues().ToDictionary(c => c.Id);
        var folded = before?.AllCues().OfType<PlanItemCue>().Where(c => c.Collapsed).Select(c => c.Id).ToHashSet() ?? [];
        var view = new Show { Name = Name, BaseDirectory = show.BaseDirectory };
        // Items before the first heading sit under the plan's name.
        var section = new PlanItemCue(null) { Id = Id, Name = Name };
        view.Cues.Add(section);
        var number = 0;
        foreach (var entry in Entries)
        {
            var row = new PlanItemCue(entry)
            {
                Id = entry.Id, Name = entry.Name, PlannedTime = entry.PlannedTime, Notes = entry.Notes, Collapsed = folded.Contains(entry.Id),
            };
            row.PropertyChanged += WriteBack;
            if (entry.IsHeading)
            {
                view.Cues.Add(section = row);
                continue;
            }
            row.Number = $"P{++number}";
            foreach (var id in entry.Cues)
                if (known.TryGetValue(id, out var cue)) row.Children.Add(cue);
            section.Children.Add(row);
        }
        if (view.Cues[0] is PlanItemCue { Children.Count: 0 } && view.Cues.Count > 1) view.Cues.RemoveAt(0);
        return view;
    }

    private static void WriteBack(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not PlanItemCue { Entry: { } entry } row) return;
        if (e.PropertyName == nameof(Cue.Name)) entry.Name = row.Name;
        if (e.PropertyName == nameof(Cue.PlannedTime)) entry.PlannedTime = row.PlannedTime;
        if (e.PropertyName == nameof(Cue.Notes)) entry.Notes = row.Notes;
    }
}

/// <summary>A plan's line in the cue list. It is built for display, never saved and never played.</summary>
public sealed class PlanItemCue : GroupCue
{
    public PlanItemCue(PlanEntry? entry)
    {
        Entry = entry;
        Mode = GroupMode.StepThrough;
    }

    /// <summary>Null for the line with the plan's name.</summary>
    [JsonIgnore] public PlanEntry? Entry { get; }

    [JsonIgnore] public bool IsHeading => Entry is null or { IsHeading: true };

    public override string Kind => IsHeading ? "Plan" : "Item";
    public override double? Duration => 0;
}
