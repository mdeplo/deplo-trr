namespace TeletextRecoveReese.Core;

/// <summary>
/// Optional "smart" recovery, enabled by <see cref="RecoverySquashOptions.UseLearnedConfusions"/>,
/// <see cref="RecoverySquashOptions.RebuildHeaders"/> and <see cref="RecoverySquashOptions.GroupByContent"/>.
/// With all three disabled (the default) recovery is exactly the original one.
/// </summary>
public static partial class RecoverySquasher
{
    private sealed class SmartState
    {
        public SmartConfusionModel? Confusions;
        public SmartHeaderModel? Headers;
        public List<SmartPageGroup>? Groups;
        /// <summary>Learned confusions, also when only the word correction uses them.</summary>
        public SmartConfusionModel? Model;
        /// <summary>Recovered rows for the word correction.</summary>
        public List<SmartWordRow>? WordRows;
        public int NextSubpage;
        public int ChangingRows;
    }

    private static SmartState PrepareSmart(
        IReadOnlyList<byte[]> broadcastPackets,
        PageStore store,
        IReadOnlyList<(int magazine, int page, int subpage)> knownAddresses,
        RecoverySquashOptions options,
        SharedTape? tape,
        Action<string, int, int>? reportProgress,
        CancellationToken cancellationToken)
    {
        var smart = new SmartState();
        if (!options.UseLearnedConfusions && !options.RebuildHeaders && !options.GroupByContent && !options.CorrectWords)
            return smart;
        if (options.CorrectWords) smart.WordRows = new List<SmartWordRow>();

        if (options.GroupByContent)
        {
            reportProgress?.Invoke("Grouping receptions by content", 0, 1);
            smart.Groups = tape is not null && tape.Groups.TryGetValue(store, out var grouped)
                ? grouped
                : SmartContentGroups.Build(store, knownAddresses, cancellationToken);
            reportProgress?.Invoke("Grouping receptions by content", 1, 1);
            options.Report?.Messages.Add(
                $"Content grouping: {knownAddresses.Count} addresses -> {smart.Groups.Count} subpages.");
        }

        if (options.UseLearnedConfusions || options.RebuildHeaders || options.CorrectWords)
        {
            reportProgress?.Invoke("Learning tape errors", 0, 1);
            var model = tape?.Model ?? new SmartConfusionModel();
            if (tape is null)
                LearnErrors(model, store, knownAddresses, smart.Groups, cancellationToken);
            reportProgress?.Invoke("Learning tape errors", 1, 1);
            options.Report?.Messages.Add($"Confusion model: learned from {model.LearnedReadings:F0} disagreeing readings.");
            smart.Model = model;
            if (options.UseLearnedConfusions)
                smart.Confusions = model;

            if (options.RebuildHeaders)
            {
                reportProgress?.Invoke("Rebuilding headers", 0, 1);
                var headers = tape?.Headers;
                if (headers is null)
                {
                    headers = SmartHeaderModel.Build(broadcastPackets, cancellationToken);
                    headers.CorrectTemplates(model);
                }
                smart.Headers = headers;
                reportProgress?.Invoke("Rebuilding headers", 1, 1);
                if (options.Report is { } report && tape is null)
                {
                    report.Messages.Add($"Header clock: {headers.ClockDescription}.");
                    report.Segments.AddRange(headers.Segments());
                }
            }
        }
        return smart;
    }

    private static void LearnErrors(
        SmartConfusionModel model,
        PageStore store,
        IReadOnlyList<(int magazine, int page, int subpage)> knownAddresses,
        List<SmartPageGroup>? groups,
        CancellationToken cancellationToken) =>
        model.LearnFromCopies(groups is not null
            ? groups.Select(group => (IReadOnlyList<PageInstance>)group.Versions)
            : knownAddresses.Select(address => store.GetInstances(address.magazine, address.page, address.subpage)),
            cancellationToken);

    /// <summary>Recovery over content groups (<see cref="RecoverySquashOptions.GroupByContent"/>):
    /// the same filters and the same per-subpage recovery as the address-based path,
    /// every group already carrying its unique subcode.</summary>
    private static IReadOnlyList<byte[]> BuildFromContentGroups(
        IReadOnlyList<byte[]> broadcastPackets,
        PageStore store,
        SmartState smart,
        RecoverySquashOptions options,
        IReadOnlyList<IReadOnlyList<(int Offset, int Value)>> headerProfile,
        Action<string, int, int>? reportProgress,
        CancellationToken cancellationToken)
    {
        var groups = smart.Groups!;
        var output = new List<byte[]>(groups.Count * 20);
        for (int index = 0; index < groups.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var group = groups[index];
            if (group.Versions.Count > 0
                && VersionsPassFilters(group.Versions, group.Page, group.Subpage, options, headerProfile, cancellationToken))
            {
                // Receptions of one group may carry different (misread) subcodes:
                // the header is always rewritten with the group's subcode.
                EmitVersions(output, group.Versions, group.Magazine, sourceSubpage: -1, group.Subpage,
                    options, smart, cancellationToken);
            }
            if ((index & 0x0F) == 0 || index == groups.Count - 1)
                reportProgress?.Invoke("Recovering pages", index + 1, groups.Count);
        }

        if (output.Count > 0)
        {
            byte[]? broadcastServicePacket = SelectBroadcastServicePacket(broadcastPackets, cancellationToken);
            if (broadcastServicePacket is not null)
                output.Add(broadcastServicePacket);
        }
        if (smart.Headers is { } headers)
            options.Report?.Messages.Add(
                $"Headers: {headers.HeadersRebuiltWithClock} rebuilt with clock, "
                + $"{headers.HeadersRebuilt - headers.HeadersRebuiltWithClock} without, {headers.HeadersLeftVoted} left voted.");
        CorrectWords(smart, options, reportProgress, cancellationToken);
        return output;
    }

    /// <summary>Word correction of every recovered row (<see cref="RecoverySquashOptions.CorrectWords"/>).</summary>
    private static void CorrectWords(
        SmartState smart,
        RecoverySquashOptions options,
        Action<string, int, int>? reportProgress,
        CancellationToken cancellationToken)
    {
        if (options.SeparateChangingParts)
            options.Report?.Messages.Add($"Changing parts: {smart.ChangingRows} rows recovered from one version.");
        if (smart.WordRows is not { Count: > 0 } rows || smart.Model is null) return;
        reportProgress?.Invoke("Correcting words", 0, 1);
        var corrector = new SmartWordCorrector(SmartLanguage.Italian, smart.Model);
        int changed = corrector.Process(rows, cancellationToken);
        reportProgress?.Invoke("Correcting words", 1, 1);
        options.Report?.Messages.Add($"Word correction: {changed} words changed.");
        options.Report?.WordChanges.AddRange(corrector.Changes);
    }

    /// <summary>Like <see cref="BuildConsensusRow"/>, but every payload byte is
    /// decided by the learned confusion model: the majority when it is clear,
    /// otherwise the most likely broadcast character given the receptions.</summary>
    private static byte[] BuildSmartConsensusRow(
        IReadOnlyList<byte[]> candidates,
        int row,
        SmartConfusionModel model,
        CancellationToken cancellationToken)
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

        var votes = new double[128];
        for (int offset = payloadStart; offset < 42; offset++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double total = SmartConfusionModel.FillVotes(votes, candidates, offset);
            int chosen = model.Decide(votes, total);
            result[offset] = WithOddParity((byte)chosen);
        }
        return result;
    }
}
