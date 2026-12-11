using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FlowViewer.Core.Decoding;
using SkiaSharp;

namespace FlowViewer.Rendering;

public sealed class WicDecoder : IImageDecoder<BitmapSource>
{
    private const double MaxDecodePixels = 8_000_000;

    public ImageSize ProbeSize(Stream data) => SizeProbe.Probe(data);

    public BitmapSource Decode(Stream data, int targetWidth, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(targetWidth);
        var (size, orientation) = SizeProbe.Read(data);
        if (!size.IsValid)
            throw new InvalidDataException("图片头无效或尺寸信息超出探测范围。");

        bool swap = orientation is >= 5 and <= 8;
        double scale = Math.Min(1, Math.Min((double)targetWidth / (swap ? size.Height : size.Width),
            Math.Sqrt(MaxDecodePixels / ((double)size.Width * size.Height))));
        int width = Math.Max(1, (int)(size.Width * scale));
        int height = Math.Max(1, (int)(size.Height * scale));

        Span<byte> signature = stackalloc byte[12];
        data.ReadExactly(signature);
        data.Position -= signature.Length;

        BitmapSource result = signature[..4].SequenceEqual("RIFF"u8) && signature[8..].SequenceEqual("WEBP"u8)
            ? DecodeWebp(data, width, height) : DecodeWic(data, width, height);
        cancellationToken.ThrowIfCancellationRequested();

        if (orientation is >= 2 and <= 8)
        {
            var matrix = orientation switch
            {
                2 => new Matrix(-1, 0, 0, 1, 0, 0),
                3 => new Matrix(-1, 0, 0, -1, 0, 0),
                4 => new Matrix(1, 0, 0, -1, 0, 0),
                5 => new Matrix(0, 1, 1, 0, 0, 0),
                6 => new Matrix(0, 1, -1, 0, 0, 0),
                7 => new Matrix(0, -1, -1, 0, 0, 0),
                _ => new Matrix(0, -1, 1, 0, 0, 0)
            };
            result = new TransformedBitmap(result, new MatrixTransform(matrix));
        }
        result.Freeze();
        return result;
    }

    private static BitmapSource DecodeWic(Stream data, int width, int height)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bitmap.DecodePixelWidth = width;
        bitmap.DecodePixelHeight = height;
        bitmap.StreamSource = data;
        bitmap.EndInit();
        if (bitmap.Format == PixelFormats.Pbgra32 || bitmap.Format == PixelFormats.Bgr32)
            return bitmap;
        var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Pbgra32, null, 0);
        return new CachedBitmap(converted, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
    }

    private static BitmapSource DecodeWebp(Stream data, int width, int height)
    {
        using var codec = SKCodec.Create(new SKManagedStream(data, false))
            ?? throw new InvalidDataException("WebP 图片头无效。");
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        var result = codec.GetPixels(info, bitmap.GetPixels());
        if (result != SKCodecResult.Success)
            throw new InvalidDataException($"无法解码 WebP 图片（{result}）。");
        return BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null,
            bitmap.GetPixels(), checked(bitmap.RowBytes * height), bitmap.RowBytes);
    }
}
