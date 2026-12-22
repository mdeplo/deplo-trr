using System.Buffers.Binary;

namespace TeletextRecoveReese.Core;

/// <summary>What <see cref="VhsRfVbiExtractor"/> found in an RF capture.</summary>
public sealed record VhsRfVbiResult(long Fields, double SampleRate, TimeSpan Elapsed);

/// <summary>
/// Reads only the VBI lines of a PAL VHS RF capture (cx card or similar, mono FLAC),
/// without decoding the pictures to a .tbc (fork, see RF_CAPTURES.md). The vertical
/// sync of every field is found where the previous one predicts it; a window of some 30
/// lines is demodulated around it and its lines are aligned on their sync pulses, as
/// vhs-decode does. The output has the layout of a VBI-only .tbc: 16 lines of 1135
/// unsigned 16-bit samples per field, rows 6 to 21 of the .tbc field.
/// </summary>
public static class VhsRfVbiExtractor
{
    public const int LineLength = 1135, FirstRow = 6, Rows = 16;
    /// <summary>Preset that reads the output.</summary>
    public const string PresetName = "VHS-decode VBI-only TBC";
    /// <summary>cx card at its default 8 fsc crystal.</summary>
    public const double CxRate = 8 * 315e6 / 88;

    private static readonly double[] KnownRates = [CxRate, 40e6, CxRate * 1.25, 20e6];
    private const double SegmentSeconds = 8;

    /// <summary>Where the lines of a capture are kept: next to it, reusable.</summary>
    public static string PathFor(string flacPath) =>
        Path.Combine(Path.GetDirectoryName(flacPath) ?? "", Path.GetFileNameWithoutExtension(flacPath) + ".rf.vbi");

    /// <summary>Extracts the VBI lines. The sample rate written in the FLAC file is
    /// ignored, as captures store a nominal one: pass it, or leave null to try the usual ones.</summary>
    public static async Task<VhsRfVbiResult> ExtractAsync(
        string flacPath, Stream output, double? sampleRate = null,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        if (sampleRate is < 14e6 or > 80e6)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "The RF sample rate must be between 14 and 80 MHz.");
        var timer = System.Diagnostics.Stopwatch.StartNew();
        long total;
        using (var probe = new FlacReader(flacPath)) total = probe.TotalSamples;
        double rate = sampleRate ?? await Task.Run(() => DetectSampleRate(flacPath, total, cancellationToken), cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("No PAL VHS video was found in this FLAC file. It must be the RF signal of the tape, captured at 28.6, 35.8, 40 or 20 MHz.");

        long segment = (long)(SegmentSeconds * rate);
        int segments = (int)Math.Max(1, (total + segment - 1) / segment), next = 0;
        int workers = Math.Clamp(Environment.ProcessorCount, 1, 16);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pending = new Queue<Task<List<byte[]>>>();
        var idle = new System.Collections.Concurrent.ConcurrentBag<Decoder>();
        long fields = 0;
        try
        {
            // Segments run in parallel and are written in order.
            for (int done = 0; done < segments; done++)
            {
                while (next < segments && pending.Count < workers)
                {
                    int index = next++;
                    pending.Enqueue(Task.Run(() =>
                    {
                        if (!idle.TryTake(out var decoder)) decoder = new Decoder(flacPath, rate);
                        try { return decoder.ReadSegment(index * segment, Math.Min(total, (index + 1) * segment), stop.Token); }
                        finally { idle.Add(decoder); }
                    }, stop.Token));
                }
                var lines = await pending.Dequeue().ConfigureAwait(false);
                foreach (byte[] field in lines) await output.WriteAsync(field, stop.Token).ConfigureAwait(false);
                fields += lines.Count;
                progress?.Report((done + 1) * 100.0 / segments);
            }
        }
        finally
        {
            stop.Cancel();
            try { await Task.WhenAll(pending).ConfigureAwait(false); } catch { }
            foreach (var decoder in idle) decoder.Dispose();
        }
        return new VhsRfVbiResult(fields, rate, timer.Elapsed);
    }

    /// <summary>The usual rate at which most places of the capture show PAL fields.</summary>
    internal static double? DetectSampleRate(string flacPath, long total, CancellationToken cancellationToken)
    {
        const int Places = 12;
        var found = new int[KnownRates.Length];
        Parallel.For(0, KnownRates.Length, new ParallelOptions { CancellationToken = cancellationToken }, r =>
        {
            using var decoder = new Decoder(flacPath, KnownRates[r]);
            for (int place = 0; place < Places; place++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (decoder.HasField((long)(total * (place + 0.5) / Places))) found[r]++;
            }
        });
        int best = Array.IndexOf(found, found.Max());
        return found[best] == 0 ? null : KnownRates[best];
    }

    private readonly record struct Field(double VerticalSync, byte[] Lines);

    private sealed class Decoder : IDisposable
    {
        private const double Lead = 5;              // lines read before the vertical sync
        private const int LastRow = FirstRow + Rows; // its start ends the last line
        private const int Offset = 3;               // vhs-decode numbers these rows from here
        private const double SyncHz = 3.8e6, BlankHz = 4.1e6, HzPerIre = 7000, SyncIre = -300.0 / 7;
        private const double MinimumScore = 0.35;

        private readonly FlacReader _reader;
        private readonly VhsRfDemodulator _demodulator;
        private readonly double _line, _field, _microsecond;
        private readonly int _block, _decimation;
        private readonly float[] _window;
        private readonly double[] _video, _sync;
        private readonly int[] _running;

        public Decoder(string path, double rate)
        {
            _line = rate * 64e-6;
            _field = _line * 312.5;
            _microsecond = rate / 1e6;
            _block = 4096;
            while (_block < _line * (Lead + LastRow + 1.5) + 2048) _block *= 2;
            _decimation = Math.Max(1, (int)(rate / 4.8e6));
            _window = new float[_block];
            _demodulator = new VhsRfDemodulator(rate, _block);
            _video = _demodulator.Video;
            _sync = _demodulator.Sync;
            _running = new int[_block / _decimation + 2];
            _reader = new FlacReader(path);
        }

        public void Dispose() => _reader.Dispose();

        /// <summary>The fields whose vertical sync is in [from, to).</summary>
        public List<byte[]> ReadSegment(long from, long to, CancellationToken cancellationToken)
        {
            var result = new List<byte[]>();
            double position = Math.Max(0, from - 1.2 * _field), period = _field, lead = Lead * _line;
            double? last = null;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Field? field;
                if (last is { } previous)
                {
                    double expected = previous + period;
                    if (!TryRead(expected - lead, out field)) break;
                    if (field is null || Math.Abs(field.Value.VerticalSync - expected) > 3 * _line)
                    {
                        // Lost: a jump, or the end of a recording. Search again.
                        position = previous + 0.5 * _field;
                        last = null;
                        continue;
                    }
                    period = Math.Clamp(0.9 * period + 0.1 * (field.Value.VerticalSync - previous), 0.98 * _field, 1.02 * _field);
                }
                else
                {
                    if (position >= to || !TryRead(position, out field)) break;
                    if (field is null)
                    {
                        position += (_block - 2048) - 9 * _line; // overlap a whole vertical sync
                        continue;
                    }
                    // Again, with the vertical sync at its place so that every line fits.
                    if (!TryRead(Math.Max(0, field.Value.VerticalSync - lead), out var centred)) break;
                    if (centred is not null) field = centred;
                }
                last = field.Value.VerticalSync;
                if (last >= to) break;
                if (last >= from) result.Add(field.Value.Lines);
            }
            return result;
        }

        public bool HasField(long from)
        {
            double step = (_block - 2048) - 9 * _line;
            for (double position = from; position < from + 1.1 * _field; position += step)
            {
                if (!TryRead(position, out var field)) return false;
                if (field is null) continue;
                // The next field must be where this rate puts it.
                double expected = field.Value.VerticalSync + _field;
                return TryRead(expected - Lead * _line, out var second) && second is not null
                    && Math.Abs(second.Value.VerticalSync - expected) < 3 * _line;
            }
            return false;
        }

        /// <summary>False at the end of the capture; a null field when the window has no
        /// vertical sync followed by lines.</summary>
        private bool TryRead(double start, out Field? field)
        {
            field = null;
            long first = (long)start;
            if (!_reader.Read(first, _window)) return false;
            _demodulator.Demodulate(_window);

            // Nominal carrier first, then the levels of this window: other recorders use
            // other ones. The sync tips are its lowest twentieth.
            double threshold = (SyncHz + BlankHz) / 2;
            double score = FindVerticalSync(threshold, out double vertical);
            if (score < 0.6)
            {
                double other = LowLevel() + (BlankHz - SyncHz) / 2;
                double otherScore = FindVerticalSync(other, out double otherVertical);
                if (otherScore > score) (score, vertical, threshold) = (otherScore, otherVertical, other);
            }
            if (score < MinimumScore || vertical + 7 * _line >= _block) return true;

            double tip = MeanMedian((int)vertical, (int)(vertical + 2.5 * _line), threshold, below: true, SyncHz);
            double blank = MeanMedian((int)(vertical + 3 * _line), (int)(vertical + 7 * _line), threshold, below: false, BlankHz);
            double shift = BlankHz - blank;     // blanking to its nominal level
            for (int i = 0; i < _block; i++) { _video[i] += shift; _sync[i] += shift; }
            threshold = (tip + blank) / 2 + shift;
            FindVerticalSync(threshold, out vertical);

            var lines = LocateLines(ref vertical, threshold);
            if (lines is null) return true;
            Refine(lines, threshold);
            field = new Field(first + vertical, Resample(lines));
            return true;
        }

        private double LowLevel()
        {
            var values = new double[(_block - 2048) / 8];
            for (int i = 0; i < values.Length; i++) values[i] = _sync[1024 + 8 * i];
            Array.Sort(values);
            return values[values.Length / 20];
        }

        private double MeanMedian(int from, int to, double threshold, bool below, double fallback)
        {
            var values = new List<double>(Math.Max(0, to - from));
            for (int i = Math.Max(0, from); i < Math.Min(_block, to); i++)
                if (_sync[i] < threshold == below) values.Add(_sync[i]);
            if (values.Count == 0) return fallback;
            values.Sort();
            return values[values.Count / 2];
        }

        /// <summary>Best match of the five equalising, five broad and five equalising
        /// pulses, from -1 to 1, and the start of the first broad one.</summary>
        private double FindVerticalSync(double threshold, out double position)
        {
            int count = _block / _decimation, halfLine = (int)(_line / 2 / _decimation);
            int edge = 1024 / _decimation;
            _running[0] = 0;
            for (int i = 0; i < count; i++)
            {
                bool low = i >= edge && i < count - edge && _sync[i * _decimation + _decimation / 2] < threshold;
                _running[i + 1] = _running[i] + (low ? 1 : -1);
            }
            int narrow = (int)Math.Round(2.35 * _microsecond / _decimation), broad = (int)Math.Round(27.3 * _microsecond / _decimation);
            int length = 15 * halfLine, high = 10 * narrow + 5 * broad;
            double mean = (2.0 * high - length) / length;
            double norm = high * (1 - mean) + (length - high) * (1 + mean);
            double best = double.NegativeInfinity;
            int at = 0;
            for (int i = 0; i + length <= count; i++)
            {
                int inside = 0;
                for (int pulse = 0; pulse < 15; pulse++)
                {
                    int start = i + pulse * halfLine;
                    inside += _running[start + (pulse is >= 5 and < 10 ? broad : narrow)] - _running[start];
                }
                int all = _running[i + length] - _running[i];
                double value = 2.0 * inside - all - mean * all;
                if (value > best) { best = value; at = i; }
            }
            position = at * _decimation + 2.5 * _line;
            return best / norm;
        }

        /// <summary>Start of rows -3 to 22 of the field from the falling edges of its
        /// sync pulses, or null when they do not make a field.</summary>
        private double[]? LocateLines(ref double vertical, double threshold)
        {
            var line = new List<double>();
            var offsets = new List<double>();
            int fall = -1;
            for (int i = 1; i < _block; i++)
            {
                bool before = _sync[i - 1] < threshold, now = _sync[i] < threshold;
                if (now && !before) fall = i - 1;
                if (now || !before || fall < 0) continue;
                double width = (i - 1 - fall) / _microsecond;
                if (width is > 20 and < 32)
                    for (int pulse = 0; pulse < 5; pulse++)
                    {
                        double offset = fall - vertical - pulse * _line / 2;
                        if (Math.Abs(offset) < 5 * _microsecond) offsets.Add(offset);
                    }
                if (width is > 3 and < 7) line.Add(fall);
                fall = -1;
            }
            if (offsets.Count > 0)
            {
                offsets.Sort();
                vertical += (offsets[(offsets.Count - 1) / 2] + offsets[offsets.Count / 2]) / 2;
            }

            // Lines start on a broad pulse in one field, between two in the other.
            double cos = 0, sin = 0;
            int seen = 0;
            foreach (double pulse in line)
            {
                double phase = (pulse - vertical) / _line;
                if (phase is <= 5 or >= 26) continue;
                cos += Math.Cos(2 * Math.PI * phase);
                sin += Math.Sin(2 * Math.PI * phase);
                seen++;
            }
            if (seen < 6 || Math.Sqrt(cos * cos + sin * sin) < 0.4 * seen) return null;
            double row0 = cos > 0 ? vertical : vertical + _line / 2;

            var rows = new double[LastRow + Offset + 1];
            Array.Fill(rows, double.NaN);
            double drift = 0;
            int found = 0, next = 0;
            for (int row = 4; row <= LastRow; row++)
            {
                double expected = row0 + row * _line + drift;
                while (next + 1 < line.Count && Math.Abs(line[next + 1] - expected) <= Math.Abs(line[next] - expected)) next++;
                if (Math.Abs(line[next] - expected) >= 4 * _microsecond) continue;
                rows[row + Offset] = line[next];
                drift += 0.5 * (line[next] - expected);
                found++;
            }
            if (found < 8) return null;
            int firstKnown = Array.FindIndex(rows, value => !double.IsNaN(value));
            for (int i = firstKnown - 1; i >= 0; i--) rows[i] = rows[i + 1] - _line;
            for (int i = firstKnown + 1; i < rows.Length; i++)
            {
                if (!double.IsNaN(rows[i])) continue;
                int known = Array.FindIndex(rows, i, value => !double.IsNaN(value));
                rows[i] = rows[i - 1] + (known < 0 ? _line : (rows[known] - rows[i - 1]) / (known - i + 1));
            }
            return rows;
        }

        // -------------------------------------------- line starts, after vhs-decode

        /// <summary>Moves every line start to the crossing half way between the levels of
        /// its own sync tip and porch, taken on the rising edge when that one is clean.</summary>
        private void Refine(double[] rows, double threshold)
        {
            double microsecond = (int)_microsecond, width = (int)(4.7 * _microsecond); // whole samples, like vhs-decode
            double low = BlankHz - 65 * HzPerIre, middle = BlankHz + 30 * HzPerIre, high = BlankHz + 110 * HzPerIre;
            double previousPorch = -1;
            for (int i = 4 + Offset; i < rows.Length; i++)
            {
                double original = rows[i], refined = original;
                int from = (int)Math.Round(original - microsecond);
                double fall = Crossing(from, threshold, (int)(2 * microsecond), 0);
                double rise = Crossing((int)(from + width - microsecond), threshold, (int)Math.Round(width) * 2, 1);
                if (!double.IsNaN(fall) && InRange(fall - 0.75 * microsecond, fall + 3.5 * microsecond, low, high, out double top))
                {
                    double porch = top < middle ? Mean(fall + 8 * microsecond, fall + 9 * microsecond)
                        : previousPorch > 0 ? previousPorch : Mean(fall - microsecond, fall - 0.5 * microsecond);
                    double tip = Mean(fall + microsecond, fall + 2.5 * microsecond);
                    double crossing = Crossing(from, (porch + tip) / 2, 400, 0);
                    if (Math.Abs(crossing - fall) < microsecond / 2)
                    {
                        refined = crossing;
                        previousPorch = porch;
                    }
                    else if (previousPorch > 0)
                    {
                        crossing = Crossing(from, (previousPorch + tip) / 2, 400, 0);
                        if (Math.Abs(crossing - fall) < microsecond / 2) refined = crossing;
                    }
                }
                if (!double.IsNaN(rise))
                {
                    double start = rise - width;
                    if (InRange(start - 0.75 * microsecond, start + 8 * microsecond, low, middle, out _))
                    {
                        double porch = Mean(start + width + microsecond, start + width + 2 * microsecond);
                        double tip = Mean(start + microsecond, start + 2.5 * microsecond);
                        double crossing = Crossing((int)(from + width - microsecond), (porch + tip) / 2, 400, 0);
                        double candidate = rise - width + 2.25 * _microsecond / 40;
                        if (Math.Abs(crossing - rise) < microsecond / 2 && Math.Abs(candidate - refined) < 2 * microsecond)
                        {
                            refined = candidate;
                            previousPorch = porch;
                        }
                    }
                }
                rows[i] = refined;
            }
        }

        /// <summary>First crossing of a level from a position, NaN when there is none.
        /// Edge 1 is rising, 0 whichever the starting level allows.</summary>
        private double Crossing(int start, double target, int count, int edge)
        {
            if (start < 1 || start >= _block) return double.NaN;
            bool rising = edge == 1 || _sync[start] < target;
            if (rising && _sync[start] > target) return double.NaN;
            for (int i = start; i < Math.Min(_block, start + count + 1); i++)
            {
                if (rising ? _sync[i] < target : _sync[i] > target) continue;
                double a = _sync[i - 1] - target, b = _sync[i] - target;
                return i - 1 + (b - a == 0 ? 0 : -a / (b - a));
            }
            return double.NaN;
        }

        private double Mean(double from, double to)
        {
            int first = Math.Clamp((int)Math.Round(from), 0, _block), last = Math.Clamp((int)Math.Round(to), first, _block);
            double sum = 0;
            for (int i = first; i < last; i++) sum += _sync[i];
            return last > first ? sum / (last - first) : 0;
        }

        private bool InRange(double from, double to, double low, double high, out double maximum)
        {
            int first = (int)Math.Round(from), last = (int)Math.Round(to);
            maximum = double.NegativeInfinity;
            if (first < 0 || last > _block) return false;
            for (int i = first; i < last; i++)
            {
                if (_sync[i] < low || _sync[i] > high) return false;
                maximum = Math.Max(maximum, _sync[i]);
            }
            return last > first;
        }

        /// <summary>The lines at 1135 samples each, in the levels of a .tbc.</summary>
        private byte[] Resample(double[] rows)
        {
            var bytes = new byte[Rows * LineLength * 2];
            const double Scale = (0xD300 - 0x0100) / (100 - SyncIre);
            for (int row = 0; row < Rows; row++)
            {
                double start = rows[FirstRow + Offset + row], length = rows[FirstRow + Offset + row + 1] - start;
                for (int i = 0; i < LineLength; i++)
                {
                    double position = Math.Clamp(start + length * i / LineLength, 1, _block - 3);
                    int at = (int)position;
                    double x = position - at, p0 = _video[at - 1], p1 = _video[at], p2 = _video[at + 1], p3 = _video[at + 2];
                    double value = p1 + 0.5 * x * (p2 - p0 + x * (2 * p0 - 5 * p1 + 4 * p2 - p3 + x * (3 * (p1 - p2) + p3 - p0)));
                    double level = ((value - BlankHz) / HzPerIre - SyncIre) * Scale + 256;
                    BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan((row * LineLength + i) * 2), (ushort)Math.Clamp(level + 0.5, 0, 65535));
                }
            }
            return bytes;
        }
    }
}
