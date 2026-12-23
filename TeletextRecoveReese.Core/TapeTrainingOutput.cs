namespace TeletextRecoveReese.Core;

/// <summary>
/// Keeps what the last pass of a training decodes (deplo-trr fork). That pass only
/// measures the final patterns, but it is the very deconvolution the user runs next:
/// with the same settings its packets are the ones a new run would write.
/// </summary>
public sealed class TapeTrainingOutput(Stream packets, TeletextSoftCandidates.Writer? soft = null)
{
    public Stream Packets { get; } = packets;
    public TeletextSoftCandidates.Writer? Soft { get; } = soft;

    /// <summary>The settings of the last pass, with the trained table; null until it ends.</summary>
    public VbiCaptureOptions? Options { get; internal set; }
    public VbiDeconvolutionResult? Result { get; internal set; }

    /// <summary>Whether a deconvolution with <paramref name="options"/> would write these packets.</summary>
    public bool Matches(VbiCaptureOptions options) =>
        Result is not null && Options is { ParityTable: { } table } own
        && options.ParityTable is { } other && table.AsSpan().SequenceEqual(other)
        && own with { ParityTable = null } == options with { ParityTable = null };
}
