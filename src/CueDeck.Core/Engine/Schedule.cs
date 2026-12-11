using System.Text.RegularExpressions;
using CueDeck.Core.Model;

namespace CueDeck.Core.Engine;

/// <summary>When an item should start and, when known, end.</summary>
public readonly partial record struct PlannedTime(TimeSpan Start, TimeSpan? End)
{
    [GeneratedRegex(@"^\s*(\d{1,2}):(\d{2})(?:\s*[-–—]\s*(\d{1,2}):(\d{2}))?(?!\d)")]
    private static partial Regex Pattern();

    /// <summary>Reads "11:07" or "11:07–11:22" from the start of the text.</summary>
    public static PlannedTime? Parse(string? text)
    {
        var m = Pattern().Match(text ?? "");
        if (!m.Success || Time(m.Groups[1], m.Groups[2]) is not { } start) return null;
        return new PlannedTime(start, m.Groups[3].Success ? Time(m.Groups[3], m.Groups[4]) : null);

        static TimeSpan? Time(Group h, Group min)
        {
            int hours = int.Parse(h.Value), minutes = int.Parse(min.Value);
            return hours < 24 && minutes < 60 ? new TimeSpan(hours, minutes, 0) : null;
        }
    }

    public override string ToString() => End is { } e ? $"{Start:hh\\:mm}–{e:hh\\:mm}" : $"{Start:hh\\:mm}";
}

/// <summary>Follows the items as GO starts them and compares them with their planned times.</summary>
public sealed class Schedule
{
    /// <summary>Further away than this, the show is a rehearsal and not a late or early start.</summary>
    private static readonly TimeSpan Limit = TimeSpan.FromHours(3);

    // Difference when the current item started. An item without a time keeps the one before it.
    private TimeSpan? _atStart;

    public Cue? Current { get; private set; }
    public DateTime Started { get; private set; }

    /// <summary>Finds the current item again after undo replaced the cues.</summary>
    public void Rebind(Show show)
    {
        if (Current is { } c) Current = show.Find(c.Id);
    }

    public void Reset()
    {
        Current = null;
        _atStart = null;
    }

    /// <summary>Call on every GO. More GOs inside the same item change nothing.</summary>
    public void Enter(Show show, Cue? item, DateTime at)
    {
        if (item is null || item == Current) return;
        _atStart = item.Planned is { } plan ? Difference(at, plan.Start) : Offset(show, null, at);
        Current = item;
        Started = at;
    }

    /// <summary>
    /// How far the show is from the plan: positive is behind, negative is ahead, null is unknown.
    /// Before the first GO it is the time past, or left until, the planned start of <paramref name="next"/>.
    /// </summary>
    public TimeSpan? Offset(Show show, Cue? next, DateTime at)
    {
        if (Current is null) return Sane(next?.Planned is { } first ? Difference(at, first.Start) : null);

        var offset = _atStart;
        // Past the planned end, the item itself makes the show late.
        if (PlannedEnd(show) is { } end)
        {
            var over = Difference(at, end);
            if (offset is null ? over > TimeSpan.Zero : over > offset) offset = over;
        }
        return Sane(offset);
    }

    /// <summary>Planned end of the current item, or the planned start of the next item with a time.</summary>
    public TimeSpan? PlannedEnd(Show show) =>
        Current is null ? null
        : Current.Planned?.End ?? PlanView.Items(show).SkipWhile(i => i != Current).Skip(1).Select(i => i.Planned?.Start).FirstOrDefault(t => t is not null);

    private static TimeSpan? Sane(TimeSpan? t) => t is { } x && x.Duration() <= Limit ? x : null;

    // Around midnight the shorter way is meant: 00:10 is 20 minutes after 23:50.
    private static TimeSpan Difference(DateTime at, TimeSpan planned)
    {
        var d = at.TimeOfDay - planned;
        return d > TimeSpan.FromHours(12) ? d - TimeSpan.FromDays(1) : d < TimeSpan.FromHours(-12) ? d + TimeSpan.FromDays(1) : d;
    }
}
