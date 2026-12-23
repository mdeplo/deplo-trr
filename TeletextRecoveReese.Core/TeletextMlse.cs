// deplo-trr fork. Port of the MLSE detector of Teletext Rescue by AssunaYuuki
// (legacy/src/mlse.cpp and decode_vbi.cpp, GPL-3.0): a linear channel model
// (L bits before, R after, plus a constant) fitted to every line from its clock
// run-in and framing code, three reads per bit (0.3, 0.5, 0.7), Viterbi over
// 2^(L+R+1) states, the model fitted again on the whole packet.
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace TeletextRecoveReese.Core;

public sealed class MlseModel
{
    public double Spb = 8;
    public byte[] Pre = { 0x55, 0x55, 0x27 };
    public int NBytes = 42;
    public int L = 3, R = 3, NTop = 3, Refits = 2;
    public Func<byte[], bool>? Good;
    public Func<byte[], int, int>? Code; // byte i: 0 any, 1 Hamming 8/4, 2 odd parity
    public int NT => 24 + NBytes * 8;
    public int NTap => L + R + 1;
    public int NS => 1 << NTap;
}

public sealed class MlseResult
{
    public byte[] Data = Array.Empty<byte>();
    public double Off, Met;
    public bool Good;
    public double[] C = Array.Empty<double>();
}

public sealed class TeletextMlse
{
    public const int NP = 3;
    static readonly double[] PH = { 0.3, 0.5, 0.7 };
    public static readonly byte[] Ham = { 0x15, 0x02, 0x49, 0x5E, 0x64, 0x73, 0x38, 0x2F, 0xD0, 0xC7, 0x8C, 0x9B, 0xA1, 0xB6, 0xFD, 0xEA };

    // Learning: as Teletext Rescue, until more than 150 good packets or 300 lines;
    // fewer than 30 good packets and the recording is left to the patterns.
    public const int WarmPackets = 150, WarmLines = 300, MinimumWarmPackets = 30;
    // Start offsets tried, in samples of the oversampled line (8 per bit): a
    // bit and a half around the start the clock run-in lock found.
    public const double SearchFrom = VbiDeconvolutionEngine.OversampledMargin - 12;
    public const double SearchTo = VbiDeconvolutionEngine.OversampledMargin + 12;
    public const double SearchStep = 0.5;

    /// <summary>The model Teletext Rescue reads 625-line WST with (decode_vbi.cpp):
    /// 3 bits on each side, 3 start offsets, 2 refits; a packet is good (and
    /// taught) when its address is exact Hamming, at most one text byte fails
    /// parity and a header's page number and subcode are readable.</summary>
    public static MlseModel WstModel() => new() { Spb = 8, L = 3, R = 3, NTop = 3, Refits = 2, Good = Confident };

    public readonly MlseModel M;
    readonly int NT, NTAP, NS, K1;
    readonly byte[] preb = new byte[24];
    readonly double[] prepm = new double[24];
    readonly double[] PRE_X;
    readonly int[] km, kv;
    public double[] Prior = Array.Empty<double>();
    public int N;

    public TeletextMlse(MlseModel m)
    {
        M = m; NT = m.NT; NTAP = m.NTap; NS = m.NS; K1 = NTAP + 1;
        for (int i = 0; i < 24; i++) { preb[i] = (byte)((m.Pre[i / 8] >> (i % 8)) & 1); prepm[i] = preb[i] * 2.0 - 1; }
        PRE_X = new double[24 * K1];
        for (int i = 0; i < 24; i++) DesignRow(prepm, 24, i, m.L, m.R, PRE_X.AsSpan(i * K1, K1));
        km = new int[NT]; kv = new int[NT];
        for (int i = 0; i < NT; i++)
            for (int d = -m.L; d <= m.R; d++)
            {
                int k = i + d;
                if (k < 24 || k >= NT)
                {
                    int bit = NTAP - 1 - (d + m.L);
                    km[i] |= 1 << bit;
                    if (k >= 0 && k < 24 && preb[k] != 0) kv[i] |= 1 << bit;
                }
            }
    }

    static void DesignRow(ReadOnlySpan<double> pm, int nbits, int i, int L, int R, Span<double> o)
    {
        int c = 0;
        for (int d = -L; d <= R; d++, c++) { int k = i + d; o[c] = k >= 0 && k < nbits ? pm[k] : 0.0; }
        o[c] = 1.0;
    }

    public static float[] Normalize(float[] y)
    {
        double s = 0, s2 = 0;
        foreach (float v in y) { s += v; s2 += (double)v * v; }
        double m = s / y.Length, sd = Math.Sqrt(Math.Max(0, s2 / y.Length - m * m));
        if (sd <= 1e-6) sd = 1;
        var o = new float[y.Length];
        for (int i = 0; i < y.Length; i++) o[i] = (float)((y[i] - m) / sd);
        return o;
    }

    static double Interp(double x, float[] y)
    {
        int n = y.Length;
        if (x < 0 || x > n - 1) return 0;
        int i = (int)x;
        if (i >= n - 1) return y[n - 1];
        double f = x - i;
        return y[i] * (1 - f) + y[i + 1] * f;
    }

    void Sample(float[] y, double off, double[] Y, int bits)
    {
        for (int i = 0; i < bits; i++)
            for (int p = 0; p < NP; p++) Y[i * NP + p] = Interp(off + (i + PH[p]) * M.Spb, y);
    }

    static bool Solve(double[] A, double[] B, int n, int m)
    {
        A = (double[])A.Clone();
        for (int c = 0; c < n; c++)
        {
            int p = c; double best = Math.Abs(A[c * n + c]);
            for (int r = c + 1; r < n; r++) if (Math.Abs(A[r * n + c]) > best) { best = Math.Abs(A[r * n + c]); p = r; }
            if (best < 1e-300) return false;
            if (p != c)
            {
                for (int k = 0; k < n; k++) (A[c * n + k], A[p * n + k]) = (A[p * n + k], A[c * n + k]);
                for (int k = 0; k < m; k++) (B[c * m + k], B[p * m + k]) = (B[p * m + k], B[c * m + k]);
            }
            for (int r = 0; r < n; r++)
            {
                if (r == c) continue;
                double f = A[r * n + c] / A[c * n + c];
                if (f == 0) continue;
                for (int k = c; k < n; k++) A[r * n + k] -= f * A[c * n + k];
                for (int k = 0; k < m; k++) B[r * m + k] -= f * B[c * m + k];
            }
        }
        for (int r = 0; r < n; r++) for (int k = 0; k < m; k++) B[r * m + k] /= A[r * n + r];
        return true;
    }

    /// <summary>Buffers of one thread: a decoder is shared by all the workers.</summary>
    sealed class Work(int nt, int ns, int k1, int l, int r)
    {
        public readonly int NT = nt, NS = ns, K1 = k1, L = l;
        public readonly double[] Y = new double[nt * NP];
        // Bits as +1/-1 with L zeros before and R after: row i of the design is
        // the slice from i, followed by the constant.
        public readonly double[] Padded = new double[l + nt + r];
        public readonly double[] X = new double[k1], A = new double[k1 * k1], BT = new double[NP * k1];
        public readonly double[] Sum = new double[ns], Next = new double[ns];
        public readonly float[] Pred = new float[NP * ns], Bm = new float[ns];
        public float[] Met = new float[ns], Nm = new float[ns];
        public readonly byte[] Back = new byte[nt * ns / 8 + 1];
        public readonly byte[] Path = new byte[nt + r];
    }

    [ThreadStatic] static Work? _work;

    Work Buffers()
    {
        if (_work is { } w && w.NT == NT && w.NS == NS && w.K1 == K1 && w.L == M.L) return w;
        return _work = new Work(NT, NS, K1, M.L, M.R);
    }

    // least squares on rows [a, b); returns the mean squared residual when asked.
    // Sums are taken in the order of the original, so the results are the same.
    double Fit(Work w, double[] Y, double[] pm, int nbits, int a, int b, double[]? prior, double lam, bool residual, out double[] C)
    {
        double[] A = w.A, BT = w.BT, x = w.X, padded = w.Padded;
        Array.Clear(A); Array.Clear(BT); Array.Clear(padded);
        Array.Copy(pm, 0, padded, M.L, nbits);
        x[NTAP] = 1.0;
        for (int q = a; q < b; q++)
        {
            Array.Copy(padded, q, x, 0, NTAP);
            for (int i = 0; i < K1; i++) AddScaled(A.AsSpan(i * K1, K1), x, x[i]);
            for (int p = 0; p < NP; p++) AddScaled(BT.AsSpan(p * K1, K1), x, Y[q * NP + p]);
        }
        var B = new double[K1 * NP];
        for (int i = 0; i < K1; i++) for (int p = 0; p < NP; p++) B[i * NP + p] = BT[p * K1 + i];
        if (prior is { Length: > 0 } && lam > 0)
        {
            for (int i = 0; i < K1; i++) A[i * K1 + i] += lam;
            for (int i = 0; i < K1; i++) for (int p = 0; p < NP; p++) B[i * NP + p] += lam * prior[p * K1 + i];
        }
        else
        {
            double tr = 0;
            for (int i = 0; i < K1; i++) tr += A[i * K1 + i];
            for (int i = 0; i < K1; i++) A[i * K1 + i] += 1e-6 * (tr / K1 + 1e-30);
        }
        if (!Solve(A, B, K1, NP)) Array.Fill(B, 0.0);
        C = new double[NP * K1];
        for (int i = 0; i < K1; i++) for (int p = 0; p < NP; p++) C[p * K1 + i] = B[i * NP + p];
        if (!residual) return 0;
        double r = 0; int n = 0;
        for (int q = a; q < b; q++)
        {
            Array.Copy(padded, q, x, 0, NTAP);
            for (int p = 0; p < NP; p++)
            {
                double v = 0;
                for (int k = 0; k < K1; k++) v += x[k] * C[p * K1 + k];
                double d = Y[q * NP + p] - v; r += d * d; n++;
            }
        }
        return n > 0 ? r / n : 0;
    }

    static void AddScaled(Span<double> sum, ReadOnlySpan<double> x, double scale)
    {
        int k = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            var factor = Vector256.Create(scale);
            for (; k + 4 <= sum.Length; k += 4)
                (Vector256.Create<double>(sum[k..]) + Vector256.Create(x[k..]) * factor).CopyTo(sum[k..]);
        }
        for (; k < sum.Length; k++) sum[k] += x[k] * scale;
    }

    double Viterbi(Work w, double[] Y, double[] C, byte[] bits)
    {
        int R = M.R, hs = NS >> 1;
        float[] pred = w.Pred, bm = w.Bm, met = w.Met, nm = w.Nm;
        byte[] back = w.Back;
        // The level of every state, one tap at a time from the constant.
        for (int p = 0; p < NP; p++)
        {
            double[] sum = w.Sum, next = w.Next;
            sum[0] = C[p * K1 + NTAP];
            for (int k = 0, size = 1; k < NTAP; k++, size *= 2)
            {
                double tap = C[p * K1 + k];
                for (int j = 0; j < size; j++) { next[2 * j] = sum[j] - tap; next[2 * j + 1] = sum[j] + tap; }
                (sum, next) = (next, sum);
            }
            for (int s = 0; s < NS; s++) pred[p * NS + s] = (float)sum[s];
        }
        bool vectors = Vector256.IsHardwareAccelerated && NS >= 16;
        ref float level = ref MemoryMarshal.GetArrayDataReference(pred);
        int stride = NS / 8;
        if (!vectors) Array.Clear(back);
        for (int i = 0; i < NT; i++)
        {
            float y0 = (float)Y[i * 3], y1 = (float)Y[i * 3 + 1], y2 = (float)Y[i * 3 + 2];
            int m = km[i], v = kv[i], s = 0;
            if (vectors)
            {
                Vector256<float> v0 = Vector256.Create(y0), v1 = Vector256.Create(y1), v2 = Vector256.Create(y2);
                ref float cost = ref MemoryMarshal.GetArrayDataReference(bm);
                for (; s < NS; s += 8)
                {
                    var a = v0 - Vector256.LoadUnsafe(ref level, (nuint)s);
                    var b = v1 - Vector256.LoadUnsafe(ref level, (nuint)(NS + s));
                    var c = v2 - Vector256.LoadUnsafe(ref level, (nuint)(2 * NS + s));
                    (a * a + b * b + c * c).StoreUnsafe(ref cost, (nuint)s);
                }
            }
            for (; s < NS; s++)
            {
                float a = y0 - pred[s], b = y1 - pred[NS + s], c = y2 - pred[2 * NS + s];
                bm[s] = a * a + b * b + c * c;
            }
            // Only at the two ends of the packet some bits are known.
            if (m != 0)
                for (s = 0; s < NS; s++) if ((s & m) != v) bm[s] = 1e9f;
            if (i == 0) { Array.Copy(bm, met, NS); continue; }
            int bo = i * stride;
            s = 0;
            if (vectors)
            {
                ref float from = ref MemoryMarshal.GetArrayDataReference(met);
                ref float to = ref MemoryMarshal.GetArrayDataReference(nm);
                ref float cost = ref MemoryMarshal.GetArrayDataReference(bm);
                for (; s < NS; s += 16)
                {
                    var low = Vector256.LoadUnsafe(ref from, (nuint)(s >> 1));
                    var high = Vector256.LoadUnsafe(ref from, (nuint)((s >> 1) + hs));
                    var choice = Vector256.LessThan(high, low);
                    var better = Vector256.ConditionalSelect(choice, high, low);
                    // Each pair of states comes from the same two.
                    (Vector256.Shuffle(better, Vector256.Create(0, 0, 1, 1, 2, 2, 3, 3))
                        + Vector256.LoadUnsafe(ref cost, (nuint)s)).StoreUnsafe(ref to, (nuint)s);
                    (Vector256.Shuffle(better, Vector256.Create(4, 4, 5, 5, 6, 6, 7, 7))
                        + Vector256.LoadUnsafe(ref cost, (nuint)(s + 8))).StoreUnsafe(ref to, (nuint)(s + 8));
                    back[bo + (s >> 4)] = (byte)choice.ExtractMostSignificantBits();
                }
            }
            for (; s < NS; s++)
            {
                float m0 = met[s >> 1], m1 = met[(s >> 1) | hs];
                bool ch = m1 < m0;
                nm[s] = (ch ? m1 : m0) + bm[s];
                if (ch) back[bo + (s >> 4)] |= (byte)(1 << ((s >> 1) & 7));
            }
            (met, nm) = (nm, met);
        }
        int st = 0;
        for (int q = 1; q < NS; q++) if (met[q] < met[st]) st = q;
        double best = met[st];
        byte[] o = w.Path;
        for (int i = NT - 1; i > 0; i--)
        {
            o[i + R] = (byte)(st & 1);
            bool ch = (back[i * stride + (st >> 4)] >> ((st >> 1) & 7) & 1) != 0;
            st = (st >> 1) | (ch ? 1 << (NTAP - 1) : 0);
        }
        for (int k = 0; k <= R; k++) o[k] = (byte)((st >> (R - k)) & 1);
        Array.Copy(o, bits, NT);
        return best;
    }

    static void BytesLsb(byte[] bits, int from, int nbytes, byte[] o)
    {
        for (int i = 0; i < nbytes; i++)
        {
            int v = 0;
            for (int k = 0; k < 8; k++) v |= (bits[from + i * 8 + k] & 1) << k;
            o[i] = (byte)v;
        }
    }

    /// <summary>One line; learns the prior from good packets when <paramref name="learn"/>.</summary>
    public MlseResult Decode(float[] line, double lo, double hi, double step, bool learn)
    {
        var y = Normalize(line);
        Work w = Buffers();
        double[] Y = w.Y;
        var sc = new List<(double R, double Off)>();
        double[]? prior = Prior.Length > 0 ? Prior : null;
        for (double off = lo; off < hi + 1e-9; off += step)
        {
            Sample(y, off, Y, 24); // the start is chosen on the clock run-in and framing code
            double r;
            if (prior is null) r = Fit(w, Y, prepm, 24, M.L, 24 - M.R, null, 0, residual: true, out _);
            else
            {
                r = 0;
                for (int i = 0; i < 24; i++)
                    for (int p = 0; p < NP; p++)
                    {
                        double v = 0;
                        for (int k = 0; k < K1; k++) v += PRE_X[i * K1 + k] * prior[p * K1 + k];
                        double d = Y[i * NP + p] - v; r += d * d;
                    }
                r /= 24 * NP;
            }
            sc.Add((r, off));
        }
        sc.Sort((a, b) => a.R.CompareTo(b.R));
        double best = 1e300, boff = 0;
        byte[] bbits = new byte[NT], bits = new byte[NT];
        double[] bC = Array.Empty<double>();
        var pm = new double[NT];
        for (int t = 0; t < Math.Min(M.NTop, sc.Count); t++)
        {
            double off = sc[t].Off;
            Sample(y, off, Y, NT);
            Fit(w, Y, prepm, 24, M.L, 24 - M.R, prior, 2.0, residual: false, out double[] C);
            double met = Viterbi(w, Y, C, bits);
            for (int r = 0; r < M.Refits; r++)
            {
                for (int i = 0; i < NT; i++) pm[i] = bits[i] * 2.0 - 1;
                Fit(w, Y, pm, NT, M.L, NT - M.R, null, 0, residual: false, out C);
                met = Viterbi(w, Y, C, bits);
            }
            if (met < best) { best = met; boff = off; Array.Copy(bits, bbits, NT); bC = C; }
        }
        var res = new MlseResult { Data = new byte[M.NBytes], Off = boff, Met = best / NT, C = bC };
        BytesLsb(bbits, 24, M.NBytes, res.Data);
        res.Good = M.Good?.Invoke(res.Data) ?? false;
        if (learn && res.Good) Learn(bC);
        if (M.Code is not null && bC.Length > 0)
        {
            Sample(y, boff, Y, NT);
            RefineBytes(Y, bC, bbits);
            BytesLsb(bbits, 24, M.NBytes, res.Data);
        }
        return res;
    }

    public void Learn(double[] C)
    {
        N++;
        double w = 1.0 / Math.Min(N, 200);
        if (Prior.Length == 0) Prior = (double[])C.Clone();
        else for (int i = 0; i < Prior.Length; i++) Prior[i] = (1 - w) * Prior[i] + w * C[i];
    }

    static readonly int[] HamList = Ham.Select(v => (int)v).ToArray();
    static readonly int[] ParList = Enumerable.Range(0, 256).Where(v => int.PopCount(v) % 2 == 1).ToArray();
    static readonly int[] PairList = HamList.SelectMany(x => HamList.Select(y => x | (y << 8))).ToArray();

    // bytes with a code are re-decided among valid values against the fitted channel
    void RefineBytes(double[] Y, double[] C, byte[] bits)
    {
        int L = M.L, R = M.R;
        var pm = new double[NT];
        for (int i = 0; i < NT; i++) pm[i] = bits[i] * 2.0 - 1;
        var data = new byte[M.NBytes];
        BytesLsb(bits, 24, M.NBytes, data);
        for (int b = 0; b < M.NBytes; b++)
        {
            int code = M.Code!(data, b);
            if (code == 0) continue;
            bool two = b == 0 && code == 1 && M.NBytes > 1 && M.Code(data, 1) == 1;
            int nb = two ? 2 : 1, NB = 8 * nb;
            int[] cand = two ? PairList : code == 1 ? HamList : ParList;
            int b0 = 24 + b * 8, lo = Math.Max(0, b0 - R), hi = Math.Min(NT, b0 + NB + L);
            var fixedY = new double[(hi - lo) * NP];
            for (int i = lo; i < hi; i++)
                for (int p = 0; p < NP; p++)
                {
                    double v = C[p * K1 + NTAP];
                    for (int k = 0; k < NTAP; k++)
                    {
                        int j = i - L + k;
                        if (j >= 0 && j < NT && (j < b0 || j >= b0 + NB)) v += pm[j] * C[p * K1 + k];
                    }
                    fixedY[(i - lo) * NP + p] = Y[i * NP + p] - v;
                }
            double best = 1e300;
            int bv = data[b] | (two ? data[1] << 8 : 0);
            foreach (int v in cand)
            {
                double e = 0;
                for (int i = lo; i < hi && e < best; i++)
                    for (int p = 0; p < NP; p++)
                    {
                        double d = fixedY[(i - lo) * NP + p];
                        for (int q = 0; q < NB; q++)
                        {
                            int k = b0 + q - i + L;
                            if (k >= 0 && k < NTAP) d -= (((v >> q) & 1) != 0 ? 1.0 : -1.0) * C[p * K1 + k];
                        }
                        e += d * d;
                    }
                if (e < best) { best = e; bv = v; }
            }
            for (int q = 0; q < nb; q++) data[b + q] = (byte)(bv >> (8 * q));
            for (int q = 0; q < NB; q++) { bits[b0 + q] = (byte)((bv >> q) & 1); pm[b0 + q] = bits[b0 + q] * 2.0 - 1; }
            b += nb - 1;
        }
    }

    // ------------------------------------------------------------------ WST rules
    public static int HamExact(byte b) => Array.IndexOf(Ham, b);
    public static int HamFix(byte b)
    {
        int e = HamExact(b);
        if (e >= 0) return e;
        int cand = -1, n = 0;
        for (int d = 0; d < 16; d++) if (int.PopCount(Ham[d] ^ b) == 1) { cand = d; n++; }
        return n == 1 ? cand : -1;
    }
    public static int ParBad(byte[] p) { int n = 0; for (int k = 2; k < 42; k++) n += int.PopCount(p[k]) % 2 == 0 ? 1 : 0; return n; }
    static int HdrBad(byte[] p)
    {
        int a = HamFix(p[0]), b = HamFix(p[1]), n = 0;
        if (a < 0 || b < 0 || ((a >> 3) | (b << 1)) != 0) return 0;
        for (int k = 2; k < 10; k++) n += HamFix(p[k]) < 0 ? 1 : 0;
        return n;
    }
    public static bool Confident(byte[] p) => HamExact(p[0]) >= 0 && HamExact(p[1]) >= 0 && ParBad(p) <= 1 && HdrBad(p) == 0;

    public static int WstCode(byte[] p, int i)
    {
        if (i < 2) return 1;
        int a = HamExact(p[0]), b = HamExact(p[1]);
        if (a < 0 || b < 0) return 0;
        int row = (a >> 3) | (b << 1);
        if (row == 0) return i < 10 ? 1 : 2;
        if (row <= 25) return 2;
        if (row == 27) return i < 40 ? 1 : 0;
        if (row >= 26 && row <= 29) return i == 2 ? 1 : 0;
        return 0;
    }
}
