using CommunityToolkit.Mvvm.ComponentModel;
using CueDeck.Core.Engine;
using CueDeck.Core.Model;

namespace CueDeck.App.ViewModels;

public sealed partial class MainViewModel
{
    public Schedule Schedule { get; } = new();

    /// <summary>"4 min behind", "2 min ahead", "On time", or empty without planned times.</summary>
    [ObservableProperty] private string _offsetText = "";
    [ObservableProperty] private string _itemTimeText = "";
    [ObservableProperty] private bool _isBehind;

    /// <summary>Whole minutes off the plan while the show runs, for the plan page.</summary>
    public int? OffsetMinutes => Schedule.Current is null ? null : Minutes(Schedule.Offset(View, null, DateTime.Now));

    private static int? Minutes(TimeSpan? t) => t is { } x ? (int)Math.Truncate(x.TotalMinutes) : null;

    // The clock text changes once a second.
    partial void OnClockChanged(string value)
    {
        var at = DateTime.Now;
        var next = PlanView.ItemOf(View, SelectedCue);
        var offset = Schedule.Offset(View, next, at);
        var minutes = Minutes(offset);
        IsBehind = minutes > 0;
        if (Schedule.Current is not { } item)
        {
            OffsetText = minutes is not { } m ? "" : m > 0 ? $"{m} min late to start" : m == 0 ? "Start now" : $"Starts in {-m} min";
            ItemTimeText = minutes is null ? "" : $"Planned start {next!.Planned!.Value.Start:hh\\:mm}";
            return;
        }
        OffsetText = minutes switch { null => "", 0 => "On time", > 0 => $"{minutes} min behind", _ => $"{-minutes} min ahead" };
        var on = at - Schedule.Started;
        var end = minutes is not null && Schedule.PlannedEnd(View) is { } e ? $" · planned end {e:hh\\:mm}" : "";
        ItemTimeText = $"{item.Number} on for {(int)on.TotalMinutes}:{on.Seconds:00}{end}";
    }
}
