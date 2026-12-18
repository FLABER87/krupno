using System.Buffers.Binary;

namespace Krupno.Core.Imaging;

/// <summary>
/// What the JPEG XL codec of Windows doesn't tell: how the colors of the image are encoded. Read from the start of the
/// codestream, laid out as in ISO/IEC 18181-1 (the same as in libjxl's headers.cc, image_metadata.cc and
/// color_encoding_internal.cc).
/// </summary>
internal sealed record JpegXlHeader
{
    /// <summary>Code points of ITU-T H.273, which JPEG XL uses too; its 11 for the primaries is Display P3.</summary>
    public const uint TransferBt709 = 1, TransferLinear = 8, TransferSrgb = 13, TransferPq = 16, TransferDci = 17, TransferHlg = 18,
        PrimariesSrgb = 1, PrimariesCustom = 2, PrimariesBt2020 = 9, PrimariesP3 = 11;

    /// <summary>Enough for the header of any real image; one that doesn't fit counts as unknown.</summary>
    private const int MaxHeaderBytes = 4096;

    /// <summary>0 for a plain gamma; null if an ICC profile describes the colors or the header is broken.</summary>
    public uint? Transfer { get; init; }
    /// <summary>The power that turns light into the stored values, if <see cref="Transfer"/> is 0.</summary>
    public double Gamma { get; init; }
    public uint Primaries { get; init; } = PrimariesSrgb;
    public RgbPrimaries? CustomPrimaries { get; init; }
    public Chromaticity White { get; init; } = Chromaticity.D65;
    public bool IsGray { get; init; }
    public bool HasPremultipliedAlpha { get; init; }

    public bool IsHdr => Transfer is TransferPq or TransferHlg;

    /// <summary>The header of a JPEG XL file, or null for any other file. Leaves the stream at its start.</summary>
    public static JpegXlHeader? Read(Stream stream)
    {
        if (!ImageCodec.IsJpegXl(stream))
            return null;
        try
        {
            return ReadCodestreamStart(stream) is { } bytes ? Parse(new BitReader(bytes)) : new JpegXlHeader();
        }
        catch (EndOfStreamException)
        {
            return new JpegXlHeader();
        }
        finally
        {
            stream.Position = 0;
        }
    }

    /// <summary>The first bytes of the codestream after its signature: a file of its own, or in a box of the container.</summary>
    private static byte[]? ReadCodestreamStart(Stream stream)
    {
        stream.Position = 0;
        var header = new byte[16];
        stream.ReadExactly(header, 0, 2);
        if (header[0] != 0xFF)
        {
            stream.Position = 0;
            while (true)
            {
                long start = stream.Position;
                stream.ReadExactly(header, 0, 8);
                long size = BinaryPrimitives.ReadUInt32BigEndian(header);
                var type = header.AsSpan(4, 4);
                bool whole = type.SequenceEqual("jxlc"u8), part = type.SequenceEqual("jxlp"u8);
                if (size == 1)
                {
                    stream.ReadExactly(header, 8, 8);
                    size = BinaryPrimitives.ReadInt64BigEndian(header.AsSpan(8));
                }
                if (whole || part)
                {
                    // A part starts with its number; the first one comes first.
                    if (part)
                        stream.ReadExactly(header, 0, 4);
                    break;
                }
                // Zero means "to the end of the file", so there is no codestream after such a box.
                if (size < 8 || size > stream.Length - start)
                    return null;
                stream.Position = start + size;
            }
            stream.ReadExactly(header, 0, 2);
        }
        if (header[0] != 0xFF || header[1] != 0x0A)
            return null;

        var bytes = new byte[MaxHeaderBytes];
        return bytes[..stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false)];
    }

    private static JpegXlHeader Parse(BitReader bits)
    {
        const uint gray = 1, xyb = 2, whiteCustom = 2, whiteE = 10, whiteDci = 11, unknown = 2;

        SkipSize(bits);
        if (bits.Bool()) // All of the metadata is default.
            return new JpegXlHeader { Transfer = TransferSrgb };
        if (bits.Bool()) // Extra fields.
        {
            bits.Skip(3); // Orientation.
            if (bits.Bool())
                SkipSize(bits);
            if (bits.Bool())
                SkipPreview(bits);
            if (bits.Bool())
                SkipAnimation(bits);
        }
        SkipBitDepth(bits);
        bits.Skip(1); // Whether 16-bit buffers are enough.
        uint extraChannels = bits.U32((0, 0), (1, 0), (2, 4), (1, 12));
        bool premultiplied = false;
        for (uint i = 0; i < extraChannels; i++)
            premultiplied |= ReadExtraChannel(bits);
        bits.Skip(1); // XYB.

        if (bits.Bool()) // Default colors.
            return new JpegXlHeader { Transfer = TransferSrgb, HasPremultipliedAlpha = premultiplied };
        bool icc = bits.Bool();
        uint colorSpace = bits.Enum();
        var header = new JpegXlHeader { IsGray = colorSpace == gray, HasPremultipliedAlpha = premultiplied };
        if (icc)
            return header;
        if (colorSpace == xyb)
            return header with { Transfer = 0 };
        header = header with
        {
            White = bits.Enum() switch
            {
                whiteCustom => ReadChromaticity(bits),
                whiteE => new Chromaticity(1 / 3.0, 1 / 3.0),
                whiteDci => new Chromaticity(0.314, 0.351),
                _ => Chromaticity.D65,
            },
        };
        if (!header.IsGray)
        {
            header = header with { Primaries = bits.Enum() };
            if (header.Primaries == PrimariesCustom)
                header = header with { CustomPrimaries = new(ReadChromaticity(bits), ReadChromaticity(bits), ReadChromaticity(bits)) };
        }
        if (bits.Bool()) // A gamma instead of a code point.
            return header with { Transfer = 0, Gamma = bits.Bits(24) / 1e7 };
        uint transfer = bits.Enum();
        return transfer == unknown ? header : header with { Transfer = transfer };
    }

    private static void SkipSize(BitReader bits)
    {
        bool small = bits.Bool();
        SkipSide();
        if (bits.Bits(3) == 0) // No fixed aspect ratio, so the width follows the height.
            SkipSide();

        void SkipSide()
        {
            if (small)
                bits.Skip(5);
            else
                bits.U32((1, 9), (1, 13), (1, 18), (1, 30));
        }
    }

    private static void SkipPreview(BitReader bits)
    {
        bool divisibleBy8 = bits.Bool();
        SkipSide();
        if (bits.Bits(3) == 0)
            SkipSide();

        void SkipSide()
        {
            if (divisibleBy8)
                bits.U32((16, 0), (32, 0), (1, 5), (33, 9));
            else
                bits.U32((1, 6), (65, 8), (321, 10), (1345, 12));
        }
    }

    private static void SkipAnimation(BitReader bits)
    {
        bits.U32((100, 0), (1000, 0), (1, 10), (1, 30)); // Ticks per second: numerator and denominator.
        bits.U32((1, 0), (1001, 0), (1, 8), (1, 10));
        bits.U32((0, 0), (0, 3), (0, 16), (0, 32)); // Loops.
        bits.Skip(1); // Timecodes.
    }

    private static void SkipBitDepth(BitReader bits)
    {
        if (bits.Bool()) // Floating point.
        {
            bits.U32((32, 0), (16, 0), (24, 0), (1, 6));
            bits.Skip(4);
        }
        else
        {
            bits.U32((8, 0), (10, 0), (12, 0), (1, 6));
        }
    }

    /// <summary>Whether the channel is an alpha the colors are multiplied by.</summary>
    private static bool ReadExtraChannel(BitReader bits)
    {
        const uint alpha = 0, spotColor = 2, colorFilter = 5;

        if (bits.Bool()) // Plain 8-bit alpha.
            return false;
        uint type = bits.Enum();
        SkipBitDepth(bits);
        bits.U32((0, 0), (3, 0), (4, 0), (1, 3)); // Subsampling.
        uint nameBytes = bits.U32((0, 0), (0, 4), (16, 5), (48, 10));
        bits.Skip((int)nameBytes * 8);
        if (type == alpha)
            return bits.Bool();
        if (type == spotColor)
            bits.Skip(4 * 16);
        else if (type == colorFilter)
            bits.U32((1, 0), (0, 2), (3, 4), (19, 8));
        return false;
    }

    private static Chromaticity ReadChromaticity(BitReader bits)
    {
        return new Chromaticity(ReadMillionths(), ReadMillionths());

        double ReadMillionths()
        {
            uint value = bits.U32((0, 19), (524288, 19), (1048576, 20), (2097152, 21));
            return ((value & 1) == 0 ? value / 2 : -(value / 2) - 1.0) / 1e6; // The sign is in the lowest bit.
        }
    }

    /// <summary>Reads bits from the lowest one of each byte up. Throws EndOfStreamException past the end.</summary>
    private sealed class BitReader(byte[] bytes)
    {
        private int _position;

        public uint Bits(int count)
        {
            if (count > bytes.Length * 8 - _position)
                throw new EndOfStreamException();
            uint value = 0;
            for (int i = 0; i < count; i++, _position++)
                value |= (uint)((bytes[_position >> 3] >> (_position & 7)) & 1) << i;
            return value;
        }

        public bool Bool() => Bits(1) != 0;

        public void Skip(int count)
        {
            if (count > bytes.Length * 8 - _position)
                throw new EndOfStreamException();
            _position += count;
        }

        /// <summary>A number in one of four ranges that two bits choose from, each a start and a count of bits to add to it.</summary>
        public uint U32(params ReadOnlySpan<(int Start, int Bits)> ranges)
        {
            var (start, count) = ranges[(int)Bits(2)];
            return (uint)start + Bits(count);
        }

        public uint Enum() => U32((0, 0), (1, 0), (2, 4), (18, 6));
    }
}
