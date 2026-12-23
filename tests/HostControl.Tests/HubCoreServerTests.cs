using System.Net;
using System.Net.Http.Json;
using System.Text;
using HostControl.Hub.Api;
using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.EntityFrameworkCore;

namespace HostControl.Tests;

/// <summary>Adding and enrolling servers, and the log of attempts by callers who are not signed in.</summary>
public sealed class HubCoreServerTests : IAsyncLifetime
{
    private HubCoreHarness _h = null!;

    public async Task InitializeAsync() => _h = await HubCoreHarness.StartAsync();
    public async Task DisposeAsync() => await _h.DisposeAsync();

    // ---- F56 ----

    private async Task<HttpStatusCode> EnrollAsync(string token, string pem, string? hostname = "host", string? ip = null)
    {
        using var http = new HttpClient();
        var request = new HttpRequestMessage(HttpMethod.Post, _h.Base + "/api/agent/enroll")
        {
            Content = JsonContent.Create(new EnrollRequest(token, hostname!, "linux", "amd64", "1", pem), ProtocolJson.Default.EnrollRequest),
        };
        if (ip is not null) request.Headers.Add("X-Test-Ip", ip);
        return (await http.SendAsync(request)).StatusCode;
    }

    [Fact]
    public async Task Failed_anonymous_attempts_are_counted_not_listed()
    {
        for (var i = 1; i <= 5; i++)
            Assert.Equal(HttpStatusCode.Forbidden, await EnrollAsync("wrong", "x", $"evil{i}\n<b>" + new string('x', 5000), "2001:db8:1:2::" + i));
        var row = Assert.Single(await _h.AuditAsync("agent-enroll"));
        Assert.Contains("(5 Versuche in dieser Stunde)", row.Detail);
        Assert.Contains("evil5b", row.Detail);
        Assert.DoesNotContain('<', row.Detail!);
        Assert.True(row.Detail!.Length < 400);
        Assert.Equal(("agent", "2001:db8:1:2::1", false), (row.User, row.Ip, row.Success));

        await EnrollAsync("wrong", "x", ip: "2001:db8:1:3::1");
        await EnrollAsync("wrong", "x", ip: "203.0.113.7");
        await EnrollAsync("wrong", "x", ip: "::ffff:203.0.113.7");
        Assert.Equal(3, (await _h.AuditAsync("agent-enroll")).Count);

        // Other actions are counted on their own.
        var browser = await _h.BrowserAsync(null);
        for (var i = 0; i < 3; i++)
            await HubCoreHarness.PostAsync(browser, "/Enroll", "/Enroll", new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = "AAAAA-AAAAA" }));
        Assert.Contains("(3 Versuche", Assert.Single(await _h.AuditAsync("invite-redeem")).Detail);
    }

    [Fact]
    public async Task Many_addresses_do_not_fill_the_log_and_old_attempts_go()
    {
        await _h.DbAsync(async db =>
        {
            AuditEntry Entry(string action, string user, bool ok, double days, string ip = "192.0.2.1") =>
                new() { Action = action, User = user, Success = ok, At = DateTimeOffset.UtcNow.AddDays(-days), Ip = ip, Detail = "kept" };
            db.Audit.AddRange(Entry("agent-enroll", "agent", false, 91), Entry("login", "-", false, 120), Entry("invite-redeem", "-", false, 91),
                Entry("login", "-", false, 89), Entry("login", "alice", true, 400), Entry("agent-enroll", "agent", true, 400), Entry("restart", "alice", false, 400), Entry("user-role", "-", false, 400));
            db.Audit.AddRange(Enumerable.Range(1, 100).Select(i => Entry("agent-enroll", "agent", false, 0.01, $"198.51.100.{i}")));
            return await db.SaveChangesAsync();
        });
        for (var i = 1; i <= 20; i++) await EnrollAsync("wrong", "x", ip: $"203.0.113.{i}");
        var recent = (await _h.AuditAsync("agent-enroll")).Where(a => a.Id > 108).ToList();
        var others = Assert.Single(recent);
        Assert.Equal("weitere Adressen", others.Ip);
        Assert.Contains("(20 Versuche", others.Detail);

        var old = await _h.DbAsync(db => db.Audit.Where(a => a.At < DateTimeOffset.UtcNow.AddDays(-1)).OrderBy(a => a.Id).ToListAsync());
        Assert.Equal(["login", "login", "agent-enroll", "restart", "user-role"], old.Select(a => a.Action));
    }

    // ---- F16 ----

    [Fact]
    public async Task An_agent_whose_answer_got_lost_may_repeat_its_enrollment()
    {
        // The state after a successful enrollment (the claim itself needs a real database).
        var pem = Signing.ExportPublicPem(_h.AgentKey);
        Task UseAsync(string token, double minutesAgo) => _h.DbAsync(async db =>
        {
            var now = DateTimeOffset.UtcNow;
            db.EnrollmentTokens.Add(new EnrollmentToken { ServerId = _h.Web1, TokenHash = Secrets.Hash(token), ExpiresAt = now.AddHours(1), UsedAt = now.AddMinutes(-minutesAgo) });
            return await db.SaveChangesAsync();
        });
        await UseAsync("used-just-now", 1);
        await UseAsync("used-long-ago", 60);
        using var http = new HttpClient();
        var r = await http.PostAsync(_h.Base + "/api/agent/enroll",
            JsonContent.Create(new EnrollRequest("used-just-now", "host", "linux", "amd64", "1", pem), ProtocolJson.Default.EnrollRequest));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var answer = (await r.Content.ReadFromJsonAsync(ProtocolJson.Default.EnrollResponse))!;
        Assert.Equal((_h.Web1.ToString(), "web1"), (answer.ServerId, answer.Name));
        Assert.NotEmpty(answer.HubPublicKeysPem);

        using var stranger = Signing.CreateKey();
        Assert.Equal(HttpStatusCode.Forbidden, await EnrollAsync("used-just-now", Signing.ExportPublicPem(stranger)));
        Assert.Equal(HttpStatusCode.Forbidden, await EnrollAsync("used-long-ago", pem));
        Assert.Equal(pem, await _h.DbAsync(async db => (await db.Servers.SingleAsync()).AgentPublicKeyPem));
    }

    // ---- F57 ----

    [Fact]
    public async Task The_command_line_adds_a_server_like_the_page_does()
    {
        Assert.Equal(0, await HostControl.Hub.Cli.AdminAsync(_h.Hub.Services, ["server-add", " Web2 ", "HTTPS://Web2-Agent.Example.com:443/"]));
        Assert.Equal("https://web2-agent.example.com", await _h.DbAsync(async db => (await db.Servers.SingleAsync(s => s.Name == "web2")).AgentUrl));
        var added = Assert.Single(await _h.AuditAsync("server-add"));
        Assert.Equal(("cli", "web2", "https://web2-agent.example.com"), (added.User, added.Server, added.Detail));

        // Again: a new token for the same server; another address is refused.
        Assert.Equal(0, await HostControl.Hub.Cli.AdminAsync(_h.Hub.Services, ["server-add", "web2", "https://WEB2-agent.example.com"]));
        Assert.Equal(1, await HostControl.Hub.Cli.AdminAsync(_h.Hub.Services, ["server-add", "web2", "https://other.example.com"]));
        Assert.Equal(2, await HostControl.Hub.Cli.AdminAsync(_h.Hub.Services, ["server-add", "web 3", "https://web3.example.com"]));
        Assert.Single(await _h.AuditAsync("server-add"));
        Assert.Equal(2, (await _h.AuditAsync("server-token")).Count);
    }

    // ---- F75 ----

    [Fact]
    public async Task An_address_longer_than_the_column_is_refused_and_only_a_duplicate_counts_as_existing()
    {
        var http = await _h.ApiAsync("alice", ApiScopes.ServersWrite);
        string Url(int length) => "https://" + string.Join('.', Enumerable.Repeat(new string('a', 60), 5))[..(length - 8)];
        foreach (var r in new[]
                 {
                     await http.PostAsJsonAsync("servers", new ApiAddServerRequest("web2", Url(256))),
                     await http.PutAsJsonAsync("servers/web1/agent-url", new ApiAgentUrlRequest(Url(256))),
                 })
        {
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Contains("255", await HubCoreHarness.ErrorOf(r));
        }
        Assert.False(ServerService.IsValidAgentUrl(Url(256) + "/"));

        _h.OnSaving = db => { if (db.ChangeTracker.Entries<Server>().Any(e => e.State == EntityState.Added)) throw new DbUpdateException("disk full"); };
        Assert.Equal(HttpStatusCode.InternalServerError, (await http.PostAsJsonAsync("servers", new ApiAddServerRequest("web2", "https://web2.example.com"))).StatusCode);
    }
}
