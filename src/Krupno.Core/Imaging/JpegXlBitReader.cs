using System.Buffers.Binary;

namespace Krupno.Core.Imaging;

/// <summary>
/// Reads the codestream of a JPEG XL file bit by bit, from the lowest bit of each byte up. The codestream is the file itself or
/// lies in boxes of a container, whole or in parts. Throws EndOfStreamException past its end.
/// </summary>
internal sealed class JpegXlBitReader
{
    private readonly Stream _stream;
    private readonly byte[] _block = new byte[4096];

    /// <summary>The next bit of the block and the end of its bits.</summary>
    private int _position, _end;

    /// <summary>How many bytes follow the block in the file or in its box.</summary>
    private long _left;

    public JpegXlBitReader(Stream stream)
    {
        _stream = stream;
        stream.Position = 0;
        // A container starts with the size of its first box, so its first byte is zero.
        if (stream.ReadByte() == 0xFF)
            _left = stream.Length;
        stream.Position = 0;
    }

    /// <summary>The next bits as a number, 32 at most.</summary>
    public uint Bits(int count)
    {
        uint value = 0;
        for (int read = 0; read < count;)
        {
            if (_position == _end)
                ReadBlock();
            int shift = _position & 7, taken = Math.Min(count - read, 8 - shift);
            value |= (uint)(_block[_position >> 3] >> shift & ((1 << taken) - 1)) << read;
            read += taken;
            _position += taken;
        }
        return value;
    }

    public bool Bool() => Bits(1) != 0;

    public void Skip(ulong count)
    {
        while (count > 0)
        {
            if (_position == _end)
                ReadBlock();
            int skipped = (int)Math.Min(count, (ulong)(_end - _position));
            _position += skipped;
            count -= (ulong)skipped;
        }
    }

    /// <summary>A number in one of four ranges that two bits choose from, each a start and a count of bits to add to it.</summary>
    public uint U32(params ReadOnlySpan<(int Start, int Bits)> ranges)
    {
        var (start, count) = ranges[(int)Bits(2)];
        return (uint)start + Bits(count);
    }

    public ulong U64()
    {
        switch (Bits(2))
        {
            case 0: return 0;
            case 1: return 1 + Bits(4);
            case 2: return 17 + Bits(8);
        }
        ulong value = Bits(12);
        for (int shift = 12; shift <= 60 && Bool(); shift += 8)
            value |= (ulong)Bits(shift == 60 ? 4 : 8) << shift;
        return value;
    }

    public uint Enum() => U32((0, 0), (1, 0), (2, 4), (18, 6));

    private void ReadBlock()
    {
        while (_left == 0)
            FindPart();
        int length = _stream.Read(_block, 0, (int)Math.Min(_left, _block.Length));
        if (length == 0)
            throw new EndOfStreamException();
        _left -= length;
        (_position, _end) = (0, length * 8);
    }

    /// <summary>Goes to the codestream in the next box, or past the box if there is none in it.</summary>
    private void FindPart()
    {
        long start = _stream.Position;
        Span<byte> header = stackalloc byte[16];
        _stream.ReadExactly(header[..8]);
        long size = BinaryPrimitives.ReadUInt32BigEndian(header);
        bool whole = header[4..8].SequenceEqual("jxlc"u8), part = header[4..8].SequenceEqual("jxlp"u8);
        if (size == 1)
        {
            _stream.ReadExactly(header[8..]);
            size = BinaryPrimitives.ReadInt64BigEndian(header[8..]);
        }
        // Zero means "to the end of the file", which may also have been cut off.
        long rest = _stream.Length - start;
        if (size == 0 || size > rest)
            size = rest;
        if (size < 8)
            throw new EndOfStreamException();

        if (part)
            _stream.Position += 4; // The number of the part; they come in order.
        if (whole || part)
            _left = Math.Max(start + size - _stream.Position, 0);
        else
            _stream.Position = start + size;
    }
}
