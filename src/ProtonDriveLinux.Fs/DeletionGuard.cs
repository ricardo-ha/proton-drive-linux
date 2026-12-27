using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace ProtonDriveLinux.Fs;

/// <summary>
/// Stops local deletions from reaching the cloud when there are too many in a short time. Everything else keeps syncing,
/// and the cloud copies stay in place until the user accepts the deletions. The block survives restarts.
/// </summary>
public sealed class DeletionGuard(string stateFile, TimeProvider time, int limit = DeletionGuard.DefaultLimit)
{
    public const int DefaultLimit = 50;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Queue<(DateTimeOffset When, int Count)> _recent = new();
    private DateTimeOffset _allowedUntil;

    public event Action? Blocked;

    public bool IsBlocked { get; private set; } = File.Exists(stateFile);

    /// <summary>Lets deletions through for a limited time.</summary>
    public void Accept()
    {
        _allowedUntil = time.GetUtcNow() + Window;
        Clear();
    }

    /// <summary>Removes the block without allowing the deletions: used once the local files are back.</summary>
    public void Clear()
    {
        IsBlocked = false;
        File.Delete(stateFile);
    }

    public async Task CheckAsync(IFileSystemClient<string> client, NodeInfo<string> info, CancellationToken cancellationToken)
    {
        // When the user stops syncing a folder, the engine deletes its cloud copy by identity alone. The user has already confirmed that.
        if (string.IsNullOrEmpty(info.Name) && string.IsNullOrEmpty(info.Path)) return;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = time.GetUtcNow();
            if (now < _allowedUntil) return;
            if (!IsBlocked)
            {
                while (_recent.TryPeek(out var oldest) && now - oldest.When > Window) _recent.Dequeue();
                var available = limit - _recent.Sum(r => r.Count);
                var count = await CountAsync(client, info, available, cancellationToken).ConfigureAwait(false);
                if (count <= available)
                {
                    _recent.Enqueue((now, count));
                    return;
                }

                IsBlocked = true;
                await File.WriteAllTextAsync(stateFile, string.Empty, CancellationToken.None).ConfigureAwait(false);
                Blocked?.Invoke();
            }
        }
        finally
        {
            _gate.Release();
        }

        throw new FileSystemClientException<string>("Too many deletions: waiting for the user to accept them", FileSystemErrorCode.Cancelled, info.Id);
    }

    /// <summary>Counts the item and what it contains in the cloud, stopping as soon as the available amount is exceeded.</summary>
    private static async Task<int> CountAsync(IFileSystemClient<string> client, NodeInfo<string> info, int available, CancellationToken cancellationToken)
    {
        var count = 1;
        if (!info.Attributes.HasFlag(FileAttributes.Directory)) return count;
        var pending = new Stack<NodeInfo<string>>([info]);
        while (count <= available && pending.TryPop(out var folder))
        {
            await foreach (var child in client.EnumerateAsync(folder, cancellationToken).ConfigureAwait(false))
            {
                if (++count > available) break;
                if (child.Attributes.HasFlag(FileAttributes.Directory)) pending.Push(child);
            }
        }

        return count;
    }
}

public sealed class GuardedRemoteClient(IFileSystemClient<string> origin, DeletionGuard guard) : FileSystemClientDecoratorBase<string>(origin)
{
    public override async Task DeleteAsync(NodeInfo<string> info, CancellationToken cancellationToken)
    {
        await guard.CheckAsync(this, info, cancellationToken).ConfigureAwait(false);
        await base.DeleteAsync(info, cancellationToken).ConfigureAwait(false);
    }

    public override async Task DeletePermanentlyAsync(NodeInfo<string> info, CancellationToken cancellationToken)
    {
        await guard.CheckAsync(this, info, cancellationToken).ConfigureAwait(false);
        await base.DeletePermanentlyAsync(info, cancellationToken).ConfigureAwait(false);
    }
}

public sealed class GuardedRemoteClientFactory(IRemoteFileSystemClientFactory inner, DeletionGuard guard) : IRemoteFileSystemClientFactory
{
    public IFileSystemClient<string> CreateClient(FileSystemClientParameters parameters) => new GuardedRemoteClient(inner.CreateClient(parameters), guard);
}
