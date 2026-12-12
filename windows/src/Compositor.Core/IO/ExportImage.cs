using Compositor.Core.Model;
using Compositor.Core.Rendering;
using SkiaSharp;

namespace Compositor.Core.IO;

public enum ExportFormat { Png, Jpeg, Pdf, Tiff, Exr, Gif, Psd, WebP }
public sealed record ExportOptions(ExportFormat Format, int Width, int Height, int Quality = 90,
    bool Transparency = true, SKColor? Background = null, double Resolution = 72, byte[]? CmykProfile = null, bool NativeColorMode = false,
    MetadataPolicy Metadata = MetadataPolicy.None, int CanvasWidth = 0, int CanvasHeight = 0, int Resample = -1, PdfPreset? Pdf = null)
{
    public string Extension => Format switch { ExportFormat.Jpeg => "jpg", ExportFormat.Pdf => "pdf", ExportFormat.Tiff => "tif", ExportFormat.Exr => "exr", ExportFormat.Gif => "gif", ExportFormat.Psd => "psd", ExportFormat.WebP => "webp", _ => "png" };
    public bool IsValid => (CmykProfile is null || CmykColor.IsProfile(CmykProfile) && Format is ExportFormat.Jpeg or ExportFormat.Tiff or ExportFormat.Pdf) && Enum.IsDefined(Format) && Width > 0 && Height > 0
        && Width <= DocumentLimits.MaxSide && Height <= DocumentLimits.MaxSide
        && (long)Width * Height <= DocumentLimits.MaxSurfacePixels && Quality is >= 1 and <= 100
        && double.IsFinite(Resolution) && Resolution is >= 1 and <= 9600 && Enum.IsDefined(Metadata)
        && (Metadata == MetadataPolicy.None || Format is ExportFormat.Png or ExportFormat.Jpeg or ExportFormat.Tiff or ExportFormat.Gif or ExportFormat.WebP) && Pdf?.IsValid != false;
}

public sealed class ExportResult(byte[] bytes, SKBitmap preview) : IDisposable
{
    public byte[] Bytes { get; } = bytes;
    public SKBitmap Preview { get; } = preview;
    public void Dispose() => Preview.Dispose();
}

/// <summary>One encoding supplies both the saved bytes and the accurate file-size preview.</summary>
public static class ExportImage
{
    private static SKSamplingOptions Sampling(int resample) => resample switch
    {
        0 => new SKSamplingOptions(SKFilterMode.Nearest), 1 => new SKSamplingOptions(SKFilterMode.Linear), 2 => new SKSamplingOptions(SKCubicResampler.Mitchell),
        3 => new SKSamplingOptions(new SKCubicResampler(1, 0)), 4 => new SKSamplingOptions(SKCubicResampler.CatmullRom), _ => new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear),
    };

    /// <summary>The picture centered on a canvas of its own size, cropped or with room around it, when one was asked for.</summary>
    private static SKBitmap? OnCanvas(SKBitmap picture, ExportOptions options)
    {
        if (options.CanvasWidth <= 0 || options.CanvasHeight <= 0) return null;
        var framed = new SKBitmap(new SKImageInfo(options.CanvasWidth, options.CanvasHeight, picture.ColorType, picture.AlphaType, picture.ColorSpace));
        using var canvas = new SKCanvas(framed); canvas.Clear(SKColors.Transparent);
        canvas.DrawBitmap(picture, (options.CanvasWidth - picture.Width) / 2f, (options.CanvasHeight - picture.Height) / 2f, new SKSamplingOptions(SKFilterMode.Nearest));
        return framed;
    }

    private static SKBitmap? Downsampled(SKBitmap pixels, ref ExportOptions options)
    {
        if (options.Format != ExportFormat.Pdf || options.Pdf is not { } preset) return null;
        var (width, height) = preset.Downsampled(pixels.Width, pixels.Height, options.Resolution);
        options = options with { Quality = preset.ImageQuality };
        if (width == pixels.Width && height == pixels.Height) return null;
        var sampling = preset.Downsample == PdfDownsample.Average ? new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear) : new SKSamplingOptions(SKCubicResampler.Mitchell);
        var smaller = pixels.Resize(new SKImageInfo(width, height, pixels.ColorType, pixels.AlphaType, pixels.ColorSpace), sampling) ?? throw new IOException("The image could not be resized.");
        options = options with { Resolution = options.Resolution * width / pixels.Width };
        return smaller;
    }

    public static ExportResult Encode(CanvasDocument document, ExportOptions options)
    {
        if (!options.IsValid) throw new ArgumentOutOfRangeException(nameof(options));
        if ((long)document.Width * document.Height > DocumentLimits.MaxSurfacePixels)
            throw new InvalidOperationException("This canvas is too large for an export preview. Use Export PNG for tiled export.");
        if (options.Format == ExportFormat.Gif) return GifExport.Encode(document, options);
        if (options.Format == ExportFormat.Psd)
        {
            if (options.Width != document.Width || options.Height != document.Height || options.CanvasWidth != 0 || options.CanvasHeight != 0)
                throw new ArgumentException("Layered PSD uses the original size.", nameof(options));
            using var stream = new MemoryStream();
            PSD.PsdWriter.Write(document, stream);
            return new ExportResult(stream.ToArray(), DocumentRenderer.Render(document));
        }
        // Resize the complete composite, so rotated layers, masks and effects scale together.
        using var original = document.Image.Depth > 8 || document.Layers.Any(l => l.Asset?.Deep is not null) ? DocumentRenderer.RenderDeep(document) : DocumentRenderer.Render(document);
        using var resized = original.Resize(original.ColorType == SKColorType.RgbaF32 ? DeepPixels.Info(options.Width, options.Height) : Bitmaps.ColorInfo(options.Width, options.Height),
            Sampling(options.Resample)) ?? throw new IOException("The image could not be resized.");
        using var framed = OnCanvas(resized, options);
        var pixels = framed ?? resized;
        if (options.Format is ExportFormat.Jpeg or ExportFormat.Pdf || !options.Transparency)
        {
            using var canvas = new SKCanvas(pixels);
            using var paint = new SKPaint { Color = options.Background ?? SKColors.White, BlendMode = SKBlendMode.DstOver };
            canvas.DrawPaint(paint);
        }
        // A PDF preset brings an image above its threshold down to its resolution, keeping the page the same size.
        var pageWidth = (float)(pixels.Width * 72 / options.Resolution); var pageHeight = (float)(pixels.Height * 72 / options.Resolution);
        using var downsampled = Downsampled(pixels, ref options);
        if (downsampled is not null) pixels = downsampled;
        byte[] bytes;
        using var image = SKImage.FromBitmap(pixels);
        if (options.CmykProfile is not null) bytes = CmykColor.Encode(pixels, options);
        else if (options.Format == ExportFormat.WebP)
        {
            if (pixels.Width > 16383 || pixels.Height > 16383)
                throw new InvalidOperationException("WebP supports up to 16383 pixels per side.");
            using var web = DeepImageCodec.Magick(pixels);
            web.Depth = 8;
            web.Quality = (uint)options.Quality;
            web.Settings.SetDefine(ImageMagick.MagickFormat.WebP, "lossless", options.Quality == 100 ? "true" : "false");
            if (ImageMetadata.Encode(document.Metadata, options.Metadata) is { } xmp) web.SetProfile(new ImageMagick.XmpProfile(xmp));
            bytes = web.ToByteArray(ImageMagick.MagickFormat.WebP);
        }
        else if (options.Format == ExportFormat.Exr) bytes = DeepImageCodec.EncodeExr(pixels);
        else if (options.Format == ExportFormat.Tiff || options.Format == ExportFormat.Png && (document.Image.ColorProfile is not null || document.Image.Depth > 8 || document.Image.Mode != Compositor.Core.Format.ImageMode.RGB || original.ColorType == SKColorType.RgbaF32))
            bytes = DeepImageCodec.EncodeMode(pixels, document.Image with { Mode = options.NativeColorMode && options.Format == ExportFormat.Tiff ? document.Image.Mode : Compositor.Core.Format.ImageMode.RGB, Depth = Math.Max(document.Image.Depth, document.Layers.Select(l => l.Asset?.BitDepth ?? 8).DefaultIfEmpty(8).Max()) }, options.Format == ExportFormat.Tiff, options.Resolution);
        else if (options.Format == ExportFormat.Jpeg && document.Image.ColorProfile is { } profile && IccProfiles.Model(profile) == "RGB")
        {
            using var raw = DeepImageCodec.Magick(pixels); using var converted = ColorTransforms.Convert(raw, ImageMagick.ColorProfiles.SRGB.ToByteArray(), profile); converted.Depth = 8; converted.Quality = (uint)options.Quality;
            converted.Density = new ImageMagick.Density(options.Resolution, options.Resolution, ImageMagick.DensityUnit.PixelsPerInch); bytes = converted.ToByteArray(ImageMagick.MagickFormat.Jpeg);
        }
        else if (options.Format == ExportFormat.Pdf)
        {
            using var stream = new MemoryStream();
            var metadata = SKDocumentPdfMetadata.Default;
            metadata.Creator = "Compositor"; metadata.EncodingQuality = options.Pdf?.EncodingQuality ?? 101; metadata.PdfA = options.Pdf?.Standard == PdfStandard.PdfA2b;
            using (var pdf = SKDocument.CreatePdf(stream, metadata))
            {
                var page = pdf.BeginPage(pageWidth, pageHeight);
                page.DrawImage(image, SKRect.Create(pageWidth, pageHeight), new SKSamplingOptions(SKFilterMode.Linear)); pdf.EndPage(); pdf.Close();
            }
            bytes = stream.ToArray();
        }
        else
        {
            using var data = image.Encode(options.Format == ExportFormat.Jpeg ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png, options.Quality)
                ?? throw new IOException("The image encoder failed.");
            bytes = data.ToArray();
        }
        if (options.Format != ExportFormat.WebP) bytes = ImageMetadata.AddToEncoded(bytes, options.Format, document.Metadata, options.Metadata);
        // JPEG preview includes actual compression artifacts. PDF is a single flattened image page.
        using var decoded = options.CmykProfile is not null ? CmykColor.Proof(pixels, options.CmykProfile) : options.Format is ExportFormat.Jpeg or ExportFormat.WebP ? SKBitmap.Decode(bytes) : null;
        var source = decoded ?? pixels;
        var factor = Math.Min(1, 520.0 / Math.Max(source.Width, source.Height));
        var preview = source.Resize(Bitmaps.ColorInfo(Math.Max(1, (int)(source.Width * factor)), Math.Max(1, (int)(source.Height * factor))),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)) ?? throw new IOException("The preview could not be resized.");
        return new ExportResult(bytes, preview);
    }
}
