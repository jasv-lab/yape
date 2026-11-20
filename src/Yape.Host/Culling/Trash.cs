using System.Globalization;

namespace Yape.Host.Culling;

/// <summary>
/// Moves a file to the desktop's trash, never deletes it outright (docs/design.md §11, the one unavoidably
/// OS-specific piece of culling): the Recycle Bin on Windows, the freedesktop.org Trash on Linux.
/// </summary>
public static class Trash
{
    public static void Move(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            return;
        }
        MoveToFreedesktopTrash(path);
    }

    /// <summary>
    /// The Trash spec (home trash only): the file goes to Trash/files, a .trashinfo with its original path
    /// and the date goes to Trash/info, so the file manager can put it back.
    /// </summary>
    static void MoveToFreedesktopTrash(string path)
    {
        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } x
            ? x
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        var files = Directory.CreateDirectory(Path.Combine(dataHome, "Trash", "files")).FullName;
        var info = Directory.CreateDirectory(Path.Combine(dataHome, "Trash", "info")).FullName;

        var name = Path.GetFileName(path);
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (var n = 1; File.Exists(Path.Combine(files, name)) || File.Exists(Path.Combine(info, name + ".trashinfo")); n++)
            name = $"{stem}.{n}{ext}";

        File.WriteAllText(Path.Combine(info, name + ".trashinfo"),
            $"[Trash Info]\nPath={Uri.EscapeDataString(Path.GetFullPath(path)).Replace("%2F", "/")}\n" +
            $"DeletionDate={DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)}\n");
        File.Move(path, Path.Combine(files, name));
    }
}
