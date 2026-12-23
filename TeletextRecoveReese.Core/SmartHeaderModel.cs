using System.Numerics;
using System.Text;

namespace TeletextRecoveReese.Core;

/// <summary>A continuous stretch of a recording: a jump of the header clock means
/// the tape was paused or cut, or the channel changed.</summary>
public sealed class RecordingSegment
{
    public int FirstPacket { get; init; }
    public int EndPacket { get; init; }
    public TimeSpan? Start { get; init; }
    public TimeSpan? End { get; init; }
    /// <summary>Seconds from the end of the previous segment (negative: the clock
    /// went back, usually another channel).</summary>
    public double? JumpSeconds { get; init; }
    public int Headers { get; init; }
    public int ClockReadings { get; init; }
    /// <summary>The rebuilt header text of the segment, clock at its start.</summary>
    public string HeaderText { get; init; } = string.Empty;
    /// <summary>The service name in the header, without page number, date and
    /// clock; empty when no name could be read.</summary>
    public string ServiceName { get; init; } = string.Empty;
    /// <summary>The date as the service writes it ("Sab 01 Lug"), or empty.</summary>
    public string ServiceDate { get; init; } = string.Empty;
    /// <summary>Decimal pages whose header shows this service.</summary>
    public int Pages { get; init; }
    internal SmartHeaderModel.ServiceLabel Label { get; init; } = SmartHeaderModel.ServiceLabel.None;

    /// <summary>This piece continued by <paramref name="last"/>.</summary>
    internal RecordingSegment Join(RecordingSegment last, int first, int end, int pages) => new()
    {
        FirstPacket = first, EndPacket = end, Start = Start, End = last.End, JumpSeconds = JumpSeconds,
        Headers = ReferenceEquals(last, this) ? Headers : Headers + last.Headers,
        ClockReadings = ReferenceEquals(last, this) ? ClockReadings : ClockReadings + last.ClockReadings,
        HeaderText = HeaderText, ServiceName = ServiceName, ServiceDate = ServiceDate, Pages = pages, Label = Label,
    };
}

/// <summary>What the smart options found, for display or export.</summary>
public sealed class RecoverySquashReport
{
    public List<RecordingSegment> Segments { get; } = new();
    public List<string> Messages { get; } = new();
    /// <summary>Words changed by the word correction.</summary>
    public List<SmartWordChange> WordChanges { get; } = new();
}

/// <summary>
/// Format-agnostic reconstruction of page headers. Every broadcaster lays out the
/// 32 displayable header characters differently, so nothing is assumed:
/// the clock is searched in every position and shape (HH?MM?SS, HH?MM, HHMMSS) and
/// the one that agrees with the stream position (packets per second, estimated from
/// the data) is kept; the stream is split into continuous segments where
/// clock - time is constant; columns that are the same on every page of a segment
/// (service name, date) are voted over all its headers; the page number column, if
/// the broadcaster writes one, comes from the Hamming page address; the clock of
/// each recovered page is computed for its last complete reception.
/// </summary>
public sealed partial class SmartHeaderModel
{
    private const int Width = 32;

    private sealed class Layout
    {
        public int Start { get; init; }
        public int[] Fields { get; init; } = Array.Empty<int>();
        public int Resolution { get; init; }
        public int Length => Fields[^1] + 2;

        public int Parse(byte[] display)
        {
            int[] values = new int[Fields.Length];
            for (int field = 0; field < Fields.Length; field++)
            {
                int tens = display[Start + Fields[field]] - '0';
                int units = display[Start + Fields[field] + 1] - '0';
                if (tens is < 0 or > 9 || units is < 0 or > 9) return -1;
                values[field] = tens * 10 + units;
            }
            if (values[0] >= 24) return -1;
            for (int field = 1; field < values.Length; field++)
                if (values[field] >= 60) return -1;
            return values[0] * 3600 + values[1] * 60 + (values.Length > 2 ? values[2] : 0);
        }

        public void Render(byte[] target, long seconds)
        {
            int s = (int)(((seconds % 86400) + 86400) % 86400);
            int[] parts = { s / 3600, s % 3600 / 60, s % 60 };
            for (int field = 0; field < Fields.Length; field++)
            {
                target[Start + Fields[field]] = (byte)('0' + parts[field] / 10);
                target[Start + Fields[field] + 1] = (byte)('0' + parts[field] % 10);
            }
        }

        public bool IsClockColumn(int column)
        {
            foreach (int field in Fields)
                if (column == Start + field || column == Start + field + 1) return true;
            return false;
        }

        public override string ToString() =>
            $"{string.Join(":", new[] { "HH", "MM", "SS" }.Take(Fields.Length))} at column {Start}";
    }

    private sealed class Segment
    {
        public double? Offset;
        public int First, Last, Count;
        public int Start, End;
        public int Headers;
        public byte[] Template = new byte[Width];
        public bool[] Fixed = new bool[Width];
        public int? PageColumn;
        public ServiceLabel Label = ServiceLabel.None;
    }

    private readonly int[] _numbers;
    private readonly byte[][] _display;
    private readonly string?[] _labels;
    private readonly Layout? _clock;
    private readonly double _rate;
    private readonly List<Segment> _segments = new();

    public int HeadersRebuilt { get; private set; }
    public int HeadersRebuiltWithClock { get; private set; }
    public int HeadersLeftVoted { get; private set; }

    private SmartHeaderModel(List<int> numbers, List<byte[]> display, List<string?> labels)
    {
        _numbers = numbers.ToArray();
        _display = display.ToArray();
        _labels = labels.ToArray();
        if (_numbers.Length == 0) return;

        var found = DetectClock();
        if (found is null)
        {
            _segments.Add(new Segment { Start = _numbers.Min(), End = _numbers.Max() + 1 });
        }
        else
        {
            _clock = found.Value.layout;
            _rate = found.Value.rate;
            _segments.AddRange(found.Value.segments);
            for (int index = 0; index + 1 < _segments.Count; index++)
                _segments[index].End = _segments[index + 1].Start = (_segments[index].Last + _segments[index + 1].First) / 2;
            _segments[0].Start = _numbers.Min();
            _segments[^1].End = _numbers.Max() + 1;
        }
        SplitByServiceName();

        for (int k = 0; k < _segments.Count; k++)
        {
            var segment = _segments[k];
            var members = Enumerable.Range(0, _numbers.Length).Where(i => SegmentIndex(_numbers[i]) == k).ToList();
            segment.Headers = members.Count;
            if (members.Count == 0) continue;
            for (int column = 0; column < Width; column++)
            {
                var counts = new int[128];
                foreach (int i in members) counts[_display[i][column]]++;
                int top = 0;
                for (int value = 1; value < 128; value++) if (counts[value] > counts[top]) top = value;
                segment.Template[column] = (byte)top;
                segment.Fixed[column] = counts[top] >= 0.5 * members.Count && !(_clock?.IsClockColumn(column) ?? false);
            }
            segment.PageColumn = FindPageColumn(members);
        }
    }

    /// <summary>Build the model from every header packet of the stream (filler
    /// pages included: their clocks count too).</summary>
    public static SmartHeaderModel Build(IReadOnlyList<byte[]> packets, CancellationToken cancellationToken = default)
    {
        var numbers = new List<int>();
        var display = new List<byte[]>();
        var labels = new List<string?>();
        for (int index = 0; index < packets.Count; index++)
        {
            if ((index & 0xFFF) == 0) cancellationToken.ThrowIfCancellationRequested();
            byte[] packet = packets[index];
            if (packet.Length != 42 || TeletextPacket.IsPadding(packet)) continue;
            var low = Hamming.Decode84(packet[0]);
            var high = Hamming.Decode84(packet[1]);
            if (low.UncorrectableError || high.UncorrectableError) continue;
            int address = low.Value | (high.Value << 4);
            if (((address >> 3) & 0x1F) != 0) continue;
            int magazine = (address & 7) == 0 ? 8 : address & 7;
            var units = Hamming.Decode84(packet[2]);
            var tens = Hamming.Decode84(packet[3]);
            string? label = units.UncorrectableError || tens.UncorrectableError
                ? null
                : $"{magazine}{tens.Value:X}{units.Value:X}";
            var chars = new byte[Width];
            for (int column = 0; column < Width; column++) chars[column] = (byte)(packet[10 + column] & 0x7F);
            numbers.Add(index);
            display.Add(chars);
            labels.Add(label);
        }
        return new SmartHeaderModel(numbers, display, labels);
    }

    public bool HasClock => _clock is not null;
    public string ClockDescription => _clock is null ? "no clock found" : $"{_clock}, {_rate:F1} packets/s";

    /// <summary>Correct the fixed text of every segment with the confusion model:
    /// on bad tapes a letter of the service name can be misread in about half of
    /// the headers (E read as J), so a plain majority is not enough.</summary>
    public void CorrectTemplates(SmartConfusionModel model)
    {
        var votes = new double[128];
        for (int k = 0; k < _segments.Count; k++)
        {
            var segment = _segments[k];
            var members = Enumerable.Range(0, _numbers.Length).Where(i => SegmentIndex(_numbers[i]) == k).ToList();
            if (members.Count == 0) continue;
            for (int column = 0; column < Width; column++)
            {
                if (_clock?.IsClockColumn(column) ?? false) continue;
                Array.Clear(votes);
                foreach (int i in members) votes[_display[i][column]] += 1;
                int chosen = model.DecideTemplate(votes, members.Count);
                double share = votes[chosen] / members.Count;
                bool letter = char.IsLetter((char)chosen);
                if (share >= 0.5 || (letter && share >= 0.25))
                    segment.Fixed[column] = true;
                if (segment.Fixed[column])
                    segment.Template[column] = (byte)chosen;
            }
        }
    }

    /// <summary>Rewrite the displayable part (bytes 10-41) of a recovered header.
    /// The segment template is applied only if the page's own receptions agree with
    /// it on the fixed columns, so another channel's header is never forced on a page.</summary>
    public void Rewrite(byte[] header, IReadOnlyList<PageInstance> versions, int magazine, int page)
    {
        var votes = new int[Width, 128];
        int received = 0;
        foreach (var instance in versions)
        {
            if (instance.Page.RawRows[0] is not { Length: 42 } raw) continue;
            received++;
            for (int column = 0; column < Width; column++) votes[column, raw[10 + column] & 0x7F]++;
        }
        if (received == 0 || _segments.Count == 0) { HeadersLeftVoted++; return; }

        var output = new byte[Width];
        for (int column = 0; column < Width; column++)
        {
            int top = 0;
            for (int value = 1; value < 128; value++) if (votes[column, value] > votes[column, top]) top = value;
            output[column] = (byte)top;
        }

        int lastComplete = LastCompleteReception(versions);
        if (lastComplete < 0) { Write(header, output); HeadersLeftVoted++; return; }

        var segment = _segments[SegmentIndex(lastComplete)];
        int fixedCount = 0, matching = 0, fixedVotes = 0, templateVotes = 0;
        for (int column = 0; column < Width; column++)
        {
            if (!segment.Fixed[column]) continue;
            fixedCount++;
            if (output[column] == segment.Template[column]) matching++;
            for (int value = 0; value < 128; value++) fixedVotes += votes[column, value];
            templateVotes += votes[column, segment.Template[column]];
        }
        double agreement = fixedCount == 0 ? 0 : Math.Max(
            (double)matching / fixedCount,
            fixedVotes == 0 ? 0 : (double)templateVotes / fixedVotes);
        if (fixedCount == 0 || agreement < 0.6)
        {
            Write(header, output);
            HeadersLeftVoted++;
            return;
        }

        for (int column = 0; column < Width; column++)
            if (segment.Fixed[column]) output[column] = segment.Template[column];
        string label = $"{magazine}{page:X2}";
        if (segment.PageColumn is int pageColumn && label.All(char.IsDigit))
            for (int i = 0; i < 3; i++) output[pageColumn + i] = (byte)label[i];
        if (_clock is not null && segment.Offset is double offset)
        {
            double time = offset + lastComplete / _rate;
            if (_clock.Resolution == 60) time = Math.Floor(time / 60) * 60;
            _clock.Render(output, (long)Math.Floor(time + 1e-6));
            HeadersRebuiltWithClock++;
        }
        HeadersRebuilt++;
        Write(header, output);
    }

    /// <summary>The continuous segments of the recording, in stream order.</summary>
    public IReadOnlyList<RecordingSegment> Segments()
    {
        var result = new List<RecordingSegment>();
        double? previousEnd = null;
        foreach (var segment in _segments)
        {
            TimeSpan? start = null, end = null;
            double? jump = null;
            string text;
            var shown = (byte[])segment.Template.Clone();
            if (_clock is not null && segment.Offset is double offset)
            {
                double t0 = offset + segment.Start / _rate;
                double t1 = offset + segment.End / _rate;
                start = TimeSpan.FromSeconds(Math.Floor(t0));
                end = TimeSpan.FromSeconds(Math.Floor(t1));
                if (previousEnd is double p) jump = Math.Round(t0 - p);
                previousEnd = t1;
                _clock.Render(shown, (long)Math.Floor(t0));
            }
            var builder = new StringBuilder(Width);
            foreach (byte value in shown) builder.Append(value >= 0x20 ? (char)value : ' ');
            text = builder.ToString();
            result.Add(new RecordingSegment
            {
                FirstPacket = segment.Start,
                EndPacket = segment.End,
                Start = start,
                End = end,
                JumpSeconds = jump,
                Headers = segment.Headers,
                ClockReadings = segment.Count,
                HeaderText = text,
                ServiceName = segment.Label.Name,
                ServiceDate = segment.Label.Date,
                Pages = PagesOf(segment.Label, segment.Start, segment.End).Count,
                Label = segment.Label,
            });
        }
        return result;
    }

    // ---------------------------------------------------------------- internals

    private static void Write(byte[] header, byte[] output)
    {
        for (int column = 0; column < Width; column++)
        {
            byte value = (byte)(output[column] & 0x7F);
            header[10 + column] = BitOperations.PopCount(value) % 2 == 0 ? (byte)(value | 0x80) : value;
        }
    }

    private static int LastCompleteReception(IReadOnlyList<PageInstance> versions)
    {
        int Rows(PageInstance instance)
        {
            int count = 0;
            for (int row = 1; row <= 24; row++) if (instance.Page.RawRows[row] is { Length: 42 }) count++;
            return count;
        }
        int full = versions.Count == 0 ? 0 : versions.Max(Rows);
        int last = -1;
        foreach (var instance in versions)
            if (Rows(instance) == full) last = Math.Max(last, instance.Page.RawRowPacketIndices[0]);
        if (last < 0)
            foreach (var instance in versions) last = Math.Max(last, instance.Page.RawRowPacketIndices[0]);
        return last;
    }

    private int SegmentIndex(int number)
    {
        int index = 0;
        for (int k = 0; k < _segments.Count; k++)
            if (_segments[k].Start <= number) index = k;
        return index;
    }

    private int? FindPageColumn(List<int> members)
    {
        var decimals = members.Where(i => _labels[i] is { } label && label.All(char.IsDigit)).ToList();
        if (decimals.Count < 50) return null;
        double bestShare = 0;
        int bestColumn = -1;
        for (int column = 0; column <= Width - 3; column++)
        {
            int hits = 0;
            foreach (int i in decimals)
            {
                string label = _labels[i]!;
                if (_display[i][column] == label[0] && _display[i][column + 1] == label[1] && _display[i][column + 2] == label[2])
                    hits++;
            }
            double share = (double)hits / decimals.Count;
            if (share > bestShare) { bestShare = share; bestColumn = column; }
        }
        return bestShare >= 0.3 ? bestColumn : null;
    }

    private (Layout layout, double rate, List<Segment> segments)? DetectClock()
    {
        (double score, Layout layout, double rate, List<Segment> segments, int support)? best = null;
        foreach (var layout in CandidateLayouts())
        {
            var n = new List<int>();
            var t = new List<double>();
            for (int i = 0; i < _numbers.Length; i++)
            {
                int seconds = layout.Parse(_display[i]);
                if (seconds < 0) continue;
                n.Add(_numbers[i]);
                t.Add(seconds);
            }
            if (n.Count < 50) continue;
            double? rate = EstimateRate(n, t, layout.Resolution, new Random(0));
            if (rate is null) continue;
            int minimumSupport = Math.Max(20, (int)(0.003 * n.Count));
            var segments = SelectSegments(FindSegments(n, t, rate.Value, layout.Resolution, minimumSupport));
            int support = segments.Sum(segment => segment.Count);
            double score = support * (layout.Resolution == 1 ? 4.0 : 1.0);
            if (best is null || score > best.Value.score)
                best = (score, layout, rate.Value, segments, support);
        }
        if (best is null) return null;
        if (best.Value.support < 50 || best.Value.support < 0.02 * _numbers.Length) return null;
        return (best.Value.layout, best.Value.rate, best.Value.segments);
    }

    private static IEnumerable<Layout> CandidateLayouts()
    {
        for (int start = 0; start < Width; start++)
        {
            if (start + 8 <= Width) yield return new Layout { Start = start, Fields = new[] { 0, 3, 6 }, Resolution = 1 };
            if (start + 5 <= Width) yield return new Layout { Start = start, Fields = new[] { 0, 3 }, Resolution = 60 };
            if (start + 6 <= Width) yield return new Layout { Start = start, Fields = new[] { 0, 2, 4 }, Resolution = 1 };
        }
    }

    /// <summary>Packets per second: mode of the slope between random pairs of readings.</summary>
    private static double? EstimateRate(List<int> n, List<double> t, int resolution, Random random)
    {
        var logs = new List<double>();
        var rates = new List<double>();
        for (int attempt = 0; attempt < 40000; attempt++)
        {
            int a = random.Next(n.Count), b = random.Next(n.Count);
            double dn = n[b] - n[a], dt = t[b] - t[a];
            if (dn <= 0 || dt <= 4 * resolution || dt >= 600) continue;
            double rate = dn / dt;
            if (rate <= 50 || rate >= 5000) continue;
            rates.Add(rate);
            logs.Add(Math.Log(rate));
        }
        if (rates.Count < 50) return null;
        double min = logs.Min(), max = logs.Max();
        const int bins = 400;
        var histogram = new int[bins];
        double width = (max - min) / bins;
        foreach (double value in logs)
        {
            int bin = width > 0 ? (int)((value - min) / width) : 0;
            histogram[Math.Min(bin, bins - 1)]++;
        }
        int peakBin = 0;
        for (int bin = 1; bin < bins; bin++) if (histogram[bin] > histogram[peakBin]) peakBin = bin;
        double peak = Math.Exp(min + (peakBin + 0.5) * width);
        var near = rates.Where(rate => Math.Abs(rate / peak - 1) < 0.02).OrderBy(rate => rate).ToList();
        return near.Count == 0 ? null : Median(near);
    }

    /// <summary>Clusters of constant offset = clock - packet / rate.</summary>
    private static List<Segment> FindSegments(List<int> n, List<double> t, double rate, int resolution, int minimumSupport)
    {
        int count = n.Count;
        var offsets = new double[count];
        for (int i = 0; i < count; i++) offsets[i] = t[i] - n[i] / rate;
        double tolerance = resolution == 1 ? 2.0 : 61.0;
        var remaining = Enumerable.Repeat(true, count).ToArray();
        var segments = new List<Segment>();
        while (remaining.Count(r => r) >= minimumSupport)
        {
            var binOf = new long[count];
            var histogram = new Dictionary<long, int>();
            for (int i = 0; i < count; i++)
            {
                if (!remaining[i]) continue;
                binOf[i] = (long)Math.Round(offsets[i] / tolerance);
                histogram[binOf[i]] = histogram.GetValueOrDefault(binOf[i]) + 1;
            }
            long bestBin = histogram.Keys
                .OrderBy(key => key)
                .Select(key => (key, score: histogram.GetValueOrDefault(key - 1) + histogram[key] + histogram.GetValueOrDefault(key + 1)))
                .Aggregate((x, y) => y.score > x.score ? y : x).key;
            var centreValues = Enumerable.Range(0, count)
                .Where(i => remaining[i] && Math.Abs(binOf[i] - bestBin) <= 1)
                .Select(i => offsets[i]).OrderBy(v => v).ToList();
            double centre = Median(centreValues);
            var inliers = Enumerable.Range(0, count)
                .Where(i => remaining[i] && Math.Abs(offsets[i] - centre) <= tolerance).ToList();
            if (inliers.Count < minimumSupport) break;
            var inlierOffsets = inliers.Select(i => offsets[i]).OrderBy(v => v).ToList();
            segments.Add(new Segment
            {
                // Readings show floor(time): the true offset is near the top of their spread.
                Offset = Percentile(inlierOffsets, 95),
                First = inliers.Min(i => n[i]),
                Last = inliers.Max(i => n[i]),
                Count = inliers.Count,
            });
            foreach (int i in inliers) remaining[i] = false;
        }
        return segments;
    }

    /// <summary>Real segments follow each other; clusters made by systematic digit
    /// errors (13 read as 23 = +10 h) overlap a real one in time.</summary>
    private static List<Segment> SelectSegments(List<Segment> segments, double maximumOverlap = 0.02)
    {
        var chosen = new List<Segment>();
        foreach (var segment in segments.OrderByDescending(s => s.Count))
        {
            int span = segment.Last - segment.First + 1;
            bool clash = chosen.Any(other =>
            {
                int overlap = Math.Min(segment.Last, other.Last) - Math.Max(segment.First, other.First) + 1;
                return overlap > maximumOverlap * Math.Min(span, other.Last - other.First + 1);
            });
            if (!clash) chosen.Add(segment);
        }
        return chosen.OrderBy(s => s.First).ToList();
    }

    private static double Median(List<double> sorted)
    {
        if (sorted.Count == 0) return 0;
        var values = sorted.OrderBy(v => v).ToList();
        int middle = values.Count / 2;
        return values.Count % 2 == 1 ? values[middle] : (values[middle - 1] + values[middle]) / 2;
    }

    private static double Percentile(List<double> sorted, double percent)
    {
        if (sorted.Count == 1) return sorted[0];
        double position = percent / 100.0 * (sorted.Count - 1);
        int lower = (int)Math.Floor(position);
        int upper = Math.Min(lower + 1, sorted.Count - 1);
        return sorted[lower] + (sorted[upper] - sorted[lower]) * (position - lower);
    }
}
