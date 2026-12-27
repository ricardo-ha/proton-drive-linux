using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Encodings.Web;
using System.Text.Json;
using DriveLinux.Daemon;

const string Help = """
    Drive Linux: syncs folders with Proton Drive.
    Unofficial third-party application, not supported by Proton.

      drive-linux daemon           Run the service (systemd normally does this)
      drive-linux login            Sign in through the browser
      drive-linux status           Show the status (--json for full details)
      drive-linux add <folder>     Start syncing a folder
      drive-linux remove <folder>  Stop syncing it: local files stay, the cloud copy goes to the Proton trash
      drive-linux pause | resume   Pause or resume syncing
      drive-linux logout           Sign out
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
        case "pause" or "resume" or "logout": return Done(await Send(args[0]));
        default: Console.WriteLine(Help); return args.Length == 0 ? 0 : 2;
    }
}
catch (SocketException)
{
    Console.Error.WriteLine("The service is not running. Start it with: systemctl --user start drive-linux");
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

static bool Confirm()
{
    Console.Write("Your local files will stay, but the copy of this folder in Proton Drive will go to the Proton trash. Continue? [y/N] ");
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
