using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace TeletextRecoveReese.Core;

/// <summary>One recovered display row and the readings of its receptions.</summary>
public sealed class SmartWordRow
{
    /// <summary>The recovered packet; bytes 2-41 are corrected in place.</summary>
    public required byte[] Packet { get; init; }
    /// <summary>Identifies the recovered subpage (rows of one subpage share it).</summary>
    public required int Subpage { get; init; }
    public required int Row { get; init; }
    /// <summary>Per column, the weighted readings of the receptions (7-bit value → weight).</summary>
    public required Dictionary<int, double>[] Votes { get; init; }

    internal int Chosen(int column) => Packet[2 + column] & 0x7F;

    internal double Share(int column)
    {
        var votes = Votes[column];
        double total = votes.Values.Sum();
        return total <= 0 ? 0 : votes.GetValueOrDefault(Chosen(column)) / total;
    }

    /// <summary>Build from the receptions of a row (copies with a parity error
    /// weigh 0.1, as everywhere in the smart vote).</summary>
    public static SmartWordRow FromReceptions(byte[] recovered, IReadOnlyList<byte[]> receptions, int subpage, int row)
    {
        var votes = new Dictionary<int, double>[40];
        for (int column = 0; column < 40; column++)
        {
            var cell = new Dictionary<int, double>();
            foreach (byte[] reception in receptions)
            {
                byte value = reception[2 + column];
                double weight = BitOperations.PopCount(value) % 2 == 1 ? 1.0 : 0.1;
                cell[value & 0x7F] = cell.GetValueOrDefault(value & 0x7F) + weight;
            }
            if (cell.Count == 0) cell[recovered[2 + column] & 0x7F] = 1.0;
            votes[column] = cell;
        }
        return new SmartWordRow { Packet = recovered, Subpage = subpage, Row = row, Votes = votes };
    }
}

/// <summary>A word changed by the correction.</summary>
public sealed record SmartWordChange(int Subpage, int Row, int Column, string Before, string After, string Reason);

/// <summary>
/// Word-level correction of recovered text (deplo-trr fork), ported from the
/// deplo-text smart squash. For every word, candidate spellings are built from
/// the readings of each character plus the confusions learned from the capture
/// (e→i, I→J, M→U...); candidates are scored by the probability of the readings
/// given the word times the word's frequency in the language, and a word is
/// replaced only with a clear margin. Words split across lines with a hyphen are
/// evaluated joined. Also: words made only of '@' are spaces read wrong, '.' read
/// for 'n', manual corrections, and real-word errors that a dictionary cannot see
/// (delli → delle) when the capture shows a systematic e→i confusion.
/// </summary>
public sealed class SmartWordCorrector
{
    private const string Edge = ".,;:\"()!?-*/+°%";
    private static readonly Regex Token = new(@"[^\s-]+", RegexOptions.Compiled);
    // A parenthesis or a quote inside a token is either a letter read wrong
    // (AUDI(EL, SETT"MBRE) or the end of the word ("impaginazionj(pppz", the word
    // then mosaic garbage): the whole token is tried first, then its parts.
    private static readonly Regex InnerPart = new(@"[^()""]+", RegexOptions.Compiled);
    // "ori" (golds) is a word, so the dictionary keeps it; before a time it is "ore".
    private static readonly Regex MisreadHours = new("^(?:[Oo]r[ij]|OR[IJ])$", RegexOptions.Compiled);
    private static readonly Regex Time = new(@"^(?:[01]?\d|2[0-4])[.:][0-5]\d(?!\d)", RegexOptions.Compiled);
    private const double AgreementBonus = 1.5;
    private const int LearnedConfusion = 20;
    // A word read clearly in this many places is a word of the service (VTN).
    private const int TapeWordPlaces = 4;
    private const double SolidShare = 0.9, SolidWeight = 3.0;

    private readonly SmartLanguage _language;
    private readonly SmartConfusionModel _model;
    private readonly Dictionary<char, int> _reverse;
    private readonly char[] _upper;
    private readonly char[] _lower;
    private readonly List<SmartWordChange> _changes = new();

    public IReadOnlyList<SmartWordChange> Changes => _changes;

    public SmartWordCorrector(SmartLanguage language, SmartConfusionModel model)
    {
        _language = language;
        _model = model;
        _reverse = SmartLanguage.National.ToDictionary(pair => pair.Value, pair => pair.Key);
        _upper = "ABCDEFGHIJKLMNOPQRSTUVWXYZ'".ToCharArray();
        _lower = (SmartLanguage.Letters + "'").ToCharArray();
    }

    private static char Char(int c7) =>
        SmartLanguage.National.TryGetValue(c7, out char national) ? national : c7 == 0x7F ? '■' : (char)c7;

    /// <summary>7-bit code of a character; -1 when it has none.</summary>
    private int Code(char c) =>
        _reverse.TryGetValue(c, out int code) ? code : c == '■' ? 0x7F : c < 0x80 ? c : -1;

    // ------------------------------------------------------------------ tokens

    /// <summary>Text segments (columns) outside mosaic graphics.</summary>
    private static List<List<int>> Segments(SmartWordRow row)
    {
        var segments = new List<List<int>>();
        var current = new List<int>();
        bool graphics = false;
        for (int column = 0; column < 40; column++)
        {
            int c7 = row.Chosen(column);
            if (c7 < 0x20)
            {
                if (c7 <= 0x07) graphics = false;
                else if (c7 is >= 0x10 and <= 0x17) graphics = true;
                if (current.Count > 0) { segments.Add(current); current = new List<int>(); }
                continue;
            }
            if (graphics && c7 is not (>= 0x40 and <= 0x5F))
            {
                if (current.Count > 0) { segments.Add(current); current = new List<int>(); }
                continue;
            }
            current.Add(column);
        }
        if (current.Count > 0) segments.Add(current);
        return segments;
    }

    /// <summary>(token, columns, followed by a line-ending hyphen).</summary>
    private static IEnumerable<(string Word, List<int> Columns, bool Hyphen)> Words(SmartWordRow row)
    {
        foreach (var segment in Segments(row))
        {
            string text = new(segment.Select(column => Char(row.Chosen(column))).ToArray());
            int last = text.TrimEnd().Length;
            foreach (Match match in Token.Matches(text))
            {
                string token = match.Value;
                int a = 0, b = token.Length;
                while (a < b && Edge.Contains(token[a]))
                {
                    if (token[a] == '.' && a + 1 < b && char.IsLower(token[a + 1]) && b - a >= 4) break;
                    a++;
                }
                while (b > a && Edge.Contains(token[b - 1])) b--;
                if (a >= b) continue;
                int end = match.Index + match.Length;
                bool hyphen = end < text.Length && text[end] == '-' && end + 1 >= last;
                yield return (token[a..b], segment.GetRange(match.Index + a, b - a), hyphen);
            }
        }
    }

    private static bool IsWordish(string word)
    {
        if (word.Any(char.IsDigit)) return false;
        int letters = word.ToLowerInvariant().Count(c => SmartLanguage.Letters.Contains(c));
        int odd = word.Length - letters - word.Count(c => c == '\'');
        if (word.Length == 2) return letters == 2;
        return word.Length >= 3 && odd <= 1 && letters >= word.Length * 0.7;
    }

    // ------------------------------------------------------------- candidates

    private double LogCell(int truth, Dictionary<int, double> votes)
    {
        var array = new double[128];
        double total = 0;
        foreach (var (value, weight) in votes) { array[value] += weight; total += weight; }
        return _model.LogLikelihood(truth, array, total, effective: 2.0);
    }

    private Dictionary<string, double> Candidates(string word, List<(SmartWordRow Row, int Column)> positions, int maxSubstitutions)
    {
        var letters = word.Where(c => char.IsLetter(c) && !"àèéìòùç".Contains(c)).ToList();
        bool upper = letters.Count(char.IsUpper) > letters.Count / 2.0;
        char[] alphabet = upper ? _upper : _lower;
        char[] w = word.ToCharArray();
        int n = w.Length;
        var cells = positions.Select(position => position.Row.Votes[position.Column]).ToList();
        if (w.Any(c => Code(c) < 0)) return new Dictionary<string, double>(StringComparer.Ordinal);
        var baseScores = Enumerable.Range(0, n).Select(i => LogCell(Code(w[i]), cells[i])).ToArray();
        var singles = new List<(double Delta, int Index, char Char)>();
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        for (int i = 0; i < n; i++)
        {
            if (w[i] == '.' && !(i + 1 < n && char.IsLower(w[i + 1]) && (i == 0 || char.IsLower(w[i - 1]))))
                continue; // abbreviation: P.zza, C.so, V.le
            var options = new HashSet<char>(alphabet);
            foreach (int value in cells[i].Keys)
                if (value >= 0x20) options.Add(Char(value));
            foreach (char c in options)
            {
                if (c == w[i] || Code(c) < 0) continue;
                if (upper && char.IsLetter(c) && char.ToLowerInvariant(c) == char.ToLowerInvariant(w[i])) continue;
                double delta = LogCell(Code(c), cells[i]) - baseScores[i];
                singles.Add((delta, i, c));
                var candidate = (char[])w.Clone();
                candidate[i] = c;
                string s = new(candidate);
                if (_language.Known(s))
                    result[s] = Math.Max(result.GetValueOrDefault(s, -1e9), delta);
            }
        }
        singles.Sort((x, y) => y.CompareTo(x));
        if (maxSubstitutions >= 2 && n >= 5)
        {
            var top = singles.Take(60).ToList();
            for (int a = 0; a < top.Count; a++)
                for (int b = a + 1; b < top.Count; b++)
                {
                    if (top[a].Index == top[b].Index) continue;
                    var candidate = (char[])w.Clone();
                    candidate[top[a].Index] = top[a].Char;
                    candidate[top[b].Index] = top[b].Char;
                    string s = new(candidate);
                    if (!result.ContainsKey(s) && _language.Known(s))
                        result[s] = top[a].Delta + top[b].Delta;
                }
        }
        if (maxSubstitutions >= 3 && n >= 8)
        {
            var top = singles.Take(25).ToList();
            for (int a = 0; a < top.Count; a++)
                for (int b = a + 1; b < top.Count; b++)
                    for (int c = b + 1; c < top.Count; c++)
                    {
                        if (new HashSet<int> { top[a].Index, top[b].Index, top[c].Index }.Count < 3) continue;
                        var candidate = (char[])w.Clone();
                        candidate[top[a].Index] = top[a].Char;
                        candidate[top[b].Index] = top[b].Char;
                        candidate[top[c].Index] = top[c].Char;
                        string s = new(candidate);
                        if (!result.ContainsKey(s) && _language.Score(s) >= 3.0 && _language.Known(s))
                            result[s] = top[a].Delta + top[b].Delta + top[c].Delta;
                    }
        }
        return result;
    }

    /// <summary>Every substitution from the read word to the candidate is a
    /// confusion the capture showed at least <see cref="LearnedConfusion"/> times.</summary>
    private bool OnlyLearnedConfusions(string word, string candidate)
    {
        for (int i = 0; i < word.Length; i++)
        {
            if (word[i] == candidate[i]) continue;
            int truth = Code(candidate[i]), observed = Code(word[i]);
            if (truth < 0 || observed < 0 || _model.ConfusionCount(truth, observed) < LearnedConfusion) return false;
        }
        return true;
    }

    /// <summary>Candidates that differ from each other only in the final vowel
    /// (ultime / ultimi, Variazione / Variazioni) cannot be told apart by the
    /// word alone: the article or preposition before it decides.</summary>
    private static double Context(string candidate, string? previous)
    {
        if (previous is null || candidate.Length < 3) return 0;
        char last = char.ToLowerInvariant(candidate[^1]);
        return SmartLanguage.Agreement(previous) == last ? AgreementBonus : 0;
    }

    private (string Word, double Margin)? Decide(string word, Dictionary<string, double> candidates, string? previous = null)
    {
        if (candidates.Count == 0) return null;
        var ranked = candidates
            .Select(pair => (Score: pair.Value + 1.2 * _language.WordScore(pair.Key) + Context(pair.Key, previous), Word: pair.Key))
            .OrderByDescending(entry => entry.Score)
            .ThenByDescending(entry => entry.Word, StringComparer.Ordinal)
            .ToList();
        double own = _language.Known(word) ? 1.2 * _language.WordScore(word) + Context(word, previous) : -1e9;
        var (bestScore, best) = ranked[0];
        double second = Math.Max(ranked.Count > 1 ? ranked[1].Score : -1e9, own);
        double margin = Math.Min(bestScore - second, 99.0);
        int substitutions = word.Zip(best).Count(pair => pair.First != pair.Second);
        double need = word.Length <= 4 ? 3.0 : 2.0;
        if (word.Length == 2)
        {
            if (substitutions != 1) return null;
            int i = word[0] != best[0] ? 0 : 1;
            if (Code(best[i]) < 0 || Code(word[i]) < 0 || _model.ConfusionCount(Code(best[i]), Code(word[i])) < 20) return null;
        }
        bool learned = OnlyLearnedConfusions(word, best);
        // Two substitutions in a short word only along confusions the capture
        // keeps making (viinj -> viene: i and j both read for e).
        if (substitutions >= 2) need = word.Length >= 7 ? Math.Max(need, 3.0) : learned && word.Length >= 5 && substitutions == 2 ? 3.0 : 99;
        if (substitutions >= 3) need = Math.Max(need, 5.0);
        // A capitalised word may be a name the dictionary lacks; less so when
        // the change is a confusion of this capture (Notizii -> Notizie).
        if (char.IsUpper(word[0]) && word.Skip(1).Any(char.IsLower)) need += learned ? 0.5 : 1.0;
        if (best.Contains('\'') && !word.Contains('\'')) need += 0.5;
        if (margin < need) return null;
        if (char.IsUpper(word[0]) && char.IsLower(best[0])
            && word.Skip(1).Count(char.IsLower) >= (word.Length - 1) / 2.0)
            best = char.ToUpperInvariant(best[0]) + best[1..];
        return (best, margin);
    }

    // ------------------------------------------------------------------ main

    /// <summary>Correct the words of the rows in place. Returns the number of
    /// words changed.</summary>
    public int Process(IReadOnlyList<SmartWordRow> rows, CancellationToken cancellationToken = default)
    {
        var items = new List<(string Word, List<(SmartWordRow Row, int Column)> Positions, bool Split)>();
        foreach (var page in rows.GroupBy(row => row.Subpage))
        {
            var byRow = page.GroupBy(row => row.Row).ToDictionary(group => group.Key, group => group.First());
            (string Word, List<(SmartWordRow, int)> Positions)? carry = null;
            foreach (int rowNumber in byRow.Keys.OrderBy(key => key))
            {
                var row = byRow[rowNumber];
                var tokens = Words(row).ToList();
                for (int t = 0; t < tokens.Count; t++)
                {
                    var (word, columns, hyphen) = tokens[t];
                    var positions = columns.Select(column => (row, column)).ToList();
                    if (carry is { } pending && t == 0)
                    {
                        carry = null;
                        if (word.Length > 0 && char.IsLower(word[0]))
                        {
                            items.Add((pending.Word + word, pending.Positions.Concat(positions).ToList(), true));
                            continue;
                        }
                        items.Add((pending.Word, pending.Positions, false));
                    }
                    if (t == tokens.Count - 1 && hyphen && char.IsLetter(word[^1]))
                    {
                        carry = (word, positions);
                        continue;
                    }
                    items.Add((word, positions, false));
                }
                if (carry is { } open && !byRow.ContainsKey(rowNumber + 1))
                {
                    items.Add((open.Word, open.Positions, false));
                    carry = null;
                }
            }
            if (carry is { } left) items.Add((left.Word, left.Positions, false));
        }

        static bool Ambiguous(List<(SmartWordRow Row, int Column)> positions) =>
            positions.Any(position => position.Row.Share(position.Column) < 0.999);

        // Names and initials the dictionary lacks: read clearly, by several
        // receptions, in several places. The dictionary may still change them
        // along a confusion of this capture, which repeats just as steadily.
        var tapeWords = items
            .Where(item => IsWordish(item.Word) && !_language.Known(item.Word) && item.Positions.All(position =>
                position.Row.Share(position.Column) >= SolidShare
                && position.Row.Votes[position.Column].Values.Sum() >= SolidWeight))
            .GroupBy(item => item.Word, StringComparer.Ordinal)
            .Where(group => group.Select(item => (item.Positions[0].Row.Subpage, item.Positions[0].Row.Row)).Distinct().Count() >= TapeWordPlaces)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);

        // Round 1: learn the confusion model from unambiguous single fixes.
        var unknown = items.Where(item => IsWordish(item.Word) && !_language.Known(item.Word))
            .GroupBy(item => item.Word)
            .Select(group => (Word: group.Key, Count: group.Count(), Positions: group.First().Positions));
        foreach (var (word, count, positions) in unknown)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (word.Length < 5) continue;
            var good = Candidates(word, positions, 1).Keys.Where(s => _language.WordScore(s) >= 2.5).ToList();
            if (good.Count != 1) continue;
            for (int i = 0; i < word.Length; i++)
                if (word[i] != good[0][i] && Code(good[0][i]) >= 0 && Code(word[i]) >= 0)
                    _model.Learn(Code(good[0][i]), Code(word[i]), count);
        }

        // Round 2: decide every word.
        var cache = new Dictionary<string, (string Word, double Margin)?>(StringComparer.Ordinal);
        int changed = 0;
        char at = Char(0x40);
        for (int itemIndex = 0; itemIndex < items.Count; itemIndex++)
        {
            var (word, positions, split) = items[itemIndex];
            cancellationToken.ThrowIfCancellationRequested();
            string? previous = itemIndex > 0 && items[itemIndex - 1].Positions[0].Row.Subpage == positions[0].Row.Subpage
                ? items[itemIndex - 1].Word
                : null;
            if (previous is not null && SmartLanguage.Agreement(previous) is null) previous = null;
            if (MisreadHours.IsMatch(word) && BeforeTime(itemIndex))
            {
                Replace(word, positions, split, word[..2] + (char.IsUpper(word[1]) ? 'E' : 'e'), "time");
                continue;
            }
            if (Correct(word, positions, split, previous) || word.IndexOfAny(['(', ')', '"']) < 0) continue;
            foreach (Match part in InnerPart.Matches(word))
            {
                int a = part.Index, b = part.Index + part.Length;
                while (a < b && Edge.Contains(word[a])) a++;
                while (b > a && Edge.Contains(word[b - 1])) b--;
                if (b - a >= 2) Correct(word[a..b], positions.GetRange(a, b - a), false, part.Index == 0 ? previous : null);
            }
        }
        return changed;

        bool BeforeTime(int index)
        {
            if (index + 1 >= items.Count) return false;
            var (row, column) = items[index].Positions[^1];
            var next = items[index + 1];
            return ReferenceEquals(next.Positions[0].Row, row) && next.Positions[0].Column - column <= 3
                && Time.IsMatch(next.Word);
        }

        bool Correct(string word, List<(SmartWordRow Row, int Column)> positions, bool split, string? previous)
        {
            string? replacement = null, reason = null;
            if (word.Length >= 2 && word.All(c => c == at))
            {
                replacement = new string(' ', word.Length);
                reason = "space";
            }
            else if (_language.Overrides.TryGetValue(word, out string? manual))
            {
                replacement = manual;
                reason = "manual";
            }
            else if (((word.Length > 2 && word[1..^1].Contains('.')) || word.StartsWith('.'))
                     && word.Replace(".", "").Length > 0 && word.Replace(".", "").All(char.IsLetter))
            {
                bool upper = word.Count(char.IsUpper) > word.Count(char.IsLower);
                string candidate = word.Replace('.', upper ? 'N' : 'n');
                if (_language.Known(candidate) && !_language.Known(word))
                {
                    replacement = candidate;
                    reason = "dot=n";
                }
            }
            if (replacement is null && IsWordish(word))
            {
                bool ambiguous = Ambiguous(positions);
                if (!_language.Known(word) || ambiguous)
                {
                    (string Word, double Margin)? decision;
                    string key = previous is null ? word : SmartLanguage.Agreement(previous) + "\0" + word;
                    if (ambiguous)
                        decision = Decide(word, Candidates(word, positions, 3), previous);
                    else if (!cache.TryGetValue(key, out decision))
                        cache[key] = decision = Decide(word, Candidates(word, positions, 3), previous);
                    if (decision is { } d && (!tapeWords.Contains(word) || OnlyLearnedConfusions(word, d.Word)))
                    {
                        replacement = d.Word;
                        reason = $"{(ambiguous ? "vote+" : "")}dict {d.Margin:F1}";
                    }
                }
            }
            if (replacement is null && _language.FunctionWordsEI.TryGetValue(word, out string? function))
            {
                replacement = function;
                reason = "e->i";
            }
            if (replacement is null && word.Length >= 4 && word.All(char.IsLetter) && word.All(char.IsLower)
                && word.Contains('i') && _model.ConfusionCount('e', 'i') >= 20)
            {
                double z0 = _language.Score(word);
                if (z0 <= 3.5)
                {
                    (double Zipf, string Word)? best = null;
                    for (int i = 0; i < word.Length; i++)
                    {
                        if (word[i] != 'i') continue;
                        string alternative = word[..i] + 'e' + word[(i + 1)..];
                        double za = _language.Zipf(alternative);
                        if (za - z0 >= 2.0 && za >= 3.0 && (best is null || za > best.Value.Zipf))
                            best = (za, alternative);
                    }
                    if (best is { } b)
                    {
                        replacement = b.Word;
                        reason = "e->i";
                    }
                }
            }
            return Replace(word, positions, split, replacement, reason);
        }

        bool Replace(string word, List<(SmartWordRow Row, int Column)> positions, bool split, string? replacement, string? reason)
        {
            if (replacement is null || replacement == word || replacement.Length != word.Length
                || replacement.Any(c => Code(c) < 0)) return false;
            for (int i = 0; i < positions.Count; i++)
            {
                var (row, column) = positions[i];
                int value = Code(replacement[i]) & 0x7F;
                row.Packet[2 + column] = BitOperations.PopCount((uint)value) % 2 == 0 ? (byte)(value | 0x80) : (byte)value;
            }
            _changes.Add(new SmartWordChange(positions[0].Row.Subpage, positions[0].Row.Row, positions[0].Column,
                word, replacement, reason + (split ? " (hyphen)" : "")));
            changed++;
            return true;
        }
    }
}
