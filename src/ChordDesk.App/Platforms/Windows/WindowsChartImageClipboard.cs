using ChordDesk.App.Features.Sheets;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace ChordDesk.App.Platforms.Windows;

/// <summary>
/// Windows clipboard bitmap → embeddable PNG. The source bitmap is rejected
/// before decode when its dimensions are unreasonable; the PNG is then
/// re-encoded at ≤ 1280 px on the long edge and progressively shrunk until
/// it fits the chart embed limit — returning null when nothing fits rather
/// than decoding or emitting unbounded data.
/// </summary>
public sealed class WindowsChartImageClipboard : IChartImageClipboard
{
    private const uint MaxSourceDimension = 10_000;
    private const long MaxSourcePixels = 25_000_000;
    private const uint MaxTargetDimension = 1280;
    private const int MaxEncodedBytes = Core.Songs.ChordProInlineImage.MaxImageBytes;

    public bool IsSupported => true;

    public async Task<byte[]?> ReadPngAsync()
    {
        var content = global::Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
        if (content is null || !content.Contains(StandardDataFormats.Bitmap))
            return null;

        var reference = await content.GetBitmapAsync();
        if (reference is null)
            return null;

        using var stream = await reference.OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var sourceWidth = decoder.PixelWidth;
        var sourceHeight = decoder.PixelHeight;
        if (sourceWidth < 1 || sourceHeight < 1
            || sourceWidth > MaxSourceDimension || sourceHeight > MaxSourceDimension
            || (long)sourceWidth * sourceHeight > MaxSourcePixels)
            return null;

        for (var scale = Math.Min(1.0, (double)MaxTargetDimension / Math.Max(sourceWidth, sourceHeight));
             scale > 0.05;
             scale *= 0.7)
        {
            var width = (uint)Math.Max(1, Math.Round(sourceWidth * scale));
            var height = (uint)Math.Max(1, Math.Round(sourceHeight * scale));
            var bytes = await EncodePngAsync(decoder, width, height);
            if (bytes.Length <= MaxEncodedBytes)
                return bytes;
        }
        return null;
    }

    private static async Task<byte[]> EncodePngAsync(BitmapDecoder decoder, uint width, uint height)
    {
        var pixels = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            new BitmapTransform { ScaledWidth = width, ScaledHeight = height },
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.DoNotColorManage);

        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            width, height, decoder.DpiX, decoder.DpiY,
            pixels.DetachPixelData());
        await encoder.FlushAsync();

        using var memory = new MemoryStream();
        await output.AsStreamForRead().CopyToAsync(memory);
        return memory.ToArray();
    }
}
