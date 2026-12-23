using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using TeletextRecoveReese.Core;

namespace TeletextRecoveReese;

/// <summary>Tape-trained deconvolution patterns (deplo-trr fork, see TapePatternTrainer).</summary>
public partial class MainWindow
{
    /// <summary>The tape-trained pattern table next to a VBI capture, if there is
    /// one and its use is enabled.</summary>
    private byte[]? LoadTapePatterns(string? capturePath)
    {
        if (capturePath is null || _sessionState.UseTapePatterns == false) return null;
        string path = TapePatternTrainer.PathFor(capturePath);
        try
        {
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static string DescribeTapePatterns(string? capturePath, byte[]? table) =>
        table is null || capturePath is null
            ? string.Empty
            : $"\nTape-trained patterns: {Path.GetFileName(TapePatternTrainer.PathFor(capturePath))}";

    private async void OnTrainTapePatternsClicked(object? sender, RoutedEventArgs e)
    {
        var files = await OpenFilePickerRememberingFolderAsync(new FilePickerOpenOptions
        {
            Title = "Train tape patterns: select the raw VBI capture",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Raw VBI captures") { Patterns = new[] { "*.vbi", "*.tbc", "*.flac" } },
                FilePickerFileTypes.All,
            },
        });
        if (files.Count == 0) return;
        if (!files[0].Path.IsFile)
        {
            await ShowMessageAsync("Train tape patterns", "Training requires a local file.");
            return;
        }
        if (await PrepareVbiInputAsync(files[0].Path.LocalPath) is not { } capturePath) return;

        var selection = await ShowVbiPresetSelectionAsync();
        if (selection is null) return;
        CaptureCardPreset preset = selection.Value.Preset;

        bool squashOpen = _squashPackets.Count > 0;
        var useOwnRecovery = new RadioButton
        {
            GroupName = "TapeTrainingReference",
            Content = "Recovered by deplo-trr at every pass (smart squash with word correction)",
            IsChecked = true,
        };
        var useOpenSquash = new RadioButton
        {
            GroupName = "TapeTrainingReference",
            Content = "The open squashed stream",
            IsEnabled = squashOpen,
        };
        var useFile = new RadioButton
        {
            GroupName = "TapeTrainingReference",
            Content = "A squashed .t42 file of this capture…",
        };
        var passes = new NumericUpDown { Minimum = 1, Maximum = 4, Value = 2, Increment = 1, FormatString = "0", Width = 120 };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGray };
        var progressBar = new ProgressBar { Minimum = 0, Maximum = 100, IsVisible = false };
        var startButton = new Button { Content = "Train", Width = 90, IsDefault = true };
        var cancelButton = new Button { Content = "Cancel", Width = 90 };
        var dialog = new Window
        {
            Title = "Train tape patterns",
            Width = 560,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(22),
                Spacing = 10,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"Capture: {Path.GetFileName(capturePath)}  ({preset.Name})",
                        FontWeight = FontWeight.SemiBold,
                        TextWrapping = TextWrapping.Wrap,
                    },
                    new TextBlock
                    {
                        Text = "The recovered text of this capture is used as truth: every reception that resembles it teaches the deconvolution how this tape distorts each character. By default deplo-trr recovers it itself at every pass, with the smart squash and word correction, so each pass learns from a better text. Training always uses the MLSE decoders; their check box only applies to the deconvolution.",
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = Brushes.LightGray,
                    },
                    new TextBlock { Text = "Recovered text", FontWeight = FontWeight.SemiBold },
                    useOwnRecovery,
                    useOpenSquash,
                    useFile,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 10,
                        Children =
                        {
                            new TextBlock { Text = "Training passes (each a full deconvolution)", VerticalAlignment = VerticalAlignment.Center },
                            passes,
                        },
                    },
                    progressBar,
                    status,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancelButton, startButton },
                    },
                },
            },
        };

        CancellationTokenSource? cancellation = null;
        bool running = false;
        string? savedPatterns = null;
        ReadyDeconvolution? ready = null;
        string[] report = [];
        cancelButton.Click += (_, _) =>
        {
            if (running) cancellation?.Cancel();
            else dialog.Close();
        };
        dialog.Closing += (_, args) =>
        {
            if (running) { args.Cancel = true; cancellation?.Cancel(); }
        };
        startButton.Click += async (_, _) =>
        {
            List<byte[]>? labels = null;
            if (useOwnRecovery.IsChecked == true)
            {
            }
            else if (useOpenSquash.IsChecked == true)
            {
                labels = _squashPackets.Select(packet => (byte[])packet.Clone()).ToList();
            }
            else
            {
                var labelFiles = await OpenFilePickerRememberingFolderAsync(dialog.StorageProvider, new FilePickerOpenOptions
                {
                    Title = "Select the squashed stream of this capture",
                    AllowMultiple = false,
                    FileTypeFilter = new[]
                    {
                        new FilePickerFileType("Raw Teletext packet stream") { Patterns = new[] { "*.t42" } },
                        FilePickerFileTypes.All,
                    },
                });
                if (labelFiles.Count == 0 || !labelFiles[0].Path.IsFile) return;
                byte[] data = await File.ReadAllBytesAsync(labelFiles[0].Path.LocalPath);
                labels = Enumerable.Range(0, data.Length / 42).Select(index => data.AsSpan(index * 42, 42).ToArray()).ToList();
            }
            if (labels is { Count: 0 })
            {
                status.Text = "The recovered stream is empty.";
                return;
            }

            int passCount = (int)(passes.Value ?? 2);
            var options = new VbiCaptureOptions(
                preset.Name, preset.SampleRate, preset.LineLength, preset.LineStart,
                preset.LineStartEnd, preset.SampleType == "UInt16", preset.FieldLines,
                preset.FieldRangeStart, preset.FieldRangeEnd,
                preset.StandardDeviationThreshold,
                preset.SignalLevelThreshold, preset.CriFcRangeThreshold,
                preset.CriFcConfidenceThreshold,
                ExtraRoll: _sessionState.VbiExtraRoll ?? 0,
                TapeFormat: _sessionState.VbiTapeFormat ?? VbiTapeFormat.Vhs,
                EqualizeLineLevels: _sessionState.VbiEqualizeLineLevels ?? false,
                Level15: _sessionState.Level15Mode == true); // the trainer always adds the MLSE decoder

            running = true;
            cancellation = new CancellationTokenSource();
            startButton.IsEnabled = useOwnRecovery.IsEnabled = useOpenSquash.IsEnabled = useFile.IsEnabled = passes.IsEnabled = false;
            progressBar.IsVisible = true;
            status.Text = "Starting…";
            try
            {
                Stream OpenCapture() => new FileStream(capturePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                    1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
                void Report(int pass, VbiDeconvolutionProgress progress) => Dispatcher.UIThread.Post(() =>
                {
                    progressBar.Value = progress.Percent;
                    status.Text = pass <= passCount
                        ? $"Pass {pass} of {passCount}: {progress.Percent:F0}%"
                        : $"Measuring the trained patterns: {progress.Percent:F0}%";
                });
                var squashOptions = new RecoverySquashOptions
                {
                    UseLearnedConfusions = true,
                    GroupByContent = true,
                    CorrectWords = true,
                    Level15 = _sessionState.Level15Mode == true,
                };
                // The last pass is the deconvolution that comes next, unless its
                // settings would differ: keep what it reads.
                bool keepLastPass = _sessionState.VbiMlse == true && _sessionState.UseTapePatterns != false
                    && _sessionState.VbiDecodingMethod != VbiDecodingMethod.Mlse && !selection.Value.AdvancedMode;
                if (ready is not null) await ready.DisposeAsync(); // an attempt that failed
                ready = null;
                if (keepLastPass) ready = new ReadyDeconvolution(_sessionState.WriteSoftCandidates ?? true);
                TapeTrainingOutput? lastPass = ready?.Output;
                var (table, results) = labels is null
                    ? await Task.Run(() => TapePatternTrainer.TrainOnOwnRecoveryAsync(
                        OpenCapture, options, squashOptions, passCount, Report, cancellation.Token, lastPass))
                    : await Task.Run(() => TapePatternTrainer.TrainAsync(
                        OpenCapture, options, labels, passCount, Report, cancellation.Token, lastPass));
                if (ready is not null) await ready.CloseAsync();
                string patternsPath = TapePatternTrainer.PathFor(capturePath);
                await File.WriteAllBytesAsync(patternsPath, table);
                report = results.Select(result =>
                    $"{(result.Pass <= passCount ? $"Before pass {result.Pass}" : "Trained patterns")}: "
                    + $"{result.AgreementBefore:P1} of characters read as recovered "
                    + $"({result.LabelledRows:N0} rows, {result.PatternsUpdated:N0} patterns)").ToArray();
                savedPatterns = patternsPath;
                running = false;
                dialog.Close();
            }
            catch (OperationCanceledException)
            {
                running = false;
                dialog.Close();
            }
            catch (Exception ex)
            {
                running = false;
                status.Text = ex.Message;
                progressBar.IsVisible = false;
                startButton.IsEnabled = passes.IsEnabled = useFile.IsEnabled = useOwnRecovery.IsEnabled = true;
                useOpenSquash.IsEnabled = squashOpen;
            }
        };
        try
        {
            await dialog.ShowDialog(this);

            // Training usually comes right before a deconvolution: go on with the same settings.
            if (savedPatterns is not null && await OfferDeconvolutionAfterTrainingAsync(savedPatterns, report))
                await DeconvolveVbiCaptureAsync(capturePath, preset, selection.Value.AdvancedMode, ready);
        }
        finally
        {
            if (ready is not null) await ready.DisposeAsync();
        }
    }

    /// <summary>The packets of the last training pass in temporary files, which the
    /// deconvolution that follows takes over instead of reading the capture again.</summary>
    private sealed class ReadyDeconvolution : IAsyncDisposable
    {
        private readonly FileStream _packets;
        private readonly FileStream? _softFile;
        private readonly TeletextSoftCandidates.Writer? _soft;
        private bool _closed;

        public ReadyDeconvolution(bool writeSoft)
        {
            PacketsPath = Path.Combine(Path.GetTempPath(), $"TeletextRecoveReese-{Guid.NewGuid():N}.t42");
            _packets = new FileStream(PacketsPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous);
            if (writeSoft)
            {
                _softFile = new FileStream(TeletextSoftCandidates.PathFor(PacketsPath), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous);
                _soft = new TeletextSoftCandidates.Writer(_softFile);
            }
            Output = new TapeTrainingOutput(_packets, _soft);
        }

        public string PacketsPath { get; }
        public TapeTrainingOutput Output { get; }

        public async Task CloseAsync()
        {
            if (_closed) return;
            _closed = true;
            if (_soft is not null) await _soft.DisposeAsync();
            if (_softFile is not null) await _softFile.DisposeAsync();
            await _packets.DisposeAsync();
        }

        public async ValueTask DisposeAsync()
        {
            try { await CloseAsync(); } catch (IOException) { }
            foreach (string path in new[] { PacketsPath, TeletextSoftCandidates.PathFor(PacketsPath) })
                try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Shows the result of a training and asks whether to deconvolve the capture
    /// with it. With the use of trained patterns turned off it only says so.</summary>
    private async Task<bool> OfferDeconvolutionAfterTrainingAsync(string patternsPath, string[] report)
    {
        bool usable = _sessionState.UseTapePatterns != false, deconvolve = false;
        var deconvolveButton = new Button { Content = "Deconvolve", MinWidth = 105, IsDefault = true, IsVisible = usable };
        var closeButton = new Button { Content = usable ? "Not now" : "Close", MinWidth = 90, IsCancel = true };
        var text = new StackPanel { Spacing = 4 };
        foreach (string line in report)
            text.Children.Add(new TextBlock { Text = line, TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGray });
        var dialog = new Window
        {
            Title = "Train tape patterns",
            Width = 560,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(22),
                Spacing = 14,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"Saved {Path.GetFileName(patternsPath)} next to the capture.",
                        FontWeight = FontWeight.SemiBold,
                        TextWrapping = TextWrapping.Wrap,
                    },
                    text,
                    new TextBlock
                    {
                        Text = usable
                            ? "Deconvolve the capture now with the trained patterns and the same settings?"
                            : "To use them, turn on \"Use tape-trained patterns\" in the preferences and deconvolve the capture again.",
                        TextWrapping = TextWrapping.Wrap,
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { closeButton, deconvolveButton },
                    },
                },
            },
        };
        closeButton.Click += (_, _) => dialog.Close();
        deconvolveButton.Click += (_, _) => { deconvolve = true; dialog.Close(); };
        await dialog.ShowDialog(this);
        return deconvolve;
    }

    private void OnNativeTrainTapePatternsClicked(object? sender, EventArgs e) =>
        OnTrainTapePatternsClicked(sender, new RoutedEventArgs());
}
