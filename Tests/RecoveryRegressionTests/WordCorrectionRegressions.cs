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
