using System.Buffers.Binary;

namespace TeletextRecoveReese.Core;

/// <summary>Outcome of one training pass.</summary>
public sealed record TapePatternTrainingPass(
    int Pass,
    long LabelledRows,
    long Windows,
    int PatternsUpdated,
    double AgreementBefore);

/// <summary>
/// Trains deconvolution patterns on the tape itself (deplo-trr fork).
///
/// The bundled pattern tables were trained by vhs-teletext on other tapes and
/// recorders; on a given tape some characters are then misread the same way in
/// every reception (on one capture 'g' as 'o', 'O' as '_'), and no squash can
/// repair an error that every copy shares. Here the recovered text of the
/// capture (a squashed stream) is the label: every reception of a row that
/// resembles its recovered row contributes its signal, character by character,
/// to the pattern of the right character closest to it (that is, the right
/// context of neighbouring bits), and every pattern moves towards the mean of
/// what it collected. On the r4 capture, single receptions decoded right went
/// from 87.3% to 97.7% of characters on a half of the capture not used for
/// training, with labels from a dictionary-corrected squash.
///
/// Only the table for displayable characters (parity) is trained; patterns of
/// characters that do not occur keep their bundled shape.
/// </summary>
public sealed class TapePatternTrainer : IVbiPacketBitsObserver
{
    public const string Extension = ".patterns";
    private const double MinimumSimilarity = 0.8;
    private const double Blend = 5;
    private const int RowOffset = 32; // first bit of the window of packet byte 2

    private readonly byte[] _header;
    private readonly int _width, _count, _start, _end;
    private readonly byte[] _patterns;
    private readonly byte[] _values;
    private readonly Dictionary<byte, int[]> _byValue;
    private readonly Dictionary<(int Magazine, int Page, int Row), List<byte[]>> _labels;
    private readonly double[] _sums;
    private readonly int[] _counts;
    private readonly int[] _pageOfMagazine = Enumerable.Repeat(-1, 9).ToArray();
    private readonly List<(byte[] Label, byte[] Read, float[] Bits)> _pending = new(BatchRows);
    private const int BatchRows = 2048;
    private long _labelledRows, _windows, _agreeing, _compared;

    /// <summary>The trained table that goes with a capture: same name, .patterns.</summary>
    public static string PathFor(string capturePath) => Path.ChangeExtension(capturePath, Extension);

    /// <param name="table">The pattern table to start from (a parity table file).</param>
    /// <param name="labelPackets">The recovered stream used as truth.</param>
    public TapePatternTrainer(byte[] table, IEnumerable<byte[]> labelPackets)
    {
        _header = table[..14];
        _width = checked((int)BinaryPrimitives.ReadUInt32BigEndian(table));
        int outputWidth = checked((int)BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(4)));
        _count = checked((int)BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(8)));
        _start = table[12];
        _end = table[13];
        if (outputWidth != 1 || table.Length < 14 + _count * (_width + 1))
            throw new InvalidDataException("Unsupported or truncated VBI pattern table.");
        _patterns = table.AsSpan(14, _count * _width).ToArray();
        _values = table.AsSpan(14 + _count * _width, _count).ToArray();
        _byValue = Enumerable.Range(0, _count)
            .GroupBy(index => _values[index])
            .ToDictionary(group => group.Key, group => group.ToArray());
        _sums = new double[_count * _width];
        _counts = new int[_count];
        _labels = LoadLabels(labelPackets);
    }

    /// <summary>Recovered rows 1-24 by page, with every '@' that cannot be an
    /// Italian word-final 'é' turned back into a space (see CleanAtTokens).</summary>
    private static Dictionary<(int, int, int), List<byte[]>> LoadLabels(IEnumerable<byte[]> packets)
    {
        var store = new PageStore();
        var assembler = new PageAssembler(store, decodeEnhancements: false, decodeGrid: false);
        foreach (byte[] packet in packets)
            if (packet.Length == 42 && !TeletextPacket.IsPadding(packet))
                assembler.Feed(packet);
        assembler.FinalizeAll();
        var labels = new Dictionary<(int, int, int), List<byte[]>>();
        foreach (var instance in store.AllInstances)
            for (int row = 1; row <= 24; row++)
            {
                if (instance.Page.RawRows[row] is not { Length: 42 } raw) continue;
                byte[] text = raw[2..42];
                CleanAtTokens(text);
                var key = (instance.Magazine, instance.PageNumber, row);
                if (!labels.TryGetValue(key, out var list)) labels[key] = list = new List<byte[]>();
                list.Add(text);
            }
        return labels;
    }

    /// <summary>'@' (0x40) is 'é' in the Italian set and occurs in text only at
    /// the end of a lowercase word (perché, né, sé). Anywhere else in recovered
    /// text it is a space misread, the most common tape error, which a squash may
    /// keep where every reception shares it; training on it made the patterns read
    /// even more spaces as '@' (r4_2: spaces right fell from 95.0% to 88.5%; with
    /// this cleaning they rose to 99.4%).</summary>
    public static void CleanAtTokens(byte[] row)
    {
        for (int i = 0; i < row.Length; i++)
        {
            if ((row[i] & 0x7F) != 0x40) continue;
            bool afterLower = i > 0 && char.IsLower((char)(row[i - 1] & 0x7F));
            bool beforeNonLetter = i == row.Length - 1 || !char.IsLetter((char)(row[i + 1] & 0x7F));
            if (!(afterLower && beforeNonLetter)) row[i] = 0x20;
        }
    }

    public void OnPacket(long lineIndex, byte[] packet) { }

    public void OnPacketBits(long lineIndex, byte[] packet, float[] bits)
    {
        var low = Hamming.Decode84(packet[0]);
        var high = Hamming.Decode84(packet[1]);
        if (low.UncorrectableError || high.UncorrectableError) return;
        int address = low.Value | (high.Value << 4);
        int magazine = (address & 7) == 0 ? 8 : address & 7;
        int row = address >> 3;
        if (row == 0)
        {
            var units = Hamming.Decode84(packet[2]);
            var tens = Hamming.Decode84(packet[3]);
            _pageOfMagazine[magazine] = units.UncorrectableError || tens.UncorrectableError
                ? -1
                : units.Value | (tens.Value << 4);
            return;
        }
        if (row > 24 || _pageOfMagazine[magazine] < 0) return;
        if (!_labels.TryGetValue((magazine, _pageOfMagazine[magazine], row), out var candidates)) return;

        // Similarity only where either row has a character: two different rows
        // that are mostly blank must not match (on a capture with many sparse
        // pages, letters were taught the shape of spaces that way).
        byte[]? label = null;
        double bestSimilarity = -1;
        foreach (byte[] candidate in candidates)
        {
            int equal = 0, used = 0;
            for (int i = 0; i < 40; i++)
            {
                int truth = candidate[i] & 0x7F, read = packet[2 + i] & 0x7F;
                if (truth == 0x20 && read == 0x20) continue;
                used++;
                if (truth == read) equal++;
            }
            double similarity = used == 0 ? 0 : (double)equal / used;
            if (similarity > bestSimilarity) { bestSimilarity = similarity; label = candidate; }
        }
        if (label is null || bestSimilarity < MinimumSimilarity) return;

        _labelledRows++;
        for (int i = 0; i < 40; i++)
        {
            int truth = label[i] & 0x7F, read = packet[2 + i] & 0x7F;
            if (truth == 0x20 && read == 0x20) continue;
            _compared++;
            if (truth == read) _agreeing++;
        }
        // The caller may reuse its buffer: keep a copy until the batch is processed.
        _pending.Add((label, packet[2..42], (float[])bits.Clone()));
        if (_pending.Count >= BatchRows) Flush();
    }

    /// <summary>Assign the pending rows' windows to patterns, in parallel.</summary>
    private void Flush()
    {
        if (_pending.Count == 0) return;
        var rows = _pending.ToArray();
        _pending.Clear();
        object gate = new();
        Parallel.ForEach(
            System.Collections.Concurrent.Partitioner.Create(0, rows.Length, 64),
            () => (Sums: new Dictionary<int, double[]>(), Counts: new Dictionary<int, int>(), Windows: 0L),
            (range, _, local) =>
            {
                for (int r = range.Item1; r < range.Item2; r++)
                {
                    var (label, read, bits) = rows[r];
                    for (int i = 0; i < 40; i++)
                    {
                        // A character read as a space is more likely a dropout than
                        // a systematic error: it must not teach a letter's pattern.
                        if ((label[i] & 0x7F) != 0x20 && (read[i] & 0x7F) == 0x20) continue;
                        int start = RowOffset + i * 8;
                        if (start + _width > bits.Length || !_byValue.TryGetValue(label[i], out int[]? patterns)) continue;
                        int best = -1;
                        double bestScore = double.MaxValue;
                        foreach (int pattern in patterns)
                        {
                            double score = 0;
                            for (int k = _start; k < _end; k++)
                            {
                                double d = bits[start + k] - _patterns[pattern * _width + k];
                                score += d * d;
                            }
                            if (score < bestScore) { bestScore = score; best = pattern; }
                        }
                        if (!local.Sums.TryGetValue(best, out double[]? sum))
                            local.Sums[best] = sum = new double[_width];
                        for (int k = 0; k < _width; k++) sum[k] += bits[start + k];
                        local.Counts[best] = local.Counts.GetValueOrDefault(best) + 1;
                        local.Windows++;
                    }
                }
                return local;
            },
            local =>
            {
                lock (gate)
                {
                    foreach (var (pattern, sum) in local.Sums)
                        for (int k = 0; k < _width; k++) _sums[pattern * _width + k] += sum[k];
                    foreach (var (pattern, count) in local.Counts) _counts[pattern] += count;
                    _windows += local.Windows;
                }
            });
    }

    /// <summary>The new table: every pattern that collected windows moves to the
    /// blend of its old shape and their mean; the others are unchanged.</summary>
    public (byte[] Table, TapePatternTrainingPass Pass) Build(int pass)
    {
        Flush();
        var patterns = (byte[])_patterns.Clone();
        int updated = 0;
        for (int p = 0; p < _count; p++)
        {
            if (_counts[p] == 0) continue;
            updated++;
            for (int k = 0; k < _width; k++)
            {
                double value = (_sums[p * _width + k] + Blend * _patterns[p * _width + k]) / (_counts[p] + Blend);
                patterns[p * _width + k] = (byte)Math.Clamp(Math.Round(value), 0, 255);
            }
        }
        var table = new byte[14 + patterns.Length + _values.Length];
        _header.CopyTo(table, 0);
        patterns.CopyTo(table, 14);
        _values.CopyTo(table, 14 + patterns.Length);
        return (table, new TapePatternTrainingPass(pass, _labelledRows, _windows, updated,
            _compared == 0 ? 0 : (double)_agreeing / _compared));
    }

    /// <summary>Settings of a training pass: the current table, and always the MLSE
    /// decoders beside the patterns, whatever the user chose for the deconvolution. Rows are recovered and
    /// recognised better with it: on the whole of c5_2, patterns trained without it left
    /// "1:95" for "1995" 76 times in the squash, with it none.</summary>
    public static VbiCaptureOptions PassOptions(VbiCaptureOptions options, byte[] table) =>
        options with { ParityTable = table, Mlse = true, DecodingMethod = VbiDecodingMethod.PatternMatching };

    /// <summary>Train in <paramref name="passes"/> passes, each a full
    /// deconvolution of the capture with the table of the previous pass.
    /// <paramref name="openInput"/> opens the VBI capture again for every pass.
    /// Returns the trained table and the passes; the last entry has the
    /// agreement of the final table with the labels.</summary>
    public static async Task<(byte[] Table, IReadOnlyList<TapePatternTrainingPass> Passes)> TrainAsync(
        Func<Stream> openInput,
        VbiCaptureOptions options,
        IReadOnlyList<byte[]> labelPackets,
        int passes,
        Action<int, VbiDeconvolutionProgress>? progress,
        CancellationToken cancellationToken,
        TapeTrainingOutput? lastPass = null)
    {
        byte[] table = options.ParityTable ?? ReadAll(VbiPatternResources.OpenParity(options.TapeFormat));
        var results = new List<TapePatternTrainingPass>();
        for (int pass = 1; pass <= passes + 1; pass++)
        {
            var trainer = new TapePatternTrainer(table, labelPackets);
            int current = pass;
            var reporter = progress is null ? null : new Progress<VbiDeconvolutionProgress>(value => progress(current, value));
            await DeconvolvePassAsync(openInput, PassOptions(options, table), reporter, trainer,
                pass > passes ? lastPass : null, cancellationToken).ConfigureAwait(false);
            var (trained, result) = trainer.Build(pass);
            results.Add(result);
            // The extra last pass only measures the final table.
            if (pass <= passes) table = trained;
        }
        return (table, results);
    }

    /// <summary>
    /// Train without an external recovered text: every pass deconvolves the
    /// capture with the current patterns, squashes it with
    /// <paramref name="squashOptions"/> (smart vote and word correction) and trains
    /// the bundled patterns on the result. As the patterns improve the recovered
    /// text improves, and so do the next patterns. On r4, starting from the
    /// bundled VHS patterns, single receptions decoded right on a held-out half
    /// went from 87.3% to 97.1% after one pass and 97.3% after three, close to
    /// training on a dictionary-corrected squash of deplo-text (97.7%).
    /// A last deconvolution measures the final patterns.
    /// </summary>
    public static async Task<(byte[] Table, IReadOnlyList<TapePatternTrainingPass> Passes)> TrainOnOwnRecoveryAsync(
        Func<Stream> openInput,
        VbiCaptureOptions options,
        RecoverySquashOptions squashOptions,
        int passes,
        Action<int, VbiDeconvolutionProgress>? progress,
        CancellationToken cancellationToken,
        TapeTrainingOutput? lastPass = null)
    {
        // The trained table replaces the bundled one, so only the first recovered
        // text depends on the starting patterns: for every VHS variant start from
        // the vhs-teletext ones. On r4, starting from the RF tap patterns the
        // first recovery was too poor and training reached 83.9% instead of 96.9%.
        VbiTapeFormat start = options.TapeFormat is VbiTapeFormat.VhsRf or VbiTapeFormat.VhsComposite
            ? VbiTapeFormat.Vhs
            : options.TapeFormat;
        byte[] bundled = options.ParityTable ?? ReadAll(VbiPatternResources.OpenParity(start));
        byte[] table = bundled;
        // Every page must be recovered, not only those of the main service: on a
        // recording with two channels the service-header filter dropped the other
        // channel's pages, and only 5,631 of 49,961 rows could teach (c5_2).
        var labelOptions = new RecoverySquashOptions
        {
            MinimumBodyRows = squashOptions.MinimumBodyRows,
            MaximumSubpage = squashOptions.MaximumSubpage,
            StandardDecimalPagesOnly = squashOptions.StandardDecimalPagesOnly,
            MinimumReceptions = squashOptions.MinimumReceptions,
            RequireServiceHeader = false,
            KeepInfrequentlyReceivedRows = squashOptions.KeepInfrequentlyReceivedRows,
            SeparateContentVariants = squashOptions.SeparateContentVariants,
            UseLearnedConfusions = squashOptions.UseLearnedConfusions,
            GroupByContent = squashOptions.GroupByContent,
            CorrectWords = squashOptions.CorrectWords,
            Level15 = squashOptions.Level15,
        };
        var results = new List<TapePatternTrainingPass>();
        for (int pass = 1; pass <= passes + 1; pass++)
        {
            var recorder = new Recorder();
            int current = pass;
            var reporter = progress is null ? null : new Progress<VbiDeconvolutionProgress>(value => progress(current, value));
            await DeconvolvePassAsync(openInput, PassOptions(options, table), reporter, recorder,
                pass > passes ? lastPass : null, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var labels = await Task.Run(() => RecoverySquasher.Build(
                recorder.Packets, labelOptions, cancellationToken: cancellationToken), cancellationToken).ConfigureAwait(false);
            var trainer = new TapePatternTrainer(bundled, labels);
            var floats = new float[368];
            for (int index = 0; index < recorder.Packets.Count; index++)
            {
                byte[]? bits = recorder.Bits[index];
                if (bits is null)
                {
                    trainer.OnPacketBits(index, recorder.Packets[index], Array.Empty<float>());
                    continue;
                }
                if (floats.Length != bits.Length) floats = new float[bits.Length];
                for (int k = 0; k < bits.Length; k++) floats[k] = bits[k];
                trainer.OnPacketBits(index, recorder.Packets[index], floats);
            }
            var (trained, result) = trainer.Build(pass);
            results.Add(result);
            if (pass <= passes) table = trained;
        }
        return (table, results);
    }

    private static async Task DeconvolvePassAsync(
        Func<Stream> openInput,
        VbiCaptureOptions options,
        IProgress<VbiDeconvolutionProgress>? progress,
        IVbiPacketObserver observer,
        TapeTrainingOutput? keep,
        CancellationToken cancellationToken)
    {
        await using Stream input = openInput();
        var result = await VbiDeconvolutionEngine.DeconvolveAsync(
            input, keep?.Packets ?? Stream.Null, options, progress, null, cancellationToken,
            packetObserver: observer, softOutput: keep?.Soft).ConfigureAwait(false);
        if (keep is null) return;
        keep.Options = options;
        keep.Result = result;
    }

    /// <summary>Keeps every packet, and the bits of display rows as bytes.</summary>
    private sealed class Recorder : IVbiPacketBitsObserver
    {
        public readonly List<byte[]> Packets = new();
        public readonly List<byte[]?> Bits = new();

        public void OnPacket(long lineIndex, byte[] packet) { }

        public void OnPacketBits(long lineIndex, byte[] packet, float[] bits)
        {
            Packets.Add((byte[])packet.Clone());
            var low = Hamming.Decode84(packet[0]);
            var high = Hamming.Decode84(packet[1]);
            int row = low.UncorrectableError || high.UncorrectableError ? -1 : (low.Value | (high.Value << 4)) >> 3;
            if (row is >= 1 and <= 24)
            {
                var stored = new byte[bits.Length];
                for (int k = 0; k < bits.Length; k++) stored[k] = (byte)Math.Clamp(MathF.Round(bits[k]), 0, 255);
                Bits.Add(stored);
            }
            else
            {
                Bits.Add(null);
            }
        }
    }

    private static byte[] ReadAll(Stream stream)
    {
        using (stream)
        using (var buffer = new MemoryStream())
        {
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }
    }
}
