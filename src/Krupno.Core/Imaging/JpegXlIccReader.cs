using System.Buffers.Binary;
using System.Text;

namespace Krupno.Core.Imaging;

/// <summary>
/// Reads the ICC profile in the codestream of a JPEG XL, as in ISO/IEC 18181-1, annex E.4 (icc_codec.cc in libjxl). Before the
/// compression the profile is split into two streams. One has commands that rebuild it: well-known tags, table values predicted
/// from the ones before. The other has the data for the commands, such as the differences from the predictions.
/// Throws InvalidDataException if the profile is broken.
/// </summary>
internal sealed class JpegXlIccReader
{
    /// <summary>No RGB profile comes close to it; a larger size means a broken file.</summary>
    private const int MaxSize = 16 << 20;

    private const int HeaderSize = 128;

    private static readonly string[] Tags =
    [
        "cprt", "wtpt", "bkpt", "rXYZ", "gXYZ", "bXYZ", "kXYZ", "rTRC", "gTRC", "bTRC", "kTRC", "chad", "desc", "chrm", "dmnd", "dmdd", "lumi",
    ];

    private static readonly string[] Types = ["XYZ ", "desc", "text", "mluc", "para", "curv", "sf32", "gbd "];

    private readonly byte[] _input;
    private readonly byte[] _profile;
    private int _length;

    /// <summary>The next command and the next byte of the data, which follows the commands.</summary>
    private int _command, _data;
    private readonly int _commandsEnd;

    private JpegXlIccReader(byte[] input)
    {
        _input = input;
        _commandsEnd = input.Length;
        _profile = new byte[ToSize(ReadNumber())];
        int commands = ToSize(ReadNumber());
        if (commands > input.Length - _command)
            throw new InvalidDataException();
        _data = _commandsEnd = _command + commands;
    }

    /// <summary>The profile that starts at the next bit.</summary>
    public static byte[] Read(JpegXlBitReader bits)
    {
        const int contexts = 41;

        var input = new byte[ToSize(bits.U64())];
        var reader = new JpegXlEntropyReader(bits, contexts);
        for (int i = 0; i < input.Length; i++)
            input[i] = (byte)reader.Read(i <= HeaderSize ? 0 : 1 + KindOfLast(input[i - 1]) + KindOfSecondLast(input[i - 2]) * 8);
        return reader.IsComplete ? new JpegXlIccReader(input).Rebuild() : throw new InvalidDataException();
    }

    private static int KindOfLast(byte value) => value switch
    {
        (>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z') => 0,
        (>= (byte)'0' and <= (byte)'9') or (byte)'.' or (byte)',' => 1,
        0 => 2,
        1 => 3,
        < 16 => 4,
        255 => 6,
        > 240 => 5,
        _ => 7,
    };

    private static int KindOfSecondLast(byte value) => value switch
    {
        (>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z') => 0,
        (>= (byte)'0' and <= (byte)'9') or (byte)'.' or (byte)',' => 1,
        < 16 => 2,
        > 240 => 3,
        _ => 4,
    };

    private byte[] Rebuild()
    {
        AddHeader();
        if (_length < _profile.Length)
        {
            AddTagList();
            while (_command < _commandsEnd)
                AddContent(_input[_command++]);
        }
        return _length == _profile.Length && _command == _commandsEnd && _data == _input.Length
            ? _profile
            : throw new InvalidDataException();
    }

    /// <summary>The header is stored as the difference from a typical one.</summary>
    private void AddHeader()
    {
        var typical = new byte[HeaderSize];
        BinaryPrimitives.WriteInt32BigEndian(typical, _profile.Length);
        typical[8] = 4; // The version.
        "mntrRGB XYZ "u8.CopyTo(typical.AsSpan(12));
        "acsp"u8.CopyTo(typical.AsSpan(36));
        ((ReadOnlySpan<byte>)[0, 0, 0xF6, 0xD6, 0, 1, 0, 0, 0, 0, 0xD3, 0x2D]).CopyTo(typical.AsSpan(68)); // The white, D50.

        var data = TakeData(Math.Min(HeaderSize, _profile.Length));
        for (int i = 0; i < data.Length; i++)
        {
            // The creator is likely the one of the color management module, and the platform follows from its first letters.
            if (i == 8)
                _profile.AsSpan(4, 4).CopyTo(typical.AsSpan(80));
            else if (i == 41 && _profile[40] == 'A')
                "PPL"u8.CopyTo(typical.AsSpan(41));
            else if (i == 41 && _profile[40] == 'M')
                "SFT"u8.CopyTo(typical.AsSpan(41));
            else if (i == 42 && _profile[40] == 'S' && _profile[41] == 'G')
                "I "u8.CopyTo(typical.AsSpan(42));
            else if (i == 42 && _profile[40] == 'S' && _profile[41] == 'U')
                "NW"u8.CopyTo(typical.AsSpan(42));
            Add((byte)(data[i] + typical[i]));
        }
    }

    private void AddTagList()
    {
        const int end = 0, unknown = 1, curves = 2, colors = 3, firstKnown = 4, hasStart = 64, hasSize = 128;

        uint count = ReadNumber();
        if (count == 0)
            return;
        Add(--count);
        uint start = HeaderSize + count * 12, size = 0;
        while (_command < _commandsEnd)
        {
            byte command = _input[_command++];
            int code = command & 63;
            if (code == end)
                return;
            var tag = code switch
            {
                unknown => Encoding.Latin1.GetString(TakeData(4)),
                curves => "rTRC",
                colors => "rXYZ",
                _ => Known(Tags, code - firstKnown),
            };
            // By default a tag follows the one before and is as long.
            start = (command & hasStart) != 0 ? ReadNumber() : start + size;
            if ((command & hasSize) != 0)
                size = ReadNumber();
            else if (tag is "rXYZ" or "gXYZ" or "bXYZ" or "kXYZ" or "wtpt" or "bkpt" or "lumi")
                size = 20;

            AddTag(tag, start);
            if (code == curves) // One curve for all the channels.
            {
                AddTag("gTRC", start);
                AddTag("bTRC", start);
            }
            else if (code == colors)
            {
                AddTag("gXYZ", start + size);
                AddTag("bXYZ", start + size * 2);
            }
        }

        void AddTag(string tag, uint start)
        {
            Add(Encoding.Latin1.GetBytes(tag));
            Add(start);
            Add(size);
        }
    }

    private void AddContent(byte command)
    {
        const int copy = 1, shuffled2 = 2, shuffled4 = 3, predicted = 4, xyz = 10, firstType = 16;

        switch (command)
        {
            case copy:
                Add(TakeData(ToSize(ReadNumber())));
                break;
            case shuffled2:
                Add(Interleave(TakeData(ToSize(ReadNumber())), 2));
                break;
            case shuffled4:
                Add(Interleave(TakeData(ToSize(ReadNumber())), 4));
                break;
            case predicted:
                AddPredicted();
                break;
            case xyz:
                Add("XYZ \0\0\0\0"u8);
                Add(TakeData(12));
                break;
            default:
                Add(Encoding.Latin1.GetBytes(Known(Types, command - firstType)));
                Add(0u);
                break;
        }
    }

    /// <summary>Values of a table, big-endian, as the differences from what the ones before lead to.</summary>
    private void AddPredicted()
    {
        if (_command == _commandsEnd)
            throw new InvalidDataException();
        int flags = _input[_command++], width = (flags & 3) + 1, order = flags >> 2 & 3;
        // How far back the previous value is: in a table of colors, the same channel of the color before.
        int stride = (flags & 16) != 0 ? ToSize(ReadNumber()) : width;
        if (width == 3 || order == 3 || stride < width || stride * 4L >= _length)
            throw new InvalidDataException();

        byte[] differences = Interleave(TakeData(ToSize(ReadNumber())), width);
        uint prediction = 0;
        for (int i = 0; i < differences.Length; i++)
        {
            int place = i % width;
            if (place == 0)
            {
                uint last = Value(1), second = Value(2);
                prediction = order switch
                {
                    0 => last,
                    1 => 2 * last - second,
                    _ => 3 * last - 3 * second + Value(3),
                };
            }
            Add((byte)(differences[i] + (prediction >> (width - 1 - place) * 8)));
        }

        uint Value(int back)
        {
            uint value = 0;
            foreach (byte part in _profile.AsSpan(_length - back * stride, width))
                value = value << 8 | part;
            return value;
        }
    }

    /// <summary>Puts together values whose first bytes come first, then their second ones, and so on.</summary>
    private static byte[] Interleave(ReadOnlySpan<byte> bytes, int width)
    {
        var result = new byte[bytes.Length];
        int count = (bytes.Length + width - 1) / width;
        for (int i = 0, start = 0, next = 0; i < result.Length; i++)
        {
            result[i] = bytes[next];
            next += count;
            if (next >= bytes.Length)
                next = ++start;
        }
        return result;
    }

    private static string Known(string[] names, int index) =>
        index >= 0 && index < names.Length ? names[index] : throw new InvalidDataException();

    /// <summary>The next number among the commands, seven bits in a byte.</summary>
    private uint ReadNumber()
    {
        ulong value = 0;
        for (int shift = 0; shift < 35 && _command < _commandsEnd; shift += 7)
        {
            byte part = _input[_command++];
            value |= (ulong)(part & 127) << shift;
            if (part < 128)
                return value <= uint.MaxValue ? (uint)value : throw new InvalidDataException();
        }
        throw new InvalidDataException();
    }

    private static int ToSize(ulong value) => value <= MaxSize ? (int)value : throw new InvalidDataException();

    private ReadOnlySpan<byte> TakeData(int count)
    {
        if (count > _input.Length - _data)
            throw new InvalidDataException();
        _data += count;
        return _input.AsSpan(_data - count, count);
    }

    private void Add(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > _profile.Length - _length)
            throw new InvalidDataException();
        bytes.CopyTo(_profile.AsSpan(_length));
        _length += bytes.Length;
    }

    private void Add(byte value) => Add([value]);

    private void Add(uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        Add(bytes);
    }
}
