using ProtonDriveLinux.Fs;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;

namespace ProtonDriveLinux.Tests;

public sealed class GuardTests : TempFolder
{
    private sealed class Clock : TimeProvider { public DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddYears(50); public override DateTimeOffset GetUtcNow() => Now; }

    /// <summary>A cloud where every folder contains the given number of files.</summary>
    private sealed class Cloud(int filesPerFolder) : FileSystemClientDecoratorBase<string>(null!)
    {
        public List<string> Deleted { get; } = [];
        public override async IAsyncEnumerable<NodeInfo<string>> EnumerateAsync(NodeInfo<string> info, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken c)
        {
            for (var i = 0; i < filesPerFolder; i++) yield return Item($"{info.Id}/{i}");
            await Task.CompletedTask;
        }
        public override Task DeleteAsync(NodeInfo<string> info, CancellationToken c) { Deleted.Add(info.Id!); return Task.CompletedTask; }
    }

    private readonly Clock _clock = new();
    private string StateFile => Path.Combine(Base, "blocked");
    private DeletionGuard Guard() => new(StateFile, _clock);
    private static NodeInfo<string> Item(string id, bool folder = false) =>
        new NodeInfo<string>().WithId(id).WithName(id).WithAttributes(folder ? FileAttributes.Directory : FileAttributes.Normal);

    [Fact] public async Task Blocks_after_the_limit_and_stays_blocked_after_restart()
    {
        var cloud = new Cloud(0); var guard = Guard(); var notices = 0; guard.Blocked += () => notices++;
        var client = new GuardedRemoteClient(cloud, guard);
        for (var i = 0; i < 50; i++) await client.DeleteAsync(Item($"{i}"), default);
        for (var i = 0; i < 3; i++) await Assert.ThrowsAnyAsync<FileSystemClientException>(() => client.DeleteAsync(Item("x"), default));
        Assert.Equal(50, cloud.Deleted.Count); Assert.Equal(1, notices);
        var restarted = Guard(); Assert.True(restarted.IsBlocked);
        await Assert.ThrowsAnyAsync<FileSystemClientException>(() => new GuardedRemoteClient(cloud, restarted).DeleteAsync(Item("y"), default));
    }

    [Fact] public async Task A_big_folder_counts_its_contents()
    {
        var cloud = new Cloud(60); var client = new GuardedRemoteClient(cloud, Guard());
        await Assert.ThrowsAnyAsync<FileSystemClientException>(() => client.DeleteAsync(Item("folder", folder: true), default));
        Assert.Empty(cloud.Deleted);
    }

    [Fact] public async Task Accepting_lets_them_through_for_a_while()
    {
        var cloud = new Cloud(60); var guard = Guard(); var client = new GuardedRemoteClient(cloud, guard);
        await Assert.ThrowsAnyAsync<FileSystemClientException>(() => client.DeleteAsync(Item("a", true), default));
        guard.Accept(); await client.DeleteAsync(Item("a", true), default);
        _clock.Now += TimeSpan.FromMinutes(11);
        await Assert.ThrowsAnyAsync<FileSystemClientException>(() => client.DeleteAsync(Item("b", true), default));
        Assert.Equal(["a"], cloud.Deleted);
    }

    [Fact] public async Task Occasional_deletions_never_block()
    {
        var cloud = new Cloud(0); var client = new GuardedRemoteClient(cloud, Guard());
        for (var i = 0; i < 200; i++) { await client.DeleteAsync(Item($"{i}"), default); _clock.Now += TimeSpan.FromSeconds(20); }
        Assert.Equal(200, cloud.Deleted.Count);
    }

    [Fact] public async Task Removing_a_synced_folder_is_not_blocked()
    {
        var cloud = new Cloud(60); var client = new GuardedRemoteClient(cloud, Guard());
        await client.DeleteAsync(NodeInfo<string>.Directory().WithId("root"), default);
        Assert.Single(cloud.Deleted);
    }
}
