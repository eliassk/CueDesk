using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using CueDeck.App.ViewModels;
using CueDeck.Core.Model;

namespace CueDeck.App.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        // Tunnel so Space and Esc reach the show controls before the list or a button handles them.
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
    }

    private MainViewModel Vm => (MainViewModel)DataContext!;

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        var typing = FocusManager?.GetFocusedElement() is TextBox or AutoCompleteBox;

        if (e.Key == Key.Escape)
        {
            Vm.StopAllCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Space && !typing)
        {
            Vm.GoCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta))
        {
            switch (e.Key)
            {
                case Key.S: Vm.SaveShowCommand.Execute(null); e.Handled = true; break;
                case Key.O: Vm.OpenShowCommand.Execute(null); e.Handled = true; break;
                case Key.N: Vm.NewShowCommand.Execute(null); e.Handled = true; break;
            }
        }
        else if (e.Key == Key.Delete && !typing)
        {
            Vm.DeleteCueCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void SongPicked(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is AutoCompleteBox { DataContext: SongCue cue, SelectedItem: CueDeck.Core.Control.SongInfo song })
        {
            cue.SongId = song.Id;
            cue.SongTitle = song.Title;
        }
    }

    private void ClearTarget(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is TargetedCue t) t.Target = null;
    }
}
