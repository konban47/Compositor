using Compositor.Core.Format;
using Compositor.Core.Model;
using SkiaSharp;
using LayerTransform = Compositor.Core.Model.LayerTransform;

namespace Compositor.Core.Document;

/// <summary>
/// Drawing a shape as a layer's pixels, and drawing it again when it is scaled — a shape layer is an
/// ordinary raster that still knows the shape it is, so a rounded corner keeps its radius at a new size
/// instead of stretching.
/// </summary>
public static class ShapeEdits
{
    /// <summary>The box a drag makes. Shift squares it; Alt grows it out from where the drag began.</summary>
    public static SKRectI Box(SKPoint anchor, SKPoint point, bool square, bool fromCentre)
    {
        var dx = Math.Round(point.X) - anchor.X;
        var dy = Math.Round(point.Y) - anchor.Y;
        if (square)
        {
            var side = Math.Max(Math.Abs(dx), Math.Abs(dy));
            dx = dx < 0 ? -side : side;
            dy = dy < 0 ? -side : side;
        }
        return fromCentre
            ? SKRectI.Create((int)(anchor.X - Math.Abs(dx)), (int)(anchor.Y - Math.Abs(dy)),
                Math.Max(1, (int)(Math.Abs(dx) * 2)), Math.Max(1, (int)(Math.Abs(dy) * 2)))
            : SKRectI.Create((int)Math.Min(anchor.X, anchor.X + dx), (int)Math.Min(anchor.Y, anchor.Y + dy),
                Math.Max(1, (int)Math.Abs(dx)), Math.Max(1, (int)Math.Abs(dy)));
    }

    /// <summary>
    /// Where a line drag ends: Shift puts it on an eighth of a turn — flat, upright or at forty-five degrees —
    /// rather than squaring the box, as the Mac build does for a line.
    /// </summary>
    public static SKPoint LineEnd(SKPoint anchor, SKPoint point)
    {
        var dx = point.X - anchor.X;
        var dy = point.Y - anchor.Y;
        var eighth = Math.PI / 4;
        var angle = Math.Round(Math.Atan2(dy, dx) / eighth) * eighth;
        var length = Math.Sqrt((double)dx * dx + (double)dy * dy);
        return new SKPoint((float)(anchor.X + Math.Cos(angle) * length), (float)(anchor.Y + Math.Sin(angle) * length));
    }

    /// <summary>Whether a box is more pixels than one shape layer may hold.</summary>
    public static bool TooLarge(int width, int height) =>
        width < 1 || height < 1 || width > DocumentLimits.MaxSide || height > DocumentLimits.MaxSide
        || (long)width * height > DocumentLimits.MaxSurfacePixels;

    /// <summary>
    /// The pixels a shape draws: a rectangle with its corners rounded by at most half its shorter side (so a
    /// large radius makes a pill), an ellipse, or a line stroked between the two ends the style holds as
    /// fractions of the box.
    /// </summary>
    public static SKBitmap? Image(LayerShapeStyle style, int width, int height)
    {
        if (TooLarge(width, height)) return null;
        var colour = new SKColor(
            (byte)Math.Clamp(Math.Round(style.Red * 255), 0, 255),
            (byte)Math.Clamp(Math.Round(style.Green * 255), 0, 255),
            (byte)Math.Clamp(Math.Round(style.Blue * 255), 0, 255));
        var image = Bitmaps.Allocate(Bitmaps.ColorInfo(width, height));
        image.Erase(SKColors.Transparent);
        using var canvas = new SKCanvas(image);
        var bounds = SKRect.Create(0, 0, width, height);
        if (style.HasPaintOptions)
        {
            using var builder = new SKPathBuilder();
            if (style.Kind == ShapeKind.Path && style.Path is { } svg && SKPath.ParseSvgPathData(svg) is { } path) { using (path) { path.Transform(SKMatrix.CreateScale(width, height)); builder.AddPath(path); } }
            else if (style.Kind == ShapeKind.Ellipse) builder.AddOval(bounds);
            else if (style.Kind == ShapeKind.Line) { var a = End(style.Start, width, height, 0, 0); var b = End(style.End, width, height, width, height); builder.MoveTo(a); builder.LineTo(b); }
            else { using var rectangle = SmoothCorners.Rectangle(bounds, style.CornerRadius, style.Smoothing == true); builder.AddPath(rectangle); }
            using var outline = builder.Detach();
            if (style.FillEnabled != false && style.Kind != ShapeKind.Line) { using var fill = new SKPaint { Color = colour, IsAntialias = true }; canvas.DrawPath(outline, fill); }
            var thickness = (float)(style.StrokeWidth ?? style.LineWidth ?? 0);
            if (thickness > 0)
            {
                using var stroke = new SKPaint { Color = new SKColor(style.StrokeColor ?? 0xff000000), Style = SKPaintStyle.Stroke, StrokeWidth = thickness, IsAntialias = true, StrokeJoin = SKStrokeJoin.Round, StrokeCap = style.StrokePattern == "Dotted" ? SKStrokeCap.Round : SKStrokeCap.Butt };
                using var dash = style.StrokePattern switch { "Dotted" => SKPathEffect.CreateDash([thickness, thickness * 2], 0), "Dashed" => SKPathEffect.CreateDash([thickness * 4, thickness * 2], 0), "Long Dash" => SKPathEffect.CreateDash([thickness * 8, thickness * 3], 0), _ => null };
                // Primitive shapes fill their entire asset. Keep their stroke inside that box;
                // editable paths instead carry explicit padding around their centreline.
                if (style.Kind is ShapeKind.Rectangle or ShapeKind.Ellipse) { canvas.ClipPath(outline, SKClipOperation.Intersect, true); stroke.StrokeWidth = thickness * 2; }
                stroke.PathEffect = dash; canvas.DrawPath(outline, stroke);
            }
            return image;
        }
        switch (style.Kind)
        {
            case ShapeKind.Line:
            {
                // The ends sit where they were dragged; a line with none stored ran corner to corner, inset by
                // half its thickness so the stroke stays inside the layer.
                var thickness = Math.Max(1, (float)(style.LineWidth ?? 1));
                var inset = SKRect.Create(
                    Math.Min(thickness, width) / 2, Math.Min(thickness, height) / 2,
                    Math.Max(0, width - Math.Min(thickness, width)), Math.Max(0, height - Math.Min(thickness, height)));
                var from = End(style.Start, width, height, inset.Left, inset.Top);
                var to = End(style.End, width, height, inset.Right, inset.Bottom);
                using var stroke = new SKPaint
                {
                    Color = colour,
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = thickness,
                    StrokeCap = SKStrokeCap.Round,
                };
                ShapeLineStroke.Draw(canvas, from, to, stroke, style);
                break;
            }
            case ShapeKind.Ellipse:
            {
                using var fill = new SKPaint { Color = colour, IsAntialias = true, Style = SKPaintStyle.Fill };
                canvas.DrawOval(bounds, fill);
                break;
            }
            case ShapeKind.Path:
            {
                if (style.Path is { } data && SKPath.ParseSvgPathData(data) is { } outline)
                {
                    using (outline)
                    {
                        outline.Transform(SKMatrix.CreateScale(width, height));
                        using var fill = new SKPaint { Color = colour, IsAntialias = true, Style = style.LineWidth is > 0 ? SKPaintStyle.Stroke : SKPaintStyle.Fill, StrokeWidth = (float)(style.LineWidth ?? 1), StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
                        canvas.DrawPath(outline, fill);
                    }
                }
                break;
            }
            default:
            {
                var radius = Math.Min(Math.Max(0, style.CornerRadius), Math.Min(bounds.Width, bounds.Height) / 2);
                using var fill = new SKPaint { Color = colour, IsAntialias = true, Style = SKPaintStyle.Fill };
                using var rectangle = SmoothCorners.Rectangle(bounds, radius, style.Smoothing == true);
                canvas.DrawPath(rectangle, fill);
                break;
            }
        }
        return image;
    }

    public static bool SetPath(CanvasDocument document, Guid id, string svg, LayerShapeStyle? appearance = null)
    {
        var layer = document.Layers.FirstOrDefault(item => item.ID == id);
        if (layer?.LiveShape is not { } current || !LayerProtection.CanPaint(document, id) || !LayerProtection.CanMove(document, id)) return false;
        if (appearance is not null) { if (!appearance.IsValid) return false; current = appearance; }
        using var path = SKPath.ParseSvgPathData(svg);
        if (path is null || path.IsEmpty) return false;
        var old = layer.Transform;
        var bounds = path.TightBounds;
        if ((current.StrokeWidth ?? current.LineWidth) is > 0 and var strokeWidth)
            bounds.Inflate((float)(strokeWidth / (2 * old.Width)), (float)(strokeWidth / (2 * old.Height)));
        if (bounds.Width <= 0 || bounds.Height <= 0) return false;
        var style = System.Text.Json.JsonSerializer.Deserialize<LayerShapeStyle>(System.Text.Json.JsonSerializer.Serialize(current))!;
        path.Transform(new SKMatrix(1 / bounds.Width, 0, -bounds.Left / bounds.Width, 0, 1 / bounds.Height, -bounds.Top / bounds.Height, 0, 0, 1));
        style.Kind = ShapeKind.Path; style.Path = path.ToSvgPathData();
        var matrix = BrushEdits.PixelToDocument(old, 1, 1);
        var center = matrix.MapPoint(bounds.MidX, bounds.MidY);
        var width = old.Width * bounds.Width; var height = old.Height * bounds.Height;
        if (!double.IsFinite(width + height) || TooLarge((int)Math.Ceiling(width), (int)Math.Ceiling(height))) return false;
        var placement = old with { X = center.X - width / 2, Y = center.Y - height / 2, Width = width, Height = height };
        if (!placement.IsValid || Image(style, (int)Math.Ceiling(width), (int)Math.Ceiling(height)) is not { } pixels) return false;
        if (layer.Mask is { Placement: null } mask) mask.Placement = layer.MaskTransform;
        layer.Transform = placement; layer.Asset = ImportedImage.Create(pixels, layer.Name); layer.Shape = new LayerShape(style, pixels);
        return true;
    }

    private static SKPoint End(JsonPoint? stored, int width, int height, float fallbackX, float fallbackY) =>
        stored is { } point
            ? new SKPoint((float)(point.X * width), (float)(point.Y * height))
            : new SKPoint(fallbackX, fallbackY);

    /// <summary>
    /// A new shape layer above the selected one, inside the folder that one is in. The pixels and the style
    /// share one bitmap, which is what makes the layer still a live shape.
    /// </summary>
    public static Guid? Add(CanvasDocument document, LayerShapeStyle style, SKRectI box, Guid? activeID)
    {
        if (document.Layers.Count >= LayerPlacement.MaxLayers) return null;
        if (Image(style, box.Width, box.Height) is not { } image) return null;
        var name = NextName(document, style.Kind);
        var active = activeID is { } id ? document.Layers.FirstOrDefault(layer => layer.ID == id) : null;
        var layer = new ImageLayer(Guid.NewGuid(), ImportedImage.Create(image, name),
            new LayerTransform(box.Left, box.Top, box.Width, box.Height), name)
        {
            ParentID = active is { IsGroup: true } ? active.ID : active?.ParentID,
            Shape = new LayerShape(style, image),
        };
        layer.MaskSourceID = LayerPlacement.InheritedClip(document, active);
        document.Layers.Insert(Above(document, active), layer);
        return layer.ID;
    }

    /// <summary>
    /// A live shape's pixels drawn again at the size its layer now is, so a rounded corner keeps its radius
    /// and a line keeps its ends. Null when the layer is not a live shape or the size is unchanged.
    /// </summary>
    public static (ImportedImage Asset, LayerShape Shape)? Scaled(ImageLayer layer, int width, int height)
    {
        if (layer.LiveShape is not { } style || layer.Asset is not { } asset) return null;
        if (width == asset.Width && height == asset.Height) return null;
        if (Image(style, width, height) is not { } image) return null;
        return (ImportedImage.Create(image, asset.Name), new LayerShape(style, image));
    }

    /// <summary>"Rectangle 1", "Ellipse 2", … — the first number the document is not using.</summary>
    public static string NextName(CanvasDocument document, ShapeKind kind)
    {
        var taken = document.Layers.Select(layer => layer.Name).ToHashSet();
        var prefix = kind.ToString();
        var number = 1;
        while (taken.Contains($"{prefix} {number}")) number++;
        return $"{prefix} {number}";
    }

    /// <summary>Where a new shape goes: just above the selected layer, and inside a folder above its contents.</summary>
    private static int Above(CanvasDocument document, ImageLayer? active)
    {
        if (active is null) return document.Layers.Count;
        var insertion = document.Layers.IndexOf(active) + 1;
        if (!active.IsGroup) return insertion;
        var inside = document.Descendants(active.ID);
        for (var index = document.Layers.Count - 1; index >= 0; index--)
        {
            if (!inside.Contains(document.Layers[index].ID)) continue;
            return Math.Max(insertion, index + 1);
        }
        return insertion;
    }
}
