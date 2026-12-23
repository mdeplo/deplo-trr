using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using TeletextRecoveReese.Core;

namespace TeletextRecoveReese;

/// <summary>The services of a recording in the squash dialog (deplo-trr fork):
/// which to keep, down to the single pieces, and one squash or several.</summary>
internal sealed class ServiceChoice
{
    private readonly List<(RecordingSegment Piece, CheckBox Box)[]> _services = new();
    private readonly RadioButton _separate = new() { Content = "One squash for each service", IsChecked = true };
    private readonly RadioButton _together = new() { Content = "One squash with the chosen services" };
    private bool _updating;

    public StackPanel Panel { get; } = new() { Spacing = 6 };
    private event Action? Changed;

    public ServiceChoice(IReadOnlyList<RecordedService> services)
    {
        Panel.Children.Add(new TextBlock
        {
            Text = "Services in the recording",
            FontWeight = FontWeight.SemiBold,
            FontSize = 16,
        });
        foreach (var service in services) Add(service);
        ToolTip.SetTip(_separate, "The first opens in the squash pane; every one is saved beside the capture.");
        ToolTip.SetTip(_together, "Pages with the same number on two services become different subpages.");
        Panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 20,
            Margin = new Thickness(0, 4, 0, 6),
            Children = { _separate, _together },
        });
        Changed += UpdateMode;
        UpdateMode();
    }

    private void Add(RecordedService service)
    {
        var whole = new CheckBox { IsChecked = service.Recognised, IsThreeState = false };
        whole.Content = service.Recognised ? $"{service.Name}   {service.Date}".TrimEnd() : "Unrecognised";
        var pieces = service.Pieces.Select(piece =>
            (Piece: piece, Box: new CheckBox { Content = Times(piece), IsChecked = service.Recognised })).ToArray();
        _services.Add(pieces);
        Panel.Children.Add(Row(whole, 0, service.Pieces.Count == 1 ? Times(service.Pieces[0]) : string.Empty, service.Pages));
        whole.IsCheckedChanged += (_, _) =>
        {
            if (_updating || whole.IsChecked is not { } on) return;
            _updating = true;
            foreach (var (_, box) in pieces) box.IsChecked = on;
            _updating = false;
            Changed?.Invoke();
        };
        foreach (var (piece, box) in pieces)
        {
            if (pieces.Length > 1) Panel.Children.Add(Row(box, 28, string.Empty, piece.Pages));
            box.IsCheckedChanged += (_, _) =>
            {
                if (_updating) return;
                _updating = true;
                int chosen = pieces.Count(item => item.Box.IsChecked == true);
                whole.IsChecked = chosen == 0 ? false : chosen == pieces.Length ? true : null;
                _updating = false;
                Changed?.Invoke();
            };
        }
    }

    private static Grid Row(CheckBox box, double indent, string times, int pages)
    {
        box.Margin = new Thickness(indent, 0, 0, 0);
        return new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,190,90"),
            Children =
            {
                box,
                new TextBlock { [Grid.ColumnProperty] = 1, Text = times, VerticalAlignment = VerticalAlignment.Center },
                new TextBlock
                {
                    [Grid.ColumnProperty] = 2,
                    Text = pages > 0 ? $"{pages} pages" : string.Empty,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            },
        };
    }

    private static string Times(RecordingSegment piece) =>
        piece.Start is { } start && piece.End is { } end
            ? $"{start:hh\\:mm\\:ss} - {end:hh\\:mm\\:ss}"
            : "no clock";

    /// <summary>One squash or several only matters with two services or more.</summary>
    private void UpdateMode() => _separate.IsEnabled = _together.IsEnabled = Chosen().Count > 1;

    /// <summary>Enable <paramref name="button"/> only while something is chosen.</summary>
    public void EnableWithChoice(Button button) => Changed += () => button.IsEnabled = Chosen().Count > 0;

    /// <summary>Packet ranges of every service with at least a piece chosen.</summary>
    public IReadOnlyList<IReadOnlyList<(int First, int End)>> Chosen() => _services
        .Select(service => (IReadOnlyList<(int, int)>)service.Where(item => item.Box.IsChecked == true)
            .Select(item => (item.Piece.FirstPacket, item.Piece.EndPacket)).ToList())
        .Where(ranges => ranges.Count > 0)
        .ToList();

    /// <summary>The squash of every chosen service, or a single one of all.</summary>
    public async Task<IReadOnlyList<IReadOnlyList<byte[]>>> SquashAsync(
        IReadOnlyList<byte[]> packets,
        RecoverySquashOptions options,
        Action<string, int, int> report,
        CancellationToken cancellationToken)
    {
        var chosen = Chosen();
        bool separate = _separate.IsChecked == true;
        return await Task.Run<IReadOnlyList<IReadOnlyList<byte[]>>>(() =>
        {
            var squashes = RecoverySquasher.BuildSeparately(packets, chosen, options, report, cancellationToken);
            return separate ? squashes : [RecoverySquasher.Combine(squashes)];
        }, cancellationToken);
    }
}
