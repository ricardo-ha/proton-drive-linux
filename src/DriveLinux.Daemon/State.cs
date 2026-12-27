using System.Collections.Concurrent;
using System.Diagnostics;
using Proton.Drive.Sdk.Sync.Agent.Mapping;
using Proton.Drive.Sdk.Sync.Agent.Mapping.SyncFolders;
using Proton.Drive.Sdk.Sync.Shared;
using Proton.Drive.Sdk.Sync.Shared.Authentication;
using Proton.Drive.Sdk.Sync.Shared.SyncActivity;

namespace DriveLinux.Daemon;

/// <summary>Collects what the engine publishes so that it can be queried from outside.</summary>
internal sealed class State : ISessionStateAware, ISyncAgentStateAware, ISyncStateAware, ISyncFoldersAware, ISyncActivityAware
{
    private readonly ConcurrentDictionary<int, SyncFolder> _folders = new();
    private readonly ConcurrentDictionary<string, SyncActivityItem<long>> _active = new();
    private readonly ConcurrentDictionary<string, string> _problems = new();
    private readonly ConcurrentQueue<string> _recent = new();
    private SyncAgentStatus? _lastNotified;

    public SessionState Session { get; private set; } = SessionState.None;
    public SyncAgentStatus Agent { get; private set; } = SyncAgentStatus.SignedOut;
    public SyncState Sync { get; private set; } = SyncState.Terminated;
    public IEnumerable<SyncFolder> Folders => _folders.Values;

    public void OnSessionStateChanged(SessionState value) => Session = value;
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
        Notify("There is a problem with syncing", "Run \"drive-linux status\" for details.");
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
        _recent.Enqueue($"{DateTime.Now:HH:mm:ss} {item.ActivityType} ({(item.Replica == Proton.Drive.Sdk.Sync.Shared.Replica.Remote ? "cloud" : "local")}) {path}");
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
        bulkDeletion = Sync.BulkDeletion.ToString(),
        folders = Folders.Select(f => new { path = f.LocalPath, status = f.Status.ToString(), error = f.ErrorCode == MappingErrorCode.None ? null : f.ErrorCode.ToString() }),
        active = _active.Values.Select(i => new { name = i.Name, type = i.ActivityType.ToString(), progress = $"{i.Progress.Ratio:P0}" }),
        problems = _problems.Select(p => new { path = p.Key, error = p.Value }),
        recent = _recent.ToArray(),
    };

    private static void Notify(string title, string body)
    {
        try { using var p = Process.Start(new ProcessStartInfo("notify-send", ["-a", "Drive Linux", title, body])); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException) { }
    }
}
