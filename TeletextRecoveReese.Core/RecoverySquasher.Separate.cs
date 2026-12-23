namespace TeletextRecoveReese.Core;

// deplo-trr fork: a squash for every broadcaster of the recording.
public static partial class RecoverySquasher
{
    /// <summary>What belongs to the tape and not to one service: learnt once, on
    /// everything chosen, because a short piece has too few receptions.</summary>
    private sealed class SharedTape
    {
        public required SmartConfusionModel Model { get; init; }
        public SmartHeaderModel? Headers { get; init; }
        public Dictionary<PageStore, List<SmartPageGroup>> Groups { get; } = new();
    }

    /// <summary>
    /// Recover every service from its own packets only, so pages with the same
    /// number on two channels never meet. Each service is a list of packet ranges
    /// (first, end); packets outside every range are left out.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<byte[]>> BuildSeparately(
        IReadOnlyList<byte[]> broadcastPackets,
        IReadOnlyList<IReadOnlyList<(int First, int End)>> services,
        RecoverySquashOptions? options = null,
        Action<string, int, int>? reportProgress = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new RecoverySquashOptions();
        var parts = new List<(IReadOnlyList<byte[]> Packets, PageStore Store)>();
        var padding = new byte[42];
        foreach (var ranges in services)
        {
            // Packets keep their index, which the header clock and the soft
            // candidates count from; the others become padding.
            var own = new byte[broadcastPackets.Count][];
            Array.Fill(own, padding);
            var cuts = new HashSet<int>();
            foreach (var (first, end) in ranges)
            {
                for (int index = first; index < end; index++) own[index] = broadcastPackets[index];
                // Pieces that touch are one recording only if nothing was cut between them.
                if (first > 0 && !ranges.Any(other => other.End == first)) cuts.Add(first);
            }
            parts.Add((own, ReadVersions(own, cuts, reportProgress, cancellationToken)));
        }

        SharedTape? tape = null;
        if (options.UseLearnedConfusions || options.RebuildHeaders || options.GroupByContent || options.CorrectWords)
        {
            reportProgress?.Invoke("Learning tape errors", 0, 1);
            var model = new SmartConfusionModel();
            var groups = new Dictionary<PageStore, List<SmartPageGroup>>();
            foreach (var (_, store) in parts)
            {
                var addresses = store.GetKnownAddresses().ToList();
                if (options.GroupByContent) groups[store] = SmartContentGroups.Build(store, addresses, cancellationToken);
                LearnErrors(model, store, addresses, groups.GetValueOrDefault(store), cancellationToken);
            }
            SmartHeaderModel? headers = null;
            if (options.RebuildHeaders)
            {
                headers = SmartHeaderModel.Build(broadcastPackets, cancellationToken);
                headers.CorrectTemplates(model);
                options.Report?.Segments.AddRange(headers.Segments());
            }
            tape = new SharedTape { Model = model, Headers = headers };
            foreach (var (store, grouped) in groups) tape.Groups[store] = grouped;
        }
        var squashes = new List<IReadOnlyList<byte[]>>();
        foreach (var (own, store) in parts)
        {
            if (parts.Count > 1) options.Report?.Messages.Add($"Service {squashes.Count + 1}:");
            squashes.Add(Recover(own, store, options, tape, reportProgress, cancellationToken));
        }
        return squashes;
    }

    /// <summary>One stream from the squashes of several services: a subpage whose
    /// address an earlier service already uses gets the next free subcode.</summary>
    public static IReadOnlyList<byte[]> Combine(IReadOnlyList<IReadOnlyList<byte[]>> squashes)
    {
        var output = new List<byte[]>(squashes.Sum(squash => squash.Count));
        var used = new HashSet<(int Magazine, int Page, int Subpage)>();
        // Free subcodes must avoid those a later page of the same service brings.
        var addresses = squashes.Select(squash => squash.Select(HeaderAddress).OfType<(int, int, int)>().ToHashSet()).ToList();
        for (int k = 0; k < squashes.Count; k++)
        {
            foreach (byte[] packet in squashes[k])
            {
                if (HeaderAddress(packet) is not { } address)
                {
                    output.Add(packet);
                    continue;
                }
                if (used.Add(address)) { output.Add(packet); continue; }
                var (magazine, page, _) = address;
                // Two decimal digits first: what a viewer expects of a rotation.
                int free = Enumerable.Range(1, 0x3F7F)
                    .Where(value => (value & ~0x3F7F) == 0)
                    .OrderBy(value => value <= 0x79 && (value & 15) <= 9 ? 0 : 1)
                    .First(value => !used.Contains((magazine, page, value)) && !addresses[k].Contains((magazine, page, value)));
                used.Add((magazine, page, free));
                var copy = (byte[])packet.Clone();
                RewriteSubpage(copy, free);
                output.Add(copy);
            }
        }
        return output;
    }

    private static (int Magazine, int Page, int Subpage)? HeaderAddress(byte[] packet)
    {
        if (packet.Length != 42) return null;
        var values = Enumerable.Range(0, 8).Select(i => Hamming.Decode84(packet[i])).ToArray();
        if (values.Any(value => value.UncorrectableError)) return null;
        int address = values[0].Value | values[1].Value << 4;
        if (address >> 3 != 0) return null;
        return (address & 7, values[2].Value | values[3].Value << 4,
            values[4].Value | (values[5].Value & 7) << 4 | values[6].Value << 8 | (values[7].Value & 3) << 12);
    }
}
