using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CueDeck.App.Update;
using CueDeck.Core.Persistence;

namespace CueDeck.App.ViewModels;

public sealed partial class MainViewModel
{
    private readonly Updater _updater = new();

    /// <summary>Closes the app the normal way. The app sets it at startup.</summary>
    public Action? CloseApp { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdateTitle), nameof(ShowUpdate))]
    private UpdateInfo? _newVersion;

    [ObservableProperty] private string _updateMessage = "";

    public string UpdateTitle => $"CueDeck {NewVersion?.Version} is available";

    /// <summary>The popup stays away while something plays.</summary>
    public bool ShowUpdate => NewVersion is not null && !HasActive;

    partial void OnHasActiveChanged(bool value) => OnPropertyChanged(nameof(ShowUpdate));

    /// <summary>One quiet look at startup. Without internet nothing happens.</summary>
    public async Task LookForUpdateAsync()
    {
        if (!Updater.IsRelease) return;
        try
        {
            Offer(await _updater.FindAsync(evenIfSkipped: false));
        }
        catch (Exception) { /* A show PC is often offline. */ }
    }

    private void Offer(UpdateInfo? found)
    {
        UpdateMessage = "";
        NewVersion = found;
    }

    [RelayCommand]
    private async Task CheckForUpdates()
    {
        StatusText = "Looking for updates…";
        try
        {
            Offer(await _updater.FindAsync(evenIfSkipped: true));
            StatusText = NewVersion is null ? "CueDeck is up to date" : UpdateTitle;
        }
        catch (Exception ex)
        {
            StatusText = $"Could not look for updates: {ex.Message}";
        }
    }

    [RelayCommand]
    private void LaterUpdate() => NewVersion = null;

    [RelayCommand]
    private void SkipUpdate()
    {
        if (NewVersion is { } u) Updater.Skip(u);
        NewVersion = null;
    }

    // The command stays disabled while it runs, so a second click cannot start a second download.
    [RelayCommand]
    private async Task InstallUpdate()
    {
        if (NewVersion is not { } update) return;
        if (IsDirty)
        {
            UpdateMessage = "Save the show first. CueDeck restarts to update.";
            return;
        }
        UpdateMessage = "Downloading…";
        try
        {
            await _updater.InstallAsync(update);
            // The download takes a while; the show may have changed or started since.
            if (IsDirty || Engine.IsAnythingRunning)
            {
                UpdateMessage = "Installed. It starts the next time you open CueDeck.";
                return;
            }
            Updater.StartNew(ShowPath);
            CloseApp?.Invoke();
        }
        catch (Exception ex)
        {
            UpdateMessage = $"Could not update: {ex.Message}";
        }
    }
}
