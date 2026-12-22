using System.Buffers.Binary;
using System.Numerics;

namespace TeletextRecoveReese.Core;

/// <summary>
/// Random access to the samples of a mono FLAC file, for RF captures of tapes (fork).
/// Frames that are not asked for are skipped by looking for the next frame header, so
/// reading a small window of every field costs a fraction of decoding the whole file.
/// Not thread safe: open one reader per thread.
/// </summary>
public sealed class FlacReader : IDisposable
{
    private readonly FileStream _file;
    private readonly long _firstFrame;
    private readonly int _maximumFrameBytes;
    private readonly bool _fixedBlocks;
    private readonly int _blockSize;
    private readonly List<(long Start, int[] Samples)> _frames = [];
    private byte[] _buffer = [];
    private long _bufferStart;
    private int _bufferLength;
    private long _nextOffset;
    private long _nextSample;

    public int BitsPerSample { get; }
    public int SampleRate { get; }
    public long TotalSamples { get; private set; }

    public FlacReader(string path)
    {
        _file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        try
        {
            Span<byte> head = stackalloc byte[4];
            _file.ReadExactly(head);
            if (!head.SequenceEqual("fLaC"u8)) throw new InvalidDataException("Not a FLAC file.");
            bool last = false, found = false;
            byte[] info = new byte[34];
            while (!last)
            {
                _file.ReadExactly(head);
                last = (head[0] & 0x80) != 0;
                int length = (head[1] << 16) | (head[2] << 8) | head[3];
                if ((head[0] & 0x7F) == 0 && length >= 34)
                {
                    _file.ReadExactly(info);
                    found = true;
                    length -= 34;
                }
                _file.Seek(length, SeekOrigin.Current);
            }
            if (!found) throw new InvalidDataException("The FLAC file has no stream information.");
            int minimumBlock = BinaryPrimitives.ReadUInt16BigEndian(info);
            _blockSize = BinaryPrimitives.ReadUInt16BigEndian(info.AsSpan(2));
            int maximumFrame = (info[7] << 16) | (info[8] << 8) | info[9];
            ulong packed = BinaryPrimitives.ReadUInt64BigEndian(info.AsSpan(10));
            SampleRate = (int)(packed >> 44);
            if ((int)((packed >> 41) & 7) != 0) throw new InvalidDataException("Only mono FLAC captures are supported.");
            BitsPerSample = (int)((packed >> 36) & 31) + 1;
            if (BitsPerSample > 24) throw new InvalidDataException($"{BitsPerSample}-bit FLAC captures are not supported.");
            TotalSamples = (long)(packed & 0xF_FFFF_FFFF);
            _fixedBlocks = minimumBlock == _blockSize;
            _firstFrame = _file.Position;
            _maximumFrameBytes = Math.Max(maximumFrame, _blockSize * ((BitsPerSample + 7) / 8) + 256);
            _nextOffset = _firstFrame;
            // A capture stopped abruptly may not record its length.
            if (TotalSamples == 0) TotalSamples = FindEnd();
        }
        catch
        {
            _file.Dispose();
            throw;
        }
    }

    public void Dispose() => _file.Dispose();

    /// <summary>Copies the samples from <paramref name="start"/>; false when the window
    /// is not entirely inside the file. Damaged frames read as zeros.</summary>
    public bool Read(long start, Span<float> destination)
    {
        long end = start + destination.Length;
        if (start < 0 || end > TotalSamples) return false;
        destination.Clear();

        // Keep about one window of history: the caller moves mostly forward.
        long oldest = start - destination.Length;
        _frames.RemoveAll(frame => frame.Start + frame.Samples.Length <= oldest);
        bool covered = _frames.Count > 0 && _frames[0].Start <= start;
        if (!covered && (_nextSample > start || start - _nextSample > 64L * _blockSize))
        {
            _frames.Clear();
            Seek(start);
        }
        while (_nextSample < end)
        {
            if (!ReadFrame(start)) break;
        }
        foreach (var (frameStart, samples) in _frames)
        {
            long from = Math.Max(start, frameStart), to = Math.Min(end, frameStart + samples.Length);
            for (long i = from; i < to; i++) destination[(int)(i - start)] = samples[i - frameStart];
        }
        return true;
    }

    /// <summary>Advances over the next frame, decoding it unless it ends before
    /// <paramref name="needed"/>; false at the end of the file.</summary>
    private bool ReadFrame(long needed)
    {
        if (!TryFindHeader(_nextOffset, out var header)) return false;
        if (header.Sample + header.BlockSize <= needed)
        {
            _nextOffset = header.Offset + header.Length;
            _nextSample = header.Sample + header.BlockSize;
            return true;
        }
        Ensure(header.Offset, _maximumFrameBytes + 16);
        var bytes = _buffer.AsSpan((int)(header.Offset - _bufferStart), (int)Math.Min(_bufferLength - (header.Offset - _bufferStart), _maximumFrameBytes + 16));
        var samples = new int[header.BlockSize];
        int length = DecodeFrame(bytes, header, samples);
        if (length < 0)
        {
            // Damaged: leave its samples at zero and look for the next header.
            _nextOffset = header.Offset + header.Length;
            _nextSample = header.Sample + header.BlockSize;
            return true;
        }
        _frames.Add((header.Sample, samples));
        _nextOffset = header.Offset + length;
        _nextSample = header.Sample + header.BlockSize;
        return true;
    }

    private void Seek(long sample)
    {
        long low = _firstFrame, high = _file.Length;
        long offset = low, at = 0;
        while (high - low > 1 << 18)
        {
            long middle = low + (high - low) / 2;
            if (TryFindHeader(middle, out var header, checkSequence: false) && header.Sample <= sample)
            {
                low = header.Offset;
                offset = header.Offset;
                at = header.Sample;
            }
            else
            {
                high = middle;
            }
        }
        _nextOffset = offset;
        _nextSample = at;
    }

    private long FindEnd()
    {
        long offset = Math.Max(_firstFrame, _file.Length - 4L * _maximumFrameBytes), end = 0;
        while (TryFindHeader(offset, out var header, checkSequence: false))
        {
            end = header.Sample + header.BlockSize;
            offset = header.Offset + header.Length;
        }
        return end;
    }

    private readonly record struct FrameHeader(long Offset, int Length, long Sample, int BlockSize, int Bits);

    /// <summary>First valid frame header at or after a byte position.</summary>
    private bool TryFindHeader(long offset, out FrameHeader header, bool checkSequence = true)
    {
        header = default;
        while (true)
        {
            Ensure(offset, 1 << 16);
            int at = (int)(offset - _bufferStart), available = _bufferLength - at;
            if (available < 6) return false;
            var span = _buffer.AsSpan(at, available);
            int scan = 0;
            while (scan < span.Length - 6)
            {
                int hit = span[scan..].IndexOf((byte)0xFF);
                if (hit < 0) { scan = span.Length - 6; break; }
                scan += hit;
                if (scan >= span.Length - 6) break;
                if ((span[scan + 1] & 0xFE) == 0xF8
                    && ParseHeader(span[scan..], offset + scan, out header)
                    && (!checkSequence || (header.Sample >= _nextSample && header.Sample <= _nextSample + 512L * _blockSize)))
                    return true;
                scan++;
            }
            if (_bufferStart + _bufferLength >= _file.Length) return false;
            offset += Math.Max(1, Math.Min(scan, span.Length - 20));
        }
    }

    private bool ParseHeader(ReadOnlySpan<byte> data, long offset, out FrameHeader header)
    {
        header = default;
        if (data.Length < 16 && offset + 16 < _file.Length) return false;
        bool variable = (data[1] & 1) != 0;
        int blockCode = data[2] >> 4, rateCode = data[2] & 15, channels = data[3] >> 4, sizeCode = (data[3] >> 1) & 7;
        if (blockCode == 0 || rateCode == 15 || channels != 0 || sizeCode == 3 || (data[3] & 1) != 0) return false;
        int position = 4;
        // UTF-8 style frame or sample number.
        int first = data[position++];
        long number;
        if (first < 0x80) number = first;
        else
        {
            int extra = BitOperations.LeadingZeroCount((uint)(~first & 0xFF) << 24) - 1;
            if (extra is < 1 or > 6 || data.Length < position + extra + 6) return false;
            number = extra == 6 ? 0 : first & ((1 << (6 - extra)) - 1);
            for (int i = 0; i < extra; i++)
            {
                int next = data[position++];
                if ((next & 0xC0) != 0x80) return false;
                number = (number << 6) | (uint)(next & 0x3F);
            }
        }
        if (data.Length < position + 5) return false;
        int block = blockCode switch
        {
            1 => 192,
            <= 5 => 576 << (blockCode - 2),
            6 => data[position++] + 1,
            7 => ((data[position++] << 8) | data[position++]) + 1,
            _ => 256 << (blockCode - 8),
        };
        if (rateCode == 12) position++;
        else if (rateCode is 13 or 14) position += 2;
        if (position >= data.Length) return false;
        byte crc = 0;
        for (int i = 0; i < position; i++) crc = Crc8Table[crc ^ data[i]];
        if (crc != data[position]) return false;
        long sample = variable ? number : number * _blockSize;
        if (TotalSamples > 0 && sample >= TotalSamples) return false;
        int bits = sizeCode switch { 1 => 8, 2 => 12, 4 => 16, 5 => 20, 6 => 24, 0 => BitsPerSample, _ => 32 };
        if (bits != BitsPerSample) return false;
        header = new FrameHeader(offset, position + 1, sample, block, bits);
        return true;
    }

    private void Ensure(long offset, int count)
    {
        if (offset >= _bufferStart && offset + count <= _bufferStart + _bufferLength) return;
        if (offset >= _bufferStart && _bufferStart + _bufferLength >= _file.Length && offset <= _file.Length) return;
        int size = Math.Max(count, 1 << 20);
        if (_buffer.Length < size) _buffer = new byte[size];
        _file.Position = Math.Min(offset, _file.Length);
        _bufferStart = offset;
        _bufferLength = _file.ReadAtLeast(_buffer.AsSpan(0, size), size, throwOnEndOfStream: false);
    }

    // ---------------------------------------------------------------- decoding

    /// <summary>Decodes a frame; returns its length in bytes, or -1 when damaged.</summary>
    private static int DecodeFrame(ReadOnlySpan<byte> data, FrameHeader header, int[] samples)
    {
        var reader = new BitReader(data, header.Length);
        if (!DecodeSubframe(ref reader, samples, header.Bits)) return -1;
        int end = reader.AlignedPosition;
        if (end + 2 > data.Length) return -1;
        ushort crc = 0;
        for (int i = 0; i < end; i++) crc = (ushort)((crc << 8) ^ Crc16Table[(crc >> 8) ^ data[i]]);
        return crc == ((data[end] << 8) | data[end + 1]) ? end + 2 : -1;
    }

    private static bool DecodeSubframe(ref BitReader reader, int[] samples, int bits)
    {
        if (reader.Read(1) != 0) return false;
        int type = (int)reader.Read(6), wasted = 0;
        if (reader.Read(1) != 0) wasted = reader.ReadUnary() + 1;
        bits -= wasted;
        if (bits < 1) return false;
        int count = samples.Length;
        if (type == 0)
        {
            Array.Fill(samples, reader.ReadSigned(bits));
        }
        else if (type == 1)
        {
            for (int i = 0; i < count; i++) samples[i] = reader.ReadSigned(bits);
        }
        else if (type is >= 8 and <= 12)
        {
            int order = type - 8;
            if (order > count) return false;
            for (int i = 0; i < order; i++) samples[i] = reader.ReadSigned(bits);
            if (!DecodeResidual(ref reader, samples, order)) return false;
            switch (order)
            {
                case 1: for (int i = 1; i < count; i++) samples[i] += samples[i - 1]; break;
                case 2: for (int i = 2; i < count; i++) samples[i] += 2 * samples[i - 1] - samples[i - 2]; break;
                case 3: for (int i = 3; i < count; i++) samples[i] += 3 * samples[i - 1] - 3 * samples[i - 2] + samples[i - 3]; break;
                case 4: for (int i = 4; i < count; i++) samples[i] += 4 * samples[i - 1] - 6 * samples[i - 2] + 4 * samples[i - 3] - samples[i - 4]; break;
            }
        }
        else if (type >= 32)
        {
            int order = type - 31;
            if (order > count) return false;
            for (int i = 0; i < order; i++) samples[i] = reader.ReadSigned(bits);
            int precision = (int)reader.Read(4) + 1;
            int shift = reader.ReadSigned(5);
            if (precision == 16 || shift < 0) return false;
            Span<int> coefficients = stackalloc int[order];
            for (int i = order - 1; i >= 0; i--) coefficients[i] = reader.ReadSigned(precision); // oldest sample first
            if (!DecodeResidual(ref reader, samples, order)) return false;
            if (bits + precision + BitOperations.Log2((uint)order) + 1 <= 32)
            {
                for (int i = order; i < count; i++)
                {
                    var history = samples.AsSpan(i - order, order);
                    int sum = 0;
                    for (int j = 0; j < coefficients.Length; j++) sum += coefficients[j] * history[j];
                    samples[i] += sum >> shift;
                }
            }
            else
            {
                for (int i = order; i < count; i++)
                {
                    var history = samples.AsSpan(i - order, order);
                    long sum = 0;
                    for (int j = 0; j < coefficients.Length; j++) sum += (long)coefficients[j] * history[j];
                    samples[i] += (int)(sum >> shift);
                }
            }
        }
        else
        {
            return false;
        }
        if (wasted > 0)
            for (int i = 0; i < count; i++) samples[i] <<= wasted;
        return !reader.Overrun;
    }

    private static bool DecodeResidual(ref BitReader reader, int[] samples, int order)
    {
        int method = (int)reader.Read(2);
        if (method > 1) return false;
        int parameterBits = method == 0 ? 4 : 5, escape = (1 << parameterBits) - 1;
        int partitionOrder = (int)reader.Read(4), partitions = 1 << partitionOrder;
        int size = samples.Length >> partitionOrder;
        if (size << partitionOrder != samples.Length || size < order) return false;
        int position = order;
        for (int partition = 0; partition < partitions; partition++)
        {
            int end = (partition + 1) * size;
            int parameter = (int)reader.Read(parameterBits);
            if (parameter == escape)
            {
                int raw = (int)reader.Read(5);
                for (; position < end; position++) samples[position] = raw == 0 ? 0 : reader.ReadSigned(raw);
            }
            else if (!reader.ReadRice(samples.AsSpan(position, end - position), parameter))
            {
                return false;
            }
            position = end;
        }
        return !reader.Overrun;
    }

    private ref struct BitReader(ReadOnlySpan<byte> data, int position)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _position = position;   // next byte to load
        private ulong _bits;                // unread bits, left aligned
        private int _count;

        public readonly bool Overrun => _position - _count / 8 > _data.Length;
        public readonly int AlignedPosition => _position - _count / 8;

        private void Fill()
        {
            if (_position + 8 <= _data.Length)
            {
                ulong next = BinaryPrimitives.ReadUInt64BigEndian(_data[_position..]);
                int bytes = (64 - _count) >> 3;
                if (bytes == 0) return;
                if (bytes < 8) next &= ~(ulong.MaxValue >> (bytes * 8));
                _bits |= next >> _count;
                _position += bytes;
                _count += bytes * 8;
                return;
            }
            while (_count <= 56)
            {
                // Past the end zeros are read; Overrun reports it.
                ulong value = _position < _data.Length ? _data[_position] : (byte)0;
                _bits |= value << (56 - _count);
                _position++;
                _count += 8;
            }
        }

        public uint Read(int count)
        {
            if (count == 0) return 0;
            if (_count < count) Fill();
            uint value = (uint)(_bits >> (64 - count));
            _bits <<= count;
            _count -= count;
            return value;
        }

        public int ReadSigned(int count)
        {
            if (count == 0) return 0;
            return (int)(Read(count) << (32 - count)) >> (32 - count);
        }

        public int ReadUnary()
        {
            int zeros = 0;
            while (true)
            {
                if (_count < 32) Fill();
                if (_bits != 0)
                {
                    int leading = BitOperations.LeadingZeroCount(_bits);
                    if (leading < _count)
                    {
                        _bits = leading == 63 ? 0 : _bits << (leading + 1);
                        _count -= leading + 1;
                        return zeros + leading;
                    }
                }
                zeros += _count;
                _bits = 0;
                _count = 0;
                if (_position > _data.Length + 16) return zeros;
            }
        }

        public bool ReadRice(Span<int> destination, int parameter)
        {
            for (int i = 0; i < destination.Length; i++)
            {
                if (_count < 48) Fill();
                int leading = BitOperations.LeadingZeroCount(_bits);
                uint value;
                if (leading + 1 + parameter <= _count)
                {
                    ulong rest = _bits << leading << 1;
                    value = ((uint)leading << parameter) | (parameter == 0 ? 0 : (uint)(rest >> (64 - parameter)));
                    _bits = rest << parameter;
                    _count -= leading + 1 + parameter;
                }
                else
                {
                    int quotient = ReadUnary();
                    value = ((uint)quotient << parameter) | Read(parameter);
                    if (Overrun) return false;
                }
                destination[i] = (int)(value >> 1) ^ -(int)(value & 1);
            }
            return true;
        }
    }

    private static readonly byte[] Crc8Table = BuildCrc8();
    private static readonly ushort[] Crc16Table = BuildCrc16();

    private static byte[] BuildCrc8()
    {
        var table = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            int value = i;
            for (int bit = 0; bit < 8; bit++) value = (value & 0x80) != 0 ? (value << 1) ^ 0x07 : value << 1;
            table[i] = (byte)value;
        }
        return table;
    }

    private static ushort[] BuildCrc16()
    {
        var table = new ushort[256];
        for (int i = 0; i < 256; i++)
        {
            int value = i << 8;
            for (int bit = 0; bit < 8; bit++) value = (value & 0x8000) != 0 ? (value << 1) ^ 0x8005 : value << 1;
            table[i] = (ushort)value;
        }
        return table;
    }
}
