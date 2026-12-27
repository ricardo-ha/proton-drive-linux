using System.Net;
using ProtonDriveLinux.Daemon;
using Xunit;

namespace ProtonDriveLinux.Tests;

public sealed class UpdateTests : TempFolder
{
    private sealed class GitHub(string body, HttpStatusCode code = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken c)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body) });
        }
    }

    private readonly List<string> _notices = [];
    private UpdateCheck Check(HttpMessageHandler github, string current = "0.4.0") => new(github, Version.Parse(current), Base, _notices.Add, TimeProvider.System);
    private static GitHub Latest(string tag) => new($$"""{"tag_name":"{{tag}}"}""");

    [Theory]
    [InlineData("v0.4.1", true), InlineData("v0.10.0", true), InlineData("v1.0.0", true)]
    [InlineData("v0.4.0", false), InlineData("v0.3.9", false)]
    public async Task Only_newer_versions_count(string tag, bool newer)
    {
        using var check = Check(Latest(tag));
        Assert.True(await check.CheckAsync(default));
        Assert.Equal(newer, check.Available is not null);
        Assert.Equal(newer ? 1 : 0, _notices.Count);
    }

    [Theory]
    [InlineData("""{"tag_name":"v9.9.9 <b>click</b>"}"""), InlineData("""{"tag_name":7}"""), InlineData("[]"), InlineData("not json"), InlineData("{}")]
    public async Task Strange_answers_are_ignored(string body)
    {
        using var check = Check(new GitHub(body));
        Assert.False(await check.CheckAsync(default));
        Assert.Null(check.Available); Assert.Empty(_notices);
    }

    [Fact] public async Task Errors_do_not_hide_a_known_update_or_bother_the_user()
    {
        using var check = Check(new GitHub("{}", HttpStatusCode.Forbidden));
        Assert.False(await check.CheckAsync(default)); Assert.Empty(_notices);
    }

    [Fact] public async Task Each_version_is_announced_once_even_after_restarting()
    {
        for (var i = 0; i < 2; i++) { using var check = Check(Latest("v0.5.0")); await check.CheckAsync(default); Assert.NotNull(check.Available); }
        Assert.Single(_notices);
        using var later = Check(Latest("v0.6.0")); await later.CheckAsync(default);
        Assert.Equal(2, _notices.Count);
    }

    [Fact] public async Task Turning_it_off_is_remembered()
    {
        using (var check = Check(Latest("v0.5.0"))) { await check.CheckAsync(default); check.Enabled = false; Assert.Null(check.Available); }
        using var restarted = Check(Latest("v0.5.0"));
        Assert.False(restarted.Enabled); restarted.Enabled = true; Assert.True(restarted.Enabled);
    }

    [Fact] public async Task The_request_says_nothing_about_the_user()
    {
        var github = Latest("v0.4.0"); using var check = Check(github); await check.CheckAsync(default);
        var request = Assert.Single(github.Requests);
        Assert.Equal("https://api.github.com/repos/ricardo-ha/proton-drive-linux/releases/latest", request.RequestUri!.ToString());
        Assert.Equal(["Accept", "User-Agent"], request.Headers.Select(h => h.Key).Order());
        Assert.Equal("proton-drive-linux/0.4.0", request.Headers.UserAgent.ToString());
    }

    [Fact] public void A_required_update_is_announced_once()
    {
        using var check = Check(Latest("v0.4.0")); check.OnRequired(); check.OnRequired();
        Assert.True(check.Required); Assert.Single(_notices);
    }
}
