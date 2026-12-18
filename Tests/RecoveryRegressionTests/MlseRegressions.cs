#nullable enable
using System.Numerics;
using TeletextRecoveReese.Core;

/// <summary>Regression tests for the MLSE decoder ported from Teletext Rescue (fork).</summary>
internal static class MlseRegressions
{
    public static void Run()
    {
        MlseReadsLinesThroughABlurringChannel();
        WordCorrectionKeepsAccentsWrittenAsApostrophes();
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

    private static byte[] Packet(int row, string text)
    {
        var packet = new byte[42];
        int address = (row << 3) | 1;
        packet[0] = Hamming.Encode84(address & 15);
        packet[1] = Hamming.Encode84(address >> 4);
        string padded = text.PadRight(40)[..40];
        for (int i = 0; i < 40; i++) packet[2 + i] = Odd(padded[i]);
        return packet;
    }

    /// <summary>The line at eight samples per bit as the deconvolution hands it
    /// over: run-in, framing code and packet, each bit blurred over its
    /// neighbours (a box of 1.75 bits, as a worn VHS spreads them), with a
    /// level offset and noise.</summary>
    private static float[] Line(byte[] packet, Random random, double noise)
    {
        var bits = new List<int>();
        foreach (byte value in new byte[] { 0x55, 0x55, 0x27 }.Concat(packet))
            for (int k = 0; k < 8; k++) bits.Add((value >> k) & 1);
        int margin = VbiDeconvolutionEngine.OversampledMargin;
        var square = new double[368 * 8 + 2 * margin];
        for (int i = 0; i < bits.Count; i++)
            for (int k = 0; k < 8; k++) square[margin + i * 8 + k] = bits[i];
        var line = new float[square.Length];
        const int half = 7;
        for (int i = 0; i < line.Length; i++)
        {
            double sum = 0; int n = 0;
            for (int k = -half; k <= half; k++)
                if (i + k >= 0 && i + k < square.Length) { sum += square[i + k]; n++; }
            double gaussian = Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
            line[i] = (float)(40 + 120 * sum / n + noise * gaussian);
        }
        return line;
    }

    private static void MlseReadsLinesThroughABlurringChannel()
    {
        var random = new Random(7);
        string[] texts = { "LUNEDI 14 AGOSTO 1995", "\"UNA BIONDA PER PAPA'\"", "loro figli non sara' facile. Risate",
            "ORE 9.30", "prove tecniche di impaginazione" };
        var mlse = new TeletextMlse(TeletextMlse.WstModel());
        for (int i = 0; i < 200 && mlse.N <= TeletextMlse.WarmPackets; i++)
            mlse.Decode(Line(Packet(1 + i % 20, texts[i % texts.Length]), random, 6), TeletextMlse.SearchFrom, TeletextMlse.SearchTo,
                TeletextMlse.SearchStep, learn: true);
        Verify("the MLSE decoder learns the channel from the first lines", mlse.N >= TeletextMlse.MinimumWarmPackets, $"{mlse.N} good packets");
        int right = 0, confident = 0;
        const int lines = 60;
        for (int i = 0; i < lines; i++)
        {
            byte[] packet = Packet(1 + i % 20, texts[i % texts.Length]);
            var read = mlse.Decode(Line(packet, random, 6), TeletextMlse.SearchFrom, TeletextMlse.SearchTo, TeletextMlse.SearchStep, learn: false);
            if (read.Good) confident++;
            if (read.Data.SequenceEqual(packet)) right++;
        }
        Verify("the MLSE decoder reads blurred, noisy lines exactly", right >= lines - 2 && confident >= right, $"{right} of {lines} exact, {confident} confident");
        var damaged = Packet(3, "ORE 9.30");
        damaged[10] ^= 0x01; damaged[20] ^= 0x01;
        Verify("a packet with two parity errors is not confident", !TeletextMlse.Confident(damaged));
    }

    /// <summary>Teletext writes a final accent as an apostrophe: sara' (sarà) and
    /// papa' (papà) are words, pata' and sata' are not (the word correction
    /// turned the first into the second on c5_2).</summary>
    private static void WordCorrectionKeepsAccentsWrittenAsApostrophes()
    {
        var language = SmartLanguage.Italian;
        Verify("a final apostrophe is read as an accent when the accented word exists",
            language.Known("sara'") && language.Known("PAPA'") && language.Known("citta'") && language.Known("perche'")
            && !language.Known("sata'") && !language.Known("pata'"),
            $"sara' {language.Known("sara'")}, PAPA' {language.Known("PAPA'")}, sata' {language.Known("sata'")}, pata' {language.Known("pata'")}");
    }
}
