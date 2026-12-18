using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Krupno.Core.Imaging;

/// <summary>
/// HDR images as SDR ones. The Windows codecs decode them to floating-point linear scRGB without a color profile, where 1.0 is
/// a fixed 80 nits, while the white of an HDR image is about 203 nits (ITU-R BT.2408). Taken as is, like WIC converts them,
/// everything comes out 2.5 times as bright and the light half of the image is clipped to white.
/// </summary>
internal static class HighDynamicRange
{
    private const float ScRgbWhiteNits = 80;
    private const float HdrWhiteNits = 203;

    /// <summary>
    /// From this luminance on (100 nits) the pixels themselves show that the image is HDR. An SDR one stays within 1.0, except for
    /// the ringing of lossy compression around sharp edges. Its saturated wide-gamut colors do have single channels above 1.0,
    /// so only the luminance counts.
    /// </summary>
    private const float HdrPeak = 1.25f;

    /// <summary>The pixel formats codecs decode HDR to; WPF has names only for those with 32 bits per channel.</summary>
    private static readonly HashSet<Guid> FloatFormats =
    [
        new("6fddc324-4e03-4bfe-b185-3d77768dc93a"), // 64bppRGBAHalf
        new("6fddc324-4e03-4bfe-b185-3d77768dc942"), // 64bppRGBHalf
        new("6fddc324-4e03-4bfe-b185-3d77768dc93b"), // 48bppRGBHalf
        new("6fddc324-4e03-4bfe-b185-3d77768dc919"), // 128bppRGBAFloat
        new("6fddc324-4e03-4bfe-b185-3d77768dc91b"), // 128bppRGBFloat
    ];

    /// <summary>Linear 0..1 in 65536 steps to sRGB levels.</summary>
    private static readonly Lazy<byte[]> SrgbLevels = new(MakeSrgbLevels);

    public static bool IsFloat(PixelFormat format) => FloatFormats.Contains(GetGuid(ref format));

    /// <summary>Whether <paramref name="frame"/> has to go through <see cref="ToSdr"/> instead of the usual conversion.</summary>
    /// <param name="colorContexts">The frame's profiles. With one the pixels are what the profile says, not scRGB.</param>
    /// <param name="header">What the file's header says, if it does: the only way to tell a dark HDR image from an SDR one.</param>
    public static bool IsHdr(BitmapFrame frame, ReadOnlyCollection<ColorContext>? colorContexts, bool? header) =>
        IsFloat(frame.Format)
        && colorContexts is not { Count: > 0 }
        // Photo editors write 32-bit TIFFs with 1.0 as their white.
        && frame.Decoder is not TiffBitmapDecoder
        && (header ?? PeakLuminance(frame) >= HdrPeak);

    /// <summary>
    /// The pixels in sRGB with the white of HDR as white: up to it they look as in an SDR version of the image, and anything
    /// brighter becomes white.
    /// </summary>
    public static ImageBuffer ToSdr(BitmapSource source)
    {
        var image = new ImageBuffer(source.PixelWidth, source.PixelHeight);
        byte[] levels = SrgbLevels.Value;
        float scale = ScRgbWhiteNits / HdrWhiteNits * (levels.Length - 1);
        ReadStrips(source, (strip, offset) =>
        {
            var pixels = image.Pixels.AsSpan(offset, strip.Length);
            for (int i = 0; i < strip.Length; i += 4)
            {
                pixels[i] = Level(strip[i + 2]);
                pixels[i + 1] = Level(strip[i + 1]);
                pixels[i + 2] = Level(strip[i]);
                pixels[i + 3] = (byte)(Math.Clamp(strip[i + 3], 0, 1) * 255 + 0.5f);
            }
        });
        return image;

        // A conversion to int saturates and turns NaN into zero.
        byte Level(float value) => levels[Math.Clamp((int)(value * scale + 0.5f), 0, levels.Length - 1)];
    }

    private static float PeakLuminance(BitmapSource source)
    {
        float peak = 0;
        ReadStrips(source, (strip, _) =>
        {
            for (int i = 0; i < strip.Length; i += 4)
            {
                float luminance = 0.2126f * strip[i] + 0.7152f * strip[i + 1] + 0.0722f * strip[i + 2];
                if (luminance > peak)
                    peak = luminance;
            }
        });
        return peak;
    }

    /// <summary>
    /// Goes over the pixels as linear RGBA, a strip of rows at a time: whole, they would take four times the memory of the result.
    /// The action also gets the number of the strip's first value.
    /// </summary>
    private static void ReadStrips(BitmapSource source, Action<float[], int> action)
    {
        var converted = new FormatConvertedBitmap(source, PixelFormats.Rgba128Float, null, 0);
        int width = source.PixelWidth, height = source.PixelHeight;
        int stripRows = Math.Clamp((1 << 20) / (width * 4), 1, height);
        float[] strip = [];
        for (int y = 0; y < height; y += stripRows)
        {
            int rows = Math.Min(stripRows, height - y);
            if (strip.Length != rows * width * 4)
                strip = new float[rows * width * 4];
            converted.CopyPixels(new Int32Rect(0, y, width, rows), strip, width * 4 * sizeof(float), 0);
            action(strip, y * width * 4);
        }
    }

    private static byte[] MakeSrgbLevels()
    {
        var levels = new byte[65536];
        for (int i = 0; i < levels.Length; i++)
        {
            double linear = i / (levels.Length - 1.0);
            double encoded = linear <= 0.0031308 ? linear * 12.92 : 1.055 * Math.Pow(linear, 1 / 2.4) - 0.055;
            levels[i] = (byte)Math.Round(encoded * 255);
        }
        return levels;
    }

    /// <summary>The WIC GUID of a pixel format: WPF doesn't show it, and an unnamed format can't be told by anything else.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Guid")]
    private static extern Guid GetGuid(ref PixelFormat format);
}
