using System.IO.Compression;
using System.Reflection;

namespace TeletextRecoveReese.Core;

/// <summary>
/// Word knowledge for the word correction of the smart squash (deplo-trr fork),
/// ported from the deplo-text smart squash: word frequencies (wordfreq data,
/// CC BY-SA 4.0, see THIRD_PARTY_NOTICES.md), Italian elisions and accented
/// endings, function words that a systematic e→i reading turns into other valid
/// words, and manual corrections collected from real captures.
/// </summary>
public sealed class SmartLanguage
{
    private const string WordsResource = "TeletextRecoveReese.Core.Assets.Words.words.tsv.gz";
    private const string OverridesResource = "TeletextRecoveReese.Core.Assets.Words.overrides_it.tsv";

    private static readonly Lazy<SmartLanguage> ItalianInstance = new(() => Load("it"));

    /// <summary>Italian, with English words as a fallback (one level less frequent).</summary>
    public static SmartLanguage Italian => ItalianInstance.Value;

    private readonly Dictionary<string, double> _zipf;
    private readonly Dictionary<string, double> _zipfEnglish;

    public IReadOnlySet<string> Elision { get; }
    public IReadOnlySet<string> AccentedEndings { get; }
    public IReadOnlyDictionary<string, string> FunctionWordsEI { get; }
    public IReadOnlyDictionary<string, string> Overrides { get; }

    /// <summary>Italian national option of the G0 set: byte → character.</summary>
    public static readonly IReadOnlyDictionary<int, char> National = new Dictionary<int, char>
    {
        [0x23] = '£', [0x24] = '$', [0x40] = 'é', [0x5B] = '°', [0x5C] = 'ç', [0x5D] = '→',
        [0x5E] = '↑', [0x5F] = '#', [0x60] = 'ù', [0x7B] = 'à', [0x7C] = 'ò', [0x7D] = 'è', [0x7E] = 'ì',
    };

    public const string Letters = "abcdefghijklmnopqrstuvwxyzàèéìòù";

    private SmartLanguage(Dictionary<string, double> zipf, Dictionary<string, double> english,
        Dictionary<string, string> overrides)
    {
        _zipf = zipf;
        _zipfEnglish = english;
        Overrides = overrides;
        Elision = new HashSet<string>
        {
            "l", "d", "c", "s", "m", "t", "v", "n", "un", "dell", "dall", "all", "nell", "sull",
            "coll", "quest", "quell", "bell", "sant", "po", "tutt", "cos", "com", "dov", "senz",
            "anch", "qual", "buon", "nessun", "ciascun", "alcun", "mezz", "quand", "sott",
            "grand", "nient", "trent", "vent", "quarant", "cinquant", "sessant", "settant",
            "ottant", "novant", "dev", "gl", "ch", "tant", "quant", "altr", "neanch",
        };
        AccentedEndings = new HashSet<string>
        {
            "piu", "perche", "citta", "e", "gia", "cosi", "pero", "puo", "societa", "novita",
            "attivita", "universita", "qualita", "eta", "tv", "po", "realta", "verita", "liberta",
            "specialita", "lunedi", "martedi", "mercoledi", "giovedi", "venerdi", "benche",
            "affinche", "poiche", "caffe", "cioe", "pieta", "meta", "sanita", "comunita", "identita",
        };
        FunctionWordsEI = new Dictionary<string, string>
        {
            ["li"] = "le", ["ni"] = "ne", ["alli"] = "alle", ["delli"] = "delle", ["dalli"] = "dalle",
            ["nelli"] = "nelle", ["sulli"] = "sulle", ["dil"] = "del", ["tri"] = "tre", ["iro"] = "ero",
            ["setti"] = "sette", ["divi"] = "devi", ["rite"] = "rete",
        };
    }

    private static readonly Dictionary<string, char> AgreementWords = BuildAgreement();

    private static Dictionary<string, char> BuildAgreement()
    {
        var map = new Dictionary<string, char>(StringComparer.Ordinal);
        void Add(char vowel, string words) { foreach (string w in words.Split(' ')) map[w] = vowel; }
        Add('e', "le delle alle dalle nelle sulle colle queste quelle alcune poche molte tante altre tutte");
        Add('i', "i dei ai dai nei sui coi gli degli agli dagli negli sugli questi quelli quei alcuni pochi molti tanti altri tutti");
        Add('a', "la della alla dalla nella sulla una questa quella");
        Add('o', "il del al dal nel sul lo dello allo dallo nello sullo uno questo quello");
        return map;
    }

    /// <summary>The final vowel that a noun or adjective after this article,
    /// articled preposition or determiner takes (le ultime, dei programmi,
    /// della sera); null when the word sets none.</summary>
    public static char? Agreement(string word) =>
        AgreementWords.TryGetValue(word.ToLowerInvariant(), out char vowel) ? vowel : null;

    private static SmartLanguage Load(string language)
    {
        var assembly = typeof(SmartLanguage).Assembly;
        var zipf = new Dictionary<string, double>(400_000, StringComparer.Ordinal);
        var english = new Dictionary<string, double>(100_000, StringComparer.Ordinal);
        using (var stream = assembly.GetManifestResourceStream(WordsResource)
                   ?? throw new InvalidOperationException("The word list resource is missing."))
        using (var gzip = new GZipStream(stream, CompressionMode.Decompress))
        using (var reader = new StreamReader(gzip))
        {
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (line.StartsWith('#')) continue;
                string[] fields = line.Split('\t');
                if (fields.Length != 3 || !int.TryParse(fields[2], out int value)) continue;
                var target = fields[0] == language ? zipf : fields[0] == "en" ? english : null;
                target?.TryAdd(fields[1], value / 100.0);
            }
        }
        var overrides = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var stream = assembly.GetManifestResourceStream(OverridesResource))
        {
            if (stream is not null)
            {
                using var reader = new StreamReader(stream);
                string? line;
                while ((line = reader.ReadLine()) is not null)
                {
                    if (line.StartsWith('#') || !line.Contains('\t')) continue;
                    string[] fields = line.Split('\t');
                    if (fields[0].Length == fields[1].Length && fields[0] != fields[1])
                        overrides[fields[0]] = fields[1];
                }
            }
        }
        return new SmartLanguage(zipf, language == "en" ? new Dictionary<string, double>() : english, overrides);
    }

    /// <summary>Zipf frequency of a word in the language (0 when unknown).</summary>
    public double Zipf(string word) => _zipf.GetValueOrDefault(word.ToLowerInvariant());

    /// <summary>Zipf frequency, English counting half a level less; 0 when unknown.</summary>
    public double Score(string word)
    {
        string lower = word.ToLowerInvariant();
        double score = _zipf.GetValueOrDefault(lower);
        if (_zipfEnglish.TryGetValue(lower, out double english))
            score = Math.Max(score, english - 0.5);
        return score;
    }

    /// <summary>Whether a token is a word of the language, elisions and
    /// accented endings written with an apostrophe included.</summary>
    public bool Known(string word)
    {
        if (word.Length == 0 || !word.All(c => char.IsLetter(c) || c == '\'')) return false;
        int apostrophes = word.Count(c => c == '\'');
        if (apostrophes > 1) return false;
        if (apostrophes == 1)
        {
            int at = word.IndexOf('\'');
            string left = word[..at], right = word[(at + 1)..];
            string l = left.ToLowerInvariant();
            if (right.Length == 0)
                return AccentedEndings.Contains(l) || AccentedZipf(l) >= 2.5;
            if (!Elision.Contains(l)) return false;
            if (l.Length == 1 && l is not ("l" or "d") && !(l == "c" && right.Length > 0 && "èe".Contains(char.ToLowerInvariant(right[0]))))
                return false;
            if (right.Length == 0 || !"aeiouhàèéìòù".Contains(char.ToLowerInvariant(right[0]))) return false;
            return right.Length >= 3 && Score(right) >= 2.5;
        }
        double score = Score(word);
        return score >= 1.5 || (word.Length <= 2 && score >= 3.0);
    }

    /// <summary>Teletext writes a final accent as an apostrophe (sara' = sarà,
    /// papa' = papà): the Zipf frequency of the word with its last vowel
    /// accented, 0 when the language has no such word. (A rule accepting any
    /// word ending in -ta, -tu or -che made pata' and sata' words, and the word
    /// correction turned papa' and sara' into them.)</summary>
    public double AccentedZipf(string word)
    {
        if (word.Length < 2) return 0;
        string stem = word[..^1].ToLowerInvariant();
        string accents = char.ToLowerInvariant(word[^1]) switch
        {
            'a' => "à", 'e' => "èé", 'i' => "ì", 'o' => "ò", 'u' => "ù", _ => "",
        };
        return accents.Length == 0 ? 0 : accents.Max(accent => Zipf(stem + accent));
    }

    /// <summary>Mean score of the parts of a word split at its apostrophe.</summary>
    public double WordScore(string word)
    {
        // A final apostrophe is an accent: score the accented word (sarà).
        if (word.Length > 2 && word[^1] == '\'' && word.IndexOf('\'') == word.Length - 1)
        {
            double accented = AccentedZipf(word[..^1]);
            if (accented > 0) return accented;
        }
        string[] parts = word.Split('\'', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? 0 : parts.Average(Score);
    }
}
