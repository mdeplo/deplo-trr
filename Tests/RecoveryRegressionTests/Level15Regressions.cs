#nullable enable
using System.Buffers.Binary;
using System.Numerics;
using TeletextRecoveReese.Core;

/// <summary>Regression tests for the Teletext Level 1.5 mode (fork): double width
/// (0x0E) and double size (0x0F) never come out of the deconvolution or the
/// squash, and are shown as plain spaces.</summary>
internal static class Level15Regressions
{
    public static void Run()
    {
        PatternTablesDropLevel25Sizes();
        DeconvolutionPicksTheNextCandidate();
        SquashNeverEmitsLevel25Sizes();
        DisplayIgnoresLevel25Sizes();
    }

    private static void Verify(string name, bool condition, string detail = "")
    {
        if (!condition) throw new Exception($"FAILED: {name}{(detail.Length > 0 ? $" ({detail})" : "")}");
        Console.WriteLine($"PASS: {name}");
    }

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

    // ------------------------------------------------------------ deconvolution

    private static void PatternTablesDropLevel25Sizes()
    {
        var problems = new List<string>();
        foreach (VbiTapeFormat format in Enum.GetValues<VbiTapeFormat>())
        {
            Table original = Read(VbiPatternResources.OpenParity(format));
            Table filtered = Read(TeletextLevel15.FilterPatternTable(VbiPatternResources.OpenParity(format)));
            int removed = original.Values.Count(value => TeletextLevel15.IsLevel25SizeCode(value));
            var keptIndices = Enumerable.Range(0, original.Count)
                .Where(index => !TeletextLevel15.IsLevel25SizeCode(original.Values[index])).ToList();
            bool samePatterns = keptIndices.Count == filtered.Count
                && keptIndices.Select((source, target) =>
                        original.Values[source] == filtered.Values[target]
                        && original.Patterns.AsSpan(source * original.Width, original.Width)
                            .SequenceEqual(filtered.Patterns.AsSpan(target * filtered.Width, filtered.Width)))
                    .All(equal => equal);
            if (removed == 0 || filtered.Values.Any(value => TeletextLevel15.IsLevel25SizeCode(value)) || !samePatterns
                || filtered.Width != original.Width || filtered.Start != original.Start || filtered.End != original.End)
                problems.Add($"{format}: removed {removed}, kept {filtered.Count} of {original.Count}");
        }
        Verify("Level 1.5 parity tables drop only double width and double size patterns",
            problems.Count == 0, string.Join("; ", problems));
    }

    /// <summary>The exact waveform of a double size character: the standard
    /// deconvolution reads 0x0F; in Level 1.5 mode it reads the most similar
    /// remaining character, the one with the lowest squared distance.</summary>
    private static void DeconvolutionPicksTheNextCandidate()
    {
        Table table = Read(VbiPatternResources.OpenParity(VbiTapeFormat.Vhs));
        int source = Array.FindIndex(table.Values, value => (value & 0x7F) == 0x0F);
        float[] bits = table.Patterns.AsSpan(source * table.Width, table.Width).ToArray()
            .Select(value => (float)value).ToArray();

        byte expected = 0;
        double best = double.MaxValue;
        for (int pattern = 0; pattern < table.Count; pattern++)
        {
            if (TeletextLevel15.IsLevel25SizeCode(table.Values[pattern])) continue;
            double score = 0;
            for (int i = table.Start; i < table.End; i++)
            {
                double d = bits[i] - table.Patterns[pattern * table.Width + i];
                score += d * d;
            }
            if (score < best) { best = score; expected = table.Values[pattern]; }
        }

        byte standard, level15;
        try
        {
            standard = TeletextLevel15.MatchDisplayableCharacters(bits, 1, VbiTapeFormat.Vhs, level15: false)[0];
            level15 = TeletextLevel15.MatchDisplayableCharacters(bits, 1, VbiTapeFormat.Vhs, level15: true)[0];
        }
        catch (Exception exception) when (exception is InvalidOperationException or DllNotFoundException)
        {
            Console.WriteLine($"SKIP: Level 1.5 deconvolution needs OpenCL ({exception.Message})");
            return;
        }
        Verify("standard deconvolution reads a double size waveform as 0x0F",
            (standard & 0x7F) == 0x0F, $"0x{standard:X2}");
        Verify("Level 1.5 deconvolution reads it as the next most similar character",
            level15 == expected && !TeletextLevel15.IsLevel25SizeCode(level15),
            $"0x{level15:X2}, expected 0x{expected:X2}");
    }

    // ------------------------------------------------------------------- squash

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

    private static byte[] Row(int row, int attribute, string text)
    {
        var packet = new byte[42];
        int address = (row << 3) | 1;
        packet[0] = Hamming.Encode84(address & 15);
        packet[1] = Hamming.Encode84(address >> 4);
        packet[2] = Odd(attribute);
        string padded = text.PadRight(39)[..39];
        for (int i = 0; i < 39; i++) packet[3 + i] = Odd(padded[i]);
        return packet;
    }

    private static List<PageInstance> Assemble(IEnumerable<byte[]> packets)
    {
        var store = new PageStore();
        var assembler = new PageAssembler(store);
        foreach (var packet in packets) assembler.Feed(packet);
        assembler.FinalizeAll();
        return store.AllInstances.ToList();
    }

    private static void SquashNeverEmitsLevel25Sizes()
    {
        // Page 100: two copies, the first read 0x0F where the other has double height.
        // Page 101: one copy with double size. Page 102: one copy with double width.
        var packets = new List<byte[]>();
        void Add(int page, int attribute)
        {
            packets.Add(Header(page));
            packets.Add(Row(1, attribute, "TITOLO DEL GIORNO"));
            packets.Add(Row(2, 0x07, "Testo normale"));
        }
        Add(0x00, 0x0F);
        Add(0x00, 0x0D);
        Add(0x01, 0x0F);
        Add(0x02, 0x0E);

        Dictionary<int, int> Attributes(RecoverySquashOptions options) => Assemble(RecoverySquasher.Build(packets, options))
            .ToDictionary(instance => instance.PageNumber, instance => instance.Page.RawRows[1]![2] & 0x7F);

        var standard = Attributes(new RecoverySquashOptions { MinimumBodyRows = 0, RequireServiceHeader = false });
        Verify("standard squash keeps double size and double width readings",
            standard[0x00] == 0x0F && standard[0x01] == 0x0F && standard[0x02] == 0x0E,
            string.Join(", ", standard.Select(pair => $"{pair.Key:X2}:{pair.Value:X2}")));

        var level15 = Attributes(new RecoverySquashOptions { MinimumBodyRows = 0, RequireServiceHeader = false, Level15 = true });
        Verify("Level 1.5 squash takes the other copy's double height",
            level15[0x00] == 0x0D, $"0x{level15[0x00]:X2}");
        Verify("Level 1.5 squash turns a lone double size into double height and double width into normal size",
            level15[0x01] == 0x0D && level15[0x02] == 0x0C,
            $"0x{level15[0x01]:X2}, 0x{level15[0x02]:X2}");

        var smart = Assemble(RecoverySquasher.Build(packets, new RecoverySquashOptions
        {
            MinimumBodyRows = 0,
            RequireServiceHeader = false,
            Level15 = true,
            UseLearnedConfusions = true,
        }));
        Verify("Level 1.5 squash with learned confusions never emits a Level 2.5 size",
            smart.All(instance => instance.Page.RawRows.Where(raw => raw is { Length: 42 })
                .All(raw => raw!.Skip(2).All(value => !TeletextLevel15.IsLevel25SizeCode(value)))));
    }

    // ------------------------------------------------------------------ display

    private static void DisplayIgnoresLevel25Sizes()
    {
        var packets = new List<byte[]> { Header(0x00), Row(1, 0x0F, "GRANDE"), Row(2, 0x0E, "LARGO"), Row(3, 0x0D, "ALTO") };
        bool previous = TeletextLevel15.DisplayEnabled;
        try
        {
            TeletextLevel15.DisplayEnabled = false;
            var page = Assemble(packets).Single().Page;
            bool standard = page.Grid[1, 1].DoubleWidth && page.Grid[1, 1].DoubleHeight && page.Grid[1, 2].DoubleWidth;

            TeletextLevel15.DisplayEnabled = true;
            PageAssembler.Redecode(page);
            bool level15 = !page.Grid[1, 1].DoubleWidth && !page.Grid[1, 1].DoubleHeight
                && !page.Grid[1, 2].DoubleWidth && page.Grid[1, 3].DoubleHeight;
            Verify("Level 1.5 display shows double width and double size as spaces, keeps double height",
                standard && level15);
        }
        finally
        {
            TeletextLevel15.DisplayEnabled = previous;
        }
    }
}
