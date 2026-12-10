#nullable enable
using System.Buffers.Binary;
using System.Numerics;
using TeletextRecoveReese.Core;

/// <summary>Regression tests for the soft deconvolution candidates (fork):
/// .soft file format, GPU top-3 matching, use in the smart squash.</summary>
internal static class SoftCandidatesRegressions
{
    public static void Run()
    {
        FileFormatRoundTripsAndConcatenates();
        TopThreeMatchesTheStandardMatcher();
        SquashUsesCandidatesOnTwoReceptions();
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

    private static byte[] Record(int offset, char second, char third, byte margin2, byte margin3)
    {
        var record = new byte[TeletextSoftCandidates.RecordLength];
        record[offset * 4] = Odd(second);
        record[offset * 4 + 1] = Odd(third);
        record[offset * 4 + 2] = margin2;
        record[offset * 4 + 3] = margin3;
        return record;
    }

    private static byte[] WriteFile(IEnumerable<byte[]?> records)
    {
        using var stream = new MemoryStream();
        using (var writer = new TeletextSoftCandidates.Writer(stream, leaveOpen: true))
            foreach (var record in records) writer.Write(record);
        return stream.ToArray();
    }

    // ---------------------------------------------------------------- format

    private static void FileFormatRoundTripsAndConcatenates()
    {
        byte[] first = WriteFile(new[] { Record(5, 'j', 'i', 10, 40), null });
        byte[] second = WriteFile(new[] { null, null, Record(12, 'e', 'f', 200, 220) });
        var single = TeletextSoftCandidates.Read(new MemoryStream(first));
        var joined = TeletextSoftCandidates.Read(new MemoryStream([.. first, .. second]));
        Verify("soft files round-trip and concatenate like their .t42 files",
            single.Count == 2 && joined.Count == 5
            && joined.Record(0)[5 * 4] == Odd('j') && joined.Record(4)[12 * 4] == Odd('e')
            && joined.Record(1).ToArray().All(value => value == 0),
            $"{single.Count}, {joined.Count}");

        Span<(int Value, double Probability)> output = stackalloc (int, double)[3];
        int none = joined.Candidates(1, 5, Odd('e'), output);
        int count = joined.Candidates(0, 5, Odd('e'), output);
        Verify("soft candidates use the deplo-text calibration",
            count == 3 && output[0] == ('e', 0.636) && output[1] == ('j', 0.270) && output[2] == ('i', 0.055) && none == 0,
            string.Join(" ", output[..count].ToArray()));

        Span<byte> encoded = stackalloc byte[4];
        TeletextSoftCandidates.Encode(encoded, Odd('j'), Odd('i'), 100f, 200f, float.PositiveInfinity);
        Verify("soft margins are quantised like deplo-text",
            encoded[2] == 128 && encoded[3] == 255, $"{encoded[2]}, {encoded[3]}");
    }

    // ---------------------------------------------------------------- GPU

    private sealed record Table(int Width, int Count, int Start, int End, byte[] Patterns, byte[] Values);

    private static Table Read(Stream stream)
    {
        using (stream)
        using (var reader = new BinaryReader(stream))
        {
            byte[] header = reader.ReadBytes(14);
            int width = (int)BinaryPrimitives.ReadUInt32BigEndian(header);
            int count = (int)BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8));
            return new Table(width, count, header[12], header[13], reader.ReadBytes(width * count), reader.ReadBytes(count));
        }
    }

    /// <summary>A line of 40 characters built from pattern waveforms with noise:
    /// the first soft candidate must equal the standard matcher, and the three
    /// candidates must be the three closest distinct values.</summary>
    private static void TopThreeMatchesTheStandardMatcher()
    {
        Table table = Read(VbiPatternResources.OpenParity(VbiTapeFormat.Vhs));
        var random = new Random(7);
        const int characters = 40;
        var bits = new float[characters * 8 + 16];
        for (int ch = 0; ch < characters; ch++)
        {
            int pattern = random.Next(table.Count);
            for (int i = 0; i < table.Width; i++)
                bits[ch * 8 + i] = table.Patterns[pattern * table.Width + i];
        }
        for (int i = 0; i < bits.Length; i++) bits[i] += (float)(random.NextDouble() * 60 - 30);

        (byte[] Standard, byte[] Values, float[] Scores) result;
        try
        {
            result = TeletextSoftCandidates.MatchDisplayableCharacters(bits, characters, VbiTapeFormat.Vhs);
        }
        catch (Exception exception) when (exception is InvalidOperationException or DllNotFoundException)
        {
            Console.WriteLine($"SKIP: soft deconvolution needs OpenCL ({exception.Message})");
            return;
        }

        var problems = new List<string>();
        for (int ch = 0; ch < characters; ch++)
        {
            var best = new Dictionary<byte, double>();
            for (int pattern = 0; pattern < table.Count; pattern++)
            {
                double score = 0;
                for (int i = table.Start; i < table.End; i++)
                {
                    double d = bits[ch * 8 + i] - table.Patterns[pattern * table.Width + i];
                    score += d * d;
                }
                byte value = table.Values[pattern];
                if (!best.TryGetValue(value, out double current) || score < current) best[value] = score;
            }
            byte[] expected = best.OrderBy(pair => pair.Value).ThenBy(pair => pair.Key).Take(3).Select(pair => pair.Key).ToArray();
            byte[] actual = result.Values.AsSpan(ch * 3, 3).ToArray();
            if (result.Standard[ch] != actual[0] || !expected.SequenceEqual(actual))
                problems.Add($"{ch}: standard {result.Standard[ch]:X2}, soft {Convert.ToHexString(actual)}, expected {Convert.ToHexString(expected)}");
            if (!(result.Scores[ch * 3] <= result.Scores[ch * 3 + 1] && result.Scores[ch * 3 + 1] <= result.Scores[ch * 3 + 2]))
                problems.Add($"{ch}: scores not ordered");
        }
        Verify("GPU soft matching returns the standard character first and the next two closest values",
            problems.Count == 0, string.Join("; ", problems.Take(3)));
    }

    // ---------------------------------------------------------------- squash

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

    private static byte[] Row(string text)
    {
        var packet = new byte[42];
        int address = (1 << 3) | 1;
        packet[0] = Hamming.Encode84(address & 15);
        packet[1] = Hamming.Encode84(address >> 4);
        string padded = text.PadRight(40)[..40];
        for (int i = 0; i < 40; i++) packet[2 + i] = Odd(padded[i]);
        return packet;
    }

    /// <summary>Page 150 is received twice: "kcco" first, then "wcco". Neither
    /// letter occurs elsewhere in the capture, so the confusion vote has nothing
    /// to go on and keeps the lower value, 'k'. The first reception's soft data
    /// says 'w' was a close second, the second reception is sure of 'w': with the
    /// soft candidates the squash reads 'w'. Page 151, received three times with
    /// the same disagreement, is left to the majority.</summary>
    private static void SquashUsesCandidatesOnTwoReceptions()
    {
        var packets = new List<byte[]>();
        var records = new List<byte[]?>();
        void Add(byte[] packet, byte[]? record = null) { packets.Add(packet); records.Add(record); }
        for (int page = 0; page < 30; page++)
            for (int copy = 0; copy < 3; copy++)
            {
                Add(Header(((page / 10) << 4) | (page % 10)));
                Add(Row($"Le notizie del giorno {page:D2}"));
            }
        foreach (char first in new[] { 'k', 'w' })
        {
            Add(Header(0x50));
            Add(Row(first + "cco la pagina"), first == 'k' ? Record(2, 'w', 'j', 12, 40) : Record(2, 'k', 'j', 220, 240));
        }
        // Different letters on page 151, so that its majority does not teach the
        // confusion vote about page 150.
        foreach (char first in new[] { 'q', 'y', 'y' })
        {
            Add(Header(0x51));
            Add(Row(first + "cco la pagina"), first == 'q' ? Record(2, 'y', 'j', 12, 40) : Record(2, 'q', 'j', 220, 240));
        }
        var soft = TeletextSoftCandidates.Read(new MemoryStream(WriteFile(records)));

        Dictionary<int, char> Recover(RecoverySquashOptions options)
        {
            var store = new PageStore();
            var assembler = new PageAssembler(store);
            foreach (var packet in RecoverySquasher.Build(packets, options)) assembler.Feed(packet);
            assembler.FinalizeAll();
            return store.AllInstances.Where(instance => instance.PageNumber is 0x50 or 0x51)
                .ToDictionary(instance => instance.PageNumber, instance => (char)(instance.Page.RawRows[1]![2] & 0x7F));
        }

        var confusions = Recover(new RecoverySquashOptions { MinimumBodyRows = 0, RequireServiceHeader = false, UseLearnedConfusions = true });
        var withSoft = Recover(new RecoverySquashOptions
        {
            MinimumBodyRows = 0, RequireServiceHeader = false, UseLearnedConfusions = true, SoftCandidates = soft,
        });
        Verify("without soft candidates a two-copy tie keeps the first reception",
            confusions[0x50] == 'k', $"'{confusions[0x50]}'");
        Verify("soft candidates decide a two-copy tie",
            withSoft[0x50] == 'w', $"'{withSoft[0x50]}'");
        Verify("soft candidates leave subpages with three receptions to the majority",
            withSoft[0x51] == confusions[0x51], $"'{withSoft[0x51]}' vs '{confusions[0x51]}'");
    }
}
