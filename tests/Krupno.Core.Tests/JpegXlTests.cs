using System.Windows.Media.Imaging;
using Krupno.Core.Imaging;

namespace Krupno.Core.Tests;

/// <summary>
/// JPEG XL through the Microsoft Store's extension. The extension needs Windows 11 24H2, so where it isn't installed (CI) the
/// tests check the message about it instead of the pixels.
/// </summary>
public sealed class JpegXlTests : IDisposable
{
    /// <summary>
    /// A photo as cjxl repacks it from a JPEG taken with the camera turned: stored as 30×20, orientation 6 in the image data
    /// and once more in the EXIF. Shown as 20×30: blue and red at the top, white and green below.
    /// </summary>
    private static readonly byte[] Turned = Convert.FromBase64String(
        "AAAADEpYTCANCocKAAAAFGZ0eXBqeGwgAAAAAGp4bCAAAAAmRXhpZgAAAABJSSoACAAAAAEAEgEDAAEAAAAGAAAAAAAAAAAAAQtqeGxj/wqYQAvEBAgAAQDY" +
        "A0soNBae71H4UkFBQSlFIQI2ADBc1dJFxsbg1Z5RISXq7gJxBDi/jVn6B0e7P7C9+JnbkcvzOG6lVb2rjAMBGFzJBZhm+7lXjVPbGQjb+jz4z55Qg02VsSQN" +
        "vKVg3v0RcgX72Tu6qzgvjm9EzIzs0gw62Ku5Om77cFqwekxnnhAQCYMxtAjXUvUGfExOG7+0rqAoXwIWHSRGBA3XmOcWLUYKCziI8xFtNa0TQ4YQM8u59cFx" +
        "Ps2r1eBDj8h4xn2NGV0ER/YL7jCNKHm/zJQCsAOGmQXKtmGDTMavuQGOrebLVOC6vnV3ds4g/BTsccslMEjjOGhFAQ==");

    /// <summary>30×20 without a container: red and green at the top, blue and white below.</summary>
    private static readonly byte[] Codestream = Convert.FromBase64String(
        "/wqYQBAJCAABAIwASxiTjoODKVAgkJfbYVUXCAIgKyEgwO/93u/zHXufaw1kSwE=");

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"krupno-jxl-{Guid.NewGuid():N}");

    public JpegXlTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Write(string name, byte[] bytes)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary>Whether Windows has a codec for JPEG XL.</summary>
    private static bool HasCodec()
    {
        try
        {
            using var stream = new MemoryStream(Codestream);
            return BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames.Count > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void AssertColor(ImageBuffer image, int x, int y, byte b, byte g, byte r)
    {
        var pixel = image.Pixels.AsSpan(y * image.Stride + x * ImageBuffer.BytesPerPixel, 4);
        // The turned photo comes from a JPEG, so its colors are a level off.
        Assert.InRange(pixel[0], b - 3, b + 3);
        Assert.InRange(pixel[1], g - 3, g + 3);
        Assert.InRange(pixel[2], r - 3, r + 3);
        Assert.Equal(255, pixel[3]);
    }

    [Fact]
    public void IsAnInputFormat() => Assert.True(ImageCodec.IsSupportedInput(@"C:\photos\IMG_1.JXL"));

    [Fact]
    public void RecognizedByItsContent()
    {
        foreach (byte[] file in new[] { Turned, Codestream })
        {
            using var stream = new MemoryStream(file);
            Assert.True(ImageCodec.IsJpegXl(stream));
            Assert.Equal(0, stream.Position);
        }
        // A JPEG, a container cut short, and nothing.
        foreach (byte[] file in new byte[][] { [0xFF, 0xD8, 0xFF, 0xE0, 0, 16, 74, 70, 73, 70, 0, 1], Turned[..11], [0xFF], [] })
        {
            using var stream = new MemoryStream(file);
            Assert.False(ImageCodec.IsJpegXl(stream));
            Assert.Equal(0, stream.Position);
        }
    }

    [Fact]
    public void ExifOrientationIsIgnored()
    {
        var metadata = new BitmapMetadata("jpg");
        metadata.SetQuery("System.Photo.Orientation", (ushort)6);
        Assert.Equal(6, ImageCodec.ReadOrientation(metadata, jpegXl: false));
        Assert.Equal(1, ImageCodec.ReadOrientation(metadata, jpegXl: true));
    }

    [Fact]
    public void WithoutTheExtensionTheErrorSaysWhatItTakes()
    {
        Assert.SkipWhen(HasCodec(), "Windows has a JPEG XL codec here.");
        string path = Write("photo.jxl", Turned);
        string message = Assert.Throws<NotSupportedException>(() => ImageCodec.Load(path)).Message;
        Assert.Contains("photo.jxl", message);
        Assert.Contains("Windows 11 24H2", message);
        Assert.Contains("JPEG XL", message);
    }

    [Fact]
    public void WithTheExtensionTheImageIsReadUpright()
    {
        Assert.SkipUnless(HasCodec(), "Needs the JPEG XL Image Extension (Windows 11 24H2).");
        var plain = ImageCodec.Load(Write("plain.jxl", Codestream)).Image;
        Assert.Equal((30, 20), (plain.Width, plain.Height));
        AssertColor(plain, 2, 2, 0, 0, 255);
        AssertColor(plain, 27, 2, 0, 255, 0);
        AssertColor(plain, 2, 17, 255, 0, 0);

        string path = Write("turned.jxl", Turned);
        var turned = ImageCodec.Load(path).Image;
        Assert.Equal((20, 30), (turned.Width, turned.Height));
        AssertColor(turned, 2, 2, 255, 0, 0);
        AssertColor(turned, 17, 2, 0, 0, 255);
        AssertColor(turned, 17, 27, 0, 255, 0);

        var thumbnail = ImageCodec.LoadThumbnail(path, 15);
        Assert.Equal((10, 15), (thumbnail.PixelWidth, thumbnail.PixelHeight));
    }
}
