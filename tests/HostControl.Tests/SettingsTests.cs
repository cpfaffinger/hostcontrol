using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using HostControl.Hub.Data;
using HostControl.Hub.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HostControl.Tests;

public sealed class SettingsTests
{
    private readonly string _db = "settings-" + Guid.NewGuid();
    private readonly IDataProtectionProvider _protection = new EphemeralDataProtectionProvider();

    private (SettingsStore Store, HubOptions Options, ServiceProvider Services) Hub(HubOptions? start = null)
    {
        var o = start ?? new HubOptions();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<HubDbContext>(b => b.UseInMemoryDatabase(_db));
        services.Configure<Microsoft.AspNetCore.Identity.IdentityOptions>(x => x.Stores.SchemaVersion = Microsoft.AspNetCore.Identity.IdentitySchemaVersions.Version3);
        var sp = services.BuildServiceProvider();
        var store = new SettingsStore(sp.GetRequiredService<IServiceScopeFactory>(), Options.Create(o), _protection, NullLogger<SettingsStore>.Instance);
        return (store, o, sp);
    }

    private async Task<Dictionary<string, HubSetting>> RowsAsync(ServiceProvider sp)
    {
        await using var scope = sp.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<HubDbContext>().Settings.AsNoTracking().ToDictionaryAsync(r => r.Key);
    }

    [Fact]
    public async Task First_start_takes_the_environment_over_once_then_the_database_counts()
    {
        var env = new HubOptions { ImageProductionDelayHours = 12, AgentUrlTemplate = "https://{name}-agent.example.com" };
        env.Dns.CloudflareApiToken = "cf-secret";
        var (store, _, sp) = Hub(env);
        await store.LoadAsync();

        var rows = await RowsAsync(sp);
        Assert.Equal(SettingsStore.All.Count, rows.Count);
        Assert.Equal("12", rows["ImageProductionDelayHours"].Value);
        Assert.Equal("environment", rows["ImageProductionDelayHours"].UpdatedBy);
        Assert.StartsWith("enc:", rows["Dns:CloudflareApiToken"].Value);
        Assert.DoesNotContain("cf-secret", rows["Dns:CloudflareApiToken"].Value);

        // Restart without those environment variables: the stored values apply, the secret decrypted.
        var (again, fresh, _) = Hub();
        await again.LoadAsync();
        Assert.Equal(12, fresh.ImageProductionDelayHours);
        Assert.Equal("https://{name}-agent.example.com", fresh.AgentUrlTemplate);
        Assert.Equal("cf-secret", fresh.Dns.CloudflareApiToken);

        // A different environment later changes nothing.
        var (third, other, _) = Hub(new HubOptions { ImageProductionDelayHours = 48 });
        await third.LoadAsync();
        Assert.Equal(12, other.ImageProductionDelayHours);
    }

    [Fact]
    public async Task Saving_checks_everything_and_applies_at_once()
    {
        var (store, o, sp) = Hub();
        await store.LoadAsync();

        var (none, errors) = await store.SaveAsync(new Dictionary<string, string?>
        {
            ["Mail:Host"] = "smtp.example.com", ["Mail:Port"] = "99999", ["Mail:To"] = "ops@example.com, kaputt",
            ["ImageUpdateWindow"] = "3 Uhr", ["ImageUpdateTimeZone"] = "Mars/Olympus",
        }, new HashSet<string>(), "cp");
        Assert.Empty(none);
        Assert.Equal(["ImageUpdateTimeZone", "ImageUpdateWindow", "Mail:Port", "Mail:To"], errors.Keys.Order());
        Assert.Equal("", o.Mail.Host); // nothing stored when one value is wrong
        // A window without length would never open, and nothing would be updated any more.
        (_, errors) = await store.SaveAsync(new Dictionary<string, string?> { ["ImageUpdateWindow"] = "03:00-03:00" }, new HashSet<string>(), "cp");
        Assert.Equal(["ImageUpdateWindow"], errors.Keys);

        var (changed, ok) = await store.SaveAsync(new Dictionary<string, string?>
        {
            ["Mail:Host"] = " smtp.example.com ", ["Mail:Port"] = "465", ["Mail:Security"] = "ssl", ["Mail:Auth"] = "login",
            ["Mail:User"] = "hub", ["Mail:Password"] = "s3cr3t-pw", ["Mail:To"] = "a@example.com;b@example.com",
            ["ImageUpdateWindow"] = "02:30 – 04:00", ["ImageAutoUpdate"] = "false", ["ComposeAutoUpdate"] = "true",
        }, new HashSet<string>(), "cp");
        Assert.Empty(ok);
        Assert.Contains("Mail:Password", changed);
        Assert.Equal(("smtp.example.com", 465, "ssl", "login", "s3cr3t-pw"), (o.Mail.Host, o.Mail.Port, o.Mail.Security, o.Mail.Auth, o.Mail.Password));
        Assert.Equal("a@example.com, b@example.com", o.Mail.To);
        Assert.Equal("02:30-04:00", o.ImageUpdateWindow);
        Assert.False(o.ImageAutoUpdate);
        Assert.DoesNotContain("s3cr3t-pw", store.Describe(changed));
        Assert.Contains("Mail:Password (geheim)", store.Describe(changed));
        Assert.Equal("cp", (await RowsAsync(sp))["Mail:Host"].UpdatedBy);

        // An empty secret keeps the stored one, "clear" removes it; unchanged values are not written again.
        var (kept, _) = await store.SaveAsync(new Dictionary<string, string?> { ["Mail:Password"] = "", ["Mail:Host"] = "smtp.example.com" },
            new HashSet<string>(), "cp");
        Assert.DoesNotContain("Mail:Password", kept);
        Assert.Equal("s3cr3t-pw", o.Mail.Password);
        Assert.Equal("", store.Value(SettingsStore.Find("Mail:Password")!));
        Assert.True(store.HasSecret(SettingsStore.Find("Mail:Password")!));
        await store.SaveAsync(new Dictionary<string, string?>(), new HashSet<string> { "Mail:Password" }, "cp");
        Assert.Equal("", o.Mail.Password);
    }

    [Fact]
    public void Every_setting_reads_back_what_it_writes()
    {
        var o = new HubOptions();
        foreach (var d in SettingsStore.All)
        {
            var current = d.Get(o);
            var (value, error) = d.Normalize(current);
            if (d.Type is SettingType.Secret or SettingType.Text or SettingType.Addresses) Assert.Null(error);
            else Assert.True(error is null, $"{d.Key}: default '{current}' does not pass its own check: {error}");
            d.Set(o, value!);
            Assert.Equal(value, d.Get(o));
            Assert.Contains(SettingsStore.Sections, s => s.Id == d.Section);
        }
        Assert.Equal(SettingsStore.All.Count, SettingsStore.All.Select(d => d.Key).Distinct().Count());
    }

    [Fact]
    public async Task Secrets_are_the_same_before_and_after_a_restart()
    {
        var (store, o, _) = Hub();
        await store.LoadAsync();
        // A space may belong to a password, the line break of a paste does not.
        var (_, errors) = await store.SaveAsync(new Dictionary<string, string?> { ["Mail:Password"] = " p w \r\n" }, new HashSet<string>(), "cp");
        Assert.Empty(errors);
        Assert.Equal(" p w ", o.Mail.Password);
        var (again, fresh, _) = Hub();
        await again.LoadAsync();
        Assert.Equal(" p w ", fresh.Mail.Password);

        // Nothing but a pasted line break is an empty field: the stored password stays.
        var (changed, _) = await store.SaveAsync(new Dictionary<string, string?> { ["Mail:Password"] = "\r\n" }, new HashSet<string>(), "cp");
        Assert.Empty(changed);
        Assert.Equal(" p w ", o.Mail.Password);

        (_, errors) = await store.SaveAsync(new Dictionary<string, string?>
        {
            ["Mail:Password"] = "a\u0000b", ["Dns:CloudflareApiToken"] = new string('x', 1200), ["Mail:Host"] = "smtp.example.com",
        }, new HashSet<string>(), "cp");
        Assert.Equal(["Dns:CloudflareApiToken", "Mail:Password"], errors.Keys.Order());
        Assert.Equal((" p w ", "", ""), (o.Mail.Password, o.Dns.CloudflareApiToken, o.Mail.Host));
    }

    [Fact]
    public async Task Only_what_the_user_changed_is_saved_and_a_conflict_names_the_stored_value()
    {
        var (store, o, _) = Hub();
        await store.LoadAsync();
        var opened = SettingsStore.All.Where(d => d.Type != SettingType.Secret).ToDictionary(d => d.Key, string? (d) => store.Value(d));

        // Somebody else sets up the relay while the page is open.
        await store.SaveAsync(new Dictionary<string, string?>(opened) { ["Mail:Host"] = "relay.example.com", ["AgentAutoUpdate"] = "false" }, new HashSet<string>(), "b", original: opened);

        var (changed, errors) = await store.SaveAsync(new Dictionary<string, string?>(opened) { ["ImageUpdateWindow"] = "02:00 - 04:00" }, new HashSet<string>(), "a", original: opened);
        Assert.Empty(errors);
        Assert.Equal(["ImageUpdateWindow"], changed);
        Assert.Equal(("relay.example.com", false, "02:00-04:00"), (o.Mail.Host, o.AgentAutoUpdate, o.ImageUpdateWindow));

        // Both changed the same field: nothing is saved, the message has the value stored now.
        (changed, errors) = await store.SaveAsync(new Dictionary<string, string?>(opened) { ["Mail:Host"] = "other.example.com", ["Mail:Port"] = "25" }, new HashSet<string>(), "a", original: opened);
        Assert.Empty(changed);
        Assert.Contains("„relay.example.com“", Assert.Single(errors).Value);
        Assert.Equal(("relay.example.com", 587), (o.Mail.Host, o.Mail.Port));

        // Both to the same value: fine.
        (changed, errors) = await store.SaveAsync(new Dictionary<string, string?>(opened) { ["Mail:Host"] = "relay.example.com" }, new HashSet<string>(), "a", original: opened);
        Assert.Empty(changed);
        Assert.Empty(errors);
    }

    // ---- the page, rendered by the hub's own Razor pages ----

    private async Task<WebApplication> PageAsync(HubOptions hub)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ApplicationName = typeof(SettingsStore).Assembly.GetName().Name, EnvironmentName = "Development" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IOptions<HubOptions>>(Options.Create(hub));
        builder.Services.AddSingleton(_protection);
        builder.Services.AddDbContext<HubDbContext>(b => b.UseInMemoryDatabase(_db));
        builder.Services.Configure<Microsoft.AspNetCore.Identity.IdentityOptions>(x => x.Stores.SchemaVersion = Microsoft.AspNetCore.Identity.IdentitySchemaVersions.Version3);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<AuditService>();
        builder.Services.AddSingleton<SettingsStore>();
        builder.Services.AddSingleton<MailService>();
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, AdminAuth>("test", null);
        builder.Services.AddAuthorization(o => o.AddPolicy(Roles.AdminPolicy, p => p.RequireRole(Roles.Admin)));
        builder.Services.AddRazorPages(o => o.Conventions.AuthorizePage("/Settings", Roles.AdminPolicy))
            .AddApplicationPart(typeof(SettingsStore).Assembly);
        var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapRazorPages();
        await app.Services.GetRequiredService<SettingsStore>().LoadAsync();
        await app.StartAsync();
        return app;
    }

    private static string TokenOf(string page) => Regex.Match(page, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;

    /// <summary>What a browser posts when the user changes nothing: the fields as the page shows them, with their hidden originals.</summary>
    private static Dictionary<string, string> FormOf(string page)
    {
        var form = new Dictionary<string, string>();
        page = page[page.IndexOf("id=\"settings\"", StringComparison.Ordinal)..];
        page = page[..page.IndexOf("</form>", StringComparison.Ordinal)];
        foreach (Match input in Regex.Matches(page, "<input [^>]*>"))
        {
            string? Attribute(string name) => Regex.Match(input.Value, $" {name}=\"([^\"]*)\"") is { Success: true } m ? WebUtility.HtmlDecode(m.Groups[1].Value) : null;
            if (Attribute("name") is not { } name || Attribute("type") == "checkbox" && !input.Value.Contains(" checked", StringComparison.Ordinal)) continue;
            form[name] = Attribute("value") ?? "";
        }
        foreach (Match select in Regex.Matches(page, "<select [^>]* name=\"([^\"]+)\".*?</select>", RegexOptions.Singleline))
            form[select.Groups[1].Value] = Regex.Match(select.Value, "<option value=\"([^\"]*)\" selected").Groups[1].Value;
        return form;
    }

    [Fact]
    public async Task Page_that_was_open_for_long_does_not_undo_what_others_saved()
    {
        var hub = new HubOptions { PublicUrl = "https://hc.example.com" };
        await using var app = await PageAsync(hub);
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true }) { BaseAddress = new Uri(app.Urls.First()) };
        var page = await http.GetStringAsync("/Settings");
        Assert.Contains("Datenbank-Images in Produktion automatisch aktualisieren", page);
        // Automatic updates are on by default, a relay is not set.
        Assert.Contains("kann nicht warnen, wenn eines fehlschlägt: kein Relay-Host eingestellt", page);
        var (mine, theirs) = (FormOf(page), FormOf(page));
        Assert.Equal("true", mine["ImageAutoUpdate"]);
        Assert.Equal("starttls", mine["Mail:Security"]);

        theirs["Mail:Host"] = "relay.example.com";
        theirs["Mail:To"] = "ops@example.com";
        theirs.Remove("ComposeAutoUpdate");
        Assert.Equal(HttpStatusCode.Redirect, (await http.PostAsync("/Settings", new FormUrlEncodedContent(theirs))).StatusCode);

        mine["ComposeDatabaseAutoUpdate"] = "true";
        Assert.Equal(HttpStatusCode.Redirect, (await http.PostAsync("/Settings", new FormUrlEncodedContent(mine))).StatusCode);
        Assert.Equal(("relay.example.com", "ops@example.com", false, true, true),
            (hub.Mail.Host, hub.Mail.To, hub.ComposeAutoUpdate, hub.ComposeDatabaseAutoUpdate, hub.ImageAutoUpdate));

        // The same field changed on both sides: the page shows what is stored, keeps the own entry and saves it the second time.
        mine["Mail:Host"] = "other.example.com";
        var conflict = await http.PostAsync("/Settings", new FormUrlEncodedContent(mine));
        Assert.Equal(HttpStatusCode.OK, conflict.StatusCode);
        page = await conflict.Content.ReadAsStringAsync();
        Assert.Contains("inzwischen geändert, gespeichert ist jetzt: „relay.example.com“", WebUtility.HtmlDecode(page));
        Assert.Equal("relay.example.com", hub.Mail.Host);
        var second = FormOf(page);
        Assert.Equal(("other.example.com", "relay.example.com", "ops@example.com"), (second["Mail:Host"], second["was.Mail:Host"], second["Mail:To"]));
        Assert.Equal(HttpStatusCode.Redirect, (await http.PostAsync("/Settings", new FormUrlEncodedContent(second))).StatusCode);
        Assert.Equal(("other.example.com", false), (hub.Mail.Host, hub.ComposeAutoUpdate));
        Assert.DoesNotContain("kann nicht warnen", await http.GetStringAsync("/Settings"));
        await app.StopAsync();
    }

    [Fact]
    public async Task Page_shows_and_saves_the_settings()
    {
        var hub = new HubOptions { PublicUrl = "https://hc.example.com" };
        await using var app = await PageAsync(hub);
        try
        {
            var url = app.Urls.First();
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true }) { BaseAddress = new Uri(url) };
            var page = await http.GetStringAsync("/Settings");
            Assert.Contains("E-Mail-Versand", page);
            Assert.Contains("name=\"Mail:Host\"", page);
            Assert.Contains("Noch nicht möglich", page); // no relay yet: no test mail
            var token = TokenOf(page);
            Assert.NotEmpty(token);

            var form = SettingsStore.All.Where(d => d.Type is not (SettingType.Bool or SettingType.Secret))
                .ToDictionary(d => d.Key, d => d.Get(hub));
            form["Mail:Host"] = "relay.example.com";
            form["Mail:User"] = "hub";
            form["Mail:Password"] = "pw";
            form["ImageAutoUpdate"] = "true";
            form["__RequestVerificationToken"] = token;
            var saved = await http.PostAsync("/Settings", new FormUrlEncodedContent(form));
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
            Assert.Equal("relay.example.com", hub.Mail.Host);
            Assert.Equal("pw", hub.Mail.Password);
            Assert.False(hub.ComposeAutoUpdate); // its check box was not sent

            page = await http.GetStringAsync("/Settings");
            Assert.DoesNotContain("value=\"pw\"", page);
            Assert.Contains("leer lassen, um es zu behalten", page);
            Assert.Contains("Testmail senden", page);

            form["Mail:Port"] = "0";
            var refused = await http.PostAsync("/Settings", new FormUrlEncodedContent(form));
            Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
            Assert.Contains("ganze Zahl von 1 bis 65535", await refused.Content.ReadAsStringAsync());
            Assert.Equal(587, hub.Mail.Port);

            await using var scope = app.Services.CreateAsyncScope();
            var audit = await scope.ServiceProvider.GetRequiredService<HubDbContext>().Audit.SingleAsync(a => a.Action == "settings");
            Assert.Contains("Mail:Host = relay.example.com", audit.Detail);
            Assert.DoesNotContain("pw;", audit.Detail + ";");
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private sealed class AdminAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "cp"), new Claim(ClaimTypes.Role, Roles.Admin)], "test");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "test")));
        }
    }
}
