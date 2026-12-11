using CueDeck.Core.Model;

namespace CueDeck.Core.Engine;

public sealed record PlanItem(string Number, string Name, string Notes, string? Time, string? Category, string? Color, bool IsNow, bool IsNext)
{
    /// <summary>Planned times as "16:10", also when they come from the notes.</summary>
    public string? Start { get; init; }
    public string? End { get; init; }
}

public sealed record PlanSection(string? Name, List<PlanItem> Items);

/// <summary>The running order for people who only watch: sections and items, without the cues inside them.</summary>
public sealed record PlanView(string Title, PlanItem? Now, PlanItem? Next, List<PlanSection> Sections)
{
    /// <summary>Whole minutes off the plan: positive is behind, negative is ahead, null is unknown.</summary>
    public int? OffsetMinutes { get; init; }

    /// <summary>When the current item started, in milliseconds since 1970.</summary>
    public long? StartedAt { get; init; }
    public string? PlannedEnd { get; init; }

    /// <summary>The plan with the timing of the running show.</summary>
    public PlanView With(Schedule schedule, Show show, int? offsetMinutes) => this with
    {
        OffsetMinutes = offsetMinutes,
        StartedAt = schedule.Current is null ? null : new DateTimeOffset(schedule.Started).ToUnixTimeMilliseconds(),
        PlannedEnd = Text(schedule.PlannedEnd(show)),
    };

    private static string? Text(TimeSpan? t) => t?.ToString(@"hh\:mm");

    // A step-through group at the top is a section. Everything else at the top is an item by itself.
    private static bool IsSection(Cue c) => c is GroupCue { Mode: GroupMode.StepThrough, Children.Count: > 0 };

    public static List<Cue> Items(Show show) =>
        show.Cues.SelectMany(c => IsSection(c) ? ((GroupCue)c).Children : (IEnumerable<Cue>)[c]).ToList();

    /// <summary>The item a cue belongs to, or null.</summary>
    public static Cue? ItemOf(Show show, Cue? cue)
    {
        if (cue is null) return null;
        // Standby on a section means its first item.
        if (IsSection(cue) && show.Cues.Contains(cue)) cue = ((GroupCue)cue).Children[0];
        return Items(show).FirstOrDefault(i => Show.Walk([i]).Contains(cue));
    }

    /// <param name="fired">Cue of the last GO, or null before the first one.</param>
    /// <param name="standby">Cue the next GO fires.</param>
    public static PlanView Build(Show show, Cue? fired, Cue? standby)
    {
        var items = Items(show);
        var now = ItemOf(show, fired);
        var next = ItemOf(show, standby);
        // While GO still steps through the current item, the next one is the item after it.
        if (next is not null && next == now) next = items.ElementAtOrDefault(items.IndexOf(next) + 1);

        PlanItem Item(Cue c) => new(c.Number, c.DisplayName, c.Notes,
            // A time taken from the notes is already in them.
            string.IsNullOrWhiteSpace(c.PlannedTime) ? null : c.PlannedText, c.ShownCategory?.Name, c.ShownCategory?.Color, c == now, c == next)
        {
            Start = Text(c.Planned?.Start), End = Text(c.Planned?.End),
        };

        var sections = new List<PlanSection>();
        foreach (var c in show.Cues)
        {
            if (IsSection(c)) sections.Add(new PlanSection(c.DisplayName, ((GroupCue)c).Children.Select(Item).ToList()));
            else if (sections.LastOrDefault() is { Name: null } loose) loose.Items.Add(Item(c));
            else sections.Add(new PlanSection(null, [Item(c)]));
        }
        return new PlanView(show.Name, now is null ? null : Item(now), next is null ? null : Item(next), sections);
    }
}
