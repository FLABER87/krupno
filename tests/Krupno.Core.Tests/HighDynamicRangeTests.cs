using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Krupno.Core.Imaging;

namespace Krupno.Core.Tests;

/// <summary>
/// HDR images, which the codecs hand over as floating-point scRGB: 1.0 is 80 nits, and the white of an HDR image is 203. The
/// codec for JPEG XL isn't here (see <see cref="JpegXlTests"/>), but the built-in one for JPEG XR gives the same pixels.
/// </summary>
public sealed class HighDynamicRangeTests : IDisposable
{
    private const double HdrWhite = 203 / 80.0;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"krupno-hdr-{Guid.NewGuid():N}");

    public HighDynamicRangeTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>64bppRGBAHalf, which WPF has no name for.</summary>
    private static PixelFormat HalfFormat => CreateFormat(new Guid("6fddc324-4e03-4bfe-b185-3d77768dc93a"));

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

    private static bool IsHdr(BitmapSource bitmap, bool? header = null) =>
        HighDynamicRange.IsHdr(BitmapFrame.Create(bitmap), null, header);

    /// <summary>The start of files written by libjxl through FFmpeg.</summary>
    [Theory]
    [InlineData("/wrfQSQIAgEA7AJLOGiYwoN7", false)] // 8-bit sRGB.
    [InlineData("AAAADEpYTCANCocKAAAAFGZ0eXBqeGwgAAAAAGp4bCAAAAAJanhsbAoAAAEPanhsY/8K3/EDCQgCAQDsA0s4", false)] // 16-bit sRGB.
    [InlineData("/wrf8QOQyY0ICAEA1ANLOGmY", false)] // 16-bit Display P3.
    [InlineData("/wrf8QOQpwgIAgEA6ANLOGmY", false)] // 16-bit BT.2020 with the curve of BT.709.
    [InlineData("/wrf8QMUNwIIAgEABAJLOGmY", false)] // 16-bit grayscale.
    [InlineData("/wrfyQk5AIoWAQgIEAAMB0soJMZH", false)] // 32-bit floating-point, linear: 1.0 is its white.
    [InlineData("/wrf8QPC03KAAcO3LziCMsBscCaV", null)] // 16-bit with an ICC profile.
    [InlineData("AAAADEpYTCANCocKAAAAFGZ0eXBqeGwgAAAAAGp4bCAAAAAJanhsbAoAAAEPanhsY/8K3wX8AOTRIw4HAAAAgAgCAQDIA0s4", true)] // PQ, BT.2020.
    [InlineData("/wrfBfwk5NEjDgcAAACAACUIAIQOdz/I", true)] // The same, lossy and without a container.
    [InlineData("/wrfBfwAZNIjDgcAAACACAIBALQDSzg=", true)] // PQ, Display P3.
    [InlineData("/wrfBfwAFD3icAAAAAAICAIBALADSzg=", true)] // PQ, the primaries of sRGB.
    [InlineData("/wrfBfwARY84HAAAAAACCAIBAPwBSzg=", true)] // PQ, grayscale.
    [InlineData("/wrfBfwIfgDIo0ccDgAAAAABCAgQAHg=", true)] // PQ with transparency.
    [InlineData("AAAADEpYTCANCocKAAAAFGZ0eXBqeGwgAAAAAGp4bCAAAAAJanhsbAoAAAEWanhscAAAAAD/Ct8FxQD4AcijRxwOAAAAAAEI", true)] // PQ, animated, in parts.
    [InlineData("/wrfBfwA5BkI9BgAAAAAAggCAQD0A0s=", true)] // HLG, BT.2020.
    public void JpegXlHeaderTellsHdr(string start, bool? expected)
    {
        byte[] bytes = Convert.FromBase64String(start);
        using var stream = new MemoryStream(bytes);
        Assert.Equal(expected, JpegXlHeader.IsHdr(stream));
        Assert.Equal(0, stream.Position);

        // Cut short anywhere, the header either still says the same or says nothing.
        for (int length = 0; length < bytes.Length; length++)
        {
            using var part = new MemoryStream(bytes, 0, length);
            bool? hdr = JpegXlHeader.IsHdr(part);
            Assert.True(hdr is null || hdr == expected, $"{hdr} from {length} bytes");
            Assert.Equal(0, part.Position);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJ")] // A PNG.
    [InlineData("AAAADEpYTCANCocKAAAAAGp4bCAAAAAA/wrfBfwk5NEjDgcAAACAACUIAIQOdz/I")] // A box to the end of the file, then PQ.
    [InlineData("AAAADEpYTCANCocK/////2p4bCAAAAAA/wrfBfwk5NEjDgcAAACAACUIAIQOdz/I")] // A box longer than the file.
    [InlineData("AAAADEpYTCANCocKAAAAAWp4bCCAAAAAAAAAAP8K3wX8JOTRIw4HAAAAgAAlCACEDnc/yA==")] // A negative 64-bit length.
    public void BrokenJpegXlHeaderTellsNothing(string file)
    {
        using var stream = new MemoryStream(Convert.FromBase64String(file));
        Assert.Null(JpegXlHeader.IsHdr(stream));
        Assert.Equal(0, stream.Position);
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
        Assert.True(IsHdr(Fill(0.1f, 0.1f, 0.1f), header: true));
        Assert.False(IsHdr(Fill(5, 5, 5), header: false));
        // An integer format is never scRGB, whatever the header says.
        Assert.False(IsHdr(new FormatConvertedBitmap(Fill(5, 5, 5), PixelFormats.Bgra32, null, 0), header: true));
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
