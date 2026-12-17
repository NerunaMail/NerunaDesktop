using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Neruna.Core.Mail;
using SkiaSharp;

namespace Neruna.Desktop.Infrastructure;

/// <summary>Pictures for stamps (a scanned signature): read from a picture file or a scanned PDF, kept as PNG.</summary>
internal static class StampImages
{
    // Enough for a signature printed 10 cm wide at 300 dpi – and quick to work on.
    private const int MaxSide = 1600;
    private const int MaxStampWidth = 1200;

    public static IReadOnlyList<string> Patterns { get; } = ["*.png", "*.jpg", "*.jpeg", "*.bmp", "*.webp", "*.gif", "*.pdf"];

    /// <returns>The picture, or null if the file is none.</returns>
    public static StampPicture? Load(byte[] data)
    {
        if (data.AsSpan().StartsWith("%PDF"u8))
        {
            try
            {
                var page = PdfPages.Render(data, 0, 1, MaxSide).Pages[0];
                var pixels = new byte[page.Width * page.Height * 4];
                for (var y = 0; y < page.Height; y++)
                {
                    Array.Copy(page.Pixels, y * page.Stride, pixels, y * page.Width * 4, page.Width * 4);
                }

                return new StampPicture(pixels, page.Width, page.Height);
            }
            catch (Exception ex) when (ex is PdfPreviewException or ArgumentException)
            {
                return null;
            }
        }

        using var stream = new SKMemoryStream(data);
        using var codec = SKCodec.Create(stream);
        if (codec is null)
        {
            return null;
        }

        // Photos of a phone lie on their side and say so in their EXIF data.
        var turns = codec.EncodedOrigin switch
        {
            SKEncodedOrigin.RightTop => 1,
            SKEncodedOrigin.BottomRight => 2,
            SKEncodedOrigin.LeftBottom => 3,
            _ => 0,
        };
        using var bitmap = SKBitmap.Decode(codec, new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        if (bitmap is null)
        {
            return null;
        }

        var picture = Pixels(bitmap, MaxSide, Math.Max(bitmap.Width, bitmap.Height));
        for (; turns > 0; turns--)
        {
            picture = StampImage.Turn(picture);
        }

        return picture;
    }

    /// <summary>The stored form: PNG as Base64, not larger than a stamp needs.</summary>
    public static string ToStored(StampPicture picture)
    {
        using var bitmap = ToSkia(picture);
        var small = Pixels(bitmap, MaxStampWidth, picture.Width);
        using var result = ToSkia(small);
        using var data = result.Encode(SKEncodedImageFormat.Png, 100);
        return Convert.ToBase64String(data.AsSpan());
    }

    public static StampPicture? FromStored(string? stored)
    {
        if (stored is null)
        {
            return null;
        }

        try
        {
            return Load(Convert.FromBase64String(stored));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>For the screen.</summary>
    public static Bitmap ToBitmap(StampPicture picture)
    {
        var bitmap = new WriteableBitmap(new PixelSize(picture.Width, picture.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        using var target = bitmap.Lock();
        for (var y = 0; y < picture.Height; y++)
        {
            System.Runtime.InteropServices.Marshal.Copy(picture.Pixels, y * picture.Width * 4, target.Address + (y * target.RowBytes), picture.Width * 4);
        }

        return bitmap;
    }

    private static SKBitmap ToSkia(StampPicture picture)
    {
        var bitmap = new SKBitmap(new SKImageInfo(picture.Width, picture.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        for (var y = 0; y < picture.Height; y++)
        {
            System.Runtime.InteropServices.Marshal.Copy(picture.Pixels, y * picture.Width * 4, bitmap.GetPixels() + (y * bitmap.RowBytes), picture.Width * 4);
        }

        return bitmap;
    }

    private static StampPicture Pixels(SKBitmap bitmap, int limit, int side)
    {
        var scaled = side > limit
            ? bitmap.Resize(new SKImageInfo(Math.Max(1, bitmap.Width * limit / side), Math.Max(1, bitmap.Height * limit / side), SKColorType.Bgra8888, SKAlphaType.Unpremul),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
            : null;
        var source = scaled ?? bitmap;
        var pixels = new byte[source.Width * source.Height * 4];
        for (var y = 0; y < source.Height; y++)
        {
            System.Runtime.InteropServices.Marshal.Copy(source.GetPixels() + (y * source.RowBytes), pixels, y * source.Width * 4, source.Width * 4);
        }

        var picture = new StampPicture(pixels, source.Width, source.Height);
        scaled?.Dispose();
        return picture;
    }
}
