using System.Buffers.Binary;

namespace TeletextRecoveReese.Core;

/// <summary>
/// Teletext Level 1.5 mode (deplo-trr fork). Some broadcasters, all Italian ones
/// for instance, only ever transmitted Level 1.5 pages: there the spacing
/// attributes 0x0E (double width) and 0x0F (double size), defined from Level 2.5,
/// never occur, and a Level 1.5 decoder shows them as plain spaces. In a capture
/// of such a service they are reception errors, one bit away from 0x0C (normal
/// size) or 0x0D (double height). The mode is used by the deconvolution (those
/// two values are not candidates), by squash recovery (never emitted) and by the
/// page display (no effect, like a Level 1.5 receiver).
/// </summary>
public static class TeletextLevel15
{
    /// <summary>Process-wide display policy: when set, decoded pages ignore the
    /// double width and double size attributes.</summary>
    public static bool DisplayEnabled { get; set; }

    /// <summary>True for 0x0E (double width) and 0x0F (double size), with or
    /// without the parity bit.</summary>
    public static bool IsLevel25SizeCode(int value) => (value & 0x7F) is 0x0E or 0x0F;

    /// <summary>The Level 1.5 size attribute one bit away, with odd parity:
    /// double size becomes double height, double width becomes normal size.</summary>
    public static byte Replacement(int value) => (value & 0x7F) == 0x0F ? (byte)0x0D : (byte)0x8C;

    /// <summary>A copy of a vhs-teletext pattern table without the patterns that
    /// decode to a Level 2.5 size attribute, so the deconvolution picks the next
    /// most similar character instead. Only meaningful for the parity table, the
    /// one used for displayable characters.</summary>
    public static Stream FilterPatternTable(Stream table)
    {
        using (table)
        using (var reader = new BinaryReader(table))
        {
            byte[] header = reader.ReadBytes(14);
            if (header.Length != 14) throw new EndOfStreamException("A VBI pattern table is truncated.");
            int width = checked((int)BinaryPrimitives.ReadUInt32BigEndian(header));
            int outputWidth = checked((int)BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4)));
            int count = checked((int)BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8)));
            if (outputWidth != 1) throw new InvalidDataException("Unsupported VBI pattern output width.");
            byte[] patterns = reader.ReadBytes(checked(width * count));
            byte[] values = reader.ReadBytes(count);
            if (patterns.Length != width * count || values.Length != count)
                throw new EndOfStreamException("A VBI pattern table is truncated.");

            int kept = values.Count(value => !IsLevel25SizeCode(value));
            var output = new MemoryStream(14 + kept * (width + 1));
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(8), (uint)kept);
            output.Write(header);
            for (int index = 0; index < count; index++)
                if (!IsLevel25SizeCode(values[index]))
                    output.Write(patterns, index * width, width);
            foreach (byte value in values)
                if (!IsLevel25SizeCode(value))
                    output.WriteByte(value);
            output.Position = 0;
            return output;
        }
    }

    /// <summary>Deconvolve <paramref name="count"/> displayable characters from
    /// resampled bits (eight samples per bit) with the parity table of a tape
    /// format. Used by the regression tests; requires OpenCL.</summary>
    public static byte[] MatchDisplayableCharacters(float[] bits, int count, VbiTapeFormat format, bool level15,
        byte[]? parityTable = null, int inputOffset = 0)
    {
        using var matcher = new OpenClVhsPatternMatcher(format, level15, parityTable: parityTable);
        matcher.UploadLine(bits);
        return matcher.MatchParity(inputOffset, count);
    }
}
