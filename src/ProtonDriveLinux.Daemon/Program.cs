using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Encodings.Web;
using System.Text.Json;
using ProtonDriveLinux.Daemon;

const string Help = """
    Proton Drive Linux: syncs folders with Proton Drive.
    Unofficial third-party application, not supported by Proton.

      proton-drive-linux daemon           Run the service (systemd normally does this)
      proton-drive-linux login            Sign in through the browser
      proton-drive-linux status           Show the status (--json for full details)
      proton-drive-linux add <folder>     Start syncing a folder
      proton-drive-linux remove <folder>  Stop syncing it: local files stay, the cloud copy goes to the Proton trash
      proton-drive-linux my-files on [folder]   Sync all of "My files", with a full local copy (default: ~/ProtonDrive)
      proton-drive-linux my-files off     Stop syncing it. Nothing is deleted, here or in the cloud
      proton-drive-linux my-files reset   Set the local copy aside and download everything again
      proton-drive-linux deletions        Show whether deletions are on hold (add "accept" to send them to the cloud)
      proton-drive-linux pause | resume   Pause or resume syncing
      proton-drive-linux updates [on|off]  Look for a newer version now, or turn the daily check on or off
      proton-drive-linux logout           Sign out
    """;

try
{
    switch (args.FirstOrDefault())
    {
        case "daemon": return await Daemon.RunAsync();
        case "check-services": using (Daemon.Build()) Console.WriteLine("Services OK"); return 0;
        case "status": return Print(await Send("status"), args.Contains("--json"));
        case "login": return await WebLogin();
        case "remove" when args.Length == 2 && !Confirm(): return 1;
        case "add" or "remove" when args.Length == 2: return Done(await Send(args[0], Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[1]))));
        case "my-files" when args.Length >= 2: return await MyFiles(args[1], args.ElementAtOrDefault(2));
        case "updates" when args.Length == 1 || args[1] is "on" or "off": return await Updates(args.ElementAtOrDefault(1) ?? "check");
        case "deletions": return await Deletions(args.ElementAtOrDefault(1) == "accept");
        case "pause" or "resume" or "logout": return Done(await Send(args[0]));
        default: Console.WriteLine(Help); return args.Length == 0 ? 0 : 2;
    }
}
catch (SocketException)
{
    Console.Error.WriteLine("The service is not running. Start it with: systemctl --user start proton-drive-linux");
    return 1;
}

static async Task<JsonElement> Send(string cmd, params string[] args)
{
    using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    await socket.ConnectAsync(new UnixDomainSocketEndPoint(Paths.Socket));
    await using var stream = new NetworkStream(socket);
    await using var writer = new StreamWriter(stream) { AutoFlush = true };
    await writer.WriteLineAsync(JsonSerializer.Serialize(new Request(cmd, args)));
    using var reader = new StreamReader(stream);
    return JsonDocument.Parse(await reader.ReadLineAsync() ?? "{}").RootElement;
}

static async Task<int> MyFiles(string action, string? folder)
{
    switch (action)
    {
        case "on":
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "ProtonDrive")));
            var check = await Send("my-files-check", root);
            if (Text(check, "Error") is { } error) { Console.Error.WriteLine(error); return 1; }
            Console.WriteLine($"Your Proton Drive uses {Size(check, "Used")} in total. Free space on this disk: {Size(check, "Free")}.");
            Console.WriteLine($"\"My files\" will be downloaded to {root} and kept in sync both ways.\nFiles you delete there will also go to the trash in Proton Drive.");
            return Ask("Continue?") ? Done(await Send("my-files-on", root)) : 1;
        case "off": return Done(await Send("my-files-off"));
        case "reset":
            if (!Ask("The local copy will be renamed and everything will be downloaded again. Continue?")) return 1;
            var reply = await Send("my-files-reset");
            if (Text(reply, "aside") is { } aside) Console.WriteLine($"The previous copy is in {aside}");
            return Done(reply);
        default: Console.WriteLine(Help); return 2;
    }
}

static async Task<int> Updates(string action)
{
    var state = await Send("updates", action);
    if (Text(state, "error") is { } error) { Console.Error.WriteLine(error); return 1; }
    if (action != "check") Console.WriteLine($"Daily check for updates: {action}");
    if (action != "off" && !PrintUpdate(state)) Console.WriteLine("This is the latest version.");
    return 0;
}

static bool PrintUpdate(JsonElement s)
{
    var available = Text(s, "updateAvailable");
    if (s.GetProperty("updateRequired").GetBoolean()) Console.WriteLine($"Proton no longer accepts this version: update to keep syncing. {UpdateCheck.ReleasesPage}");
    else if (available is not null) Console.WriteLine($"Version {available} is available: {UpdateCheck.ReleasesPage}");
    else return false;
    return true;
}

static async Task<int> Deletions(bool accept)
{
    if (!(await Send("status")).GetProperty("deletionsBlocked").GetBoolean()) { Console.WriteLine("There are no deletions on hold."); return 0; }
    if (accept) return Ask("The files you deleted on this computer will go to the trash in Proton Drive. Continue?") ? Done(await Send("deletions-accept")) : 1;
    Console.WriteLine("""
        Many files were deleted on this computer in a short time. Their cloud copies have been kept, except for the first few, which are in the Proton trash.

          If you meant to delete them:   proton-drive-linux deletions accept
          If it was a mistake:           restore them from your desktop trash, then run "proton-drive-linux deletions accept",
                                         or, for "My files", run "proton-drive-linux my-files reset"
        """);
    return 0;
}

static string Size(JsonElement e, string name) => $"{e.GetProperty(name).GetInt64() / 1e9:0.0} GB";

static bool Confirm() => Ask("Your local files will stay, but the copy of this folder in Proton Drive will go to the Proton trash. Continue?");

static bool Ask(string question)
{
    Console.Write($"{question} [y/N] ");
    return Console.ReadLine()?.Trim().ToLowerInvariant() is "y" or "yes";
}

static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

static int Done(JsonElement reply)
{
    if (Text(reply, "error") is { } error) { Console.Error.WriteLine(error); return 1; }
    Console.WriteLine("Done.");
    return 0;
}

static int Print(JsonElement s, bool json)
{
    if (json)
    {
        Console.WriteLine(JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return 0;
    }

    var failures = s.GetProperty("problems").GetArrayLength();
    Console.WriteLine($"Status: {Text(s, "status")}{(failures > 0 ? $" with {failures} item(s) not synced" : "")}   Session: {Text(s, "session")} {Text(s, "user")}");
    PrintUpdate(s);
    if (s.GetProperty("deletionsBlocked").GetBoolean()) Console.WriteLine("Many deletions are on hold. See: proton-drive-linux deletions");
    if (Text(s, "error") is { } error) Console.WriteLine($"Error: {error}");
    foreach (var f in s.GetProperty("folders").EnumerateArray()) Console.WriteLine($"  {Text(f, "path")}: {Text(f, "status")} {Text(f, "error")}");
    foreach (var a in s.GetProperty("active").EnumerateArray()) Console.WriteLine($"  … {Text(a, "type")} {Text(a, "name")} {Text(a, "progress")}");
    foreach (var p in s.GetProperty("problems").EnumerateArray()) Console.WriteLine($"  ! {Text(p, "path")}: {Text(p, "error")}");
    return 0;
}

static async Task<int> WebLogin()
{
    var state = await Send("login");
    if (Text(state, "url") is not { } url)
    {
        Console.Error.WriteLine(Text(state, "session") == "Started" ? "You are already signed in." : $"Could not start browser sign-in: {Text(state, "error") ?? Text(state, "session")}");
        return 1;
    }

    Console.WriteLine($"This is a third-party application not officially supported by Proton.\nSign in using your browser. If it does not open, copy this address (do not share it):\n\n{url}\n");
    try { using var p = Process.Start(new ProcessStartInfo("xdg-open", [url]) { RedirectStandardError = true, RedirectStandardOutput = true }); }
    catch (System.ComponentModel.Win32Exception) { }
    for (var i = 0; i < 300; i++)
    {
        await Task.Delay(2000);
        state = await Send("status");
        if (Text(state, "session") == "Started") { Console.WriteLine($"Signed in: {Text(state, "user")}"); return 0; }
        if (Text(state, "session") is "Failed" or "SignedOut" || Text(state, "error") is not null) break;
    }

    Console.Error.WriteLine($"Sign-in was not completed: {Text(state, "error") ?? Text(state, "session")}");
    return 1;
}
