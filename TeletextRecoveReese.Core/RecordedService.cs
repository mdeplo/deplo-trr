namespace TeletextRecoveReese.Core;

/// <summary>A broadcaster (on one day) found in a recording, with every stretch
/// of it, in stream order (deplo-trr fork).</summary>
public sealed class RecordedService
{
    /// <summary>The name in the page headers; empty for stretches where none can be read.</summary>
    public string Name { get; private init; } = string.Empty;
    public string Date { get; private init; } = string.Empty;
    public List<RecordingSegment> Pieces { get; } = new();
    public bool Recognised => Name.Length > 0;
    /// <summary>Decimal pages whose header shows this service.</summary>
    public int Pages { get; private set; }

    private const double SameTakeSeconds = 5;

    /// <summary>
    /// The services of a recording. The pieces cover every packet, so choosing all
    /// of them leaves nothing out. Pieces are cut by <see cref="SmartHeaderModel"/>
    /// where the header clock jumps or the name changes; those with the same name
    /// and the same day are one service.
    /// </summary>
    public static IReadOnlyList<RecordedService> Find(
        IReadOnlyList<byte[]> packets, CancellationToken cancellationToken = default)
    {
        var model = SmartHeaderModel.Build(packets, cancellationToken);
        var pieces = model.Segments();
        // The longest pieces name the services: short or damaged ones join them.
        var found = new List<(RecordingSegment Naming, List<int> Members)>();
        foreach (int index in Enumerable.Range(0, pieces.Count).OrderByDescending(index => pieces[index].Headers))
        {
            var label = pieces[index].Label;
            int known = found.FindIndex(service => label.Recognised
                ? service.Naming.Label.SameName(label) && !service.Naming.Label.OtherDay(label)
                : !service.Naming.Label.Recognised);
            if (known < 0) found.Add((pieces[index], [index]));
            else found[known].Members.Add(index);
        }

        var services = new List<RecordedService>();
        foreach (var (naming, members) in found.OrderBy(service => service.Members.Min()))
        {
            var pages = new HashSet<string>();
            var service = new RecordedService { Name = naming.ServiceName, Date = naming.ServiceDate };
            members.Sort();
            int previous = -2;
            foreach (int index in members)
            {
                int first = index == 0 ? 0 : pieces[index].FirstPacket;
                int end = index == pieces.Count - 1 ? packets.Count : pieces[index].EndPacket;
                // A jump of a few seconds is lost signal, not another piece.
                bool continues = previous == index - 1 && Math.Abs(pieces[index].JumpSeconds ?? 0) <= SameTakeSeconds;
                if (continues) first = service.Pieces[^1].FirstPacket;
                var shown = model.PagesOf(naming.Label, first, end);
                pages.UnionWith(shown);
                var piece = continues
                    ? service.Pieces[^1].Join(pieces[index], first, end, shown.Count)
                    : pieces[index].Join(pieces[index], first, end, shown.Count);
                if (continues) service.Pieces[^1] = piece; else service.Pieces.Add(piece);
                previous = index;
            }
            service.Pages = pages.Count;
            services.Add(service);
        }
        return services;
    }
}
