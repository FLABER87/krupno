using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Krupno.Core.Imaging;

namespace Krupno.Core.Tests;

/// <summary>
/// SDR images from the JPEG XL codec of Windows with more than 8 bits per channel. The codec may be missing (see
/// <see cref="JpegXlTests"/>), so the tests make what it gives, as measured with version 1.2.73 on Windows 11 25H2: the stored
/// values through the curve of sRGB in 64bppRGBHalf without a profile, in 64bppPRGBAHalf (though not premultiplied) if there is
/// transparency, and the bare values of a grayscale image in 16bppGrayHalf with a grayscale profile. A file with 32-bit
/// floating-point numbers gives the same in the formats with 32 bits. Linear values don't go through the curve.
/// </summary>
public sealed class JpegXlColorsTests : IDisposable
{
    private const uint Srgb = JpegXlHeader.PrimariesSrgb, P3 = JpegXlHeader.PrimariesP3, Bt2020 = JpegXlHeader.PrimariesBt2020;
    private const uint SrgbCurve = JpegXlHeader.TransferSrgb, Bt709Curve = JpegXlHeader.TransferBt709, Linear = JpegXlHeader.TransferLinear;

    private static readonly PixelFormat RgbHalf = CreateFormat(new Guid("6fddc324-4e03-4bfe-b185-3d77768dc942"));
    private static readonly PixelFormat PremultipliedHalf = CreateFormat(new Guid("58ad26c2-c623-4d9d-b320-387e49f8c442"));
    private static readonly PixelFormat GrayHalf = CreateFormat(new Guid("6fddc324-4e03-4bfe-b185-3d77768dc93e"));

    /// <summary>Linear sRGB to the linear colors of other primaries, row by row.</summary>
    private static readonly double[] ToBt2020 = [0.627404, 0.329283, 0.043313, 0.069097, 0.919540, 0.011362, 0.016391, 0.088013, 0.895595];
    private static readonly double[] ToP3 = [0.822462, 0.177538, 0, 0.033194, 0.966806, 0, 0.017083, 0.072397, 0.910520];

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"krupno-jxl-{Guid.NewGuid():N}");

    public JpegXlColorsTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern PixelFormat CreateFormat(Guid guid);

    private static double DecodeSrgb(double value) => value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);

    private static double Encode(double light, uint transfer) => transfer switch
    {
        Bt709Curve => light < 0.018 ? 4.5 * light : 1.099 * Math.Pow(light, 0.45) - 0.099,
        Linear => light,
        _ => light <= 0.0031308 ? light * 12.92 : 1.055 * Math.Pow(light, 1 / 2.4) - 0.055,
    };

    /// <summary>Every level of gray, then pale and saturated colors.</summary>
    private static ImageBuffer Reference()
    {
        byte[][] colors =
        [
            [230, 20, 20], [20, 230, 20], [20, 20, 230], [230, 230, 20], [20, 230, 230], [230, 20, 230], [200, 100, 50], [50, 100, 200],
            [226, 180, 152], [141, 85, 36], [255, 219, 172], [90, 120, 60], [135, 180, 220], [60, 40, 30], [180, 150, 200], [110, 110, 90],
        ];
        var image = TestImages.Fill(256 + colors.Length, 1, 0, 0, 0);
        for (int x = 0; x < image.Width; x++)
        {
            byte[] color = x < 256 ? [(byte)x, (byte)x, (byte)x] : colors[x - 256];
            (image.Pixels[x * 4 + 2], image.Pixels[x * 4 + 1], image.Pixels[x * 4]) = (color[0], color[1], color[2]);
        }
        return image;
    }

    /// <summary>The values a file with these colors holds, as 0..1 in the order of BGRA.</summary>
    private static double[] Store(ImageBuffer image, uint primaries, uint transfer)
    {
        double[]? matrix = primaries switch { P3 => ToP3, Bt2020 => ToBt2020, _ => null };
        var stored = new double[image.Pixels.Length];
        for (int i = 0; i < stored.Length; i += 4)
        {
            double[] light = [DecodeSrgb(image.Pixels[i + 2] / 255.0), DecodeSrgb(image.Pixels[i + 1] / 255.0), DecodeSrgb(image.Pixels[i] / 255.0)];
            for (int channel = 0; channel < 3; channel++)
            {
                double value = matrix is null ? light[channel]
                    : matrix[channel * 3] * light[0] + matrix[channel * 3 + 1] * light[1] + matrix[channel * 3 + 2] * light[2];
                stored[i + 2 - channel] = Encode(value, transfer);
            }
            stored[i + 3] = image.Pixels[i + 3] / 255.0;
        }
        return stored;
    }

    private static ImageBuffer ToLevels(double[] stored)
    {
        var image = new ImageBuffer(stored.Length / 4, 1);
        for (int i = 0; i < stored.Length; i++)
            image.Pixels[i] = (byte)Math.Round(stored[i] * 255);
        return image;
    }

    private static BitmapFrame Frame<T>(T[] values, int width, PixelFormat format, ColorContext? profile = null) where T : struct
    {
        byte[] bytes = MemoryMarshal.AsBytes<T>(values).ToArray();
        return BitmapFrame.Create(BitmapSource.Create(width, 1, 96, 96, format, null, bytes, bytes.Length), null, null,
            profile is null ? null : new ReadOnlyCollection<ColorContext>([profile]));
    }

    private static BitmapFrame LikeCodec(double[] stored, bool alpha = false, ColorContext? profile = null)
    {
        var values = new Half[stored.Length];
        for (int i = 0; i < values.Length; i += 4)
        {
            for (int channel = 0; channel < 3; channel++)
                values[i + channel] = (Half)DecodeSrgb(stored[i + 2 - channel]);
            values[i + 3] = (Half)stored[i + 3];
        }
        return Frame(values, stored.Length / 4, alpha ? PremultipliedHalf : RgbHalf, profile);
    }

    private static BitmapFrame GrayLikeCodec(double[] stored, double[] curve, bool half = true)
    {
        var values = stored.Where((_, i) => i % 4 == 1).ToArray();
        return half
            ? Frame(Array.ConvertAll(values, value => (Half)value), values.Length, GrayHalf, GrayProfile(curve))
            : Frame(Array.ConvertAll(values, value => (float)value), values.Length, PixelFormats.Gray32Float, GrayProfile(curve));
    }

    /// <summary>A grayscale profile: an RGB one renamed, its red curve being the curve of gray.</summary>
    private static ColorContext GrayProfile(double[] curve)
    {
        byte[] profile = IccProfile.CreateRgb("Gray", RgbPrimaries.Srgb, Chromaticity.D65, curve)!;
        "GRAY"u8.CopyTo(profile.AsSpan(16));
        "kTRC"u8.CopyTo(profile.AsSpan(profile.AsSpan().IndexOf("rTRC"u8)));
        return IccProfile.ToColorContext(profile);
    }

    private static byte[] Bytes(ColorContext profile)
    {
        using var stream = profile.OpenProfileStream();
        var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static ImageBuffer ToImage(BitmapSource bitmap)
    {
        var image = new ImageBuffer(bitmap.PixelWidth, bitmap.PixelHeight);
        new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0).CopyPixels(image.Pixels, image.Stride, 0);
        return image;
    }

    private static void AssertClose(ImageBuffer expected, ImageBuffer actual, int tolerance)
    {
        Assert.Equal((expected.Width, expected.Height), (actual.Width, actual.Height));
        for (int i = 0; i < expected.Pixels.Length; i++)
        {
            if (Math.Abs(expected.Pixels[i] - actual.Pixels[i]) > tolerance)
                Assert.Fail($"Pixel {i / 4}, channel {i % 4}: {actual.Pixels[i]}, expected {expected.Pixels[i]}");
        }
    }

    /// <summary>The start of files written by libjxl through FFmpeg.</summary>
    [Fact]
    public void HeaderTellsCustomColors()
    {
        // The primaries of BT.470 BG and a gamma of 2.2.
        var header = Read("/wrf8QOQIADiBCKhQLMh4JMAPkmAqfN1qygCCAIBAOwDSzhp");
        Assert.Equal((0u, JpegXlHeader.PrimariesCustom, Chromaticity.D65), (header.Transfer, header.Primaries, header.White));
        Assert.Equal(new RgbPrimaries(new(0.64, 0.33), new(0.29, 0.60), new(0.15, 0.06)), header.CustomPrimaries);
        Assert.Equal(1 / 2.2, header.Gamma, 1e-6);

        // The same primaries as in Display P3, but with the white of cinemas.
        header = Read("/wrf8QNgmtwICAIBAOQDSzhpmMqD+ykM3q+gYAKAexiDGBWl");
        Assert.Equal((SrgbCurve, P3, new Chromaticity(0.314, 0.351)), (header.Transfer, header.Primaries, header.White));

        static JpegXlHeader Read(string start) => JpegXlHeader.Read(new MemoryStream(Convert.FromBase64String(start)))!;
    }

    [Theory]
    [InlineData(SrgbCurve, true, 0)]
    [InlineData(Bt709Curve, true, 1)]
    [InlineData(Linear, true, 1)]
    [InlineData(SrgbCurve, false, 0)]
    [InlineData(Linear, false, 1)]
    public void GrayscaleIsNotEncodedTwice(uint transfer, bool half, int tolerance)
    {
        var reference = new ImageBuffer(256, 1);
        for (int i = 0; i < reference.Pixels.Length; i++)
            reference.Pixels[i] = i % 4 == 3 ? (byte)255 : (byte)(i / 4);
        var header = new JpegXlHeader { Transfer = transfer, IsGray = true };
        // Whatever the profile says, the header knows the curve better.
        var frame = GrayLikeCodec(Store(reference, Srgb, transfer), IccProfile.SrgbCurve, half);

        var (image, profiles) = ImageCodec.DecodeFrame(frame, header);
        AssertClose(reference, image, tolerance);
        Assert.Null(profiles);
        Assert.False(JpegXlColors.IsLinearSrgb(frame.Format, header));
    }

    /// <summary>An ICC profile in the file, which the header only mentions, comes from the codec with a grayscale image.</summary>
    [Fact]
    public void GrayscaleIsConvertedWithItsProfile()
    {
        var reference = TestImages.Fill(8, 1, 100, 100, 100);
        double stored = Math.Pow(DecodeSrgb(100 / 255.0), 1 / 1.8);
        var frame = GrayLikeCodec([.. Enumerable.Repeat(stored, 8 * 4)], [1.8]);
        AssertClose(reference, ImageCodec.DecodeFrame(frame, new JpegXlHeader { IsGray = true }).Image, 1);
    }

    [Theory]
    [InlineData(P3, SrgbCurve, "Display P3")]
    [InlineData(Bt2020, Bt709Curve, "BT.2020")]
    [InlineData(Bt2020, SrgbCurve, "BT.2020")]
    [InlineData(Srgb, Bt709Curve, "RGB")]
    public void OtherColorsGetAProfile(uint primaries, uint transfer, string name)
    {
        var reference = Reference();
        var header = new JpegXlHeader { Transfer = transfer, Primaries = primaries };
        double[] stored = Store(reference, primaries, transfer);
        var frame = LikeCodec(stored);
        Assert.False(JpegXlColors.IsLinearSrgb(frame.Format, header));

        byte[] profile = AssertGetsProfile(reference, stored, header);
        Assert.True(profile.AsSpan().IndexOf(Encoding.BigEndianUnicode.GetBytes(name)) > 0);
    }

    /// <summary>Checks the pixels, the preview, the thumbnail and the results of such a file, and returns its profile.</summary>
    private byte[] AssertGetsProfile(ImageBuffer reference, double[] stored, JpegXlHeader header)
    {
        var (image, profiles) = ImageCodec.DecodeFrame(LikeCodec(stored), header);
        AssertClose(ToLevels(stored), image, 1);
        byte[] profile = Bytes(Assert.Single(profiles!));

        // The preview shows the colors as they were, up to the precision of WIC (3 levels in the dark for any profile) and of
        // 8 bits per channel: one level of a dark color in BT.709, or of a dark channel next to a bright one in a wide gamut, is
        // several levels of sRGB. Without the profile the colors are off by more than that.
        var source = new LoadedImage { Image = image, ColorContexts = profiles };
        var preview = ToImage(ImageCodec.ToBitmapSource(image, source));
        AssertClose(OnlyGray(reference), OnlyGray(preview), 5);
        AssertClose(reference, preview, 12);
        Assert.Contains(reference.Pixels.Zip(image.Pixels), pair => Math.Abs(pair.First - pair.Second) > 12);
        Assert.Null(TestImages.Difference(preview, ToImage(ImageCodec.ToThumbnail(image, profiles, image.Height))));

        // The result carries the profile, except for BMP, which is converted.
        foreach (var format in (ImageFileFormat[])[ImageFileFormat.Png, ImageFileFormat.Tiff, ImageFileFormat.Jpeg])
        {
            string path = Path.Combine(_root, "result" + ImageCodec.GetExtension(format));
            ImageCodec.Save(image, path, format, new SaveOptions { Source = source });
            var saved = ImageCodec.Load(path);
            Assert.Equal(profile, Bytes(saved.ColorContexts![0]));
            if (format != ImageFileFormat.Jpeg)
                Assert.Null(TestImages.Difference(image, saved.Image));
        }
        string bmp = Path.Combine(_root, "result.bmp");
        ImageCodec.Save(image, bmp, ImageFileFormat.Bmp, new SaveOptions { Source = source });
        AssertClose(preview, ImageCodec.Load(bmp).Image, 1);
        return profile;

        static ImageBuffer OnlyGray(ImageBuffer image)
        {
            var gray = new ImageBuffer(256, 1);
            image.Pixels.AsSpan(0, gray.Pixels.Length).CopyTo(gray.Pixels);
            return gray;
        }
    }

    /// <summary>
    /// The starts of files with the same ICC profile. The first one is by libjxl (through FFmpeg), which uses only a part of what
    /// the format has for profiles. The others, by an encoder that chose at random, use the rest; libjxl reads them as well.
    /// </summary>
    private static readonly string[] StartsWithProfile =
    [
        "/wpH8APCXYKEA2RDtpcKxX13R4UW/o6WcOTvW2Ex3wN2Psd2Psuj0Wi09BYBHAQA/qv2PAAAAAAAAAAAAAAAACBlKgAAzzBuJouWQ6XMHPpA4Mh5YyYNmxJS" +
        "pgLwDONm8ms5Q4aDqL1WDzq9Rgf1cr2//vvvvziiNEhjRxlVx6HDbEwpsjtffGLGpPKemCZjp1BG2QA=",
        "/wpH8APCqUL/EPAQgAQEGQCACQCUMxNADIZiDIZiMBqjyILneTxfUJL7MQjcZ6tdj4keKoF8AKmPEGUz47BWa+2ejAOUKauGM4o7X141WPgsLWHJZCj3qLCY" +
        "c4E3Z8irB8c52wEsBAC+qzbGn4tM2dzYHR0cTSVALSohDMglKvOCyDFjY5FLw8JkfKgCqEYVpKndTUfTw8cpQwf3llY2mmHT5xkscFbbuEG9bO+v//77L64U" +
        "DXKxpTU6XbBkaQuARYvrxS2H7C5wwuRC8McvMyYn7ynTMt4UyqgN",
        "/wpH8APC8wIDIA4MHxi2wRJlnd/KmDTV0wPZCperlNkOiW7OFRhygWBNQRQsuE4z3iDxCyR+G+ecD/0QyvfBdCLcgLU26gNQOMTzyOIeNuG2CzebJIQTbWaK" +
        "UCSBTRNEmyn6/+CEG+BhdUg3t/Dy8/6SH6Ig2BQx5AGWJEEbw/uS1UxIRrbPWgZg00u69bcqafLofWCmpWdAyuUFrQnTrB1Oyi5Ko6pK8xBrtUQ5XFm+omwR" +
        "fwDQCQBsUwsBAAAAAAAAAAAAAADAu1G2v23ZJnGmVFnS2Vu+U0/YgfuFT8G8bU4+3xNjHvydO0OZ16mtCvtpfcLif5FVqpls+DMsuIkuyx2iYf3B114cTauF" +
        "+sqMq44Id2dY7NLcBvgzYpbHmbO6LbKWUnf9yJ2DXG6A6wYkPmJIf77UDgDzGdNIkey/SjkIrMZSU0blJ0YybAoxsAE=",
        "/wpH8AMSZbMEBp8fOqirXjN2Tqhyov4urqTIuBoR0vUcXU+4vxudV7cUsfXLenOfKBwC4AKcC4DANI7ZTQJhDDYXtpcFM9O8a8Z10CephY2yP93aUcbAMPLE" +
        "TkdpRTbSMcZIU2INMQaD7LDL4bDtKmCb+w4xxhijGiXahpSkEs8npU66Sl/tpAB4lFShVnuYiHY+CnjUK2CwgT+vMIKCwBhc95kGHvLB0dVgGwsyafNwakgv" +
        "OGXDR2cTGRzSMMqE5iYiuuqtmS5J56ZWbgK/G+x0Mr/+P55UVeanC1Wdi7SJNdk+ddrrEBlESvu/XuGd97vatY7MToJmD4CthyqqBW+clX+mr///j4tyKSCm" +
        "CjDp5LKImbHh+C/ZfT4RIXgzsehkUBO3mXJ35RI=",
        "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" +
        "wU7QgRM=",
        "/wpH8APCtcITABKUuv2Agr57muWRpQJAmDJdomRgc9nDQfqeJoC6GZhr+gqaERzIOfJ+xIEtRKO42vdJqPAMlTDk5FBuaVIopg6gJzX2wg8MvE6u8aya8Npm" +
        "1cya+QGalrpWTsAgMcwUljgjTQDDKOOLJqbIYmkra+34lekE/HfmAw4EgpiZWsDJyL3W01+ly147FeRLy+vr379/cTvHkkqDVFgotLITu2QHBcNEF5KsTthQ" +
        "2fDmfMCrqQmZ90RdM5hJlFpu",
        "/wpHBPyAwN8CAAAAwK1CEfAIgD8CsdECAIEAmAAoYykBAJgA8JCsAPDfVPSppg0NzRCcoUMHQwsphULBGQqlU7eubcBOJhNsCDiJcZL93zzOm2yLEHFRPBYq" +
        "3C0kvNxaMFMoJkqInUBHAD6C93SjkWqcd9eQzoKHcr/889NHP3vin5IjJxIaWg5UbKkpd/V5c4H0rk9/vPMWZvkqGZ61ax3ss/Q9C8YW6IVv++y3335x4fmv" +
        "gWDYAsbqwl+vnzCdgEjrmqIt+nnk326qCpTbBJMcYqE+XQM=",
        "/wpHBPyAwN8CAAAAwL3CIQADBEFgZ0NVayAGT7yLMcabzTAoAMDjMRWA66G/gsJtJyiBJHgWSIUJEZhgMWY4xQaJIFHPPqshm0oO41ezWDZhDPQY9GEk2ivU" +
        "Ju5lqyOHY0PNILtJNlnWtSEaYFZ4n/2zA+QsFJHNFVFdxdVp9qm2PTzof02ZF4lJQ3DfgZRNudl0RxjeyiUNv6kLVzkyMW6SB6ZgYG1v4cD7w4HgjyDVAXcp" +
        "3F1I6G6eMuiGW9+Wi/kYNuD+D9giDA==",
    ];

    /// <summary>The start of a lossless file with the profile, stored the simplest way: each byte of it takes eight bits.</summary>
    private static byte[] StartWithProfile(byte[] profile, bool gray = false, bool xyb = false)
    {
        // The header of the profile is the difference from a typical one, and a command copies the rest.
        var typical = new byte[128];
        BinaryPrimitives.WriteInt32BigEndian(typical, profile.Length);
        typical[8] = 4;
        "mntrRGB XYZ "u8.CopyTo(typical.AsSpan(12));
        "acsp"u8.CopyTo(typical.AsSpan(36));
        new byte[] { 0xF6, 0xD6, 0, 1, 0, 0, 0, 0, 0xD3, 0x2D }.CopyTo(typical, 70);
        byte[] commands = [0, 1, .. Number(profile.Length - typical.Length)];
        byte[] stored =
        [
            .. Number(profile.Length), .. Number(commands.Length), .. commands,
            .. typical.Select((value, i) => (byte)(profile[i] - value)), .. profile[typical.Length..],
        ];

        var bits = new List<bool>();
        Write(16, 0x0AFF);
        Write(9, 0b001_00000_1); // 8x8.
        Write(3, 0); // Not all of the metadata is default, no extra fields, integers
        Write(8, 15 << 2 | 3); // of 16 bits.
        Write(3, 0); // No extra channels.
        Write(1, xyb ? 1 : 0);
        Write(2, 0b10); // Not the default colors, a profile.
        Write(2, gray ? 1 : 0);
        Write(2, 0); // No extensions.
        Write(1, 1); // The default filters.

        Write(14, 3 | (stored.Length & 0xFFF) << 2); // The size: 12 bits, then 8 more at a time.
        for (int rest = stored.Length >> 12; rest > 0; rest >>= 8)
            Write(9, 1 | (rest & 0xFF) << 1);
        Write(1, 0);
        Write(1, 0); // No repetitions.
        Write(3, 1); // One code for all the contexts,
        Write(1, 1); // a prefix code.
        Write(12, 8); // A number below 2^8 is stored as it is.
        Write(12, 127 << 5 | 7 << 1 | 1); // 256 symbols, and all their codes have 8 bits: the only length that occurs.
        Write(2, 0);
        for (int i = 0; i < 18; i++)
            Write(2, i == 10 ? 2 : 0);
        foreach (byte value in stored)
        {
            for (int i = 7; i >= 0; i--)
                Write(1, value >> i & 1);
        }
        var bytes = new byte[(bits.Count + 7) / 8];
        for (int i = 0; i < bits.Count; i++)
            bytes[i / 8] |= (byte)((bits[i] ? 1 : 0) << i % 8);
        return bytes;

        void Write(int count, int value)
        {
            for (int i = 0; i < count; i++)
                bits.Add((value >> i & 1) != 0);
        }
        static IEnumerable<byte> Number(int value)
        {
            for (; value > 127; value >>= 7)
                yield return (byte)(value & 127 | 128);
            yield return (byte)value;
        }
    }

    /// <summary>The codestream in a container: whole, or in parts cut at these places, with another box after each.</summary>
    private static byte[] InContainer(byte[] codestream, params int[] cuts)
    {
        var file = new List<byte>([0, 0, 0, 12, .. "JXL "u8, 0x0D, 0x0A, 0x87, 0x0A]);
        Add("ftyp"u8, [.. "jxl \0\0\0\0jxl "u8]);
        if (cuts.Length == 0)
            Add("jxlc"u8, codestream);
        for (int i = 0; i <= cuts.Length && cuts.Length > 0; i++)
        {
            int start = i == 0 ? 0 : cuts[i - 1], end = i == cuts.Length ? codestream.Length : cuts[i];
            Add("jxlp"u8, [(byte)(i == cuts.Length ? 0x80 : 0), 0, 0, (byte)i, .. codestream[start..end]]);
            Add("xml "u8, [.. "<x/>"u8]);
        }
        return [.. file];

        void Add(ReadOnlySpan<byte> type, byte[] data)
        {
            var size = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(size, data.Length + 8);
            file.AddRange([.. size, .. type, .. data]);
        }
    }

    private static JpegXlHeader ReadHeader(byte[] file)
    {
        using var stream = new MemoryStream(file);
        var header = JpegXlHeader.Read(stream)!;
        Assert.Equal(0, stream.Position);
        return header;
    }

    [Fact]
    public void ProfileInTheFileIsReadExactly()
    {
        for (int i = 0; i < StartsWithProfile.Length; i++)
        {
            byte[] start = Convert.FromBase64String(StartsWithProfile[i]);
            foreach (byte[] file in (byte[][])[start, InContainer(start), InContainer(start, 1, 2, 2, 13, start.Length - 1)])
            {
                var header = ReadHeader(file);
                Assert.Null(header.Transfer);
                Assert.Equal((i, 440), (i, header.EmbeddedProfile?.Length));
                Assert.Equal("71DF35F573E1789EB0C3824C52D498A443CB0D1277EF4F331EBFBA2179F9D159",
                    Convert.ToHexString(SHA256.HashData(header.EmbeddedProfile!)));
            }
        }
    }

    [Fact]
    public void LargeProfileInTheFileIsReadExactly()
    {
        var noise = new byte[100_000];
        new Random(1).NextBytes(noise);
        byte[] profile = [.. IccProfile.CreateRgb("Large", RgbPrimaries.P3, Chromaticity.D65, IccProfile.SrgbCurve)!, .. noise];
        byte[] start = StartWithProfile(profile);
        Assert.Equal(profile, ReadHeader(start).EmbeddedProfile);
        Assert.Equal(profile, ReadHeader(InContainer(start)).EmbeddedProfile);
        Assert.Equal(profile, ReadHeader(InContainer(start, 40, 5000, 5001, 60_000)).EmbeddedProfile);
        // Larger than any real one.
        Assert.Null(ReadHeader(StartWithProfile([.. profile, .. new byte[16 << 20]])).EmbeddedProfile);
    }

    /// <summary>The header still tells the rest, and the image opens as one without a profile.</summary>
    [Fact]
    public void BrokenProfileInTheFileIsIgnored()
    {
        var random = new Random(1);
        foreach (string text in StartsWithProfile)
        {
            byte[] start = Convert.FromBase64String(text);
            byte[] profile = ReadHeader(start).EmbeddedProfile!;
            for (int length = 2; length < start.Length; length++)
                Assert.Null(ReadHeader(start[..length]).EmbeddedProfile);
            Assert.Null(ReadHeader(InContainer(start[..^1], 20, 100)).EmbeddedProfile);

            // Damaged data may still make up a profile, which only must not break anything.
            for (int i = 0; i < 500; i++)
            {
                byte[] damaged = [.. start];
                damaged[random.Next(2, damaged.Length)] ^= (byte)random.Next(1, 256);
                ReadHeader(damaged);
            }
            Assert.Equal(profile, ReadHeader(start).EmbeddedProfile);
        }
    }

    /// <summary>The codec converts lossy images to sRGB itself and gives the profile of grayscale ones.</summary>
    [Fact]
    public void ProfileOfALossyOrGrayscaleFileIsLeftToTheCodec()
    {
        byte[] profile = IccProfile.CreateRgb("Wide", RgbPrimaries.P3, Chromaticity.D65, IccProfile.SrgbCurve)!;
        Assert.Equal(profile, ReadHeader(StartWithProfile(profile)).EmbeddedProfile);
        Assert.Equal(new JpegXlHeader(), ReadHeader(StartWithProfile(profile, xyb: true)));
        Assert.Equal(new JpegXlHeader { IsGray = true }, ReadHeader(StartWithProfile(profile, gray: true)));
    }

    [Theory]
    [InlineData(P3, SrgbCurve)]
    [InlineData(Bt2020, Bt709Curve)]
    public void ProfileInTheFileGoesWithThePixels(uint primaries, uint transfer)
    {
        var reference = Reference();
        byte[] profile = IccProfile.CreateRgb("Embedded", primaries == P3 ? RgbPrimaries.P3 : RgbPrimaries.Bt2020, Chromaticity.D65,
            transfer == SrgbCurve ? IccProfile.SrgbCurve : IccProfile.Bt709Curve)!;
        var header = ReadHeader(StartWithProfile(profile));
        double[] stored = Store(reference, primaries, transfer);
        Assert.Equal(profile, AssertGetsProfile(reference, stored, header));
        Assert.False(JpegXlColors.IsLinearSrgb(RgbHalf, header));
        // The same with transparency.
        Assert.Equal(profile, Bytes(Assert.Single(ImageCodec.DecodeFrame(LikeCodec(stored, alpha: true), header).ColorContexts!)));
    }

    [Fact]
    public void UnusableProfileInTheFileChangesNothing()
    {
        var frame = LikeCodec(Store(Reference(), P3, SrgbCurve));
        var expected = ImageCodec.DecodeFrame(frame, new JpegXlHeader()).Image;
        byte[] profile = IccProfile.CreateRgb("Broken", RgbPrimaries.P3, Chromaticity.D65, IccProfile.SrgbCurve)!;
        byte[] cmyk = [.. profile];
        "CMYK"u8.CopyTo(cmyk.AsSpan(16));
        foreach (byte[] unusable in (byte[][])[[], profile[..100], new byte[1000], cmyk])
        {
            var (image, profiles) = ImageCodec.DecodeFrame(frame, new JpegXlHeader { EmbeddedProfile = unusable });
            Assert.Null(TestImages.Difference(expected, image));
            Assert.Null(profiles);
        }

        // Only the header is right: Windows can't apply such a profile, and the colors are shown as they are.
        var broken = ImageCodec.DecodeFrame(frame, new JpegXlHeader { EmbeddedProfile = [.. profile[..128], .. new byte[200]] });
        Assert.Null(TestImages.Difference(expected, broken.Image));
        var source = new LoadedImage { Image = broken.Image, ColorContexts = broken.ColorContexts };
        Assert.Null(TestImages.Difference(expected, ToImage(ImageCodec.ToBitmapSource(broken.Image, source))));
        string path = Path.Combine(_root, "broken.png");
        ImageCodec.Save(broken.Image, path, ImageFileFormat.Png, new SaveOptions { Source = source });
        Assert.Null(TestImages.Difference(expected, ImageCodec.Load(path).Image));
    }

    /// <summary>What the codec gave for (20, 230, 20) and (200, 100, 50) in Display P3 on Windows 11 25H2.</summary>
    [Fact]
    public void MeasuredDisplayP3IsRight()
    {
        Half[] values = [(Half)0.147, (Half)0.767, (Half)0.063, (Half)1, (Half)0.497, (Half)0.141, (Half)0.048, (Half)1];
        var (image, profiles) = ImageCodec.DecodeFrame(Frame(values, 2, RgbHalf), new JpegXlHeader { Transfer = SrgbCurve, Primaries = P3 });
        var preview = ToImage(ImageCodec.ToBitmapSource(image, new LoadedImage { Image = image, ColorContexts = profiles }));
        var expected = TestImages.Fill(2, 1, 20, 230, 20);
        (expected.Pixels[4], expected.Pixels[5], expected.Pixels[6]) = (50, 100, 200);
        AssertClose(expected, preview, 10);
    }

    [Theory]
    [InlineData(Srgb, SrgbCurve, false)]
    [InlineData(Srgb, SrgbCurve, true)]
    [InlineData(P3, SrgbCurve, false)]
    [InlineData(null, null, false)]
    public void TransparencyLeavesTheColorsAlone(uint? primaries, uint? transfer, bool gray)
    {
        var header = new JpegXlHeader { Transfer = transfer, Primaries = primaries ?? Srgb, IsGray = gray };
        var opaque = Reference();
        double[] stored = Store(opaque, primaries ?? Srgb, SrgbCurve);
        var expected = ImageCodec.DecodeFrame(LikeCodec(stored), header);
        foreach (byte alpha in (byte[])[255, 128, 1])
        {
            for (int i = 3; i < stored.Length; i += 4)
                (stored[i], expected.Image.Pixels[i]) = (alpha / 255.0, alpha);
            var frame = LikeCodec(stored, alpha: true);
            var (image, profiles) = ImageCodec.DecodeFrame(frame, header);
            Assert.Null(TestImages.Difference(expected.Image, image));
            Assert.Equal(expected.ColorContexts?.Select(Bytes), profiles?.Select(Bytes));
            Assert.False(JpegXlColors.IsLinearSrgb(frame.Format, header));
        }
    }

    /// <summary>The colors in the file may be multiplied by the alpha: the stored values, before the codec's curve.</summary>
    [Theory]
    [InlineData(255, 0)]
    [InlineData(128, 1)]
    [InlineData(25, 1)]
    public void MultipliedColorsAreDividedAsStored(byte alpha, int tolerance)
    {
        var header = new JpegXlHeader { Transfer = SrgbCurve, HasPremultipliedAlpha = true };
        var reference = Reference();
        for (int i = 3; i < reference.Pixels.Length; i += 4)
            reference.Pixels[i] = alpha;
        double[] stored = Store(reference, Srgb, SrgbCurve);
        for (int i = 0; i < stored.Length; i++)
            stored[i] *= i % 4 == 3 ? 1 : alpha / 255.0;
        var frame = LikeCodec(stored, alpha: true);
        Assert.False(JpegXlColors.IsLinearSrgb(frame.Format, header));
        AssertClose(reference, ImageCodec.DecodeFrame(frame, header).Image, tolerance);
    }

    /// <summary>Multiplied linear colors are what their format says, so WIC divides them right.</summary>
    [Fact]
    public void MultipliedLinearColorsAreLeftToWic()
    {
        var header = new JpegXlHeader { Transfer = Linear, HasPremultipliedAlpha = true };
        float light = (float)DecodeSrgb(100 / 255.0);
        var frame = Frame([light / 2, light / 2, light / 2, 0.5f], 1, PixelFormats.Prgba128Float);
        Assert.True(JpegXlColors.IsLinearSrgb(frame.Format, header));
        AssertClose(TestImages.Fill(1, 1, 100, 100, 100, 128), ImageCodec.DecodeFrame(frame, header).Image, 1);
    }

    /// <summary>More rows than go through the conversion at once, and the last strip is shorter.</summary>
    [Fact]
    public void LargeTransparentImageIsReadWhole()
    {
        const int width = 1000, height = 600;
        var reference = TestImages.Noise(width, height, alpha: true);
        var values = new Half[reference.Pixels.Length];
        for (int i = 0; i < values.Length; i += 4)
        {
            reference.Pixels[i + 3] |= 1;
            for (int channel = 0; channel < 3; channel++)
                values[i + channel] = (Half)DecodeSrgb(reference.Pixels[i + 2 - channel] / 255.0);
            values[i + 3] = (Half)(reference.Pixels[i + 3] / 255.0);
        }
        byte[] bytes = MemoryMarshal.AsBytes<Half>(values).ToArray();
        var bitmap = BitmapSource.Create(width, height, 96, 96, PremultipliedHalf, null, bytes, width * 8);
        Assert.Null(TestImages.Difference(reference, JpegXlColors.ReadWithAlpha(bitmap, new JpegXlHeader { Transfer = SrgbCurve })));
    }

    /// <summary>If the profile in the file is broken there is nothing to go by, so the values are taken for sRGB.</summary>
    [Theory]
    [InlineData(SrgbCurve)]
    [InlineData(Linear)]
    [InlineData(null)]
    public void SrgbGoesThroughWicAsItIs(uint? transfer)
    {
        var header = new JpegXlHeader { Transfer = transfer };
        // Every number of the format from 0 to 1, since WIC rounds in a way of its own.
        var values = Enumerable.Range(0, BitConverter.HalfToInt16Bits((Half)1) + 1)
            .SelectMany(i => Enumerable.Repeat(BitConverter.Int16BitsToHalf((short)i), 3).Append((Half)1)).ToArray();
        var frame = Frame(values, values.Length / 4, RgbHalf);
        var (image, profiles) = ImageCodec.DecodeFrame(frame, header);
        Assert.Null(TestImages.Difference(ToImage(frame), image));
        Assert.Null(profiles);
        Assert.True(JpegXlColors.IsLinearSrgb(frame.Format, header));
    }

    /// <summary>With 8 bits per channel the codec gives a profile and the pixels as stored, whatever the colors.</summary>
    [Fact]
    public void EightBitsPerChannelAreLeftAlone()
    {
        var reference = Reference();
        var profile = IccProfile.ToColorContext(IccProfile.CreateRgb("Codec", RgbPrimaries.P3, Chromaticity.D65, IccProfile.SrgbCurve)!);
        var bitmap = BitmapSource.Create(reference.Width, 1, 96, 96, PixelFormats.Bgra32, null, reference.Pixels, reference.Stride);
        var frame = BitmapFrame.Create(new FormatConvertedBitmap(bitmap, PixelFormats.Rgb24, null, 0), null, null, new([profile]));
        var (image, profiles) = ImageCodec.DecodeFrame(frame, new JpegXlHeader { Transfer = SrgbCurve, Primaries = P3 });
        Assert.Null(TestImages.Difference(reference, image));
        Assert.Equal(Bytes(profile), Bytes(Assert.Single(profiles!)));
    }

    [Fact]
    public void ProfileFromTheCodecComesFirst()
    {
        var profile = IccProfile.ToColorContext(IccProfile.CreateRgb("Codec", RgbPrimaries.P3, Chromaticity.D65, IccProfile.SrgbCurve)!);
        var frame = LikeCodec(Store(Reference(), P3, SrgbCurve), profile: profile);
        var profiles = ImageCodec.DecodeFrame(frame, new JpegXlHeader { Transfer = SrgbCurve, Primaries = P3 }).ColorContexts;
        Assert.Equal(Bytes(profile), Bytes(Assert.Single(profiles!)));
    }

    /// <summary>The numbers of the usual profiles of sRGB and Display P3: XYZ of red, green and blue, adapted to D50.</summary>
    [Fact]
    public void ProfileHoldsTheKnownColors()
    {
        Check(RgbPrimaries.Srgb, [0.4361, 0.2225, 0.0139, 0.3851, 0.7169, 0.0971, 0.1431, 0.0606, 0.7141]);
        Check(RgbPrimaries.P3, [0.5151, 0.2412, -0.0011, 0.2920, 0.6922, 0.0419, 0.1571, 0.0666, 0.7841]);

        static void Check(RgbPrimaries primaries, double[] expected)
        {
            byte[] profile = IccProfile.CreateRgb("Test", primaries, Chromaticity.D65, IccProfile.SrgbCurve)!;
            string[] tags = ["rXYZ", "gXYZ", "bXYZ"];
            for (int i = 0; i < expected.Length; i++)
            {
                int entry = profile.AsSpan().IndexOf(Encoding.ASCII.GetBytes(tags[i / 3]));
                int offset = ReadInt(entry + 4) + 8 + i % 3 * 4;
                Assert.Equal(expected[i], ReadInt(offset) / 65536.0, 2e-4);
            }
            int ReadInt(int offset) => System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(profile.AsSpan(offset));
        }
    }

    [Fact]
    public void ImpossibleColorsGetNoProfile()
    {
        var point = new Chromaticity(0.3, 0.3);
        RgbPrimaries[] broken = [new(point, point, point), new(new(0.64, 0), new(0.3, 0.6), new(0.15, 0.06)), default];
        foreach (var primaries in broken)
        {
            var header = new JpegXlHeader { Transfer = SrgbCurve, Primaries = JpegXlHeader.PrimariesCustom, CustomPrimaries = primaries };
            Assert.Null(JpegXlColors.CreateProfile(header));
        }
        Assert.Null(JpegXlColors.CreateProfile(new JpegXlHeader { Transfer = SrgbCurve, Primaries = P3, White = default }));
        // An exponent of zero, and colors only the codec knows.
        Assert.Null(JpegXlColors.CreateProfile(new JpegXlHeader { Transfer = 0, Primaries = P3 }));
        Assert.Null(JpegXlColors.CreateProfile(new JpegXlHeader { Primaries = P3 }));
    }
}
