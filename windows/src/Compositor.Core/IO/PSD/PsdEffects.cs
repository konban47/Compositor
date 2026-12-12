using Compositor.Core.Format;
using DescriptorMap = System.Collections.Generic.Dictionary<string, object?>;

namespace Compositor.Core.IO.PSD;

/// <summary>Solid-color Photoshop effects, following upstream PSDEffects.swift. Bad optional
/// descriptors leave their stored pixels readable and are listed in the conversion report.</summary>
internal static class PsdEffects
{
    internal static LayerEffects? Read(ReadOnlySpan<byte> data, double globalAngle, List<string> notes)
    {
        DescriptorMap root;
        try
        {
            var reader = new PsdMetadata.Descriptor(data);
            if (reader.Cursor.U32() != 0) throw new InvalidDataException();
            root = reader.Read();
        }
        catch (Exception error) when (error is InvalidDataException or ImportException or OverflowException)
        {
            notes.Add("The layer effects descriptor could not be read.");
            return null;
        }
        return Convert(root, globalAngle, notes);
    }

    internal static LayerEffects? Convert(DescriptorMap root, double globalAngle, List<string> notes)
    {
        static bool Flag(DescriptorMap map, string key, bool fallback = true) => map.GetValueOrDefault(key) switch
        {
            bool shown => shown, double value => value != 0, _ => fallback,
        };
        var result = new LayerEffects { Enabled = Flag(root, "masterFXSwitch"), GlobalLightAngle = globalAngle };
        foreach (var (key, multi) in new[] { ("FrFX", "frameFXMulti"), ("DrSh", "dropShadowMulti"), ("IrSh", "innerShadowMulti"),
            ("SoFi", "solidFillMulti"), ("IrGl", ""), ("OrGl", ""), ("ebbl", ""), ("ChFX", ""), ("GrFl", "gradientFillMulti"), ("patternFill", "") })
        {
            var list = PsdMetadata.Array(root.GetValueOrDefault(multi)).OfType<DescriptorMap>().Where(x => Flag(x, "present")).ToList();
            if (list.Count == 0 && root.GetValueOrDefault(key) is DescriptorMap single && Flag(single, "present")) list.Add(single);
            if (list.Count == 0) continue;
            var item = list[0];
            if (list.Count > 1) notes.Add("Only the first effect of each type was imported.");
            if (key is "ebbl" or "ChFX" or "GrFl" or "patternFill" || key == "FrFX" && item.GetValueOrDefault("PntT") is string paint && paint != "SClr"
                || item.GetValueOrDefault("Clr ") is not DescriptorMap color)
            {
                notes.Add("An unsupported layer effect or non-solid color was omitted.");
                continue;
            }
            double Channel(string name, string unit) => Math.Clamp(PsdMetadata.Number(color.GetValueOrDefault(name),
                PsdMetadata.Number(color.GetValueOrDefault(unit), double.NaN) * 255) / 255, 0, 1);
            var r = Channel("Rd  ", "redFloat"); var g = Channel("Grn ", "greenFloat"); var b = Channel("Bl  ", "blueFloat");
            if (!double.IsFinite(r + g + b)) { notes.Add("An unsupported effect color was omitted."); continue; }
            double Value(string name, double max, double fallback = 0) => Math.Clamp(PsdMetadata.Number(item.GetValueOrDefault(name), fallback), 0, max);
            var alpha = Value("Opct", 100, 100) / 100;
            var enabled = Flag(item, "enab");
            var angle = Flag(item, "uglg", false) ? globalAngle : Math.Clamp(PsdMetadata.Number(item.GetValueOrDefault("lagl"), globalAngle), -360, 360);
            var blur = Value("blur", 500); var distance = Value("Dstn", 5000);
            switch (key)
            {
                case "FrFX":
                    var position = item.GetValueOrDefault("Styl") as string;
                    result.Stroke = new() { Red = r, Green = g, Blue = b, Opacity = alpha, Enabled = enabled,
                        Size = Value("Sz  ", 500) * (position == "CtrF" ? .5 : 1), Inside = position == "InsF" };
                    if (position == "CtrF") notes.Add("Centered stroke was approximated by an outside stroke.");
                    break;
                case "DrSh": result.Shadow = new() { Red = r, Green = g, Blue = b, Opacity = alpha, Enabled = enabled, Angle = angle, Blur = blur, Distance = distance }; break;
                case "IrSh": result.InnerShadow = new() { Red = r, Green = g, Blue = b, Opacity = alpha, Enabled = enabled, Angle = angle, Blur = blur, Distance = distance }; break;
                case "OrGl": result.OuterGlow = new() { Red = r, Green = g, Blue = b, Opacity = alpha, Enabled = enabled, Size = blur }; break;
                case "IrGl": result.InnerGlow = new() { Red = r, Green = g, Blue = b, Opacity = alpha, Enabled = enabled, Size = blur }; break;
                case "SoFi": result.ColorOverlay = new() { Red = r, Green = g, Blue = b, Opacity = alpha, Enabled = enabled }; break;
            }
        }
        return result.IsEmpty ? null : result;
    }
}
