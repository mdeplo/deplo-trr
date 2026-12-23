using System.Text;
using System.Text.RegularExpressions;

namespace TeletextRecoveReese.Core;

// deplo-trr fork: which service every stretch of the recording belongs to.
public sealed partial class SmartHeaderModel
{
    // Headers voted together to read a name, and how many such windows in a row
    // must agree before a new name counts as another service (3 to 8 seconds).
    private const int NameWindow = 40;
    private const int NameWindows = 3;

    // "Sab 01 Lug", "Sa 23 Ott", "Ven 1: Ago" (a digit may be misread).
    private static readonly Regex DateText = new(
        @"(?<![A-Za-z])[A-Za-z/]{2,3} +(?=\S?\d)\S{2} +[A-Za-z/]{3}(?![A-Za-z])",
        RegexOptions.Compiled | RegexOptions.RightToLeft);

    /// <summary>What a set of headers says about the service: the name with its
    /// columns, and the date.</summary>
    internal sealed record ServiceLabel(string Name, string Date, (int Column, char Value)[] Characters, int DateColumn = -1)
    {
        public static readonly ServiceLabel None = new(string.Empty, string.Empty, []);
        public bool Recognised => Name.Length > 0;

        /// <summary>The same name: at least 70% of its letters at the same columns,
        /// since a tape misreads some even after the vote. Two different digits
        /// (RAI 1, RAI 2) are two services.</summary>
        public bool SameName(ServiceLabel other)
        {
            if (!Recognised || !other.Recognised) return false;
            // Where the date is too damaged to be recognised its remains look like
            // part of the name: leave out the columns of the other label's date.
            static List<(int Column, char Value)> NameOf(ServiceLabel label, ServiceLabel dated) =>
                label.Characters.Where(item => label.DateColumn >= 0 || dated.DateColumn < 0
                    || item.Column < dated.DateColumn || item.Column >= dated.DateColumn + dated.Date.Length).ToList();
            var own = NameOf(this, other);
            var theirs = NameOf(other, this);
            var values = theirs.ToDictionary(item => item.Column, item => item.Value);
            int equal = 0;
            foreach (var (column, value) in own)
            {
                if (!values.TryGetValue(column, out char otherValue)) continue;
                if (char.IsAsciiDigit(value) && char.IsAsciiDigit(otherValue) && value != otherValue) return false;
                if (char.IsLetter(value) && char.ToUpperInvariant(value) == char.ToUpperInvariant(otherValue)) equal++;
            }
            int letters = Math.Max(own.Count(item => char.IsLetter(item.Value)), theirs.Count(item => char.IsLetter(item.Value)));
            return letters > 0 && equal * 10 >= letters * 7;
        }

        /// <summary>Two dates with clearly different day numbers.</summary>
        public bool OtherDay(ServiceLabel other)
        {
            static string? Day(string date) =>
                Regex.Match(date, @"(?<!\d)\d\d(?!\d)") is { Success: true } match ? match.Value : null;
            return Day(Date) is { } day && Day(other.Date) is { } otherDay && day != otherDay;
        }

        /// <summary>How many characters of the name a header shows.</summary>
        public int Matches(byte[] display) => Characters.Count(item => display[item.Column] == item.Value);
    }

    /// <summary>Headers of ordinary pages; time filling and hexadecimal pages often
    /// carry a header of their own.</summary>
    private bool IsOrdinary(int index) => _labels[index] is { } label && label.All(char.IsAsciiDigit);

    private ServiceLabel ReadLabel(IReadOnlyList<int> members)
    {
        if (members.Count == 0) return ServiceLabel.None;
        var text = new char[Width];
        var counts = new int[128];
        for (int column = 0; column < Width; column++)
        {
            Array.Clear(counts);
            foreach (int i in members) counts[_display[i][column]]++;
            int top = 0;
            for (int value = 1; value < 128; value++) if (counts[value] > counts[top]) top = value;
            bool usable = top > 0x20 && top < 0x7F && counts[top] * 2 >= members.Count
                && !(_clock?.IsClockColumn(column) ?? false);
            text[column] = usable ? (char)top : ' ';
        }
        if (FindPageColumn(members.ToList()) is int page)
            for (int i = 0; i < 3; i++) text[page + i] = ' ';
        string line = new(text);
        // Few headers: the page number may not have been located.
        if (Regex.Match(line, @"^\s*(\d{1,3})(?=\s)") is { Success: true } number)
            line = new string(' ', number.Length) + line[number.Length..];
        string date = string.Empty;
        int dateColumn = -1;
        if (DateText.Match(line) is { Success: true } match)
        {
            date = Regex.Replace(match.Value, " +", " ");
            dateColumn = match.Index;
            line = line[..match.Index] + new string(' ', match.Length) + line[(match.Index + match.Length)..];
        }
        if (!Regex.IsMatch(line, "[A-Za-z]{3}")) return ServiceLabel.None;
        // What is left beside the name is punctuation of the clock or the date.
        var name = Regex.Matches(line, @"\S+").Where(word => word.Value.Any(char.IsLetterOrDigit)).ToList();
        var characters = name.SelectMany(word => word.Value.Select((value, i) => (word.Index + i, value))).ToArray();
        return new ServiceLabel(string.Join(' ', name.Select(word => word.Value)), date, characters, dateColumn);
    }

    private List<int> OrdinaryHeaders(int from, int to) =>
        Enumerable.Range(0, _numbers.Length)
            .Where(i => _numbers[i] >= from && _numbers[i] < to && IsOrdinary(i)).ToList();

    /// <summary>Cut the segments also where the name changes and the clock does not
    /// jump (two channels on time, switched live), put the cut between two services
    /// on the exact header, and label every segment.</summary>
    private void SplitByServiceName()
    {
        var split = new List<Segment>();
        foreach (var segment in _segments)
        {
            var members = OrdinaryHeaders(segment.Start, segment.End);
            var runs = new List<(ServiceLabel Label, int First, int Last, int Count)>();
            for (int window = 0; window + NameWindow <= members.Count; window += NameWindow)
            {
                var label = ReadLabel(members.GetRange(window, NameWindow));
                if (!label.Recognised) continue;
                if (runs.Count > 0 && runs[^1].Label.SameName(label))
                    runs[^1] = runs[^1] with { Last = window, Count = runs[^1].Count + 1 };
                else runs.Add((label, window, window, 1));
            }
            var steady = new List<(ServiceLabel Label, int First, int Last, int Count)>();
            foreach (var run in runs.Where(run => run.Count >= NameWindows))
                if (steady.Count > 0 && steady[^1].Label.SameName(run.Label)) steady[^1] = steady[^1] with { Last = run.Last };
                else steady.Add(run);
            int start = segment.Start;
            for (int k = 0; k + 1 < steady.Count; k++)
            {
                int cut = BestCut(members.GetRange(steady[k].Last, Math.Min(members.Count, steady[k + 1].First + NameWindow) - steady[k].Last),
                    steady[k].Label, steady[k + 1].Label);
                split.Add(Part(segment, start, cut));
                start = cut;
            }
            split.Add(start == segment.Start ? segment : Part(segment, start, segment.End));
        }
        _segments.Clear();
        _segments.AddRange(split);
        foreach (var segment in _segments) segment.Label = ReadLabel(OrdinaryHeaders(segment.Start, segment.End));

        for (int k = 0; k + 1 < _segments.Count; k++)
        {
            var (before, after) = (_segments[k], _segments[k + 1]);
            if (!before.Label.Recognised || !after.Label.Recognised || before.Label.SameName(after.Label)) continue;
            // The clock places the cut between two readable clocks; the names say where.
            var between = OrdinaryHeaders(before.Last, after.First + 1);
            if (between.Count > 0) before.End = after.Start = BestCut(between, before.Label, after.Label);
        }
    }

    /// <summary>Packet of the first header of the second service.</summary>
    private int BestCut(List<int> members, ServiceLabel before, ServiceLabel after)
    {
        int score = 0, best = 0, cut = 0;
        for (int i = 0; i < members.Count; i++)
        {
            score += before.Matches(_display[members[i]]) - after.Matches(_display[members[i]]);
            if (score > best) { best = score; cut = i + 1; }
        }
        return cut < members.Count ? _numbers[members[cut]] : _numbers[members[^1]] + 1;
    }

    private Segment Part(Segment whole, int start, int end)
    {
        var readings = Enumerable.Range(0, _numbers.Length)
            .Where(i => _numbers[i] >= start && _numbers[i] < end && _clock is not null && _clock.Parse(_display[i]) >= 0)
            .Select(i => _numbers[i]).ToList();
        return new Segment
        {
            Offset = whole.Offset,
            Start = start,
            End = end,
            First = readings.Count > 0 ? readings[0] : start,
            Last = readings.Count > 0 ? readings[^1] : end - 1,
            Count = readings.Count,
        };
    }

    /// <summary>Distinct pages whose header shows the name (a misread address
    /// invents pages, but rarely with a good header).</summary>
    internal IReadOnlySet<string> PagesOf(ServiceLabel label, int first, int end) =>
        label.Recognised
            ? OrdinaryHeaders(first, end)
                .Where(i => label.Matches(_display[i]) * 10 >= label.Characters.Length * 7)
                .Select(i => _labels[i]!).ToHashSet()
            : new HashSet<string>();
}
