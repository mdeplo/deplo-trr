namespace TeletextRecoveReese.Core;

/// <summary>
/// Level 1.5 recovery (<see cref="RecoverySquashOptions.Level15"/>): a recovered
/// row never contains the Level 2.5 size attributes, see <see cref="TeletextLevel15"/>.
/// </summary>
public static partial class RecoverySquasher
{
    /// <summary>Replace every double width or double size attribute of a
    /// recovered row. With the learned confusions, the most likely Level 1.5
    /// character given all readings of that position; otherwise the most voted
    /// other reading; when every reception has a Level 2.5 size, the size
    /// attribute one bit away (double height or normal size).</summary>
    private static void ApplyLevel15(
        byte[] recovered,
        IReadOnlyList<byte[]> candidates,
        int row,
        SmartConfusionModel? model)
    {
        int payloadStart = row == 0 ? 10 : 2;
        var votes = new double[128];
        for (int offset = payloadStart; offset < 42; offset++)
        {
            if (!TeletextLevel15.IsLevel25SizeCode(recovered[offset])) continue;
            double total = SmartConfusionModel.FillVotes(votes, candidates, offset);
            int chosen = -1;
            if (model is not null)
            {
                double best = double.NegativeInfinity;
                for (int value = 0; value < 128; value++)
                {
                    if (TeletextLevel15.IsLevel25SizeCode(value)) continue;
                    double score = model.LogPrior(value) + model.LogLikelihood(value, votes, total);
                    if (score > best) { best = score; chosen = value; }
                }
            }
            else
            {
                for (int value = 0; value < 128; value++)
                {
                    if (TeletextLevel15.IsLevel25SizeCode(value) || votes[value] <= 0) continue;
                    if (chosen < 0 || votes[value] > votes[chosen]) chosen = value;
                }
            }
            recovered[offset] = chosen >= 0
                ? WithOddParity((byte)chosen)
                : TeletextLevel15.Replacement(recovered[offset]);
        }
    }
}
