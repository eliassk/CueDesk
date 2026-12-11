using CueDeck.Core.Model;

namespace CueDeck.Core.Engine;

public sealed record PlanItem(string Number, string Name, string Notes, string? Category, string? Color, bool IsNow, bool IsNext);

public sealed record PlanSection(string? Name, List<PlanItem> Items);

/// <summary>The running order for people who only watch: sections and items, without the cues inside them.</summary>
public sealed record PlanView(string Title, PlanItem? Now, PlanItem? Next, List<PlanSection> Sections)
{
    /// <param name="fired">Cue of the last GO, or null before the first one.</param>
    /// <param name="standby">Cue the next GO fires.</param>
    public static PlanView Build(Show show, Cue? fired, Cue? standby)
    {
        // A step-through group at the top is a section. Everything else at the top is an item by itself.
        static bool IsSection(Cue c) => c is GroupCue { Mode: GroupMode.StepThrough, Children.Count: > 0 };

        var items = show.Cues.SelectMany(c => IsSection(c) ? ((GroupCue)c).Children : (IEnumerable<Cue>)[c]).ToList();
        Cue? ItemOf(Cue? cue)
        {
            if (cue is null) return null;
            // Standby on a section means its first item.
            if (IsSection(cue) && show.Cues.Contains(cue)) cue = ((GroupCue)cue).Children[0];
            return items.FirstOrDefault(i => Show.Walk([i]).Contains(cue));
        }

        var now = ItemOf(fired);
        var next = ItemOf(standby);
        // While GO still steps through the current item, the next one is the item after it.
        if (next is not null && next == now) next = items.ElementAtOrDefault(items.IndexOf(next) + 1);

        PlanItem Item(Cue c) => new(c.Number, c.DisplayName, c.Notes, c.ShownCategory?.Name, c.ShownCategory?.Color, c == now, c == next);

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
