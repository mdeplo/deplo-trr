using System.Numerics;

namespace TeletextRecoveReese.Core;

/// <summary>
/// Repairs the abbreviated Italian day and month of a page header (deplo-trr
/// fork): "Vin 18 Ako" → "Ven 18 Ago", "Sa 23 /tt" → "Sa 23 Ott". Only text laid
/// out as day, number, month is considered, and only one wrong character per
/// name, so the service name and the clock are never touched.
/// </summary>
public static class SmartHeaderDate
{
    private const int DisplayStart = 10;
    private const int LearnedConfusion = 20;
    private static readonly string[] Days = { "Lun", "Mar", "Mer", "Gio", "Ven", "Sab", "Dom" };
    private static readonly string[] ShortDays = { "Lu", "Ma", "Me", "Gi", "Ve", "Sa", "Do" };
    private static readonly string[] Months =
        { "Gen", "Feb", "Mar", "Apr", "Mag", "Giu", "Lug", "Ago", "Set", "Ott", "Nov", "Dic" };

    /// <summary>Correct the header packet in place; the changes made, with
    /// columns counted on the 40-column row.</summary>
    public static IReadOnlyList<(int Column, string Before, string After)> Correct(byte[] header, SmartConfusionModel? model = null)
    {
        var changes = new List<(int, string, string)>();
        for (int start = DisplayStart; start < header.Length; start++)
        {
            if (!Blank(header, start - 1) && start > DisplayStart) continue;
            foreach (string[] days in new[] { Days, ShortDays })
            {
                int number = start + days[0].Length + 1, month = number + 3;
                if (month + 3 > header.Length) continue;
                if (!Blank(header, number - 1) || !Blank(header, month - 1)) continue;
                if (month + 3 < header.Length && !Blank(header, month + 3)) continue;
                if (!IsDayNumber(header, number)) continue;
                string readDay = Read(header, start, days[0].Length), readMonth = Read(header, month, 3);
                if (readDay.Any(c => c <= ' ') || readMonth.Any(c => c <= ' ')) continue;
                string? day = Closest(readDay, days, model), name = Closest(readMonth, Months, model);
                // One name must at least be recognised for certain when the
                // other is beyond repair.
                if (day is null && name != readMonth || name is null && day != readDay) continue;
                Write(start, readDay, day);
                Write(month, readMonth, name);
                foreach (int separator in new[] { number - 1, month - 1 })
                    if ((header[separator] & 0x7F) == '@') Write(separator, "@", " ");
                return changes;
            }
        }
        return changes;

        void Write(int offset, string before, string? after)
        {
            if (after is null || after == before) return;
            for (int i = 0; i < after.Length; i++)
                header[offset + i] = BitOperations.PopCount((uint)after[i]) % 2 == 0 ? (byte)(after[i] | 0x80) : (byte)after[i];
            changes.Add((offset - 2, before, after));
        }
    }

    private static string Read(byte[] header, int offset, int length) =>
        new(header.Skip(offset).Take(length).Select(value => (char)(value & 0x7F)).ToArray());

    /// <summary>A space, a control code (which displays as one) or the '@' that
    /// tapes read for a space.</summary>
    private static bool Blank(byte[] header, int offset) => (header[offset] & 0x7F) is <= 0x20 or '@';

    /// <summary>Two characters with at least one digit: the number may itself be misread.</summary>
    private static bool IsDayNumber(byte[] header, int offset) =>
        char.IsAsciiDigit((char)(header[offset] & 0x7F)) || char.IsAsciiDigit((char)(header[offset + 1] & 0x7F));

    /// <summary>The name itself, or the only one a single character away. Between
    /// several ("Mir": Mar or Mer) the confusions of the capture decide, if clear.</summary>
    private static string? Closest(string read, string[] names, SmartConfusionModel? model)
    {
        bool upper = read.Count(char.IsUpper) > read.Length / 2;
        var candidates = upper ? names.Select(name => name.ToUpperInvariant()).ToArray() : names;
        if (candidates.Contains(read)) return read;
        var near = candidates.Where(name => name.Zip(read).Count(pair => pair.First != pair.Second) == 1).ToList();
        if (near.Count <= 1 || model is null) return near.Count == 1 ? near[0] : null;
        var ranked = near.Select(name =>
            {
                int i = Enumerable.Range(0, read.Length).First(index => name[index] != read[index]);
                return (Name: name, Count: model.ConfusionCount(name[i], read[i]));
            })
            .OrderByDescending(entry => entry.Count).ToList();
        return ranked[0].Count >= LearnedConfusion && ranked[0].Count >= 4 * ranked[1].Count ? ranked[0].Name : null;
    }
}
