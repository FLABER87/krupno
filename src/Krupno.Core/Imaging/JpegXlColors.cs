using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Krupno.Core.Imaging;

/// <summary>
/// SDR images from the JPEG XL codec of Windows with more than 8 bits per channel. As of version 1.2.73 it puts the stored values
/// through the curve of sRGB, whatever the file says about them, and gives the result as linear floating-point numbers without a
/// color profile. WIC's conversion to 8 bits undoes the curve, which is right for sRGB and leaves three things to do here:
/// the values of other colors need a profile, a grayscale image doesn't go through the curve at all, and the colors of an image
/// with transparency are called premultiplied when they aren't. With 8 bits per channel the codec gets all of this right.
/// </summary>
internal static class JpegXlColors
{
    /// <summary>Whether the pixels are what their format says, so that WIC converts them right.</summary>
    public static bool IsLinearSrgb(PixelFormat format, JpegXlHeader header) =>
        !HighDynamicRange.IsGrayHalf(format) && !IsMislabeledAlpha(format, header) && GetColors(header) is null;

    /// <summary>Whether the format says that the colors are multiplied by the alpha, but the file doesn't.</summary>
    public static bool IsMislabeledAlpha(PixelFormat format, JpegXlHeader header) =>
        HighDynamicRange.IsPremultiplied(format) && !header.HasPremultipliedAlpha;

    /// <summary>
    /// The profile for the pixels after WIC's conversion, or null if they are sRGB or nothing is known about them: an ICC
    /// profile in the file is compressed in a way of its own, and the codec doesn't give it away.
    /// </summary>
    public static ColorContext? CreateProfile(JpegXlHeader header) =>
        GetColors(header) is var (name, primaries, white, curve) && IccProfile.CreateRgb(name, primaries, white, curve) is { } profile
            ? IccProfile.ToColorContext(profile)
            : null;

    private static (string Name, RgbPrimaries Primaries, Chromaticity White, double[] Curve)? GetColors(JpegXlHeader header)
    {
        // Linear values arrive as they are, and WIC's conversion encodes them.
        var curve = header.Transfer == JpegXlHeader.TransferLinear ? IccProfile.SrgbCurve : GetCurve(header);
        RgbPrimaries? primaries = header.Primaries switch
        {
            JpegXlHeader.PrimariesSrgb => RgbPrimaries.Srgb,
            JpegXlHeader.PrimariesP3 => RgbPrimaries.P3,
            JpegXlHeader.PrimariesBt2020 => RgbPrimaries.Bt2020,
            _ => header.CustomPrimaries,
        };
        // Gray is the same with any white.
        var white = header.IsGray ? Chromaticity.D65 : header.White;
        bool d65 = white == Chromaticity.D65, srgbCurve = curve == IccProfile.SrgbCurve;
        if (curve is null || primaries is not { } values || (values == RgbPrimaries.Srgb && d65 && srgbCurve))
            return null;

        string name = header.Primaries switch
        {
            JpegXlHeader.PrimariesP3 when d65 && srgbCurve => "Display P3",
            JpegXlHeader.PrimariesBt2020 when d65 => "BT.2020",
            _ => "RGB",
        };
        return (name, values, white, curve);
    }

    /// <summary>The curve from the stored values to light, or null if the header doesn't tell it.</summary>
    private static double[]? GetCurve(JpegXlHeader header) => header.Transfer switch
    {
        JpegXlHeader.TransferSrgb => IccProfile.SrgbCurve,
        JpegXlHeader.TransferLinear => [1],
        JpegXlHeader.TransferBt709 => IccProfile.Bt709Curve,
        JpegXlHeader.TransferDci => [2.6],
        0 when header.Gamma > 0 => [1 / header.Gamma],
        _ => null,
    };

    /// <summary>
    /// A grayscale image in a format where WIC takes the values for encoded ones: in sRGB if the header tells the curve, or else
    /// as stored, to be converted with the profile from the codec.
    /// </summary>
    public static BitmapSource ReadGray(BitmapSource frame, JpegXlHeader header)
    {
        var curve = GetCurve(header);
        var toSrgb = curve is null || curve == IccProfile.SrgbCurve ? null : new ushort[ushort.MaxValue + 1];
        for (int i = 0; i < toSrgb?.Length; i++)
            toSrgb[i] = ToUInt16(HighDynamicRange.EncodeSrgb(IccProfile.Decode(curve!, (double)i / ushort.MaxValue)));

        int width = frame.PixelWidth, height = frame.PixelHeight;
        var pixels = new ushort[width * height];
        frame.CopyPixels(pixels, width * sizeof(ushort), 0);
        for (int i = 0; i < pixels.Length; i++)
        {
            ushort value = ToUInt16((double)BitConverter.UInt16BitsToHalf(pixels[i]));
            pixels[i] = toSrgb is null ? value : toSrgb[value];
        }
        return BitmapSource.Create(width, height, 96, 96, PixelFormats.Gray16, null, pixels, width * sizeof(ushort));

        static ushort ToUInt16(double value) => (ushort)(Math.Clamp(value, 0, 1) * ushort.MaxValue + 0.5);
    }

    /// <summary>WIC's conversion to 8 bits without the division by the alpha.</summary>
    public static ImageBuffer ReadStraightAlpha(BitmapSource frame)
    {
        var image = new ImageBuffer(frame.PixelWidth, frame.PixelHeight);
        HighDynamicRange.ReadStrips(frame, PixelFormats.Prgba128Float, (strip, offset) =>
        {
            int rows = strip.Length / image.Width, stride = image.Width * 16;
            BitmapSource renamed;
            unsafe
            {
                fixed (void* pixels = strip)
                    renamed = BitmapSource.Create(image.Width, rows, 96, 96, PixelFormats.Rgba128Float, null, (nint)pixels, rows * stride, stride);
            }
            new FormatConvertedBitmap(renamed, PixelFormats.Bgra32, null, 0)
                .CopyPixels(new Int32Rect(0, 0, image.Width, rows), image.Pixels, image.Stride, offset * ImageBuffer.BytesPerPixel);
        });
        return image;
    }
}
