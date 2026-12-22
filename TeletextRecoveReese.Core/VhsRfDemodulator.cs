using System.Numerics;

namespace TeletextRecoveReese.Core;

/// <summary>
/// Luma demodulation of a window of a PAL VHS RF capture (fork): the default filters of
/// vhs-decode (https://github.com/oyvindln/vhs-decode, GPL-3.0) without the chroma, so
/// the lines match those of its .tbc. Every filter is a table in the frequency domain.
/// </summary>
internal sealed class VhsRfDemodulator
{
    // vhs-decode, PAL VHS SP.
    private const double Highpass = 1.32e6, Lowpass = 5.91e6, PeakFrequency = 4.3e6, PeakGain = 4, PeakBandwidth = 10e6;
    private const double RampStart = 626953, VideoLowpass = 3.4e6;
    private const double DeemphasisMiddle = 273755.82, DeemphasisGain = 13.9794, DeemphasisQ = 0.462088186;
    private const double SyncLowpass = 0.5e6;
    private const int SyncTaps = 65;
    private const double SpikeLimit = 9.6e6;

    private readonly double _rate;
    private readonly Fft _fft;
    private readonly double[] _re, _im, _re2, _im2, _demod, _spike;
    internal double[] RfFilter { get; }
    internal Complex[] VideoFilter { get; }
    internal Complex[] SyncFilter { get; }

    /// <summary>Luma in Hz of the last window.</summary>
    public double[] Video { get; }
    /// <summary>The same below 0.5 MHz, for the sync pulses.</summary>
    public double[] Sync { get; }
    public int Length { get; }

    public VhsRfDemodulator(double sampleRate, int length)
    {
        _rate = sampleRate;
        Length = length;
        _fft = new Fft(length);
        _re = new double[length]; _im = new double[length];
        _re2 = new double[length]; _im2 = new double[length];
        _demod = new double[length]; _spike = new double[length];
        Video = new double[length]; Sync = new double[length];
        RfFilter = new double[length / 2 + 1];
        VideoFilter = new Complex[length / 2 + 1];
        SyncFilter = new Complex[length / 2 + 1];
        BuildFilters();
    }

    private void BuildFilters()
    {
        int half = Length / 2;
        double nyquist = _rate / 2;
        double Warp(double frequency) => Math.Tan(Math.PI * frequency / _rate);
        double peakQ = 1 / (2 * Math.Sinh(Math.Log(2) / 2 * (PeakBandwidth / nyquist)));
        double peakA = Math.Pow(10, PeakGain / 20);
        int rampStart = (int)(RampStart / nyquist * half);

        // High shelf of the pre-emphasis (Audio EQ Cookbook); the de-emphasis is its inverse.
        double a = Math.Pow(10, DeemphasisGain / 40), w0 = 2 * Math.PI * DeemphasisMiddle / _rate;
        double cos = Math.Cos(w0), slope = 2 * Math.Sqrt(a) * Math.Sin(w0) / (2 * DeemphasisQ);
        double[] b = [a * (a + 1 + (a - 1) * cos + slope), -2 * a * (a - 1 + (a + 1) * cos), a * (a + 1 + (a - 1) * cos - slope)];
        double[] d = [a + 1 - (a - 1) * cos + slope, 2 * (a - 1 - (a + 1) * cos), a + 1 - (a - 1) * cos - slope];

        var taps = new double[SyncTaps];
        for (int i = 0; i < SyncTaps; i++)
        {
            double x = i - (SyncTaps - 1) / 2.0, cutoff = SyncLowpass / nyquist;
            taps[i] = cutoff * (x == 0 ? 1 : Math.Sin(Math.PI * cutoff * x) / (Math.PI * cutoff * x))
                * (0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (SyncTaps - 1)));
        }
        double sum = taps.Sum();

        for (int k = 0; k <= half; k++)
        {
            double tangent = k == half ? 1e9 : Math.Tan(Math.PI * k / Length);
            double low = 1 / Math.Sqrt(1 + Math.Pow(tangent / Warp(Lowpass), 40));
            double high = k == 0 ? 0 : 1 / Math.Sqrt(1 + Math.Pow(Warp(Highpass) / tangent, 24));
            var s = new Complex(0, tangent / Warp(PeakFrequency));
            double peak = ((s * s + s * (peakA / peakQ) + 1) / (s * s + s / peakQ + 1)).Magnitude;
            double ramp = k <= rampStart ? 0 : (double)(k - rampStart) / (half - 1 - rampStart);
            RfFilter[k] = low * high * peak * ramp;

            var z = Complex.FromPolarCoordinates(1, -2 * Math.PI * k / Length);
            Complex deemphasis = (d[0] + z * (d[1] + z * d[2])) / (b[0] + z * (b[1] + z * b[2]));
            double video = 1 / Math.Sqrt(1 + Math.Pow(tangent / Warp(VideoLowpass), 12));
            VideoFilter[k] = deemphasis * video;
            double sync = 0;
            for (int i = 0; i < SyncTaps; i++)
                sync += taps[i] * Math.Cos(2 * Math.PI * k * (i - (SyncTaps - 1) / 2) / (double)Length);
            SyncFilter[k] = deemphasis * (video * sync / sum);
        }
    }

    /// <summary>Demodulates a window into <see cref="Video"/> and <see cref="Sync"/>.</summary>
    public void Demodulate(ReadOnlySpan<float> samples)
    {
        int n = Length, half = n / 2;
        for (int i = 0; i < n; i++) _re[i] = samples[i];
        Array.Clear(_im);
        _fft.Transform(_re, _im, inverse: false);
        for (int k = 0; k <= half; k++) { _re[k] *= RfFilter[k]; _im[k] *= RfFilter[k]; }
        // Only positive frequencies: the inverse transform is the analytic signal.
        Array.Clear(_re, half + 1, half - 1);
        Array.Clear(_im, half + 1, half - 1);
        _fft.Transform(_re, _im, inverse: true);

        double scale = _rate / (2 * Math.PI);
        double maximum = 0;
        _demod[0] = 0;
        for (int i = 1; i < n; i++)
        {
            double angle = Math.Atan2(_im[i] * _re[i - 1] - _re[i] * _im[i - 1], _re[i] * _re[i - 1] + _im[i] * _im[i - 1]);
            if (angle < 0) angle += 2 * Math.PI;
            _demod[i] = angle * scale;
            if (i >= 20 && i < n - 20 && _demod[i] > maximum) maximum = _demod[i];
        }
        if (maximum > SpikeLimit) ReplaceSpikes(scale);

        Array.Copy(_demod, _re2, n);
        Array.Clear(_im2);
        _fft.Transform(_re2, _im2, inverse: false);
        // Two real signals in one inverse transform: video + i * sync.
        for (int k = 0; k <= half; k++)
        {
            var x = new Complex(_re2[k], _im2[k]);
            Complex v = x * VideoFilter[k], s = x * SyncFilter[k];
            _re[k] = v.Real - s.Imaginary; _im[k] = v.Imaginary + s.Real;
            if (k > 0 && k < half)
            {
                _re[n - k] = v.Real + s.Imaginary; _im[n - k] = -v.Imaginary + s.Real;
            }
        }
        _fft.Transform(_re, _im, inverse: true);
        double inverse = 1.0 / n;
        for (int i = 0; i < n; i++) { Video[i] = _re[i] * inverse; Sync[i] = _im[i] * inverse; }
    }

    /// <summary>Frequencies out of the band are lost cycles: around them the
    /// demodulation of the differentiated signal is used where it is lower.</summary>
    private void ReplaceSpikes(double scale)
    {
        int n = Length;
        double previousRe = 0, previousIm = 0;
        _spike[0] = 0;
        for (int i = 1; i < n; i++)
        {
            double re = _re[i] - _re[i - 1], im = _im[i] - _im[i - 1];
            double angle = Math.Atan2(im * previousRe - re * previousIm, re * previousRe + im * previousIm);
            if (angle < 0) angle += 2 * Math.PI;
            _spike[i] = angle * scale;
            previousRe = re; previousIm = im;
        }
        var spikes = new List<int>();
        for (int i = 0; i < n; i++) if (_demod[i] > SpikeLimit) spikes.Add(i);
        foreach (int i in spikes)
        {
            int start = Math.Max(i - 8, 0), end = Math.Min(i + 30, n - 1);
            double before = 0, after = 0;
            for (int j = start; j < end; j++)
            {
                before = Math.Max(before, _demod[j]);
                after = Math.Max(after, _spike[j]);
            }
            if (after < before) Array.Copy(_spike, start, _demod, start, end - start);
        }
    }

    /// <summary>Radix-4 Stockham transform of a power of two, without scaling.</summary>
    internal sealed class Fft
    {
        private readonly int _length;
        private readonly double[] _workRe, _workIm, _cos, _sin;

        public Fft(int length)
        {
            if (!BitOperations.IsPow2(length)) throw new ArgumentException("The length must be a power of two.", nameof(length));
            _length = length;
            _workRe = new double[length]; _workIm = new double[length];
            _cos = new double[length]; _sin = new double[length];
            for (int i = 0; i < length; i++) (_sin[i], _cos[i]) = Math.SinCos(2 * Math.PI * i / length);
        }

        public void Transform(double[] re, double[] im, bool inverse)
        {
            // The inverse transform is the forward one with the two parts swapped.
            double[] xr = inverse ? im : re, xi = inverse ? re : im, yr = _workRe, yi = _workIm;
            int n = _length, s = 1;
            while (n >= 4)
            {
                Radix4(n, s, xr, xi, yr, yi);
                (xr, yr) = (yr, xr); (xi, yi) = (yi, xi);
                n >>= 2; s <<= 2;
            }
            if (n == 2)
            {
                for (int q = 0; q < s; q++)
                {
                    double ar = xr[q], ai = xi[q], br = xr[q + s], bi = xi[q + s];
                    yr[q] = ar + br; yi[q] = ai + bi; yr[q + s] = ar - br; yi[q + s] = ai - bi;
                }
                (xr, yr) = (yr, xr); (xi, yi) = (yi, xi);
            }
            if (ReferenceEquals(xr, _workRe))
            {
                Array.Copy(xr, inverse ? im : re, _length);
                Array.Copy(xi, inverse ? re : im, _length);
            }
        }

        private void Radix4(int n, int s, double[] xr, double[] xi, double[] yr, double[] yi)
        {
            int quarter = n / 4, step = _length / n, width = Vector<double>.Count;
            for (int p = 0; p < quarter; p++)
            {
                double c1 = _cos[p * step], s1 = -_sin[p * step];
                double c2 = _cos[2 * p * step], s2 = -_sin[2 * p * step];
                double c3 = _cos[3 * p * step], s3 = -_sin[3 * p * step];
                var ar = xr.AsSpan(s * p, s); var ai = xi.AsSpan(s * p, s);
                var br = xr.AsSpan(s * (p + quarter), s); var bi = xi.AsSpan(s * (p + quarter), s);
                var cr = xr.AsSpan(s * (p + 2 * quarter), s); var ci = xi.AsSpan(s * (p + 2 * quarter), s);
                var dr = xr.AsSpan(s * (p + 3 * quarter), s); var di = xi.AsSpan(s * (p + 3 * quarter), s);
                var o0r = yr.AsSpan(4 * s * p, s); var o0i = yi.AsSpan(4 * s * p, s);
                var o1r = yr.AsSpan(4 * s * p + s, s); var o1i = yi.AsSpan(4 * s * p + s, s);
                var o2r = yr.AsSpan(4 * s * p + 2 * s, s); var o2i = yi.AsSpan(4 * s * p + 2 * s, s);
                var o3r = yr.AsSpan(4 * s * p + 3 * s, s); var o3i = yi.AsSpan(4 * s * p + 3 * s, s);
                int q = 0;
                if (s >= width)
                {
                    Vector<double> vc1 = new(c1), vs1 = new(s1), vc2 = new(c2), vs2 = new(s2), vc3 = new(c3), vs3 = new(s3);
                    for (; q + width <= s; q += width)
                    {
                        Vector<double> aR = new(ar[q..]), aI = new(ai[q..]), bR = new(br[q..]), bI = new(bi[q..]);
                        Vector<double> cR = new(cr[q..]), cI = new(ci[q..]), dR = new(dr[q..]), dI = new(di[q..]);
                        Vector<double> tR = aR + cR, tI = aI + cI, uR = aR - cR, uI = aI - cI;
                        Vector<double> vR = bR + dR, vI = bI + dI, wR = bR - dR, wI = bI - dI;
                        (tR + vR).CopyTo(o0r[q..]); (tI + vI).CopyTo(o0i[q..]);
                        Vector<double> eR = uR + wI, eI = uI - wR, fR = tR - vR, fI = tI - vI, gR = uR - wI, gI = uI + wR;
                        (eR * vc1 - eI * vs1).CopyTo(o1r[q..]); (eR * vs1 + eI * vc1).CopyTo(o1i[q..]);
                        (fR * vc2 - fI * vs2).CopyTo(o2r[q..]); (fR * vs2 + fI * vc2).CopyTo(o2i[q..]);
                        (gR * vc3 - gI * vs3).CopyTo(o3r[q..]); (gR * vs3 + gI * vc3).CopyTo(o3i[q..]);
                    }
                }
                for (; q < s; q++)
                {
                    double tR = ar[q] + cr[q], tI = ai[q] + ci[q], uR = ar[q] - cr[q], uI = ai[q] - ci[q];
                    double vR = br[q] + dr[q], vI = bi[q] + di[q], wR = br[q] - dr[q], wI = bi[q] - di[q];
                    o0r[q] = tR + vR; o0i[q] = tI + vI;
                    double eR = uR + wI, eI = uI - wR, fR = tR - vR, fI = tI - vI, gR = uR - wI, gI = uI + wR;
                    o1r[q] = eR * c1 - eI * s1; o1i[q] = eR * s1 + eI * c1;
                    o2r[q] = fR * c2 - fI * s2; o2i[q] = fR * s2 + fI * c2;
                    o3r[q] = gR * c3 - gI * s3; o3i[q] = gR * s3 + gI * c3;
                }
            }
        }
    }
}
