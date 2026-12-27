using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ProtonDriveLinux.Fs;

/// <summary>Metadata of an object, read in one go and without following symbolic links.</summary>
public readonly record struct Stat(long Inode, ulong Device, uint Mode, long Size, long BlockBytes, DateTime LastWriteTimeUtc, DateTime CreationTimeUtc)
{
    public bool IsDirectory => (Mode & 0xF000) == 0x4000;
    public bool IsRegular => (Mode & 0xF000) == 0x8000;
    public bool IsSymlink => (Mode & 0xF000) == 0xA000;
}

public static unsafe partial class Native
{
    public const int ENOENT = 2, EACCES = 13, EEXIST = 17, EXDEV = 18, ENOTDIR = 20, EINVAL = 22, ENOSPC = 28, ENAMETOOLONG = 36;
    public const uint RenameNoReplace = 1, RenameExchange = 2;

    private const int AtFdCwd = -100, AtSymlinkNoFollow = 0x100, AtEmptyPath = 0x1000;
    private const uint StatxBasicAndBirth = 0xFFF;

    [StructLayout(LayoutKind.Sequential)]
    private struct Timestamp { public long Sec; public uint Nsec; public int Reserved; }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Statx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Ino;
        [FieldOffset(40)] public ulong Size;
        [FieldOffset(48)] public ulong Blocks;
        [FieldOffset(80)] public Timestamp Birth;
        [FieldOffset(112)] public Timestamp Mtime;
        [FieldOffset(136)] public uint DevMajor;
        [FieldOffset(140)] public uint DevMinor;
    }

    [LibraryImport("libc", EntryPoint = "statx", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int statx(int dirfd, string path, int flags, uint mask, Statx* buf);

    [LibraryImport("libc", EntryPoint = "renameat2", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int renameat2(int olddir, string oldpath, int newdir, string newpath, uint flags);

    [LibraryImport("libc", SetLastError = true)]
    internal static partial int inotify_init1(int flags);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int inotify_add_watch(int fd, string path, uint mask);

    [LibraryImport("libc", SetLastError = true)]
    internal static partial int inotify_rm_watch(int fd, int wd);

    [LibraryImport("libc", SetLastError = true)]
    internal static partial nint read(int fd, byte* buf, nint count);

    [LibraryImport("libc", SetLastError = true)]
    internal static partial int poll(PollFd* fds, nuint count, int timeout);

    [LibraryImport("libc", SetLastError = true)]
    internal static partial int close(int fd);

    [LibraryImport("libc")]
    internal static partial uint getuid();

    [StructLayout(LayoutKind.Sequential)]
    internal struct PollFd { public int Fd; public short Events; public short Revents; }

    public static int TryStat(string path, out Stat stat) => Read(AtFdCwd, path, AtSymlinkNoFollow, out stat);

    public static Stat GetStat(string path)
    {
        var error = TryStat(path, out var stat);
        return error == 0 ? stat : throw Error(error, path);
    }

    public static Stat GetStat(SafeHandle handle, string path)
    {
        var error = Read((int)handle.DangerousGetHandle(), string.Empty, AtEmptyPath, out var stat);
        GC.KeepAlive(handle);
        return error == 0 ? stat : throw Error(error, path);
    }

    public static int TryRename(string from, string to, uint flags) =>
        renameat2(AtFdCwd, from, AtFdCwd, to, flags) == 0 ? 0 : Marshal.GetLastPInvokeError();

    public static void Rename(string from, string to, uint flags)
    {
        var error = TryRename(from, to, flags);
        if (error != 0) throw Error(error, to);
    }

    public static Exception Error(int errno, string path)
    {
        var message = new Win32Exception(errno).Message;
        return errno switch
        {
            ENOENT => new FileNotFoundException(message, path),
            ENOTDIR => new DirectoryNotFoundException(message),
            EACCES or 1 => new UnauthorizedAccessException(message),
            _ => new UnixIOException(errno, message),
        };
    }

    private static int Read(int fd, string path, int flags, out Stat stat)
    {
        Statx s;
        if (statx(fd, path, flags, StatxBasicAndBirth, &s) != 0)
        {
            stat = default;
            return Marshal.GetLastPInvokeError();
        }

        var mtime = ToUtc(s.Mtime);
        var birth = (s.Mask & 0x800) != 0 ? ToUtc(s.Birth) : mtime;
        stat = new Stat((long)s.Ino, ((ulong)s.DevMajor << 32) | s.DevMinor, s.Mode, (long)s.Size, (long)s.Blocks * 512, mtime, birth);
        return 0;
    }

    // DateTime has a 100 ns resolution: always truncate the same way so that comparisons are stable.
    private static DateTime ToUtc(Timestamp t) =>
        DateTime.UnixEpoch.AddTicks((t.Sec * TimeSpan.TicksPerSecond) + (t.Nsec / 100));
}

public sealed class UnixIOException(int errno, string message) : IOException(message)
{
    public int Errno { get; } = errno;
}
