using Compositor.Core.Format;
using Compositor.Core.Model;

namespace Compositor.Core.Document;

/// <summary>
/// Edits that change where layers sit and which way they face. Each one changes the document in place; the
/// caller brackets it with the history's begin and end so it becomes one undo step.
/// </summary>
public static class LayerEdits
{
    /// <summary>
    /// The modes in the groups the Mac build lists them in — normal, then the darkening, lightening, contrast,
    /// comparative and component modes — with a rule drawn between the groups wherever they are offered. It
    /// holds every mode the format defines, once each, in Photoshop's order (the three version 34 added sit in their groups).
    /// </summary>
    public static readonly LayerBlendMode[][] BlendGroups =
    [
        [LayerBlendMode.Normal, LayerBlendMode.Dissolve],
        [LayerBlendMode.Darken, LayerBlendMode.Multiply, LayerBlendMode.ColorBurn, LayerBlendMode.LinearBurn, LayerBlendMode.DarkerColor],
        [LayerBlendMode.Lighten, LayerBlendMode.Screen, LayerBlendMode.ColorDodge, LayerBlendMode.LinearDodgeAdd, LayerBlendMode.LighterColor],
        [
            LayerBlendMode.Overlay, LayerBlendMode.SoftLight, LayerBlendMode.HardLight, LayerBlendMode.VividLight,
            LayerBlendMode.LinearLight, LayerBlendMode.PinLight, LayerBlendMode.HardMix,
        ],
        [LayerBlendMode.Difference, LayerBlendMode.Exclusion, LayerBlendMode.Subtract, LayerBlendMode.Divide],
        [LayerBlendMode.Hue, LayerBlendMode.Saturation, LayerBlendMode.Color, LayerBlendMode.Luminosity],
    ];

    /// <summary>
    /// Flips the named layers about a line through the middle of the box around them — so a single layer
    /// turns about its own middle. A folder named here brings its contents with it. Masks follow the link: a
    /// linked mask flips with its layer, an unlinked one stays where it is.
    /// </summary>
    public static bool Flip(CanvasDocument document, IReadOnlyCollection<Guid> ids, bool horizontally)
    {
        if (ids.Count == 0) return false;
        var members = Members(document, ids);
        if (members.Count == 0) return false;
        // The box is the union of the transform rectangles. A rotated layer's own corners are not used, so a
        // group of rotated layers can flip about a slightly different line than the Mac build's box.
        var minX = members.Min(layer => layer.Transform.X);
        var minY = members.Min(layer => layer.Transform.Y);
        var maxX = members.Max(layer => layer.Transform.X + layer.Transform.Width);
        var maxY = members.Max(layer => layer.Transform.Y + layer.Transform.Height);
        var axis = horizontally ? (minX + maxX) / 2 : (minY + maxY) / 2;
        foreach (var layer in members)
        {
            var flipped = layer.Transform.Mirrored(horizontally, axis);
            TransformEdits.SetPlacement(layer, flipped);
        }
        return true;
    }

    /// <summary>
    /// Flips the whole canvas: every layer, every placed mask and every guide, mirrored across the canvas's
    /// middle.
    /// </summary>
    public static void FlipCanvas(CanvasDocument document, bool horizontally)
    {
        DocumentMarks.Transform(document, horizontally ? new SkiaSharp.SKMatrix(-1, 0, document.Width, 0, 1, 0, 0, 0, 1) : new SkiaSharp.SKMatrix(1, 0, 0, 0, -1, document.Height, 0, 0, 1)); PenPaths.Transform(document, horizontally ? new SkiaSharp.SKMatrix(-1, 0, document.Width, 0, 1, 0, 0, 0, 1) : new SkiaSharp.SKMatrix(1, 0, 0, 0, -1, document.Height, 0, 0, 1));
        ChannelEdits.Transform(document, document.Width, document.Height, horizontally
            ? new SkiaSharp.SKMatrix(-1, 0, document.Width, 0, 1, 0, 0, 0, 1)
            : new SkiaSharp.SKMatrix(1, 0, 0, 0, -1, document.Height, 0, 0, 1));
        var axis = horizontally ? document.Width / 2.0 : document.Height / 2.0;
        foreach (var layer in document.Layers)
        {
            layer.Transform = layer.Transform.Mirrored(horizontally, axis);
            if (layer.Mask?.Placement is { } placement) layer.Mask.Placement = placement.Mirrored(horizontally, axis);
        }
        foreach (var guide in document.Guides)
        {
            // A vertical guide sits at an X, so it is the one a horizontal flip moves.
            if (guide.Axis == GuideAxis.Vertical == horizontally) guide.Position = 2 * axis - guide.Position;
        }
    }

    /// <summary>Moves one layer by whole document pixels. A linked mask follows it.</summary>
    public static bool Move(CanvasDocument document, Guid layerID, double dx, double dy)
    {
        if (Find(document, layerID) is not { } layer || !LayerProtection.CanMove(document, layerID)) return false;
        TransformEdits.SetPlacement(layer, layer.Transform with { X = layer.Transform.X + dx, Y = layer.Transform.Y + dy });
        return true;
    }


    /// <summary>Renames a layer. A name that is empty or only spaces is refused, as the Mac build refuses it.</summary>
    public static bool Rename(CanvasDocument document, Guid layerID, string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0 || Find(document, layerID) is not { } layer || layer.Name == trimmed) return false;
        layer.Name = trimmed;
        return true;
    }

    public static bool EyeVisible(CanvasDocument document, ImageLayer layer) => layer.IsVisible &&
        (layer.MaskSourceID is not { } id || Find(document, id)?.IsVisible != false);

    public static bool ToggleEye(CanvasDocument document, ImageLayer layer)
    {
        if (layer.MaskSourceID is { } id && Find(document, id) is { IsVisible: false } hidden)
        {
            hidden.IsVisible = true;
            foreach (var member in document.Layers.Where(l => l.MaskSourceID == id)) member.IsVisible = true;
            return true;
        }
        return SetVisible(document, layer.ID, !layer.IsVisible);
    }

    /// <summary>Shows or hides a layer. Hiding a folder hides everything inside it.</summary>
    public static bool SetVisible(CanvasDocument document, Guid layerID, bool visible)
    {
        if (Find(document, layerID) is not { } layer || layer.IsVisible == visible) return false;
        layer.IsVisible = visible;
        return true;
    }

    /// <summary>How much of the layer shows through: 0 is nothing of it, 1 is all of it.</summary>
    public static bool SetOpacity(CanvasDocument document, Guid layerID, double opacity)
    {
        if (Find(document, layerID) is not { } layer) return false;
        if (!double.IsFinite(opacity) || opacity is < 0 or > 1 || layer.Opacity == opacity) return false;
        layer.Opacity = opacity;
        return true;
    }

    /// <summary>How the layer is combined with what is under it, one of the modes the compositor knows.</summary>
    public static bool SetBlendMode(CanvasDocument document, Guid layerID, Format.LayerBlendMode mode)
    {
        if (Find(document, layerID) is not { } layer) return false;
        if (!Enum.IsDefined(mode) || layer.BlendMode == mode) return false;
        layer.BlendMode = mode;
        return true;
    }

    /// <summary>
    /// What the layer draws around itself, whole. Null takes every effect away. False when the layer is not
    /// there, when the effects are not ones the rasterizer may draw, or when they are what the layer already
    /// has — so an unchanged panel does not leave a step in the history.
    /// </summary>
    public static bool SetEffects(CanvasDocument document, Guid layerID, Format.LayerEffects? effects)
    {
        if (Find(document, layerID) is not { } layer) return false;
        if (effects is not null && !effects.IsValid) return false;
        var next = effects is { IsEmpty: true } ? null : effects;
        if (SameEffects(layer.Effects, next)) return false;
        layer.Effects = next;
        return true;
    }

    /// <summary>
    /// One of the layer's effects replaced, leaving the others alone, or taken away when it is null. What the
    /// window's Effects menu uses, so changing the stroke does not disturb the glow.
    /// </summary>
    public static bool SetEffect(CanvasDocument document, Guid layerID, Format.EffectKind kind, Format.LayerEffects? effect)
    {
        if (Find(document, layerID) is not { } layer) return false;
        var from = layer.Effects;
        var next = new Format.LayerEffects
        {
            Items = from?.Items?.Select(e => e.Copy()).ToList(), Enabled = from?.Enabled ?? true, GlobalLightAngle = from?.GlobalLightAngle ?? 120,
            Stroke = kind == Format.EffectKind.Stroke ? effect?.Stroke : from?.Stroke,
            Shadow = kind == Format.EffectKind.DropShadow ? effect?.Shadow : from?.Shadow,
            ColorOverlay = kind == Format.EffectKind.ColorOverlay ? effect?.ColorOverlay : from?.ColorOverlay,
            InnerShadow = kind == Format.EffectKind.InnerShadow ? effect?.InnerShadow : from?.InnerShadow,
            OuterGlow = kind == Format.EffectKind.OuterGlow ? effect?.OuterGlow : from?.OuterGlow,
            InnerGlow = kind == Format.EffectKind.InnerGlow ? effect?.InnerGlow : from?.InnerGlow,
        };
        return SetEffects(document, layerID, next.IsEmpty ? null : next);
    }

    /// <summary>
    /// Whether two sets of effects say the same thing. These are the very records the manifest writes, so
    /// their written form is their value: it is compared rather than each of the thirty-odd fields by hand.
    /// </summary>
    private static bool SameEffects(Format.LayerEffects? left, Format.LayerEffects? right)
    {
        if (left is null || right is null) return left is null && right is null;
        return System.Text.Json.JsonSerializer.Serialize(left, Format.ManifestJson.Options)
            == System.Text.Json.JsonSerializer.Serialize(right, Format.ManifestJson.Options);
    }

    /// <summary>
    /// Moves a layer one place through the layers it shares a folder with: up is towards the top of the
    /// stack, which is the end of the array. Only the two records swap, so a folder still holds what is
    /// inside it.
    /// </summary>
    public static bool MoveBy(CanvasDocument document, Guid layerID, int offset)
    {
        if (offset == 0 || Find(document, layerID) is not { } layer) return false;
        var siblings = document.Layers.Where(candidate => candidate.ParentID == layer.ParentID).ToList();
        var place = siblings.IndexOf(layer);
        if (place < 0 || place + offset < 0 || place + offset >= siblings.Count) return false;
        var one = document.Layers.IndexOf(layer);
        var other = document.Layers.IndexOf(siblings[place + offset]);
        (document.Layers[one], document.Layers[other]) = (document.Layers[other], document.Layers[one]);
        return true;
    }

    /// <summary>Places a dragged row beside another row, carrying a folder's descendants without cycles.</summary>
    public static bool MoveRelative(CanvasDocument document, Guid layerID, Guid targetID, bool above)
    {
        if (!LayerProtection.CanMove(document, layerID)) return false;
        if (layerID == targetID || Find(document, layerID) is not { } layer
            || Find(document, targetID) is not { } target || document.Descendants(layerID).Contains(targetID)) return false;
        var oldIndex = document.Layers.IndexOf(layer);
        var parent = layer.ParentID;
        document.Layers.Remove(layer);
        var index = document.Layers.IndexOf(target) + (above ? 1 : 0);
        document.Layers.Insert(index, layer);
        layer.ParentID = target.ParentID;
        return oldIndex != index || parent != layer.ParentID;
    }

    /// <summary>
    /// Inserts a copy of a layer, and of everything a folder holds, just above it, with fresh ids and the
    /// same pixels: the copy and the original only part company once one of them is edited.
    /// </summary>
    public static Guid? Duplicate(CanvasDocument document, Guid layerID) =>
        DuplicateSelection(document, [layerID]).TryGetValue(layerID, out var copy) ? copy : null;

    /// <summary>Copy each folder or clipping stack once, preserving sibling order and internal links.
    /// A clipped layer copied by itself stays clipped to the original base.</summary>
    public static Dictionary<Guid, Guid> DuplicateSelection(CanvasDocument document, IReadOnlyCollection<Guid> ids,
        double dx = 0, double dy = 0)
    {
        if (ids.Count == 0 || !double.IsFinite(dx) || !double.IsFinite(dy)) return [];
        var roots = ids.ToHashSet();
        var layers = document.Layers;
        if (layers.Count(l => roots.Contains(l.ID)) != roots.Count) return [];
        var inside = new HashSet<Guid>(roots);
        var dependents = layers.ToLookup(l => l.ParentID);
        var clips = layers.ToLookup(l => l.MaskSourceID);
        var queue = new Queue<Guid>(roots);
        while (queue.TryDequeue(out var id))
            foreach (var member in dependents[id].Concat(clips[id]))
                if (inside.Add(member.ID)) queue.Enqueue(member.ID);
        if (layers.Count + inside.Count > LayerPlacement.MaxLayers) return [];
        var map = inside.ToDictionary(id => id, _ => Guid.NewGuid());
        Guid? Remap(Guid? id) => id is { } found ? map.GetValueOrDefault(found, found) : null;
        var links = layers.Where(l => inside.Contains(l.ID) && l.LinkID.HasValue)
            .GroupBy(l => l.LinkID!.Value).Where(g => g.Count() > 1).ToDictionary(g => g.Key, _ => Guid.NewGuid());
        // A clipped child selected without its base must stay next to that base.
        var insertions = new Dictionary<int, List<ImageLayer>>();
        var last = layers.FindLastIndex(l => inside.Contains(l.ID));
        for (var index = 0; index < layers.Count; index++)
        {
            var original = layers[index];
            if (!inside.Contains(original.ID)) continue;
            var copy = original.Copy(map[original.ID], roots.Contains(original.ID) ? original.Name + " copy" : original.Name,
                Remap(original.ParentID), Remap(original.MaskSourceID));
            copy.LinkID = original.LinkID is { } link && links.TryGetValue(link, out var newLink) ? newLink : null;
            var t = copy.Transform;
            copy.Transform = t with { X = t.X + dx, Y = t.Y + dy };
            var position = original.MaskSourceID is { } clip && !inside.Contains(clip) ? index : last;
            if (!insertions.TryGetValue(position, out var group)) insertions[position] = group = [];
            group.Add(copy);
        }
        foreach (var pair in insertions.OrderByDescending(p => p.Key)) layers.InsertRange(pair.Key + 1, pair.Value);
        return map;
    }

    /// <summary>
    /// Deletes a layer and, for a folder, everything inside it. False when a layer that stays is clipped to
    /// one that goes: the Mac build asks whether to bake that appearance into the remaining layer's pixels
    /// or to unlink it, and this port has no such choice yet, so it refuses rather than change the picture
    /// without saying so.
    /// </summary>
    public static bool Delete(CanvasDocument document, Guid layerID)
    {
        if (Find(document, layerID) is not { } layer) return false;
        var removed = document.Descendants(layerID);
        removed.Add(layerID);
        foreach (var other in document.Layers)
        {
            if (!removed.Contains(other.ID) && other.MaskSourceID is { } source && removed.Contains(source)) return false;
        }
        document.Layers.RemoveAll(candidate => removed.Contains(candidate.ID));
        return true;
    }

    private static ImageLayer? Find(CanvasDocument document, Guid layerID) =>
        document.Layers.FirstOrDefault(layer => layer.ID == layerID);

    /// <summary>
    /// The layers a flip actually turns: the named layers that hold pixels, plus the contents of any folder
    /// named. A folder is not turned itself — its rectangle is what its mask covers, not a picture — so the
    /// box is measured around the contents, as the Mac build does.
    /// </summary>
    private static List<ImageLayer> Members(CanvasDocument document, IReadOnlyCollection<Guid> ids)
    {
        var folders = document.Layers.Where(layer => layer.IsGroup && ids.Contains(layer.ID))
            .Select(layer => layer.ID).ToHashSet();
        var wanted = new HashSet<Guid>();
        // Two passes, because a folder record may sit above or below its children in the array.
        for (var pass = 0; pass < 2; pass++)
        {
            foreach (var layer in document.Layers)
            {
                if (ids.Contains(layer.ID))
                {
                    wanted.Add(layer.ID);
                    if (layer.IsGroup) folders.Add(layer.ID);
                }
                else if (layer.ParentID is { } parent && folders.Contains(parent))
                {
                    wanted.Add(layer.ID);
                }
            }
        }
        return document.Layers.Where(layer => wanted.Contains(layer.ID) && !layer.IsGroup).ToList();
    }
}
