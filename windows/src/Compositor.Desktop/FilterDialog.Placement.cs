using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Compositor.Core.Document;

namespace Compositor.Desktop;

public sealed partial class MainWindow
{
    internal Point? FilterPoint(PixelPoint screen, bool forLayer)
    {
        if (_document is not { } doc) return null;
        var point = _canvas.ToDocument(_canvas.PointToClient(screen));
        if (forLayer) return new(100d * point.X / doc.Width, 100d * point.Y / doc.Height);
        var layer = doc.Layers.FirstOrDefault(l => l.ID == Selected);
        if (layer is null || !BrushEdits.PixelToDocument(layer.Transform, 1, 1).TryInvert(out var inverse)) return null;
        var p = inverse.MapPoint(point);
        return new(p.X * 100, p.Y * 100);
    }

    internal void SetPlacingFilter(bool active)
    {
        _canvas.PlacingFilter = active;
        _canvas.InvalidateVisual();
    }
}

internal sealed partial class FilterDialog
{
    private readonly FilterKind _kind;
    private bool _forLayer;

    internal void SetPlacement(Point first, Point last) => Batch(() =>
    {
        void Set(string name, Point point)
        {
            _rows.Single(r => Equals(r.Slider.Tag, name + " X (%)")).Slider.Value = point.X;
            _rows.Single(r => Equals(r.Slider.Tag, name + " Y (%)")).Slider.Value = point.Y;
        }
        switch (_kind)
        {
            case FilterKind.ProgressiveBlur: Set("Start", first); Set("End", last); break;
            case FilterKind.VolumetricLight: Set("Light", last); break;
            case FilterKind.RgbSplit: _checks[0].Box.IsChecked = true; Set("Center", last); break;
        }
    });

    // A modal filter sheet disables its owner. Limit the input surface to the visible canvas and
    // convert each pointer through screen pixels so zoom, pan and monitor scaling all apply.
    private async Task PlaceOnCanvas()
    {
        if (Owner is not MainWindow main || main.CanvasOnScreen is not { } bounds) return;
        using var cross = new Cursor(StandardCursorType.Cross);
        var surface = new Canvas { Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)), Cursor = cross };
        var overlay = new Window
        {
            WindowDecorations = WindowDecorations.None, ShowInTaskbar = false, CanResize = false,
            Position = bounds.TopLeft, WindowStartupLocation = WindowStartupLocation.Manual,
            Width = bounds.Width / main.RenderScaling, Height = bounds.Height / main.RenderScaling,
            Background = Brushes.Transparent, TransparencyLevelHint = [WindowTransparencyLevel.Transparent],
            Content = surface, Cursor = cross
        };
        var line = new Avalonia.Controls.Shapes.Line { Stroke = Brushes.White, StrokeThickness = 1, IsHitTestVisible = false };
        if (_kind == FilterKind.ProgressiveBlur) surface.Children.Add(line);
        Point? anchor = null;
        Point? Read(Point p) => main.FilterPoint(surface.PointToScreen(p), _forLayer);
        void Update(Point p)
        {
            if (anchor is not { } start || Read(p) is not { } end) return;
            line.EndPoint = p;
            SetPlacement(start, end);
        }
        surface.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(surface).Properties.IsLeftButtonPressed) { overlay.Close(false); return; }
            var point = e.GetPosition(surface);
            anchor = Read(point);
            line.StartPoint = point;
            e.Pointer.Capture(surface);
            Update(point);
        };
        surface.PointerMoved += (_, e) => Update(e.GetPosition(surface));
        surface.PointerReleased += (_, e) =>
        {
            if (anchor is null) return;
            Update(e.GetPosition(surface));
            anchor = null;
            e.Pointer.Capture(null);
            overlay.Close(true);
        };
        overlay.KeyDown += (_, e) => { if (e.Key == Key.Escape) overlay.Close(false); };
        var before = CaptureDraft();
        _history.Begin();
        main.SetPlacingFilter(true);
        Opacity = 0;
        try
        {
            if (!await overlay.ShowDialog<bool>(this)) RestoreDraft(before);
        }
        finally
        {
            Opacity = 1;
            main.SetPlacingFilter(false);
            _history.End();
        }
    }
}
