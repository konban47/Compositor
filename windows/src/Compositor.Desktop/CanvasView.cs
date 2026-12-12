using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.Input.TextInput;
using Compositor.Core.Document;
using Compositor.Core.Model;
using Format = Compositor.Core.Format;
using Compositor.Core.Rendering;
using LayerShapeStyle = Compositor.Core.Format.LayerShapeStyle;
using SkiaSharp;
using LayerTransform = Compositor.Core.Model.LayerTransform;
using SelectionMode = Compositor.Core.Document.SelectionMode;

namespace Compositor.Desktop;

/// <summary>The selection tools the pointer can hold: one shape each, plus the wand's single click.</summary>
public enum SelectionTool
{
    None,
    Rectangle,
    Ellipse,
    Lasso,
    Polygon,
    Wand,
}

/// <summary>
/// The document on screen. It composites only the part of the canvas it is showing, through
/// <see cref="DocumentRenderer.RenderRegion"/>, which is what lets a canvas far bigger than one buffer
/// still be looked at.
/// </summary>
public sealed partial class CanvasView : Control
{
    /// <summary>
    /// How many document pixels one screenful may composite. Zooming out past this cannot be done at 1:1,
    /// so the view stops there rather than asking for a buffer the machine will not give it.
    /// </summary>
    private const long ViewportPixelLimit = 32L * 1024 * 1024;

    // Every colour the canvas draws with comes from Skin, which takes them from the Mac's own canvas.
    private IBrush Backdrop => ScreenMode switch
    {
        1 => Skin.Shade(EditorPreferences.Current.FullMenusPreset, EditorPreferences.Current.FullMenusCustom),
        2 => Skin.Shade(EditorPreferences.Current.FullPreset, EditorPreferences.Current.FullCustom),
        3 => Skin.Shade(EditorPreferences.Current.ArtboardPreset, EditorPreferences.Current.ArtboardCustom),
        _ => Skin.PasteboardBrush,
    };
    internal bool FullScreenWithMenus { get; set; }
    /// <summary>Interface preferences' screen modes: Standard, Full Screen with Menus, Full Screen, and a document with artboards.</summary>
    private int ScreenMode => CanvasOnly ? 2 : FullScreenWithMenus ? 1 : _document?.Layers.Any(l => l.Container == Format.LayerContainer.Artboard) == true ? 3 : 0;
    /// <summary>What shows through a transparent picture: the checkerboard, as the Mac's canvas draws it.</summary>
    public bool ShowsTransparency { get; set; } = true;
    public int GuideLineStyle { get; set; }
    private IBrush Paper => ShowsTransparency ? Skin.Checker : Brushes.White;

    /// <summary>The caret: white, over whatever it is on.</summary>
    private static readonly Pen CaretPen = new() { Brush = Brushes.White, Thickness = 1 };

    /// <summary>What a crop is about to take away.</summary>
    private static readonly IBrush DimBrush = Skin.CropDimBrush;

    /// <summary>The Camera Raw panel's own lines: not the document's guides, so not drawn like them.</summary>
    private static readonly Pen UprightPen = new()
    {
        Brush = new SolidColorBrush(Color.FromRgb(0x4F, 0xC3, 0xF7)),
        Thickness = 1.5,
    };

    private CanvasDocument? _document;
    private SKPoint _origin;
    private double _zoom = 1;
    private Point? _dragging;
    private Guid? _guideDrag;
    private SKPoint[]? _distortCorners;
    private int _distortHandle;

    /// <summary>The stroke being drawn, in document pixels, until the pointer comes back up.</summary>
    private readonly List<SKPoint> _stroke = [];
    private readonly List<float> _strokePressures = [];
    internal IReadOnlyList<float>? CompletedStrokePressures { get; private set; }
    private bool _painting;

    /// <summary>When set, dragging paints instead of panning.</summary>
    public bool PaintEnabled { get; set; }

    public bool PanEnabled { get; set; } = true;
    public bool IsPanning => _dragging is not null;
    public Action<SKPoint, KeyModifiers>? MoveTargetPressed { get; set; }

    /// <summary>Which selection tool the pointer is holding.</summary>
    public SelectionTool Selection { get; set; }

    /// <summary>Handed the box a marquee drag ended on, in document pixels, and how it meets the selection.</summary>
    public SelectionMode DefaultSelectionMode { get; set; }
    public Func<SKPoint, SKPoint, SKRectI>? ConstrainMarquee { get; set; }
    public Action<SKRectI, SelectionMode>? MarqueeFinished { get; set; }

    /// <summary>Handed the outline a lasso or a polygonal lasso closed, in document pixels.</summary>
    public Action<IReadOnlyList<SKPoint>, SelectionMode>? LassoFinished { get; set; }

    /// <summary>Handed a click of the wand, in document pixels.</summary>
    public Action<SKPoint, SelectionMode>? WandClicked { get; set; }

    /// <summary>
    /// When set, dragging on the canvas draws a line for the Camera Raw panel to straighten the picture by,
    /// whatever tool is in hand: the panel asks for this while its Draw Guides button is on.
    /// </summary>
    public bool UprightDrawing { get; set; }

    /// <summary>The lines already drawn for the panel, in document pixels, which the canvas draws for it.</summary>
    public IReadOnlyList<(SKPoint Start, SKPoint End)> UprightGuides
    {
        get => _uprightGuides;
        set { _uprightGuides = value; InvalidateVisual(); }
    }

    private IReadOnlyList<(SKPoint Start, SKPoint End)> _uprightGuides = [];

    /// <summary>The line being drawn, in document pixels, until the pointer comes back up.</summary>
    private (SKPoint Start, SKPoint End)? _uprightDraft;

    /// <summary>Handed the line a guide drag finished on, in document pixels.</summary>
    public Action<SKPoint, SKPoint>? UprightDrawn;

    /// <summary>
    /// Handed where the pointer is over the canvas, in document pixels, on every move over it — a panel that
    /// reads a colour out of the picture follows the pointer with this.
    /// </summary>
    public Action<SKPoint>? PointerMovedAt { get; set; }

    /// <summary>The pointer left the canvas, so a readout that was following it can be cleared.</summary>
    public Action? PointerLeftCanvas { get; set; }

    /// <summary>When set, Alt-clicking reports where a Clone Stamp stroke should copy from.</summary>
    public bool SampleSourceOnClick { get; set; }

    /// <summary>Handed the point an Alt-click landed on, in document pixels.</summary>
    public Action<SKPoint>? CloneSourceClicked { get; set; }

    /// <summary>When set, clicking reports the colour under the pointer instead of painting.</summary>
    public bool EyedropperOnClick { get; set; }

    /// <summary>Handed the point the eyedropper was clicked at, in document pixels, and the keys held:
    /// a colour-range pick adds the colour with Shift and takes it away with Alt, as the Mac build's does.</summary>
    public Action<SKPoint, KeyModifiers>? EyedropperClicked { get; set; }

    /// <summary>
    /// Whether the ring that follows an eyedropper drag is drawn — the colour under the pointer across its top
    /// half and the colour the pick is replacing across its bottom, which is the Mac build's own Sample Ring.
    /// </summary>
    public bool ShowsSampleRing { get; set; } = true;

    /// <summary>Whether the sampling ring is up, and the two colours on it, which is what the checks read.</summary>
    internal bool SampleRingShowing => _sampleRing is not null;

    internal (SKColor Original, SKColor Sampled)? SampleRing => _sampleRing;

    /// <summary>The ring while the eyedropper's pointer is down: where it sits, and what it compares.</summary>
    private (SKColor Original, SKColor Sampled)? _sampleRing;
    private Point _sampleAt;
    private SKColor _sampleOriginal;
    private bool _sampling;

    /// <summary>The document point a selection's pixels were taken hold of at, while the drag carries them.</summary>
    private SKPoint? _pixelsFrom;

    private (FloatingPixels Pixels, int Dx, int Dy)? _floating;
    private WriteableBitmap? _floatingImage;

    /// <summary>Whether a press inside the selection takes hold of the pixels under it, which is the window's call.</summary>
    public Func<SKPoint, bool>? PixelsGrabbed { get; set; }

    /// <summary>How far the pixels being carried have come, in whole document pixels.</summary>
    public Action<int, int>? PixelsMoved { get; set; }

    /// <summary>The drag has let the pixels go, wherever they are.</summary>
    public Action? PixelsDropped { get; set; }

    /// <summary>
    /// The pixels a drag is carrying and how far they have come, which the canvas draws where the pointer has them
    /// so a selection's contents follow it — the Mac build's floating selection. The cut is turned into an image
    /// once, when the pixels are taken hold of, because the offset changes on every move and the pixels do not.
    /// </summary>
    public (FloatingPixels Pixels, int Dx, int Dy)? Floating
    {
        get => _floating;
        set
        {
            if (!ReferenceEquals(_floating?.Pixels, value?.Pixels))
            {
                _floatingImage?.Dispose();
                _floatingImage = value is { } carrying ? ToImage(carrying.Pixels.Cut) : null;
            }
            _floating = value;
            InvalidateVisual();
        }
    }

    /// <summary>Whether there are pixels to draw where the pointer is carrying them, for the checks to read.</summary>
    internal bool FloatingShowing => _floatingImage is not null;

    /// <summary>When set, the crop frame below is drawn and can be dragged about.</summary>
    public bool CropEnabled { get; set; }

    /// <summary>The crop frame, in document pixels; null leaves the whole canvas as the frame.</summary>
    public SKRectI? CropBox { get; set; }

    /// <summary>The frame a crop drag has worked out, and where the pointer is, for the app to snap.</summary>
    public Action<SKRectI, SKPoint>? CropChanged { get; set; }

    /// <summary>A double-click inside the frame asks for the crop to be made.</summary>
    public Action? CropCommitted { get; set; }

    private enum CropDrag
    {
        None,
        Create,
        Move,
        Resize,
    }

    private CropDrag _cropDragging;
    private TransformHandle? _cropHandle;
    private SKRectI _cropOriginal;
    private SKPoint _cropStart;
    private SKPoint _cropOriginStart;
    private Point _cropScreenStart;

    /// <summary>When set, dragging draws a shape out and reports the box it made.</summary>
    public bool ShapeEnabled { get; set; }

    /// <summary>Which shape the drag draws, for the outline the canvas shows while it is drawn.</summary>
    public Format.ShapeKind ShapeKind { get; set; }

    /// <summary>Handed the drag's start, the box it made and where a line ended, in document pixels.</summary>
    public Action<SKPoint, SKRectI, SKPoint>? ShapeFinished { get; set; }

    /// <summary>When set, dragging paints a gradient between where it began and where it ended.</summary>
    public bool GradientEnabled { get; set; }
    public (SKPoint Start, SKPoint End)? GradientGuide { get; set; }
    private bool _gradientStartHandle;

    /// <summary>Handed the two ends of a gradient drag, in document pixels.</summary>
    public Action<SKPoint, SKPoint>? GradientFinished { get; set; }

    /// <summary>The line the gradient runs along is being dragged: where it is now.</summary>
    public Action<SKPoint, SKPoint>? GradientChanged { get; set; }

    /// <summary>The gradient's line has been taken hold of: the app starts showing what it would do.</summary>
    public Action? GradientStarted { get; set; }

    private bool _gradientDrag;
    private SKPoint _gradientStart;
    private SKPoint _gradientEnd;

    private bool _shaping;
    private ShapePreviewPlan? _shapePlan;
    private SKBitmap? _shapePreview;
    private SKRectI _shapePreviewBox;
    private SKRectI _shapePreviewAt;
    private SKPoint _shapeAnchor;
    private SKRectI _shapeBox;
    private SKPoint _shapeEnd;

    /// <summary>When set, clicking reports where a new text layer should go.</summary>
    public bool TypeOnClick { get; set; }

    /// <summary>Handed the point the Type tool was clicked at, in document pixels.</summary>
    public Action<SKPoint>? TextClicked { get; set; }

    /// <summary>Whether text is being typed on the canvas, so the keys come here and a caret is drawn.</summary>
    public bool TextEditing { get; private set; }

    /// <summary>The caret to draw, in document pixels, while text is being typed.</summary>
    private SKRect? _textCaret;
    public SKRect? TextCaret
    {
        get => _textCaret;
        set { _textCaret = value; _inputMethod?.CaretChanged(); }
    }

    /// <summary>Text that was typed, a newline included.</summary>
    public double? RefinementOpacity { get; set; }
    public bool ShowsMaskOverlay { get; set; }
    public Avalonia.Media.Imaging.Bitmap? MaskOverlay { get; set; }
    public IReadOnlyList<SKPoint[]> TextSelection { get; set; } = [];
    public Action<Key>? TextCommand { get; set; }
    public Action<SKPoint>? TextDragged { get; set; }
    private bool _textDrag;
    public Action<string>? TextTyped { get; set; }

    /// <summary>The delete key.</summary>
    public Action? TextBackspaced { get; set; }

    /// <summary>The delete key while text is being typed: the character after the caret goes.</summary>
    public Action? TextDeleted { get; set; }

    /// <summary>An arrow or Home or End: which way the caret goes through the words.</summary>
    public Action<TextSession.TextMove, bool>? TextMoved { get; set; }

    /// <summary>Ctrl and Enter, or a click outside the text.</summary>
    public Action? TextCommitted { get; set; }

    /// <summary>Escape.</summary>
    public Action? TextCancelled { get; set; }

    private readonly DispatcherTimer _caretBlink = new() { Interval = TimeSpan.FromMilliseconds(530) };
    private bool _caretOn = true;

    /// <summary>When set, the box below is drawn with its handles and can be dragged about.</summary>
    public bool TransformEnabled { get; set; }

    /// <summary>Whether a guide can be taken hold of and dragged, which the Move tool allows.</summary>
    public bool GuidesDraggable { get; set; }

    /// <summary>Whether a guide may be taken hold of: it has to be shown, and not locked.</summary>
    private bool GuidesMovable => GuidesDraggable && ShowsGuides && !LocksGuides;

    /// <summary>A guide has been taken hold of: the window begins one undo step here.</summary>
    public Action? GuideDragStarted { get; set; }

    /// <summary>
    /// Whether a corner can be dragged on its own. The window allows it for one layer at a time, since a
    /// distortion resamples that layer's pixels and a box around several is not one layer's shape.
    /// </summary>
    public bool DistortEnabled { get; set; }

    /// <summary>A distortion has been taken hold of: the window begins one undo step here.</summary>
    public Action? DistortStarted { get; set; }

    /// <summary>The distortion is something else now; nothing is resampled until it is let go.</summary>
    public Action<IReadOnlyList<SKPoint>>? DistortChanged { get; set; }

    /// <summary>The distortion has been let go: the window resamples the pixels into that shape.</summary>
    public Action<IReadOnlyList<SKPoint>>? DistortFinished { get; set; }

    /// <summary>The guide being dragged has been put at a document position.</summary>
    public Action<Guid, double>? GuideMoved { get; set; }

    /// <summary>The drag has ended; the window decides whether a guide left off the canvas is taken away.</summary>
    public Action? GuideDragFinished { get; set; }

    /// <summary>The box the transform handles sit around, in document pixels.</summary>
    public LayerTransform? TransformBox { get; set; }

    /// <summary>Whether a scale drag keeps the sides in proportion unless Shift says otherwise.</summary>
    public bool TransformLockRatio { get; set; }

    /// <summary>The pointer took hold of the box: the whole drag is one undo step.</summary>
    public Action? TransformStarted { get; set; }

    /// <summary>The box a drag has worked out, for the app to put on the layer.</summary>
    public Action<LayerTransform>? TransformChanged { get; set; }

    public Action? TransformFinished { get; set; }

    /// <summary>Lines to draw along while a drag is snapped to something.</summary>
    public (double? X, double? Y) SnapLines { get; set; }

    /// <summary>When set, a vector outline's nodes and handles can be taken hold of and dragged.</summary>
    public bool PathEnabled { get; set; }

    /// <summary>The outline's nodes being edited, in the mask's own pixels.</summary>
    public Compositor.Core.Document.PathNodes? PathNodes { get; set; }

    /// <summary>Maps an outline point to the document, so the nodes land where the outline is drawn.</summary>
    public Func<SKPoint, SKPoint>? PathToDocument { get; set; }

    /// <summary>Maps a document point back to the outline's pixels, which is where a drag is written.</summary>
    public Func<SKPoint, SKPoint>? DocumentToPath { get; set; }

    /// <summary>A node or handle was taken hold of: the whole drag is one undo step.</summary>
    public Action? NodeDragStarted { get; set; }

    /// <summary>A node or handle has been dragged somewhere, in the mask's own pixels.</summary>
    public Action<int, int, bool, bool, SKPoint>? NodeMoved { get; set; }

    /// <summary>A node was double-clicked to add one after it, or Alt-clicked to take it away.</summary>
    public Action<int, int, bool>? NodeEdited { get; set; }

    /// <summary>The node drag has ended: the window closes the undo step it opened.</summary>
    public Action? NodeDragFinished { get; set; }

    /// <summary>Which node is selected, so its handles are on show.</summary>
    public (int Subpath, int Node)? SelectedNode { get; internal set; }

    private (int Subpath, int Node, bool Handle, bool Outgoing)? _nodeGrab;
    private bool _nodeDragging;

    private TransformHandle? _handle;
    private LayerTransform _dragOriginal;
    private SKPoint _dragStart;

    private bool _transformDragging;
    private bool _selecting;
    private SKPoint _selectionAnchor;
    private SKRectI? _selectionBox;
    /// <summary>
    /// Space held while a Marquee is drawn (upstream fc3c81a): where the pointer and the box's starting corner were
    /// when the move began, and the box's size, so the box follows the pointer rather than resizing, as in Photoshop.
    /// </summary>
    private bool _marqueeSpace;
    private (SKPoint Pointer, SKPoint Anchor, SKPoint Size)? _marqueeMove;

    /// <summary>Whether a Marquee is being dragged out right now, which is when Space moves it.</summary>
    public bool DrawingMarquee => _selecting && Selection is SelectionTool.Rectangle or SelectionTool.Ellipse;

    /// <summary>Space down or up while a Marquee is drawn; the window gives it here instead of taking up the Hand.</summary>
    public void HoldMarqueeSpace(bool held)
    {
        _marqueeSpace = held;
        if (!held) _marqueeMove = null;
    }

    /// <summary>The outline being dragged or clicked out right now, in document pixels.</summary>
    private readonly List<SKPoint> _lasso = [];

    /// <summary>Where the pointer is, so an open polygonal lasso can show the line it would add.</summary>
    private SKPoint? _lassoPointer;
    private SelectionMode _draftMode = SelectionMode.Replace;

    public BrushSettings Brush { get; set; } = new();

    /// <summary>Handed the finished stroke, in document pixels.</summary>
    public Action<IReadOnlyList<SKPoint>>? StrokeFinished { get; set; }

    public CanvasView()
    {
        InitializeInputMethod();
        ClipToBounds = true;
        // The canvas takes the keys while text is being typed, as the Mac build's canvas does.
        Focusable = true;
        _antsTimer.Tick += (_, _) => AdvanceAnts();
        AttachedToVisualTree += (_, _) => _antsTimer.Start();
        DetachedFromVisualTree += (_, _) => { _cpuVersion++; _cpuCancellation?.Cancel(); _navigatorCancellation?.Cancel(); _cpuTiles?.Dispose(); _cpuTiles = null; _cpuTileDocument?.Dispose(); _cpuTileDocument = null; _antsTimer.Stop(); _caretBlink.Stop(); _composite?.Dispose(); _composite = null; _navigatorImage?.Dispose(); _navigatorImage = null; ReleaseDisplayScene(); };
        _caretBlink.Tick += (_, _) =>
        {
            _caretOn = !_caretOn;
            if (TextEditing) InvalidateOverlay();
        };
    }

    private readonly DispatcherTimer _antsTimer = new() { Interval = TimeSpan.FromMilliseconds(80) };
    internal double AntsPhase { get; private set; }
    internal void AdvanceAnts()
    {
        if (_document?.Selection.Path is not { IsEmpty: false } || !IsVisible) return;
        AntsPhase = (AntsPhase + 1) % 8;
        // Only the overlay changed. Reuse the composed image instead of rendering every layer at 12.5 fps.
        base.InvalidateVisual();
    }

    private WriteableBitmap? _composite;
    private CanvasDocument? _compositeDocument;
    private SKRectI _compositeRegion;
    private bool _compositeDirty = true;
    internal int CompositeRenderCount { get; private set; }
    public new void InvalidateVisual()
    {
        _cpuVersion++; _cpuCancellation?.Cancel(); _navigatorCancellation?.Cancel();
        _compositeDirty = true;
        _navigatorDirty = true;
        _sceneDirty = true;
        base.InvalidateVisual();
    }

    internal void InvalidateOverlay() => base.InvalidateVisual();

    /// <summary>Starts typing on the canvas: the keys come here and a caret blinks where the text ends.</summary>
    public void BeginText()
    {
        TextEditing = true;
        _caretOn = true;
        _caretBlink.Start();
        Focus();
        RequeryInputMethod();
        InvalidateVisual();
    }

    /// <summary>Stops typing: the keys go back to the rest of the window.</summary>
    public void EndText()
    {
        TextEditing = false;
        RequeryInputMethod();
        TextCaret = null; TextSelection = []; _textDrag = false;
        _caretBlink.Stop();
        InvalidateVisual();
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        if (TextEditing && e.Text is { Length: > 0 } typed)
        {
            // Whatever the keyboard layout or the input method produced, as it produced it.
            _preedit = "";
            TextTyped?.Invoke(typed);
            e.Handled = true;
            return;
        }
        base.OnTextInput(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        _sourceModifier = e.Key is Key.LeftAlt or Key.RightAlt || e.KeyModifiers.HasFlag(KeyModifiers.Alt); UpdateToolCursor();
        // Windows IME owns Enter, Escape, arrows and deletion while composing.
        if (TextEditing && _preedit.Length > 0) { e.Handled = true; return; }
        if (TextEditing)
        {
            if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key is Key.A or Key.C or Key.X or Key.V)
            { TextCommand?.Invoke(e.Key); e.Handled = true; return; }
            switch (e.Key)
            {
                case Key.Escape:
                    _toolZoomStart = null;
                    // Type preferences: with Use ESC Key to Commit Text off, Escape throws the edit away, as Ctrl+Escape always does.
                    if (e.KeyModifiers.HasFlag(KeyModifiers.Control) || !EditorPreferences.Current.EscapeCommitsText) TextCancelled?.Invoke(); else TextCommitted?.Invoke();
                    e.Handled = true;
                    return;
                case Key.Enter or Key.Return when e.KeyModifiers.HasFlag(KeyModifiers.Control):
                    TextCommitted?.Invoke();
                    e.Handled = true;
                    return;
                case Key.Enter or Key.Return:
                    TextTyped?.Invoke("\n");
                    e.Handled = true;
                    return;
                case Key.Back:
                    TextBackspaced?.Invoke();
                    e.Handled = true;
                    return;
                case Key.Delete:
                    TextDeleted?.Invoke();
                    e.Handled = true;
                    return;
                case Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End:

                    TextMoved?.Invoke(e.Key switch
                    {
                        Key.Left => TextSession.TextMove.Left,
                        Key.Right => TextSession.TextMove.Right,
                        Key.Up => TextSession.TextMove.Up,
                        Key.Down => TextSession.TextMove.Down,
                        Key.Home => TextSession.TextMove.Home,
                        _ => TextSession.TextMove.End,
                    }, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                    e.Handled = true;
                    return;
            }
        }
        base.OnKeyDown(e);
    }

    public CanvasDocument? Document
    {
        get => _document;
        set
        {
            _document = value;
            InvalidateVisual();
            Fit(initial: true);
        }
    }

    /// <summary>
    /// A document to draw instead of the one being edited, while a filter panel is open. It is the same size
    /// and shares everything but the layer being filtered, so the canvas shows the filter without the document
    /// being touched. The owner must clear this before disposing it.
    /// </summary>
    public CanvasDocument? PreviewDocument { get; set; }
    internal double PreviewResolutionScale { get; set; } = 1;

    public double Zoom => _zoom;

    /// <summary>The document place at the view's top left corner, which the ruler strips are numbered from.</summary>
    public double OriginX => _origin.X;

    /// <summary>The same down the side.</summary>
    public double OriginY => _origin.Y;

    /// <summary>
    /// Called whenever the view moves over the document or changes zoom, so what is drawn around the canvas —
    /// the rulers — can follow it.
    /// </summary>
    public Action? ViewportChanged { get; set; }

    /// <summary>Where the view sits over the document now, which a reload puts back afterwards.</summary>
    public (double Zoom, double OriginX, double OriginY) Viewport => (_zoom, _origin.X, _origin.Y);

    /// <summary>Puts the view back where it was, for a document that has been swapped underneath it.</summary>
    public void RestoreViewport((double Zoom, double OriginX, double OriginY) viewport)
    {
        _zoom = Math.Clamp(viewport.Zoom, 0.01, 32);
        _origin = new SKPoint((float)viewport.OriginX, (float)viewport.OriginY);
        Moved();
    }

    /// <summary>The layout grid drawn under the guides and everything else, or null when it is off.</summary>
    public LayoutGrid? Grid { get; set; }

    /// <summary>
    /// A line around every document pixel once the view is in far enough to see them, which is what tells one
    /// pixel from the next when working close up. Photoshop shows it from 800% up.
    /// </summary>
    public bool PixelGrid { get; set; }

    /// <summary>Whether the guides are drawn at all: hiding them is a view choice, not a change to them.</summary>
    public bool ShowsGuides { get; set; } = true;
    /// <summary>The selection whose outline Show Extras hid. It still limits edits; any other selection shows its outline.</summary>
    public SKPath? HiddenSelection { get; set; }
    /// <summary>The Move tool's pixel gaps, drawn while they're set.</summary>
    public IReadOnlyList<DistanceLine> DistanceLines { get; set; } = [];
    /// <summary>Where the pointer is when nothing is being dragged, with the keys held; for the Move tool's gaps.</summary>
    public Action<SKPoint, KeyModifiers>? HoverMoved { get; set; }
    /// <summary>A Marquee being drawn changed size.</summary>
    public Action? MarqueeMoved { get; set; }
    /// <summary>The box of a Marquee being drawn, for the status bar.</summary>
    public SKRect? DrawingSelectionBox => DrawingMarquee ? _selectionBox : null;
    /// <summary>Whether the transform drag in hand moves rather than resizes or turns.</summary>
    public bool TransformMoving => _transformDragging && _handle is null;

    /// <summary>Whether the guides may be dragged. Locked, they are drawn but a click passes them by.</summary>
    public bool LocksGuides { get; set; }

    /// <summary>Whether the Move tool's transform handles are drawn around the selected layer.</summary>
    public bool ShowsTransformControls { get; set; } = true;

    /// <summary>
    /// Whether the Move tool's handles are there for a click at this point: the handles are off entirely when
    /// they are hidden, so what they draw and what they catch cannot come apart.
    /// </summary>
    private bool TransformHandles => TransformEnabled && ShowsTransformControls;

    /// <summary>The layout grid's own zoom of 8: one document pixel covers eight view points or more.</summary>
    private const double PixelGridZoom = 8;

    /// <summary>Whether the view had to stop zooming out because one screenful would be too big to draw.</summary>
    public bool ZoomedOutAsFarAsItGoes { get; private set; }

    /// <summary>Shows the whole canvas, as far out as one screenful may composite.</summary>
    public void Fit() => Fit(false);

    private void Fit(bool initial)
    {
        if (_document is null || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var radians = ViewAngle * Math.PI / 180;
        var across = Bounds.Width / (Math.Abs(Math.Cos(radians)) * _document.Width + Math.Abs(Math.Sin(radians)) * _document.Height);
        var down = Bounds.Height / (Math.Abs(Math.Sin(radians)) * _document.Width + Math.Abs(Math.Cos(radians)) * _document.Height);
        SetZoom(Math.Min(initial ? 1 : 32, Math.Min(across, down)));
        _origin = new SKPoint(
            (float)((_document.Width - Bounds.Width / _zoom) / 2),
            (float)((_document.Height - Bounds.Height / _zoom) / 2));
        Moved();
    }

    public void ActualSize()
    {
        var centre = _document is null
            ? new SKPoint()
            : new SKPoint(_origin.X + (float)(Bounds.Width / _zoom / 2), _origin.Y + (float)(Bounds.Height / _zoom / 2));
        SetZoom(1);
        _origin = new SKPoint((float)(centre.X - Bounds.Width / 2), (float)(centre.Y - Bounds.Height / 2));
        Moved();
    }

    public void ZoomBy(double factor)
        => ZoomAt(factor, new Point(Bounds.Width / 2, Bounds.Height / 2));

    /// <summary>Keep the document pixel under the pointer fixed, including at the zoom limits.</summary>
    public void ZoomAt(double factor, Point pointer)
    {
        if (!double.IsFinite(factor) || factor <= 0) return;
        var before = ToDocument(pointer);
        SetZoom(_zoom * factor);
        var local = Unrotate(pointer);
        _origin = new SKPoint((float)(before.X - local.X / _zoom), (float)(before.Y - local.Y / _zoom));
        Moved();
    }

    /// <summary>The view has moved or changed zoom: it is redrawn, and whatever follows it is told.</summary>
    private void Moved()
    {
        base.InvalidateVisual();
        ViewportChanged?.Invoke();
    }
    /// <summary>Zoom Clicked Point to Center: after a zoom, the point zoomed at is brought to the middle of the view.</summary>
    private void CenterOn(Point at)
    { if (EditorPreferences.Current.ZoomToCenter) PanScreenBy(Bounds.Width / 2 - at.X, Bounds.Height / 2 - at.Y); }
    internal void PanScreenBy(double x, double y)
    {
        var start = Unrotate(default); var end = Unrotate(new Point(x, y));
        _origin = new SKPoint(_origin.X - (float)((end.X - start.X) / _zoom), _origin.Y - (float)((end.Y - start.Y) / _zoom));
        Moved();
    }

    private void SetZoom(double zoom)
    {
        _zoom = Math.Clamp(zoom, 0.01, 32);
        if (_document is null) return;
        // One screenful must not ask for more than the limit; stop zooming out when it would.
        var needed = (long)(Bounds.Width / _zoom) * (long)(Bounds.Height / _zoom);
        ZoomedOutAsFarAsItGoes = false;
        if (needed > ViewportPixelLimit)
        {
            var allowed = Math.Sqrt(Bounds.Width * (double)Bounds.Height / ViewportPixelLimit);
            _zoom = Math.Max(_zoom, allowed);
            ZoomedOutAsFarAsItGoes = true;
        }
    }

    public bool CanvasOnly { get; set; }
    private ColorChannels _displayChannels = ColorChannels.RGB;
    public ColorChannels DisplayChannels { get => _displayChannels; set { if (_displayChannels == value) return; _displayChannels = value; _compositeDirty = true; InvalidateVisual(); } }
    private SKBitmap? _alphaDisplay;
    public SKBitmap? AlphaDisplay { get => _alphaDisplay; set { if (ReferenceEquals(_alphaDisplay, value)) return; _alphaDisplay = value; _compositeDirty = true; InvalidateVisual(); } }

    public override void Render(DrawingContext context)
    {
        var size = Bounds.Size;
        context.DrawRectangle(Backdrop, null, new Rect(0, 0, size.Width, size.Height));
        // What is drawn is the preview while a panel is showing one, and the document itself otherwise.
        if ((PreviewDocument ?? _document) is not { } document) return;

        var corners = new[] { ToDocument(default), ToDocument(new Point(size.Width, 0)), ToDocument(new Point(0, size.Height)), ToDocument(new Point(size.Width, size.Height)) };
        var left = (int)Math.Floor(corners.Min(p => p.X));
        var top = (int)Math.Floor(corners.Min(p => p.Y));
        var right = (int)Math.Ceiling(corners.Max(p => p.X));
        var bottom = (int)Math.Ceiling(corners.Max(p => p.Y));
        var region = SKRectI.Intersect(SKRectI.Create(left, top, right - left, bottom - top),
            SKRectI.Create(0, 0, document.Width, document.Height));
        if (region.Width <= 0 || region.Height <= 0)
        {
            _drawingScene = true;
            try { using (context.PushTransform(ViewRotation)) { DrawGrid(context, document); DrawPixelGrid(context, document); if (ShowsGuides) DrawGuides(context, document); EditingOverlay?.Invoke(context, ToScreen); } }
            finally { _drawingScene = false; }
            DrawNavigator(context); if (!PlacingFilter) DrawToolCursor(context); return;
        }

        UpdateDisplayScene(document);
        if (_displayScene is null && (_composite is null || _compositeDirty || !ReferenceEquals(document, _compositeDocument) || region != _compositeRegion || _cpuRenderedMaximum != CpuMaximum))
        {
            QueueCpuComposite(document, region);
        }
        var destination = new Rect(
            (region.Left - _origin.X) * _zoom,
            (region.Top - _origin.Y) * _zoom,
            region.Width * _zoom,
            region.Height * _zoom);
        _drawingScene = true;
        try
        {
        using var rotation = context.PushTransform(ViewRotation);
        // The border Interface preferences give this screen mode: a line, the drop shadow, or nothing.
        switch (EditorPreferences.Current.ScreenBorders[ScreenMode])
        {
            case 0: context.DrawRectangle(null, new Pen(new SolidColorBrush(Color.FromArgb(0x80, 0, 0, 0)), 1), destination.Inflate(.5)); break;
            case 1: DrawPaperShadow(context, destination); break;
        }
        // The checkerboard under the picture, so transparent pixels show through it as they do on the Mac.
        context.DrawRectangle(Paper, null, destination);
        if (_displayScene is { } scene) context.Custom(new SceneDrawOperation(scene, new Rect(Bounds.Size), _origin, _zoom));
        else if (_composite is not null && ReferenceEquals(document, _compositeDocument))
        {
            var oldDestination = new Rect((_compositeRegion.Left - _origin.X) * _zoom, (_compositeRegion.Top - _origin.Y) * _zoom,
                _compositeRegion.Width * _zoom, _compositeRegion.Height * _zoom);
            context.DrawImage(_composite, oldDestination);
            if (!CpuRenderPending) context.Custom(new CpuFrameOperation(new Rect(Bounds.Size), LastCpuCompositeMilliseconds));
        }
        context.DrawRectangle(null, Skin.PictureEdgePen, destination);
        DrawGrid(context, document);
        DrawPixelGrid(context, document);
        if (ShowsGuides) DrawGuides(context, document);
        DrawSelection(context);
        DrawUprightGuides(context);
        DrawStroke(context);
        DrawFloating(context);
        }
        finally { _drawingScene = false; }
        if (_toolZoomStart is { } zoomStart && _toolZoomMoved && !ScrubbyZoom) context.DrawRectangle(null, Skin.TransformPen, new Rect(zoomStart, _toolZoomLast));
        DrawSampleRing(context);
        DrawNavigator(context);
        if (!PlacingFilter) DrawToolCursor(context);
    }

    /// <summary>The pixels a drag is carrying, drawn where the pointer has put them.</summary>
    private void DrawFloating(DrawingContext context)
    {
        if (_floating is not { } carrying || _floatingImage is not { } image) return;
        var at = ToScreen(new SKPoint(carrying.Pixels.CutAt.X + carrying.Dx, carrying.Pixels.CutAt.Y + carrying.Dy));
        context.DrawImage(image,
            new Rect(at.X, at.Y, carrying.Pixels.Cut.Width * _zoom, carrying.Pixels.Cut.Height * _zoom));
    }

    /// <summary>
    /// Reads the colour under the pointer as the canvas shows it and puts it on the ring. The read is of one
    /// pixel through the region renderer rather than of the whole picture, so a drag can sample as fast as the
    /// pointer moves; it is the same route the canvas's own drawing takes, so what the ring names is drawn.
    /// </summary>
    internal Func<SKPoint, SKColor>? SampleColor;
    private void Sample()
    {
        var point = ToDocument(_sampleAt);
        var x = (int)Math.Floor(point.X);
        var y = (int)Math.Floor(point.Y);
        var sampled = _sampleOriginal;
        if ((PreviewDocument ?? _document) is { } document
            && x >= 0 && y >= 0 && x < document.Width && y < document.Height)
        {
            if (SampleColor is not null) sampled = SampleColor(point);
            else { using var one = DocumentRenderer.RenderRegion(document, SKRectI.Create(x, y, 1, 1)); sampled = one.GetPixel(0, 0); }
        }
        _sampleRing = ShowsSampleRing ? (_sampleOriginal, sampled) : null;
        InvalidateOverlay();
    }

    /// <summary>
    /// The ring an eyedropper drag carries, as the Mac build's Sample Ring draws it: a band of grey with the
    /// colour being sampled stroked across its top half and the colour being replaced across its bottom, so the
    /// two can be told apart at a glance while the pointer is moving.
    /// </summary>
    private void DrawSampleRing(DrawingContext context)
    {
        if (_sampleRing is not { } ring) return;
        const double side = 116, inset = 15, band = 24, weight = 16;
        var box = new Rect(_sampleAt.X - side / 2, _sampleAt.Y - side / 2, side, side);
        var oval = new EllipseGeometry(new Rect(box.X + inset, box.Y + inset,
            box.Width - inset * 2, box.Height - inset * 2));
        context.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromRgb(0x73, 0x73, 0x73)), band), oval);
        foreach (var (colour, top) in new[] { (ring.Sampled, true), (ring.Original, false) })
        {
            var half = new Rect(box.X, top ? box.Y : box.Y + box.Height / 2, box.Width, box.Height / 2);
            using (context.PushClip(half))
            {
                context.DrawGeometry(null,
                    new Pen(new SolidColorBrush(Color.FromArgb(colour.Alpha, colour.Red, colour.Green, colour.Blue)),
                        weight),
                    oval);
            }
        }
    }

    /// <summary>
    /// The lines the Camera Raw panel is straightening by, and the one being drawn, in a colour of their own so
    /// they read as the panel's rather than as the document's own guides.
    /// </summary>
    private void DrawUprightGuides(DrawingContext context)
    {
        foreach (var (start, end) in _uprightGuides) context.DrawLine(UprightPen, ToScreen(start), ToScreen(end));
        if (_uprightDraft is { } draft) context.DrawLine(UprightPen, ToScreen(draft.Start), ToScreen(draft.End));
    }

    /// <summary>
    /// The shadow the paper casts on the pasteboard, as the Mac's canvas draws it: black at 0.35, blurred 14
    /// points, three points down. A drawing context has no blur, so it goes down as bands of falling strength,
    /// each drawn over the last so they accumulate against the picture and fade away from it.
    /// </summary>
    private static void DrawPaperShadow(DrawingContext context, Rect paper)
    {
        const int bands = 7;
        const double blur = 14;
        for (var band = bands; band >= 1; band--)
        {
            var spread = blur * band / bands;
            var brush = new SolidColorBrush(Color.FromArgb(0x0D, 0, 0, 0));
            context.DrawRectangle(brush, null, new Rect(paper.X - spread, paper.Y - spread + 3,
                paper.Width + spread * 2, paper.Height + spread * 2));
        }
    }

    /// <summary>The layout grid, drawn over the picture as Photoshop draws it and under everything else.</summary>
    /// <summary>
    /// The guide within reach of a click, if any: a guide is a line, so what is near it is a click whose
    /// crossways coordinate is within a handle's grab of it.
    /// </summary>
    private Guid? GuideAt(SKPoint point)
    {
        if (_document is not { } document || document.Guides.Count == 0) return null;
        var tolerance = TransformEdits.Grab / _zoom;
        return GuideEdits.At(document, Format.GuideAxis.Vertical, point.X, tolerance)
            ?? GuideEdits.At(document, Format.GuideAxis.Horizontal, point.Y, tolerance);
    }

    private void DrawGrid(DrawingContext context, CanvasDocument document)
    {
        if (Grid is not { } grid) return;
        var corners = new[] { Unrotate(new Point(0, 0)), Unrotate(new Point(Bounds.Width, 0)), Unrotate(new Point(0, Bounds.Height)), Unrotate(new Point(Bounds.Width, Bounds.Height)) };
        var left = corners.Min(p => p.X); var right = corners.Max(p => p.X); var top = corners.Min(p => p.Y); var bottom = corners.Max(p => p.Y);
        var lines = grid.WorkspaceLines(left, top, right, bottom, _zoom, _origin.X, _origin.Y);
        foreach (var x in lines.VerticalFine) context.DrawLine(Skin.GridFinePen, new Point(x, top), new Point(x, bottom));
        foreach (var y in lines.HorizontalFine) context.DrawLine(Skin.GridFinePen, new Point(left, y), new Point(right, y));
        foreach (var x in lines.VerticalMajor) context.DrawLine(Skin.GridPen, new Point(x, top), new Point(x, bottom));
        foreach (var y in lines.HorizontalMajor) context.DrawLine(Skin.GridPen, new Point(left, y), new Point(right, y));
    }

    /// <summary>
    /// A line around every document pixel, drawn only when one pixel is at least eight points across: any
    /// closer and the lines would be the picture rather than a guide to it.
    /// </summary>
    private void DrawPixelGrid(DrawingContext context, CanvasDocument document)
    {
        if (!PixelGrid || _zoom < PixelGridZoom) return;
        var corners = new[] { Unrotate(new Point(0, 0)), Unrotate(new Point(Bounds.Width, 0)), Unrotate(new Point(0, Bounds.Height)), Unrotate(new Point(Bounds.Width, Bounds.Height)) };
        var left = corners.Min(p => p.X); var right = corners.Max(p => p.X); var top = corners.Min(p => p.Y); var bottom = corners.Max(p => p.Y);
        var lines = new LayoutGrid(8, 8).WorkspaceLines(left, top, right, bottom, _zoom, _origin.X, _origin.Y);
        foreach (var x in lines.VerticalFine.Concat(lines.VerticalMajor)) context.DrawLine(Skin.PixelGridPen, new Point(x, top), new Point(x, bottom));
        foreach (var y in lines.HorizontalFine.Concat(lines.HorizontalMajor)) context.DrawLine(Skin.PixelGridPen, new Point(left, y), new Point(right, y));
    }

    /// <summary>The alignment guides, across the whole canvas at the place each one sits.</summary>
    private void DrawGuides(DrawingContext context, CanvasDocument document)
    {
        foreach (var guide in document.Guides)
        {
            var (x1, y1, x2, y2) = GuideEdits.WorkspaceLine(guide, Bounds.Width, Bounds.Height,
                _zoom, _origin.X, _origin.Y);
            var extent = Math.Sqrt(Bounds.Width * Bounds.Width + Bounds.Height * Bounds.Height);
            if (guide.Axis == Format.GuideAxis.Vertical) { y1 = -extent; y2 = extent; }
            else { x1 = -extent; x2 = extent; }
            // A guide that belongs to an artboard takes the Artboard color and style Guides, Grid and Slices gives it.
            var onArtboard = guide.ArtboardID is { } board && _document?.Layers.Any(l => l.ID == board) == true;
            var style = onArtboard ? EditorPreferences.Current.ArtboardGuideStyle : GuideLineStyle;
            var color = onArtboard ? new SolidColorBrush(Color.Parse(EditorPreferences.Current.ArtboardGuideColor)) : Skin.GuidePen.Brush;
            var guidePen = new Pen(SelectedGuides.Contains(guide.ID) ? Skin.AccentBrush : color, 1) { DashStyle = style == 0 ? null : style == 1 ? DashStyle.Dash : DashStyle.Dot };
            context.DrawLine(guidePen, new Point(x1, y1), new Point(x2, y2));
        }
    }

    /// <summary>The caret, drawn over everything else while text is being typed.</summary>
    private void DrawCaret(DrawingContext context)
    {
        if (ShowsMaskOverlay && MaskOverlay is { } mask)
        {
            var a = ToScreen(new SKPoint(0, 0)); var b = ToScreen(new SKPoint(_document?.Width ?? 1, _document?.Height ?? 1));
            context.DrawImage(mask, new Rect(a, b));
        }
        if (!TextEditing) return;
        foreach (var polygon in TextSelection)
        {
            var path = new StreamGeometry(); using (var draw = path.Open())
            { draw.BeginFigure(ToScreen(polygon[0]), true); foreach (var p in polygon.Skip(1)) draw.LineTo(ToScreen(p)); draw.EndFigure(true); }
            context.DrawGeometry(new SolidColorBrush(Color.FromArgb(110, 35, 125, 235)), null, path);
        }
        if (!_caretOn || TextCaret is not { } caret) return;
        var top = ToScreen(new SKPoint(caret.Left, caret.Top));
        var bottom = ToScreen(new SKPoint(caret.Right, caret.Bottom));
        context.DrawLine(CaretPen, top, bottom);
    }

    /// <summary>
    /// The gradient line being dragged, with a cross at each end as the Mac draws its ends. It goes down as
    /// the Mac's does — a black line under a white one — so it reads over a dark picture and a light one alike.
    /// </summary>
    private void DrawGradient(DrawingContext context)
    {
        if (!_gradientDrag && (!GradientEnabled || GradientGuide is null)) return;
        var under = new Pen(new SolidColorBrush(Color.FromArgb(0xB3, 0, 0, 0)), 3);
        var over = new Pen(Brushes.White, 1);
        var from = ToScreen(_gradientDrag ? _gradientStart : GradientGuide!.Value.Start);
        var to = ToScreen(_gradientDrag ? _gradientEnd : GradientGuide!.Value.End);
        foreach (var pen in new[] { under, over })
        {
            context.DrawLine(pen, from, to);
            foreach (var end in new[] { from, to })
            {
                context.DrawLine(pen, new Point(end.X - 6, end.Y), new Point(end.X + 6, end.Y));
                context.DrawLine(pen, new Point(end.X, end.Y - 6), new Point(end.X, end.Y + 6));
            }
        }
    }

    /// <summary>
    /// The shape being dragged, shown as the shape it will be — the app hands over the style, so what is drawn
    /// while the drag is under way is the pixels the shape will be made of — with its outline over the top, so
    /// the bounds can be seen against what is under them.
    /// </summary>
    private void DrawShape(DrawingContext context)
    {
        if (!_shaping) return;
        var pen = new Pen { Brush = Brushes.White, Thickness = 1, DashStyle = new DashStyle([4.0, 4.0], 0) };
        if (ShapeKind == Format.ShapeKind.Line) context.DrawLine(pen, ToScreen(_shapeAnchor), ToScreen(_shapeEnd));
        DrawShapePreview(context);
        if (ShapeKind == Format.ShapeKind.Line) return;
        var corner = ToScreen(new SKPoint(_shapeBox.Left, _shapeBox.Top));
        var box = new Rect(corner.X, corner.Y, _shapeBox.Width * _zoom, _shapeBox.Height * _zoom);
        if (ShapeKind == Format.ShapeKind.Ellipse) context.DrawEllipse(null, pen, box.Center, box.Width / 2, box.Height / 2);
        else context.DrawRectangle(null, pen, box);
    }

    /// <summary>
    /// The pixels the shape being dragged is going to be made of, drawn where they will land. The app is asked
    /// what the shape is — its style and the box that will hold it — since only the app knows the colour, the
    /// corner radius and where a line's ends are. Without it, a drag shows its outline alone.
    /// </summary>
    private void DrawShapePreview(DrawingContext context)
    {
        if (ShapePreviewFor is not { } ask || _shapeBox.Width <= 0 || _shapeBox.Height <= 0) return;
        if (_shapePreviewBox != _shapeBox)
        {
            // Only when the box has changed: a redraw that moves nothing should not build it again.
            var (style, at) = ask(_shapeBox);
            _shapePreview?.Dispose();
            _shapePreview = ShapeEdits.Image(style, Math.Max(1, at.Width), Math.Max(1, at.Height));
            _shapePreviewBox = _shapeBox;
            _shapePreviewAt = at;
        }
        if (_shapePreview is not { } preview) return;
        var corner = ToScreen(new SKPoint(_shapePreviewAt.Left, _shapePreviewAt.Top));
        using var image = ToImage(preview);
        context.DrawImage(image, new Rect(corner.X, corner.Y,
            _shapePreviewAt.Width * _zoom, _shapePreviewAt.Height * _zoom));
    }

    /// <summary>What a shape being dragged will be made of: the style, and the box its pixels will cover.</summary>
    public delegate (LayerShapeStyle Style, SKRectI Box) ShapePreviewPlan(SKRectI dragged);

    /// <summary>The app's answer to what the shape being dragged will be made of, or null when the tool that
    /// is not the shape tool is in use.</summary>
    public ShapePreviewPlan? ShapePreviewFor
    {
        get => _shapePlan;
        set
        {
            _shapePlan = value;
            ForgetShapePreview();
        }
    }

    /// <summary>
    /// Draws a gradient line as if it were being dragged, so the self check can look at a drawing that needs
    /// a pointer to make. Both ends are in document pixels.
    /// </summary>
    public void PreviewGradient(SKPoint from, SKPoint to)
    {
        _gradientStart = from;
        _gradientEnd = to;
        _gradientDrag = true;
        InvalidateVisual();
    }

    /// <summary>Drops the shape preview's own pixels, which are the canvas' to free.</summary>
    private void ForgetShapePreview()
    {
        _shapePreview?.Dispose();
        _shapePreview = null;
        _shapePreviewBox = default;
        _shapePreviewAt = default;
    }

    /// <summary>
    /// Draws a shape as if it were being dragged, so the self check can look at a preview that needs a pointer
    /// to make. The box is in document pixels.
    /// </summary>
    public void PreviewShape(SKRectI box)
    {
        _shapeBox = box;
        _shapeAnchor = new SKPoint(box.Left, box.Top);
        _shapeEnd = new SKPoint(box.Right, box.Bottom);
        _shaping = true;
        InvalidateVisual();
    }

    /// <summary>Whether a crop drag is under way, so the tool is not reset under it.</summary>
    public bool CropDragging => _cropDragging is not CropDrag.None;

    /// <summary>Whether the crop frame is being moved whole rather than by an edge, which snaps differently.</summary>
    public bool CropMoving => _cropDragging == CropDrag.Move;

    /// <summary>The ratio a crop drag is held to, or null for a free frame; the app sets it.</summary>
    public double? CropRatio { get; set; }

    private SKRectI WholeCanvas() => _document is { } document
        ? SKRectI.Create(0, 0, document.Width, document.Height)
        : SKRectI.Create(0, 0, 1, 1);

    /// <summary>Whether a document point is inside a frame, which is what tells a move from a new frame.</summary>
    private static bool Inside(SKRectI frame, SKPoint point) =>
        point.X >= frame.Left && point.X < frame.Right && point.Y >= frame.Top && point.Y < frame.Bottom;

    /// <summary>Lets go of an outline that is being drawn, as Escape does in the Mac build.</summary>
    public void CancelDraft()
    {
        _selecting = false;
        ClearDraft();
        InvalidateVisual();
    }

    /// <summary>
    /// Takes hold of a handle, or of the box itself, if the click landed on one. The drag is measured from
    /// where it began rather than compounded, so the app can hold the box it started with.
    /// </summary>
    private bool beginTransformDrag(LayerTransform box, SKPoint point, KeyModifiers modifiers)
    {
        var handle = TransformHandles
            ? TransformHandleAt(box, point) : null;
        // Ctrl on a corner takes hold of that corner on its own, which is a distortion: the shape it is
        // dragged into is not a rectangle with an angle, so the pixels are resampled into it on release.
        if (handle is { } corner && Corner(corner) is { } index && DistortEnabled
            && modifiers.HasFlag(KeyModifiers.Control))
        {
            _distortCorners = TransformEdits.Corners(box);
            _distortHandle = index;
            DistortStarted?.Invoke();
            InvalidateVisual();
            return true;
        }
        if (handle is null && !box.Contains(point)) return false;
        _transformDragging = true;
        _handle = handle;
        _dragOriginal = box;
        _dragStart = point;
        TransformStarted?.Invoke();
        return true;
    }

    /// <summary>Which of the four corners a handle is, or null for the edges, the middle and the turn grip.</summary>
    private static int? Corner(TransformHandle handle) => handle switch
    {
        TransformHandle.TopLeft => 0,
        TransformHandle.TopRight => 1,
        TransformHandle.BottomRight => 2,
        TransformHandle.BottomLeft => 3,
        _ => null,
    };

    /// <summary>Closes an open polygonal lasso and hands it to the app.</summary>
    private void CompleteSelection()
    {
        var points = _lasso.ToList();
        var mode = _draftMode;
        ClearDraft();
        InvalidateVisual();
        LassoFinished?.Invoke(points, mode);
    }

    private void ClearDraft()
    {
        _lasso.Clear();
        _lassoPointer = null;
        _selectionBox = null;
        // A Space still down when the box is let go moves nothing more: the next box is drawn, not moved.
        _marqueeSpace = false;
        _marqueeMove = null;
        _draftMode = SelectionMode.Replace;
    }

    /// <summary>Whether a new sample is far enough from the last to be worth keeping, in document pixels.</summary>
    private bool Moved(SKPoint point) =>
        _lasso.Count == 0 || Math.Abs(point.X - _lasso[^1].X) + Math.Abs(point.Y - _lasso[^1].Y) >= 0.5f;

    /// <summary>Whether a click is on the point a polygon started from, within eight screen pixels.</summary>
    private bool Near(Point screen, SKPoint document)
    {
        var start = ToScreen(document);
        return Math.Abs(screen.X - start.X) <= 8 && Math.Abs(screen.Y - start.Y) <= 8;
    }

    /// <summary>
    /// How a new shape meets the selection already there: Option takes away, Shift adds, otherwise it
    /// replaces, as the Mac build reads the modifiers.
    /// </summary>
    private SelectionMode ModeOf(KeyModifiers modifiers) =>
        modifiers.HasFlag(KeyModifiers.Alt) ? modifiers.HasFlag(KeyModifiers.Shift) ? SelectionMode.Intersect : SelectionMode.Subtract
        : modifiers.HasFlag(KeyModifiers.Shift) ? SelectionMode.Add : DefaultSelectionMode;

    /// <summary>The outline of what is selected, and of the shape being dragged or clicked out.</summary>
    private void DrawSelection(DrawingContext context)
    {
        DrawCaret(context);
        DrawPreedit(context);
        DrawGradient(context);
        DrawShape(context);
        DrawDraft(context);
        DrawCrop(context);
        DrawTransform(context);
        EditingOverlay?.Invoke(context, ToScreen);
        DrawNodes(context);
        DrawDistances(context);
        DrawDragOutSize(context);
        if (_document?.Selection.Path is not { } path || path.IsEmpty || ReferenceEquals(path, HiddenSelection)) return;
        // A white line with a black dashed one over it, as the Mac's overlay draws the marching ants.
        var outline = new Pen(Brushes.White, 1);
        var ants = new Pen(Brushes.Black, 1) { DashStyle = new DashStyle([4.0, 4.0], AntsPhase) };
        foreach (var contour in Contours(path))
        {
            if (contour.Count < 2) continue;
            var geometry = new StreamGeometry();
            using (var builder = geometry.Open())
            {
                builder.BeginFigure(ToScreen(contour[0]), false);
                for (var index = 1; index < contour.Count; index++) builder.LineTo(ToScreen(contour[index]));
                builder.EndFigure(true);
            }
            context.DrawGeometry(null, outline, geometry);
            context.DrawGeometry(null, ants, geometry);
        }
    }

    private static readonly Typeface LabelFace = new("Segoe UI, Microsoft YaHei UI, Noto Sans SC", FontStyle.Normal, FontWeight.Medium);
    private static FormattedText LabelText(string text) => new(text, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, LabelFace, 11, Brushes.White);

    /// <summary>What's being dragged out, for the label beside the pointer: a Marquee's, a shape's or a resized layer's
    /// width and height, or a line's length, with the point being dragged, in document pixels. Null between drags.</summary>
    private (string Text, SKPoint Corner)? DragOutSize()
    {
        static string Size(double width, double height) => $"{Math.Round(width):0} × {Math.Round(height):0} px";
        static SKPoint Farthest(SKRect box, SKPoint anchor) => new[] { new SKPoint(box.Left, box.Top), new SKPoint(box.Right, box.Top), new SKPoint(box.Left, box.Bottom), new SKPoint(box.Right, box.Bottom) }
            .MaxBy(p => SKPoint.DistanceSquared(p, anchor));
        if (_transformDragging && _handle is { } handle && TransformBox is { } size && _toolPointer is { } pointer)
            return (handle == TransformHandle.Rotate ? $"{size.Rotation:0.#}°" : Size(size.Width, size.Height), ToDocument(pointer));
        if (_shaping)
        {
            if (ShapeKind == Format.ShapeKind.Line) return ($"{Math.Round(SKPoint.Distance(_shapeAnchor, _shapeEnd)):0} px", _shapeEnd);
            return _shapeBox.Width > 0 && _shapeBox.Height > 0 ? (Size(_shapeBox.Width, _shapeBox.Height), Farthest(new SKRect(_shapeBox.Left, _shapeBox.Top, _shapeBox.Right, _shapeBox.Bottom), _shapeAnchor)) : null;
        }
        return DrawingSelectionBox is { Width: > 0, Height: > 0 } box ? (Size(box.Width, box.Height), Farthest(box, _selectionAnchor)) : null;
    }

    /// <summary>The size of a shape being dragged out, for the status bar: its kind's name, then the label's text.</summary>
    public (bool Line, string Text)? DraggedShapeSize => _shaping && DragOutSize() is { } size ? (ShapeKind == Format.ShapeKind.Line, size.Text) : null;

    /// <summary>The size of what's being dragged, in a dark label just above and right of the point being dragged, the
    /// other side of it near the view's edge.</summary>
    private void DrawDragOutSize(DrawingContext context)
    {
        if (DragOutSize() is not { } size) return;
        var corner = ToScreen(size.Corner); var text = LabelText(size.Text);
        var label = new Rect(corner.X + 14, corner.Y - 14 - (text.Height + 6), text.Width + 12, text.Height + 6);
        if (label.Right > Bounds.Width - 4) label = label.WithX(corner.X - 14 - label.Width);
        if (label.Y < 4) label = label.WithY(corner.Y + 14);
        context.DrawRectangle(new SolidColorBrush(Color.FromArgb(230, 31, 31, 31)), null, label, 4, 4);
        context.DrawText(text, new Point(label.X + 6, label.Y + 3));
    }

    /// <summary>The Move tool's pixel gaps: a line with an end bar at each side, and its length in a label on it, the
    /// same size at any zoom.</summary>
    private void DrawDistances(DrawingContext context)
    {
        if (DistanceLines.Count == 0) return;
        var pink = new SolidColorBrush(Color.FromRgb(0xFF, 0x2D, 0x55)); var pen = new Pen(pink, 1);
        foreach (var line in DistanceLines)
        {
            var start = ToScreen(line.Horizontal ? new SKPoint(line.From, line.Across) : new SKPoint(line.Across, line.From));
            var end = ToScreen(line.Horizontal ? new SKPoint(line.To, line.Across) : new SKPoint(line.Across, line.To));
            context.DrawLine(pen, start, end);
            foreach (var point in new[] { start, end })
                context.DrawLine(pen, line.Horizontal ? point + new Vector(0, -4) : point + new Vector(-4, 0), line.Horizontal ? point + new Vector(0, 4) : point + new Vector(4, 0));
        }
        foreach (var line in DistanceLines)
        {
            var start = ToScreen(line.Horizontal ? new SKPoint(line.From, line.Across) : new SKPoint(line.Across, line.From));
            var end = ToScreen(line.Horizontal ? new SKPoint(line.To, line.Across) : new SKPoint(line.Across, line.To));
            var text = LabelText($"{Math.Round(line.Length):0} px");
            var label = new Rect((start.X + end.X) / 2 - text.Width / 2 - 5, (start.Y + end.Y) / 2 - text.Height / 2 - 2, text.Width + 10, text.Height + 4);
            context.DrawRectangle(pink, null, label, 4, 4);
            context.DrawText(text, new Point(label.X + 5, label.Y + 2));
        }
    }

    /// <summary>
    /// The crop frame: what will be kept is left clear, what will go is dimmed, and the eight handles say
    /// where it can be dragged. The frame carries the thirds the Mac's does, so a picture can be laid out on it.
    /// </summary>
    private void DrawCrop(DrawingContext context)
    {
        if (!CropEnabled || _document is not { } document) return;
        var frame = CropBox ?? WholeCanvas();
        var pen = new Pen(Brushes.White, 1);
        var corner = ToScreen(new SKPoint(frame.Left, frame.Top));
        var right = corner.X + frame.Width * _zoom;
        var bottom = corner.Y + frame.Height * _zoom;
        // What goes is dimmed, in four bands around what stays.
        var canvas = new Rect(0, 0, Bounds.Width, Bounds.Height);
        foreach (var band in new[]
                 {
                     new Rect(canvas.X, canvas.Y, canvas.Width, Math.Max(0, corner.Y - canvas.Y)),
                     new Rect(canvas.X, bottom, canvas.Width, Math.Max(0, canvas.Bottom - bottom)),
                     new Rect(canvas.X, corner.Y, Math.Max(0, corner.X - canvas.X), Math.Max(0, bottom - corner.Y)),
                     new Rect(right, corner.Y, Math.Max(0, canvas.Right - right), Math.Max(0, bottom - corner.Y)),
                 })
        {
            if (!CropSettings.ShowArea) context.FillRectangle(Skin.ChromeBrush, band);
            else if (CropSettings.Shield)
            {
                var color = CropSettings.ShieldMatchCanvas ? ((SolidColorBrush)Skin.ChromeBrush).Color : Color.FromUInt32(CropSettings.ShieldColor);
                var opacity = CropSettings.ShieldOpacity / 100 * (CropSettings.AutoOpacity && CropDragging ? .5 : 1);
                context.FillRectangle(new SolidColorBrush(color, opacity), band);
            }
        }
        var box = new Rect(corner.X, corner.Y, frame.Width * _zoom, frame.Height * _zoom);
        context.DrawRectangle(null, pen, box);
        DrawCropGuides(context, box);
        foreach (var handle in new[]
                 {
                     TransformHandle.TopLeft, TransformHandle.Top, TransformHandle.TopRight, TransformHandle.Right,
                     TransformHandle.BottomRight, TransformHandle.Bottom, TransformHandle.BottomLeft, TransformHandle.Left,
                 })
        {
            var at = ToScreen(TransformEdits.Position(CropEdits.Box(frame), handle));
            var knobs = new Rect(at.X - 4, at.Y - 4, 8, 8);
            context.FillRectangle(Brushes.White, knobs);
            context.DrawRectangle(null, new Pen(Brushes.Black, 1), knobs);
        }
    }

    /// <summary>The transform box: its outline, its eight handles, the grip that turns it, and the lines a
    /// drag has snapped to. The box is the accent's line with white handles, as the Mac's overlay draws it.</summary>
    private void DrawTransform(DrawingContext context)
    {
        if (SnapLines is ({ } lineX, _))
        {
            var top = ToScreen(new SKPoint((float)lineX, 0));
            context.DrawLine(Skin.SnapPen, top, new Point(top.X, Bounds.Height));
        }
        if (SnapLines is (_, { } lineY))
        {
            var left = ToScreen(new SKPoint(0, (float)lineY));
            context.DrawLine(Skin.SnapPen, left, new Point(Bounds.Width, left.Y));
        }
        if (!TransformEnabled) return;
        // A distortion in progress is its own shape: the box is what it is being dragged away from.
        if (_distortCorners is { } shape)
        {
            for (var index = 0; index < shape.Length; index++)
            {
                context.DrawLine(Skin.TransformPen, ToScreen(shape[index]), ToScreen(shape[(index + 1) % shape.Length]));
                Handle(context, ToScreen(shape[index]), 7);
            }
            return;
        }
        if (TransformBox is not { } box) return;
        var corners = TransformEdits.Corners(box);
        for (var index = 0; index < corners.Length; index++)
        {
            context.DrawLine(Skin.TransformPen, ToScreen(corners[index]),
                ToScreen(corners[(index + 1) % corners.Length]));
        }
        foreach (var handle in Enum.GetValues<TransformHandle>())
        {
            var at = handle == TransformHandle.Rotate
                ? TransformEdits.RotatePosition(box, TransformEdits.RotateGrip / _zoom)
                : TransformEdits.Position(box, handle);
            var centre = ToScreen(at);
            // The grip that turns the box is round, so it is not mistaken for one that resizes it.
            Handle(context, centre, handle == TransformHandle.Rotate ? 8 : 7, round: handle == TransformHandle.Rotate);
        }
    }

    /// <summary>The nodes and handles of the vector outline being edited, as Photoshop's Path tool shows them.</summary>
    public bool SelectWholePath { get; set; }
    public HashSet<int> SelectedPathComponents { get; } = [];
    public HashSet<(int Subpath,int Node)> SelectedPathNodes { get; } = [];
    private SKPoint _wholePathOffset;
    private void DrawNodes(DrawingContext context)
    {
        if (!PathEnabled || PathNodes is not { } nodes || PathToDocument is not { } map) return;
        var accent = Skin.TransformPen;
        var handlePen = new Pen(Brushes.Black, 1) { DashStyle = new DashStyle([3.0, 3.0], 0) };
        for (var sub = 0; sub < nodes.Subpaths.Count; sub++)
        {
            var contour = nodes.Subpaths[sub].Nodes;
            for (var index = 0; index < contour.Count; index++)
            {
                var anchor = ToScreen(map(contour[index].Point));
                var isSelected = SelectWholePath ? SelectedPathComponents.Contains(sub) : SelectedPathNodes.Contains((sub,index)) || SelectedNode is ({ } chosenSub, { } chosen) && chosenSub == sub && chosen == index;
                if (isSelected)
                {
                    foreach (var handle in new[] { contour[index].In, contour[index].Out })
                    {
                        if (handle is not { } control) continue;
                        var at = ToScreen(map(control));
                        context.DrawLine(handlePen, anchor, at);
                        context.DrawEllipse(Brushes.White, new Pen(Brushes.Black, 1), at, 3, 3);
                    }
                }
                var box = new Rect(anchor.X - 3.5, anchor.Y - 3.5, 7, 7);
                context.FillRectangle(isSelected ? new SolidColorBrush(Color.Parse("#1473E6")) : Brushes.White, box);
                context.DrawRectangle(null, accent, box);
            }
        }
    }

    /// <summary>The node or handle nearest a document point, if one is within reach.</summary>
    private (int Subpath, int Node, bool Handle, bool Outgoing)? NodeGrabAt(
        Compositor.Core.Document.PathNodes nodes, Func<SKPoint, SKPoint> map, SKPoint documentPoint)
    {
        var reach = TransformEdits.Grab / _zoom + 2;
        (int Subpath, int Node, bool Handle, bool Outgoing)? best = null;
        var nearest = reach;
        // A selected node's handles are tested first, so a handle lying over an anchor is still grabbable.
        if (SelectedNode is ({ } subpath, { } index) && subpath < nodes.Subpaths.Count
            && index < nodes.Subpaths[subpath].Nodes.Count)
        {
            var node = nodes.Subpaths[subpath].Nodes[index];
            foreach (var (control, outgoing) in new[] { (node.In, false), (node.Out, true) })
            {
                if (control is not { } at) continue;
                var distance = Distance(map(at), documentPoint);
                if (distance <= nearest) { nearest = distance; best = (subpath, index, true, outgoing); }
            }
        }
        foreach (var grab in nodes.Grabs())
        {
            if (grab.Handle) continue;
            var distance = Distance(map(grab.Point), documentPoint);
            if (distance < nearest) { nearest = distance; best = (grab.Subpath, grab.Node, false, false); }
        }
        return best;
    }

    private static double Distance(SKPoint left, SKPoint right) =>
        Math.Sqrt(Math.Pow(left.X - right.X, 2) + Math.Pow(left.Y - right.Y, 2));

    /// <summary>One handle of the transform box: a white square or circle the accent outlines.</summary>
    private static void Handle(DrawingContext context, Point centre, double size, bool round = false)
    {
        var rect = new Rect(centre.X - size / 2, centre.Y - size / 2, size, size);
        if (round)
        {
            var circle = new EllipseGeometry(rect);
            context.DrawGeometry(Skin.HandleFill, Skin.HandlePen, circle);
            return;
        }
        context.FillRectangle(Skin.HandleFill, rect);
        context.DrawRectangle(null, Skin.HandlePen, rect);
    }

    /// <summary>
    /// The shape being drawn right now, before it becomes a selection. It goes down as the Mac's does — a
    /// dark line under a light one — so it reads over the picture and over the pasteboard alike.
    /// </summary>
    private void DrawDraft(DrawingContext context)
    {
        var under = new Pen(new SolidColorBrush(Color.FromArgb(0xCC, 0, 0, 0)), 2);
        var over = new Pen(Brushes.White, 1);
        if (Selection == SelectionTool.Polygon)
        {
            if (_lasso.Count > 0) DrawPolyline(context, under, over, _lasso, _lassoPointer);
            return;
        }
        if (!_selecting) return;
        if (Selection == SelectionTool.Lasso)
        {
            DrawPolyline(context, under, over, _lasso, null);
            return;
        }
        if (_selectionBox is not { } box || box.Width <= 0 || box.Height <= 0) return;
        var corner = ToScreen(new SKPoint(box.Left, box.Top));
        var width = box.Width * _zoom;
        var height = box.Height * _zoom;
        foreach (var pen in new[] { under, over })
        {
            if (Selection == SelectionTool.Ellipse)
            {
                context.DrawEllipse(null, pen, new Point(corner.X + width / 2, corner.Y + height / 2),
                    width / 2, height / 2);
                continue;
            }
            context.DrawRectangle(null, pen, new Rect(corner.X, corner.Y, width, height));
        }
    }

    private void DrawPolyline(DrawingContext context, Pen under, Pen over, List<SKPoint> points, SKPoint? to)
    {
        for (var index = 1; index < points.Count; index++)
        {
            var from = ToScreen(points[index - 1]);
            var to2 = ToScreen(points[index]);
            context.DrawLine(under, from, to2);
            context.DrawLine(over, from, to2);
        }
        if (to is { } last && points.Count > 0)
        {
            var from = ToScreen(points[^1]);
            var end = ToScreen(last);
            context.DrawLine(under, from, end);
            context.DrawLine(over, from, end);
        }
    }

    /// <summary>
    /// An outline as polylines: Skia measures the path and hands back points along it, about two screen
    /// pixels apart, so a lasso or an ellipse is drawn as closely as the screen can show it.
    /// </summary>
    private List<List<SKPoint>> Contours(SKPath path)
    {
        var step = (float)Math.Max(0.25, 2 / Math.Max(_zoom, 0.01));
        var contours = new List<List<SKPoint>>();
        using var measure = new SKPathMeasure();
        measure.SetPath(path, forceClosed: true);
        do
        {
            var length = measure.Length;
            if (length <= 0) continue;
            var points = new List<SKPoint> { measure.GetPosition(0) };
            for (var at = step; at < length && points.Count < 20_000; at += step)
            {
                points.Add(measure.GetPosition(at));
            }
            points.Add(measure.GetPosition(length));
            contours.Add(points);
        }
        while (measure.NextContour());
        return contours;
    }

    /// <summary>The whole pixels between two points, whichever way round they are.</summary>
    private static SKRectI Between(SKPoint from, SKPoint to)
    {
        var left = (int)Math.Floor(Math.Min(from.X, to.X));
        var top = (int)Math.Floor(Math.Min(from.Y, to.Y));
        var right = (int)Math.Ceiling(Math.Max(from.X, to.X));
        var bottom = (int)Math.Ceiling(Math.Max(from.Y, to.Y));
        return SKRectI.Create(left, top, right - left, bottom - top);
    }

    /// <summary>The stroke so far, drawn as a line of the brush's width while the pointer is down.</summary>
    private void DrawStroke(DrawingContext context)
    {
        if (!_painting || _stroke.Count < 2) return;
        var colour = Color.FromArgb(170, (byte)(Brush.Red * 255), (byte)(Brush.Green * 255), (byte)(Brush.Blue * 255));
        var pen = new Pen(new SolidColorBrush(colour), Math.Max(1, Brush.Diameter * _zoom), lineCap: PenLineCap.Round);
        for (var index = 1; index < _stroke.Count; index++)
        {
            var dynamics = Brush.Dynamics(_strokePressures.Count > index ? (_strokePressures[index - 1] + _strokePressures[index]) / 2 : 1);
            var strokePen = Brush.PressureSize || Brush.PressureOpacity
                ? new Pen(new SolidColorBrush(Color.FromArgb((byte)(170 * dynamics.Strength), colour.R, colour.G, colour.B)), Math.Max(1, Brush.Diameter * dynamics.Scale * _zoom), lineCap: PenLineCap.Round) : pen;
            context.DrawLine(strokePen, ToScreen(_stroke[index - 1]), ToScreen(_stroke[index]));
        }
    }

    internal Point ToScreen(SKPoint document)
    {
        var point = new Point((document.X - _origin.X) * _zoom, (document.Y - _origin.Y) * _zoom);
        return _drawingScene ? point : ViewRotation.Transform(point);
    }

    /// <summary>
    /// Where a document point is drawn in this control. The checks that drive a pointer at the canvas aim
    /// through this, so a check cannot aim at one place while the tool reads another.
    /// </summary>
    internal Point InView(SKPoint document) => ToScreen(document);

    /// <summary>The document point under a point of this control — the same mapping a pointer goes through, which
    /// is what the ruler strips use to turn a point on themselves into a guide's position.</summary>
    internal SKPoint InDocument(Point inView) => ToDocument(inView);

    internal bool PlacingFilter { get; set; }
    internal SKPoint ToDocument(Point screen)
    {
        var point = Unrotate(screen);
        return new((float)(_origin.X + point.X / _zoom), (float)(_origin.Y + point.Y / _zoom));
    }

    /// <summary>A copy of a rendered piece in the order the screen wants: blue before red, premultiplied.</summary>
    internal static WriteableBitmap ToImage(SKBitmap source)
    {
        if (source.ColorType != SKColorType.Rgba8888 || source.AlphaType == SKAlphaType.Unpremul)
        {
            using var rgba = new SKBitmap(new SKImageInfo(source.Width, source.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
            using (var canvas = new SKCanvas(rgba)) canvas.DrawBitmap(source, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest));
            return ToImage(rgba);
        }
        var target = new WriteableBitmap(new PixelSize(source.Width, source.Height), new Vector(96, 96),
            PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var locked = target.Lock())
        {
            var pixels = source.GetPixelSpan();
            unsafe
            {
                var start = (byte*)locked.Address;
                for (var y = 0; y < source.Height; y++)
                {
                    var from = pixels.Slice(y * source.RowBytes, source.Width * 4);
                    var to = new Span<byte>(start + y * locked.RowBytes, source.Width * 4);
                    for (var x = 0; x < source.Width; x++)
                    {
                        to[x * 4] = from[x * 4 + 2];
                        to[x * 4 + 1] = from[x * 4 + 1];
                        to[x * 4 + 2] = from[x * 4];
                        to[x * 4 + 3] = from[x * 4 + 3];
                    }
                }
            }
        }
        return target;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        Focus();
        TrackToolPointer(e);
        var properties = e.GetCurrentPoint(this).Properties;
        if (properties.IsRightButtonPressed) ContextPoint = ToDocument(e.GetPosition(this));
        if (SelectGuidePointer(e)) return;
        if (NavigatorPress(e) || ViewToolPress(e)) return;
        if (properties.IsMiddleButtonPressed || (PanEnabled && properties.IsLeftButtonPressed && !UprightDrawing && !EyedropperOnClick))
        {
            _dragging = e.GetPosition(this);
            _zoomDragging = properties.IsMiddleButtonPressed && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0;
            _zoomAnchor = _dragging.Value;
            Cursor = new Cursor(StandardCursorType.SizeAll);
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }
        if (properties.IsLeftButtonPressed && CustomPressed?.Invoke(ToDocument(e.GetPosition(this)), e.KeyModifiers, e.ClickCount) == true)
        {
            _customDragging = true; e.Pointer.Capture(this); e.Handled = true; return;
        }
        // A Camera Raw guide comes before everything: the panel has asked to draw lines on the picture, and
        // nothing else the canvas does should happen while the pointer is down.
        if (_document is not null && UprightDrawing && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            var at = ToDocument(e.GetPosition(this));
            _uprightDraft = (at, at);
            e.Pointer.Capture(this);
            e.Handled = true;
            InvalidateVisual();
            return;
        }
        // Sampling comes next, and before the tool: a panel that picks a colour off the picture (the eyedropper,
        // and Select ▸ Colour Range while its panel is up) takes the press whatever tool is in hand, as the
        // Mac build's canvas does.
        if (EyedropperOnClick && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _sampling = true;
            _sampleAt = e.GetPosition(this);
            // The colour the pick replaces, which the ring's lower half goes on showing while the drag does.
            _sampleOriginal = new SKColor((byte)Math.Round(Brush.Red * 255), (byte)Math.Round(Brush.Green * 255),
                (byte)Math.Round(Brush.Blue * 255));
            Sample();
            e.Pointer.Capture(this);
            e.Handled = true;
            EyedropperClicked?.Invoke(ToDocument(_sampleAt), e.KeyModifiers);
            return;
        }
        if (GuidesMovable && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
            && GuideAt(ToDocument(e.GetPosition(this))) is { } guide)
        {
            _guideDrag = guide;
            GuideDragStarted?.Invoke();
            e.Pointer.Capture(this);
            e.Handled = true;
            InvalidateVisual();
            return;
        }
        // The Move tool pressed inside a selection carries the selected pixels of the layer, as Photoshop's does, rather than the
        // whole layer; outside the selection, or with no selection, it moves the layer as before.
        if (TransformEnabled && properties.IsLeftButtonPressed && PixelsGrabbed?.Invoke(ToDocument(e.GetPosition(this))) == true)
        {
            _pixelsFrom = ToDocument(e.GetPosition(this));
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }
        if (TransformEnabled && properties.IsLeftButtonPressed)
            MoveTargetPressed?.Invoke(ToDocument(e.GetPosition(this)), e.KeyModifiers);
        if (TransformEnabled && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
            && TransformBox is { } box
            && beginTransformDrag(box, ToDocument(e.GetPosition(this)), e.KeyModifiers))
        {
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }
        if (CropEnabled && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            var point = ToDocument(e.GetPosition(this));
            var frame = CropBox ?? WholeCanvas();
            if (e.ClickCount > 1 && Inside(frame, point))
            {
                e.Handled = true;
                CropCommitted?.Invoke();
                return;
            }
            _cropStart = point;
            _cropOriginStart = _origin;
            _cropScreenStart = Unrotate(e.GetPosition(this));
            _cropOriginal = frame;
            _cropHandle = null;
            if (TransformEdits.HandleAt(CropEdits.Box(frame), point, TransformEdits.Grab / _zoom) is { } handle)
            {
                _cropHandle = handle;
                _cropDragging = CropDrag.Resize;
            }
            else if (Inside(frame, point))
            {
                _cropDragging = CropDrag.Move;
            }
            else
            {
                _cropDragging = CropDrag.Create;
            }
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }
        if (GradientEnabled && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _gradientDrag = true;
            GradientStarted?.Invoke();
            _gradientStart = ToDocument(e.GetPosition(this));
            _gradientEnd = _gradientStart;
            _gradientStartHandle = false;
            if (GradientGuide is { } gradientGuide)
            {
                if (ViewDistance(ToScreen(gradientGuide.Start), e.GetPosition(this)) < 12) { _gradientStart = gradientGuide.Start; _gradientEnd = gradientGuide.End; _gradientStartHandle = true; }
                else if (ViewDistance(ToScreen(gradientGuide.End), e.GetPosition(this)) < 12) { _gradientStart = gradientGuide.Start; _gradientEnd = gradientGuide.End; }
            }
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }
        if (ShapeEnabled && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            var point = ToDocument(e.GetPosition(this));
            _shaping = true;
            // The drag starts on a whole pixel, as the Mac build's does.
            _shapeAnchor = new SKPoint(MathF.Round(point.X), MathF.Round(point.Y));
            _shapeBox = SKRectI.Create((int)_shapeAnchor.X, (int)_shapeAnchor.Y, 1, 1);
            _shapeEnd = _shapeAnchor;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }
        if (PathEnabled && PathNodes is { } editable && PathToDocument is { } place
            && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            e.Handled = true;
            var point = ToDocument(e.GetPosition(this));
            if (SelectWholePath && DocumentToPath is { } unmap && editable.NodeCount > 0)
            {
                var at = unmap(point);
                var hit = -1;
                for (var i = editable.Subpaths.Count - 1; i >= 0; i--)
                {
                    var single = new PathNodes(); single.Subpaths.Add(editable.Subpaths[i]);
                    using var outline = SKPath.ParseSvgPathData(single.ToSvg());
                    if (outline?.Contains(at.X, at.Y) == true || Compositor.Core.Document.PathSegments.Find(single, place, point, (float)(8 / _zoom)) is not null) { hit = i; break; }
                }
                if (hit >= 0 && editable.Subpaths[hit].Nodes.Count > 0)
                {
                    if (!e.KeyModifiers.HasFlag(KeyModifiers.Shift) && !SelectedPathComponents.Contains(hit)) SelectedPathComponents.Clear();
                    if (!SelectedPathComponents.Add(hit) && e.KeyModifiers.HasFlag(KeyModifiers.Shift)) SelectedPathComponents.Remove(hit);
                    SelectedNode = (hit, 0); _nodeGrab = (hit, 0, false, false); _wholePathOffset = at - editable.Subpaths[hit].Nodes[0].Point;
                    _nodeDragging = true; NodeDragStarted?.Invoke(); e.Pointer.Capture(this);
                }
                else { SelectedPathComponents.Clear(); SelectedNode = null; }
            }
            else if (NodeGrabAt(editable, place, point) is { } grabbed)
            {
                SelectedNode = (grabbed.Subpath, grabbed.Node);
                if (!e.KeyModifiers.HasFlag(KeyModifiers.Shift) && !SelectedPathNodes.Contains((grabbed.Subpath, grabbed.Node))) SelectedPathNodes.Clear();
                if (!SelectedPathNodes.Add((grabbed.Subpath, grabbed.Node)) && e.KeyModifiers.HasFlag(KeyModifiers.Shift)) SelectedPathNodes.Remove((grabbed.Subpath, grabbed.Node));
                if (e.ClickCount > 1)
                {
                    NodeEdited?.Invoke(grabbed.Subpath, grabbed.Node, true);
                }
                else if (e.KeyModifiers.HasFlag(KeyModifiers.Alt))
                {
                    NodeEdited?.Invoke(grabbed.Subpath, grabbed.Node, false);
                }
                else
                {
                    _nodeGrab = grabbed;
                    _nodeDragging = true;
                    NodeDragStarted?.Invoke();
                    e.Pointer.Capture(this);
                }
            }
            else
            {
                SelectedNode = null;
            }
            InvalidateVisual();
            return;
        }
        if (TypeOnClick && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            e.Handled = true;
            TextClicked?.Invoke(ToDocument(e.GetPosition(this)));
            _textDrag = TextEditing; if (_textDrag) e.Pointer.Capture(this);
            return;
        }
        if (SampleSourceOnClick && e.KeyModifiers.HasFlag(KeyModifiers.Alt)
            && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            e.Handled = true;
            CloneSourceClicked?.Invoke(ToDocument(e.GetPosition(this)));
            return;
        }
        if (PaintEnabled && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _painting = true;
            _stroke.Clear(); _strokePressures.Clear();
            _stroke.Add(ToDocument(e.GetPosition(this))); _strokePressures.Add((float)PointerPressure);
            StartPaintInput(_stroke[0]);
            e.Pointer.Capture(this);
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (Selection != SelectionTool.None && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            var point = ToDocument(e.GetPosition(this));
            // Control with the pointer down inside the selection takes hold of its pixels instead of drawing a
            // new outline: Photoshop's temporary Move tool, and the Mac build's own Command-drag.
            if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && PixelsGrabbed?.Invoke(point) == true)
            {
                _pixelsFrom = point;
                e.Pointer.Capture(this);
                e.Handled = true;
                return;
            }
            if (Selection == SelectionTool.Wand)
            {
                e.Handled = true;
                WandClicked?.Invoke(point, ModeOf(e.KeyModifiers));
                return;
            }
            if (Selection == SelectionTool.Polygon)
            {
                // The mode is fixed when the first point goes down, as the Mac build fixes it.
                if (_lasso.Count == 0) _draftMode = ModeOf(e.KeyModifiers);
                var closes = e.ClickCount > 1
                    || (_lasso.Count >= 3 && Near(e.GetPosition(this), _lasso[0]));
                _lasso.Add(point);
                _lassoPointer = point;
                e.Handled = true;
                if (closes) CompleteSelection();
                else InvalidateVisual();
                return;
            }
            _selecting = true;
            _marqueeMove = null;
            _draftMode = ModeOf(e.KeyModifiers);
            _selectionAnchor = point;
            _selectionBox = ConstrainMarquee?.Invoke(point, point);
            _lasso.Clear();
            _lasso.Add(point);
            _lassoPointer = point;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }
        // A missed object is not a request to pan. Only Hand, Space and the middle button pan.
        base.OnPointerPressed(e);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        _toolPointer = null; PointerTracked?.Invoke(null); InvalidateOverlay();
        PointerLeftCanvas?.Invoke();
        base.OnPointerExited(e);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        _toolZoomStart = null;
        if (_customDragging) { _customDragging = false; CustomReleased?.Invoke(); }
        if (_painting) CancelPaintInput();
        _rotatingView = false;
        _dragging = null; _zoomDragging = false; _navigatorDragging = false;
        UpdateToolCursor();
        base.OnPointerCaptureLost(e);
    }

    /// <summary>
    /// Where the stroke is drawn to: the pointer's own place when nothing is asked for, and short of it by the
    /// smoothing in hand, so the tip trails the pointer. Each sample covers a share of what is left to it, which
    /// is what makes a high smoothing trail a long way behind without ever falling further than that behind.
    /// </summary>
    private SKPoint Smoothed(SKPoint point)
    {
        var smoothing = Brush.Painting is { SmoothingEnabled: false } ? 0 : Math.Clamp(Brush.Smoothing, 0, 1);
        if (smoothing <= 0 || _stroke.Count == 0) return point;
        var last = _stroke[^1];
        var share = 1 - smoothing * 0.9;
        if (Brush.Painting is { PulledString: true } p)
        { var radius = smoothing * 60 / (p.AdjustForZoom ? Math.Max(.01, Zoom) : 1); var distance = SKPoint.Distance(last, point); share = distance > radius ? (distance - radius) / Math.Max(.001, distance) : 0; }
        else if (Brush.Painting is { AdjustForZoom: true }) share = Math.Clamp(share * Math.Sqrt(Math.Max(.01, Zoom)), .01, 1);
        return new SKPoint((float)(last.X + (point.X - last.X) * share),
            (float)(last.Y + (point.Y - last.Y) * share));
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        TrackToolPointer(e);
        var now = e.GetPosition(this);
        if (_customDragging) { CustomMoved?.Invoke(ToDocument(now), e.KeyModifiers); e.Handled = true; return; }
        CustomHover?.Invoke(ToDocument(now), e.KeyModifiers);
        // Every move is reported, whatever the drag in hand is, so a readout that follows the pointer does not
        // stop while a stroke is being painted.
        if (ViewToolMove(e)) return;
        PointerMovedAt?.Invoke(ToDocument(now));
        if (!_transformDragging) HoverMoved?.Invoke(ToDocument(now), e.KeyModifiers);
        if (_textDrag) { TextDragged?.Invoke(ToDocument(now)); e.Handled = true; return; }
        // Dragging a vector outline's node or handle: where it has been put, in the outline's own pixels.
        if (_nodeDragging && _nodeGrab is { } grab && DocumentToPath is { } toOutline)
        {
            NodeMoved?.Invoke(grab.Subpath, grab.Node, grab.Handle, grab.Outgoing, toOutline(ToDocument(now)) - (SelectWholePath ? _wholePathOffset : default));
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        // Carrying a selection's pixels: how far they have come is all the window needs to know.
        if (_pixelsFrom is { } cut)
        {
            var at = ToDocument(now);
            PixelsMoved?.Invoke((int)Math.Round(at.X - cut.X), (int)Math.Round(at.Y - cut.Y));
            e.Handled = true;
            return;
        }
        // Sampling with the eyedropper is its own drag: the ring follows the pointer and names what is under it.
        if (_sampling)
        {
            _sampleAt = now;
            Sample();
            e.Handled = true;
            return;
        }
        if (_uprightDraft is { } drawn)
        {
            _uprightDraft = (drawn.Start, ToDocument(now));
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (_distortCorners is { } corners)
        {
            corners[_distortHandle] = ToDocument(now);
            DistortChanged?.Invoke(corners);
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (_guideDrag is { } moved && _document is { } document
            && document.Guides.FirstOrDefault(entry => entry.ID == moved) is { } guide)
        {
            var point = ToDocument(now);
            GuideMoved?.Invoke(moved, guide.Axis == Format.GuideAxis.Vertical ? point.X : point.Y);
            e.Handled = true;
            return;
        }
        if (_painting)
        {
            _brushTarget = ConstrainPaintPoint(ToDocument(now), e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            var point = Smoothed(_brushTarget);
            // Samples arrive thick and fast; only a real move is worth another dab.
            if (_stroke.Count == 0 || Math.Abs(point.X - _stroke[^1].X) + Math.Abs(point.Y - _stroke[^1].Y) >= 0.5f)
            {
                AddPaintPoint(point);
                InvalidateOverlay();
            }
            base.OnPointerMoved(e);
            return;
        }
        if (_gradientDrag)
        {
            if (_gradientStartHandle) _gradientStart = ToDocument(now); else _gradientEnd = ToDocument(now);
            GradientChanged?.Invoke(_gradientStart, _gradientEnd);
            InvalidateVisual();
            base.OnPointerMoved(e);
            return;
        }
        if (_shaping)
        {
            var point = ToDocument(now);
            var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            var option = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            _shapeEnd = ShapeKind == Format.ShapeKind.Line && shift
                ? ShapeEdits.LineEnd(_shapeAnchor, point)
                : point;
            _shapeBox = ShapeEdits.Box(_shapeAnchor, _shapeEnd,
                square: shift && ShapeKind != Format.ShapeKind.Line, fromCentre: option);
            MarqueeMoved?.Invoke();
            InvalidateVisual();
            base.OnPointerMoved(e);
            return;
        }
        if (_cropDragging is not CropDrag.None)
        {
            var point = ToDocument(now);
            if (_cropDragging == CropDrag.Move && !CropSettings.Classic)
            {
                // Move the image beneath the fixed crop frame; classic mode moves the frame itself.
                var delta = Unrotate(now) - _cropScreenStart;
                var dx = (float)(delta.X / _zoom); var dy = (float)(delta.Y / _zoom);
                _origin = new SKPoint(_cropOriginStart.X - dx, _cropOriginStart.Y - dy);
                point = new SKPoint(_cropStart.X - dx, _cropStart.Y - dy);
            }
            var ratio = CropRatio;
            var symmetric = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            var frame = _cropDragging switch
            {
                CropDrag.Create => CropEdits.Create(_cropStart, point, ratio, symmetric),
                CropDrag.Move => CropEdits.Move(_cropOriginal, _cropStart, point),
                _ => _cropHandle is { } grabbed
                    ? CropEdits.Resize(_cropOriginal, grabbed, _cropStart, point, ratio, symmetric)
                    : _cropOriginal,
            };
            CropChanged?.Invoke(frame, point);
            if (_cropDragging == CropDrag.Move && !CropSettings.Classic) Moved();
            base.OnPointerMoved(e);
            return;
        }
        if (_dragOriginal.IsValid && TransformBox is not null && _transformDragging)
        {
            var point = ToDocument(now);
            var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            var option = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            var draft = _handle switch
            {
                TransformHandle.Rotate => TransformEdits.Rotate(_dragOriginal, _dragStart, point, steps: shift),
                null => TransformEdits.Move(_dragOriginal, point.X - _dragStart.X, point.Y - _dragStart.Y, axisLock: shift),
                var handle => TransformEdits.Resize(_dragOriginal, handle.Value, _dragStart, point,
                    lockRatio: TransformLockRatio != shift, fromCentre: option),
            };
            TransformChanged?.Invoke(draft);
            base.OnPointerMoved(e);
            return;
        }
        if (_selecting)
        {
            var point = ToDocument(now);
            if (Selection == SelectionTool.Lasso && Moved(point)) _lasso.Add(point);
            if (Selection is SelectionTool.Rectangle or SelectionTool.Ellipse && _marqueeSpace)
            {
                // Space held: the box keeps its size and follows the pointer, its corners on whole pixels.
                var previous = _lassoPointer ?? point;
                _marqueeMove ??= (previous, _selectionAnchor, new SKPoint(previous.X - _selectionAnchor.X, previous.Y - _selectionAnchor.Y));
                var (from, anchor, size) = _marqueeMove.Value;
                _selectionAnchor = new SKPoint(MathF.Round(anchor.X + point.X - from.X), MathF.Round(anchor.Y + point.Y - from.Y));
                var far = _selectionAnchor + size;
                _selectionBox = ConstrainMarquee?.Invoke(_selectionAnchor, far) ?? Between(_selectionAnchor, far);
            }
            else if (Selection is SelectionTool.Rectangle or SelectionTool.Ellipse)
            {
                _selectionBox = ConstrainMarquee?.Invoke(_selectionAnchor, point) ?? Between(_selectionAnchor, point);
            }
            if (Selection is SelectionTool.Rectangle or SelectionTool.Ellipse) MarqueeMoved?.Invoke();
            _lassoPointer = point;
            InvalidateVisual();
            base.OnPointerMoved(e);
            return;
        }
        if (Selection == SelectionTool.Polygon && _lasso.Count > 0)
        {
            _lassoPointer = ToDocument(now);
            InvalidateVisual();
            base.OnPointerMoved(e);
            return;
        }
        if (_navigatorDragging) { NavigateTo(now); e.Handled = true; return; }
        if (_dragging is { } last)
        {
            if (_zoomDragging) { var delta = last.Y - now.Y; if (Math.Abs(delta) > .01) _dragZoomOut = delta < 0; ZoomAt(Math.Pow(2, delta / 100), _zoomAnchor); SetIllustratedCursor(); }
            else
            {
                var delta = Unrotate(now) - Unrotate(last);
                _origin = new SKPoint((float)(_origin.X - delta.X / _zoom), (float)(_origin.Y - delta.Y / _zoom));
            }
            _dragging = now;
            Moved();
        }
        base.OnPointerMoved(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (ViewToolRelease(e)) return;
        if (_textDrag) { _textDrag = false; e.Pointer.Capture(null); e.Handled = true; return; }
        if (_customDragging) { _customDragging = false; CustomReleased?.Invoke(); e.Pointer.Capture(null); e.Handled = true; return; }
        if (_nodeDragging)
        {
            _nodeDragging = false;
            _nodeGrab = null;
            e.Pointer.Capture(null);
            InvalidateVisual();
            NodeDragFinished?.Invoke();
            return;
        }
        if (_pixelsFrom is not null)
        {
            _pixelsFrom = null;
            e.Pointer.Capture(null);
            PixelsDropped?.Invoke();
            e.Handled = true;
            return;
        }
        if (_sampling)
        {
            _sampling = false;
            _sampleRing = null;
            e.Pointer.Capture(null);
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (_uprightDraft is { } drawn)
        {
            _uprightDraft = null;
            e.Pointer.Capture(null);
            InvalidateVisual();
            UprightDrawn?.Invoke(drawn.Start, drawn.End);
            e.Handled = true;
            return;
        }
        if (_distortCorners is { } shape)
        {
            _distortCorners = null;
            e.Pointer.Capture(null);
            InvalidateVisual();
            DistortFinished?.Invoke(shape);
            e.Handled = true;
            return;
        }
        if (_guideDrag is not null)
        {
            _guideDrag = null;
            e.Pointer.Capture(null);
            GuideDragFinished?.Invoke();
            e.Handled = true;
            return;
        }
        if (_painting)
        {
            if (_axisAnchor is not null || e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                _brushTarget = ConstrainPaintPoint(ToDocument(e.GetPosition(this)), true);
                if (SKPoint.DistanceSquared(_stroke[^1], _brushTarget) > .0625f) AddPaintPoint(_brushTarget);
            }
            EndPaintInput();
            _painting = false;
            var stroke = _stroke.ToList();
            _stroke.Clear();
            InvalidateVisual();
            CompletedStrokePressures = _strokePressures.ToArray(); _strokePressures.Clear();
            try { if (stroke.Count > 0) StrokeFinished?.Invoke(stroke); }
            finally { CompletedStrokePressures = null; CompletedPenSamples = null; }
            e.Pointer.Capture(null);
            return;
        }
        if (_gradientDrag)
        {
            _gradientDrag = false;
            e.Pointer.Capture(null);
            InvalidateVisual();
            GradientFinished?.Invoke(_gradientStart, _gradientEnd);
            return;
        }
        if (_shaping)
        {
            _shaping = false;
            e.Pointer.Capture(null);
            InvalidateVisual();
            ShapeFinished?.Invoke(_shapeAnchor, _shapeBox, _shapeEnd);
            return;
        }
        if (_cropDragging is not CropDrag.None)
        {
            _cropDragging = CropDrag.None;
            e.Pointer.Capture(null);
            InvalidateVisual();
            return;
        }
        if (_transformDragging)
        {
            _transformDragging = false;
            _handle = null;
            SnapLines = (null, null);
            e.Pointer.Capture(null);
            InvalidateVisual();
            TransformFinished?.Invoke();
            return;
        }
        if (_selecting)
        {
            _selecting = false;
            e.Pointer.Capture(null);
            var mode = _draftMode;
            if (Selection == SelectionTool.Lasso)
            {
                var points = _lasso.ToList();
                ClearDraft();
                InvalidateVisual();
                LassoFinished?.Invoke(points, mode);
                return;
            }
            if (_selectionBox is { } box)
            {
                ClearDraft();
                InvalidateVisual();
                MarqueeFinished?.Invoke(box, mode);
                return;
            }
            ClearDraft();
            InvalidateVisual();
            return;
        }
        _rotatingView = false;
        _dragging = null; _zoomDragging = false; _navigatorDragging = false;
        UpdateToolCursor();
        e.Pointer.Capture(null);
        base.OnPointerReleased(e);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (EditorPreferences.Current.WheelZoom || e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            var at = EditorPreferences.Current.ZoomAtPointer || EditorPreferences.Current.ZoomToCenter ? e.GetPosition(this) : new Point(Bounds.Width / 2, Bounds.Height / 2);
            ZoomAt(Math.Pow(1.15, Math.Clamp(e.Delta.Y, -20, 20)), at); CenterOn(at);
        }
        else { _origin = new SKPoint(_origin.X - (float)(e.Delta.X * 40 / Zoom), _origin.Y - (float)(e.Delta.Y * 40 / Zoom)); Moved(); }
        e.Handled = true;
        base.OnPointerWheelChanged(e);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        InvalidateVisual();
    }
}
