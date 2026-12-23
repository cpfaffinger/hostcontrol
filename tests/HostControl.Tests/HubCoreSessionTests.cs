using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HostControl.Hub.Data;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HostControl.Tests;

/// <summary>Sign-in, sessions, the error page and the log page, with the hub's own pages and real cookies.</summary>
public sealed class HubCoreSessionTests : IAsyncLifetime
{
    private HubCoreHarness _h = null!;
    private bool _databaseDown;

    public async Task InitializeAsync() => _h = await HubCoreHarness.StartAsync(s =>
    {
        s.AddSingleton<List<(string UserId, UserPasskeyInfo Key)>>();
        s.AddScoped<IUserStore<HubUser>, PasskeysInMemory>();
        // The session check reads the user; without a database it throws.
        s.PostConfigure<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme, o =>
        {
            var check = o.Events.OnValidatePrincipal;
            o.Events.OnValidatePrincipal = c => _databaseDown ? throw new InvalidOperationException("database is down") : check(c);
        });
    }, app => app.MapMethods("/test/fail", ["GET", "POST"], IResult () => throw new InvalidOperationException("secret detail")));

    public async Task DisposeAsync() => await _h.DisposeAsync();

    /// <summary>The in-memory provider cannot read the JSON column in which Identity keeps a passkey.</summary>
    private sealed class PasskeysInMemory(HubDbContext db, List<(string UserId, UserPasskeyInfo Key)> keys) : UserStore<HubUser, IdentityRole, HubDbContext>(db)
    {
        public override Task AddOrUpdatePasskeyAsync(HubUser user, UserPasskeyInfo passkey, CancellationToken ct)
        {
            keys.RemoveAll(k => k.Key.CredentialId.SequenceEqual(passkey.CredentialId));
            keys.Add((user.Id, passkey));
            return Task.CompletedTask;
        }

        public override async Task<HubUser?> FindByPasskeyIdAsync(byte[] id, CancellationToken ct) =>
            keys.Where(k => k.Key.CredentialId.SequenceEqual(id)).Select(k => k.UserId).FirstOrDefault() is { } user ? await FindByIdAsync(user, ct) : null;

        public override Task<IList<UserPasskeyInfo>> GetPasskeysAsync(HubUser user, CancellationToken ct) =>
            Task.FromResult<IList<UserPasskeyInfo>>(keys.Where(k => k.UserId == user.Id).Select(k => k.Key).ToList());

        public override Task<UserPasskeyInfo?> FindPasskeyAsync(HubUser user, byte[] id, CancellationToken ct) =>
            Task.FromResult(keys.Where(k => k.UserId == user.Id && k.Key.CredentialId.SequenceEqual(id)).Select(k => k.Key).FirstOrDefault());

        public override Task RemovePasskeyAsync(HubUser user, byte[] id, CancellationToken ct)
        {
            keys.RemoveAll(k => k.UserId == user.Id && k.Key.CredentialId.SequenceEqual(id));
            return Task.CompletedTask;
        }
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static async Task<bool> SignedInAsync(HttpClient browser) => (await browser.GetAsync("/Account")).StatusCode == HttpStatusCode.OK;

    // ---- F65 ----

    [Fact]
    public async Task Signing_out_ends_every_session_of_the_user_also_a_copied_cookie()
    {
        var (laptop, phone, bob) = (await _h.BrowserAsync("alice"), await _h.BrowserAsync("alice"), await _h.BrowserAsync("bob"));
        Assert.True(await SignedInAsync(laptop) && await SignedInAsync(phone) && await SignedInAsync(bob));
        var r = await HubCoreHarness.PostAsync(laptop, "/Account", "/Logout");
        Assert.Equal("/Login", r.Headers.Location?.OriginalString);
        Assert.False(await SignedInAsync(laptop));
        Assert.False(await SignedInAsync(phone));
        Assert.True(await SignedInAsync(bob));
        Assert.True(Assert.Single(await _h.AuditAsync("logout")).Success);
    }

    /// <summary>The database refuses to change a user this many times, as it does when somebody else saved them at the same moment.</summary>
    private void RefuseUserChanges(int times) => _h.OnSaving = db =>
    {
        if (db.ChangeTracker.Entries<HubUser>().Any(e => e.State == EntityState.Modified) && times-- > 0) throw new DbUpdateConcurrencyException("changed");
    };

    [Theory]
    [InlineData(1, true)] // two tabs sign out at once: tried again
    [InlineData(100, false)]
    public async Task Signing_out_works_also_when_the_user_is_changed_at_the_same_moment(int refusals, bool ended)
    {
        var (laptop, phone) = (await _h.BrowserAsync("alice"), await _h.BrowserAsync("alice"));
        RefuseUserChanges(refusals);
        var r = await HubCoreHarness.PostAsync(laptop, "/Account", "/Logout");
        Assert.Equal("/Login", r.Headers.Location?.OriginalString);
        Assert.False(await SignedInAsync(laptop));
        Assert.Equal(!ended, await SignedInAsync(phone));
        Assert.Equal(ended, Assert.Single(await _h.AuditAsync("logout")).Success);
    }

    // ---- F64 ----

    [Theory]
    [InlineData(0)]
    [InlineData(1)] // somebody else changes the user at the same moment: tried again
    public async Task Removing_a_passkey_ends_the_other_sessions_and_keeps_this_one(int refusals)
    {
        await using (var scope = _h.Hub.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<HubUser>>();
            var alice = (await users.FindByNameAsync("alice"))!;
            foreach (var n in new byte[] { 1, 2 })
                Assert.True((await users.AddOrUpdatePasskeyAsync(alice, new UserPasskeyInfo([n], [1], DateTimeOffset.UtcNow, 0, null, true, false, false, [], []) { Name = "Key " + n })).Succeeded);
        }
        var (here, lost) = (await _h.BrowserAsync("alice"), await _h.BrowserAsync("alice"));
        Assert.Contains("auf allen anderen Geräten ab", WebUtility.HtmlDecode(await here.GetStringAsync("/Account")));
        Assert.True(await SignedInAsync(lost));
        RefuseUserChanges(refusals);
        await HubCoreHarness.PostAsync(here, "/Account", "/Account?handler=Delete",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["id"] = Convert.ToBase64String([1]) }));
        Assert.True(await SignedInAsync(here));
        Assert.False(await SignedInAsync(lost));
        Assert.Equal("Key 1", Assert.Single(await _h.AuditAsync("passkey-delete")).Detail);
    }

    // ---- the way that works ----

    [Fact]
    public async Task A_passkey_is_registered_signs_in_after_signing_out_and_is_removed()
    {
        // As every browser does with a POST; Identity compares it with the origin the passkey has signed.
        async Task<HttpClient> DeviceAsync(string? user = null)
        {
            var http = await _h.BrowserAsync(user);
            http.DefaultRequestHeaders.Add("Origin", _h.Base);
            return http;
        }

        var browser = await DeviceAsync("alice");
        var (laptop, phone) = (new Authenticator(_h.Base), new Authenticator(_h.Base));
        foreach (var key in new[] { laptop, phone })
        {
            var options = await (await HubCoreHarness.PostAsync(browser, "/Account", "/Account?handler=Options")).Content.ReadAsStringAsync();
            var added = await HubCoreHarness.PostAsync(browser, "/Account", "/Account?handler=Register", key.Create(options));
            Assert.True(added.IsSuccessStatusCode, await added.Content.ReadAsStringAsync());
        }
        await HubCoreHarness.PostAsync(browser, "/Account", "/Logout");
        Assert.False(await SignedInAsync(browser));

        foreach (var key in new[] { laptop, phone })
        {
            var device = await DeviceAsync();
            var options = await (await HubCoreHarness.PostAsync(device, "/Login", "/Login?handler=Options")).Content.ReadAsStringAsync();
            var verified = await HubCoreHarness.PostAsync(device, "/Login", "/Login?handler=Verify&returnUrl=%2FAudit", key.Get(options));
            Assert.Equal("/Audit", JsonDocument.Parse(await verified.Content.ReadAsStringAsync()).RootElement.GetProperty("redirect").GetString());
            Assert.True(await SignedInAsync(device));
            browser = device;
        }
        Assert.Equal([("alice", true), ("alice", true)], (await _h.AuditAsync("login")).Select(a => (a.User, a.Success)));

        // The laptop is lost: its passkey goes, and signs nobody in any more.
        await HubCoreHarness.PostAsync(browser, "/Account", "/Account?handler=Delete",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["id"] = Convert.ToBase64String(laptop.Id) }));
        Assert.True(await SignedInAsync(browser));
        var thief = await DeviceAsync();
        var request = await (await HubCoreHarness.PostAsync(thief, "/Login", "/Login?handler=Options")).Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await HubCoreHarness.PostAsync(thief, "/Login", "/Login?handler=Verify", laptop.Get(request))).StatusCode);
        Assert.False(await SignedInAsync(thief));
    }

    /// <summary>What a browser and its passkey answer (WebAuthn, attestation "none", ES256).</summary>
    private sealed class Authenticator(string origin)
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private string _user = "";

        public byte[] Id { get; } = RandomNumberGenerator.GetBytes(16);

        public StringContent Create(string options)
        {
            var o = JsonDocument.Parse(options).RootElement;
            _user = o.GetProperty("user").GetProperty("id").GetString()!;
            var q = _key.ExportParameters(false).Q;
            // CBOR: {1: 2, 3: -7, -1: 1, -2: x, -3: y} is the public key, {"fmt": "none", "attStmt": {}, "authData": ...} the answer.
            byte[] cose = [0xA5, 0x01, 0x02, 0x03, 0x26, 0x20, 0x01, 0x21, 0x58, 0x20, .. q.X!, 0x22, 0x58, 0x20, .. q.Y!];
            byte[] data = [.. AuthenticatorData(0x45), .. new byte[16], 0, (byte)Id.Length, .. Id, .. cose]; // flags: present, verified, key included
            byte[] answer = [0xA3, 0x63, .. "fmt"u8, 0x64, .. "none"u8, 0x67, .. "attStmt"u8, 0xA0, 0x68, .. "authData"u8, 0x58, (byte)data.Length, .. data];
            return Credential(new { clientDataJSON = Url(ClientData("webauthn.create", o)), attestationObject = Url(answer), transports = new[] { "internal" } });
        }

        public StringContent Get(string options)
        {
            var client = ClientData("webauthn.get", JsonDocument.Parse(options).RootElement);
            var data = AuthenticatorData(0x05);
            var signature = _key.SignData([.. data, .. SHA256.HashData(client)], HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            return Credential(new { clientDataJSON = Url(client), authenticatorData = Url(data), signature = Url(signature), userHandle = _user });
        }

        private static string Url(byte[] bytes) => System.Buffers.Text.Base64Url.EncodeToString(bytes);

        private byte[] AuthenticatorData(byte flags) => [.. SHA256.HashData(Encoding.UTF8.GetBytes(new Uri(origin).Host)), flags, 0, 0, 0, 0];

        private byte[] ClientData(string type, JsonElement options) =>
            JsonSerializer.SerializeToUtf8Bytes(new { type, challenge = options.GetProperty("challenge").GetString(), origin, crossOrigin = false });

        private StringContent Credential<T>(T response) => Json(JsonSerializer.Serialize(new
        {
            credential = JsonSerializer.Serialize(new { id = Url(Id), rawId = Url(Id), type = "public-key", response, clientExtensionResults = new { }, authenticatorAttachment = "platform" }),
            name = "Gerät",
        }));
    }

    // ---- F76 ----

    [Theory]
    [InlineData("{\"credential\":\"{}\"}")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("no json")]
    public async Task A_passkey_answer_that_came_too_late_says_so(string body)
    {
        var login = await HubCoreHarness.PostAsync(await _h.BrowserAsync(null), "/Login", "/Login?handler=Verify", Json(body));
        Assert.Equal(HttpStatusCode.BadRequest, login.StatusCode);
        Assert.Contains("Zeit abgelaufen", System.Text.Json.JsonDocument.Parse(await login.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
        Assert.False(Assert.Single(await _h.AuditAsync("login")).Success);

        var account = await HubCoreHarness.PostAsync(await _h.BrowserAsync("alice"), "/Account", "/Account?handler=Register", Json(body));
        Assert.Equal(HttpStatusCode.BadRequest, account.StatusCode);

        // A new device with a one-time code.
        string code;
        await using (var scope = _h.Hub.Services.CreateAsyncScope())
            code = (await scope.ServiceProvider.GetRequiredService<HostControl.Hub.Services.InviteService>().CreateAsync("vic", "test")).Code;
        var device = await _h.BrowserAsync(null);
        await HubCoreHarness.PostAsync(device, "/Enroll", "/Enroll", new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = code }));
        var enroll = await HubCoreHarness.PostAsync(device, "/Enroll", "/Enroll?handler=Register", Json(body));
        Assert.Equal(HttpStatusCode.BadRequest, enroll.StatusCode);
        Assert.Contains("Zeit abgelaufen", System.Text.Json.JsonDocument.Parse(await enroll.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
        Assert.Equal(["alice", "vic"], (await _h.AuditAsync("passkey-add")).Select(a => a.User));
    }

    // ---- F59, F98 ----

    [Fact]
    public async Task The_error_page_needs_no_database_and_has_a_request_number_after_a_post_too()
    {
        var browser = await _h.BrowserAsync("alice");
        foreach (var down in new[] { false, true })
        {
            _databaseDown = down;
            foreach (var r in new[] { await browser.GetAsync("/test/fail"), await browser.PostAsync("/test/fail", null) })
            {
                Assert.Equal(HttpStatusCode.InternalServerError, r.StatusCode);
                var page = await r.Content.ReadAsStringAsync();
                Assert.Contains("Da ist etwas schiefgegangen", page);
                Assert.Matches("Anfrage <code>[^<]{8,}</code>", page);
                Assert.DoesNotContain("secret detail", page);
            }
        }
        // The API keeps its JSON.
        _databaseDown = false;
        _h.Agent = (_, _) => throw new InvalidOperationException("secret detail");
        var api = await (await _h.ApiAsync("vic", "units:read")).GetAsync("servers/web1/units/dockerweb/dev1");
        Assert.Equal((HttpStatusCode.InternalServerError, "internal error in the hub"), (api.StatusCode, await HubCoreHarness.ErrorOf(api)));
    }

    // ---- F92 ----

    [Fact]
    public async Task The_log_page_filters_and_pages()
    {
        await _h.DbAsync(async db =>
        {
            AuditEntry Entry(string user, string action, string server, string? unit, string detail) =>
                new() { User = user, Action = action, Server = server, Unit = unit, Detail = detail, Success = true };
            db.Audit.AddRange(
                Entry("monitor", "monitor-restarted", "web1", "dockerweb/shop", "first-of-all"),
                Entry("monitor", "monitor-restarted", "web9", "dockerweb/shop", "other-server"),
                Entry("alice", "restart", "web1", "dockerweb/dev1", "by-hand"),
                Entry("alice [bot]", "backup-restore 3", "web1", "dockerweb/dev1", "by-token"),
                Entry("alicia", "restart", "web1", "dockerweb/dev1", "someone-else"));
            await db.SaveChangesAsync();
            db.Audit.AddRange(Enumerable.Range(1, 520).Select(i => Entry("auto", "noise", "web1", null, $"noise-{i:000}")));
            return await db.SaveChangesAsync();
        });
        var browser = await _h.BrowserAsync("vic");
        async Task<string> Page(string query) => WebUtility.HtmlDecode(await browser.GetStringAsync("/Audit" + query));

        var all = await Page("");
        Assert.DoesNotContain("first-of-all", all);
        var older = System.Text.RegularExpressions.Regex.Match(all, "href=\"(/Audit\\?before=\\d+)\"").Groups[1].Value;
        var next = await Page(older["/Audit".Length..]);
        Assert.Contains("first-of-all", next);
        Assert.Contains("noise-020", next);
        Assert.DoesNotContain("noise-021", next);
        Assert.DoesNotContain("Ältere Einträge", next);

        // The link of the server page.
        var monitor = await Page("?user=monitor&server=web1");
        Assert.Contains("first-of-all", monitor);
        Assert.DoesNotContain("other-server", monitor);
        Assert.DoesNotContain("noise-", monitor);
        Assert.Contains("value=\"monitor\"", monitor);

        var alice = await Page("?user=alice&server=&unit=&action=");
        Assert.Contains("by-hand", alice);
        Assert.Contains("by-token", alice);
        Assert.DoesNotContain("someone-else", alice);
        Assert.Contains("by-token", await Page("?action=backup-restore&unit=dev1"));
        Assert.DoesNotContain("by-hand", await Page("?action=backup-restore&unit=dockerweb/dev1"));
        Assert.Contains("Keine passenden Einträge", await Page("?server=nope"));
        // Filters go along to the next page.
        Assert.Matches("href=\"/Audit\\?user=auto&server=web1&before=\\d+\"", await Page("?user=auto&server=web1"));
    }

    // ---- F60: the form that creates tokens ----

    [Fact]
    public async Task The_token_form_warns_of_user_administration_and_leaves_it_out_of_the_preset()
    {
        var alice = await _h.BrowserAsync("alice");
        var page = WebUtility.HtmlDecode(await alice.GetStringAsync("/Tokens"));
        Assert.Contains("außer Aktionen auf Produktion und Änderungen an Benutzern", page);
        Assert.Contains("Vorsicht", page);
        Assert.Matches("value=\"users:write\"[^>]*data-production=\"true\"", page);
        Assert.Matches("value=\"servers:write\"[^>]*data-production=\"false\"", page);
        await HubCoreHarness.PostAsync(alice, "/Tokens", "/Tokens?handler=Create",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["name"] = "script", ["access"] = "write", ["days"] = "90" }));
        var scopes = (await _h.DbAsync(db => db.ApiTokens.SingleAsync(t => t.Name == "script"))).Scopes;
        Assert.Contains("servers:write", scopes);
        Assert.DoesNotContain("users:write", scopes);
    }
}
