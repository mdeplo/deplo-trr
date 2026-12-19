#nullable enable
using System.Numerics;
using TeletextRecoveReese.Core;

/// <summary>Regression tests for the smart recovery options of the squash
/// (learned confusions, rebuilt headers, grouping by content).</summary>
internal static class SmartRecoveryRegressions
{
    private const int Magazine = 1;

    public static void Run()
    {
        LearnedConfusionsDecideTies();
        HeadersAreRebuiltPerSegment();
        ContentGroupingSplitsAndMergesSubcodes();
    }

    // ------------------------------------------------------------------ helpers

    private static byte Odd(int value)
    {
        value &= 0x7F;
        return BitOperations.PopCount((uint)value) % 2 == 0 ? (byte)(value | 0x80) : (byte)value;
    }

    private static byte[] Header(int page, int subcode, string display)
    {
        var packet = new byte[42];
        int address = Magazine & 7;
        packet[0] = Hamming.Encode84(address & 15);
        packet[1] = Hamming.Encode84(address >> 4);
        packet[2] = Hamming.Encode84(page & 15);
        packet[3] = Hamming.Encode84(page >> 4);
        packet[4] = Hamming.Encode84(subcode & 15);
        packet[5] = Hamming.Encode84((subcode >> 4) & 7);
        packet[6] = Hamming.Encode84((subcode >> 8) & 15);
        packet[7] = Hamming.Encode84((subcode >> 12) & 3);
        packet[8] = Hamming.Encode84(0);
        packet[9] = Hamming.Encode84(0);
        string text = display.PadRight(32)[..32];
        for (int i = 0; i < 32; i++) packet[10 + i] = Odd(text[i]);
        return packet;
    }

    private static byte[] Row(int row, string text)
    {
        var packet = new byte[42];
        int address = (row << 3) | (Magazine & 7);
        packet[0] = Hamming.Encode84(address & 15);
        packet[1] = Hamming.Encode84(address >> 4);
        string padded = text.PadRight(40)[..40];
        for (int i = 0; i < 40; i++) packet[2 + i] = Odd(padded[i]);
        return packet;
    }

    private static void AddPage(List<byte[]> packets, int page, int subcode, string header, params string[] rows)
    {
        packets.Add(Header(page, subcode, header));
        for (int i = 0; i < rows.Length; i++) packets.Add(Row(i + 1, rows[i]));
    }

    private static List<PageInstance> Assemble(IReadOnlyList<byte[]> output)
    {
        var store = new PageStore();
        var assembler = new PageAssembler(store);
        foreach (var packet in output) assembler.Feed(packet);
        assembler.FinalizeAll();
        return store.AllInstances.ToList();
    }

    private static string Text(byte[]? packet, int start = 2)
    {
        if (packet is null) return string.Empty;
        return new string(packet.Skip(start).Select(value => (char)(value & 0x7F)).ToArray());
    }

    private static int DecimalPage(int index) => ((index / 10) << 4) | (index % 10);

    private static void Verify(string name, bool condition, string detail = "")
    {
        if (!condition) throw new Exception($"FAILED: {name}{(detail.Length > 0 ? $" ({detail})" : "")}");
        Console.WriteLine($"PASS: {name}");
    }

    // -------------------------------------------------------- confusion model

    /// <summary>The tape reads 'e' as 'j' and 'n' as '.' on many pages that have
    /// enough copies to tell. On a page received only twice, with the damaged copy
    /// first, the standard vote keeps the damaged reading; the learned model must
    /// pick the broadcast one. 'n' -> '.' matters because '.' has the lower code:
    /// a plain tie-break by value could not get it right by chance.</summary>
    private static void LearnedConfusionsDecideTies()
    {
        const string Line = "Le notizie del giorno sono qui";
        int ePosition = Line.IndexOf("del", StringComparison.Ordinal) + 1; // 'e'
        int nPosition = Line.IndexOf("notizie", StringComparison.Ordinal); // 'n'
        string damaged = Line[..ePosition] + "j" + Line[(ePosition + 1)..];
        damaged = damaged[..nPosition] + "." + damaged[(nPosition + 1)..];

        var packets = new List<byte[]>();
        for (int index = 0; index < 40; index++)
        {
            int page = DecimalPage(index);
            string good = $"{Line} {index:D2}";
            string bad = index % 2 == 0
                ? good[..ePosition] + "j" + good[(ePosition + 1)..]
                : good[..nPosition] + "." + good[(nPosition + 1)..];
            for (int copy = 0; copy < 4; copy++)
                AddPage(packets, page, 0, "SERVIZIO", copy == 2 ? bad : good, $"Pagina {index:D2}", "Fine");
        }
        int target = DecimalPage(50);
        AddPage(packets, target, 0, "SERVIZIO", damaged + " 50", "Pagina 50", "Fine");
        AddPage(packets, target, 0, "SERVIZIO", Line + " 50", "Pagina 50", "Fine");

        string Recovered(bool smart)
        {
            var output = RecoverySquasher.Build(packets, new RecoverySquashOptions
            {
                MinimumBodyRows = 0,
                RequireServiceHeader = false,
                UseLearnedConfusions = smart,
            });
            var page = Assemble(output).Single(instance => instance.PageNumber == target);
            return Text(page.Page.RawRows[1]).TrimEnd();
        }

        string standard = Recovered(smart: false);
        Verify("standard squash keeps the first copy when two copies disagree",
            standard == damaged + " 50", standard);
        string learned = Recovered(smart: true);
        Verify("learned confusions pick the broadcast character in a two-copy tie ('j'->'e', '.'->'n')",
            learned == Line + " 50", learned);
        var pages = Assemble(RecoverySquasher.Build(packets, new RecoverySquashOptions
        {
            MinimumBodyRows = 0,
            RequireServiceHeader = false,
            UseLearnedConfusions = true,
        }));
        Verify("learned confusions keep the clear majority on well received pages",
            pages.Where(instance => instance.PageNumber != target)
                .All(instance => !Text(instance.Page.RawRows[1]).Contains('j') && !Text(instance.Page.RawRows[1]).Contains('.')));
    }

    // ------------------------------------------------------------ headers

    /// <summary>A Televideo-like stream at 800 packets/s (header, 3 rows and 6
    /// empty packets per cycle) with 30 pages, a clock with damaged digits in 30%
    /// of the headers and a 219 s jump halfway (tape paused). The report must show
    /// two segments, and every recovered page must carry the clock of its last
    /// reception, within one second.</summary>
    private static void HeadersAreRebuiltPerSegment()
    {
        const int Cycles = 3000;
        const double Rate = 800.0;
        const double StartSeconds = 12 * 3600 + 34 * 60 + 10.3;
        const double Jump = 219.0;
        var random = new Random(1234);
        var packets = new List<byte[]>(Cycles * 10);
        var lastHeader = new Dictionary<int, int>();
        double SecondsAt(int packetIndex) =>
            StartSeconds + packetIndex / Rate + (packetIndex >= Cycles * 5 ? Jump : 0);

        for (int cycle = 0; cycle < Cycles; cycle++)
        {
            int index = cycle % 30;
            int page = DecimalPage(index);
            int position = packets.Count;
            int now = (int)Math.Floor(SecondsAt(position));
            string clock = $"{now / 3600 % 24:D2}:{now / 60 % 60:D2}:{now % 60:D2}";
            char[] clockChars = clock.ToCharArray();
            if (random.NextDouble() < 0.3)
            {
                int[] digits = { 0, 1, 3, 4, 6, 7 };
                int column = digits[random.Next(digits.Length)];
                clockChars[column] = (char)('0' + random.Next(10));
            }
            string display = $"TELEVIDEO {Magazine}{index / 10}{index % 10} 09/12/26 {new string(clockChars)}";
            AddPage(packets, page, 0, display,
                $"Notizia numero {index:D2}", "Testo della pagina", "Ultima riga");
            for (int empty = 0; empty < 6; empty++) packets.Add(new byte[42]);
            lastHeader[page] = position;
        }

        var report = new RecoverySquashReport();
        var output = RecoverySquasher.Build(packets, new RecoverySquashOptions
        {
            MinimumBodyRows = 0,
            RequireServiceHeader = false,
            RebuildHeaders = true,
            Report = report,
        });

        Verify("rebuilt headers report two recording segments",
            report.Segments.Count == 2,
            $"{report.Segments.Count} segments; {string.Join(" | ", report.Messages)}");
        double? jump = report.Segments[1].JumpSeconds;
        Verify("the clock jump between segments is measured",
            jump is double seconds && Math.Abs(seconds - Jump) <= 2, $"jump {jump}");
        Verify("segment header text keeps the service name",
            report.Segments.All(segment => segment.HeaderText.StartsWith("TELEVIDEO ", StringComparison.Ordinal)),
            string.Join(" | ", report.Segments.Select(segment => segment.HeaderText)));

        var pages = Assemble(output).Where(instance => instance.PageNumber <= 0x29).ToList();
        var wrong = new List<string>();
        foreach (var instance in pages)
        {
            string text = Text(instance.Page.RawRows[0], 10);
            string expectedPrefix = $"TELEVIDEO {Magazine}{instance.PageNumber:X2} 09/12/26 ";
            double expected = Math.Floor(SecondsAt(lastHeader[instance.PageNumber]));
            int clockStart = expectedPrefix.Length;
            string clock = text.Substring(clockStart, 8);
            bool parsed = TimeSpan.TryParseExact(clock, @"hh\:mm\:ss", null, out var actual);
            if (!text.StartsWith(expectedPrefix, StringComparison.Ordinal) || !parsed
                || Math.Abs(actual.TotalSeconds - expected % 86400) > 1)
                wrong.Add($"{instance.PageNumber:X2}: '{text}' expected {TimeSpan.FromSeconds(expected):hh\\:mm\\:ss}");
        }
        Verify("rebuilt headers carry the clock of the last reception within one second",
            pages.Count == 30 && wrong.Count == 0,
            $"{pages.Count} pages; {string.Join("; ", wrong.Take(5))}");
    }

    // --------------------------------------------------- content grouping

    /// <summary>Page 150 alternates two different subpages that were both received
    /// with subcode 0001 (misread subcode): grouping by content must give two
    /// subpages with distinct subcodes. Page 151 is one subpage received half under
    /// 0001 and half under 0002: grouping must give a single subpage.</summary>
    private static void ContentGroupingSplitsAndMergesSubcodes()
    {
        int mixed = DecimalPage(50), split = DecimalPage(51);
        var packets = new List<byte[]>();
        for (int copy = 0; copy < 6; copy++)
        {
            if (copy % 2 == 0)
                AddPage(packets, mixed, 1, "SERVIZIO", "Previsioni del tempo per domani", "Sole al nord", "Pioggia al sud");
            else
                AddPage(packets, mixed, 1, "SERVIZIO", "Risultati delle partite di calcio", "Roma 2 Lazio 1", "Milan 0 Inter 3");
            AddPage(packets, split, copy < 3 ? 1 : 2, "SERVIZIO", "Orari dei treni regionali", "Partenza 08:15", "Arrivo 09:40");
        }

        List<PageInstance> Recover(bool group) => Assemble(RecoverySquasher.Build(packets, new RecoverySquashOptions
        {
            MinimumBodyRows = 0,
            RequireServiceHeader = false,
            GroupByContent = group,
        }));

        var standard = Recover(group: false);
        Verify("without content grouping the subcode decides the subpages",
            standard.Count(instance => instance.PageNumber == mixed) == 1
            && standard.Count(instance => instance.PageNumber == split) == 2);

        var grouped = Recover(group: true);
        var mixedPages = grouped.Where(instance => instance.PageNumber == mixed).ToList();
        var texts = mixedPages.Select(instance => Text(instance.Page.RawRows[1]).TrimEnd()).OrderBy(text => text).ToList();
        Verify("content grouping splits two subpages received under one subcode",
            mixedPages.Count == 2
            && mixedPages.Select(instance => instance.Subpage).Distinct().Count() == 2
            && texts.SequenceEqual(new[] { "Previsioni del tempo per domani", "Risultati delle partite di calcio" }),
            string.Join(" | ", mixedPages.Select(instance => $"{instance.Subpage:X4} {Text(instance.Page.RawRows[1]).TrimEnd()}")));
        var splitPages = grouped.Where(instance => instance.PageNumber == split).ToList();
        Verify("content grouping merges one subpage received under two subcodes",
            splitPages.Count == 1 && Text(splitPages[0].Page.RawRows[1]).TrimEnd() == "Orari dei treni regionali",
            string.Join(" | ", splitPages.Select(instance => $"{instance.Subpage:X4}")));

        // Page 152: five good copies and one unreadable copy under 0001, and a
        // rarely seen second subpage received twice under 0002. The unreadable copy
        // must not become a subpage of its own; the rare subpage must survive.
        int rare = DecimalPage(52);
        var rarePackets = new List<byte[]>();
        for (int copy = 0; copy < 5; copy++)
            AddPage(rarePackets, rare, 1, "SERVIZIO", "Borsa di Milano in rialzo", "FTSE MIB +1,2%", "Spread a 120");
        AddPage(rarePackets, rare, 1, "SERVIZIO", "xq#7Zk!pW?vB2&mR", "Jt)9e@Lc^Qw", "%Hs0uY*nA[");
        for (int copy = 0; copy < 2; copy++)
            AddPage(rarePackets, rare, 2, "SERVIZIO", "Cambi delle valute estere", "Euro dollaro 1,08", "Euro sterlina 0,86");
        var rarePages = Assemble(RecoverySquasher.Build(rarePackets, new RecoverySquashOptions
        {
            MinimumBodyRows = 0,
            RequireServiceHeader = false,
            GroupByContent = true,
        })).Where(instance => instance.PageNumber == rare).ToList();
        var rareTexts = rarePages.Select(instance => Text(instance.Page.RawRows[1]).TrimEnd()).OrderBy(text => text).ToList();
        Verify("content grouping returns an unreadable copy to its subcode and keeps a rare subpage",
            rarePages.Count == 2
            && rareTexts.SequenceEqual(new[] { "Borsa di Milano in rialzo", "Cambi delle valute estere" }),
            string.Join(" | ", rarePages.Select(instance => $"{instance.Subpage:X4} {Text(instance.Page.RawRows[1]).TrimEnd()}")));

        // Page 153: a rotating page whose three subpages, each received under its own
        // subcode four times, share a large frame and differ only in two rows. The
        // shared frame must not make them one subpage.
        int rotating = DecimalPage(53);
        string[] frame = Enumerable.Range(0, 12).Select(row => $"CORNICE GRAFICA COMUNE RIGA {row:D2} ######").ToArray();
        string[][] bodies =
        {
            new[] { "FILM: DREAM ON", "Commedia americana" },
            new[] { "FILM: FANTOZZI", "Con Paolo Villaggio" },
            new[] { "FILM: LA TATA", "Serie con Fran Drescher" },
        };
        var rotatingPackets = new List<byte[]>();
        for (int round = 0; round < 4; round++)
            for (int subpage = 0; subpage < bodies.Length; subpage++)
                AddPage(rotatingPackets, rotating, subpage + 1, "SERVIZIO", frame.Concat(bodies[subpage]).ToArray());
        var rotatingPages = Assemble(RecoverySquasher.Build(rotatingPackets, new RecoverySquashOptions
        {
            MinimumBodyRows = 0,
            RequireServiceHeader = false,
            GroupByContent = true,
        })).Where(instance => instance.PageNumber == rotating).OrderBy(instance => instance.Subpage).ToList();
        Verify("content grouping keeps subpages that share a frame under their own subcodes",
            rotatingPages.Count == 3
            && rotatingPages.Select(instance => (instance.Subpage, Text(instance.Page.RawRows[13]).TrimEnd()))
                .SequenceEqual(new[] { (1, "FILM: DREAM ON"), (2, "FILM: FANTOZZI"), (3, "FILM: LA TATA") }),
            string.Join(" | ", rotatingPages.Select(instance => $"{instance.Subpage:X4} {Text(instance.Page.RawRows[13]).TrimEnd()}")));
    }
}
