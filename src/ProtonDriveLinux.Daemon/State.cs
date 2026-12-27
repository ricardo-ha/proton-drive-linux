using System.Collections.Concurrent;
using System.Diagnostics;
using ProtonDriveLinux.Fs;
using Proton.Drive.Sdk.Sync.Agent.Account;
using Proton.Drive.Sdk.Sync.Agent.Mapping;
using Proton.Drive.Sdk.Sync.Agent.Mapping.SyncFolders;
using Proton.Drive.Sdk.Sync.Shared;
using Proton.Drive.Sdk.Sync.Shared.Authentication;
using Proton.Drive.Sdk.Sync.Shared.SyncActivity;
using Proton.Drive.Shared.Update;

namespace ProtonDriveLinux.Daemon;

internal sealed record Change(string time, string action, string target, string path);

/// <summary>Collects what the engine publishes so that it can be queried from outside.</summary>
internal sealed class State : ISessionStateAware, ISyncAgentStateAware, ISyncStateAware, ISyncFoldersAware, ISyncActivityAware, IUserStateAware, IUpdateRequiredAware
{
    private readonly ConcurrentDictionary<int, SyncFolder> _folders = new();
    private readonly ConcurrentDictionary<string, SyncActivityItem<long>> _active = new();
    private readonly ConcurrentDictionary<string, string> _problems = new();
    private readonly ConcurrentQueue<Change> _recent = new();
    private readonly DeletionGuard _guard;
    private readonly UpdateCheck _updates;
    private SyncAgentStatus? _lastNotified;

    public State(DeletionGuard guard, UpdateCheck updates)
    {
        _updates = updates;
        _guard = guard;
        guard.Blocked += () => Notify(
            "Many files were deleted",
            "The deletions have not been sent to Proton Drive. Run \"proton-drive-linux deletions\" to decide what to do.");
    }

    public SessionState Session { get; private set; } = SessionState.None;
    public SyncAgentStatus Agent { get; private set; } = SyncAgentStatus.SignedOut;
    public SyncState Sync { get; private set; } = SyncState.Terminated;
    public UserState User { get; private set; } = UserState.Empty;
    public SyncFolder? MyFiles => Folders.FirstOrDefault(f => f.Type is SyncFolderType.AccountRoot);
    public IEnumerable<SyncFolder> Folders => _folders.Values;

    public void OnSessionStateChanged(SessionState value) => Session = value;
    public void OnUpdateRequired() => _updates.OnRequired();
    public void OnUserStateChanged(UserState value) => User = value;
    public void OnSyncStateChanged(SyncState value) => Sync = value;

    public void OnSyncAgentStateChanged(SyncAgentStatus status)
    {
        Agent = status;
        if (status is not (SyncAgentStatus.SynchronizationError or SyncAgentStatus.SyncFolderError or SyncAgentStatus.AccountError or SyncAgentStatus.SignInError))
        {
            if (status is SyncAgentStatus.Synchronized) _lastNotified = null;
            return;
        }

        if (_lastNotified == status) return;
        _lastNotified = status;
        Notify("There is a problem with syncing", "Run \"proton-drive-linux status\" for details.");
    }

    public void OnSyncFolderChanged(SyncFolderChangeType changeType, SyncFolder folder)
    {
        if (changeType is SyncFolderChangeType.Removed) _folders.TryRemove(folder.MappingId, out _);
        else _folders[folder.MappingId] = folder;
    }

    public void OnSyncActivityChanged(SyncActivityItem<long> item)
    {
        var path = Path.Combine(item.LocalRootPath, item.RelativeParentFolderPath, item.Name);
        var key = $"{item.Replica}:{path}";
        if (item.Status is SyncActivityItemStatus.InProgress)
        {
            _active[key] = item;
            return;
        }

        _active.TryRemove(key, out _);
        if (item.Status is SyncActivityItemStatus.Failed or SyncActivityItemStatus.Warning)
        {
            _problems[path] = item.ErrorCode.ToString();
            return;
        }

        _problems.TryRemove(path, out _);
        if (item.Status is not SyncActivityItemStatus.Succeeded) return;
        _recent.Enqueue(new Change(DateTime.Now.ToString("HH:mm"), item.ActivityType.ToString(), item.Replica == Proton.Drive.Sdk.Sync.Shared.Replica.Remote ? "cloud" : "local", path));
        while (_recent.Count > 20) _recent.TryDequeue(out _);
    }

    public object Snapshot() => new
    {
        status = Agent.ToString(),
        session = Session.Status.ToString(),
        step = Session.SigningInStatus.ToString(),
        url = Session.WebSignInUrl?.AbsoluteUri,
        error = Session.Response.Succeeded ? null : Session.Response.Error,
        user = Session.Username ?? Session.UserEmailAddress,
        sync = Sync.Status.ToString(),
        paused = Sync.Status is SyncStatus.Paused,
        updateAvailable = _updates.Available?.ToString(),
        updateRequired = _updates.Required,
        updateCheck = _updates.Enabled,
        deletionsBlocked = _guard.IsBlocked,
        email = Session.UserEmailAddress ?? User.EmailAddress,
        usedSpace = User.UsedSpace,
        maxSpace = User.MaxSpace,
        folders = Folders.Select(f => new { path = f.LocalPath, myFiles = f.Type is SyncFolderType.AccountRoot, status = f.Status.ToString(), error = f.ErrorCode == MappingErrorCode.None ? null : f.ErrorCode.ToString() }),
        active = _active.Values.Select(i => new { name = i.Name, path = Path.Combine(i.LocalRootPath, i.RelativeParentFolderPath, i.Name), upload = i.Replica == Proton.Drive.Sdk.Sync.Shared.Replica.Remote, ratio = double.IsFinite((double)i.Progress.Ratio) ? (double)i.Progress.Ratio : 0, type = i.ActivityType.ToString(), progress = $"{i.Progress.Ratio:P0}" }),
        problems = _problems.Select(p => new { path = p.Key, error = p.Value }),
        recent = _recent.ToArray(),
    };

    internal static void Notify(string title, string body)
    {
        try { using var p = Process.Start(new ProcessStartInfo("notify-send", ["-a", "Proton Drive Linux", title, body])); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException) { }
    }
}
