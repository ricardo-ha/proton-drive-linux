using System.Diagnostics.CodeAnalysis;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.IO;

namespace ProtonDriveLinux.Fs;

/// <summary>Maps Linux errors to the codes the engine understands.</summary>
internal static class Errors
{
    public static bool TryMap(Exception ex, long id, [MaybeNullWhen(false)] out Exception mapped)
    {
        FileSystemErrorCode? code = ex switch
        {
            FileSystemClientException => null,
            FileNotFoundException => FileSystemErrorCode.PathNotFound,
            DirectoryNotFoundException => FileSystemErrorCode.DirectoryNotFound,
            UnauthorizedAccessException => FileSystemErrorCode.UnauthorizedAccess,
            PathTooLongException => FileSystemErrorCode.InvalidName,
            UnixIOException { Errno: Native.EEXIST } => FileSystemErrorCode.DuplicateName,
            UnixIOException { Errno: Native.ENOSPC or 122 } => FileSystemErrorCode.FreeSpaceExceeded,
            UnixIOException { Errno: Native.ENAMETOOLONG or Native.EINVAL } => FileSystemErrorCode.InvalidName,
            // .NET stores the errno in HResult for I/O exceptions on Unix.
            IOException { HResult: Native.EEXIST } => FileSystemErrorCode.DuplicateName,
            IOException { HResult: Native.ENOSPC or 122 } => FileSystemErrorCode.FreeSpaceExceeded,
            IOException => FileSystemErrorCode.Unknown,
            _ => null,
        };

        // The inner exception is dropped for known errors: its message may contain user paths.
        mapped = code is { } c ? new FileSystemClientException<long>(c, id, c is FileSystemErrorCode.Unknown ? ex : null) : null;
        return mapped is not null;
    }

    public static T Run<T>(long id, Func<T> action)
    {
        try { return action(); }
        catch (Exception ex) when (TryMap(ex, id, out var mapped)) { throw mapped; }
    }

    public static void Run(long id, Action action) => Run(id, () => { action(); return 0; });

    public static FileSystemClientException<long> Mismatch(string message, long id) => new(message, FileSystemErrorCode.MetadataMismatch, id);
}

internal sealed class SafeStream(Stream origin, long id) : MappingExceptionsStream(origin)
{
    protected override bool TryMapException(Exception exception, [MaybeNullWhen(false)] out Exception mappedException) =>
        Errors.TryMap(exception, id, out mappedException);
}
