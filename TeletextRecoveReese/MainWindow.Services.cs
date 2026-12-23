using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using TeletextRecoveReese.Core;

namespace TeletextRecoveReese;

// deplo-trr fork: separate the broadcasters of a recording (SERVICE_SEPARATION.md).
public partial class MainWindow
{
    /// <summary>The choice to show in the squash dialog, or null when the
    /// recording holds a single service.</summary>
    private async Task<ServiceChoice?> FindServicesAsync(IReadOnlyList<byte[]> packets)
    {
        Cursor? cursor = Cursor;
        Cursor = new Cursor(StandardCursorType.Wait);
        try
        {
            var services = await Task.Run(() => RecordedService.Find(packets));
            return services.Count(service => service.Recognised) > 1 ? new ServiceChoice(services) : null;
        }
        catch (Exception)
        {
            return null; // the squash works without the list
        }
        finally
        {
            Cursor = cursor;
        }
    }

    /// <summary>Save the squash of every service beside the capture; the first,
    /// already in the squash pane, becomes that file.</summary>
    private async Task SaveServiceSquashesAsync(IReadOnlyList<IReadOnlyList<byte[]>> squashes)
    {
        string? folder = Path.IsPathRooted(_broadcastFilePath) ? Path.GetDirectoryName(_broadcastFilePath) : null;
        var saved = new List<string>();
        string? failure = null;
        if (folder is not null)
        {
            try { saved = await WriteAsync(folder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failure = ex.Message; }
        }
        if (saved.Count == 0)
        {
            var folders = await OpenFolderPickerRememberingFolderAsync(new FolderPickerOpenOptions
            {
                Title = "Choose the folder for the squash of each service",
            });
            if (folders.Count == 0 || !folders[0].Path.IsFile)
            {
                await ShowMessageAsync("Services in the recording",
                    "The squashes were not saved. Only the first service is open in the squash pane."
                    + (failure is null ? string.Empty : $"\n{failure}"));
                return;
            }
            saved = await WriteAsync(folders[0].Path.LocalPath);
        }

        _squashFilePath = saved[0];
        UpdateSquashFileFooter();
        MarkHistoriesSaved();
        SetSquashDirty(false);
        await ShowMessageAsync("Services in the recording",
            $"Saved squashes: {saved.Count}\n{string.Join('\n', saved.Select(Path.GetFileName))}");

        async Task<List<string>> WriteAsync(string target)
        {
            var paths = new List<string>();
            foreach (var squash in squashes.Where(squash => squash.Count > 0))
            {
                string name = SuggestedTeletextFileName(
                    AnalyzeTeletextStreamIdentity(squash), $"squashed-{paths.Count + 1}.t42", "Squashed");
                string path = Path.Combine(target, name);
                // CreateNew: a squash the user already has is never replaced.
                for (int copy = 2; File.Exists(path); copy++)
                    path = Path.Combine(target, $"{Path.GetFileNameWithoutExtension(name)} ({copy}).t42");
                await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                foreach (byte[] packet in squash) await stream.WriteAsync(packet);
                paths.Add(path);
            }
            return paths;
        }
    }
}
