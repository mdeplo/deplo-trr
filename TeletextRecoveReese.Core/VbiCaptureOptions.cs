namespace TeletextRecoveReese.Core;

/// <summary>Recording format whose trained vhs-teletext pattern tables are used.</summary>
// Values are stored in the session state, so existing ones must not change.
public enum VbiTapeFormat
{
    Vhs = 0,
    Betamax = 1,
    Grundig2x4 = 2,
    // Trained from a VHS RF capture decoded by vhs-decode/OxideRF (VBI-only TBC).
    VhsRf = 3,
    // Trained from our own composite-video VHS captures.
    VhsComposite = 4,
}

/// <summary>How the bits of a detected Teletext line are read.</summary>
// Values are stored in the session state, so existing ones must not change.
public enum VbiDecodingMethod
{
    /// <summary>The trained pattern tables of the selected tape format, on OpenCL.</summary>
    PatternMatching = 0,
    /// <summary>Sequence estimation with a channel model fitted to every line, on the CPU.</summary>
    Mlse = 1,
}

public sealed record VbiCaptureOptions(
    string Name,
    double SampleRate,
    int LineLength,
    int LineStart,
    int LineStartEnd,
    bool IsUInt16,
    int FieldLines,
    int FieldRangeStart,
    int FieldRangeEnd,
    float StandardDeviationThreshold = 14,
    float SignalLevelThreshold = 64,
    float CriFcRangeThreshold = 28,
    double CriFcConfidenceThreshold = 0.20,
    bool KeepEmptyPackets = false,
    // Samples after resampling to eight samples per bit, matching vhs-teletext.
    int ExtraRoll = 0,
    VbiTapeFormat TapeFormat = VbiTapeFormat.Vhs,
    // Amplify weak lines to the level of the strongest recent lines before detection.
    bool EqualizeLineLevels = false,
    // Teletext Level 1.5 service: never decode double width or double size (see TeletextLevel15).
    bool Level15 = false,
    // A pattern table for displayable characters replacing the bundled parity
    // table of the tape format, e.g. one trained on this tape (fork).
    byte[]? ParityTable = null,
    // Pattern matching only: read every line also with two MLSE decoders and let
    // the three readings vote (fork, see VbiPacketVote).
    bool Mlse = false,
    VbiDecodingMethod DecodingMethod = VbiDecodingMethod.PatternMatching);

public readonly record struct VbiDeconvolutionProgress(
    long ProcessedLines,
    long TotalLines,
    long TeletextLines,
    long PacketsWritten,
    double CaptureFramesPerSecond = 0)
{
    public double Percent => TotalLines <= 0 ? 0 : ProcessedLines * 100.0 / TotalLines;
}

public sealed record VbiDeconvolutionResult(
    long ProcessedLines,
    long TeletextLines,
    long PacketsWritten,
    string OpenClDevice);

public readonly record struct VbiLineTiming(
    int StartSample,
    int EndSample,
    bool PllAdjusted);

public interface IVbiDecodedPacketProgress : IProgress<IReadOnlyList<byte[]>>
{
    bool IsEnabled { get; }
}

/// <summary>Receives every decoded packet synchronously, in capture order, with the
/// index of the selected VBI line it was decoded from (counted from zero).</summary>
public interface IVbiPacketObserver
{
    void OnPacket(long lineIndex, byte[] packet);
}

/// <summary>A packet observer that also receives the resampled bits the packet
/// was decoded from (one value per bit, as matched against the patterns), e.g.
/// to train tape-specific patterns (deplo-trr fork).</summary>
public interface IVbiPacketBitsObserver : IVbiPacketObserver
{
    void OnPacketBits(long lineIndex, byte[] packet, float[] bits);
}

/// <summary>A packet observer that also receives the line around the packet at
/// eight samples per bit, before the samples of each bit are averaged; the
/// first bit of the clock run-in starts at sample
/// <c>VbiDeconvolutionEngine.OversampledMargin</c> (64). For decoders that read
/// the signal themselves, e.g. MLSE (deplo-trr fork).</summary>
public interface IVbiPacketSamplesObserver : IVbiPacketObserver
{
    void OnPacketSamples(long lineIndex, byte[] packet, float[] samples);
}

public interface IVbiDeconvolutionControl
{
    bool Enabled { get; }
    bool GetLineDecodingEnabled(int fieldLine);
    int GetClockSearchOffset(int fieldLine);
    double GetManualPacketSpanSamples(int fieldLine);
}
