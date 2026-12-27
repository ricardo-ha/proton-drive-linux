using System.Security.Cryptography;
using System.Text;
using ProtonDriveLinux.Fs;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;
using Xunit;

namespace ProtonDriveLinux.Tests;

public sealed class NoExtras : IThumbnailGenerator, IFileMetadataGenerator, IPhotoTagsGenerator
{
    public Task<ReadOnlyMemory<byte>?> TryGenerateThumbnailAsync(string f, int p, int m, CancellationToken c) => Task.FromResult<ReadOnlyMemory<byte>?>(null);
    public Task<FileMetadata?> GetMetadataAsync(string filePath) => Task.FromResult<FileMetadata?>(null);
    public Task<IReadOnlySet<PhotoTag>> GetPhotoTagsAsync(string f, CancellationToken c) => Task.FromResult<IReadOnlySet<PhotoTag>>(new HashSet<PhotoTag>());
}

public abstract class TempFolder : IDisposable
{
    // On the home disk, not in /tmp: tmpfs behaves differently.
    protected readonly string Base = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "t", Guid.NewGuid().ToString("N"))).FullName;
    protected string Root => Path.Combine(Base, "root");
    protected string TrashDir => Path.Combine(Base, "Trash");
    protected TempFolder() => Directory.CreateDirectory(Root);
    protected string P(string name) => Path.Combine(Root, name);
    protected static NodeInfo<long> Info(string path)
    {
        var s = Native.GetStat(path);
        return new NodeInfo<long>().WithId(s.Inode).WithParentId(Native.GetStat(Path.GetDirectoryName(path)!).Inode).WithPath(path).WithName(Path.GetFileName(path))
            .WithAttributes(s.IsDirectory ? FileAttributes.Directory : FileAttributes.Normal).WithLastWriteTimeUtc(s.LastWriteTimeUtc).WithSize(s.IsDirectory ? 0 : s.Size);
    }
    public virtual void Dispose() => Directory.Delete(Base, true);
}

public sealed class ClientTests : TempFolder
{
    private static readonly DateTime When = new(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
    private readonly LinuxFileSystemClient _client;
    public ClientTests() { var n = new NoExtras(); _client = new LinuxFileSystemClient(n, n, n, TrashDir); }

    private Task<IDestinationRevision<long>> Create(string name) => _client.CreateFileAsync(
        new NodeInfo<long>().WithParentId(Native.GetStat(Root).Inode).WithPath(P(name)).WithName(name).WithSize(5).WithLastWriteTimeUtc(When),
        $".~{name}-Temp.tmp", null!, null!, null, default);
    private Task<IDestinationRevision<long>> Replace(string name) => _client.CreateRevisionAsync(Info(P(name)), 5, When, $".~{name}-Temp.tmp", null!, null!, null, default);
    private static Task Write(IDestinationRevision<long> r, string text) => r.WriteContentAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), FileContentChecksum.Empty, default);
    private static async Task<FileSystemErrorCode> Fails(Func<Task> a) => (await Assert.ThrowsAnyAsync<FileSystemClientException>(a)).ErrorCode;

    [Fact] public async Task Download_appears_only_when_finished()
    {
        await using var r = await Create("a.txt");
        await Write(r, "hello");
        Assert.False(File.Exists(P("a.txt")));
        var node = await r.FinishAsync(FileContentChecksum.Empty, default);
        Assert.Equal("hello", File.ReadAllText(P("a.txt")));
        Assert.Equal(When, node.LastWriteTimeUtc);
        Assert.Equal(Native.GetStat(P("a.txt")).Inode, node.Id);
        Assert.Single(Directory.GetFileSystemEntries(Root));
    }

    [Fact] public async Task Aborted_download_leaves_nothing()
    {
        await using (var r = await Create("a.txt")) await Write(r, "hel");
        Assert.Empty(Directory.GetFileSystemEntries(Root));
    }

    [Fact] public async Task Download_never_overwrites_a_file_created_meanwhile()
    {
        await using (var r = await Create("a.txt"))
        {
            await Write(r, "cloud");
            File.WriteAllText(P("a.txt"), "mine");
            Assert.Equal(FileSystemErrorCode.DuplicateName, await Fails(() => r.FinishAsync(FileContentChecksum.Empty, default)));
        }
        Assert.Equal("mine", File.ReadAllText(P("a.txt")));
        Assert.Single(Directory.GetFileSystemEntries(Root));
    }

    [Fact] public async Task Corrupt_download_is_rejected()
    {
        await using (var r = await Create("a.txt"))
        {
            await Write(r, "hello");
            var bad = new FileContentChecksum { Sha1 = SHA1.HashData("other"u8), Sha1Verified = true };
            Assert.Equal(FileSystemErrorCode.IntegrityFailure, await Fails(() => r.FinishAsync(bad, default)));
        }
        Assert.Empty(Directory.GetFileSystemEntries(Root));
    }

    [Fact] public async Task Replace_keeps_permissions_and_cleans_up()
    {
        File.WriteAllText(P("s.sh"), "old");
        File.SetUnixFileMode(P("s.sh"), (UnixFileMode)0b111_101_000);
        await using (var r = await Replace("s.sh")) { await Write(r, "hello"); await r.FinishAsync(FileContentChecksum.Empty, default); }
        Assert.Equal("hello", File.ReadAllText(P("s.sh")));
        Assert.Equal((UnixFileMode)0b111_101_000, File.GetUnixFileMode(P("s.sh")));
        Assert.Single(Directory.GetFileSystemEntries(Root));
    }

    [Fact] public async Task Replace_does_not_lose_a_local_edit_made_during_download()
    {
        File.WriteAllText(P("a.txt"), "old");
        await using (var r = await Replace("a.txt"))
        {
            await Write(r, "cloud");
            File.WriteAllText(P("a.txt"), "my edit");
            Assert.Equal(FileSystemErrorCode.MetadataMismatch, await Fails(() => r.FinishAsync(FileContentChecksum.Empty, default)));
        }
        Assert.Equal("my edit", File.ReadAllText(P("a.txt")));
        Assert.Single(Directory.GetFileSystemEntries(Root));
    }

    [Fact] public async Task Replace_can_keep_a_conflict_copy()
    {
        File.WriteAllText(P("a.txt"), "old");
        await using (var r = await Replace("a.txt"))
        {
            r.BackupInfo = new NodeInfo<long>().WithName("a (conflict).txt");
            await Write(r, "hello");
            await r.FinishAsync(FileContentChecksum.Empty, default);
        }
        Assert.Equal("hello", File.ReadAllText(P("a.txt")));
        Assert.Equal("old", File.ReadAllText(P("a (conflict).txt")));
    }

    [Fact] public async Task Move_never_overwrites()
    {
        File.WriteAllText(P("a"), "a"); File.WriteAllText(P("b"), "b");
        Assert.Equal(FileSystemErrorCode.DuplicateName, await Fails(() => _client.MoveAsync(Info(P("a")), new NodeInfo<long>().WithName("b").WithAttributes(FileAttributes.Normal), default)));
        Assert.Equal("a", File.ReadAllText(P("a"))); Assert.Equal("b", File.ReadAllText(P("b")));
    }

    [Theory, InlineData(false), InlineData(true)] public async Task Every_delete_goes_to_trash(bool permanent)
    {
        Directory.CreateDirectory(P("dir ñ")); File.WriteAllText(P("dir ñ/x"), "x");
        await (permanent ? _client.DeletePermanentlyAsync(Info(P("dir ñ")), default) : _client.DeleteAsync(Info(P("dir ñ")), default));
        Assert.False(Directory.Exists(P("dir ñ")));
        Assert.Equal("x", File.ReadAllText(Path.Combine(TrashDir, "files/dir ñ/x")));
        Assert.Contains("dir%20%C3%B1", File.ReadAllText(Path.Combine(TrashDir, "info/dir ñ.trashinfo")));
    }

    [Fact] public async Task Delete_refuses_a_file_edited_since()
    {
        File.WriteAllText(P("a"), "a"); var info = Info(P("a")); File.WriteAllText(P("a"), "edited");
        Assert.Equal(FileSystemErrorCode.MetadataMismatch, await Fails(() => _client.DeleteAsync(info, default)));
        Assert.Equal("edited", File.ReadAllText(P("a")));
    }

    [Fact] public async Task Folder_whose_date_changed_can_be_deleted()
    {
        Directory.CreateDirectory(P("d")); var info = Info(P("d")); await Task.Delay(20); File.WriteAllText(P("d/f"), "x");
        await _client.DeleteAsync(info, default);
        Assert.True(File.Exists(Path.Combine(TrashDir, "files/d/f")));
    }

    [Fact] public async Task Upload_notices_atomic_save()
    {
        File.WriteAllText(P("a"), "a");
        await using var r = await _client.OpenFileForReadingAsync(Info(P("a")), default);
        r.TryGetFileHasChanged(out var before); Assert.False(before);
        File.WriteAllText(P("tmp"), "b"); File.Move(P("tmp"), P("a"), true);
        r.TryGetFileHasChanged(out var after); Assert.True(after);
    }

    [Fact] public async Task Symlinks_are_flagged_not_followed()
    {
        File.CreateSymbolicLink(P("link"), "/etc"); File.WriteAllText(P(".hidden"), "x");
        var nodes = new Dictionary<string, NodeInfo<long>>();
        await foreach (var n in _client.EnumerateAsync(Info(Root), default)) nodes[n.Name] = n;
        Assert.True(nodes["link"].Attributes.HasFlag(FileAttributes.ReparsePoint));
        Assert.Equal(FileAttributes.Normal, nodes[".hidden"].Attributes);
    }
}

public sealed class WatcherTests : TempFolder
{
    private sealed record RootDir(long Id, string Path) : IRootDirectory<long>;
    private readonly List<EventLogEntry<long>> _seen = [];
    private readonly InotifyEventLogClient _watcher = new();

    private void Start()
    {
        _watcher.LogEntriesReceived += (_, e) => { lock (_seen) _seen.AddRange(e.Entries); };
        _watcher.Enable(new RootDir(Native.GetStat(Root).Inode, Root));
        lock (_seen) { Assert.Equal(EventLogChangeType.Skipped, Assert.Single(_seen).ChangeType); _seen.Clear(); }
    }
    private EventLogEntry<long> Wait(Func<EventLogEntry<long>, bool> match)
    {
        for (var i = 0; i < 100; i++) { lock (_seen) if (_seen.FirstOrDefault(match) is { } e) return e; Thread.Sleep(50); }
        lock (_seen) throw new Exception("Not received. Seen: " + string.Join("; ", _seen.Select(e => $"{e.ChangeType} {e.Path} {e.Id}")));
    }
    public override void Dispose() { _watcher.Disable(); base.Dispose(); }

    [Fact] public void Reports_new_nested_tree_with_ids()
    {
        Start();
        Directory.CreateDirectory(P("a/b/c")); File.WriteAllText(P("a/b/c/f"), "123");
        var e = Wait(e => e.Path == "a/b/c/f" && e.Size == 3);
        Assert.Equal(Native.GetStat(P("a/b/c/f")).Inode, e.Id);
        Assert.Equal(Native.GetStat(P("a/b/c")).Inode, e.ParentId);
    }

    [Fact] public void Reports_delete_with_old_id()
    {
        File.WriteAllText(P("f"), "1"); var id = Native.GetStat(P("f")).Inode; Start();
        File.Delete(P("f"));
        Assert.Equal(id, Wait(e => e.ChangeType == EventLogChangeType.DeletedOrMovedFrom).Id);
    }

    [Fact] public void Move_is_one_event_and_moved_folder_stays_watched()
    {
        Directory.CreateDirectory(P("d")); Directory.CreateDirectory(P("e")); File.WriteAllText(P("d/f"), "1");
        var id = Native.GetStat(P("d")).Inode; Start();
        Directory.Move(P("d"), P("e/d2"));
        Assert.Equal(id, Wait(e => e.Path == "e/d2").Id);
        lock (_seen) Assert.DoesNotContain(_seen, e => e.ChangeType == EventLogChangeType.DeletedOrMovedFrom && e.Id == id);
        File.WriteAllText(P("e/d2/f"), "12345");
        Wait(e => e.Path == "e/d2/f" && e.Size == 5);
    }

    [Fact] public void Folder_moved_out_is_no_longer_watched()
    {
        Directory.CreateDirectory(P("d")); var id = Native.GetStat(P("d")).Inode; Start();
        var outside = Path.Combine(Base, "outside"); Directory.Move(P("d"), outside);
        Assert.Equal(id, Wait(e => e.ChangeType == EventLogChangeType.DeletedOrMovedFrom).Id);
        lock (_seen) _seen.Clear();
        File.WriteAllText(Path.Combine(outside, "x"), "x"); Thread.Sleep(500);
        lock (_seen) Assert.Empty(_seen);
    }

    [Fact] public void Atomic_save_reports_new_and_old_ids()
    {
        File.WriteAllText(P("f"), "1"); var old = Native.GetStat(P("f")).Inode; Start();
        File.WriteAllText(P(".swp"), "22"); File.Move(P(".swp"), P("f"), true);
        Wait(e => e.Path == "f" && e.Size == 2);
        Assert.Equal(old, Wait(e => e.ChangeType == EventLogChangeType.DeletedOrMovedFrom && e.Path == "f").Id);
    }

    [Fact] public void Only_old_engine_leftovers_are_removed()
    {
        foreach (var n in new[] { ".~a.txt-Temp-oiks01.tmp", ".~lock.a.odt#", "my-Temp-abc123.tmp", ".~a-Temp-note.tmp.txt" }) File.WriteAllText(P(n), "x");
        var device = Native.GetStat(Root).Device;
        InotifyEventLogClient.RemoveOrphans(Root, device, DateTime.UtcNow.AddHours(-1), TrashDir);
        Assert.Equal(4, Directory.GetFiles(Root).Length);
        InotifyEventLogClient.RemoveOrphans(Root, device, DateTime.UtcNow.AddSeconds(1), TrashDir);
        Assert.Equal(3, Directory.GetFiles(Root).Length);
        Assert.False(File.Exists(P(".~a.txt-Temp-oiks01.tmp")));
    }

    [Fact] public void Many_files_all_arrive()
    {
        Start();
        for (var d = 0; d < 20; d++) { Directory.CreateDirectory(P($"d{d}")); for (var f = 0; f < 50; f++) File.WriteAllText(P($"d{d}/{f}"), "x"); }
        for (var i = 0; i < 100; i++) { lock (_seen) if (_seen.Where(e => e.Path!.Contains('/')).Select(e => e.Path).Distinct().Count() == 1000) return; Thread.Sleep(50); }
        lock (_seen) Assert.Equal(1000, _seen.Where(e => e.Path!.Contains('/')).Select(e => e.Path).Distinct().Count());
    }
}
