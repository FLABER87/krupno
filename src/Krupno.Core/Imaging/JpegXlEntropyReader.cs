using System.Numerics;

namespace Krupno.Core.Imaging;

/// <summary>
/// Reads numbers compressed the way JPEG XL compresses everything, as in ISO/IEC 18181-1, annex C (dec_ans.cc, dec_huffman.cc and
/// dec_context_map.cc in libjxl). Each number has a context, which the reader of the data chooses by what came before. Contexts
/// share a few codes, either prefix codes or asymmetric numeral systems (ANS). A code gives a token: a small number itself, or
/// the length and the highest bits of a larger one, or of a repetition of earlier numbers (LZ77).
/// Throws InvalidDataException if the data is broken.
/// </summary>
internal sealed class JpegXlEntropyReader
{
    /// <summary>The frequencies of the symbols in an ANS code add up to this.</summary>
    private const int AnsTotalBits = 12, AnsTotal = 1 << AnsTotalBits;

    /// <summary>The state an ANS stream ends with.</summary>
    private const uint AnsFinalState = 0x130000;

    private const int MaxPrefixBits = 15;

    /// <summary>The farthest a repetition reaches back.</summary>
    private const uint Window = 1 << 20;

    private readonly JpegXlBitReader _bits;
    private readonly byte[] _contexts;
    private readonly NumberFormat[] _formats;
    private readonly Code[] _codes;
    private uint _state = AnsFinalState;

    /// <summary>All the numbers so far, if there may be repetitions.</summary>
    private readonly List<uint>? _history;
    private readonly uint _firstRepetition, _minRepetition;
    private readonly NumberFormat _repetitionFormat;
    private ulong _repetitionLeft;
    private int _repetitionSource;

    public JpegXlEntropyReader(JpegXlBitReader bits, int contexts, bool repetitions = true)
    {
        _bits = bits;
        if (bits.Bool())
        {
            if (!repetitions)
                throw new InvalidDataException();
            _history = [];
            _firstRepetition = bits.U32((224, 0), (512, 0), (4096, 0), (8, 15));
            _minRepetition = bits.U32((3, 0), (4, 0), (5, 2), (9, 8));
            _repetitionFormat = NumberFormat.Read(bits, 8);
            contexts++; // The last one is for the distances.
        }
        _contexts = new byte[contexts];
        if (contexts > 1)
            ReadContexts();

        bool prefix = bits.Bool();
        int alphabetBits = prefix ? MaxPrefixBits : 5 + (int)bits.Bits(2);
        int count = _contexts.Max() + 1;
        _formats = new NumberFormat[count];
        for (int i = 0; i < count; i++)
            _formats[i] = NumberFormat.Read(bits, alphabetBits);
        _codes = prefix ? PrefixCode.ReadAll(bits, count) : new Code[count];
        for (int i = 0; i < count && !prefix; i++)
            _codes[i] = AnsCode.Read(bits, alphabetBits);
        if (!prefix)
            _state = bits.Bits(32);
    }

    /// <summary>After the last number: whether the data was whole, as far as the code can tell.</summary>
    public bool IsComplete => _state == AnsFinalState;

    public uint Read(int context)
    {
        int code = _contexts[context];
        if (_history is null)
            return _formats[code].ReadNumber(_bits, ReadToken(code));

        uint value;
        if (_repetitionLeft == 0)
        {
            uint token = ReadToken(code);
            if (token < _firstRepetition)
            {
                value = _formats[code].ReadNumber(_bits, token);
                _history.Add(value);
                return value;
            }
            _repetitionLeft = (ulong)_repetitionFormat.ReadNumber(_bits, token - _firstRepetition) + _minRepetition;
            int distances = _contexts[^1];
            uint distance = _formats[distances].ReadNumber(_bits, ReadToken(distances));
            _repetitionSource = _history.Count - Math.Min((int)Math.Min(distance, Window - 1) + 1, _history.Count);
        }
        _repetitionLeft--;
        // With nothing to repeat yet it is zeros.
        value = _repetitionSource < _history.Count ? _history[_repetitionSource] : 0;
        _repetitionSource++;
        _history.Add(value);
        return value;
    }

    private uint ReadToken(int code) => (uint)_codes[code].Read(_bits, ref _state);

    /// <summary>Which code each context uses. The list may be compressed the same way itself.</summary>
    private void ReadContexts()
    {
        if (_bits.Bool())
        {
            int size = (int)_bits.Bits(2);
            for (int i = 0; i < _contexts.Length; i++)
                _contexts[i] = (byte)_bits.Bits(size);
            return;
        }

        bool moveToFront = _bits.Bool();
        // Two contexts can't need repetitions, and without them there is no list within a list without an end.
        var reader = new JpegXlEntropyReader(_bits, 1, repetitions: _contexts.Length > 2);
        for (int i = 0; i < _contexts.Length; i++)
            _contexts[i] = reader.Read(0) is <= byte.MaxValue and var value ? (byte)value : throw new InvalidDataException();
        if (!reader.IsComplete)
            throw new InvalidDataException();
        if (!moveToFront)
            return;

        // The values are places in a list where the last one used moves to the front.
        List<byte> recent = [.. Enumerable.Range(0, 256).Select(i => (byte)i)];
        for (int i = 0; i < _contexts.Length; i++)
        {
            int place = _contexts[i];
            _contexts[i] = recent[place];
            recent.RemoveAt(place);
            recent.Insert(0, _contexts[i]);
        }
    }

    /// <summary>How many bits it takes to write the number.</summary>
    private static int BitLength(int value) => 32 - BitOperations.LeadingZeroCount((uint)value);

    /// <summary>Zero, or the length of a number without its highest bit in <paramref name="sizeBits"/> bits, then the number.</summary>
    private static int ReadSmallNumber(JpegXlBitReader bits, int sizeBits)
    {
        if (!bits.Bool())
            return 0;
        int size = (int)bits.Bits(sizeBits);
        return (1 << size) + (int)bits.Bits(size);
    }

    /// <summary>
    /// What a token stands for. Below 2^Split it is the number itself; above, it holds the count of the number's bits, High bits
    /// after the highest one and Low lowest bits, and the bits between them follow as they are.
    /// </summary>
    private readonly record struct NumberFormat(int Split, int High, int Low)
    {
        public static NumberFormat Read(JpegXlBitReader bits, int alphabetBits)
        {
            int split = (int)bits.Bits(BitLength(alphabetBits));
            if (split == alphabetBits)
                return new NumberFormat(split, 0, 0);
            int high = (int)bits.Bits(BitLength(split));
            if (high > split)
                throw new InvalidDataException();
            int low = (int)bits.Bits(BitLength(split - high));
            return high + low <= split ? new NumberFormat(split, high, low) : throw new InvalidDataException();
        }

        public uint ReadNumber(JpegXlBitReader bits, uint token)
        {
            if (token < 1u << Split)
                return token;
            int count = (int)(Split - High - Low + (token - (1u << Split) >> High + Low));
            if (count + High + Low > 31)
                throw new InvalidDataException();
            uint high = 1u << High | token >> Low & (1u << High) - 1;
            return (high << count | bits.Bits(count)) << Low | token & (1u << Low) - 1;
        }
    }

    private abstract class Code
    {
        /// <param name="state">The state of the ANS stream; prefix codes have none.</param>
        public abstract int Read(JpegXlBitReader bits, ref uint state);
    }

    /// <summary>A canonical prefix (Huffman) code: the symbols of each length in order, after the shorter ones.</summary>
    private sealed class PrefixCode : Code
    {
        /// <summary>The code for the lengths of the code for the lengths.</summary>
        private static readonly PrefixCode LengthLengths = new([2, 4, 3, 2, 2, 4]);

        private readonly int[] _counts = new int[MaxPrefixBits + 1];
        private readonly int[] _symbols;

        /// <param name="lengths">The length of each symbol's code in bits, 0 if the symbol doesn't occur.</param>
        private PrefixCode(int[] lengths)
        {
            _symbols = [.. Enumerable.Range(0, lengths.Length).Where(symbol => lengths[symbol] > 0).OrderBy(symbol => lengths[symbol])];
            long used = 0;
            foreach (int symbol in _symbols)
            {
                _counts[lengths[symbol]]++;
                used += 1 << MaxPrefixBits - lengths[symbol];
            }
            // A single symbol takes no bits, whatever its length says.
            if (_symbols.Length != 1 && used != 1 << MaxPrefixBits)
                throw new InvalidDataException();
        }

        public override int Read(JpegXlBitReader bits, ref uint state) => Read(bits);

        private int Read(JpegXlBitReader bits)
        {
            if (_symbols.Length == 1)
                return _symbols[0];
            // The code so far, counted from the first one of its length, and the first symbol of that length.
            int code = 0, first = 0;
            for (int length = 1; ; length++)
            {
                code = code * 2 + (int)bits.Bits(1);
                if (code < _counts[length])
                    return _symbols[first + code];
                code -= _counts[length];
                first += _counts[length];
            }
        }

        public static Code[] ReadAll(JpegXlBitReader bits, int count)
        {
            var sizes = new int[count];
            for (int i = 0; i < count; i++)
            {
                sizes[i] = ReadSmallNumber(bits, 4) + 1;
                if (sizes[i] > 1 << MaxPrefixBits)
                    throw new InvalidDataException();
            }
            return [.. sizes.Select(size => new PrefixCode(size == 1 ? [1] : ReadLengths(bits, size)))];
        }

        private static int[] ReadLengths(JpegXlBitReader bits, int size)
        {
            int skipped = (int)bits.Bits(2);
            if (skipped == 1)
                return ReadFewLengths(bits, size);

            ReadOnlySpan<int> order = [1, 2, 3, 4, 0, 5, 17, 6, 16, 7, 8, 9, 10, 11, 12, 13, 14, 15];
            var lengthLengths = new int[order.Length];
            int space = 32;
            for (int i = skipped; i < order.Length && space > 0; i++)
            {
                int length = LengthLengths.Read(bits);
                lengthLengths[order[i]] = length;
                if (length > 0)
                    space -= 32 >> length;
            }

            var code = new PrefixCode(lengthLengths);
            var lengths = new int[size];
            space = 1 << MaxPrefixBits;
            int last = 8, repeated = 0, repetitions = 0;
            for (int symbol = 0; symbol < size && space > 0;)
            {
                int length = code.Read(bits);
                int count = 1;
                if (length <= MaxPrefixBits)
                {
                    repetitions = 0;
                    if (length > 0)
                        last = length;
                }
                else
                {
                    // 16 repeats the last length, 17 zero. The same one again continues the count with higher digits.
                    int digit = length - 14;
                    length = length == 16 ? last : 0;
                    if (length != repeated)
                        repetitions = 0;
                    repeated = length;
                    int total = (repetitions > 0 ? repetitions - 2 << digit : 0) + (int)bits.Bits(digit) + 3;
                    count = total - repetitions;
                    repetitions = total;
                }
                if (count > size - symbol)
                    throw new InvalidDataException();
                lengths.AsSpan(symbol, count).Fill(length);
                symbol += count;
                if (length > 0)
                    space -= count << MaxPrefixBits - length;
            }
            return space == 0 ? lengths : throw new InvalidDataException();
        }

        /// <summary>A code of up to four symbols, which are listed.</summary>
        private static int[] ReadFewLengths(JpegXlBitReader bits, int size)
        {
            var symbols = new int[(int)bits.Bits(2) + 1];
            for (int i = 0; i < symbols.Length; i++)
                symbols[i] = (int)bits.Bits(BitLength(size - 1));
            int[] symbolLengths = symbols.Length switch
            {
                1 => [1],
                2 => [1, 1],
                3 => [1, 2, 2],
                _ => bits.Bool() ? [1, 2, 3, 3] : [2, 2, 2, 2],
            };
            var lengths = new int[size];
            for (int i = 0; i < symbols.Length; i++)
            {
                if (symbols[i] >= size || lengths[symbols[i]] > 0)
                    throw new InvalidDataException();
                lengths[symbols[i]] = symbolLengths[i];
            }
            return lengths;
        }
    }

    /// <summary>
    /// An ANS code. The low bits of the state choose a symbol, each as often as its frequency says. They are divided into equal
    /// ranges, one per symbol. What a rare symbol leaves free in its range goes to a frequent one that doesn't fit into its own.
    /// </summary>
    private sealed class AnsCode : Code
    {
        /// <summary>The prefix codes of the frequencies' lengths, 0 to 13, each as its length and bits.</summary>
        private static readonly (int Length, uint Bits)[] FrequencyLengths =
        [
            (5, 0b10001), (4, 0b1101), (4, 0b1111), (4, 0b1100), (4, 0b1001), (4, 0b1110), (3, 0b001),
            (3, 0b010), (3, 0b101), (3, 0b011), (3, 0b000), (6, 0b100001), (7, 0b1000000), (7, 0b1000001),
        ];

        private readonly int _rangeBits;
        private readonly int[] _frequencies;

        /// <summary>For each range: how much of it is its own symbol's, the other symbol, and where in that one the rest is.</summary>
        private readonly int[] _own, _other, _offsets;

        private AnsCode(int[] frequencies, int alphabetBits)
        {
            int count = 1 << alphabetBits, range = AnsTotal >> alphabetBits;
            _rangeBits = AnsTotalBits - alphabetBits;
            Array.Resize(ref frequencies, count);
            _frequencies = frequencies;
            _other = new int[count];
            _offsets = new int[count];
            int single = Array.IndexOf(frequencies, AnsTotal);
            if (single >= 0)
            {
                // Such a symbol leaves the state as it is.
                _own = new int[count];
                Array.Fill(_other, single);
                for (int i = 0; i < count; i++)
                    _offsets[i] = i * range;
                return;
            }

            _own = [.. frequencies];
            var over = new Stack<int>(Enumerable.Range(0, count).Where(i => frequencies[i] > range));
            var under = new Stack<int>(Enumerable.Range(0, count).Where(i => frequencies[i] < range));
            while (over.TryPop(out int from))
            {
                int to = under.Pop();
                _own[from] -= range - _own[to];
                _other[to] = from;
                _offsets[to] = _own[from] - _own[to];
                if (_own[from] < range)
                    under.Push(from);
                else if (_own[from] > range)
                    over.Push(from);
            }
        }

        public override int Read(JpegXlBitReader bits, ref uint state)
        {
            int value = (int)(state & AnsTotal - 1), symbol = value >> _rangeBits, offset = value & (1 << _rangeBits) - 1;
            if (offset >= _own[symbol])
            {
                offset += _offsets[symbol];
                symbol = _other[symbol];
            }
            state = (uint)_frequencies[symbol] * (state >> AnsTotalBits) + (uint)offset;
            if (state < 1 << 16)
                state = state << 16 | bits.Bits(16);
            return symbol;
        }

        public static AnsCode Read(JpegXlBitReader bits, int alphabetBits)
        {
            int[] frequencies = ReadFrequencies(bits);
            // Only zeros may lie beyond the alphabet.
            return frequencies.AsSpan(Math.Min(1 << alphabetBits, frequencies.Length)).ContainsAnyExcept(0)
                ? throw new InvalidDataException()
                : new AnsCode(frequencies, alphabetBits);
        }

        private static int[] ReadFrequencies(JpegXlBitReader bits)
        {
            if (bits.Bool()) // One or two symbols.
            {
                bool two = bits.Bool();
                int first = ReadSmallNumber(bits, 3), second = two ? ReadSmallNumber(bits, 3) : first;
                var few = new int[Math.Max(first, second) + 1];
                if (two && first == second)
                    throw new InvalidDataException();
                few[first] = two ? (int)bits.Bits(AnsTotalBits) : AnsTotal;
                if (two)
                    few[second] = AnsTotal - few[first];
                return few;
            }
            if (bits.Bool()) // All the same, as far as they divide.
            {
                int count = ReadSmallNumber(bits, 3) + 1;
                return [.. Enumerable.Range(0, count).Select(i => AnsTotal / count + (i < AnsTotal % count ? 1 : 0))];
            }

            int precisionSize = 0;
            while (precisionSize < 3 && bits.Bool())
                precisionSize++;
            int precision = (1 << precisionSize | (int)bits.Bits(precisionSize)) - 1;
            if (precision > AnsTotalBits + 1)
                throw new InvalidDataException();

            // First the lengths of all the frequencies, then their bits. The longest one is left out: it is the rest.
            const int repeat = 13;
            var frequencies = new int[ReadSmallNumber(bits, 3) + 3];
            var lengths = new int[frequencies.Length];
            var repetitions = new int[frequencies.Length];
            int longest = -1;
            for (int i = 0; i < lengths.Length; i++)
            {
                lengths[i] = ReadFrequencyLength(bits);
                if (lengths[i] == repeat)
                {
                    repetitions[i] = ReadSmallNumber(bits, 3) + 4;
                    i += repetitions[i] - 1;
                }
                else if (longest < 0 || lengths[i] > lengths[longest])
                {
                    longest = i;
                }
            }
            if (longest < 0)
                throw new InvalidDataException();

            int total = 0;
            for (int i = 0; i < frequencies.Length; i++)
            {
                if (repetitions[i] > 0)
                {
                    int repeated = i > 0 ? frequencies[i - 1] : 0, end = Math.Min(i + repetitions[i], frequencies.Length);
                    for (; i < end; i++)
                        total += frequencies[i] = repeated;
                    i--;
                }
                else if (i != longest && lengths[i] > 0)
                {
                    int size = lengths[i] - 1;
                    int known = Math.Clamp(precision - (AnsTotalBits - size >> 1), 0, size);
                    total += frequencies[i] = 1 << size | (int)bits.Bits(known) << size - known;
                }
            }
            frequencies[longest] = AnsTotal - total;
            return total < AnsTotal ? frequencies : throw new InvalidDataException();
        }

        private static int ReadFrequencyLength(JpegXlBitReader bits)
        {
            uint code = 0;
            for (int length = 1; length <= 7; length++)
            {
                code = code << 1 | bits.Bits(1);
                if (Array.IndexOf(FrequencyLengths, (length, code)) is >= 0 and var value)
                    return value;
            }
            throw new InvalidDataException();
        }
    }
}
