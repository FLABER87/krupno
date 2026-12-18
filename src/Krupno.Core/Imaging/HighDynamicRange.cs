using System.Collections.ObjectModel;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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

    /// <summary>The brightest white of HLG on the display its standard (ITU-R BT.2100) is written for.</summary>
    private const float HlgPeakNits = 1000;

    /// <summary>
    /// From this luminance on (100 nits) the pixels themselves show that the image is HDR. An SDR one stays within 1.0, except for
    /// the ringing of lossy compression around sharp edges. Its saturated wide-gamut colors do have single channels above 1.0,
    /// so only the luminance counts.
    /// </summary>
    private const float HdrPeak = 1.25f;

    private static readonly Guid HeifContainer = new("e1e62521-6787-405b-a339-500715b5763f");

    private static readonly Guid GrayHalf = new("6fddc324-4e03-4bfe-b185-3d77768dc93e");
    private static readonly Guid PremultipliedHalf = new("58ad26c2-c623-4d9d-b320-387e49f8c442");
    private static readonly Guid PremultipliedFloat = new("6fddc324-4e03-4bfe-b185-3d77768dc91a");

    /// <summary>The pixel formats codecs decode HDR to; WPF has names only for those with 32 bits per channel.</summary>
    private static readonly HashSet<Guid> FloatFormats =
    [
        new("6fddc324-4e03-4bfe-b185-3d77768dc93a"), // 64bppRGBAHalf
        new("6fddc324-4e03-4bfe-b185-3d77768dc942"), // 64bppRGBHalf
        new("6fddc324-4e03-4bfe-b185-3d77768dc93b"), // 48bppRGBHalf
        new("6fddc324-4e03-4bfe-b185-3d77768dc919"), // 128bppRGBAFloat
        new("6fddc324-4e03-4bfe-b185-3d77768dc91b"), // 128bppRGBFloat
        new("6fddc324-4e03-4bfe-b185-3d77768dc911"), // 32bppGrayFloat
        GrayHalf, PremultipliedHalf, PremultipliedFloat,
    ];

    /// <summary>Linear colors to linear sRGB, for <see cref="Vector4.Transform(Vector4, Matrix4x4)"/>: a column is a channel of the result.</summary>
    private static readonly Matrix4x4 FromBt2020 = new(
        1.660491f, -0.124550f, -0.018151f, 0,
        -0.587641f, 1.132900f, -0.100579f, 0,
        -0.072850f, -0.008349f, 1.118730f, 0,
        0, 0, 0, 1);

    private static readonly Matrix4x4 FromP3 = new(
        1.224940f, -0.042057f, -0.019638f, 0,
        -0.224940f, 1.042057f, -0.078636f, 0,
        0, 0, 1.098274f, 0,
        0, 0, 0, 1);

    /// <summary>Linear 0..1 in 65536 steps to sRGB levels.</summary>
    private static readonly Lazy<byte[]> SrgbLevels = new(() => MakeTable(linear => (byte)Math.Round(EncodeSrgb(linear) * 255)));

    /// <summary>The PQ signal to scRGB.</summary>
    private static readonly Lazy<float[]> Pq = new(() => MakeTable(signal => (float)(DecodePq(signal) * 10000 / ScRgbWhiteNits)));

    /// <summary>The HLG signal to the light of the scene, 0..1, and the same from a signal that went through the sRGB curve.</summary>
    private static readonly Lazy<float[]> Hlg = new(() => MakeTable(signal => (float)DecodeHlg(signal)));
    private static readonly Lazy<float[]> HlgFromSrgb = new(() => MakeTable(linear => (float)DecodeHlg(EncodeSrgb(linear))));

    public static bool IsFloat(PixelFormat format) => FloatFormats.Contains(GetGuid(ref format));

    /// <summary>Whether <paramref name="frame"/> has to go through <see cref="ToSdr"/> instead of the usual conversion.</summary>
    /// <param name="colorContexts">The frame's profiles. With one the pixels are what the profile says, not scRGB.</param>
    /// <param name="jpegXl">The header, if the file is a JPEG XL: its codec decodes SDR images to the same formats.</param>
    public static bool IsHdr(BitmapFrame frame, ReadOnlyCollection<ColorContext>? colorContexts, JpegXlHeader? jpegXl)
    {
        if (!IsFloat(frame.Format))
            return false;
        if (jpegXl is not null)
            return jpegXl.IsHdr;
        return colorContexts is not { Count: > 0 } && frame.Decoder switch
        {
            // Photo editors write 32-bit TIFFs with 1.0 as their white.
            TiffBitmapDecoder => false,
            // HEIC and AVIF: an SDR image, also with 10 bits per channel, comes as integers.
            { CodecInfo.ContainerFormat: var container } when container == HeifContainer => true,
            _ => PeakLuminance(frame) >= HdrPeak,
        };
    }

    /// <summary>
    /// The pixels in sRGB with the white of HDR as white: up to it they look as in an SDR version of the image, and anything
    /// brighter becomes white.
    /// </summary>
    public static ImageBuffer ToSdr(BitmapSource source, JpegXlHeader? jpegXl = null)
    {
        var image = new ImageBuffer(source.PixelWidth, source.PixelHeight);
        byte[] levels = SrgbLevels.Value;
        var toScRgb = jpegXl is null ? null : JpegXlToScRgb(source.Format, jpegXl);
        // The codec for JPEG XL calls the colors premultiplied when they aren't, and WIC would divide them by the alpha.
        bool asStored = jpegXl is { HasPremultipliedAlpha: false } && IsPremultiplied(source.Format);
        ReadStrips(source, asStored ? PixelFormats.Prgba128Float : PixelFormats.Rgba128Float, (strip, offset) =>
        {
            toScRgb?.Invoke(strip);
            var pixels = image.Pixels.AsSpan(offset * ImageBuffer.BytesPerPixel, strip.Length * ImageBuffer.BytesPerPixel);
            for (int i = 0; i < strip.Length; i++)
            {
                var color = strip[i] * (ScRgbWhiteNits / HdrWhiteNits);
                int target = i * ImageBuffer.BytesPerPixel;
                pixels[target] = LookUp(levels, color.Z);
                pixels[target + 1] = LookUp(levels, color.Y);
                pixels[target + 2] = LookUp(levels, color.X);
                pixels[target + 3] = (byte)(Math.Clamp(strip[i].W, 0, 1) * 255 + 0.5f);
            }
        });
        return image;
    }

    /// <summary>
    /// Finishes what the codec of Windows leaves undone in a JPEG XL, or null if the pixels are scRGB already. As of version
    /// 1.2.73 it decodes PQ but takes any primaries for those of BT.2020, hands over HLG as if it were sRGB, with the primaries
    /// as stored, and a grayscale image as the bare signal.
    /// </summary>
    private static Action<Vector4[]>? JpegXlToScRgb(PixelFormat format, JpegXlHeader header)
    {
        bool hlg = header.Transfer == JpegXlHeader.TransferHlg;
        bool signal = IsGray(format);
        float[]? table = (hlg, signal) switch
        {
            (true, true) => Hlg.Value,
            (true, false) => HlgFromSrgb.Value,
            (false, true) => Pq.Value,
            (false, false) => null,
        };
        var matrix = Matrix4x4.Identity;
        if (!header.IsGray)
        {
            matrix = header.Primaries switch
            {
                JpegXlHeader.PrimariesSrgb => Matrix4x4.Identity,
                JpegXlHeader.PrimariesP3 => FromP3,
                _ => FromBt2020,
            };
            if (!hlg && Matrix4x4.Invert(FromBt2020, out var undo))
                matrix = undo * matrix;
        }
        if (table is null && header.Primaries == JpegXlHeader.PrimariesBt2020)
            return null;

        return strip =>
        {
            foreach (ref var pixel in strip.AsSpan())
            {
                if (table is not null)
                    pixel = new Vector4(LookUp(table, pixel.X), LookUp(table, pixel.Y), LookUp(table, pixel.Z), pixel.W);
                pixel = Vector4.Transform(pixel, matrix);
                if (hlg)
                {
                    float gain = HlgPeakNits / ScRgbWhiteNits * MathF.Pow(Math.Max(Luminance(pixel), 0), 0.2f);
                    pixel *= new Vector4(gain, gain, gain, 1);
                }
            }
        };
    }

    /// <summary>In these formats the numbers from the JPEG XL codec are as stored in the file, not linear.</summary>
    public static bool IsGray(PixelFormat format) => format == PixelFormats.Gray32Float || GetGuid(ref format) == GrayHalf;

    public static bool IsPremultiplied(PixelFormat format) => GetGuid(ref format) is var guid && (guid == PremultipliedHalf || guid == PremultipliedFloat);

    private static float Luminance(Vector4 color) => 0.2126f * color.X + 0.7152f * color.Y + 0.0722f * color.Z;

    private static float PeakLuminance(BitmapSource source)
    {
        float peak = 0;
        ReadStrips(source, PixelFormats.Rgba128Float, (strip, _) =>
        {
            foreach (var pixel in strip)
            {
                // Not Math.Max, which would keep a NaN.
                float luminance = Luminance(pixel);
                if (luminance > peak)
                    peak = luminance;
            }
        });
        return peak;
    }

    /// <summary>
    /// Goes over the pixels as RGBA, a strip of rows at a time: whole, they would take four times the memory of the result.
    /// The action also gets the number of the strip's first pixel.
    /// </summary>
    public static void ReadStrips(BitmapSource source, PixelFormat format, Action<Vector4[], int> action)
    {
        var converted = new FormatConvertedBitmap(source, format, null, 0);
        int width = source.PixelWidth, height = source.PixelHeight, pixelBytes = Marshal.SizeOf<Vector4>();
        int stripRows = Math.Clamp((4 << 20) / (width * pixelBytes), 1, height);
        Vector4[] strip = [];
        for (int y = 0; y < height; y += stripRows)
        {
            int rows = Math.Min(stripRows, height - y);
            if (strip.Length != rows * width)
                strip = new Vector4[rows * width];
            unsafe
            {
                fixed (Vector4* pixels = strip)
                    converted.CopyPixels(new Int32Rect(0, y, width, rows), (nint)pixels, strip.Length * pixelBytes, width * pixelBytes);
            }
            action(strip, y * width);
        }
    }

    /// <summary>The nearest entry of a table over 0..1. The conversion to int saturates and turns NaN into zero.</summary>
    private static T LookUp<T>(T[] table, float value) => table[Math.Clamp((int)(value * (table.Length - 1) + 0.5f), 0, table.Length - 1)];

    private static T[] MakeTable<T>(Func<double, T> function)
    {
        var table = new T[65536];
        for (int i = 0; i < table.Length; i++)
            table[i] = function(i / (table.Length - 1.0));
        return table;
    }

    public static double EncodeSrgb(double linear) =>
        linear <= 0.0031308 ? linear * 12.92 : 1.055 * Math.Pow(linear, 1 / 2.4) - 0.055;

    /// <summary>The PQ curve of BT.2100, 1.0 being 10000 nits.</summary>
    private static double DecodePq(double signal)
    {
        const double m1 = 2610 / 16384.0, m2 = 2523 / 32.0, c1 = 3424 / 4096.0, c2 = 2413 / 128.0, c3 = 2392 / 128.0;
        double power = Math.Pow(signal, 1 / m2);
        return Math.Pow(Math.Max(power - c1, 0) / (c2 - c3 * power), 1 / m1);
    }

    /// <summary>The HLG curve of BT.2100.</summary>
    private static double DecodeHlg(double signal)
    {
        const double a = 0.17883277, b = 1 - 4 * a, c = 0.55991073;
        return signal <= 0.5 ? signal * signal / 3 : (Math.Exp((signal - c) / a) + b) / 12;
    }

    /// <summary>The WIC GUID of a pixel format: WPF doesn't show it, and an unnamed format can't be told by anything else.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Guid")]
    private static extern Guid GetGuid(ref PixelFormat format);
}
