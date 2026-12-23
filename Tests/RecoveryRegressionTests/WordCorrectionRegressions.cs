#nullable enable
using System.Numerics;
using TeletextRecoveReese.Core;

/// <summary>Regression tests for the word correction of the smart squash (fork).</summary>
internal static class WordCorrectionRegressions
{
    public static void Run()
    {
        LanguageKnowsItalianWords();
        SquashCorrectsMisreadWords();
        LearnedConfusionsAllowTwoSubstitutionsInShortWords();
        ArticleDecidesTheFinalVowel();
        TokensWithAParenthesisAreTriedWholeThenInParts();
        OriBeforeATimeIsOre();
        HeaderDayAndMonthAreRepaired();
        WordsReadClearlyAcrossTheTapeStay();
    }

    private static void WordsReadClearlyAcrossTheTapeStay()
    {
        // A name the dictionary lacks, one letter away from a frequent word.
        static List<SmartWordRow> Repeated(string text, int places, int receptions) =>
            Enumerable.Range(1, places).Select(row =>
            {
                byte[] packet = Row(row, text);
                return SmartWordRow.FromReceptions(packet, Enumerable.Repeat((byte[])packet.Clone(), receptions).ToList(), 0, row);
            }).ToList();
        string Correct(List<SmartWordRow> rows, SmartConfusionModel model)
        {
            new SmartWordCorrector(SmartLanguage.Italian, model).Process(rows);
            return Text(rows[0].Packet);
        }
        Verify("an unknown word read clearly in several places is left alone",
            Correct(Repeated("Agenzie VTN", 6, 5), new SmartConfusionModel()) == "Agenzie VTN");
        string misread = Correct(Repeated("notizii", 6, 5), ConfusedModel());
        Verify("a confusion the tape keeps making is still corrected everywhere", misread == "notizie", misread);
    }

    private static void OriBeforeATimeIsOre()
    {
        var rows = Rows("Domenica 2 luglio ori 20.30", "ORI 9:15 e orj 24.00", "ori 3 argenti 5", "gli ori di Napoli", "ori 20.75");
        new SmartWordCorrector(SmartLanguage.Italian, new SmartConfusionModel()).Process(rows);
        string[] text = rows.Select(row => Text(row.Packet)).ToArray();
        Verify("\"ori\" before a time becomes \"ore\"",
            text[0] == "Domenica 2 luglio ore 20.30" && text[1] == "ORE 9:15 e ore 24.00", text[0] + "|" + text[1]);
        Verify("\"ori\" elsewhere is left alone",
            text[2] == "ori 3 argenti 5" && text[3] == "gli ori di Napoli" && text[4] == "ori 20.75",
            string.Join("|", text.Skip(2)));
    }

    private static string HeaderDate(string display, SmartConfusionModel? model = null)
    {
        byte[] header = Header(0x00);
        for (int i = 0; i < 32; i++) header[10 + i] = Odd(i < display.Length ? display[i] : ' ');
        SmartHeaderDate.Correct(header, model);
        return Text(header)[8..];
    }

    private static void HeaderDayAndMonthAreRepaired()
    {
        void Case(string read, string expected, SmartConfusionModel? model = null)
        {
            string actual = HeaderDate(read, model);
            Verify($"header date: \"{read}\" -> \"{expected}\"", actual == expected, actual);
        }
        Case("199\u0007ITALIA1  Vin 18 Ako\u000321:15:30", "199\u0007ITALIA1  Ven 18 Ago\u000321:15:30");
        Case("454 TELEVIDEO Sa 23 /tt 10:20:30", "454 TELEVIDEO Sa 23 Ott 10:20:30");
        Case("100\u0007RETE4    Sab 01 Luo\u000310:20:30", "100\u0007RETE4    Sab 01 Lug\u000310:20:30");
        Case("100 RETE4    VIN 1: AGO 10:20:30", "100 RETE4    VEN 1: AGO 10:20:30");
        Case("100 RETE4    Mir 12 Lug 10:20:30", "100 RETE4    Mir 12 Lug 10:20:30");
        Case("100 RETE4    Mir 12 Lug 10:20:30", "100 RETE4    Mer 12 Lug 10:20:30", ConfusedModel());
        Case("199 ITALIA1  Vin@18@Ago 21:15:30", "199 ITALIA1  Ven 18 Ago 21:15:30");
        Case("100 RETE4    DDD NN MMM 10:20:30", "100 RETE4    DDD NN MMM 10:20:30");
        Case("100 RETE4    xyz 12 Lxx 10:20:30", "100 RETE4    xyz 12 Lxx 10:20:30");

        // Through the squash: only with the word correction on.
        var packets = new List<byte[]>();
        for (int copy = 0; copy < 3; copy++)
        {
            byte[] header = Header(0x00);
            string display = "100 ITALIA1  Vin 18 Ago 10:20:30";
            for (int i = 0; i < 32; i++) header[10 + i] = Odd(display[i]);
            packets.Add(header);
            packets.Add(Row(1, "prove di trasmissione"));
        }
        string Squash(bool words, RecoverySquashReport report) => Text(RecoverySquasher.Build(packets, new RecoverySquashOptions
        {
            MinimumBodyRows = 0, RequireServiceHeader = false, CorrectWords = words, Report = report,
        })[0]);
        var log = new RecoverySquashReport();
        Verify("the squash repairs the header date with the word correction",
            Squash(true, log).Contains("Ven 18 Ago") && log.WordChanges.Any(change => change is { Row: 0, Before: "Vin", After: "Ven" }));
        Verify("without the word correction the header date stays as read",
            Squash(false, new RecoverySquashReport()).Contains("Vin 18 Ago"));
    }

    /// <summary>A capture that keeps reading 'e' as 'i' and as 'j', as the c5_2
    /// and tmc captures do.</summary>
    private static SmartConfusionModel ConfusedModel()
    {
        var model = new SmartConfusionModel();
        model.Learn('e', 'i', 200);
        model.Learn('e', 'j', 200);
        return model;
    }

    private static List<SmartWordRow> Rows(params string[] texts) =>
        texts.Select((text, index) =>
        {
            byte[] packet = Row(index + 1, text);
            return SmartWordRow.FromReceptions(packet, new[] { packet, packet, packet }, 1, index + 1);
        }).ToList();

    private static void LearnedConfusionsAllowTwoSubstitutionsInShortWords()
    {
        var rows = Rows("la notizia viinj data ora");
        new SmartWordCorrector(SmartLanguage.Italian, ConfusedModel()).Process(rows);
        Verify("a short word with two learned confusions is corrected (viinj -> viene)",
            Text(rows[0].Packet) == "la notizia viene data ora", Text(rows[0].Packet));
        var plain = Rows("la notizia viinj data ora");
        new SmartWordCorrector(SmartLanguage.Italian, new SmartConfusionModel()).Process(plain);
        Verify("without those confusions in the capture it is left as read",
            Text(plain[0].Packet) == "la notizia viinj data ora", Text(plain[0].Packet));
    }

    /// <summary>ultimj: the readings lean to "ultime" (this capture reads 'e' as
    /// 'j' far more than 'i'), "ultimi" is the commoner word: not enough alone.
    /// "le" before it settles it; "gli" is not enough to go against the readings.</summary>
    private static void ArticleDecidesTheFinalVowel()
    {
        var model = new SmartConfusionModel();
        model.Learn('e', 'j', 400);
        model.Learn('e', 'i', 20);
        model.Learn('i', 'j', 20);
        var rows = Rows("ultimj notizie", "le ultimj notizie", "gli ultimj giorni");
        new SmartWordCorrector(SmartLanguage.Italian, model).Process(rows);
        string[] texts = rows.Select(row => Text(row.Packet)).ToArray();
        Verify("the article before a word decides between endings the word alone cannot (le ultime)",
            texts[0] == "ultimj notizie" && texts[1] == "le ultime notizie" && texts[2] == "gli ultimj giorni",
            string.Join(" / ", texts));
    }

    private static void TokensWithAParenthesisAreTriedWholeThenInParts()
    {
        var rows = Rows("prove di impaginazionj(pppz");
        new SmartWordCorrector(SmartLanguage.Italian, ConfusedModel()).Process(rows);
        Verify("a word followed by mosaic garbage after a parenthesis is corrected on its own",
            Text(rows[0].Packet) == "prove di impaginazione(pppz", Text(rows[0].Packet));
    }

    private static void Verify(string name, bool condition, string detail = "")
    {
        if (!condition) throw new Exception($"FAILED: {name}{(detail.Length > 0 ? $" ({detail})" : "")}");
        Console.WriteLine($"PASS: {name}");
    }

    private static void LanguageKnowsItalianWords()
    {
        var language = SmartLanguage.Italian;
        Verify("the Italian dictionary knows words, elisions and accented endings, not misreadings",
            language.Known("tecniche") && language.Known("SOTTOTITOLI") && language.Known("l'impaginazione")
            && language.Known("perche'") && !language.Known("tecnjche") && !language.Known("impaoinbzione")
            && language.Known("computer") && language.Score("pagina") > language.Score("paoina"));
    }

    private static byte Odd(int value)
    {
        value &= 0x7F;
        return BitOperations.PopCount((uint)value) % 2 == 0 ? (byte)(value | 0x80) : (byte)value;
    }

    private static byte[] Header(int page)
    {
        var packet = new byte[42];
        packet[0] = Hamming.Encode84(1);
        packet[1] = Hamming.Encode84(0);
        packet[2] = Hamming.Encode84(page & 15);
        packet[3] = Hamming.Encode84(page >> 4);
        for (int i = 4; i < 10; i++) packet[i] = Hamming.Encode84(0);
        for (int i = 10; i < 42; i++) packet[i] = Odd(' ');
        return packet;
    }

    private static byte[] Row(int row, string text)
    {
        var packet = new byte[42];
        int address = (row << 3) | 1;
        packet[0] = Hamming.Encode84(address & 15);
        packet[1] = Hamming.Encode84(address >> 4);
        string padded = text.PadRight(40)[..40];
        for (int i = 0; i < 40; i++) packet[2 + i] = Odd(padded[i]);
        return packet;
    }

    private static string Text(byte[]? packet) =>
        packet is null ? "" : new string(packet.Skip(2).Select(value => (char)(value & 0x7F)).ToArray()).TrimEnd();

    /// <summary>Every reception reads "tecnjche" and "impaoinazione" (systematic
    /// errors no vote can fix) and a run of '@' where spaces were; "prove" and
    /// "di" are right.</summary>
    private static void SquashCorrectsMisreadWords()
    {
        var packets = new List<byte[]>();
        for (int copy = 0; copy < 3; copy++)
        {
            packets.Add(Header(0x00));
            packets.Add(Row(1, "prove tecnjche di impaoinazione"));
            packets.Add(Row(2, "ELENCO @@@@ PROGRAMMI"));
        }
        Dictionary<int, string> Recover(bool words)
        {
            var store = new PageStore();
            var assembler = new PageAssembler(store);
            foreach (var packet in RecoverySquasher.Build(packets, new RecoverySquashOptions
                     {
                         MinimumBodyRows = 0, RequireServiceHeader = false, CorrectWords = words,
                     }))
                assembler.Feed(packet);
            assembler.FinalizeAll();
            var page = store.AllInstances.Single();
            return new Dictionary<int, string> { [1] = Text(page.Page.RawRows[1]), [2] = Text(page.Page.RawRows[2]) };
        }

        var plain = Recover(words: false);
        var corrected = Recover(words: true);
        Verify("without word correction systematic misreadings stay",
            plain[1] == "prove tecnjche di impaoinazione", plain[1]);
        Verify("word correction repairs misread words and keeps right ones",
            corrected[1] == "prove tecniche di impaginazione", corrected[1]);
        Verify("word correction turns words made only of '@' back into spaces",
            corrected[2] == "ELENCO      PROGRAMMI", corrected[2]);
    }
}
