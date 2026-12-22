#nullable enable
using System.Numerics;
using TeletextRecoveReese.Core;

/// <summary>Regression tests for tape-trained deconvolution patterns (fork).
/// A synthetic "tape" always lets two bits of 'O' leak high, so the bundled
/// patterns read it as '_' in every reception; training on the right text must
/// repair it without breaking the other characters.</summary>
internal static class TapeTrainingRegressions
{
    public static void Run()
    {
        TrainingAlwaysUsesTheMlseDecoder();
        TrainingRepairsASystematicError();
        SparseRowsDoNotTeachLettersSpaces();
        LabelsKeepOnlyWordFinalE();
    }

    /// <summary>'@' is 'é' in Italian: kept only at the end of a lowercase word.</summary>
    private static void TrainingAlwaysUsesTheMlseDecoder()
    {
        var chosen = new VbiCaptureOptions("test", 17730000, 1135, 160, 190, true, 16, 0, 16, Mlse: false);
        byte[] table = [1, 2, 3];
        var used = TapePatternTrainer.PassOptions(chosen, table);
        Verify("training passes use the MLSE decoder even when it is off for the deconvolution",
            used.Mlse && ReferenceEquals(used.ParityTable, table) && !chosen.Mlse);
    }

    private static void LabelsKeepOnlyWordFinalE()
    {
        byte[] row = System.Text.Encoding.ASCII.GetBytes("@RETEQUATTRO@ perch@ TG4@ n@, @@ a@b".PadRight(40));
        TapePatternTrainer.CleanAtTokens(row);
        string text = System.Text.Encoding.ASCII.GetString(row).TrimEnd();
        Verify("training labels keep '@' only as a word-final e-acute",
            text == " RETEQUATTRO  perch@ TG4  n@,    a b", text);
    }

    /// <summary>Every reception of a row is blank, while the recovered row of the
    /// same page has a lone 'R' (another subpage, a changed table cell...). Counting
    /// blank columns the two rows look 97% alike; the 'R' patterns must not learn
    /// the shape of spaces, or real spaces are later read as 'R'.</summary>
    private static void SparseRowsDoNotTeachLettersSpaces()
    {
        byte[] bundled;
        using (var stream = VbiPatternResources.OpenParity(VbiTapeFormat.Vhs))
        using (var buffer = new MemoryStream())
        {
            stream.CopyTo(buffer);
            bundled = buffer.ToArray();
        }
        var random = new Random(9);
        var blank = Row("");
        var labels = new List<byte[]> { Header(), Row(new string(' ', 20) + "R") };
        var trainer = new TapePatternTrainer(bundled, labels);
        long line = 0;
        trainer.OnPacketBits(line++, Header(), new float[368]);
        for (int copy = 0; copy < 200; copy++)
            trainer.OnPacketBits(line++, blank, Bits(blank, random, defect: false));
        var (trained, _) = trainer.Build(1);
        // only the R patterns could have been damaged: compare them
        int width = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bundled);
        int count = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bundled.AsSpan(8));
        bool rUnchanged = true;
        for (int p = 0; p < count; p++)
            if ((bundled[14 + count * width + p] & 0x7F) == 'R'
                && !bundled.AsSpan(14 + p * width, width).SequenceEqual(trained.AsSpan(14 + p * width, width)))
                rUnchanged = false;
        Verify("tape training does not teach a letter the shape of spaces from mostly blank rows", rUnchanged);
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

    private static byte[] Header()
    {
        var packet = new byte[42];
        packet[0] = Hamming.Encode84(1);
        packet[1] = Hamming.Encode84(0);
        for (int i = 2; i < 10; i++) packet[i] = Hamming.Encode84(0);
        for (int i = 10; i < 42; i++) packet[i] = Odd(' ');
        return packet;
    }

    /// <summary>One value per bit, LSB first, byte j at bits 24 + 8j, as the
    /// matcher reads rows (byte 2 is matched from offset 32 with one byte of
    /// context before). Ones are high, zeros low, with some noise; bit 4 and the
    /// parity bit of every 'O' leak high, which makes a legal '_' (0xDF).</summary>
    private static float[] Bits(byte[] packet, Random random, bool defect)
    {
        var bits = new float[368];
        for (int j = 0; j < 42; j++)
            for (int k = 0; k < 8; k++)
            {
                bool one = ((packet[j] >> k) & 1) != 0;
                float level = one ? 215 : 40;
                if (defect && (packet[j] & 0x7F) == 'O' && k is 4 or 7) level = 185;
                bits[24 + 8 * j + k] = level + (float)(random.NextDouble() * 30 - 15);
            }
        return bits;
    }

    private static void TrainingRepairsASystematicError()
    {
        string[] texts =
        [
            "ORARI DEI PROGRAMMI DI OGGI", "SOTTOTITOLI ALLA PAGINA 777", "ELENCO DEI PROGRAMMI",
            "TG4 ORE 11.30 E ORE 19.00", "OGGI IN ONDA: SENTIERI", "BUONGIORNO ITALIA OGNI MATTINA",
        ];
        var random = new Random(3);
        var rows = new List<(byte[] Truth, float[] Bits)>();
        for (int copy = 0; copy < 40; copy++)
            foreach (string text in texts)
            {
                byte[] truth = Row(text);
                rows.Add((truth, Bits(truth, random, defect: true)));
            }

        byte[] Decode(float[] bits, byte[]? table) =>
            TeletextLevel15.MatchDisplayableCharacters(bits, 40, VbiTapeFormat.Vhs, level15: false, table, inputOffset: 32);
        double Accuracy(byte[]? table, Func<int, bool> which)
        {
            long right = 0, total = 0;
            foreach (var (truth, bits) in rows.Take(texts.Length * 4))
            {
                byte[] read = Decode(bits, table);
                for (int i = 0; i < 40; i++)
                {
                    if (!which(truth[2 + i] & 0x7F)) continue;
                    total++;
                    if ((read[i] & 0x7F) == (truth[2 + i] & 0x7F)) right++;
                }
            }
            return total == 0 ? 1 : (double)right / total;
        }

        byte[] bundled;
        try
        {
            Decode(rows[0].Bits, null);
            using var stream = VbiPatternResources.OpenParity(VbiTapeFormat.Vhs);
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            bundled = buffer.ToArray();
        }
        catch (Exception exception) when (exception is InvalidOperationException or DllNotFoundException)
        {
            Console.WriteLine($"SKIP: tape training needs OpenCL ({exception.Message})");
            return;
        }

        double oBefore = Accuracy(null, value => value == 'O');
        double othersBefore = Accuracy(null, value => value != 'O');

        // Labels: the right text. Receptions: what the bundled patterns read.
        // One reception per text, each with its header, as in a broadcast.
        var labels = texts.SelectMany(text => new[] { Header(), Row(text) }).ToList();
        var trainer = new TapePatternTrainer(bundled, labels);
        long line = 0;
        trainer.OnPacketBits(line++, Header(), new float[368]);
        foreach (var (truth, bits) in rows)
        {
            byte[] read = (byte[])truth.Clone();
            Decode(bits, null).CopyTo(read, 2);
            trainer.OnPacketBits(line++, read, bits);
        }
        var (trained, pass) = trainer.Build(1);

        // Callers may reuse one buffer for every row: the result must not change.
        var reusing = new TapePatternTrainer(bundled, labels);
        var shared = new float[368];
        line = 0;
        reusing.OnPacketBits(line++, Header(), new float[368]);
        foreach (var (truth, bits) in rows)
        {
            byte[] read = (byte[])truth.Clone();
            Decode(bits, null).CopyTo(read, 2);
            bits.CopyTo(shared, 0);
            reusing.OnPacketBits(line++, read, shared);
        }
        Verify("tape training gives the same patterns when the caller reuses its bit buffer",
            reusing.Build(1).Table.AsSpan().SequenceEqual(trained));

        double oAfter = Accuracy(trained, value => value == 'O');
        double othersAfter = Accuracy(trained, value => value != 'O');
        Verify("bundled patterns misread the synthetic tape's 'O' systematically",
            oBefore < 0.2 && othersBefore > 0.95, $"O {oBefore:P0}, others {othersBefore:P1}");
        Verify("tape-trained patterns read the 'O' and keep the other characters",
            oAfter > 0.95 && othersAfter >= othersBefore - 0.01 && pass.PatternsUpdated > 0,
            $"O {oAfter:P0}, others {othersAfter:P1}, {pass.PatternsUpdated} patterns");
    }
}
