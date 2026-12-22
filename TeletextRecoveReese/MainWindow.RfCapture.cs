using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using TeletextRecoveReese.Core;

namespace TeletextRecoveReese;

// RF captures of VHS tapes (fork, see RF_CAPTURES.md): a .flac opened as a VBI capture is
// first reduced to its VBI lines, kept next to it as a .rf.vbi file.
public partial class MainWindow
{
    /// <summary>The raw VBI file to deconvolve for a chosen capture: the file itself, or
    /// the lines read from an RF capture. Null when aborted or failed.</summary>
    private async Task<string?> PrepareVbiInputAsync(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".flac", StringComparison.OrdinalIgnoreCase)) return path;

        string linesPath = VhsRfVbiExtractor.PathFor(path);
        if (!File.Exists(linesPath) || File.GetLastWriteTimeUtc(linesPath) < File.GetLastWriteTimeUtc(path))
        {
            if (!await ExtractRfVbiLinesAsync(path, linesPath)) return null;
        }
        // The dialog that follows opens on the layout of the lines just written.
        _sessionState.LastCaptureCardPresetName = VhsRfVbiExtractor.PresetName;
        return linesPath;
    }

    private async Task<bool> ExtractRfVbiLinesAsync(string path, string linesPath)
    {
        using var cancellation = new CancellationTokenSource();
        var status = new TextBlock { Text = "Reading the VBI lines…" };
        var progressBar = new ProgressBar { Minimum = 0, Maximum = 100 };
        var abortButton = new Button { Content = "Abort", Width = 90, HorizontalAlignment = HorizontalAlignment.Right };
        var dialog = new Window
        {
            Title = "Reading RF capture",
            SizeToContent = SizeToContent.WidthAndHeight,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Width = 480,
                Margin = new Thickness(18),
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = Path.GetFileName(path), FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                    status,
                    progressBar,
                    abortButton,
                },
            },
        };
        bool running = true;
        void Abort()
        {
            cancellation.Cancel();
            abortButton.IsEnabled = false;
            status.Text = "Aborting…";
        }
        abortButton.Click += (_, _) => Abort();
        dialog.Closing += (_, args) =>
        {
            if (!running) return;
            args.Cancel = true;
            Abort();
        };

        VhsRfVbiResult? result = null;
        Exception? failure = null;
        string temporary = linesPath + ".part";
        dialog.Opened += async (_, _) =>
        {
            var reporter = new Progress<double>(percent =>
            {
                if (cancellation.IsCancellationRequested) return;
                progressBar.Value = percent;
                status.Text = $"Reading the VBI lines — {percent:0}%";
            });
            try
            {
                result = await Task.Run(async () =>
                {
                    await using var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous);
                    return await VhsRfVbiExtractor.ExtractAsync(path, output, null, reporter, cancellation.Token);
                });
                if (result.Fields > 0) File.Move(temporary, linesPath, overwrite: true);
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                try { File.Delete(temporary); } catch { }
            }
            running = false;
            dialog.Close();
        };
        await dialog.ShowDialog(this);

        if (cancellation.IsCancellationRequested) return false;
        if (failure is not null)
        {
            await ShowMessageAsync("Could not read the RF capture", failure.Message);
            return false;
        }
        if (result is null || result.Fields == 0)
        {
            await ShowMessageAsync("Could not read the RF capture", "No video fields were found.");
            return false;
        }
        return true;
    }
}
