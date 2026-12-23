namespace TeletextRecoveReese.Core;

/// <summary>One recovered subpage after grouping receptions by content.</summary>
public sealed class SmartPageGroup
{
    public int Magazine { get; init; }
    public int Page { get; init; }
    /// <summary>Unique subcode assigned to this group.</summary>
    public int Subpage { get; set; }
    public List<PageInstance> Versions { get; init; } = new();
}

/// <summary>
/// Groups the receptions of each page by content instead of by subcode.
/// On bad tapes the subcode is often misread: receptions of one subpage end up at
/// several addresses, and different subpages of a rotating page (1/8 ... 8/8) end up
/// at the same one. For every decimal page each reception joins the subpage it
/// resembles most (comparing only the rows it received), or starts a new one;
/// assignments are revised twice; subpages whose consensus is nearly identical are
/// merged; subpages received fewer than three times go back to the subpage of their
/// subcode when it is a big one. Each resulting subpage then gets a unique subcode: the one most voted by
/// its receptions, or the first free one. Pages with hex numbers keep their
/// original grouping.
/// </summary>
public static class SmartContentGroups
{
    private const int Rows = 24;
    private const int Columns = 40;
    private const double NewClusterSimilarity = 0.5;
    private const double MergeSimilarity = 0.8;
    private const int Passes = 2;
    private const int MinimumCopies = 3;
    private const double MinimumWeight = 1e-9;
    private const double SolidShare = 0.1;
    private const double SolidRatio = 0.4;

    private sealed class Copy
    {
        public PageInstance Instance = null!;
        public byte[] Text = null!;      // 24 x 40, 7-bit, missing rows as spaces
        public bool[] Received = null!;  // rows 1-24 received
        public bool HasText;
    }

    public static List<SmartPageGroup> Build(
        PageStore store,
        IReadOnlyList<(int magazine, int page, int subpage)> addresses,
        CancellationToken cancellationToken = default)
    {
        var result = new List<SmartPageGroup>();
        foreach (var pageGroup in addresses.GroupBy(a => (a.magazine, a.page)).OrderBy(g => g.Key.magazine).ThenBy(g => g.Key.page))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (magazine, page) = pageGroup.Key;
            bool isDecimal = (page & 0x0F) <= 9 && ((page >> 4) & 0x0F) <= 9;
            if (!isDecimal)
            {
                foreach (var address in pageGroup)
                    result.Add(new SmartPageGroup
                    {
                        Magazine = magazine,
                        Page = page,
                        Subpage = address.subpage,
                        Versions = store.GetInstances(magazine, page, address.subpage).ToList(),
                    });
                continue;
            }

            var copies = pageGroup
                .SelectMany(address => store.GetInstances(magazine, page, address.subpage))
                .OrderBy(instance => instance.Page.RawRowPacketIndices[0] < 0 ? int.MaxValue : instance.Page.RawRowPacketIndices[0])
                .Select(ToCopy)
                .ToList();
            var withText = copies.Where(copy => copy.HasText).ToList();
            var clusters = ReturnSmallClusters(Cluster(withText, new Evidence(withText), cancellationToken));
            var empty = copies.Where(copy => !copy.HasText).Select(copy => copy.Instance).ToList();
            var groups = clusters
                .Select(cluster => new SmartPageGroup { Magazine = magazine, Page = page, Versions = cluster })
                .ToList();
            if (empty.Count > 0)
                groups.Add(new SmartPageGroup { Magazine = magazine, Page = page, Versions = empty });
            AssignSubcodes(groups);
            result.AddRange(groups);
        }
        return result;
    }

    private static Copy ToCopy(PageInstance instance)
    {
        var copy = new Copy { Instance = instance, Text = new byte[Rows * Columns], Received = new bool[Rows] };
        Array.Fill(copy.Text, (byte)0x20);
        for (int row = 1; row <= Rows; row++)
        {
            if (instance.Page.RawRows[row] is not { Length: 42 } raw) continue;
            copy.Received[row - 1] = true;
            for (int column = 0; column < Columns; column++)
            {
                byte value = (byte)(raw[2 + column] & 0x7F);
                copy.Text[(row - 1) * Columns + column] = value;
                if (value != 0x20) copy.HasText = true;
            }
        }
        return copy;
    }

    private static List<List<PageInstance>> Cluster(List<Copy> copies, Evidence evidence, CancellationToken cancellationToken)
    {
        var members = new List<List<int>>();
        var consensus = new List<(byte[] text, bool[] rows)>();
        var dominant = new List<int>();
        for (int i = 0; i < copies.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int best = -1;
            double bestSimilarity = -1;
            for (int k = 0; k < consensus.Count; k++)
            {
                double similarity = evidence.Similarity(copies[i], consensus[k], dominant[k]);
                if (similarity > bestSimilarity) { bestSimilarity = similarity; best = k; }
            }
            if (best >= 0 && bestSimilarity >= NewClusterSimilarity)
            {
                members[best].Add(i);
                consensus[best] = Consensus(copies, members[best]);
                dominant[best] = Dominant(copies, members[best]);
            }
            else
            {
                members.Add(new List<int> { i });
                consensus.Add(((byte[])copies[i].Text.Clone(), (bool[])copies[i].Received.Clone()));
                dominant.Add(copies[i].Instance.Subpage);
            }
        }

        for (int pass = 0; pass < Passes && consensus.Count > 0; pass++)
        {
            var assigned = new SortedDictionary<int, List<int>>();
            for (int i = 0; i < copies.Count; i++)
            {
                int best = 0;
                double bestSimilarity = double.NegativeInfinity;
                for (int k = 0; k < consensus.Count; k++)
                {
                    double similarity = evidence.Similarity(copies[i], consensus[k], dominant[k]);
                    if (similarity > bestSimilarity) { bestSimilarity = similarity; best = k; }
                }
                if (!assigned.TryGetValue(best, out var list)) assigned[best] = list = new List<int>();
                list.Add(i);
            }
            members = assigned.Values.ToList();
            consensus = members.Select(cluster => Consensus(copies, cluster)).ToList();
            dominant = members.Select(cluster => Dominant(copies, cluster)).ToList();
        }

        bool merged = true;
        while (merged && members.Count > 1)
        {
            merged = false;
            for (int a = 0; a < members.Count && !merged; a++)
            {
                for (int b = a + 1; b < members.Count; b++)
                {
                    if (evidence.Similarity(consensus[a], dominant[a], consensus[b], dominant[b]) < MergeSimilarity) continue;
                    members[a].AddRange(members[b]);
                    members.RemoveAt(b);
                    consensus.RemoveAt(b);
                    dominant.RemoveAt(b);
                    consensus[a] = Consensus(copies, members[a]);
                    dominant[a] = Dominant(copies, members[a]);
                    merged = true;
                    break;
                }
            }
        }

        return members
            .Select(cluster => cluster
                .OrderBy(i => copies[i].Instance.Page.RawRowPacketIndices[0])
                .Select(i => copies[i].Instance)
                .ToList())
            .ToList();
    }

    /// <summary>Content overrides the subcode only where the evidence is solid: a
    /// cluster with fewer than <see cref="MinimumCopies"/> receptions (usually a badly
    /// damaged copy that resembles nothing) goes back to the big cluster holding its
    /// most voted subcode, where grouping by address would have put it. Without such
    /// a cluster it stays a subpage of its own, as it would by address.</summary>
    private static List<List<PageInstance>> ReturnSmallClusters(List<List<PageInstance>> clusters)
    {
        var big = clusters.Where(cluster => cluster.Count >= MinimumCopies).ToList();
        if (big.Count == 0) return clusters;
        var result = new List<List<PageInstance>>(big);
        bool changed = false;
        foreach (var cluster in clusters)
        {
            if (cluster.Count >= MinimumCopies) continue;
            int subcode = cluster
                .GroupBy(instance => instance.Subpage)
                .OrderByDescending(votes => votes.Count())
                .ThenBy(votes => votes.Key)
                .First().Key;
            var home = big
                .Select(candidate => (candidate, votes: candidate.Count(instance => instance.Subpage == subcode)))
                .Where(pair => pair.votes > 0)
                .OrderByDescending(pair => pair.votes)
                .Select(pair => pair.candidate)
                .FirstOrDefault();
            if (home is null)
            {
                result.Add(cluster);
                continue;
            }
            home.AddRange(cluster);
            changed = true;
        }
        if (changed)
            foreach (var cluster in big)
                cluster.Sort((a, b) => a.Page.RawRowPacketIndices[0].CompareTo(b.Page.RawRowPacketIndices[0]));
        return result;
    }

    private static (byte[] text, bool[] rows) Consensus(List<Copy> copies, List<int> members)
    {
        var text = new byte[Rows * Columns];
        Array.Fill(text, (byte)0x20);
        var rows = new bool[Rows];
        var counts = new int[128];
        for (int row = 0; row < Rows; row++)
        {
            var present = members.Where(i => copies[i].Received[row]).ToList();
            if (present.Count == 0) continue;
            rows[row] = true;
            for (int column = 0; column < Columns; column++)
            {
                Array.Clear(counts);
                foreach (int i in present) counts[copies[i].Text[row * Columns + column]]++;
                int top = 0;
                for (int value = 1; value < 128; value++) if (counts[value] > counts[top]) top = value;
                text[row * Columns + column] = (byte)top;
            }
        }
        return (text, rows);
    }

    /// <summary>Most voted subcode of a cluster.</summary>
    private static int Dominant(List<Copy> copies, List<int> members) => members
        .GroupBy(i => copies[i].Instance.Subpage)
        .OrderByDescending(votes => votes.Count())
        .ThenBy(votes => votes.Key)
        .First().Key;

    /// <summary>
    /// How receptions of one page are compared. Normally every position counts the
    /// same. Two different subcodes that are both solid (each read in at least
    /// <see cref="MinimumCopies"/> receptions and <see cref="SolidShare"/> of the
    /// page) are a strong sign of two real subpages: between them only the positions
    /// that vary across the page count, so a frame or title shared by every subpage
    /// (1/5 ... 5/5 differing in a few rows of text) no longer makes them look alike.
    /// Misread subcodes are rare and never solid, so they still join their subpage by
    /// content.
    /// </summary>
    private sealed class Evidence
    {
        private readonly double[] _weights = new double[Rows * Columns];
        private readonly HashSet<int> _solid;

        public Evidence(List<Copy> copies)
        {
            // A page with many subpages has no subcode with a tenth of its receptions:
            // there a subcode is solid when it was read nearly as often as the others.
            var subcodes = copies.GroupBy(copy => copy.Instance.Subpage).ToList();
            int needed = Math.Max(MinimumCopies, (int)Math.Ceiling(Math.Min(
                copies.Count * SolidShare, subcodes.Select(votes => votes.Count()).DefaultIfEmpty(0).Max() * SolidRatio)));
            _solid = subcodes
                .Where(votes => votes.Count() >= needed)
                .Select(votes => votes.Key)
                .ToHashSet();
            if (_solid.Count < 2) return;
            // One minus the share of the most common value over all receptions of the page.
            var counts = new int[128];
            for (int row = 0; row < Rows; row++)
            {
                var present = copies.Where(copy => copy.Received[row]).ToList();
                if (present.Count < 2) continue;
                for (int column = 0; column < Columns; column++)
                {
                    Array.Clear(counts);
                    foreach (var copy in present) counts[copy.Text[row * Columns + column]]++;
                    _weights[row * Columns + column] = 1 - (double)counts.Max() / present.Count;
                }
            }
        }

        private double[]? WeightsFor(int a, int b) =>
            a != b && _solid.Contains(a) && _solid.Contains(b) ? _weights : null;

        public double Similarity(Copy copy, (byte[] text, bool[] rows) cluster, int clusterSubcode) =>
            SmartContentGroups.Similarity(copy.Text, copy.Received, cluster.text, cluster.rows,
                WeightsFor(copy.Instance.Subpage, clusterSubcode));

        public double Similarity((byte[] text, bool[] rows) a, int aSubcode, (byte[] text, bool[] rows) b, int bSubcode) =>
            SmartContentGroups.Similarity(a.text, a.rows, b.text, b.rows, WeightsFor(aSubcode, bSubcode));
    }

    /// <summary>Share of equal characters over the positions where either side has
    /// text, on the rows both received; with <paramref name="weights"/>, each position
    /// counts by its weight, and with nothing to tell them apart the two are alike.</summary>
    private static double Similarity(byte[] a, bool[] aRows, byte[] b, bool[] bRows, double[]? weights)
    {
        double used = 0, equal = 0;
        for (int row = 0; row < Rows; row++)
        {
            if (!aRows[row] || !bRows[row]) continue;
            for (int column = 0; column < Columns; column++)
            {
                int position = row * Columns + column;
                byte x = a[position], y = b[position];
                if (x == 0x20 && y == 0x20) continue;
                double weight = weights?[position] ?? 1;
                used += weight;
                if (x == y) equal += weight;
            }
        }
        if (weights is null) return used == 0 ? 0 : equal / used;
        return used < MinimumWeight ? 1 : equal / used;
    }

    private static bool ValidSubcode(int value) => value is > 0 and <= 0x3F7F && (value & ~0x3F7F) == 0;

    /// <summary>Unique subcodes per page: most voted first, larger groups win clashes,
    /// the rest take their next voted subcode or the first free one.</summary>
    private static void AssignSubcodes(List<SmartPageGroup> groups)
    {
        var votes = groups.Select(group => group.Versions
            .GroupBy(instance => instance.Subpage)
            .ToDictionary(g => g.Key, g => g.Count())).ToList();
        if (groups.Count == 1)
        {
            groups[0].Subpage = votes[0].OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key).First().Key;
            return;
        }
        var pairs = new List<(int count, int size, int group, int subcode)>();
        for (int g = 0; g < groups.Count; g++)
            foreach (var (subcode, count) in votes[g])
                pairs.Add((count, groups[g].Versions.Count, g, subcode));
        var taken = new HashSet<int>();
        var done = new Dictionary<int, int>();
        foreach (var pair in pairs.OrderByDescending(p => p.count).ThenByDescending(p => p.size).ThenBy(p => p.group))
        {
            if (done.ContainsKey(pair.group) || taken.Contains(pair.subcode)) continue;
            taken.Add(pair.subcode);
            done[pair.group] = pair.subcode;
        }
        int next = 1;
        for (int g = 0; g < groups.Count; g++)
        {
            if (!done.ContainsKey(g))
            {
                while (taken.Contains(next) || !ValidSubcode(next)) next++;
                taken.Add(next);
                done[g] = next;
            }
            groups[g].Subpage = done[g];
        }
    }
}
