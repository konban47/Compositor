using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Compositor.Core.Document;
using Compositor.Core.Model;
using Compositor.Core.IO;
using SkiaSharp;

namespace Compositor.Desktop;

internal static partial class Program
{
    private static int PanelChecks(string output)
    {
        BuildHeadless().SetupWithoutStarting();
        try
        {
            var window = new MainWindow(); window.Show(); window.PanelSelfCheck(output);
            Console.WriteLine("PASS: mouse-centered wheel zoom, shortcut tooltips, lock/unlock, multi-selection group, collapse, filters, fill, RGB and alpha channels, undo.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
}

public sealed partial class MainWindow
{
    internal void PanelSelfCheck(string output)
    {
        static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        static ImageLayer Layer(string name, float x, SKColor color)
        {
            var pixels = new SKBitmap(Bitmaps.ColorInfo(120, 100)); pixels.Erase(color);
            return new ImageLayer(Guid.NewGuid(), ImportedImage.Create(pixels, name), new LayerTransform(x, 50, 120, 100), name);
        }
        var document = new CanvasDocument(Guid.NewGuid(), 400, 260);
        var first = Layer("红色图层", 40, SKColors.IndianRed); var second = Layer("蓝色图层", 210, SKColors.CornflowerBlue);
        document.Layers.AddRange([first, second]); AdoptImported(document, "Import Image"); SetTool(Tool.Move); UpdateLayout(); _canvas.Fit();
        var mouse = new Point(157, 121);
        SKPoint Under() => new((float)(_canvas.Viewport.OriginX + mouse.X / _canvas.Zoom), (float)(_canvas.Viewport.OriginY + mouse.Y / _canvas.Zoom));
        var before = Under();
        this.MouseWheel(_canvas.TranslatePoint(mouse, this)!.Value, new Vector(0, 1));
        Check(Math.Abs(Under().X - before.X) < .0001 && Math.Abs(Under().Y - before.Y) < .0001, "Mouse wheel did not anchor at the cursor.");
        // Direct anchored calculation also covers fractional trackpad deltas and the clamped maximum.
        _canvas.ZoomAt(1.15, mouse); var anchored = Under();
        _canvas.ZoomAt(1 / 1.15, mouse); var returned = Under();
        Check(Math.Abs(anchored.X - returned.X) < .0001 && Math.Abs(anchored.Y - returned.Y) < .0001, "Wheel anchor drifted.");
        _canvas.ZoomAt(10000, mouse); var maximum = Under(); _canvas.ZoomAt(2, mouse);
        Check(Math.Abs(Under().X - maximum.X) < .0001, "Clamped zoom anchor drifted."); _canvas.Fit();
        _canvas.ActualSize(); var zoom = _canvas.Zoom; before = Under();
        var screenMouse = _canvas.TranslatePoint(mouse, this)!.Value;
        this.MouseDown(screenMouse, MouseButton.Middle, RawInputModifiers.Control);
        this.MouseMove(screenMouse - new Vector(0, 100), RawInputModifiers.Control);
        this.MouseUp(screenMouse - new Vector(0, 100), MouseButton.Middle, RawInputModifiers.Control);
        Check(Math.Abs(_canvas.Zoom - zoom * 2) < .0001 && Math.Abs(Under().X - before.X) < .0001, "Ctrl+middle zoom failed.");
        _canvas.NavigatorEnabled = true; _canvas.ZoomBy(2);
        Check(_canvas.NavigatorBounds.Width > 0, "Navigator did not appear above 300%.");
        var navigation = _canvas.TranslatePoint(_canvas.NavigatorBounds.Center, this)!.Value;
        this.MouseDown(navigation, MouseButton.Left); this.MouseUp(navigation, MouseButton.Left);
        Check(Math.Abs(_canvas.Viewport.OriginX + _canvas.Bounds.Width / _canvas.Zoom / 2 - document.Width / 2.0) < .01, "Navigator did not center the viewport.");
        _canvas.Fit();
        Check(ToolTip.GetTip(_rail.ButtonFor(Tool.Move)!)?.ToString()?.Contains("(V)") == true, "Move tooltip has no shortcut.");
        SelectLayerRow(first.ID); _canvas.Focus();
        this.KeyPress(Key.OemPipe, RawInputModifiers.Control, PhysicalKey.Backslash, "\\");
        Check(document.Layers.First(layer => layer.ID == first.ID).Locks.HasFlag(LayerLocks.All), "Ctrl+backslash did not lock.");
        var unchanged = document.Layers.First(layer => layer.ID == first.ID).Asset;
        FillPixels(SKColors.White, "Fill"); Check(ReferenceEquals(unchanged, document.Layers.First(layer => layer.ID == first.ID).Asset), "Locked fill changed pixels.");
        UpdateLayout();
        var row = _layers.Items.OfType<ListBoxItem>().Single(item => Equals(item.Tag, first.ID));
        var unlock = row.GetVisualDescendants().OfType<Button>().Single(button => ToolTip.GetTip(button)?.ToString() == Localize.Text("Unlock Layer"));
        unlock.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Check(document.Layers.First(layer => layer.ID == first.ID).Locks == LayerLocks.None, "Lock icon did not unlock.");
        SelectLayerRow(first.ID); UpdateLayout();
        var secondRow = _layers.Items.OfType<ListBoxItem>().Single(item => Equals(item.Tag, second.ID));
        var secondPoint = secondRow.TranslatePoint(new Point(110, 20), this)!.Value;
        this.MouseDown(secondPoint, MouseButton.Left, RawInputModifiers.Control); this.MouseUp(secondPoint, MouseButton.Left, RawInputModifiers.Control);
        Check(SelectedLayers.Count == 2, "Ctrl-click did not extend the layer selection.");
        this.MouseDown(secondPoint, MouseButton.Right); this.MouseUp(secondPoint, MouseButton.Right);
        Check(SelectedLayers.Count == 2, "Right-click cleared the multi-selection.");
        secondRow.ContextMenu!.Open(secondRow); Dispatcher.UIThread.RunJobs();
        secondRow.ContextMenu.Items.OfType<MenuItem>().Single(item => item.Header?.ToString() == Localize.Text("New Group"))
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent)); secondRow.ContextMenu.Close();
        var group = document.Layers.Single(layer => layer.IsGroup);
        Check(document.Layers.Count(layer => layer.ParentID == group.ID) == 2, "Multi-selection group lost layers.");
        _open.Collapsed.Add(group.ID); ShowLayers(document); Check(_rows.Count == 1, "Collapsed group still shows children.");
        _open.Collapsed.Clear(); ShowLayers(document); Check(_rows.Count == 3, "Expanded group lost children.");
        _layerSearch.Text = "红色"; Dispatcher.UIThread.RunJobs(); Check(_rows.SequenceEqual([first.ID]), "Layer search failed."); _layerSearch.Text = ""; Dispatcher.UIThread.RunJobs();
        SelectLayerRow(first.ID); ToggleLayerLock();
        _layerKind.SelectedIndex = 6; Check(_rows.Contains(first.ID) && _rows.Count == 1, "Locked layer filter failed.");
        _layerKind.SelectedIndex = 0; ToggleLayerLock(); SelectLayerRow(first.ID);
        _fill.Value = 50; Check(document.Layers.First(layer => layer.ID == first.ID).FillOpacity == .5, "Fill control failed.");
        _fill.Value = 100;
        SelectionEdits.Select(document, SKRectI.Create(60, 65, 65, 50));
        NewAlpha(true); Check(document.Channels.Count == 1 && _open.ActiveAlpha is not null, "Save selection as channel failed.");
        var original = document.Layers.First(layer => layer.ID == first.ID).Asset;
        FillPixels(SKColors.Black, "Fill");
        Check(document.Channels[0].Asset.Image.GetPixel(80, 80).Red == 0, "Channel fill missed alpha target.");
        Check(ReferenceEquals(original, document.Layers.First(layer => layer.ID == first.ID).Asset), "Alpha edit changed image layer.");
        Undo(); LoadChannelSelection();
        using var coverage = document.Selection.Coverage(SKRectI.Create(0, 0, 400, 260));
        Check(coverage?.GetPixel(80, 80).Red == 255 && coverage.GetPixel(5, 5).Red == 0, "Channel selection failed.");
        SelectColorChannel(ColorChannels.Red); Check(document.EditChannels == ColorChannels.Red && _canvas.DisplayChannels == ColorChannels.Red, "Red channel shortcut target failed.");
        SelectColorChannel(ColorChannels.RGB); UpdateLayout(); Dispatcher.UIThread.RunJobs();
        using (var frame = this.CaptureRenderedFrame()) frame!.Save(Path.ChangeExtension(output, "channels.png"), new PngBitmapEncoderOptions());
        _panelTabs.SelectedIndex = 0; SelectLayerRow(second.ID); ToggleLayerLock(); SelectLayerRow(group.ID);
        UpdateLayout(); Dispatcher.UIThread.RunJobs(); using (var frame = this.CaptureRenderedFrame()) frame!.Save(output, new PngBitmapEncoderOptions());
        var export = new ExportAsDialog(document, ExportFormat.Png); export.Show(this);
        var rendering = export.RenderPreview(); var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!rendering.IsCompleted && DateTime.UtcNow < deadline) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }
        Check(rendering.IsCompletedSuccessfully, "Export preview failed to complete.");
        export.UpdateLayout(); Dispatcher.UIThread.RunJobs();
        using (var frame = export.CaptureRenderedFrame()) frame!.Save(Path.ChangeExtension(output, "export.png"), new PngBitmapEncoderOptions());
        var exportButton = export.GetVisualDescendants().OfType<Button>().Single(button => button.Content?.ToString() == Localize.Text("Export"));
        Check(exportButton.IsEnabled, "Export preview did not produce encoded bytes.");
        exportButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Check(export.Result?.Bytes.AsSpan().StartsWith(new byte[] {137,80,78,71}) == true, "Export dialog result is not PNG.");
        SelectLayerRow(first.ID);
        var layered = new ExportAsDialog(document, ExportFormat.Psd);
        layered.Show(this);
        var layeredRender = layered.RenderPreview();
        deadline = DateTime.UtcNow.AddSeconds(30);
        while (!layeredRender.IsCompleted && DateTime.UtcNow < deadline) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }
        var savePsd = layered.GetVisualDescendants().OfType<Button>().Single(button => button.Content?.ToString() == Localize.Text("Export"));
        Check(savePsd.IsEnabled && layered.ExtraSizes.Count == 0, "PSD export should use the original size.");
        savePsd.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Check(layered.Result?.Options.Format == ExportFormat.Psd && layered.Result?.Options.Width == document.Width, "PSD export settings were lost.");
        var filtering = ApplyFilter(FilterKind.Scanlines);
        var scanlines = OwnedWindows.OfType<FilterDialog>().Single(); scanlines.UpdateLayout(); Dispatcher.UIThread.RunJobs();
        using (var frame = scanlines.CaptureRenderedFrame()) frame!.Save(Path.ChangeExtension(output, "scanlines.png"), new PngBitmapEncoderOptions());
        scanlines.GetVisualDescendants().OfType<Button>().Single(button => button.Content?.ToString() == Localize.Text("Cancel"))
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs(); Check(filtering.IsCompletedSuccessfully, "Scanlines dialog did not cancel.");
        LightingFilterCheck(output, first.ID);
    }

    /// <summary>Rim Light's lights added and removed in the panel, and Volumetric Light opening on the layer's
    /// brightest area. The subject is given rather than found, so the check does not depend on the model.</summary>
    private void LightingFilterCheck(string output, Guid id)
    {
        static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        var asset = _document!.Layers.Single(layer => layer.ID == id).Asset!;
        var subject = Bitmaps.Allocate(Bitmaps.MaskInfo(asset.Width, asset.Height));
        using (var canvas = new SKCanvas(subject)) using (var paint = new SKPaint { Color = SKColors.White })
        { canvas.Clear(SKColors.Black); canvas.DrawOval(SKRect.Create(asset.Width / 4f, asset.Height / 4f, asset.Width / 2f, asset.Height / 2f), paint); }
        SubjectCache.Remember(asset.Image, subject);
        SelectLayerRow(id);
        var rim = ApplyFilter(FilterKind.RimLight); Dispatcher.UIThread.RunJobs();
        var panel = OwnedWindows.OfType<FilterDialog>().Single();
        Button Named(string text) => panel.GetVisualDescendants().OfType<Button>().First(button => Equals(button.Content, Localize.Text(text)) && button.IsEffectivelyVisible);
        Check(panel.Current().RimLight.Lights.Count == 1, "Rim Light did not open on one light.");
        Check(!panel.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, Localize.Text("Remove")) && b.IsEffectivelyVisible), "A single light offered Remove.");
        Named("Add Light").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); Dispatcher.UIThread.RunJobs();
        var two = panel.Current().RimLight;
        Check(two.Lights.Count == 2 && Math.Abs(two.Lights[1].Angle - (two.Lights[0].Angle > 0 ? two.Lights[0].Angle - 180 : two.Lights[0].Angle + 180)) < .5,
            "Add Light did not add a light from the other side.");
        Named("Add Light").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); Dispatcher.UIThread.RunJobs();
        Check(panel.Current().RimLight.Lights.Count == 3 && !panel.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, Localize.Text("Add Light")) && b.IsEffectivelyVisible),
            "A third light did not fill the panel.");
        panel.UpdateLayout(); Dispatcher.UIThread.RunJobs();
        using (var frame = panel.CaptureRenderedFrame()) frame!.Save(Path.ChangeExtension(output, "rim-light.png"), new PngBitmapEncoderOptions());
        var second = panel.Current().RimLight.Lights[1].Angle;
        Named("Remove").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); Dispatcher.UIThread.RunJobs();
        var left = panel.Current().RimLight;
        Check(left.Lights.Count == 2 && Math.Abs(left.Lights[0].Angle - second) < .5, "Removing the first light did not move the next one up.");
        Named("Cancel").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); Dispatcher.UIThread.RunJobs();
        Check(rim.IsCompletedSuccessfully, "Rim Light dialog did not cancel.");

        // The depth model's download is held, then fails, so the check never reaches the network.
        var folder = Directory.CreateTempSubdirectory("compositor-depth-check-").FullName;
        Environment.SetEnvironmentVariable("COMPOSITOR_DEPTH_MODEL_DIR", folder);
        var held = new HeldDownload(); DepthModel.Handler = held;
        try
        {
            var haze = ApplyFilter(FilterKind.VolumetricLight); Dispatcher.UIThread.RunJobs();
            panel = OwnedWindows.OfType<FilterDialog>().Single(); panel.UpdateLayout(); Dispatcher.UIThread.RunJobs();
            var brightest = VolumetricLighting.BrightestPoint(asset.Image);
            var opened = panel.Current().Volumetric;
            Check(Math.Abs(opened.CenterX - brightest.X / asset.Width * 100) < .2 && Math.Abs(opened.CenterY - brightest.Y / asset.Height * 100) < .2,
                "Volumetric Light did not open on the brightest area.");
            Check(opened.Distance == 30 && opened.DepthContrast == 0 && opened.Length == 0 && opened.KeepsSubjectClear, "Volumetric Light did not open with upstream's Distance, Depth Contrast, Length and Keep Subject Clear.");
            var extract = panel.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Tag, "extract-depth"));
            var apply = Named("Apply");
            var waiting = panel.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == Localize.Text("Getting depth…"));
            Check(waiting.IsEffectivelyVisible && !extract.IsEnabled && !apply.IsEnabled, "Extract Depth and OK did not wait for the depth model.");
            using (var frame = panel.CaptureRenderedFrame()) frame!.Save(Path.ChangeExtension(output, "volumetric-light.png"), new PngBitmapEncoderOptions());
            held.Release();
            for (var i = 0; i < 200 && !extract.IsEnabled; i++) { Thread.Sleep(10); Dispatcher.UIThread.RunJobs(); }
            Check(extract.IsEnabled && apply.IsEnabled && !waiting.IsVisible, "Extract Depth and OK stayed off after the depth model failed to download.");
            Check(Directory.GetFiles(folder).Length == 0, "A failed depth download left a file behind.");
            Named("Cancel").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); Dispatcher.UIThread.RunJobs();
            Check(haze.IsCompletedSuccessfully, "Volumetric Light dialog did not cancel.");
        }
        finally
        {
            held.Release(); DepthModel.Handler = null;
            Environment.SetEnvironmentVariable("COMPOSITOR_DEPTH_MODEL_DIR", null);
            Directory.Delete(folder, true);
        }
    }

    /// <summary>A download that waits until it's let go, then fails as an unreachable server does.</summary>
    private sealed class HeldDownload : HttpMessageHandler
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() => _released.TrySetResult();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await _released.Task;
            throw new HttpRequestException("Offline for the self check.");
        }
    }
}
