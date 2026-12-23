#nullable enable
using System.Numerics;
using TeletextRecoveReese.Core;

/// <summary>Regression tests for the separation of the broadcasters of a recording (fork).</summary>
internal static class SeparateServicesRegressions
{
    private const int PacketsPerSecond = 100;
    private static readonly RecoverySquashOptions Options = new()
    {
        MinimumBodyRows = 0, UseLearnedConfusions = true, RebuildHeaders = true, GroupByContent = true, SeparateChangingParts = true,
    };

    public static void Run()
    {
        var (retequattro, italia) = ("RETE4    Gio 10 Ago", "ITALIA1  Gio 10 Ago");
        var jump = Stream((retequattro, 72000, 40), (italia, 80000, 40), (retequattro, 75000, 40));
        var found = RecordedService.Find(jump);
        Verify("two channels and a return to the first are two services, the first in two pieces",
            Names(found) == "RETE4:2 ITALIA1:1", Names(found));
        Verify("the pieces cover every packet of the recording",
            found.SelectMany(service => service.Pieces).Sum(piece => piece.EndPacket - piece.FirstPacket) == jump.Count);
        Verify("a service lists its pages", found.All(service => service.Pages == 5),
            string.Join(",", found.Select(service => service.Pages)));

        var live = Stream((retequattro, 72000, 40), (italia, 72040, 40));
        found = RecordedService.Find(live);
        Verify("a change of channel without a jump of the clock is found from the name",
            Names(found) == "RETE4:1 ITALIA1:1", Names(found));
        Verify("the cut is at the first header of the second channel",
            found[1].Pieces[0].FirstPacket == 40 * PacketsPerSecond, $"{found[1].Pieces[0].FirstPacket}");

        found = RecordedService.Find(Stream((retequattro, 72000, 40), ("RETE4    Ven 11 Ago", 72000, 40)));
        Verify("one channel on two days is two entries", Names(found) == "RETE4:1 RETE4:1", Names(found));
        found = RecordedService.Find(Stream(("RAI 1    Gio 10 Ago", 72000, 40), ("RAI 2    Gio 10 Ago", 72040, 40)));
        Verify("names that differ by a digit are two services", Names(found) == "RAI 1:1 RAI 2:1", Names(found));
        found = RecordedService.Find(Stream((retequattro, 72000, 40), ("RJTE4    Gjo 10 Ago", 72100, 40)));
        Verify("a misread name is the same service", Names(found) == "RETE4:2", Names(found));

        var single = Stream((retequattro, 72000, 40), (retequattro, 72500, 40));
        var service = RecordedService.Find(single);
        Verify("a single service squashed on its own equals the ordinary squash",
            Same(RecoverySquasher.BuildSeparately(single, Ranges(service), Options)[0], RecoverySquasher.Build(single, Options)));

        var squashes = RecoverySquasher.BuildSeparately(live, Ranges(RecordedService.Find(live)), Options);
        Verify("each squash holds only the text of its service",
            Text(squashes[0]).Contains("notizie di RETE4") && !Text(squashes[0]).Contains("ITALIA1")
            && Text(squashes[1]).Contains("notizie di ITALIA1") && !Text(squashes[1]).Contains("RETE4"));
        var headers = RecoverySquasher.Combine(squashes).Where(IsHeader).Select(packet => Convert.ToHexString(packet, 0, 8)).ToList();
        Verify("in a single squash the shared pages keep both services on different subcodes",
            headers.Count == 10 && headers.Distinct().Count() == 10, $"{headers.Count} headers, {headers.Distinct().Count()} distinct");
    }

    private static void Verify(string name, bool condition, string detail = "")
    {
        if (!condition) throw new Exception($"FAILED: {name}{(detail.Length > 0 ? $" ({detail})" : "")}");
        Console.WriteLine($"PASS: {name}");
    }

    private static string Names(IReadOnlyList<RecordedService> services) =>
        string.Join(' ', services.Select(service => $"{service.Name}:{service.Pieces.Count}"));

    private static List<IReadOnlyList<(int, int)>> Ranges(IReadOnlyList<RecordedService> services) =>
        services.Select(service => (IReadOnlyList<(int, int)>)service.Pieces
            .Select(piece => (piece.FirstPacket, piece.EndPacket)).ToList()).ToList();

    private static bool Same(IReadOnlyList<byte[]> a, IReadOnlyList<byte[]> b) =>
        a.Count == b.Count && a.Zip(b).All(pair => pair.First.AsSpan().SequenceEqual(pair.Second));

    private static string Text(IReadOnlyList<byte[]> packets) =>
        string.Join('\n', packets.Select(packet => new string(packet.Skip(2).Select(value => (char)(value & 0x7F)).ToArray())));

    private static bool IsHeader(byte[] packet) =>
        (Hamming.Decode84(packet[0]).Value | Hamming.Decode84(packet[1]).Value << 4) >> 3 == 0;

    private static byte Odd(int value) =>
        BitOperations.PopCount((uint)(value & 0x7F)) % 2 == 0 ? (byte)(value & 0x7F | 0x80) : (byte)(value & 0x7F);

    /// <summary>Pages 100-104 sent in turn, a header and four rows each, at 100 packets a second.</summary>
    private static List<byte[]> Stream(params (string Name, int Clock, int Seconds)[] pieces)
    {
        var packets = new List<byte[]>();
        foreach (var (name, clock, seconds) in pieces)
            for (int index = 0; index < seconds * PacketsPerSecond; index++)
            {
                int page = index / 5 % 5, row = index % 5;
                var packet = new byte[42];
                int address = row << 3 | 1;
                packet[0] = Hamming.Encode84(address & 15);
                packet[1] = Hamming.Encode84(address >> 4);
                int time = clock + index / PacketsPerSecond;
                string text = row == 0
                    ? $"10{page} {name}".PadRight(24) + $"{time / 3600:00}:{time / 60 % 60:00}:{time % 60:00}"
                    : $"riga {row} pagina 10{page} notizie di {name.Split("  ")[0]}".PadRight(40);
                int start = row == 0 ? 10 : 2;
                if (row == 0)
                {
                    for (int i = 2; i < 10; i++) packet[i] = Hamming.Encode84(0);
                    packet[2] = Hamming.Encode84(page);
                }
                for (int i = start; i < 42; i++) packet[i] = Odd(text[i - start]);
                packets.Add(packet);
            }
        return packets;
    }
}
