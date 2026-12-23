using System.Numerics;

namespace TeletextRecoveReese.Core;

public sealed class RecoverySquashOptions
{
    public int MinimumBodyRows { get; init; } = 3;
    public int? MaximumSubpage { get; init; } = 99;
    public bool StandardDecimalPagesOnly { get; init; } = true;
    public int MinimumReceptions { get; init; } = 1;
    public bool RequireServiceHeader { get; init; } = true;
    public int MinimumHeaderSimilarityPercent { get; init; } = 60;
    public bool KeepInfrequentlyReceivedRows { get; init; }
    public bool SeparateContentVariants { get; init; }

    /// <summary>Decide uncertain characters with the confusions learned from the
    /// capture itself (see <see cref="SmartConfusionModel"/>).</summary>
    public bool UseLearnedConfusions { get; init; }
    /// <summary>Rebuild page headers: service name and date voted per recording
    /// segment, clock of the last complete reception (see <see cref="SmartHeaderModel"/>).</summary>
    public bool RebuildHeaders { get; init; }
    /// <summary>Recover the parts of a page that change between receptions from one
    /// version only (see <see cref="SmartRowVersions"/>).</summary>
    public bool SeparateChangingParts { get; init; }
    /// <summary>Group receptions by content instead of subcode and give every
    /// recovered subpage a unique subcode (see <see cref="SmartContentGroups"/>).
    /// Replaces <see cref="SeparateContentVariants"/> when enabled.</summary>
    public bool GroupByContent { get; init; }
    /// <summary>Teletext Level 1.5 service: recovered rows never contain double
    /// width or double size attributes (see <see cref="TeletextLevel15"/>).</summary>
    public bool Level15 { get; init; }
    /// <summary>Soft deconvolution candidates aligned with the broadcast packets
    /// (see <see cref="TeletextSoftCandidates"/>). Used with
    /// <see cref="UseLearnedConfusions"/> on subpages received at most twice.</summary>
    public TeletextSoftCandidates? SoftCandidates { get; init; }
    /// <summary>Soft record of the first packet passed to the squash, when it
    /// receives a range of the broadcast.</summary>
    public int SoftCandidatesOffset { get; set; }
    /// <summary>Correct the words of recovered rows with an Italian dictionary and
    /// the learned confusions (see <see cref="SmartWordCorrector"/>).</summary>
    public bool CorrectWords { get; init; }
    /// <summary>Receives the recording segments and messages of the smart options.</summary>
    public RecoverySquashReport? Report { get; init; }
}

/// <summary>
/// Builds recovery pages from every occurrence in a broadcast, optionally
/// separating contents at the same address into virtual subpages.
/// A complete, internally coherent row is selected first; individual payload bytes
/// are replaced only when at least two receptions independently agree on a better
/// odd-parity value. Singleton pages are retained; body rows must be present in
/// most receptions unless KeepInfrequentlyReceivedRows is enabled.
/// </summary>
public static partial class RecoverySquasher
{
    public static IReadOnlyList<byte[]> Build(
        IReadOnlyList<byte[]> broadcastPackets,
        RecoverySquashOptions? options = null,
        Action<string, int, int>? reportProgress = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new RecoverySquashOptions();
        PageStore store = ReadVersions(broadcastPackets, null, reportProgress, cancellationToken);
        return Recover(broadcastPackets, store, options, null, reportProgress, cancellationToken);
    }

    /// <summary>Every reception of every page. At the packets in
    /// <paramref name="cuts"/> the recording jumps: pages in progress end there.</summary>
    private static PageStore ReadVersions(
        IReadOnlyList<byte[]> broadcastPackets,
        IReadOnlySet<int>? cuts,
        Action<string, int, int>? reportProgress,
        CancellationToken cancellationToken)
    {
        var store = new PageStore();
        // Recovery votes on raw packets only; decoding a display grid for every
        // reception of a long capture would need ~64 KB each (16 GB for 270k).
        var assembler = new PageAssembler(store, decodeEnhancements: true,
            combineRepeatedHeaderPreambles: true, decodeGrid: false);
        for (int index = 0; index < broadcastPackets.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] packet = broadcastPackets[index];
            if (cuts?.Contains(index) == true) assembler.FinalizeAll();
            if (!TeletextPacket.IsPadding(packet))
                assembler.Feed(packet, index);
            if ((index & 0x3FF) == 0 || index == broadcastPackets.Count - 1)
                reportProgress?.Invoke("Reading captured versions", index + 1, broadcastPackets.Count);
        }
        cancellationToken.ThrowIfCancellationRequested();
        reportProgress?.Invoke("Finalizing captured pages", 0, 1);
        assembler.FinalizeAll();
        cancellationToken.ThrowIfCancellationRequested();
        reportProgress?.Invoke("Finalizing captured pages", 1, 1);
        return store;
    }

    private static IReadOnlyList<byte[]> Recover(
        IReadOnlyList<byte[]> broadcastPackets,
        PageStore store,
        RecoverySquashOptions options,
        SharedTape? tape,
        Action<string, int, int>? reportProgress,
        CancellationToken cancellationToken)
    {
        var knownAddresses = store.GetKnownAddresses().ToList();
        var headerProfile = BuildServiceHeaderProfiles(
            store,
            knownAddresses,
            options,
            reportProgress,
            cancellationToken);
        var smart = PrepareSmart(broadcastPackets, store, knownAddresses, options, tape, reportProgress, cancellationToken);
        if (smart.Groups is not null)
            return BuildFromContentGroups(broadcastPackets, store, smart, options, headerProfile, reportProgress, cancellationToken);

        var addresses = new List<(int magazine, int page, int subpage)>(knownAddresses.Count);
        for (int index = 0; index < knownAddresses.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var address = knownAddresses[index];
            if (AddressPassesFilters(store, address, options, headerProfile, cancellationToken))
                addresses.Add(address);
            if ((index & 0x3F) == 0 || index == knownAddresses.Count - 1)
                reportProgress?.Invoke("Filtering pages", index + 1, knownAddresses.Count);
        }
        var output = new List<byte[]>(addresses.Count * 20);
        // Reserve even filtered source addresses: virtual subcodes must never
        // collide with a real subpage present in the capture.
        var reservedSubpages = knownAddresses.GroupBy(a => (a.magazine, a.page))
            .ToDictionary(group => group.Key, group => group.Select(a => a.subpage).ToHashSet());
        for (int addressIndex = 0; addressIndex < addresses.Count; addressIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var address = addresses[addressIndex];
            var sourceVersions = store.GetInstances(address.magazine, address.page, address.subpage);
            var variantGroups = options.SeparateContentVariants
                ? RecoveryContentGroups.Split(sourceVersions, cancellationToken)
                : new List<List<PageInstance>> { sourceVersions.ToList() };

            for (int variantIndex = 0; variantIndex < variantGroups.Count; variantIndex++)
            {
                var versions = variantGroups[variantIndex];
                int outputSubpage = address.subpage;
                if (variantIndex > 0)
                {
                    var reserved = reservedSubpages[(address.magazine, address.page)];
                    outputSubpage = Enumerable.Range(1, 0x3F7F)
                        .FirstOrDefault(value => (value & ~0x3F7F) == 0 && !reserved.Contains(value));
                    if (outputSubpage == 0)
                        throw new InvalidOperationException($"No free virtual subcodes remain for page {address.magazine}{address.page:X2}.");
                    reserved.Add(outputSubpage);
                }

                EmitVersions(output, versions, address.magazine, address.subpage, outputSubpage,
                    options, smart, cancellationToken);
            }

            if ((addressIndex & 0x0F) == 0 || addressIndex == addresses.Count - 1)
                reportProgress?.Invoke("Recovering pages", addressIndex + 1, addresses.Count);
        }
        if (smart.Headers is { } rebuiltHeaders)
            options.Report?.Messages.Add(
                $"Headers: {rebuiltHeaders.HeadersRebuiltWithClock} rebuilt with clock, "
                + $"{rebuiltHeaders.HeadersRebuilt - rebuiltHeaders.HeadersRebuiltWithClock} without, {rebuiltHeaders.HeadersLeftVoted} left voted.");
        CorrectWords(smart, options, reportProgress, cancellationToken);

        if (output.Count > 0)
        {
            byte[]? broadcastServicePacket = SelectBroadcastServicePacket(
                broadcastPackets,
                cancellationToken);
            if (broadcastServicePacket is not null)
                output.Add(broadcastServicePacket);
        }

        return output;
    }

    /// <summary>Rows, enhancements, Fastext and character set packets of one
    /// recovered subpage.</summary>
    private static void EmitVersions(
        List<byte[]> output,
        IReadOnlyList<PageInstance> versions,
        int magazine,
        int sourceSubpage,
        int outputSubpage,
        RecoverySquashOptions options,
        SmartState smart,
        CancellationToken cancellationToken)
    {
        int page = versions.Count > 0 ? versions[0].PageNumber : 0;
        int subpageId = smart.NextSubpage++;
        var changing = options.SeparateChangingParts ? SmartRowVersions.Find(versions) : null;
        for (int row = 0; row < 26; row++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var received = versions
                .Where(instance => instance.Page.RawRows[row] is { Length: 42 })
                .ToList();
            var candidates = received.Select(instance => instance.Page.RawRows[row]!).ToList();
            // Like vhs-teletext, vote on row presence before its contents.
            // Missing rows win ties, so an isolated stray packet cannot fill
            // a normally empty line. Explicitly transmitted blank rows still
            // participate in the byte consensus normally.
            if (row > 0 && !options.KeepInfrequentlyReceivedRows
                && candidates.Count <= versions.Count / 2)
                continue;
            if (candidates.Count > 0)
            {
                byte[] Consensus(IReadOnlyList<byte[]> copies) => smart.Confusions is not null
                    ? BuildSmartConsensusRow(copies, row, smart.Confusions, cancellationToken)
                    : BuildConsensusRow(copies, row, cancellationToken);
                byte[] recovered = Consensus(candidates);
                if (changing?[row] is { } choice)
                {
                    // Where the versions differ, only the copies of the chosen one count.
                    received = versions.Where((instance, index) => choice.Versions.Contains(index)).ToList();
                    candidates = received.Select(instance => instance.Page.RawRows[row]!).ToList();
                    byte[] version = Consensus(candidates);
                    for (int column = 0; column < 40; column++)
                        if (choice.Changing[column]) recovered[2 + column] = version[2 + column];
                    smart.ChangingRows++;
                }
                if (smart.Confusions is not null && options.SoftCandidates is { } soft && row is >= 1 and <= 24)
                    ApplySoftCandidates(recovered, candidates,
                        received.Select(instance => instance.Page.RawRowPacketIndices[row]).ToList(),
                        smart.Confusions, soft, options.SoftCandidatesOffset, versions.Count);
                if (row == 0 && outputSubpage != sourceSubpage)
                    RewriteSubpage(recovered, outputSubpage);
                if (row == 0 && smart.Headers is not null)
                    smart.Headers.Rewrite(recovered, versions, magazine, page);
                if (options.Level15 && row <= 24)
                    ApplyLevel15(recovered, candidates, row, smart.Confusions);
                if (smart.WordRows is not null && row == 0)
                    foreach (var (column, before, after) in SmartHeaderDate.Correct(recovered, smart.Model))
                        options.Report?.WordChanges.Add(new SmartWordChange(subpageId, 0, column, before, after, "date"));
                if (smart.WordRows is not null && row is >= 1 and <= 24)
                    smart.WordRows.Add(SmartWordRow.FromReceptions(recovered, candidates, subpageId, row));
                output.Add(recovered);
            }
        }

        foreach (var designationGroup in versions
                     .SelectMany(instance => instance.Page.EnhancementPackets)
                     .GroupBy(packet => packet.DesignationCode)
                     .OrderBy(group => group.Key))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var selected = designationGroup
                .GroupBy(packet => Convert.ToHexString(packet.RawPacket))
                .OrderByDescending(group => group.Count())
                .ThenBy(group => EnhancementErrorCount(group.First()))
                .First()
                .First();
            output.Add((byte[])selected.RawPacket.Clone());
        }

        var fastextCandidates = versions
            .Select(instance => instance.Page.FastextPacket)
            .Where(packet => packet is { Length: 42 })
            .Select(packet => packet!)
            .ToList();
        if (fastextCandidates.Count > 0)
            output.Add(BuildFastextConsensus(fastextCandidates, magazine, cancellationToken));

        foreach (var group in versions.SelectMany(instance => instance.Page.EffectiveCharacterSetPackets)
                     .GroupBy(packet => packet.DesignationCode).OrderBy(group => group.Key))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var selected = group.GroupBy(packet => Convert.ToHexString(packet.RawPacket))
                .OrderByDescending(copies => copies.Count()).First().First();
            output.Add((byte[])selected.RawPacket.Clone());
        }
    }

    private static void RewriteSubpage(byte[] header, int subpage)
    {
        // S1-S4 share their bytes with C4-C6. Keep those control bits intact.
        int low = Hamming.Decode84(header[4]).Value | (Hamming.Decode84(header[5]).Value << 4);
        int high = Hamming.Decode84(header[6]).Value | (Hamming.Decode84(header[7]).Value << 4);
        low = (low & 0x80) | (subpage & 0x7F);
        high = (high & 0xC0) | ((subpage >> 8) & 0x3F);
        header[4] = Hamming.Encode84(low & 15);
        header[5] = Hamming.Encode84(low >> 4);
        header[6] = Hamming.Encode84(high & 15);
        header[7] = Hamming.Encode84(high >> 4);
    }

    private static byte[] BuildFastextConsensus(
        IReadOnlyList<byte[]> candidates,
        int magazine,
        CancellationToken cancellationToken)
    {
        byte[] result = (byte[])candidates
            .OrderBy(FastextErrorCount)
            .First()
            .Clone();
        int address = (27 << 3) | (magazine & 0x07);
        result[0] = Hamming.Encode84(address & 0x0F);
        result[1] = Hamming.Encode84((address >> 4) & 0x0F);

        // Designation, six links and control are all Hamming 8/4 coded.
        for (int offset = 2; offset <= 39; offset++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var winner = candidates
                .Select(packet => Hamming.Decode84(packet[offset]))
                .Where(decoded => !decoded.UncorrectableError)
                .GroupBy(decoded => decoded.Value)
                .OrderByDescending(group => group.Count())
                .ThenBy(group => group.Key)
                .FirstOrDefault();
            if (winner is not null)
                result[offset] = Hamming.Encode84(winner.Key);
        }
        return result;
    }

    private static int FastextErrorCount(byte[] packet)
    {
        int errors = 0;
        for (int offset = 0; offset <= 39; offset++)
        {
            var decoded = Hamming.Decode84(packet[offset]);
            if (decoded.UncorrectableError) errors += 10;
            else if (decoded.CorrectableErrorFixed) errors++;
        }
        return errors;
    }

    private static byte[]? SelectBroadcastServicePacket(
        IReadOnlyList<byte[]> packets,
        CancellationToken cancellationToken)
    {
        (int Day, int Month)? headerDate = FindMostCommonHeaderDate(packets, cancellationToken);
        var candidates = new List<(byte[] Packet, DateOnly Date)>();
        foreach (byte[] packet in packets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (BroadcastServiceData.TryDecodeFormat1Date(packet, out DateOnly date))
                candidates.Add((packet, date));
        }
        if (candidates.Count == 0) return null;

        IEnumerable<(byte[] Packet, DateOnly Date)> trusted = candidates;
        if (headerDate is { } expected)
        {
            var exact = candidates.Where(candidate =>
                candidate.Date.Day == expected.Day && candidate.Date.Month == expected.Month).ToList();
            if (exact.Count > 0)
            {
                trusted = exact;
            }
            else
            {
                var adjacent = candidates.Where(candidate =>
                {
                    DateOnly previous = candidate.Date.AddDays(-1);
                    DateOnly next = candidate.Date.AddDays(1);
                    return (previous.Day == expected.Day && previous.Month == expected.Month)
                        || (next.Day == expected.Day && next.Month == expected.Month);
                }).ToList();
                if (adjacent.Count == 0) return null;
                trusted = adjacent;
            }
        }

        DateOnly selectedDate = trusted
            .GroupBy(candidate => candidate.Date)
            .OrderByDescending(group => group.Count())
            .ThenBy(group => group.Key)
            .First().Key;
        byte[] selected = (byte[])trusted.First(candidate => candidate.Date == selectedDate).Packet.Clone();

        // Repair the three Hamming-coded routing bytes before storing the packet.
        selected[0] = Hamming.Encode84(0);
        selected[1] = Hamming.Encode84(15); // magazine 8 (0) + row 30
        selected[2] = Hamming.Encode84(Hamming.Decode84(selected[2]).Value);
        return selected;
    }

    private static (int Day, int Month)? FindMostCommonHeaderDate(
        IReadOnlyList<byte[]> packets,
        CancellationToken cancellationToken)
    {
        var counts = new Dictionary<(int Day, int Month), int>();
        foreach (byte[] packet in packets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (packet.Length != 42) continue;
            var low = Hamming.Decode84(packet[0]);
            var high = Hamming.Decode84(packet[1]);
            if (low.UncorrectableError || high.UncorrectableError) continue;
            int address = low.Value | (high.Value << 4);
            if (((address >> 3) & 0x1F) != 0) continue;

            int day = ((packet[27] & 0x7F) - '0') * 10 + (packet[28] & 0x7F) - '0';
            int month = ((packet[30] & 0x7F) - '0') * 10 + (packet[31] & 0x7F) - '0';
            if ((packet[29] & 0x7F) != '.'
                || day is < 1 or > 31
                || month is < 1 or > 12)
                continue;
            counts[(day, month)] = counts.GetValueOrDefault((day, month)) + 1;
        }

        return counts
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key.Month)
            .ThenBy(pair => pair.Key.Day)
            .Select(pair => ((int Day, int Month)?)pair.Key)
            .FirstOrDefault();
    }

    private static bool AddressPassesFilters(
        PageStore store,
        (int magazine, int page, int subpage) address,
        RecoverySquashOptions options,
        IReadOnlyList<IReadOnlyList<(int Offset, int Value)>> headerProfile,
        CancellationToken cancellationToken)
    {
        var versions = store.GetInstances(address.magazine, address.page, address.subpage);
        return VersionsPassFilters(versions, address.page, address.subpage, options, headerProfile, cancellationToken);
    }

    private static bool VersionsPassFilters(
        IReadOnlyList<PageInstance> versions,
        int page,
        int subpage,
        RecoverySquashOptions options,
        IReadOnlyList<IReadOnlyList<(int Offset, int Value)>> headerProfile,
        CancellationToken cancellationToken)
    {
        if (versions.Count < Math.Max(options.MinimumReceptions, 1)) return false;
        if (options.MaximumSubpage is int maximumSubpage && subpage > maximumSubpage) return false;
        if (options.StandardDecimalPagesOnly
            && ((page & 0x0F) > 9 || ((page >> 4) & 0x0F) > 9)) return false;

        int bodyRows = Enumerable.Range(1, 24)
            .Count(row => versions.Any(instance => instance.Page.RawRows[row] is { Length: 42 }));
        if (bodyRows < Math.Clamp(options.MinimumBodyRows, 0, 24)) return false;

        if (!options.RequireServiceHeader || headerProfile.Count == 0) return true;
        int bestSimilarity = 0;
        foreach (var instance in versions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bestSimilarity = Math.Max(
                bestSimilarity,
                HeaderSimilarity(instance.Page.RawRows[0], headerProfile));
        }
        return bestSimilarity >= Math.Clamp(options.MinimumHeaderSimilarityPercent, 0, 100);
    }

    private static IReadOnlyList<(int Offset, int Value)> BuildServiceHeaderProfile(
        PageStore store,
        IReadOnlyList<(int magazine, int page, int subpage)> addresses,
        Action<string, int, int>? reportProgress,
        CancellationToken cancellationToken)
    {
        // Give every distinct address one vote. Otherwise a page broadcast very
        // frequently could dominate the learned service name by itself.
        var headers = new List<byte[]>(addresses.Count);
        for (int index = 0; index < addresses.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var address = addresses[index];
            var candidates = store.GetInstances(address.magazine, address.page, address.subpage)
                .Select(instance => instance.Page.RawRows[0])
                .Where(raw => raw is { Length: 42 })
                .Select(raw => raw!)
                .ToList();
            if (candidates.Count > 0)
                headers.Add(BuildConsensusRow(candidates, 0, cancellationToken));
            if ((index & 0x3F) == 0 || index == addresses.Count - 1)
                reportProgress?.Invoke("Profiling service headers", index + 1, addresses.Count);
        }
        if (headers.Count < 5) return Array.Empty<(int, int)>();

        var profile = new List<(int Offset, int Value)>();
        for (int offset = 10; offset < 42; offset++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var validValues = headers
                .Where(header => HasOddParity(header[offset]))
                .Select(header => header[offset] & 0x7F)
                .Where(value => value is >= 0x21 and <= 0x7E)
                .ToList();
            if (validValues.Count == 0) continue;

            var dominant = validValues
                .GroupBy(value => value)
                .OrderByDescending(group => group.Count())
                .First();
            // Service-name characters remain stable over many pages. Page titles,
            // page numbers and clocks normally fail this threshold and are ignored.
            if (dominant.Count() >= 3 && dominant.Count() * 100 >= validValues.Count * 55)
                profile.Add((offset, dominant.Key));
        }
        return profile;
    }

    private static int HeaderSimilarity(
        byte[]? header,
        IReadOnlyList<(int Offset, int Value)> profile)
    {
        if (header is not { Length: 42 } || profile.Count == 0) return 0;
        int matches = profile.Count(item =>
            HasOddParity(header[item.Offset]) && (header[item.Offset] & 0x7F) == item.Value);
        return matches * 100 / profile.Count;
    }

    private static byte[] BuildConsensusRow(
        IReadOnlyList<byte[]> candidates,
        int row,
        CancellationToken cancellationToken = default)
    {
        if (candidates.Count == 1)
            return (byte[])candidates[0].Clone();

        int payloadStart = row == 0 ? 10 : 2;
        var valueFrequencies = BuildValueFrequencies(candidates, payloadStart, cancellationToken);
        byte[] baseline = candidates
            .Select((packet, index) => new
            {
                Packet = packet,
                Index = index,
                Score = RowQuality(packet, row) * 8
                    + AgreementScore(packet, valueFrequencies, payloadStart),
            })
            .OrderByDescending(candidate => candidate.Score)
            .ThenBy(candidate => candidate.Index)
            .First()
            .Packet;
        var result = (byte[])baseline.Clone();

        for (int offset = payloadStart; offset < 42; offset++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int baselineValue = baseline[offset] & 0x7F;
            var groups = candidates
                .GroupBy(packet => packet[offset] & 0x7F)
                .Select(group => new
                {
                    Value = group.Key,
                    Count = group.Count(),
                    ValidCount = group.Count(packet => HasOddParity(packet[offset])),
                })
                .OrderByDescending(group => group.ValidCount * 3 + group.Count)
                .ThenByDescending(group => group.Value == baselineValue)
                .ToList();
            var winner = groups[0];
            var baselineGroup = groups.First(group => group.Value == baselineValue);
            int winnerScore = winner.ValidCount * 3 + winner.Count;
            int baselineScore = baselineGroup.ValidCount * 3 + baselineGroup.Count;
            if (winner.Count >= 2 && winnerScore > baselineScore)
                result[offset] = WithOddParity((byte)winner.Value);
        }

        return result;
    }

    private static int RowQuality(byte[] packet, int row)
    {
        int score = 0;
        int payloadStart = row == 0 ? 10 : 2;
        for (int offset = payloadStart; offset < 42; offset++)
            if (HasOddParity(packet[offset])) score++;

        int hammingEnd = row == 0 ? 10 : 2;
        for (int offset = 0; offset < hammingEnd; offset++)
            if (!Hamming.Decode84(packet[offset]).UncorrectableError) score += 2;
        return score;
    }

    private static int[][] BuildValueFrequencies(
        IReadOnlyList<byte[]> candidates,
        int payloadStart,
        CancellationToken cancellationToken)
    {
        var frequencies = new int[42][];
        for (int offset = payloadStart; offset < 42; offset++)
            frequencies[offset] = new int[128];

        foreach (byte[] packet in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int offset = payloadStart; offset < 42; offset++)
                frequencies[offset][packet[offset] & 0x7F]++;
        }
        return frequencies;
    }

    private static int AgreementScore(byte[] packet, int[][] valueFrequencies, int payloadStart)
    {
        int score = 0;
        for (int offset = payloadStart; offset < 42; offset++)
            score += valueFrequencies[offset][packet[offset] & 0x7F] - 1;
        return score;
    }

    private static int EnhancementErrorCount(EnhancementPacket packet) =>
        packet.Triplets.Count(triplet => triplet.UncorrectableError) * 10
        + packet.Triplets.Count(triplet => triplet.CorrectedError);

    private static bool HasOddParity(byte value) => BitOperations.PopCount(value) % 2 == 1;

    private static byte WithOddParity(byte sevenBitValue)
    {
        byte value = (byte)(sevenBitValue & 0x7F);
        return BitOperations.PopCount(value) % 2 == 0 ? (byte)(value | 0x80) : value;
    }
}
