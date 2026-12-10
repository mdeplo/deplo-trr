namespace TeletextRecoveReese.Core;

/// <summary>
/// Soft candidates in the smart vote (<see cref="RecoverySquashOptions.SoftCandidates"/>).
///
/// Every reception of a character brings its first, second and third candidate
/// with calibrated probabilities (see <see cref="TeletextSoftCandidates"/>). They
/// are used where they were measured to help: subpages received at most twice,
/// at positions where the two receptions disagree. There the learned confusion
/// model alone has no majority to rely on; the candidates are added to it with a
/// small weight. On the 16.37 capture (2 copies per subpage, against the smart
/// squash of all copies) this raised the right characters at disagreeing
/// positions from 53.3% to 67.4%. With three or more receptions the majority is
/// more reliable than the candidates (90.4% against 89.0% or less), so they are
/// not used. The deplo-text rule (candidates replace the model, followed by its
/// dictionary correction) gave 59.5% with two copies and 75.6% with three here,
/// without a dictionary to repair its choices.
/// </summary>
public static partial class RecoverySquasher
{
    /// <summary>Most receptions of a subpage for its soft candidates to be used.</summary>
    private const int SoftMaximumReceptions = 2;
    /// <summary>Weight of the soft candidates next to the learned confusions.</summary>
    private const double SoftWeight = 0.1;
    /// <summary>Probability of a character outside a reception's three candidates
    /// (scaled by the learned confusion of that reading), as in deplo-text.</summary>
    private const double SoftFloor = 0.001;

    private static void ApplySoftCandidates(
        byte[] recovered,
        IReadOnlyList<byte[]> candidates,
        IReadOnlyList<int> packetIndices,
        SmartConfusionModel model,
        TeletextSoftCandidates soft,
        int softOffset,
        int receptions)
    {
        // Receptions of the subpage, not of the row: a row received twice out of
        // more receptions is usually one whose content changed between them.
        if (receptions > SoftMaximumReceptions || candidates.Count < 2) return;
        var votes = new double[128];
        var perCopy = new (int Value, double Probability)[candidates.Count][];
        Span<(int Value, double Probability)> buffer = stackalloc (int, double)[3];
        for (int offset = 2; offset < 42; offset++)
        {
            double total = SmartConfusionModel.FillVotes(votes, candidates, offset);
            int distinct = 0;
            for (int value = 0; value < 128; value++) if (votes[value] > 0) distinct++;
            if (distinct < 2) continue;

            int softCopies = 0;
            for (int copy = 0; copy < candidates.Count; copy++)
            {
                int index = packetIndices[copy];
                int count = index < 0 ? 0 : soft.Candidates(index + softOffset, offset, candidates[copy][offset], buffer);
                perCopy[copy] = count == 0 ? Array.Empty<(int, double)>() : buffer[..count].ToArray();
                if (count > 0) softCopies++;
            }
            if (softCopies == 0) continue;

            var competing = new SortedSet<int>();
            for (int value = 0; value < 128; value++) if (votes[value] > 0) competing.Add(value);
            foreach (var copyCandidates in perCopy)
                foreach (var (value, _) in copyCandidates) competing.Add(value);

            double SoftLogLikelihood(int truth)
            {
                double sum = 0;
                foreach (var copyCandidates in perCopy)
                {
                    if (copyCandidates.Length == 0) continue;
                    double q = -1;
                    int top = copyCandidates[0].Value;
                    double topProbability = -1;
                    foreach (var (value, probability) in copyCandidates)
                    {
                        if (value == truth) q = probability;
                        if (probability > topProbability) { topProbability = probability; top = value; }
                    }
                    if (q < 0) q = SoftFloor * model.Probability(truth, top) / 0.02;
                    sum += Math.Log(Math.Max(q, 1e-6));
                }
                return sum;
            }

            int best = -1;
            double bestScore = double.NegativeInfinity;
            foreach (int value in competing) // ascending: ties keep the lower value
            {
                double score = model.LogPrior(value) + model.LogLikelihood(value, votes, total)
                    + SoftWeight * SoftLogLikelihood(value);
                if (score > bestScore) { bestScore = score; best = value; }
            }
            if (best >= 0) recovered[offset] = WithOddParity((byte)best);
        }
    }
}
