#nullable enable
using System.Numerics;
using TeletextRecoveReese.Core;

/// <summary>Regression tests for pages whose parts change between receptions (fork).</summary>
internal static class ChangingPartsRegressions
{
    public static void Run()
    {
        ChangingRowsComeFromOneVersion();
        SubpagesOfALongRotationStayApart();
    }

    private static void Verify(string name, bool condition, string detail = "")
    {
        if (!condition) throw new Exception($"FAILED: {name}{(detail.Length > 0 ? $" ({detail})" : "")}");
        Console.WriteLine($"PASS: {name}");
    }

    private static byte Odd(int value)
    {
        value &= 0x7F;
        return BitOperations.PopCount((uint)value) % 2 == 0 ? (byte)(value | 0x80) : (byte)value;
    }

    private static byte[] Header(int subpage)
    {
        var packet = new byte[42];
        packet[0] = Hamming.Encode84(1);
        packet[1] = packet[2] = packet[3] = Hamming.Encode84(0);
        packet[4] = Hamming.Encode84(subpage & 15);
        packet[5] = Hamming.Encode84(subpage >> 4 & 7);
        for (int i = 6; i < 10; i++) packet[i] = Hamming.Encode84(0);
        for (int i = 10; i < 42; i++) packet[i] = Odd(' ');
        return packet;
    }

    private static byte[] Row(int row, string text, Random random, int errors)
    {
        var packet = new byte[42];
        int address = (row << 3) | 1;
        packet[0] = Hamming.Encode84(address & 15);
        packet[1] = Hamming.Encode84(address >> 4);
        string padded = text.PadRight(40)[..40];
        for (int i = 0; i < 40; i++) packet[2 + i] = Odd(padded[i]);
        for (int e = 0; e < errors; e++) packet[2 + random.Next(40)] = Odd(random.Next(0x21, 0x7E));
        return packet;
    }

    private static List<Dictionary<int, string>> Recover(List<byte[]> packets, bool separate, bool group)
    {
        var store = new PageStore();
        var assembler = new PageAssembler(store);
        foreach (var packet in RecoverySquasher.Build(packets, new RecoverySquashOptions
                 {
                     MinimumBodyRows = 0, RequireServiceHeader = false, SeparateChangingParts = separate, GroupByContent = group,
                 }))
            assembler.Feed(packet);
        assembler.FinalizeAll();
        return store.AllInstances.Select(instance => Enumerable.Range(1, 24)
            .Where(row => instance.Page.RawRows[row] is not null)
            .ToDictionary(row => row, row => new string(instance.Page.RawRows[row]!.Skip(2).Select(value => (char)(value & 0x7F)).ToArray()).TrimEnd())).ToList();
    }

    private static void ChangingRowsComeFromOneVersion()
    {
        (string Title, string Text)[] news =
        [
            ("15:48 RONALDO OPERATO OGGI A PARIGI", "Per rottura tendine rotuleo     p.204"),
            ("16:38 RONALDO: 'TORNERO' A GIOCARE'", "Lo ha detto ad un amico         p.212"),
            ("18:22 BENZINA: NUOVA ONDATA DI RIBASSI", "Tagliano i prezzi 5 compagnie   p.151"),
        ];
        string[] boxes = ["OGGI 13/4", "CINEMA   370"];
        var random = new Random(5);
        var packets = new List<byte[]>();
        for (int copy = 0; copy < 21; copy++)
        {
            var (title, text) = news[copy % 3];
            packets.Add(Header(0));
            packets.Add(Row(1, "ITALIA 1 INDICE DELLE PAGINE", random, 2));
            packets.Add(Row(8, title, random, 1));
            packets.Add(Row(9, text, random, 1));
            packets.Add(Row(15, "METEO.............180   " + boxes[copy / 2 % 2], random, 2));
        }
        var page = Recover(packets, separate: true, group: false).Single();
        Verify("changing rows are recovered whole, and rows that change together from the same version",
            news.Any(item => item.Title == page[8] && item.Text == page[9]), page[8] + "|" + page[9]);
        Verify("a box beside fixed text comes from one version, the fixed text from every reception",
            boxes.Any(box => page[15] == "METEO.............180   " + box), page[15]);
        Verify("rows that do not change are recovered as before", page[1] == "ITALIA 1 INDICE DELLE PAGINE", page[1]);
    }

    private static void SubpagesOfALongRotationStayApart()
    {
        // Fourteen tables with the same frame, as the fund prices of Mediavideo:
        // none has a tenth of the receptions of the page.
        var random = new Random(7);
        string Line(int subpage, int row) => $"Fondo {(char)('A' + subpage)}{(char)('a' + (subpage * 7 + row) % 26)}{(char)('a' + (subpage * 3 + row * 5) % 26)}      {10 + subpage * 5 + row},{100 + subpage * 37 % 900}";
        var packets = new List<byte[]>();
        for (int copy = 0; copy < 5; copy++)
            for (int subpage = 1; subpage <= 14; subpage++)
            {
                packets.Add(Header(subpage));
                for (int row = 1; row <= 7; row++) packets.Add(Row(row, "FONDI DI INVESTIMENTO - QUOTAZIONI ODIERNE", random, 1));
                for (int row = 8; row <= 12; row++) packets.Add(Row(row, Line(subpage, row), random, 0));
            }
        var pages = Recover(packets, separate: false, group: true);
        Verify("the subpages of a long rotation are not merged by their common frame",
            pages.Count == 14 && pages.Select(page => page[8]).Distinct().Count() == 14, $"{pages.Count} pages");
    }
}
