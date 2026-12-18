using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Krupno.Core.Imaging;

namespace Krupno.Core.Tests;

/// <summary>
/// HDR images, which the codecs hand over as floating-point scRGB: 1.0 is 80 nits, and the white of an HDR image is 203. JPEG XR
/// has a codec in every Windows. The one for JPEG XL may be missing (see <see cref="JpegXlTests"/>), so the tests make what it gives.
/// </summary>
public sealed class HighDynamicRangeTests : IDisposable
{
    private const double HdrWhite = 203 / 80.0;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"krupno-hdr-{Guid.NewGuid():N}");

    public HighDynamicRangeTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>Formats WPF has no name for: 64bppRGBAHalf, 64bppPRGBAHalf and 16bppGrayHalf.</summary>
    private static PixelFormat HalfFormat => CreateFormat(new Guid("6fddc324-4e03-4bfe-b185-3d77768dc93a"));
    private static PixelFormat PremultipliedHalfFormat => CreateFormat(new Guid("58ad26c2-c623-4d9d-b320-387e49f8c442"));
    private static PixelFormat GrayHalfFormat => CreateFormat(new Guid("6fddc324-4e03-4bfe-b185-3d77768dc93e"));

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern PixelFormat CreateFormat(Guid guid);

    private static double ToLinear(byte level)
    {
        double value = level / 255.0;
        return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
    }

    /// <summary>Every level of gray and 31 rows of random colors, opaque except for the last row.</summary>
    private static ImageBuffer Reference()
    {
        var image = TestImages.Noise(256, 32);
        for (int x = 0; x < 256; x++)
        {
            image.Pixels.AsSpan(x * 4, 3).Fill((byte)x);
            image.Pixels[^(x * 4 + 1)] = (byte)x;
        }
        return image;
    }

    /// <summary>The image as a codec decodes it: linear RGBA with its white at <paramref name="white"/>.</summary>
    private static BitmapSource Linear(ImageBuffer image, double white, bool half = true)
    {
        var values = new float[image.Pixels.Length];
        for (int i = 0; i < values.Length; i += 4)
        {
            for (int channel = 0; channel < 3; channel++)
                values[i + channel] = (float)(ToLinear(image.Pixels[i + 2 - channel]) * white);
            values[i + 3] = image.Pixels[i + 3] / 255f;
        }
        return Linear(values, image.Width, image.Height, half);
    }

    private static BitmapSource Linear(float[] values, int width, int height, bool half = true)
    {
        Array pixels = half ? Array.ConvertAll(values, value => (Half)value) : values;
        int stride = width * 4 * (half ? 2 : 4);
        var bytes = new byte[stride * height];
        if (half)
            MemoryMarshal.AsBytes<Half>((Half[])pixels).CopyTo(bytes);
        else
            MemoryMarshal.AsBytes<float>((float[])pixels).CopyTo(bytes);
        return BitmapSource.Create(width, height, 96, 96, half ? HalfFormat : PixelFormats.Rgba128Float, null, bytes, stride);
    }

    private static BitmapSource Fill(float r, float g, float b) =>
        Linear(Enumerable.Repeat(new[] { r, g, b, 1 }, 16).SelectMany(pixel => pixel).ToArray(), 4, 4);

    private string Save(BitmapSource bitmap, string name)
    {
        var encoder = new WmpBitmapEncoder { Lossless = true };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        string path = Path.Combine(_root, name);
        using var stream = File.Create(path);
        encoder.Save(stream);
        return path;
    }

    private static ImageBuffer ToImage(BitmapSource bitmap)
    {
        var image = new ImageBuffer(bitmap.PixelWidth, bitmap.PixelHeight);
        new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0).CopyPixels(image.Pixels, image.Stride, 0);
        return image;
    }

    private static bool IsHdr(BitmapSource bitmap, JpegXlHeader? header = null) =>
        HighDynamicRange.IsHdr(BitmapFrame.Create(bitmap), null, header);

    private const uint Srgb = JpegXlHeader.PrimariesSrgb, Bt2020 = JpegXlHeader.PrimariesBt2020, P3 = JpegXlHeader.PrimariesP3;
    private const uint Pq = JpegXlHeader.TransferPq, Hlg = JpegXlHeader.TransferHlg;

    /// <summary>The start of files written by libjxl through FFmpeg.</summary>
    [Theory]
    [InlineData("/wrfQSQIAgEA7AJLOGiYwoN7", 13u, Srgb)] // 8-bit sRGB.
    [InlineData("AAAADEpYTCANCocKAAAAFGZ0eXBqeGwgAAAAAGp4bCAAAAAJanhsbAoAAAEPanhsY/8K3/EDCQgCAQDsA0s4", 13u, Srgb)] // 16-bit sRGB.
    [InlineData("/wrf8QOQyY0ICAEA1ANLOGmY", 13u, P3)] // 16-bit Display P3.
    [InlineData("/wrf8QOQpwgIAgEA6ANLOGmY", 1u, Bt2020)] // 16-bit BT.2020 with the curve of BT.709.
    [InlineData("/wrf8QMUNwIIAgEABAJLOGmY", 13u, Srgb, true)] // 16-bit grayscale.
    [InlineData("/wrfyQk5AIoWAQgIEAAMB0soJMZH", 8u, Srgb)] // 32-bit floating-point, linear: 1.0 is its white.
    [InlineData("/wrf8QPC03KAAcO3LziCMsBscCaV", null, Srgb)] // 16-bit with an ICC profile.
    [InlineData("AAAADEpYTCANCocKAAAAFGZ0eXBqeGwgAAAAAGp4bCAAAAAJanhsbAoAAAEPanhsY/8K3wX8AOTRIw4HAAAAgAgCAQDIA0s4", Pq, Bt2020)]
    [InlineData("/wrfBfwk5NEjDgcAAACAACUIAIQOdz/I", Pq, Bt2020)] // Lossy and without a container.
    [InlineData("/wrfBfwAZNIjDgcAAACACAIBALQDSzg=", Pq, P3)]
    [InlineData("/wrfBfwAFD3icAAAAAAICAIBALADSzg=", Pq, Srgb)]
    [InlineData("/wrfBfwARY84HAAAAAACCAIBAPwBSzg=", Pq, Srgb, true)]
    [InlineData("/wrfBfwIfgDIo0ccDgAAAAABCAgQAHg=", Pq, Bt2020)] // With transparency.
    [InlineData("AAAADEpYTCANCocKAAAAFGZ0eXBqeGwgAAAAAGp4bCAAAAAJanhsbAoAAAEWanhscAAAAAD/Ct8FxQD4AcijRxwOAAAAAAEI", Pq, Bt2020)] // Animated, in parts.
    [InlineData("/wrfBfwA5BkI9BgAAAAAAggCAQD0A0s=", Hlg, Bt2020)]
    public void JpegXlHeaderTellsTheColors(string start, uint? transfer, uint primaries, bool gray = false)
    {
        byte[] bytes = Convert.FromBase64String(start);
        using var stream = new MemoryStream(bytes);
        var expected = new JpegXlHeader { Transfer = transfer, Primaries = primaries, IsGray = gray };
        Assert.Equal(expected, JpegXlHeader.Read(stream));
        Assert.Equal(transfer is Pq or Hlg, expected.IsHdr);
        Assert.Equal(0, stream.Position);

        // Cut short anywhere, the header either still says the same or says nothing.
        for (int length = 12; length < bytes.Length; length++)
        {
            using var part = new MemoryStream(bytes, 0, length);
            var header = JpegXlHeader.Read(part);
            Assert.True(header == expected || header == new JpegXlHeader(), $"{header} from {length} bytes");
            Assert.Equal(0, part.Position);
        }
    }

    [Theory]
    [InlineData("AAAADEpYTCANCocKAAAAAGp4bCAAAAAA/wrfBfwk5NEjDgcAAACAACUIAIQOdz/I")] // A box to the end of the file, then PQ.
    [InlineData("AAAADEpYTCANCocK/////2p4bCAAAAAA/wrfBfwk5NEjDgcAAACAACUIAIQOdz/I")] // A box longer than the file.
    [InlineData("AAAADEpYTCANCocKAAAAAWp4bCCAAAAAAAAAAP8K3wX8JOTRIw4HAAAAgAAlCACEDnc/yA==")] // A negative 64-bit length.
    public void BrokenJpegXlHeaderTellsNothing(string file)
    {
        using var stream = new MemoryStream(Convert.FromBase64String(file));
        Assert.Equal(new JpegXlHeader(), JpegXlHeader.Read(stream));
        Assert.Equal(0, stream.Position);
    }

    [Theory]
    [InlineData("")]
    [InlineData("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJ")] // A PNG.
    public void OtherFilesHaveNoJpegXlHeader(string file)
    {
        using var stream = new MemoryStream(Convert.FromBase64String(file));
        Assert.Null(JpegXlHeader.Read(stream));
        Assert.Equal(0, stream.Position);
    }

    /// <summary>Linear sRGB to the linear colors of other primaries, row by row.</summary>
    private static readonly double[] ToBt2020 = [0.627404, 0.329283, 0.043313, 0.069097, 0.919540, 0.011362, 0.016391, 0.088013, 0.895595];
    private static readonly double[] ToP3 = [0.822462, 0.177538, 0, 0.033194, 0.966806, 0, 0.017083, 0.072397, 0.910520];
    private static readonly double[] FromBt2020 = [1.660491, -0.587641, -0.072850, -0.124550, 1.132900, -0.008349, -0.018151, -0.100579, 1.118730];

    private static double[] Multiply(double[] matrix, double[] color) =>
        [.. Enumerable.Range(0, 3).Select(row => matrix[row * 3] * color[0] + matrix[row * 3 + 1] * color[1] + matrix[row * 3 + 2] * color[2])];

    /// <summary>Linear colors with the white of HDR at 1.0 to the HLG signal of a 1000-nit display (ITU-R BT.2100).</summary>
    private static double[] EncodeHlg(double[] color, double luminance)
    {
        double gain = luminance <= 0 ? 0 : Math.Pow(luminance * 0.203, 1 / 1.2 - 1) * 0.203;
        return Array.ConvertAll(color, value => value * gain is var scene && scene <= 1 / 12.0
            ? Math.Sqrt(3 * Math.Max(scene, 0))
            : 0.17883277 * Math.Log(12 * scene - 0.28466892) + 0.55991073);
    }

    private static double EncodePq(double nits)
    {
        double power = Math.Pow(nits / 10000, 2610 / 16384.0);
        return Math.Pow((3424 / 4096.0 + 2413 / 128.0 * power) / (1 + 2392 / 128.0 * power), 2523 / 32.0);
    }

    /// <summary>
    /// The image as the codec for JPEG XL decodes it (measured with version 1.2.73): PQ goes to scRGB as if the primaries were
    /// those of BT.2020, HLG only through the curve of sRGB, and neither is done to a grayscale image.
    /// </summary>
    private static BitmapSource LikeJpegXlCodec(ImageBuffer image, uint transfer, uint primaries, bool gray = false, PixelFormat? format = null)
    {
        var values = new List<Half>();
        for (int i = 0; i < image.Pixels.Length; i += 4)
        {
            double[] color = [ToLinear(image.Pixels[i + 2]), ToLinear(image.Pixels[i + 1]), ToLinear(image.Pixels[i])];
            double luminance = 0.2126 * color[0] + 0.7152 * color[1] + 0.0722 * color[2];
            double[] stored = primaries == Bt2020 ? Multiply(ToBt2020, color) : primaries == P3 ? Multiply(ToP3, color) : color;
            if (gray)
            {
                values.Add((Half)(transfer == Pq ? EncodePq(color[1] * 203) : EncodeHlg(color, color[1])[1]));
                continue;
            }
            var decoded = transfer == Pq
                ? Array.ConvertAll(Multiply(FromBt2020, stored), value => value * HdrWhite)
                : Array.ConvertAll(EncodeHlg(stored, luminance), signal => signal <= 0.04045 ? signal / 12.92 : Math.Pow((signal + 0.055) / 1.055, 2.4));
            values.AddRange(decoded.Select(value => (Half)value));
            values.Add((Half)(image.Pixels[i + 3] / 255.0));
        }
        int stride = image.Width * (gray ? 2 : 8);
        return BitmapSource.Create(image.Width, image.Height, 96, 96, gray ? GrayHalfFormat : format ?? HalfFormat, null,
            MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(values)).ToArray(), stride);
    }

    private static void AssertClose(ImageBuffer expected, ImageBuffer actual, int tolerance)
    {
        Assert.Equal((expected.Width, expected.Height), (actual.Width, actual.Height));
        for (int i = 0; i < expected.Pixels.Length; i++)
        {
            if (Math.Abs(expected.Pixels[i] - actual.Pixels[i]) > tolerance)
                Assert.Fail($"Value {i}: {actual.Pixels[i]}, expected {expected.Pixels[i]}");
        }
    }

    [Theory]
    [InlineData(Pq, Bt2020)]
    [InlineData(Pq, P3)]
    [InlineData(Pq, Srgb)]
    [InlineData(Hlg, Bt2020)]
    [InlineData(Hlg, P3)]
    public void JpegXlIsReadAsItsSdrVersion(uint transfer, uint primaries)
    {
        var reference = Reference();
        var header = new JpegXlHeader { Transfer = transfer, Primaries = primaries };
        // HLG loses more on the way: the dark channel of a saturated color is the difference of two rounded numbers.
        int tolerance = transfer == Hlg ? 3 : 1;
        var bitmap = LikeJpegXlCodec(reference, transfer, primaries);
        Assert.True(IsHdr(bitmap, header));
        AssertClose(reference, HighDynamicRange.ToSdr(bitmap, header), tolerance);
        // With transparency the codec says the colors are premultiplied, but they aren't. WIC drops the color of the one fully
        // transparent pixel, which nobody sees.
        reference.Pixels.AsSpan(^4..).Clear();
        bitmap = LikeJpegXlCodec(reference, transfer, primaries, format: PremultipliedHalfFormat);
        Assert.True(IsHdr(bitmap, header));
        AssertClose(reference, HighDynamicRange.ToSdr(bitmap, header), tolerance);
    }

    [Theory]
    [InlineData(Pq)]
    [InlineData(Hlg)]
    public void GrayscaleJpegXlIsReadAsItsSdrVersion(uint transfer)
    {
        var reference = new ImageBuffer(256, 1);
        for (int x = 0; x < 256; x++)
        {
            reference.Pixels.AsSpan(x * 4, 3).Fill((byte)x);
            reference.Pixels[x * 4 + 3] = 255;
        }
        var header = new JpegXlHeader { Transfer = transfer, IsGray = true };
        var bitmap = LikeJpegXlCodec(reference, transfer, Srgb, gray: true);
        Assert.True(IsHdr(bitmap, header));
        AssertClose(reference, HighDynamicRange.ToSdr(bitmap, header), 1);
    }

    /// <summary>What the codec gave for a known color on Windows 11 25H2, to two or three decimals.</summary>
    [Theory]
    [InlineData(Pq, Bt2020, 1.47f, 0.32f, 0.08f, 200, 100, 50)]
    [InlineData(Pq, P3, 1.88f, 0.25f, 0.08f, 200, 100, 50)]
    [InlineData(Pq, P3, -0.08f, 0.33f, 1.49f, 50, 100, 200)]
    [InlineData(Pq, Srgb, 2.23f, 0.18f, 0.03f, 200, 100, 50)]
    [InlineData(Pq, Srgb, 0.21f, 1.22f, 1.90f, 135, 180, 220)]
    [InlineData(Hlg, Bt2020, 0.522f, 0.522f, 0.522f, 255, 255, 255)]
    [InlineData(Hlg, Bt2020, 0.188f, 0.188f, 0.188f, 128, 128, 128)]
    [InlineData(Hlg, Bt2020, 0.42f, 0.34f, 0.25f, 226, 180, 152)]
    public void MeasuredJpegXlColorsAreRight(uint transfer, uint primaries, float r, float g, float b, byte red, byte green, byte blue)
    {
        var header = new JpegXlHeader { Transfer = transfer, Primaries = primaries };
        var image = HighDynamicRange.ToSdr(Fill(r, g, b), header);
        AssertClose(TestImages.Fill(4, 4, blue, green, red), image, 4);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HdrIsReadAsItsSdrVersion(bool half)
    {
        var reference = Reference();
        string path = Save(Linear(reference, HdrWhite, half), "hdr.jxr");
        var loaded = ImageCodec.Load(path);
        Assert.Null(TestImages.Difference(reference, loaded.Image));
        Assert.Null(loaded.ColorContexts);
        Assert.Null(TestImages.Difference(reference, ToImage(ImageCodec.LoadThumbnail(path, reference.Height))));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SdrInTheSameFormatIsLeftAlone(bool half)
    {
        var reference = Reference();
        var bitmap = Linear(reference, 1, half);
        string path = Save(bitmap, "sdr.jxr");
        Assert.Null(TestImages.Difference(ToImage(bitmap), ImageCodec.Load(path).Image));
        Assert.Null(TestImages.Difference(ToImage(bitmap), ToImage(ImageCodec.LoadThumbnail(path, reference.Height))));
    }

    [Fact]
    public void BrighterThanWhiteIsWhite()
    {
        float[] nits = [203, 400, 1000, 10000];
        var values = nits.SelectMany(value => new[] { value / 80, value / 80, value / 80, 1 }).ToArray();
        var image = HighDynamicRange.ToSdr(Linear(values, nits.Length, 1));
        Assert.All(image.Pixels, level => Assert.Equal(255, level));
    }

    [Fact]
    public void OutOfRangeValuesAreClipped()
    {
        // A color outside sRGB has negative channels; the rest is what a broken file may hold.
        float[] values = [-0.5f, 203 / 80f, -0f, 1, float.NaN, float.PositiveInfinity, float.NegativeInfinity, 2];
        var image = HighDynamicRange.ToSdr(Linear(values, 2, 1, half: false));
        Assert.Equal([0, 255, 0, 255, 0, 255, 0, 255], image.Pixels);
    }

    [Fact]
    public void ThumbnailSeesASmallHighlight()
    {
        // One bright pixel makes a dark image HDR. Scaled down, it would be averaged out.
        var dark = TestImages.Fill(64, 64, 60, 60, 60);
        dark.Pixels.AsSpan((20 * 64 + 20) * 4, 4).Fill(255);
        string path = Save(Linear(dark, HdrWhite), "night.jxr");
        Assert.Null(TestImages.Difference(dark, ImageCodec.Load(path).Image));
        var thumbnail = ToImage(ImageCodec.LoadThumbnail(path, 8));
        Assert.Equal((8, 8), (thumbnail.Width, thumbnail.Height));
        Assert.Equal([60, 60, 60, 255], thumbnail.Pixels.AsSpan(^4..).ToArray());
    }

    [Fact]
    public void BrightnessCountsRatherThanSingleChannels()
    {
        Assert.False(IsHdr(Fill(1, 1, 1)));
        // The most saturated red and blue of BT.2020, as bright as an SDR image has them.
        Assert.False(IsHdr(Fill(1.66f, -0.12f, -0.02f)));
        Assert.False(IsHdr(Fill(-0.07f, -0.01f, 1.12f)));
        Assert.True(IsHdr(Fill((float)HdrWhite, (float)HdrWhite, (float)HdrWhite)));
    }

    [Fact]
    public void HeaderDecidesOverTheBrightness()
    {
        var hdr = new JpegXlHeader { Transfer = Pq, Primaries = Bt2020 };
        Assert.True(IsHdr(Fill(0.1f, 0.1f, 0.1f), hdr));
        Assert.False(IsHdr(Fill(5, 5, 5), new JpegXlHeader { Transfer = JpegXlHeader.TransferSrgb }));
        Assert.False(IsHdr(Fill(5, 5, 5), new JpegXlHeader()));
        // An integer format is never scRGB, whatever the header says.
        Assert.False(IsHdr(new FormatConvertedBitmap(Fill(5, 5, 5), PixelFormats.Bgra32, null, 0), hdr));
    }

    /// <summary>Photo editors write such files, with their white at 1.0 and highlights above it.</summary>
    [Fact]
    public void FloatingPointTiffKeepsItsWhite()
    {
        string path = Path.Combine(_root, "bright.tif");
        File.WriteAllBytes(path, FloatTiff([1, 1, 1, 1, 5, 5, 5, 1, 0.5f, 0.5f, 0.5f, 1]));
        using (var stream = File.OpenRead(path))
        {
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            Assert.True(HighDynamicRange.IsFloat(frame.Format), "The test needs a floating-point TIFF.");
        }
        Assert.Equal([255, 255, 255, 255, 255, 255, 255, 255, 188, 188, 188, 255], ImageCodec.Load(path).Image.Pixels);
    }

    /// <summary>A TIFF of one row of RGBA pixels, 32 bits per channel: WPF's encoder converts them to 16-bit integers.</summary>
    private static byte[] FloatTiff(float[] values)
    {
        const int entries = 11, ifd = 8, arrays = ifd + 2 + entries * 12 + 4, pixels = arrays + 16;
        var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("II*\0"u8);
        writer.Write(ifd);
        writer.Write((short)entries);
        Entry(256, 4, 1, values.Length / 4); // Width.
        Entry(257, 4, 1, 1); // Height.
        Entry(258, 3, 4, arrays); // Bits per channel.
        Entry(259, 3, 1, 1); // No compression.
        Entry(262, 3, 1, 2); // RGB.
        Entry(273, 4, 1, pixels);
        Entry(277, 3, 1, 4); // Channels.
        Entry(278, 4, 1, 1); // Rows per strip.
        Entry(279, 4, 1, values.Length * 4);
        Entry(338, 3, 1, 2); // The fourth channel is transparency.
        Entry(339, 3, 4, arrays + 8); // Floating point.
        writer.Write(0);
        foreach (short value in (short[])[32, 32, 32, 32, 3, 3, 3, 3])
            writer.Write(value);
        foreach (float value in values)
            writer.Write(value);
        return stream.ToArray();

        void Entry(short tag, short type, int count, int value)
        {
            writer.Write(tag);
            writer.Write(type);
            writer.Write(count);
            writer.Write(value);
        }
    }
}
