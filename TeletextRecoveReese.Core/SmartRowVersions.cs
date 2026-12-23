namespace TeletextRecoveReese.Core;

/// <summary>
/// Finds the parts of a page that change between its receptions (advertisements,
/// a breaking news line, a box beside the index) while the rest stays the same
/// (deplo-trr fork). Voting every character over all the receptions mixes them;
/// here each changing row is recovered from the receptions of one version only.
/// Rows that change together form a block, for which one version is chosen as a
/// whole, and the columns every version shares are still voted over all receptions.
/// </summary>
public sealed class SmartRowVersions
{
    private const int Columns = 40, Rows = 24;
    private const int MinimumCopies = 3;
    private const int MinimumDifferences = 3;
    private const double StableShare = 0.7;
    private const double LinkedShare = 0.8;
    private const int NoiseSample = 60;

    /// <summary>The receptions of the chosen version, and the columns that differ
    /// between versions (the others belong to every reception).</summary>
    public sealed record Choice(IReadOnlySet<int> Versions, bool[] Changing, int VersionCount);

    private readonly Choice?[] _rows = new Choice?[Rows + 1];

    /// <summary>The choice for a row, or null when the row does not change.</summary>
    public Choice? this[int row] => row is >= 1 and <= Rows ? _rows[row] : null;
    public int ChangingRows => _rows.Count(row => row is not null);

    private sealed class Cluster
    {
        public readonly List<int> Members = new();
        private readonly int[,] _counts = new int[Columns, 128];
        public readonly byte[] Text = new byte[Columns];

        public void Add(int member, byte[] text)
        {
            Members.Add(member);
            for (int c = 0; c < Columns; c++)
                if (++_counts[c, text[c]] > _counts[c, Text[c]]) Text[c] = text[c];
        }

        public bool Stable(int column) => _counts[column, Text[column]] >= StableShare * Members.Count;
    }

    public static SmartRowVersions Find(IReadOnlyList<PageInstance> versions)
    {
        var result = new SmartRowVersions();
        if (versions.Count < 2 * MinimumCopies) return result;
        // Per changing row, the version (cluster) of every reception, or -1.
        var labels = new Dictionary<int, int[]>();
        var clusters = new Dictionary<int, List<Cluster>>();
        for (int row = 1; row <= Rows; row++)
        {
            var texts = new byte[versions.Count][];
            var present = new List<int>();
            for (int i = 0; i < versions.Count; i++)
                if (versions[i].Page.RawRows[row] is { Length: 42 } raw)
                {
                    texts[i] = raw.Skip(2).Select(value => (byte)(value & 0x7F)).ToArray();
                    present.Add(i);
                }
            if (present.Count < 2 * MinimumCopies) continue;
            var found = Split(texts, present);
            if (found.Count < 2) continue;
            var label = new int[versions.Count];
            Array.Fill(label, -1);
            for (int k = 0; k < found.Count; k++) foreach (int member in found[k].Members) label[member] = k;
            labels[row] = label;
            clusters[row] = found;
        }

        foreach (var block in Blocks(labels))
        {
            // The combination of versions received most often is shown whole.
            var best = Enumerable.Range(0, versions.Count)
                .Where(i => block.All(row => labels[row][i] >= 0))
                .GroupBy(i => string.Join(',', block.Select(row => labels[row][i])))
                .OrderByDescending(group => group.Count()).ThenBy(group => group.First())
                .FirstOrDefault();
            foreach (int row in block)
            {
                int version = best is not null ? labels[row][best.First()]
                    : Enumerable.Range(0, clusters[row].Count).MaxBy(k => clusters[row][k].Members.Count);
                var changing = new bool[Columns];
                for (int c = 0; c < Columns; c++)
                    changing[c] = clusters[row].Any(cluster => cluster.Text[c] != clusters[row][version].Text[c]);
                result._rows[row] = new Choice(clusters[row][version].Members.ToHashSet(), changing, clusters[row].Count);
            }
        }
        return result;
    }

    private static int Distance(byte[] a, byte[] b)
    {
        int count = 0;
        for (int c = 0; c < Columns; c++) if (a[c] != b[c]) count++;
        return count;
    }

    /// <summary>The versions of a row received at least three times. Errors are told
    /// from versions by the noise of the row itself: the usual distance between a
    /// reception and the one most like it.</summary>
    private static List<Cluster> Split(byte[][] texts, List<int> present)
    {
        int step = Math.Max(1, present.Count / NoiseSample);
        var nearest = new List<int>();
        for (int s = 0; s < present.Count; s += step)
        {
            int best = Columns;
            foreach (int other in present)
                if (other != present[s] && best > 0) best = Math.Min(best, Distance(texts[present[s]], texts[other]));
            nearest.Add(best);
        }
        nearest.Sort();
        int noise = nearest[nearest.Count / 2];
        int limit = Math.Max(MinimumDifferences - 1, (int)(1.5 * noise) + 2);

        var clusters = new List<Cluster>();
        foreach (int i in present)
        {
            var near = clusters.MinBy(cluster => Distance(cluster.Text, texts[i]));
            if (near is null || Distance(near.Text, texts[i]) > limit) clusters.Add(near = new Cluster());
            near.Add(i, texts[i]);
        }
        // Once more against the finished texts, without the stray receptions.
        var solid = clusters.Where(cluster => cluster.Members.Count >= MinimumCopies).ToList();
        var again = solid.Select(_ => new Cluster()).ToList();
        if (solid.Count < 2) return solid;
        foreach (int i in present)
        {
            int near = Enumerable.Range(0, solid.Count).MinBy(k => Distance(solid[k].Text, texts[i]));
            if (Distance(solid[near].Text, texts[i]) <= limit) again[near].Add(i, texts[i]);
        }
        var result = new List<Cluster>();
        foreach (var cluster in again.Where(cluster => cluster.Members.Count >= MinimumCopies)
                     .OrderByDescending(cluster => cluster.Members.Count))
        {
            var same = result.FirstOrDefault(other => !Distinct(other, cluster));
            if (same is null) result.Add(cluster);
            else foreach (int member in cluster.Members) same.Add(member, texts[member]);
        }
        return result;
    }

    private static bool Distinct(Cluster a, Cluster b)
    {
        int differences = 0;
        for (int c = 0; c < Columns; c++)
            if (a.Text[c] != b.Text[c] && a.Stable(c) && b.Stable(c)) differences++;
        return differences >= MinimumDifferences;
    }

    /// <summary>Rows whose versions go together, each way.</summary>
    private static List<List<int>> Blocks(Dictionary<int, int[]> labels)
    {
        var blocks = new List<List<int>>();
        foreach (int row in labels.Keys.OrderBy(row => row))
        {
            var home = blocks.FirstOrDefault(block => block.Any(other => Linked(labels[other], labels[row])));
            if (home is null) blocks.Add(new List<int> { row });
            else home.Add(row);
        }
        return blocks;
    }

    private static bool Linked(int[] a, int[] b) => Predicts(a, b) >= LinkedShare && Predicts(b, a) >= LinkedShare;

    /// <summary>How often the version of <paramref name="b"/> is the usual one for
    /// the version of <paramref name="a"/>, beyond what its most common version
    /// alone would give.</summary>
    private static double Predicts(int[] a, int[] b)
    {
        var both = Enumerable.Range(0, a.Length).Where(i => a[i] >= 0 && b[i] >= 0).ToList();
        if (both.Count < 2 * MinimumCopies) return 0;
        int right = both.GroupBy(i => a[i]).Sum(group => group.GroupBy(i => b[i]).Max(same => same.Count()));
        int usual = both.GroupBy(i => b[i]).Max(same => same.Count());
        return usual == both.Count ? 0 : (double)(right - usual) / (both.Count - usual);
    }
}
