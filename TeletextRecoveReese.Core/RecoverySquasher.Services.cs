namespace TeletextRecoveReese.Core;

// deplo-trr fork: one header profile for every service of the capture.
public static partial class RecoverySquasher
{
    private const int MaximumServices = 4;
    private const int MinimumServiceAddresses = 5;

    /// <summary>
    /// The header profiles of the services in the capture. A tape often holds
    /// recordings of more than one channel: with a single profile, the channel
    /// with most pages set the service name and every page of the others was
    /// dropped (c5_2: four minutes of CANALE5, then TELEVIDEO; CANALE5 104-118,
    /// 198, 199 and 333 were lost). The first profile is the one the upstream
    /// filter learns; the headers that do not match it make the next, as long as
    /// at least five page addresses share it and it is not the same service
    /// read worse.
    /// </summary>
    private static IReadOnlyList<IReadOnlyList<(int Offset, int Value)>> BuildServiceHeaderProfiles(
        PageStore store,
        IReadOnlyList<(int magazine, int page, int subpage)> addresses,
        RecoverySquashOptions options,
        Action<string, int, int>? reportProgress,
        CancellationToken cancellationToken)
    {
        // One vote per distinct address, as in the upstream profile.
        var headers = new List<byte[]>(addresses.Count);
        for (int index = 0; index < addresses.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var address = addresses[index];
            var candidates = store.GetInstances(address.magazine, address.page, address.subpage)
                .Select(instance => instance.Page.RawRows[0])
                .Where(raw => raw is { Length: 42 })
                .Select(raw => raw!)
                .ToList();
            if (candidates.Count > 0)
                headers.Add(BuildConsensusRow(candidates, 0, cancellationToken));
            if ((index & 0x3F) == 0 || index == addresses.Count - 1)
                reportProgress?.Invoke("Profiling service headers", index + 1, addresses.Count);
        }

        int threshold = Math.Clamp(options.MinimumHeaderSimilarityPercent, 0, 100);
        var profiles = new List<IReadOnlyList<(int Offset, int Value)>>();
        var remaining = headers;
        while (profiles.Count < MaximumServices && remaining.Count >= MinimumServiceAddresses)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var profile = ServiceHeaderProfile(remaining, cancellationToken);
            if (profile.Count < 4) break;
            var members = remaining.Where(header => HeaderSimilarity(header, profile) >= threshold).ToList();
            if (profiles.Count > 0 && (members.Count < MinimumServiceAddresses || !HasServiceName(profile)
                                       || profiles.Any(other => SameService(profile, other))))
                break;
            if (members.Count == 0) break;
            profiles.Add(profile);
            remaining = remaining.Where(header => HeaderSimilarity(header, profile) < threshold).ToList();
        }
        return profiles;
    }

    /// <summary>The stable header characters of a set of headers (as upstream:
    /// a value in at least 3 headers and 55% of the readable ones).</summary>
    private static IReadOnlyList<(int Offset, int Value)> ServiceHeaderProfile(
        IReadOnlyList<byte[]> headers,
        CancellationToken cancellationToken)
    {
        if (headers.Count < MinimumServiceAddresses) return Array.Empty<(int, int)>();
        var profile = new List<(int Offset, int Value)>();
        for (int offset = 10; offset < 42; offset++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var validValues = headers
                .Where(header => HasOddParity(header[offset]))
                .Select(header => header[offset] & 0x7F)
                .Where(value => value is >= 0x21 and <= 0x7E)
                .ToList();
            if (validValues.Count == 0) continue;
            var dominant = validValues
                .GroupBy(value => value)
                .OrderByDescending(group => group.Count())
                .First();
            if (dominant.Count() >= 3 && dominant.Count() * 100 >= validValues.Count * 55)
                profile.Add((offset, dominant.Key));
        }
        return profile;
    }

    /// <summary>Two profiles of one service: the headers a filter rejected are
    /// mostly the same service name read badly, and they must not become a
    /// second service that lets the noise pages back in. Only letters count:
    /// two services share the date and the clock (CANALE5 and TELEVIDEO both
    /// had "Ago" and the colons of the clock at the same columns).</summary>
    private static bool SameService(
        IReadOnlyList<(int Offset, int Value)> profile,
        IReadOnlyList<(int Offset, int Value)> other)
    {
        static bool Letter(int value) => value is >= 'A' and <= 'Z' or >= 'a' and <= 'z';
        var values = other.ToDictionary(item => item.Offset, item => item.Value);
        int common = 0, equal = 0;
        foreach (var (offset, value) in profile)
        {
            if (!values.TryGetValue(offset, out int otherValue) || !Letter(value) || !Letter(otherValue)) continue;
            common++;
            if (otherValue == value) equal++;
        }
        return common > 0 && equal * 10 >= common * 7;
    }

    /// <summary>A further service has a name: four letters in a row (CANALE,
    /// TELEVIDEO, TMCvideo). Headers of pages read from noise share at most
    /// scattered characters and the clock.</summary>
    private static bool HasServiceName(IReadOnlyList<(int Offset, int Value)> profile)
    {
        var letters = profile.Where(item => item.Value is >= 'A' and <= 'Z' or >= 'a' and <= 'z')
            .Select(item => item.Offset).ToHashSet();
        return letters.Any(offset => Enumerable.Range(1, 3).All(step => letters.Contains(offset + step)));
    }

    private static int HeaderSimilarity(
        byte[]? header,
        IReadOnlyList<IReadOnlyList<(int Offset, int Value)>> profiles) =>
        profiles.Count == 0 ? 0 : profiles.Max(profile => HeaderSimilarity(header, profile));
}
