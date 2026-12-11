using CommunityToolkit.Mvvm.ComponentModel;

namespace CueDeck.Core.Control;

/// <summary>A film or sound in the scene OBS shows now, with its playhead.</summary>
public sealed partial class ObsMedia(ObsClient client, string input) : ObservableObject
{
    public ObsClient Client => client;
    public string Input => input;
    public string Title => $"{client.Name}: {input}";

    [ObservableProperty] private double _position;
    [ObservableProperty] private double _length;
    [ObservableProperty] private bool _isPlaying;

    public double Progress => Length > 0 ? Math.Clamp(Position / Length, 0, 1) : 0;
    public double? Remaining => Length > 0 ? Math.Max(0, Length - Position) : null;

    partial void OnPositionChanged(double value) => Moved();
    partial void OnLengthChanged(double value) => Moved();

    private void Moved()
    {
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(Remaining));
    }
}
