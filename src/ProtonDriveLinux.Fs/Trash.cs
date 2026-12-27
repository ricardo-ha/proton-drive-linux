using System.Globalization;
using System.Text;

namespace ProtonDriveLinux.Fs;

/// <summary>The freedesktop.org trash, the same one used by Dolphin, Nautilus and gio.</summary>
public static class Trash
{
    public static void Move(string path, string? homeTrash = null)
    {
        path = Path.GetFullPath(path);
        homeTrash ??= Path.Combine(
            Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } x ? x
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local/share"),
            "Trash");

        if (TryMove(path, homeTrash, path)) return;

        // Different file system: the trash lives at the root of that mount.
        var top = FindMountRoot(path);
        var topTrash = Path.Combine(top, $".Trash-{Native.getuid()}");
        if (!TryMove(path, topTrash, Path.GetRelativePath(top, path)))
            throw new IOException("Could not move the item to the trash; it has not been deleted.");
    }

    private static bool TryMove(string path, string trash, string recordedPath)
    {
        var files = Path.Combine(trash, "files");
        var info = Path.Combine(trash, "info");
        Directory.CreateDirectory(files, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Directory.CreateDirectory(info, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var name = Path.GetFileName(path);
        for (var i = 1; ; i++)
        {
            var candidate = i == 1 ? name : $"{Path.GetFileNameWithoutExtension(name)}.{i}{Path.GetExtension(name)}";
            var infoPath = Path.Combine(info, candidate + ".trashinfo");
            try
            {
                using var stream = new FileStream(infoPath, FileMode.CreateNew, FileAccess.Write);
                var escaped = string.Join('/', recordedPath.Split('/').Select(Uri.EscapeDataString));
                var date = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
                stream.Write(Encoding.UTF8.GetBytes($"[Trash Info]\nPath={escaped}\nDeletionDate={date}\n"));
            }
            catch (IOException) when (File.Exists(infoPath))
            {
                continue;
            }

            var error = Native.TryRename(path, Path.Combine(files, candidate), Native.RenameNoReplace);
            if (error == 0) return true;

            File.Delete(infoPath);
            if (error == Native.EEXIST) continue;
            if (error == Native.EXDEV) return false;
            throw Native.Error(error, path);
        }
    }

    private static string FindMountRoot(string path)
    {
        var current = Path.GetDirectoryName(path)!;
        var device = Native.GetStat(current).Device;
        while (Path.GetDirectoryName(current) is { } parent && Native.GetStat(parent).Device == device) current = parent;
        return current;
    }
}
