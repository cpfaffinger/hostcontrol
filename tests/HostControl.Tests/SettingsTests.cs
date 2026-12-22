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

    // ---- the page, rendered by the hub's own Razor pages ----

    [Fact]
    public async Task Page_shows_and_saves_the_settings()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ApplicationName = typeof(SettingsStore).Assembly.GetName().Name, EnvironmentName = "Development" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var hub = new HubOptions { PublicUrl = "https://hc.example.com" };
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
        await using var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapRazorPages();
        await app.Services.GetRequiredService<SettingsStore>().LoadAsync();
        await app.StartAsync();
        try
        {
            var url = app.Urls.First();
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true }) { BaseAddress = new Uri(url) };
            var page = await http.GetStringAsync("/Settings");
            Assert.Contains("E-Mail-Versand", page);
            Assert.Contains("name=\"Mail:Host\"", page);
            Assert.Contains("Noch nicht möglich", page); // no relay yet: no test mail
            var token = Regex.Match(page, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;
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
