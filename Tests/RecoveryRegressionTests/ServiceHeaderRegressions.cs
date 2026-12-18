#nullable enable
using System.Numerics;
using TeletextRecoveReese.Core;

/// <summary>Regression tests for the service header filter with more than one
/// service on a tape (fork).</summary>
internal static class ServiceHeaderRegressions
{
    public static void Run()
    {
        TwoServicesOnOneTapeAreBothKept();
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

    private static byte[] Header(int magazine, int page, string text)
    {
        var packet = new byte[42];
        packet[0] = Hamming.Encode84(magazine & 7);
        packet[1] = Hamming.Encode84(0);
        packet[2] = Hamming.Encode84(page & 15);
        packet[3] = Hamming.Encode84(page >> 4);
        for (int i = 4; i < 10; i++) packet[i] = Hamming.Encode84(0);
        string padded = text.PadRight(32)[..32];
        for (int i = 0; i < 32; i++) packet[10 + i] = Odd(padded[i]);
        return packet;
    }

    private static byte[] Row(int magazine, int row, string text)
    {
        var packet = new byte[42];
        int address = (row << 3) | (magazine & 7);
        packet[0] = Hamming.Encode84(address & 15);
        packet[1] = Hamming.Encode84(address >> 4);
        string padded = text.PadRight(40)[..40];
        for (int i = 0; i < 40; i++) packet[2 + i] = Odd(padded[i]);
        return packet;
    }

    /// <summary>Eight CANALE5 pages, then thirty TELEVIDEO pages (c5_2: one
    /// recording after the other), and six pages whose headers are noise. Only
    /// the noise must go: with one profile for the whole capture, TELEVIDEO set
    /// the service and every CANALE5 page was dropped.</summary>
    private static void TwoServicesOnOneTapeAreBothKept()
    {
        var packets = new List<byte[]>();
        void Page(int magazine, int page, string header)
        {
            for (int copy = 0; copy < 3; copy++)
            {
                packets.Add(Header(magazine, page, header));
                for (int row = 1; row <= 4; row++)
                    packets.Add(Row(magazine, row, $"pagina {magazine}{page:X2} riga {row}"));
            }
        }
        for (int page = 0; page < 8; page++)
            Page(1, page, $"1{page:X2}.CANALE5  Sab 19 Ago.21:58:{page:D2}");
        for (int page = 0; page < 30; page++)
            Page(4 + page / 10, page % 10, $"{4 + page / 10}{page % 10:X2} TELEVIDEO Sa 19 Ago 22:29:{page:D2}");
        var random = new Random(1);
        for (int page = 0; page < 6; page++)
            Page(2, page, new string(Enumerable.Range(0, 32).Select(_ => (char)random.Next(0x21, 0x7F)).ToArray()));

        var store = new PageStore();
        var assembler = new PageAssembler(store);
        foreach (var packet in RecoverySquasher.Build(packets, new RecoverySquashOptions()))
            assembler.Feed(packet);
        assembler.FinalizeAll();
        var magazines = store.AllInstances.GroupBy(instance => instance.Magazine)
            .ToDictionary(group => group.Key, group => group.Select(instance => instance.PageNumber).Distinct().Count());
        string detail = string.Join(", ", magazines.OrderBy(pair => pair.Key).Select(pair => $"magazine {pair.Key}: {pair.Value}"));
        Verify("a tape with two services keeps the pages of both",
            magazines.GetValueOrDefault(1) == 8 && magazines.GetValueOrDefault(4) + magazines.GetValueOrDefault(5) + magazines.GetValueOrDefault(6) == 30,
            detail);
        Verify("pages whose header is noise are still dropped", !magazines.ContainsKey(2), detail);
    }
}
