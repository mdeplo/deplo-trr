using System.Numerics;

namespace TeletextRecoveReese.Core;

/// <summary>
/// Which characters a tape turns into which, learned from the capture itself.
/// Wherever enough receptions of a row agree (a clear majority), the minority
/// readings tell how that tape damages that character: on a typical VHS capture
/// a space is read as '@', 'e' as 'j' or 'i', 'r' as 't' and so on. The model is
/// then used to decide positions where the receptions do not agree, and the
/// fixed text of the page headers.
/// </summary>
public sealed class SmartConfusionModel
{
    private const double MajorityShare = 0.6;
    private const double SelfProbability = 0.95;
    private const double Smoothing = 20.0;

    private readonly double[,] _confusions = new double[128, 128];
    private readonly double[] _truthTotals = new double[128];
    private double _allTruths;

    /// <summary>Number of minority readings the model was trained on.</summary>
    public double LearnedReadings { get; private set; }

    /// <summary>Learn from every row received at least three times in a group of
    /// receptions of the same page.</summary>
    public void LearnFromCopies(IEnumerable<IReadOnlyList<PageInstance>> groups, CancellationToken cancellationToken = default)
    {
        var votes = new double[128];
        foreach (var versions in groups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (versions.Count < 3) continue;
            for (int row = 1; row <= 24; row++)
            {
                var candidates = new List<byte[]>(versions.Count);
                foreach (var instance in versions)
                    if (instance.Page.RawRows[row] is { Length: 42 } raw)
                        candidates.Add(raw);
                if (candidates.Count < 3) continue;
                for (int offset = 2; offset < 42; offset++)
                {
                    double total = FillVotes(votes, candidates, offset);
                    int top = TopValue(votes);
                    if (votes[top] / total < MajorityShare) continue;
                    for (int value = 0; value < 128; value++)
                    {
                        if (value == top || votes[value] <= 0) continue;
                        _confusions[top, value] += votes[value];
                        _truthTotals[top] += votes[value];
                        LearnedReadings += votes[value];
                    }
                    _truthTotals[top] += votes[top];
                }
            }
        }
        _allTruths = 0;
        for (int value = 0; value < 128; value++) _allTruths += _truthTotals[value];
    }

    /// <summary>Add readings learned elsewhere (e.g. from unambiguous word
    /// corrections): <paramref name="observed"/> read for <paramref name="truth"/>.</summary>
    public void Learn(int truth, int observed, double count = 1)
    {
        _confusions[truth, observed] += count;
        _truthTotals[truth] += count;
        _allTruths += count;
        LearnedReadings += count;
    }

    /// <summary>How many readings of <paramref name="truth"/> as
    /// <paramref name="observed"/> the model has learned.</summary>
    public double ConfusionCount(int truth, int observed) => _confusions[truth, observed];

    /// <summary>Probability of reading <paramref name="observed"/> when the
    /// broadcast character was <paramref name="truth"/>.</summary>
    public double Probability(int truth, int observed)
    {
        if (truth == observed) return SelfProbability;
        double learned = _confusions[truth, observed] / (_truthTotals[truth] + Smoothing);
        return learned + BitDistancePrior(truth, observed);
    }

    /// <summary>log P(truth) from how often each character was the majority.</summary>
    public double LogPrior(int value) => Math.Log((_truthTotals[value] + 1.0) / Math.Max(_allTruths, 1.0));

    /// <summary>log P(all readings at a position | truth). The weight of the
    /// readings is limited to <paramref name="effective"/> receptions because
    /// systematic errors repeat in every copy.</summary>
    public double LogLikelihood(int truth, double[] votes, double total, double effective = double.PositiveInfinity)
    {
        double scale = total > 0 ? Math.Min(1.0, effective / total) : 1.0;
        double sum = 0;
        for (int value = 0; value < 128; value++)
            if (votes[value] > 0)
                sum += votes[value] * Math.Log(Probability(truth, value));
        return scale * sum;
    }

    /// <summary>The character for one position: the majority when it is clear,
    /// otherwise the most likely truth given the learned confusions.</summary>
    public int Decide(double[] votes, double total)
    {
        int top = TopValue(votes);
        if (total <= 0 || votes[top] / total >= MajorityShare) return top;
        int best = top;
        double bestScore = double.NegativeInfinity;
        for (int value = 0; value < 128; value++)
        {
            if (votes[value] <= 0) continue;
            double score = LogPrior(value) + LogLikelihood(value, votes, total);
            if (score > bestScore) { bestScore = score; best = value; }
        }
        return best;
    }

    /// <summary>Like <see cref="Decide"/> for the fixed text of headers, voted over
    /// thousands of receptions: always weighs the confusions, with the evidence
    /// limited so that a frequent systematic error cannot outvote the model.</summary>
    public int DecideTemplate(double[] votes, double total)
    {
        int best = TopValue(votes);
        double bestScore = double.NegativeInfinity;
        for (int value = 0; value < 128; value++)
        {
            if (votes[value] <= 0) continue;
            double score = LogPrior(value) + LogLikelihood(value, votes, total, effective: 10);
            if (score > bestScore) { bestScore = score; best = value; }
        }
        return best;
    }

    internal static double FillVotes(double[] votes, IReadOnlyList<byte[]> candidates, int offset)
    {
        Array.Clear(votes);
        double total = 0;
        foreach (byte[] packet in candidates)
        {
            double weight = BitOperations.PopCount(packet[offset]) % 2 == 1 ? 1.0 : 0.1;
            votes[packet[offset] & 0x7F] += weight;
            total += weight;
        }
        return total;
    }

    internal static int TopValue(double[] votes)
    {
        int top = 0;
        for (int value = 1; value < 128; value++)
            if (votes[value] > votes[top]) top = value;
        return top;
    }

    private static double BitDistancePrior(int a, int b) => BitOperations.PopCount((uint)((a ^ b) & 0x7F)) switch
    {
        1 => 0.02,
        2 => 0.004,
        3 => 0.0005,
        _ => 0.00005,
    };
}
