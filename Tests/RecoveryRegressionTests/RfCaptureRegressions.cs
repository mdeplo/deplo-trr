using System.Buffers.Binary;
using System.Security.Cryptography;
using TeletextRecoveReese.Core;

/// <summary>VBI lines read straight from an RF capture (fork).</summary>
internal static class RfCaptureRegressions
{
    public static async Task RunAsync()
    {
        string folder = Directory.CreateTempSubdirectory("trr-rf-").FullName;
        try
        {
            FlacMatchesItsChecksum(folder);
            await LinesOfASyntheticTapeAsync(folder);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static void Verify(string name, bool condition, string detail = "")
    {
        if (!condition) throw new Exception($"FAILED: {name} ({detail})");
        Console.WriteLine($"PASS: {name}");
    }

    private static void FlacMatchesItsChecksum(string folder)
    {
        byte[] file = Convert.FromBase64String(EncodedByFlac);
        string path = Path.Combine(folder, "encoder.flac");
        File.WriteAllBytes(path, file);
        using var reader = new FlacReader(path);
        var samples = new float[reader.TotalSamples];
        bool whole = reader.Read(0, samples);
        byte[] md5 = MD5.HashData(samples.Select(value => (byte)(sbyte)value).ToArray());
        Verify("FLAC written by the reference encoder decodes to its own checksum",
            whole && samples.Length == 9000 && md5.AsSpan().SequenceEqual(file.AsSpan(26, 16)));
        using var other = new FlacReader(path);
        var window = new float[1000];
        bool late = other.Read(7900, window) && window.AsSpan().SequenceEqual(samples.AsSpan(7900, 1000));
        bool early = other.Read(3800, window) && window.AsSpan().SequenceEqual(samples.AsSpan(3800, 1000));
        Verify("FLAC windows can be read forward and backward", late && early);
        Verify("FLAC windows past the end are refused", !other.Read(8500, window));
    }

    // Fields of two recordings with different FM carriers, with noise between them. Every
    // VBI row has its own grey level, so a row read from the wrong place shows.
    private static async Task LinesOfASyntheticTapeAsync(string folder)
    {
        const double Rate = 28636363.636, Line = Rate * 64e-6;
        const int First = 9, Second = 7;
        var random = new Random(5);
        var signal = new List<sbyte>();
        double phase = 0;
        double Level(int row) => 20 + 60 * ((row * 7) % 16) / 15.0; // IRE

        void Emit(double frequency)
        {
            phase += 2 * Math.PI * frequency / Rate;
            signal.Add((sbyte)Math.Round(60 * Math.Cos(phase) + random.NextDouble() * 6 - 3));
        }

        void Recording(int fields, double carrier)
        {
            int count = (int)(fields * 312.5 * Line);
            for (int i = 0; i < count; i++)
            {
                // Half lines from the first broad pulse; odd fields start half a line later.
                double line = i / Line - 4;
                int field = (int)Math.Floor(line / 312.5);
                double inField = line - field * 312.5;
                double half = inField * 2, halfUs = (half - Math.Floor(half)) * 32;
                bool sync;
                double ire = 0;
                if (half < 5) sync = halfUs < 27.3;
                else if (half < 10 || half >= 620) sync = halfUs < 2.35;
                else
                {
                    double row = inField - (field % 2 == 0 ? 0 : 0.5);
                    double us = (row - Math.Floor(row)) * 64;
                    sync = us < 4.7;
                    if (us is > 11 and < 62) ire = Level((int)Math.Floor(row));
                }
                Emit(carrier + 7000 * (sync ? -300.0 / 7 : ire));
            }
        }

        Recording(First, 4.1e6);
        for (int i = 0; i < 40 * Line; i++) signal.Add((sbyte)random.Next(-60, 60));
        Recording(Second, 4.7e6);

        string path = Path.Combine(folder, "tape.flac");
        WriteFlac(path, signal);
        using var output = new MemoryStream();
        var result = await VhsRfVbiExtractor.ExtractAsync(path, output);
        Verify("the sample rate of an RF capture is recognised", Math.Abs(result.SampleRate - Rate) < 10, $"{result.SampleRate}");
        // The last field of each recording is cut by the lead of the first one.
        Verify("the fields of two recordings are found around the noise between them",
            result.Fields is >= First + Second - 2 and <= First + Second, $"{result.Fields}");

        byte[] lines = output.ToArray();
        const int LineBytes = VhsRfVbiExtractor.LineLength * 2;
        Verify("the lines have the layout of a VBI-only TBC", lines.Length == result.Fields * VhsRfVbiExtractor.Rows * LineBytes);
        double worst = 0;
        for (int index = 0; index < lines.Length / LineBytes; index++)
        {
            double sum = 0;
            for (int sample = 400; sample < 900; sample++)
                sum += BinaryPrimitives.ReadUInt16LittleEndian(lines.AsSpan(index * LineBytes + sample * 2));
            double ire = (sum / 500 - 256) * (100 + 300.0 / 7) / (0xD300 - 0x0100) - 300.0 / 7;
            double expected = Level(VhsRfVbiExtractor.FirstRow + index % VhsRfVbiExtractor.Rows);
            worst = Math.Max(worst, Math.Abs(ire - expected));
        }
        Verify("every VBI line is read from its row at its level", worst < 2, $"{worst:F1} IRE");

        string noisePath = Path.Combine(folder, "noise.flac");
        WriteFlac(noisePath, Enumerable.Range(0, 4_000_000).Select(_ => (sbyte)random.Next(-60, 60)).ToList());
        bool refused = false;
        try { await VhsRfVbiExtractor.ExtractAsync(noisePath, new MemoryStream()); }
        catch (InvalidDataException) { refused = true; }
        Verify("a FLAC file without PAL video is refused", refused);
    }

    /// <summary>Uncompressed (verbatim) 8-bit mono FLAC.</summary>
    private static void WriteFlac(string path, List<sbyte> samples)
    {
        const int Block = 4096;
        using var file = new BinaryWriter(File.Create(path));
        file.Write("fLaC"u8);
        var info = new byte[38];
        info[0] = 0x80; info[3] = 34;
        BinaryPrimitives.WriteUInt16BigEndian(info.AsSpan(4), Block);
        BinaryPrimitives.WriteUInt16BigEndian(info.AsSpan(6), Block);
        BinaryPrimitives.WriteUInt64BigEndian(info.AsSpan(14), (40000UL << 44) | (7UL << 36) | (uint)samples.Count);
        file.Write(info);
        for (int frame = 0; frame * Block < samples.Count; frame++)
        {
            int count = Math.Min(Block, samples.Count - frame * Block);
            var bytes = new List<byte> { 0xFF, 0xF8, 0x70, 0x02 };
            if (frame < 0x80) bytes.Add((byte)frame);
            else if (frame < 0x800) { bytes.Add((byte)(0xC0 | frame >> 6)); bytes.Add((byte)(0x80 | frame & 63)); }
            else { bytes.Add((byte)(0xE0 | frame >> 12)); bytes.Add((byte)(0x80 | frame >> 6 & 63)); bytes.Add((byte)(0x80 | frame & 63)); }
            bytes.Add((byte)((count - 1) >> 8)); bytes.Add((byte)(count - 1));
            int crc = 0;
            foreach (byte value in bytes) crc = Crc(crc, value, 8, 0x07);
            bytes.Add((byte)crc);
            bytes.Add(0x02); // verbatim
            for (int i = 0; i < count; i++) bytes.Add((byte)samples[frame * Block + i]);
            crc = 0;
            foreach (byte value in bytes) crc = Crc(crc, value, 16, 0x8005);
            bytes.Add((byte)(crc >> 8)); bytes.Add((byte)crc);
            file.Write(bytes.ToArray());
        }
    }

    private static int Crc(int crc, byte value, int width, int polynomial)
    {
        crc ^= value << (width - 8);
        for (int bit = 0; bit < 8; bit++)
            crc = (crc & 1 << (width - 1)) != 0 ? (crc << 1) ^ polynomial : crc << 1;
        return crc & ((1 << width) - 1);
    }

    // 9,000 samples of a noisy tone, flac -8, blocks of 4,096.
    private const string EncodedByFlac =
        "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" +
        "jNkZmjMpGjXGchCJDED18Q==";
}
