using Proton.Drive.Shared.Extensions;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;
using Proton.Drive.Shared.IO;

namespace ProtonDriveLinux.Fs;

/// <summary>Local file being uploaded.</summary>
internal sealed class SourceRevision(
    FileStream file, string path, Stat stat, IThumbnailGenerator thumbnails, IFileMetadataGenerator metadata, IPhotoTagsGenerator photoTags) : ISourceRevision
{
    private Stream? _stream;

    public long Size => stat.Size;
    public DateTime CreationTimeUtc => stat.CreationTimeUtc;
    public DateTime LastWriteTimeUtc => stat.LastWriteTimeUtc;
    public bool CanGetContentStream => true;
    public CancellationToken AbortionToken => CancellationToken.None;

    public Stream GetContentStream() => _stream ??= new SafeStream(file, stat.Inode);

    public async Task CheckReadabilityAsync(CancellationToken cancellationToken)
    {
        var stream = GetContentStream();
        _ = await stream.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false);
        stream.Seek(0, SeekOrigin.Begin);
    }

    public async Task<FileContentChecksum> GetContentChecksumAsync(CancellationToken cancellationToken)
    {
        try { return new FileContentChecksum { Sha1 = await LinuxFileSystemClient.Sha1Async(path, cancellationToken).ConfigureAwait(false) }; }
        catch (Exception ex) when (Errors.TryMap(ex, stat.Inode, out var mapped)) { throw mapped; }
    }

    public Task CopyContentToAsync(Stream destination, CancellationToken cancellationToken) => GetContentStream().CopyToAsync(destination, cancellationToken);

    // Check both the open file and the path: many editors save by creating a new file and renaming it.
    public bool TryGetFileHasChanged(out bool hasChanged)
    {
        try
        {
            hasChanged = Changed(Native.GetStat(file.SafeFileHandle, path)) || Native.TryStat(path, out var current) != 0 || Changed(current);
        }
        catch
        {
            hasChanged = true;
        }

        return true;

        bool Changed(Stat now) => now.Inode != stat.Inode || now.Size != stat.Size || now.LastWriteTimeUtc != stat.LastWriteTimeUtc;
    }

    public Task<ReadOnlyMemory<byte>?> TryGetThumbnailAsync(int numberOfPixelsOnLargestSide, int maxNumberOfBytes, CancellationToken cancellationToken) =>
        thumbnails.TryGenerateThumbnailAsync(path, numberOfPixelsOnLargestSide, maxNumberOfBytes, cancellationToken);

    public Task<FileMetadata?> GetMetadataAsync() => metadata.GetMetadataAsync(path);
    public Task<IReadOnlySet<PhotoTag>> GetPhotoTagsAsync(CancellationToken cancellationToken) => photoTags.GetPhotoTagsAsync(path, cancellationToken);

    public void Dispose()
    {
        _stream?.Dispose();
        file.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>File being downloaded: it is written to a temporary file and only takes its place at the end.</summary>
internal sealed class DestinationRevision : IDestinationRevision<long>
{
    private readonly NodeInfo<long>? _original;
    private readonly NodeInfo<long> _final;
    private readonly string _tempPath;
    private readonly FileStream _file;
    private readonly Action<Progress>? _progress;
    private Stream? _content;
    private bool _finished;

    private DestinationRevision(NodeInfo<long>? original, NodeInfo<long> final, string tempPath, FileStream file, Action<Progress>? progress)
    {
        (_original, _final, _tempPath, _file, _progress) = (original, final, tempPath, file, progress);
        FileInfo = final.Copy().WithId(Native.GetStat(file.SafeFileHandle, tempPath).Inode).WithName(Path.GetFileName(tempPath)).WithPath(tempPath).WithSize(0);
    }

    public NodeInfo<long> FileInfo { get; }
    public NodeInfo<long> BackupInfo { get; set; } = NodeInfo<long>.Empty();
    public bool ImmediateHydrationRequired => true;
    public bool ChecksumVerificationEnabled => true;
    public bool CanGetContentStream => true;

    public static DestinationRevision Create(NodeInfo<long>? original, NodeInfo<long> final, UnixFileMode? mode, string tempPath, Action<Progress>? progress)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.ReadWrite | FileShare.Delete, Options = FileOptions.Asynchronous,
        };
        var file = new FileStream(tempPath, options);
        try
        {
            if (mode is { } m) File.SetUnixFileMode(file.SafeFileHandle, m);
            return new DestinationRevision(original, final, tempPath, file, progress);
        }
        catch
        {
            file.Dispose();
            File.Delete(tempPath);
            throw;
        }
    }

    public Stream GetContentStream()
    {
        if (_content is not null) throw new InvalidOperationException("The content can only be written once");
        var stream = new SafeStream(_file, FileInfo.Id);
        return _content = _progress is null ? stream : new WriteOnlyProgressReportingStream(stream, _progress);
    }

    public async Task WriteContentAsync(Stream source, FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
    {
        var destination = GetContentStream();
        await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<NodeInfo<long>> FinishAsync(FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _file.FlushAsync(cancellationToken).ConfigureAwait(false);
            _file.Flush(flushToDisk: true);
            if (_final.LastWriteTimeUtc != default) File.SetLastWriteTimeUtc(_file.SafeFileHandle, _final.LastWriteTimeUtc);

            if (expectedChecksum.Sha1 is { } expected && expectedChecksum.Sha1Verified)
            {
                var actual = await LinuxFileSystemClient.Sha1Async(_tempPath, cancellationToken).ConfigureAwait(false);
                if (!expected.Span.SequenceEqual(actual))
                    throw new FileSystemClientException<long>("The downloaded file does not match its SHA1", FileSystemErrorCode.IntegrityFailure, 0);
            }

            cancellationToken.ThrowIfCancellationRequested();
            Commit();
            _finished = true;
            var parent = Native.GetStat(Path.GetDirectoryName(_final.Path)!);
            return LinuxFileSystemClient.ToNode(_final.Name, Native.GetStat(_final.Path), parent).WithPath(_final.Path);
        }
        catch (Exception ex) when (Errors.TryMap(ex, FileInfo.Id, out var mapped))
        {
            throw mapped;
        }
    }

    private void Commit()
    {
        if (_original is null)
        {
            Native.Rename(_tempPath, _final.Path, Native.RenameNoReplace);
            return;
        }

        // After the exchange, the temporary file holds whatever was at the path at that exact moment.
        Native.Rename(_tempPath, _final.Path, Native.RenameExchange);
        try
        {
            var replaced = Native.GetStat(_tempPath);
            LinuxFileSystemClient.CheckIdentity(replaced, _original.Id);
            LinuxFileSystemClient.CheckMetadata(replaced, _original);
            if (!BackupInfo.IsEmpty)
            {
                var name = string.IsNullOrEmpty(BackupInfo.Name) ? Path.GetFileName(BackupInfo.Path) : BackupInfo.Name;
                Native.Rename(_tempPath, Path.Combine(Path.GetDirectoryName(_final.Path)!, name), Native.RenameNoReplace);
                return;
            }
        }
        catch
        {
            // Someone modified it: undo, and the engine will treat it as a conflict.
            Native.Rename(_tempPath, _final.Path, Native.RenameExchange);
            throw;
        }

        File.Delete(_tempPath);
    }

    public void Dispose()
    {
        _file.Dispose();
        _content?.Dispose();
        // Delete it only if it is still our temporary file.
        if (!_finished && Native.TryStat(_tempPath, out var stat) == 0 && stat.Inode == FileInfo.Id) File.Delete(_tempPath);
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
