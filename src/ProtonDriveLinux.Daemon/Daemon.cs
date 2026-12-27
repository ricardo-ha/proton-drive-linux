using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using ProtonDriveLinux.Fs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Agent;
using Proton.Drive.Sdk.Sync.Agent.Configuration;
using Proton.Drive.Sdk.Sync.Agent.Mapping;
using Proton.Drive.Sdk.Sync.Agent.Mapping.SyncFolders;
using Proton.Drive.Sdk.Sync.Agent.Services;
using Proton.Drive.Sdk.Sync.Shared;
using Proton.Drive.Sdk.Sync.Shared.Authentication;
using Proton.Drive.Shared;

namespace ProtonDriveLinux.Daemon;

internal sealed record Request(string Cmd, string[]? Args = null);

internal static class Paths
{
    public static string Data { get; } = Environment.GetEnvironmentVariable("PROTON_DRIVE_LINUX_DATA") is { Length: > 0 } d ? d
        : Path.Combine(Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } x ? x
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local/share"), "proton-drive-linux");

    public static string Socket => Path.Combine(Data, "control.sock");
}

internal static class Daemon
{
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public static ServiceProvider Build()
    {
        Directory.CreateDirectory(Paths.Data, Private);
        File.SetUnixFileMode(Paths.Data, Private);

        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "config.json"))
            .AddInMemoryCollection(new AppRuntimeConfigurationSource(Paths.Data))
            .Build();

        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .AddLogging(b => b
                .SetMinimumLevel(Environment.GetEnvironmentVariable("PROTON_DRIVE_LINUX_DEBUG") == "1" ? LogLevel.Debug : LogLevel.Information)
                .AddFilter("System.Net.Http", LogLevel.Warning)
                .AddSimpleConsole(o => { o.SingleLine = true; o.IncludeScopes = false; o.ColorBehavior = Microsoft.Extensions.Logging.Console.LoggerColorBehavior.Disabled; }))
            .AddSyncAgentServices()
            .AddLinuxServices()
            .AddSingleton(p => new UpdateCheck(
                new HttpClientHandler(), typeof(Daemon).Assembly.GetName().Version!, Paths.Data, text => State.Notify("Update available", text), p.GetRequiredService<TimeProvider>()))
            .AddSingleton<State>()
            .AddSingleton<ISessionStateAware>(p => p.GetRequiredService<State>())
            .AddSingleton<Proton.Drive.Shared.Update.IUpdateRequiredAware>(p => p.GetRequiredService<State>())
            .AddSingleton<ISyncAgentStateAware>(p => p.GetRequiredService<State>())
            .AddSingleton<ISyncStateAware>(p => p.GetRequiredService<State>())
            .AddSingleton<ISyncFoldersAware>(p => p.GetRequiredService<State>())
            .AddSingleton<ISyncActivityAware>(p => p.GetRequiredService<State>())
            .AddSingleton<Proton.Drive.Sdk.Sync.Agent.Account.IUserStateAware>(p => p.GetRequiredService<State>());

        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
        provider.InitializeSyncAgentServices();
        return provider;
    }

    public static async Task<int> RunAsync()
    {
        Directory.CreateDirectory(Paths.Data, Private);
        // Two services sharing the same state could corrupt it.
        FileStream instance;
        try { instance = new FileStream(Path.Combine(Paths.Data, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { Console.Error.WriteLine("The proton-drive-linux service is already running."); return 1; }

        await using var held = instance;
        await using var provider = Build();
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("ProtonDriveLinux");

        using var stop = new CancellationTokenSource();
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.Cancel(); });
        using var intr = PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; stop.Cancel(); });

        foreach (var service in provider.GetServices<IStartableService>()) await service.StartAsync(stop.Token);
        provider.GetRequiredService<ISyncLifecycleService>().Enable();
        await provider.GetRequiredService<IStatefulSessionService>().StartSessionAsync();

        File.Delete(Paths.Socket);
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(Paths.Socket));
        File.SetUnixFileMode(Paths.Socket, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        listener.Listen();
        logger.LogInformation("Service running");
        _ = provider.GetRequiredService<UpdateCheck>().RunAsync(stop.Token);

        try
        {
            while (true)
            {
                var client = await listener.AcceptAsync(stop.Token);
                _ = ServeAsync(client, provider, logger);
            }
        }
        catch (OperationCanceledException) { }

        logger.LogInformation("Shutting down");
        File.Delete(Paths.Socket);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try { await Task.WhenAll(provider.GetServices<IStoppableService>().Select(s => s.StopAsync(limit.Token))).WaitAsync(limit.Token); }
        catch (OperationCanceledException) { logger.LogWarning("Shutdown took too long"); }
        return 0;
    }

    private static async Task ServeAsync(Socket socket, IServiceProvider services, ILogger logger)
    {
        try
        {
            await using var stream = new NetworkStream(socket, ownsSocket: true);
            using var reader = new StreamReader(stream);
            await using var writer = new StreamWriter(stream) { AutoFlush = true };
            if (await reader.ReadLineAsync() is not { } line) return;
            object result;
            try { result = await HandleAsync(JsonSerializer.Deserialize<Request>(line)!, services); }
            catch (Exception ex)
            {
                logger.LogWarning("Command failed: {Type}", ex.GetType().Name);
                result = new { error = ex.Message };
            }

            await writer.WriteLineAsync(JsonSerializer.Serialize(result));
        }
        catch (IOException) { }
    }

    private static async Task<object> HandleAsync(Request request, IServiceProvider services)
    {
        var args = request.Args ?? [];
        var state = services.GetRequiredService<State>();
        var auth = services.GetRequiredService<IAuthenticationService>();
        var folders = services.GetRequiredService<ISyncFolderService>();
        var ok = new { ok = true };
        switch (request.Cmd)
        {
            case "status": return state.Snapshot();
            case "login": await auth.StartWebSignInAsync(); return state.Snapshot();
            case "check": auth.CheckWebSignInNow(); return state.Snapshot();
            case "login-cancel": await auth.CancelAuthenticationAsync(); return state.Snapshot();
            case "logout": await services.GetRequiredService<IStatefulSessionService>().EndSessionAsync(); return ok;
            case "updates":
                var updates = services.GetRequiredService<UpdateCheck>();
                if (args[0] is "on" or "off") updates.Enabled = args[0] == "on";
                if (updates.Enabled && !await updates.CheckAsync(CancellationToken.None)) return new { error = "GitHub could not be reached to look for updates" };
                return state.Snapshot();
            case "pause": services.GetRequiredService<ISyncService>().PauseUntil(null); return ok;
            case "resume": services.GetRequiredService<ISyncService>().Resume(); return ok;
            case "add":
                var verdict = folders.ValidateSyncFolder(args[0], []);
                if (verdict != SyncFolderValidationResult.Succeeded) return new { error = $"That folder cannot be synced: {verdict}" };
                await folders.AddHostDeviceFoldersAsync([args[0]], CancellationToken.None);
                return ok;
            case "remove":
                if (state.Folders.FirstOrDefault(f => f.LocalPath == args[0]) is not { } folder) return new { error = "That folder is not being synced" };
                await folders.RemoveHostDeviceFolderAsync(folder, CancellationToken.None);
                return ok;
            case "my-files-check": return CheckMyFiles(args[0], state, folders);
            case "my-files-on":
                var check = CheckMyFiles(args[0], state, folders);
                if (check.Error is not null) return new { error = check.Error };
                await folders.SetAccountRootFolderAsync(args[0]);
                return ok;
            case "my-files-off": return await RemoveMyFilesAsync(services, state) ? ok : new { error = "\"My files\" is not being synced" };
            case "my-files-reset": return await ResetMyFilesAsync(services, state, folders);
            case "deletions-accept":
                services.GetRequiredService<DeletionGuard>().Accept();
                await services.GetRequiredService<ISyncService>().RestartAsync();
                return ok;
            default: return new { error = "Unknown command" };
        }
    }

    private sealed record MyFilesCheck(string? Error, long Used, long Free);

    private static MyFilesCheck CheckMyFiles(string root, State state, ISyncFolderService folders)
    {
        const long margin = 10L << 30;
        var used = state.User.UsedDriveSpace;
        if (state.Session.Status is not SessionStatus.Started) return new("Sign in first: proton-drive-linux login", 0, 0);
        if (state.User.IsEmpty) return new("The account details are not available yet. Try again in a few seconds", 0, 0);
        if (state.MyFiles is not null) return new("\"My files\" is already being synced", 0, 0);

        if (File.Exists(root) || (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any()))
            return new($"\"{root}\" already exists and is not empty", 0, 0);

        Directory.CreateDirectory(root);
        var verdict = folders.ValidateAccountRootFolder(root);
        if (verdict != SyncFolderValidationResult.Succeeded) return new($"That folder cannot be used: {verdict}", 0, 0);
        var free = Volumes.Find(root)?.AvailableFreeSpace ?? 0;
        return new(free < used + margin ? "There is not enough free space for a full copy" : null, used, free);
    }

    private static async Task<bool> RemoveMyFilesAsync(IServiceProvider services, State state)
    {
        using var mappings = await services.GetRequiredService<IMappingRegistry>().GetMappingsAsync(CancellationToken.None);
        if (mappings.GetActive().FirstOrDefault(m => m.Type is Proton.Drive.Sdk.Sync.Shared.MappingType.CloudFiles) is not { } mapping) return false;
        mappings.Delete(mapping);
        return true;
    }

    /// <summary>Sets the local copy aside and downloads "My files" again from the cloud.</summary>
    private static async Task<object> ResetMyFilesAsync(IServiceProvider services, State state, ISyncFolderService folders)
    {
        if (state.MyFiles is not { } myFiles) return new { error = "\"My files\" is not being synced" };
        var root = myFiles.LocalPath;
        await RemoveMyFilesAsync(services, state);
        for (var i = 0; state.MyFiles is not null; i++)
        {
            if (i == 60) return new { error = "Could not stop syncing \"My files\"" };
            await Task.Delay(500);
        }

        var aside = $"{root}-{DateTime.Now:yyyyMMdd-HHmmss}";
        if (Directory.Exists(root)) Directory.Move(root, aside);
        services.GetRequiredService<DeletionGuard>().Clear();
        await folders.SetAccountRootFolderAsync(root);
        return new { ok = true, aside };
    }
}
