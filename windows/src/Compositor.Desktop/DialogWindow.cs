using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Avalonia.Threading;

namespace Compositor.Desktop;

/// <summary>
/// What every dialog of this app is: a window on the editor's own chrome. Fluent draws a window's background
/// itself — white in its light palette, black in its dark one — and the Mac has one appearance and paints its
/// dialogs the same 0.14 grey as the editor behind them (ContentView's <c>Color(white: 0.14)</c>), so they all
/// start from here rather than each remembering to say so.
/// </summary>
internal abstract class DialogWindow : Window
{
    private bool _captionAdded;
    protected virtual bool FullCaption => false;
    /// <summary>The edit panels, used one after another, all open where the last of them was left.</summary>
    protected virtual bool SharesEditPosition => false;
    /// <summary>Where an edit panel was left: its top corner on the side it was moved toward, so a wider panel opening
    /// there grows away from that side of the screen rather than off it.</summary>
    private static (PixelPoint Corner, bool Right)? _editPosition;
    protected DialogWindow()
    {
        AddHandler(KeyDownEvent, NumericSteps.StepField, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Localize.Prepare(this);
        Background = Skin.ChromeBrush;
        WindowChrome.Frame(this);
        // A plain TextBlock has no foreground of its own, so on a dark dialog it would draw black on near
        // black. Setting the inherited one leaves every control that says what its own text is — a button, a
        // field, a menu row — exactly as the theme drew it.
        TextElement.SetForeground(this, Skin.LabelBrush);
        Opened += (_, _) => Dispatcher.UIThread.Post(FitTextButtons, DispatcherPriority.Loaded);
        Closing += (_, _) => RememberEditPosition();
    }

    /// <summary>Opens where the last edit panel was left; the first one straddles the canvas's right edge, where the
    /// layers panel begins, centered on the canvas top to bottom, so the picture's middle stays in view.</summary>
    private void PlaceEditPanel()
    {
        if (!SharesEditPosition || Screens.ScreenFromWindow(this) is not { } screen) return;
        int width = (int)(Bounds.Width * RenderScaling), height = (int)(Bounds.Height * RenderScaling);
        PixelPoint at;
        if (_editPosition is { } saved) at = new(saved.Right ? saved.Corner.X - width : saved.Corner.X, saved.Corner.Y);
        else if (Owner is MainWindow { CanvasOnScreen: { } canvas }) at = new(canvas.Right - width / 2, canvas.Y + (canvas.Height - height) / 2);
        else return;
        var room = screen.WorkingArea;
        Position = new(Math.Clamp(at.X, room.X, Math.Max(room.X, room.Right - width)), Math.Clamp(at.Y, room.Y, Math.Max(room.Y, room.Bottom - height)));
    }

    private void RememberEditPosition()
    {
        if (!SharesEditPosition || Screens.ScreenFromWindow(this) is not { } screen) return;
        var width = (int)(Bounds.Width * RenderScaling);
        var right = Position.X + width / 2 > screen.WorkingArea.Center.X;
        _editPosition = (new(right ? Position.X + width : Position.X, Position.Y), right);
    }

    protected override void OnOpened(EventArgs e)
    {
        if (!_captionAdded && Content is Control content)
        {
            _captionAdded = true;
            // Window.Height previously described the client area below the system caption.
            if (SizeToContent is SizeToContent.Manual or SizeToContent.Width && double.IsFinite(Height)) Height += WindowChrome.Height;
            if (MinHeight > 0) MinHeight += WindowChrome.Height;
            Content = null; Content = WindowChrome.Dialog(this, content, FullCaption);
        }
        WindowChrome.ApplyNative(this);
        base.OnOpened(e);
        PlaceEditPanel();
    }

    // Explicit 24px heights and fixed English widths must not clip localized labels or high-DPI fonts.
    internal void FitTextButtons()
    {
        foreach (var button in this.GetVisualDescendants().OfType<Button>())
        {
            if (button is Avalonia.Controls.Primitives.ToggleButton) continue;
            var text = button.Content as string ?? (button.Content as TextBlock)?.Text;
            if (string.IsNullOrWhiteSpace(text) || text.Length < 2) continue;
            TextBlock.SetTextWrapping(button, TextWrapping.Wrap);
            foreach (var presenter in button.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>())
                presenter.TextWrapping = TextWrapping.Wrap;
            if (button.Content is TextBlock label) { label.TextWrapping = TextWrapping.Wrap; label.TextAlignment = TextAlignment.Center; }
            button.Height = double.NaN;
            button.MinHeight = Math.Max(32, button.MinHeight);
            button.Padding = new Thickness(10, 5);
            button.VerticalContentAlignment = VerticalAlignment.Center;
            var available = double.IsFinite(button.Width) ? button.Width : button.Bounds.Width > 0 ? button.Bounds.Width : 260;
            button.Measure(new Size(Math.Max(24, available), double.PositiveInfinity));
            if (button.Parent is Grid grid && grid.RowDefinitions.Count > Grid.GetRow(button))
            {
                var row = grid.RowDefinitions[Grid.GetRow(button)];
                if (row.Height.IsAbsolute && row.Height.Value < button.DesiredSize.Height) row.Height = GridLength.Auto;
            }
            if (button.Parent is Layoutable parent && double.IsFinite(parent.Height) && parent.Height < button.DesiredSize.Height)
                parent.Height = double.NaN;
        }
    }
}
