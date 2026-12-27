using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace ProtonDriveLinux.Fs;

/// <summary>
/// Watches a folder with inotify and reports changes with the inode of each object, which is how the engine identifies them.
/// When it cannot be certain of what happened, it emits "Skipped" and the engine scans the folder again.
/// </summary>
public sealed unsafe partial class InotifyEventLogClient(Action<string>? log = null) : IRootableEventLogClient<long>
{
    private const uint InModify = 0x2, InAttrib = 0x4, InCloseWrite = 0x8, InMovedFrom = 0x40, InMovedTo = 0x80, InCreate = 0x100, InDelete = 0x200,
        InDeleteSelf = 0x400, InMoveSelf = 0x800, InUnmount = 0x2000, InOverflow = 0x4000, InIgnored = 0x8000,
        InOnlyDir = 0x01000000, InDontFollow = 0x02000000, InExclUnlink = 0x04000000;
    private const uint Mask = InModify | InAttrib | InCloseWrite | InMovedFrom | InMovedTo | InCreate | InDelete | InDeleteSelf | InMoveSelf
        | InOnlyDir | InDontFollow | InExclUnlink;
    private const int Nonblock = 0x800, Cloexec = 0x80000;
    private const int QuietMs = 150, MaxBatchMs = 1000;

    private readonly record struct Known(long Inode, bool IsDirectory);
    private readonly record struct Raw(int Watch, uint Mask, string Name);

    private readonly Lock _gate = new();
    private Thread? _thread;
    private volatile bool _stop;

    // Paths are relative to the root; the root is "".
    private readonly Dictionary<int, string> _pathByWatch = [];
    private readonly Dictionary<string, int> _watchByPath = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Known> _known = new(StringComparer.Ordinal);
    private string _root = string.Empty;
    private ulong _device;
    private int _fd = -1;

    public event EventHandler<EventLogEntriesReceivedEventArgs<long>>? LogEntriesReceived;

    public void Enable(IRootDirectory<long> rootDirectory)
    {
        lock (_gate)
        {
            StopThread();
            _root = Path.TrimEndingDirectorySeparator(rootDirectory.Path);
            Errors.Run(0, () =>
            {
                var stat = Native.GetStat(_root);
                if (rootDirectory.Id != 0) LinuxFileSystemClient.CheckIdentity(stat, rootDirectory.Id);
                _device = stat.Device;
                RemoveOrphans(_root, _device, System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime());
                _fd = Native.inotify_init1(Nonblock | Cloexec);
                if (_fd < 0) throw Native.Error(Marshal.GetLastPInvokeError(), _root);
                try { Rebuild(); }
                catch { Native.close(_fd); _fd = -1; throw; }
            });
            _stop = false;
            _thread = new Thread(Loop) { IsBackground = true, Name = "inotify" };
            // Anything that changed before watching started is picked up by this initial scan.
            Emit([Skipped]);
            _thread.Start();
        }
    }

    public void Disable()
    {
        lock (_gate) StopThread();
    }

    private static EventLogEntry<long> Skipped => new(EventLogChangeType.Skipped);

    private void StopThread()
    {
        if (_thread is null) return;
        _stop = true;
        if (Thread.CurrentThread != _thread) _thread.Join();
        _thread = null;
        Native.close(_fd);
        _fd = -1;
    }

    private void Loop()
    {
        while (!_stop)
        {
            try
            {
                var batch = ReadBatch();
                if (batch.Count > 0) Emit(Process(batch));
            }
            catch (Exception ex)
            {
                log?.Invoke($"File watcher: {ex.GetType().Name}; rescanning the whole folder");
                try { Rebuild(); }
                catch (Exception e) { log?.Invoke($"Could not rebuild the file watches: {e.GetType().Name}"); Thread.Sleep(1000); }
                Emit([Skipped]);
            }
        }
    }

    /// <summary>Collects events until there is a quiet moment.</summary>
    private List<Raw> ReadBatch()
    {
        var batch = new List<Raw>();
        if (!Wait(500)) return batch;
        var end = Environment.TickCount64 + MaxBatchMs;
        do ReadAvailable(batch);
        while (!_stop && Environment.TickCount64 < end && Wait(QuietMs));
        return batch;
    }

    private bool Wait(int ms)
    {
        var fd = new Native.PollFd { Fd = _fd, Events = 1 };
        return Native.poll(&fd, 1, ms) > 0;
    }

    private void ReadAvailable(List<Raw> batch)
    {
        const int size = 64 * 1024;
        var buffer = stackalloc byte[size];
        while (true)
        {
            var length = Native.read(_fd, buffer, size);
            if (length <= 0) return;
            for (nint offset = 0; offset < length;)
            {
                var watch = *(int*)(buffer + offset);
                var mask = *(uint*)(buffer + offset + 4);
                var nameLength = *(uint*)(buffer + offset + 12);
                var name = nameLength == 0 ? string.Empty : Encoding.UTF8.GetString(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(buffer + offset + 16));
                batch.Add(new Raw(watch, mask, name));
                offset += 16 + (nint)nameLength;
            }
        }
    }

    private List<EventLogEntry<long>> Process(List<Raw> batch)
    {
        if (batch.Exists(e => (e.Mask & (InOverflow | InUnmount)) != 0 || ((e.Mask & (InDeleteSelf | InMoveSelf)) != 0 && _pathByWatch.GetValueOrDefault(e.Watch) == string.Empty)))
        {
            log?.Invoke("Events were lost or the root folder changed; rescanning it");
            Rebuild();
            return [Skipped];
        }

        // Collect the touched paths first, then look at the actual state of each one: order and intermediate states no longer matter.
        var touched = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var e in batch)
        {
            if ((e.Mask & InIgnored) != 0) { Forget(e.Watch); continue; }
            if (e.Name.Length == 0 || !_pathByWatch.TryGetValue(e.Watch, out var directory)) continue;
            touched.Add(Join(directory, e.Name));
        }

        var gone = new List<EventLogEntry<long>>();
        var present = new List<EventLogEntry<long>>();
        var presentIds = new HashSet<long>();
        var removedDirectories = new List<string>();

        foreach (var path in touched)
        {
            var had = _known.TryGetValue(path, out var before);
            var error = Native.TryStat(Full(path), out var stat);
            if (error is not 0 and not Native.ENOENT and not Native.ENOTDIR) throw Native.Error(error, path);
            var exists = error == 0;

            if (had && (!exists || stat.Inode != before.Inode))
            {
                gone.Add(new EventLogEntry<long>(EventLogChangeType.DeletedOrMovedFrom)
                {
                    Name = Path.GetFileName(path), Path = path, Id = before.Inode,
                    Attributes = before.IsDirectory ? FileAttributes.Directory : FileAttributes.Normal,
                });
                if (before.IsDirectory) removedDirectories.Add(path);
                _known.Remove(path);
            }

            if (exists) Report(path, stat, isNew: !had || stat.Inode != before.Inode);
        }

        // Folders moved within the root already have their new path; those moved out are no longer watched.
        foreach (var path in removedDirectories) DropSubtree(path);

        // A moved object shows up both as gone and as present: the latter is enough.
        gone.RemoveAll(e => presentIds.Contains(e.Id));
        return [.. present, .. gone];

        void Report(string path, Stat stat, bool isNew)
        {
            var parentPath = Path.GetDirectoryName(path) ?? string.Empty;
            if (Native.TryStat(Full(parentPath), out var parent) != 0) return; // The parent is gone too and is reported separately
            presentIds.Add(stat.Inode);
            _known[path] = new Known(stat.Inode, stat.IsDirectory);
            present.Add(new EventLogEntry<long>(isNew ? EventLogChangeType.CreatedOrMovedTo : EventLogChangeType.Changed)
            {
                Name = Path.GetFileName(path), Path = path, Id = stat.Inode, ParentId = parent.Inode,
                Attributes = LinuxFileSystemClient.ToAttributes(stat, parent.Device),
                LastWriteTimeUtc = stat.LastWriteTimeUtc, Size = stat.IsDirectory ? 0 : stat.Size,
            });

            if (!isNew || !stat.IsDirectory || stat.Device != _device) return;

            // Watch before listing, so that nothing created in between is missed.
            if (!Watch(path)) return;
            foreach (var child in List(path))
                if (Native.TryStat(Full(child), out var childStat) == 0) Report(child, childStat, isNew: true);
        }
    }

    /// <summary>
    /// Removes downloads left unfinished when a previous process died: only names matching the exact engine pattern
    /// and older than this process. They go to the trash, just in case.
    /// </summary>
    internal static void RemoveOrphans(string root, ulong device, DateTime before, string? homeTrash = null)
    {
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true, RecurseSubdirectories = true };
        foreach (var path in Directory.EnumerateFiles(root, ".~*-Temp-*.tmp", options).ToList())
        {
            if (!OrphanName().IsMatch(Path.GetFileName(path)) || Native.TryStat(path, out var stat) != 0) continue;
            if (stat.IsRegular && stat.Device == device && stat.CreationTimeUtc < before) Trash.Move(path, homeTrash);
        }
    }

    [GeneratedRegex(@"^\.~.+-Temp-[A-Za-z0-9]{6}\.tmp$", RegexOptions.CultureInvariant)]
    private static partial Regex OrphanName();

    private void Rebuild()
    {
        foreach (var watch in _pathByWatch.Keys) _ = Native.inotify_rm_watch(_fd, watch);
        _pathByWatch.Clear();
        _watchByPath.Clear();
        _known.Clear();

        var pending = new Stack<string>();
        pending.Push(string.Empty);
        while (pending.TryPop(out var directory))
        {
            if (!Watch(directory))
            {
                if (directory.Length == 0) throw new DirectoryNotFoundException();
                continue;
            }

            foreach (var child in List(directory))
            {
                if (Native.TryStat(Full(child), out var stat) != 0) continue;
                _known[child] = new Known(stat.Inode, stat.IsDirectory);
                if (stat.IsDirectory && stat.Device == _device) pending.Push(child);
            }
        }
    }

    private bool Watch(string path)
    {
        var watch = Native.inotify_add_watch(_fd, Full(path), Mask);
        if (watch < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is Native.ENOENT or Native.ENOTDIR) return false;
            if (error == Native.ENOSPC) log?.Invoke("The fs.inotify.max_user_watches limit has been reached and must be raised");
            throw Native.Error(error, path);
        }

        // A folder keeps its watch descriptor even when its path changes.
        if (_pathByWatch.TryGetValue(watch, out var old) && old != path && _watchByPath.GetValueOrDefault(old, -1) == watch) _watchByPath.Remove(old);
        _pathByWatch[watch] = path;
        _watchByPath[path] = watch;
        return true;
    }

    private void Forget(int watch)
    {
        if (_pathByWatch.Remove(watch, out var path) && _watchByPath.GetValueOrDefault(path, -1) == watch) _watchByPath.Remove(path);
    }

    private void DropSubtree(string path)
    {
        // If another folder now has that path, its data is already up to date.
        if (_known.ContainsKey(path)) return;
        var prefix = path + "/";
        foreach (var key in _known.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList()) _known.Remove(key);
        foreach (var (key, watch) in _watchByPath.Where(p => p.Key == path || p.Key.StartsWith(prefix, StringComparison.Ordinal)).ToList())
        {
            _ = Native.inotify_rm_watch(_fd, watch);
            _watchByPath.Remove(key);
            _pathByWatch.Remove(watch);
        }
    }

    private IEnumerable<string> List(string directory)
    {
        try { return Directory.EnumerateFileSystemEntries(Full(directory)).Select(p => Join(directory, Path.GetFileName(p))).ToList(); }
        catch (DirectoryNotFoundException) { return []; }
    }

    private string Full(string relative) => relative.Length == 0 ? _root : $"{_root}/{relative}";
    private static string Join(string directory, string name) => directory.Length == 0 ? name : $"{directory}/{name}";

    private void Emit(IReadOnlyCollection<EventLogEntry<long>> entries)
    {
        if (entries.Count > 0) LogEntriesReceived?.Invoke(this, new EventLogEntriesReceivedEventArgs<long>(entries));
    }
}
