using System.IO.Compression;
using System.Text;

namespace TeletextRecoveReese.Core;

/// <summary>
/// Soft deconvolution data (deplo-trr fork), compatible with the "soft" files of
/// the deplo-text fork of vhs-teletext (<c>teletext deconvolve --soft</c>).
///
/// The pattern matcher compares every byte of the signal with every pattern and
/// normally keeps only the closest one. On bad tapes the right character is often
/// a close second: on a real VHS capture, when the first candidate was wrong, the
/// truth was the second one in 71% of cases and the third in 15%. A soft file
/// keeps them: aligned packet by packet with its .t42, for each of the 42 bytes,
/// second candidate, third candidate and their relative distance margins
/// (d2-d1)/d2 and (d3-d1)/d3 quantised to 0..255; zeros where there is no soft
/// data (non-text rows, empty packets). Format: gzip of a 16-byte header, then
/// 42*4 bytes per packet. Soft files can be concatenated like their .t42 files:
/// the header of every part is skipped.
/// </summary>
public sealed class TeletextSoftCandidates
{
    public const int RecordLength = 42 * 4;
    public const string Extension = ".soft";
    private static readonly byte[] Magic = [.. Encoding.ASCII.GetBytes("T42SOFT1"), 0, 0, 0, 0, 0, 0, 0, 0];

    // Probability that the 1st / 2nd / 3rd candidate is right, by relative margin
    // of the 2nd: measured by deplo-text on a real VHS capture (1.2 million characters).
    private static readonly double[] CalibrationEdges = [0, 0.02, 0.05, 0.1, 0.15, 0.2, 0.3, 0.4, 0.5, 0.7, 1.01];
    private static readonly double[,] Calibration =
    {
        { 0.590, 0.304, 0.059 }, { 0.636, 0.270, 0.055 }, { 0.704, 0.217, 0.046 }, { 0.786, 0.155, 0.033 },
        { 0.853, 0.105, 0.024 }, { 0.923, 0.053, 0.013 }, { 0.970, 0.020, 0.005 }, { 0.987, 0.007, 0.002 },
        { 0.995, 0.002, 0.001 }, { 0.997, 0.001, 0.0005 },
    };

    private readonly byte[] _records;

    private TeletextSoftCandidates(byte[] records) => _records = records;

    /// <summary>Number of packets the data covers.</summary>
    public int Count => _records.Length / RecordLength;

    /// <summary>The soft file that goes with a .t42 file: same name, .soft extension.</summary>
    public static string PathFor(string t42Path) => Path.ChangeExtension(t42Path, Extension);

    /// <summary>The soft record of one packet: 4 bytes per packet byte.</summary>
    public ReadOnlySpan<byte> Record(int packet) => _records.AsSpan(packet * RecordLength, RecordLength);

    public static TeletextSoftCandidates Read(string path)
    {
        using var stream = File.OpenRead(path);
        return Read(stream, path);
    }

    public static TeletextSoftCandidates Read(Stream stream, string name = "stream")
    {
        byte[] data;
        using (var gzip = new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true))
        using (var buffer = new MemoryStream())
        {
            gzip.CopyTo(buffer);
            data = buffer.ToArray();
        }
        if (!data.AsSpan().StartsWith(Magic))
            throw new InvalidDataException($"{name}: not a teletext soft file.");

        using var body = new MemoryStream(data.Length);
        int position = 0;
        while (position < data.Length)
        {
            if (data.AsSpan(position).StartsWith(Magic))
            {
                position += Magic.Length;
                continue;
            }
            int next = data.AsSpan(position).IndexOf(Magic);
            int end = next < 0 ? data.Length : position + next;
            end = position + (end - position) / RecordLength * RecordLength;
            body.Write(data, position, end - position);
            position = end > position ? end : next >= 0 ? position + next : data.Length;
        }
        return new TeletextSoftCandidates(body.ToArray());
    }

    /// <summary>The candidates of one byte of one reception with their
    /// probability of being the broadcast character, 7-bit values. Returns the
    /// number written, 0 when the packet has no soft data for that byte.</summary>
    public int Candidates(int packet, int offset, byte first, Span<(int Value, double Probability)> output)
    {
        if (packet < 0 || packet >= Count || offset is < 0 or >= 42) return 0;
        ReadOnlySpan<byte> record = _records.AsSpan(packet * RecordLength + offset * 4, 4);
        if (record[0] == 0 && record[1] == 0 && record[2] == 0 && record[3] == 0) return 0;
        double margin = record[2] / 255.0;
        int bin = 0;
        while (bin + 1 < CalibrationEdges.Length && CalibrationEdges[bin + 1] <= margin) bin++;
        bin = Math.Min(bin, Calibration.GetLength(0) - 1);
        int count = 0;
        output[count++] = (first & 0x7F, Calibration[bin, 0]);
        int second = record[0] & 0x7F, third = record[1] & 0x7F;
        if (second != (first & 0x7F))
            output[count++] = (second, Calibration[bin, 1]);
        if (third != (first & 0x7F) && third != second)
            output[count++] = (third, Calibration[bin, 2]);
        return count;
    }

    /// <summary>The soft record of one byte from the three best candidates
    /// (with parity) and their squared distances, as written by deplo-text.</summary>
    public static void Encode(Span<byte> record4, byte second, byte third, float d1, float d2, float d3)
    {
        static byte Margin(float best, float other) =>
            !float.IsFinite(other) || other <= 0
                ? (byte)255
                : (byte)Math.Clamp(Math.Round((other - best) / other * 255, MidpointRounding.ToEven), 0, 255);
        record4[0] = second;
        record4[1] = third;
        record4[2] = Margin(d1, d2);
        record4[3] = Margin(d1, d3);
    }

    /// <summary>Deconvolve <paramref name="count"/> displayable characters from
    /// resampled bits with the standard matcher and with the soft one: the first
    /// soft candidates must equal the standard result. Used by the regression
    /// tests; requires OpenCL.</summary>
    public static (byte[] Standard, byte[] Values, float[] Scores) MatchDisplayableCharacters(
        float[] bits, int count, VbiTapeFormat format, bool level15 = false)
    {
        using var matcher = new OpenClVhsPatternMatcher(format, level15, soft: true);
        matcher.UploadLine(bits);
        byte[] standard = matcher.MatchParity(0, count);
        var (values, scores) = matcher.MatchParitySoft(0, count);
        return (standard, values, scores);
    }

    /// <summary>Writes a soft file, one record per packet of the .t42 it goes with.</summary>
    public sealed class Writer : IDisposable, IAsyncDisposable
    {
        private static readonly byte[] Blank = new byte[RecordLength];
        private readonly GZipStream _gzip;

        public Writer(Stream output, bool leaveOpen = false)
        {
            _gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen);
            _gzip.Write(Magic);
        }

        /// <summary>The record of the next packet; null or empty for none.</summary>
        public ValueTask WriteAsync(byte[]? record, CancellationToken cancellationToken = default) =>
            _gzip.WriteAsync(record is { Length: RecordLength } ? record : Blank, cancellationToken);

        public void Write(byte[]? record) => _gzip.Write(record is { Length: RecordLength } ? record : Blank);

        public void Dispose() => _gzip.Dispose();
        public ValueTask DisposeAsync() => _gzip.DisposeAsync();
    }
}
