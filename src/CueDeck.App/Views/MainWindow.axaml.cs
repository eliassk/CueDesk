using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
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

        // Items handle presses for selection, so listen to handled events too.
        CueList.AddHandler(PointerPressedEvent, OnRowPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        CueList.AddHandler(PointerMovedEvent, OnRowMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        CueList.AddHandler(PointerReleasedEvent, (_, _) => _pressedCue = null, RoutingStrategies.Tunnel, handledEventsToo: true);
        CueList.AddHandler(DragDrop.DragOverEvent, OnDragOver);
        CueList.AddHandler(DragDrop.DragLeaveEvent, (_, _) => HideDrop());
        CueList.AddHandler(DragDrop.DropEvent, OnDrop);
    }

    private MainViewModel Vm => (MainViewModel)DataContext!;

    // ---- Drag to reorder ----

    private const string CueFormat = "cuedeck/cue";
    private Cue? _pressedCue;
    private Point _pressedAt;

    private void OnRowPressed(object? sender, PointerPressedEventArgs e)
    {
        _pressedCue = null;
        if (!e.GetCurrentPoint(CueList).Properties.IsLeftButtonPressed) return;
        if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(true)?.DataContext is Cue cue)
        {
            _pressedCue = cue;
            _pressedAt = e.GetPosition(CueList);
        }
    }

    private async void OnRowMoved(object? sender, PointerEventArgs e)
    {
        if (_pressedCue is not { } cue || Vm.IsLocked) return;
        var d = e.GetPosition(CueList) - _pressedAt;
        // A small threshold keeps ordinary clicks from turning into drags.
        if (Math.Abs(d.X) + Math.Abs(d.Y) < 8) return;
        _pressedCue = null;
        var data = new DataObject();
        data.Set(CueFormat, cue);
        await DragDrop.DoDragDrop(e, data, DragDropEffects.Move);
        HideDrop();
    }

    private (Cue Target, MainViewModel.DropPlace Place, ListBoxItem Item)? DropTarget(DragEventArgs e)
    {
        if (e.Data.Get(CueFormat) is not Cue cue) return null;
        var item = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(true);
        if (item?.DataContext is not Cue target) return null;
        var y = e.GetPosition(item).Y / Math.Max(1, item.Bounds.Height);
        var place = MainViewModel.PlaceFor(target, y);
        return Vm.CanMove(cue, target, place) ? (target, place, item) : null;
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var t = DropTarget(e);
        e.DragEffects = t is null ? DragDropEffects.None : DragDropEffects.Move;
        if (t is not { } drop)
        {
            HideDrop();
            return;
        }
        var origin = drop.Item.TranslatePoint(new Point(0, 0), DropLayer) ?? default;
        var w = drop.Item.Bounds.Width;
        var h = drop.Item.Bounds.Height;
        if (drop.Place == MainViewModel.DropPlace.Into)
        {
            DropLine.IsVisible = false;
            DropBox.IsVisible = true;
            DropBox.Width = w;
            DropBox.Height = h;
            Canvas.SetLeft(DropBox, origin.X);
            Canvas.SetTop(DropBox, origin.Y);
        }
        else
        {
            DropBox.IsVisible = false;
            DropLine.IsVisible = true;
            // Indent the line to the row's depth so it shows which list the cue joins.
            var indent = 70 + drop.Target.Depth * 22;
            DropLine.Width = Math.Max(40, w - indent);
            Canvas.SetLeft(DropLine, origin.X + indent);
            Canvas.SetTop(DropLine, origin.Y + (drop.Place == MainViewModel.DropPlace.After ? h : 0) - 1.5);
        }
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (DropTarget(e) is { } drop && e.Data.Get(CueFormat) is Cue cue)
            Vm.MoveCue(cue, drop.Target, drop.Place);
        HideDrop();
    }

    private void HideDrop()
    {
        DropLine.IsVisible = false;
        DropBox.IsVisible = false;
    }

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
                case Key.Z when !typing && e.KeyModifiers.HasFlag(KeyModifiers.Shift): Vm.RedoCommand.Execute(null); e.Handled = true; break;
                case Key.Z when !typing: Vm.UndoCommand.Execute(null); e.Handled = true; break;
                case Key.Y when !typing: Vm.RedoCommand.Execute(null); e.Handled = true; break;
                case Key.D when !typing: Vm.DuplicateCueCommand.Execute(null); e.Handled = true; break;
                case Key.E when !typing: Vm.ToggleDisabledCommand.Execute(null); e.Handled = true; break;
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

    private void OnJumpBar(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control bar || bar.Bounds.Width <= 0) return;
        Vm.JumpToFraction(bar.DataContext, e.GetPosition(bar).X / bar.Bounds.Width);
        e.Handled = true;
    }

    private void PickColor(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: string color } button) return;
        var category = button.GetVisualAncestors().OfType<Control>().Select(c => c.DataContext).OfType<Category>().FirstOrDefault();
        if (category is null) return;
        category.Color = color;
        Vm.IsDirty = true;
    }

    private void ClearTarget(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is TargetedCue t) t.Target = null;
    }
}
