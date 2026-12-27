using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ProtonDriveLinux.Daemon;

/// <summary>
/// Asks GitHub once a day whether there is a newer version. The request carries nothing about the user or the account.
/// It only tells: installing is up to the user.
/// </summary>
internal sealed partial class UpdateCheck(HttpMessageHandler handler, Version current, string dataFolder, Action<string> notify, TimeProvider time) : IDisposable
{
    public const string ReleasesPage = "https://github.com/ricardo-ha/proton-drive-linux/releases/latest";
    private const string Api = "https://api.github.com/repos/ricardo-ha/proton-drive-linux/releases/latest";
    private static readonly TimeSpan Interval = TimeSpan.FromHours(24), FirstDelay = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.FromHours(1);

    private readonly HttpClient _http = new(handler) { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 1 << 20 };
    private readonly string _offFile = Path.Combine(dataFolder, "update-check-off");
    private readonly string _notifiedFile = Path.Combine(dataFolder, "update-notified");

    /// <summary>The newer version, if any.</summary>
    public Version? Available { get; private set; }

    /// <summary>Proton no longer accepts this version, so syncing has stopped.</summary>
    public bool Required { get; private set; }

    public bool Enabled
    {
        get => !File.Exists(_offFile);
        set
        {
            if (value) File.Delete(_offFile);
            else
            {
                File.WriteAllText(_offFile, string.Empty);
                Available = null;
            }
        }
    }

    public void OnRequired()
    {
        if (Required) return;
        Required = true;
        notify("Proton no longer accepts this version, so your files are not syncing. Update Proton Drive Linux to continue.");
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            var delay = FirstDelay;
            while (true)
            {
                await Task.Delay(delay, time, cancellationToken).ConfigureAwait(false);
                delay = !Enabled || await CheckAsync(cancellationToken).ConfigureAwait(false) ? Interval : RetryDelay;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    /// <returns>Whether GitHub gave a useful answer.</returns>
    public async Task<bool> CheckAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Api);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("proton-drive-linux", current.ToString(3)));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("tag_name", out var tag)
                || tag.ValueKind != JsonValueKind.String || Parse(tag.GetString()!) is not { } latest) return false;

            // The user may have turned it off while GitHub was answering.
            if (!Enabled) return true;
            Available = latest > current ? latest : null;
            if (Available is null || File.Exists(_notifiedFile) && File.ReadAllText(_notifiedFile) == Available.ToString()) return true;
            File.WriteAllText(_notifiedFile, Available.ToString());
            notify($"Version {Available} of Proton Drive Linux is available.");
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return false;
        }
    }

    public void Dispose() => _http.Dispose();

    internal static Version? Parse(string tag) => TagPattern().IsMatch(tag) && Version.TryParse(tag[1..], out var version) ? version : null;

    [GeneratedRegex(@"^v\d{1,5}\.\d{1,5}\.\d{1,5}\z", RegexOptions.CultureInvariant)]
    private static partial Regex TagPattern();
}
