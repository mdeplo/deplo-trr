namespace TeletextRecoveReese.Core;

/// <summary>
/// One packet from three independent readings of the same line (deplo-trr fork):
/// the trained patterns, <see cref="TeletextMlse"/> (channel learnt from the
/// recording) and <see cref="MlseTeletextDecoder"/> (channel fitted to the line,
/// upstream 0.9.6). Their mistakes differ, so where both MLSE readings agree on a
/// byte they win; otherwise the patterns, the most reliable alone on damaged
/// tapes, keep it.
/// </summary>
public static class VbiPacketVote
{
    /// <param name="patterns">Packet of the pattern matcher; not modified.</param>
    /// <param name="learnt">Packet of <see cref="TeletextMlse"/>.</param>
    /// <param name="adaptive">Reads the line with <see cref="MlseTeletextDecoder"/>;
    /// called only when the first two readings differ, as it cannot matter otherwise.</param>
    /// <param name="softRecord">Soft record of the patterns' packet: bytes that
    /// change lose their candidates, which belong to the discarded reading.</param>
    public static byte[] Combine(byte[] patterns, byte[] learnt, Func<byte[]> adaptive, byte[]? softRecord)
    {
        if (learnt.Length != patterns.Length || patterns.AsSpan().SequenceEqual(learnt)) return patterns;
        byte[] third = adaptive();
        if (third.Length != patterns.Length) return patterns;
        var packet = (byte[])patterns.Clone();
        for (int i = 0; i < packet.Length; i++)
        {
            if (learnt[i] != third[i] || learnt[i] == patterns[i]) continue;
            packet[i] = learnt[i];
            softRecord?.AsSpan(i * 4, 4).Clear();
        }
        // Another row: none of the candidates belongs to it.
        if (softRecord is not null && !packet.AsSpan(0, 2).SequenceEqual(patterns.AsSpan(0, 2)))
            Array.Clear(softRecord);
        return packet;
    }
}
