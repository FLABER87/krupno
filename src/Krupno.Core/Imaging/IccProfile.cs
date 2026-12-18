using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Krupno.Core.Imaging;

/// <summary>A color as CIE 1931 xy.</summary>
internal readonly record struct Chromaticity(double X, double Y)
{
    public static readonly Chromaticity D65 = new(0.3127, 0.3290);

    /// <summary>CIE XYZ with Y = 1.</summary>
    public Vector3 ToXyz() => new((float)(X / Y), 1, (float)((1 - X - Y) / Y));
}

internal readonly record struct RgbPrimaries(Chromaticity Red, Chromaticity Green, Chromaticity Blue)
{
    public static readonly RgbPrimaries Srgb = new(new(0.64, 0.33), new(0.30, 0.60), new(0.15, 0.06));
    public static readonly RgbPrimaries P3 = new(new(0.680, 0.320), new(0.265, 0.690), new(0.150, 0.060));
    public static readonly RgbPrimaries Bt2020 = new(new(0.708, 0.292), new(0.170, 0.797), new(0.131, 0.046));
}

/// <summary>Makes ICC profiles for images whose files describe their colors in another way, and gives profiles to WPF.</summary>
internal static class IccProfile
{
    /// <summary>The curves from stored values to light, as in an ICC parametric curve: g, a, b, c, d.</summary>
    public static readonly double[] SrgbCurve = [2.4, 1 / 1.055, 0.055 / 1.055, 1 / 12.92, 0.04045];
    public static readonly double[] Bt709Curve = [1 / 0.45, 1 / 1.099, 0.099 / 1.099, 1 / 4.5, 0.081];

    /// <summary>The light that a stored value stands for.</summary>
    public static double Decode(double[] curve, double value) => curve switch
    {
        [var gamma] => Math.Pow(value, gamma),
        [var gamma, var scale, var offset, _, var start] when value >= start => Math.Pow(scale * value + offset, gamma),
        _ => curve[3] * value,
    };

    /// <summary>The white that ICC colors are relative to, D50, the way the specification rounds it.</summary>
    private static readonly Vector3 ProfileWhite = new(0xF6D6 / 65536f, 1, 0xD32D / 65536f);

    /// <summary>XYZ to the responses of the eye's cones, between which a white is adapted to another (Bradford).</summary>
    private static readonly Matrix4x4 ToCones = FromRows(
        new(0.8951f, -0.7502f, 0.0389f), new(0.2664f, 1.7135f, -0.0685f), new(-0.1614f, 0.0367f, 1.0296f));

    /// <summary>An RGB display profile (ICC v4), or null if no such colors are possible.</summary>
    /// <param name="curve">One number is a plain gamma, five are as in <see cref="SrgbCurve"/>.</param>
    public static byte[]? CreateRgb(string name, RgbPrimaries primaries, Chromaticity white, double[] curve)
    {
        // Vectors are rows here, so a row of a matrix is what one channel gives.
        var channels = FromRows(primaries.Red.ToXyz(), primaries.Green.ToXyz(), primaries.Blue.ToXyz());
        if (!Matrix4x4.Invert(channels, out var fromXyz) || !Matrix4x4.Invert(ToCones, out var fromCones))
            return null;
        var gains = Vector3.Transform(white.ToXyz(), fromXyz);
        var coneGains = Vector3.Transform(ProfileWhite, ToCones) / Vector3.Transform(white.ToXyz(), ToCones);
        var adaptation = ToCones * Matrix4x4.CreateScale(coneGains) * fromCones;
        var colorants = Matrix4x4.CreateScale(gains) * channels * adaptation;

        byte[] trc = Parametric(curve);
        (string Signature, byte[] Data)[] tags =
        [
            ("desc", Text(name)),
            ("cprt", Text("CC0")),
            ("wtpt", Xyz(ProfileWhite.X, ProfileWhite.Y, ProfileWhite.Z)),
            ("chad", Fixed("sf32",
                adaptation.M11, adaptation.M21, adaptation.M31,
                adaptation.M12, adaptation.M22, adaptation.M32,
                adaptation.M13, adaptation.M23, adaptation.M33)),
            ("rXYZ", Xyz(colorants.M11, colorants.M12, colorants.M13)),
            ("gXYZ", Xyz(colorants.M21, colorants.M22, colorants.M23)),
            ("bXYZ", Xyz(colorants.M31, colorants.M32, colorants.M33)),
            ("rTRC", trc),
            ("gTRC", trc),
            ("bTRC", trc),
        ];
        return tags.Any(tag => tag.Data.Length == 0) ? null : Assemble(tags);
    }

    /// <summary>Whether the profile is one for RGB colors, by its header.</summary>
    public static bool IsRgb(byte[] profile) =>
        profile.Length >= 128 && profile.AsSpan(16, 4).SequenceEqual("RGB "u8) && profile.AsSpan(36, 4).SequenceEqual("acsp"u8);

    /// <summary>The profile for WPF, which can read one only from a file or an image: here from a one-pixel TIFF in memory.</summary>
    public static ColorContext ToColorContext(byte[] profile)
    {
        const int entries = 10, ifd = 8, bitsPerChannel = ifd + 2 + entries * 12 + 4, pixel = bitsPerChannel + 6, profileStart = pixel + 4;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("II*\0"u8);
        writer.Write(ifd);
        writer.Write((short)entries);
        Entry(256, 4, 1, 1); // Width.
        Entry(257, 4, 1, 1); // Height.
        Entry(258, 3, 3, bitsPerChannel);
        Entry(259, 3, 1, 1); // No compression.
        Entry(262, 3, 1, 2); // RGB.
        Entry(273, 4, 1, pixel);
        Entry(277, 3, 1, 3); // Channels.
        Entry(278, 4, 1, 1); // Rows per strip.
        Entry(279, 4, 1, 3); // Bytes per strip.
        Entry(34675, 7, profile.Length, profileStart);
        writer.Write(0);
        for (int i = 0; i < 3; i++)
            writer.Write((short)8);
        writer.Write(0); // The pixel and a byte of padding.
        writer.Write(profile);
        stream.Position = 0;
        return BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0].ColorContexts[0];

        void Entry(int tag, short type, int count, int value)
        {
            writer.Write((ushort)tag);
            writer.Write(type);
            writer.Write(count);
            writer.Write(value);
        }
    }

    private static byte[] Assemble((string Signature, byte[] Data)[] tags)
    {
        const int header = 128;
        int size = header + 4 + tags.Length * 12;
        var offsets = new Dictionary<byte[], int>();
        foreach (var (_, data) in tags)
        {
            if (offsets.TryAdd(data, size))
                size += data.Length;
        }

        var profile = new byte[size];
        Write(0, (uint)size);
        Write(8, 0x04300000); // The version, 4.3.
        Ascii("mntr", 12);
        Ascii("RGB ", 16);
        Ascii("XYZ ", 20);
        // A fixed date (2026-01-01), so that the same colors always give the same profile.
        Write(24, 2026u << 16 | 1);
        Write(28, 1u << 16);
        Ascii("acsp", 36);
        Write(64, 1); // Relative colorimetric.
        Xyz(ProfileWhite.X, ProfileWhite.Y, ProfileWhite.Z).AsSpan(8).CopyTo(profile.AsSpan(68));
        Write(header, (uint)tags.Length);
        for (int i = 0; i < tags.Length; i++)
        {
            int entry = header + 4 + i * 12;
            var (signature, data) = tags[i];
            Ascii(signature, entry);
            Write(entry + 4, (uint)offsets[data]);
            Write(entry + 8, (uint)data.Length);
            data.CopyTo(profile, offsets[data]);
        }
        return profile;

        void Write(int offset, uint value) => BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(offset), value);
        void Ascii(string text, int offset) => Encoding.ASCII.GetBytes(text, profile.AsSpan(offset));
    }

    private static Matrix4x4 FromRows(Vector3 first, Vector3 second, Vector3 third) => new(
        first.X, first.Y, first.Z, 0,
        second.X, second.Y, second.Z, 0,
        third.X, third.Y, third.Z, 0,
        0, 0, 0, 1);

    private static byte[] Xyz(double x, double y, double z) => Fixed("XYZ ", x, y, z);

    private static byte[] Parametric(double[] curve)
    {
        var data = Fixed("para", [0, .. curve]);
        if (data.Length > 0)
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8), curve.Length == 1 ? 0 : 3u << 16);
        return data;
    }

    /// <summary>A tag of 16.16 fixed-point numbers, or nothing if one of them doesn't fit.</summary>
    private static byte[] Fixed(string type, params double[] values)
    {
        var data = new byte[8 + values.Length * 4];
        Encoding.ASCII.GetBytes(type, data);
        for (int i = 0; i < values.Length; i++)
        {
            double value = Math.Round(values[i] * 65536);
            if (!(Math.Abs(value) <= int.MaxValue))
                return [];
            BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(8 + i * 4), (int)value);
        }
        return data;
    }

    /// <summary>A text in one language, padded to a multiple of four bytes like every tag.</summary>
    private static byte[] Text(string text)
    {
        const int start = 28;
        int length = Encoding.BigEndianUnicode.GetByteCount(text);
        var data = new byte[(start + length + 3) & ~3];
        Encoding.ASCII.GetBytes("mluc", data);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8), 1); // One record,
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(12), 12); // of 12 bytes.
        Encoding.ASCII.GetBytes("enUS", data.AsSpan(16));
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(20), (uint)length);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(24), start);
        Encoding.BigEndianUnicode.GetBytes(text, data.AsSpan(start));
        return data;
    }
}
