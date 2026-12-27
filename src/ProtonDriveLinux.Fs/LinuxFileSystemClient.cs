using Proton.Drive.Shared.Extensions;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;
using Proton.Drive.Shared.IO;

namespace ProtonDriveLinux.Fs;

/// <summary>
/// Local Linux files for the Proton engine. The counterpart of its ClassicFileSystemClient for Windows.
/// Linux does not stop other programs from writing to an open file, so replacements are done
/// with an atomic exchange followed by a check.
/// </summary>
public sealed class LinuxFileSystemClient(
    IThumbnailGenerator thumbnails, IFileMetadataGenerator metadata, IPhotoTagsGenerator photoTags, string? homeTrash = null) : IFileSystemClient<long>
{
    public void Connect(string syncRootPath, IFileHydrationDemandHandler<long> fileHydrationDemandHandler) { }
    public Task DisconnectAsync() => Task.CompletedTask;
    public void SetInSyncState(NodeInfo<long> info) { }
    public Task HydrateFileAsync(NodeInfo<long> info, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<NodeInfo<long>> GetInfoAsync(NodeInfo<long> info, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var parent = CheckParent(info);
        var stat = Errors.Run(info.Id, () => Native.GetStat(info.Path));
        CheckIdentity(stat, info.Id);
        return Task.FromResult(ToNode(Path.GetFileName(info.Path), stat, parent));
    }

    public async IAsyncEnumerable<NodeInfo<long>> EnumerateAsync(NodeInfo<long> info, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = Errors.Run(info.Id, () => Native.GetStat(info.Path));
        CheckIdentity(directory, info.Id);
        if (!directory.IsDirectory) throw Errors.Mismatch("Not a folder", info.Id);

        // The whole list is read before returning anything: a failure halfway must not look like a folder with fewer files.
        var names = Errors.Run(info.Id, () => Directory.EnumerateFileSystemEntries(info.Path, "*", ListOptions).ToList());
        foreach (var path in names)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var error = Native.TryStat(path, out var stat);
            if (error == Native.ENOENT) continue; // Deleted while listing
            if (error != 0) Errors.Run(info.Id, () => throw Native.Error(error, path));
            yield return ToNode(Path.GetFileName(path), stat, directory);
        }

        await Task.CompletedTask;
    }

    public Task<NodeInfo<long>> CreateDirectoryAsync(NodeInfo<long> info, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateName(info);
        var parent = CheckParent(info);
        return Task.FromResult(Errors.Run(0, () =>
        {
            // Directory.CreateDirectory does not fail if the folder exists, and here that is a conflict.
            if (Native.TryStat(info.Path, out _) == 0) throw new UnixIOException(Native.EEXIST, "Already exists");
            Directory.CreateDirectory(info.Path);
            if (info.LastWriteTimeUtc != default) Directory.SetLastWriteTimeUtc(info.Path, info.LastWriteTimeUtc);
            return ToNode(Path.GetFileName(info.Path), Native.GetStat(info.Path), parent);
        }));
    }

    public Task<ISourceRevision> OpenFileForReadingAsync(NodeInfo<long> info, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Errors.Run<ISourceRevision>(info.Id, () =>
        {
            if (!Native.GetStat(info.Path).IsRegular) throw Errors.Mismatch("Not a regular file", info.Id);
            var stream = new FileStream(info.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous);
            try
            {
                var stat = Native.GetStat(stream.SafeFileHandle, info.Path);
                CheckIdentity(stat, info.Id);
                CheckMetadata(stat, info);
                return new SourceRevision(stream, info.Path, stat, thumbnails, metadata, photoTags);
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }));
    }

    public Task<IDestinationRevision<long>> CreateFileAsync(
        NodeInfo<long> info, string? tempFileName, IThumbnailProvider thumbnailProvider, IFileMetadataProvider fileMetadataProvider,
        Action<Progress>? progressCallback, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateName(info);
        var parent = CheckParent(info);
        return Task.FromResult(Errors.Run<IDestinationRevision<long>>(0, () =>
        {
            if (Native.TryStat(info.Path, out _) == 0) throw new UnixIOException(Native.EEXIST, "Already exists");
            return DestinationRevision.Create(null, info.Copy().WithParentId(parent.Inode), null, TempName(info, tempFileName), progressCallback);
        }));
    }

    public Task<IDestinationRevision<long>> CreateRevisionAsync(
        NodeInfo<long> info, long size, DateTime lastWriteTime, string? tempFileName, IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider, Action<Progress>? progressCallback, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Errors.Run<IDestinationRevision<long>>(info.Id, () =>
        {
            var stat = Native.GetStat(info.Path);
            CheckIdentity(stat, info.Id);
            CheckMetadata(stat, info);
            if (!stat.IsRegular) throw Errors.Mismatch("Not a regular file", info.Id);
            if ((stat.Mode & 0x80) == 0) throw new FileSystemClientException<long>("Read-only", FileSystemErrorCode.ReadOnlyFile, info.Id);
            var parent = Native.GetStat(Path.GetDirectoryName(info.Path)!);
            var final = info.Copy().WithName(Path.GetFileName(info.Path)).WithParentId(parent.Inode).WithSize(size).WithLastWriteTimeUtc(lastWriteTime);
            return DestinationRevision.Create(info.Copy(), final, (UnixFileMode)(stat.Mode & 0xFFF), TempName(info, tempFileName), progressCallback);
        }));
    }

    public Task MoveAsync(NodeInfo<long> info, NodeInfo<long> destinationInfo, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateName(destinationInfo);
        Errors.Run(info.Id, () =>
        {
            CheckObject(info);
            string target;
            if (string.IsNullOrEmpty(destinationInfo.Path))
            {
                target = Path.Combine(Path.GetDirectoryName(info.Path)!, destinationInfo.Name);
            }
            else
            {
                CheckParent(destinationInfo);
                var name = string.IsNullOrEmpty(destinationInfo.Name) ? Path.GetFileName(destinationInfo.Path) : destinationInfo.Name;
                target = Path.Combine(Path.GetDirectoryName(destinationInfo.Path)!, name);
            }

            Native.Rename(info.Path, target, Native.RenameNoReplace);
        });
        return Task.CompletedTask;
    }

    public Task MoveAsync(IReadOnlyList<NodeInfo<long>> sourceNodes, NodeInfo<long> destinationInfo, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task DeleteAsync(NodeInfo<long> info, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Errors.Run(info.Id, () =>
        {
            CheckObject(info);
            Trash.Move(info.Path, homeTrash);
        });
        return Task.CompletedTask;
    }

    // The engine falls back to this when DeleteAsync fails. It uses the trash too: a failure must not end in data loss.
    public Task DeletePermanentlyAsync(NodeInfo<long> info, CancellationToken cancellationToken) => DeleteAsync(info, cancellationToken);

    internal static NodeInfo<long> ToNode(string name, Stat stat, Stat parent)
    {
        return new NodeInfo<long>()
            .WithId(stat.Inode)
            .WithParentId(parent.Inode)
            .WithName(name)
            .WithAttributes(ToAttributes(stat, parent.Device))
            .WithLastWriteTimeUtc(stat.LastWriteTimeUtc)
            .WithSize(stat.IsDirectory ? 0 : stat.Size)
            .WithPlaceholderState(PlaceholderState.NoStates);
    }

    /// <summary>
    /// Symbolic links, sockets, etc. and nested mounts or subvolumes (whose inodes could be duplicated)
    /// are flagged with attributes the engine already ignores.
    /// </summary>
    internal static FileAttributes ToAttributes(Stat stat, ulong parentDevice)
    {
        var attributes = stat.IsDirectory ? FileAttributes.Directory : FileAttributes.Normal;
        if (stat.IsSymlink) return FileAttributes.ReparsePoint;
        if (stat.Device != parentDevice || (!stat.IsDirectory && !stat.IsRegular)) return attributes | FileAttributes.Device;
        return attributes;
    }

    internal static void CheckIdentity(Stat stat, long id)
    {
        if (id != 0 && stat.Inode != id)
            throw new FileSystemClientException<long>("The file is no longer the same one", FileSystemErrorCode.IdentityMismatch, id);
    }

    internal static void CheckMetadata(Stat stat, NodeInfo<long> info)
    {
        if (stat.IsDirectory != info.Attributes.HasFlag(FileAttributes.Directory)) throw Errors.Mismatch("The type has changed", info.Id);
        // A folder's date changes whenever a file is added or removed: it does not mean it is a different folder.
        if (stat.IsDirectory) return;
        if (info.LastWriteTimeUtc != DateTime.MinValue && stat.LastWriteTimeUtc != info.LastWriteTimeUtc) throw Errors.Mismatch("The modification time has changed", info.Id);
        if (info.Size >= 0 && stat.Size != info.Size) throw Errors.Mismatch("The size has changed", info.Id);
    }

    internal static async Task<byte[]> Sha1Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await SHA1.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
    }

    private static readonly EnumerationOptions ListOptions = new() { AttributesToSkip = default, IgnoreInaccessible = false, ReturnSpecialDirectories = false };

    private static void CheckObject(NodeInfo<long> info)
    {
        var stat = Native.GetStat(info.Path);
        CheckIdentity(stat, info.Id);
        CheckMetadata(stat, info);
    }

    private static Stat CheckParent(NodeInfo<long> info) => Errors.Run(info.ParentId, () =>
    {
        var path = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(info.Path)) ?? info.Path;
        var stat = Native.TryStat(path, out var s) switch
        {
            0 => s,
            Native.ENOENT => throw new DirectoryNotFoundException(),
            var error => throw Native.Error(error, path),
        };
        CheckIdentity(stat, info.ParentId);
        if (!stat.IsDirectory) throw Errors.Mismatch("The parent is not a folder", info.ParentId);
        return stat;
    });

    private static void ValidateName(NodeInfo<long> info)
    {
        var name = string.IsNullOrEmpty(info.Name) ? Path.GetFileName(info.Path) : info.Name;
        if (name is "" or "." or ".." || name.Contains('/') || name.Contains('\0') || System.Text.Encoding.UTF8.GetByteCount(name) > 255)
            throw new FileSystemClientException<long>("Name not valid on Linux", FileSystemErrorCode.InvalidName, 0);
    }

    // The engine's temporary suffix can exceed the 255-byte limit of Linux when the name is already long.
    private static string TempName(NodeInfo<long> info, string? suggested)
    {
        var name = !string.IsNullOrEmpty(suggested) && System.Text.Encoding.UTF8.GetByteCount(suggested) <= 255
            ? suggested : $".~{Guid.NewGuid():N}.tmp";
        return Path.Combine(Path.GetDirectoryName(info.Path)!, name);
    }
}
