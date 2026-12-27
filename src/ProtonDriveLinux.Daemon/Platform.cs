using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using ProtonDriveLinux.Fs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Agent.Settings.Remote;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Integration;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.OnDemand;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Thumbnails;
using Proton.Drive.Shared.Configuration;
using Proton.Drive.Shared.HumanVerification;
using Proton.Drive.Shared.IO;
using Proton.Drive.Shared.Reporting;
using Proton.Drive.Shared.Security.Cryptography;

namespace ProtonDriveLinux.Daemon;

/// <summary>Replaces AddWindowsSyncServices: everything the engine needs from the operating system.</summary>
internal static class Platform
{
    public static IServiceCollection AddLinuxServices(this IServiceCollection services)
    {
        // This is not a Proton client: neither its errors nor its statistics should reach them as if it were.
        services.RemoveAll<IRemoteSettingsAware>();
        services.Replace(ServiceDescriptor.Singleton<IErrorReporting, NoErrorReporting>());

        // Every deletion on its way to the cloud goes through the guard.
        var remote = services.Single(d => d.ServiceType == typeof(IRemoteFileSystemClientFactory));
        services.Remove(remote);
        services.AddSingleton<IRemoteFileSystemClientFactory>(p => new GuardedRemoteClientFactory(
            (IRemoteFileSystemClientFactory)ActivatorUtilities.CreateInstance(p, remote.ImplementationType!), p.GetRequiredService<DeletionGuard>()));

        services.TryAddSingleton(TimeProvider.System);
        return services
            .AddSingleton(p => new DeletionGuard(Path.Combine(Paths.Data, "deletions-blocked"), p.GetRequiredService<TimeProvider>()))
            .AddSingleton<IErrorReportPiiSanitizer, DropEverything>()
            .AddSingleton<ISystemInfoProvider, SystemInfo>()
            .AddSingleton<IDataProtectionProvider, KeyringProtection>()
            .AddSingleton<IHumanVerifier, NoHumanVerifier>()
            .AddSingleton<Proton.Drive.Sdk.Sync.Shared.Authentication.IFido2Authenticator, NoFido2>()
            .AddSingleton<Proton.Drive.Shared.Localization.ILanguageProvider, EnglishLanguage>()
            .AddSingleton<ILocalVolumeInfoProvider, Volumes>()
            .AddSingleton<ILocalFolderService, LocalFolders>()
            .AddSingleton<IFileSystemIdentityProvider<long>, Identities>()
            .AddSingleton<INonSyncablePathProvider, NonSyncable>()
            .AddSingleton<IReadOnlyFileAttributeRemover, Unneeded>()
            .AddSingleton<IPlaceholderToRegularItemConverter, Unneeded>()
            .AddSingleton<ISyncFolderStructureProtector, Unneeded>()
            .AddSingleton<IShellSyncFolderRegistry, Unneeded>()
            .AddSingleton<IFolderAppearanceCustomizer, Unneeded>()
            .AddSingleton<IOnDemandSyncRootRegistry, NoOnDemand>()
            .AddSingleton<IFileMetadataGenerator, NoMetadata>()
            .AddSingleton<IPhotoTagsGenerator, NoMetadata>()
            .AddSingleton<SkiaThumbnailGenerator>()
            .AddSingleton<IThumbnailGenerator, OptionalThumbnails>()
            .AddSingleton<ILocalFileSystemClientFactory, FileClients>()
            .AddSingleton<ILocalEventLogClientFactory, EventClients>();
    }
}

internal sealed class NoErrorReporting : IErrorReporting
{
    public bool IsEnabled { get => false; set { } }
    public void CaptureException(Exception ex) { }
    public void CaptureException(Exception ex, params ErrorTag[] tags) { }
    public void CaptureError(string message) { }
    public void CaptureWarning(string message) { }
}

internal sealed class DropEverything : IErrorReportPiiSanitizer { public string? Sanitize(string? text) => null; }
internal sealed class SystemInfo : ISystemInfoProvider { string ISystemInfoProvider.SystemInfo => "Linux; x64"; }

/// <summary>Verification challenges (captcha) are handled by signing in through the browser.</summary>
internal sealed class NoHumanVerifier : IHumanVerifier
{
    public Task<string?> VerifyAsync(string captchaToken, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
}

/// <summary>Encrypts the session stored on disk with a key kept in the system keyring.</summary>
internal sealed class KeyringProtection : IDataProtectionProvider
{
    private readonly Lazy<byte[]> _key = new(LoadKey);

    public string Protect(string data) => Convert.ToBase64String(Protect(Encoding.UTF8.GetBytes(data)).Span);
    public string Unprotect(string data) => Encoding.UTF8.GetString(Unprotect(Convert.FromBase64String(data)).Span);

    public ReadOnlyMemory<byte> Protect(ReadOnlyMemory<byte> data)
    {
        var result = new byte[12 + 16 + data.Length];
        RandomNumberGenerator.Fill(result.AsSpan(0, 12));
        using var aes = new AesGcm(_key.Value, 16);
        aes.Encrypt(result.AsSpan(0, 12), data.Span, result.AsSpan(28), result.AsSpan(12, 16));
        return result;
    }

    public ReadOnlyMemory<byte> Unprotect(ReadOnlyMemory<byte> data)
    {
        if (data.Length < 28) throw new CryptographicException("Invalid protected data");
        var result = new byte[data.Length - 28];
        using var aes = new AesGcm(_key.Value, 16);
        aes.Decrypt(data.Span[..12], data.Span[28..], data.Span[12..28], result);
        return result;
    }

    private static byte[] LoadKey()
    {
        var (code, output) = SecretTool(null, "lookup", "app", "proton-drive-linux", "kind", "session-key");
        var stored = code == 0 && output.Trim().Length > 0;
        // Versions before 0.3.0 used another name.
        if (!stored) (code, output) = SecretTool(null, "lookup", "app", "drive-linux", "kind", "session-key");
        var found = code == 0 && output.Trim().Length > 0;
        if (stored) return Convert.FromBase64String(output.Trim());

        var key = found ? Convert.FromBase64String(output.Trim()) : RandomNumberGenerator.GetBytes(32);
        // The key is passed through standard input: arguments are visible to other processes.
        (code, _) = SecretTool(Convert.ToBase64String(key), "store", "--label=Proton Drive Linux", "app", "proton-drive-linux", "kind", "session-key");
        return code == 0 ? key : throw new CryptographicException("The system keyring is unavailable or locked");
    }

    private static (int Code, string Output) SecretTool(string? input, params string[] args)
    {
        var info = new ProcessStartInfo("secret-tool", args) { RedirectStandardInput = true, RedirectStandardOutput = true };
        using var process = Process.Start(info)!;
        if (input is not null) process.StandardInput.Write(input);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }
}

internal sealed class Volumes : ILocalVolumeInfoProvider
{
    // File systems with stable inodes and renameat2; the engine asks for them under the name of NTFS.
    private static readonly HashSet<string> Supported = ["btrfs", "ext4", "ext3", "ext2", "xfs", "f2fs", "bcachefs", "zfs"];

    public bool IsNtfsFileSystem(string path) => Find(path) is { } d && Supported.Contains(d.DriveFormat);
    public long? GetAvailableFreeSpace(string path) => Find(path)?.AvailableFreeSpace;

    public DriveType GetDriveType(string path) => Find(path) switch
    {
        null => DriveType.Unknown,
        var d when Supported.Contains(d.DriveFormat) => DriveType.Fixed,
        var d => d.DriveType,
    };

    internal static DriveInfo? Find(string path)
    {
        path = Path.GetFullPath(path);
        return DriveInfo.GetDrives()
            .Where(d => path == d.Name || path.StartsWith(d.Name.TrimEnd('/') + "/", StringComparison.Ordinal))
            .MaxBy(d => d.Name.Length);
    }
}

internal sealed class LocalFolders(ILogger<LocalFolders> logger) : ILocalFolderService
{
    public bool FileExists(string path) => File.Exists(path);
    public bool FolderExists(string? path) => Directory.Exists(path);
    public bool NonEmptyFolderExists(string? path) => Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any();

    public bool EmptyFolderExists(string? path, ISet<string>? subfoldersToIgnore = null) =>
        Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).All(e => subfoldersToIgnore?.Contains(e) == true);

    // true with a null folderInfo means "checked: it does not exist"; false means "could not be checked".
    public bool TryGetFolderInfo(string path, FileShare shareMode, out LocalFolderInfo? folderInfo)
    {
        folderInfo = null;
        if (string.IsNullOrEmpty(path)) return false;
        var error = Native.TryStat(path, out var stat);
        if (error is Native.ENOENT or Native.ENOTDIR) return true;
        if (error != 0)
        {
            logger.LogWarning("Could not read the synced folder: errno {Error}", error);
            return false;
        }

        if (!stat.IsDirectory) return true;
        if (Volumes.Find(path) is not { } volume) return false;
        folderInfo = new LocalFolderInfo
        {
            Id = stat.Inode,
            VolumeInfo = new LocalVolumeInfo { VolumeName = volume.Name, FileSystemName = volume.DriveFormat, VolumeSerialNumber = VolumeSerial(volume), MaximumComponentLength = 255 },
        };
        return true;
    }

    public bool TryDeleteEmptyFolder(string path)
    {
        try
        {
            if (Directory.Exists(path) && !NonEmptyFolderExists(path)) Directory.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public Task<bool> OpenFolderAsync(string? path)
    {
        if (!Directory.Exists(path)) return Task.FromResult(false);
        using var process = Process.Start(new ProcessStartInfo("xdg-open", [path]) { UseShellExecute = false });
        return Task.FromResult(process is not null);
    }

    public string? GetDefaultAccountRootFolderPath(string userDataPath, string? username) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "ProtonDrive");

    public bool TryConvertToPlaceholder(string path) => false;
    public bool TrySetPinState(string path, FilePinState pinState) => false;
    public bool TryGetPinState(string path, out FilePinState pinState) { pinState = default; return false; }

    // The Linux device number can change after a reboot; the mount source (UUID or partition) does not.
    private static int VolumeSerial(DriveInfo volume)
    {
        var source = File.ReadLines("/proc/self/mountinfo")
            .Select(l => l.Split(' '))
            .LastOrDefault(f => f.Length > 9 && f[4].Replace("\\040", " ") == volume.Name) is { } fields
            ? fields[Array.IndexOf(fields, "-") + 2] + fields[3] : volume.Name;
        var uuid = Directory.Exists("/dev/disk/by-uuid")
            ? Directory.EnumerateFiles("/dev/disk/by-uuid").FirstOrDefault(l => source.StartsWith(File.ResolveLinkTarget(l, true)?.FullName + "/", StringComparison.Ordinal)
                || source == File.ResolveLinkTarget(l, true)?.FullName) : null;
        var identity = uuid is null ? source : Path.GetFileName(uuid) + source[source.IndexOf('/', 5)..];
        return BitConverter.ToInt32(SHA256.HashData(Encoding.UTF8.GetBytes(identity))) & int.MaxValue;
    }
}

internal sealed class Identities : IFileSystemIdentityProvider<long>
{
    public bool TryGetIdFromPath(string path, out long id)
    {
        var ok = Native.TryStat(path, out var stat) == 0;
        id = stat.Inode;
        return ok;
    }
}

/// <summary>Folders that must never be synced: they hold this program's state or the system itself.</summary>
internal sealed class NonSyncable(AppConfig config) : INonSyncablePathProvider
{
    public IReadOnlyList<string> Paths { get; } =
        [config.AppDataPath, "/etc", "/usr", "/var", "/proc", "/sys", "/dev", "/run", "/boot",
         Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local/share/Trash")];
}

internal sealed class Unneeded : IReadOnlyFileAttributeRemover, IPlaceholderToRegularItemConverter, ISyncFolderStructureProtector,
    IShellSyncFolderRegistry, IFolderAppearanceCustomizer
{
    public bool TryRemoveFileReadOnlyAttributeInFolder(string folderPath) => true;
    public bool TryRemoveFileReadOnlyAttribute(string filePath) => true;
    public bool TryConvertToRegularFolder(string path, bool skipRoot) => true;
    public bool TryConvertToRegularFile(string path) => true;
    public bool ProtectFolder(string folderPath, FolderProtectionType protectionType) => true;
    public bool UnprotectFolder(string folderPath, FolderProtectionType protectionType) => true;
    public bool ProtectFile(string filePath, FileProtectionType protectionType) => true;
    public bool UnprotectFile(string filerPath, FileProtectionType protectionType) => true;
    public bool UnprotectBranch(string folderPath, FolderProtectionType folderProtectionType, FileProtectionType fileProtectionType) => true;
    public void Register(string path) { }
    public void Unregister() { }
    public bool TrySetIconAndInfoTip(string folderPath, string iconPath, string infoTip) => true;
}

internal sealed class NoOnDemand : IOnDemandSyncRootRegistry
{
    public Task<OnDemandSyncRootVerificationResult> VerifyAsync(OnDemandSyncRootInfo root) => throw new NotSupportedException("On-demand files are not available on Linux yet");
    public Task<bool> TryRegisterAsync(OnDemandSyncRootInfo root) => Task.FromResult(false);
    public Task<bool> TryUnregisterAsync(OnDemandSyncRootInfo root) => Task.FromResult(true);
    public bool TryUnregisterAll() => true;
    public bool TryUpdateThumbnailProviderRegistration(OnDemandSyncRootInfo root) => false;
}

internal sealed class NoMetadata : IFileMetadataGenerator, IPhotoTagsGenerator
{
    public Task<FileMetadata?> GetMetadataAsync(string filePath) => Task.FromResult<FileMetadata?>(null);
    public Task<IReadOnlySet<PhotoTag>> GetPhotoTagsAsync(string filePath, CancellationToken cancellationToken) => Task.FromResult<IReadOnlySet<PhotoTag>>(new HashSet<PhotoTag>());
}

internal sealed class FileClients(IThumbnailGenerator thumbnails, IFileMetadataGenerator metadata, IPhotoTagsGenerator tags) : ILocalFileSystemClientFactory
{
    public IFileSystemClient<long> CreateClassicClient() => new LinuxFileSystemClient(thumbnails, metadata, tags);
    public IFileSystemClient<long> CreateOnDemandHydrationClient() => throw new NotSupportedException();
    public IPhotoFileSystemClient<long> CreatePhotoClient() => throw new NotSupportedException();
}

internal sealed class EventClients(ILoggerFactory loggers) : ILocalEventLogClientFactory
{
    public IRootableEventLogClient<long> Create()
    {
        var logger = loggers.CreateLogger<InotifyEventLogClient>();
        return new InotifyEventLogClient(m => logger.LogWarning("{Message}", m));
    }
}

internal sealed class EnglishLanguage : Proton.Drive.Shared.Localization.ILanguageProvider { public string GetCulture() => "en-US"; }

/// <summary>A thumbnail is optional: if it cannot be generated, the file is uploaded without it.</summary>
internal sealed class OptionalThumbnails(SkiaThumbnailGenerator generator, ILogger<OptionalThumbnails> logger) : IThumbnailGenerator
{
    public async Task<ReadOnlyMemory<byte>?> TryGenerateThumbnailAsync(string filePath, int numberOfPixelsOnLargestSide, int maxNumberOfBytes, CancellationToken cancellationToken)
    {
        try
        {
            return await generator.TryGenerateThumbnailAsync(filePath, numberOfPixelsOnLargestSide, maxNumberOfBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug("No thumbnail: {Type}", ex.GetType().Name);
            return null;
        }
    }
}
