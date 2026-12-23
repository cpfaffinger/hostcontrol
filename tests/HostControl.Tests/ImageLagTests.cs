using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HostControl.Tests;

public sealed class ImageLagTests : IDisposable
{
    private const string Ref = "ghcr.io/cpfaffinger/dockerweb:php85";
    private const string OldDigest = "sha256:aaaa000000000000000000000000000000000000000000000000000000000001";
    private const string NewDigest = "sha256:bbbb000000000000000000000000000000000000000000000000000000000002";
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

    private readonly string _root = Directory.CreateTempSubdirectory("hc-lag").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static ImageService Images(HubOptions? o = null) =>
        new(null!, null!, null!, null!, Options.Create(o ?? new HubOptions { ImageProductionDelayHours = 24 }), NullLogger<ImageService>.Instance);

    private static StageImageState State(string name = "shop", string profile = "prd", DateTimeOffset? built = null, string? digest = OldDigest,
        bool auto = true, string? minAge = null, string container = "running")
    {
        var stage = new StageImage(name, "web_" + name, Ref, null, digest, "8.5.13-1", Now.AddDays(-14), auto, minAge, container, profile);
        var latest = new RegistryImage(Ref, NewDigest, "8.5.14-1", built ?? Now.AddDays(-3), null, Now);
        var (state, text) = ImageService.Compare(stage, latest);
        return new StageImageState(stage, latest, state, text);
    }

    private static readonly Server Prd = new() { Id = Guid.NewGuid(), Name = "web1", Production = true };
    private static readonly Server Dev = new() { Id = Guid.NewGuid(), Name = "dev1" };

    // ---- when an update is due ----

    [Fact]
    public void Production_is_due_the_delay_after_the_first_newer_image_on_dev()
    {
        var images = Images();
        images.Proofs = [new ImageProof(Ref, NewDigest, Now.AddHours(-60)), new ImageProof(Ref, "sha256:other", Now.AddHours(-40))];
        Assert.Equal(Now.AddHours(-36), images.DueSince(Prd, State()));
        // Updates on dev to what production runs, or before its image was built, do not count.
        images.Proofs = [new ImageProof(Ref, OldDigest, Now.AddHours(-60)), new ImageProof(Ref, NewDigest, Now.AddDays(-20))];
        Assert.Equal(Now.AddDays(-3).AddHours(24), images.DueSince(Prd, State()));
        // Nothing on dev: from the build.
        images.Proofs = [];
        Assert.Equal(Now.AddDays(-2), images.DueSince(Prd, State()));
    }

    [Fact]
    public void Other_stages_are_due_at_the_build_or_their_minimum_age()
    {
        var images = Images();
        Assert.Equal(Now.AddDays(-3), images.DueSince(Dev, State(profile: "dev")));
        Assert.Equal(Now.AddDays(-1), images.DueSince(Dev, State(profile: "dev", minAge: "2d")));
        Assert.Equal(Now.AddDays(-1), images.DueSince(Prd, State(minAge: "48h")));
    }

    [Fact]
    public void Nothing_is_due_for_current_stopped_or_manual_stages()
    {
        var images = Images();
        Assert.Null(images.DueSince(Prd, State(digest: NewDigest)));
        Assert.Null(images.DueSince(Prd, State(auto: false)));
        Assert.Null(images.DueSince(Prd, State(container: "exited")));
    }

    [Fact]
    public void Lagging_means_due_for_the_warning_time()
    {
        var images = Images();
        images.Proofs = [new ImageProof(Ref, NewDigest, Now.AddHours(-55))];
        var states = new List<(Server, IReadOnlyList<StageImageState>)>
        {
            (Prd, [State("old"), State("current", digest: NewDigest)]),
            (Dev, [State("fresh", profile: "dev", built: Now.AddHours(-29)), State("stale", profile: "dev", built: Now.AddHours(-31))]),
        };
        var lags = ImageLagAlerts.Find(images, states, Now, TimeSpan.FromHours(30));
        // Production first; web1/old is due since 31 h (55 - 24).
        Assert.Equal(["web1/old", "dev1/stale"], lags.Select(l => $"{l.Server.Name}/{l.State.Stage.Name}"));
        Assert.True(lags[0].Production);
        Assert.Equal(Now.AddHours(-31), lags[0].DueSince);
    }

    // ---- when to mail ----

    private static ImageLag Lag(Server server, string stage) => new(server, State(stage), Now.AddHours(-40), null, false);

    private static LagNotice Notice(string stage, DateTimeOffset mailed) => new("web1", stage, "8.5.14-1", mailed, mailed);

    [Fact]
    public void Mail_when_a_stage_starts_lagging_then_only_as_reminder()
    {
        var remind = TimeSpan.FromHours(24);
        var a = Lag(Prd, "a");
        var b = Lag(Prd, "b");

        var first = ImageLagAlerts.Decide(new Dictionary<string, LagNotice>(), [a], Now, remind);
        Assert.True(first.Mail);
        Assert.False(first.Reminder);
        Assert.Equal([a.Key], first.New);

        var known = new Dictionary<string, LagNotice> { [a.Key] = Notice("a", Now.AddHours(-2)) };
        Assert.False(ImageLagAlerts.Decide(known, [a], Now, remind).Mail);
        var reminder = ImageLagAlerts.Decide(known, [a], Now.AddHours(23), remind);
        Assert.True(reminder.Mail && reminder.Reminder);
        Assert.False(ImageLagAlerts.Decide(known, [a], Now.AddHours(23), TimeSpan.Zero).Mail);

        // A second stage: a new mail at once (with both).
        var more = ImageLagAlerts.Decide(known, [a, b], Now, remind);
        Assert.True(more.Mail);
        Assert.Equal([b.Key], more.New);
    }

    [Fact]
    public void Mail_once_when_stages_are_current_again()
    {
        var a = Lag(Prd, "a");
        var known = new Dictionary<string, LagNotice> { [a.Key] = Notice("a", Now.AddHours(-2)), ["x/gone"] = Notice("gone", Now.AddHours(-2)) };
        var d = ImageLagAlerts.Decide(known, [a], Now, TimeSpan.FromHours(24));
        Assert.True(d.Mail);
        Assert.Equal(["gone"], d.Resolved.Select(r => r.Stage));
        Assert.False(ImageLagAlerts.Decide(new Dictionary<string, LagNotice>(), [], Now, TimeSpan.FromHours(24)).Mail);
    }

    [Fact]
    public async Task Unknown_state_neither_resolves_a_lag_nor_forgets_it()
    {
        using var smtp = new FakeSmtp("hub", "secret");
        var o = new HubOptions
        {
            DataPath = _root,
            ImageLagWarnHours = 30,
            Mail = new MailOptions { Host = "127.0.0.1", Port = smtp.Port, Security = "none", Auth = "login", User = "hub", Password = "secret", To = "ops@example.com" },
        };
        await using var services = Services(o);
        var alerts = services.GetRequiredService<ImageLagAlerts>();
        var lagging = State("stale", profile: "dev");
        await alerts.CheckAsync([(Dev, [lagging])], Now, default);
        Assert.Single(smtp.Messages);

        // The agent did not answer since the hub started, then the registry could not be asked: nobody knows.
        await alerts.CheckAsync([(Dev, null)], Now.AddHours(1), default);
        var error = lagging.Latest! with { Digest = null, Error = "Registry nicht erreichbar" };
        await alerts.CheckAsync([(Dev, [lagging with { Latest = error, State = "unknown" }])], Now.AddHours(2), default);
        // Known again and still lagging: neither "current again" nor a new warning was mailed.
        await alerts.CheckAsync([(Dev, [lagging])], Now.AddHours(3), default);
        Assert.Single(smtp.Messages);

        // A warning about another stage keeps the notice of the unknown one.
        await alerts.CheckAsync([(Dev, null), (Prd, [State("shop")])], Now.AddHours(4), default);
        Assert.Equal(2, smtp.Messages.Count);
        Assert.DoesNotContain("Nicht mehr im", smtp.Messages[1].Data);
        await alerts.CheckAsync([(Dev, [lagging]), (Prd, [State("shop")])], Now.AddHours(5), default);
        Assert.Equal(2, smtp.Messages.Count);

        // A removed server is settled.
        await alerts.CheckAsync([(Prd, [State("shop")])], Now.AddHours(6), default);
        Assert.Equal(3, smtp.Messages.Count);
    }

    [Fact]
    public void Mail_names_stages_reasons_and_links()
    {
        var o = new HubOptions { PublicUrl = "https://hc.example.com", ImageLagWarnHours = 30 };
        var lag = new ImageLag(Prd, State("shop<1>"), Now.AddHours(-40), "wartet, bis dieses Image auf einem Server ohne Produktion erfolgreich läuft", false);
        var failed = new ImageLag(Dev, State("dev", profile: "dev"), Now.AddHours(-50), null, true);
        var last = new Dictionary<string, LastImageUpdate> { [failed.Key] = new("rolled-back", Now.AddHours(-20), "8.5.14-1", "not healthy") };
        var decision = new LagDecision(true, false, new HashSet<string> { lag.Key }, [Notice("old", Now.AddDays(-1))]);

        var (subject, html, text) = ImageLagAlerts.Render([lag, failed], decision, last, o, Now);
        Assert.Equal("HostControl: 2 Stages bei Image-Updates im Rückstand (1 Produktion)", subject);
        Assert.Contains("shop&lt;1&gt;", html);
        Assert.DoesNotContain("shop<1>", html);
        Assert.Contains($"https://hc.example.com/Units/{Prd.Id}/dockerweb/shop%3C1%3E#image", html);
        Assert.Contains("wartet, bis dieses Image", html);
        Assert.Contains("rolled-back → 8.5.14-1 (not healthy)", text);
        Assert.Contains("Nicht mehr im Rückstand: web1 / old", text);
        Assert.Contains("[neu]", text);

        var (allClear, _, _) = ImageLagAlerts.Render([], new LagDecision(true, false, new HashSet<string>(), [Notice("old", Now)]), last, o, Now);
        Assert.Equal("HostControl: Image-Updates wieder aktuell", allClear);
        Assert.StartsWith("[Test] HostControl:", ImageLagAlerts.Example(o, Now).Subject);
    }

    // ---- the whole check, through a relay ----

    [Fact]
    public async Task Check_mails_through_the_relay_and_remembers_it_across_restarts()
    {
        using var smtp = new FakeSmtp("hub", "secret");
        var o = new HubOptions
        {
            DataPath = _root,
            ImageLagWarnHours = 30,
            ImageLagRemindHours = 24,
            Mail = new MailOptions { Host = "127.0.0.1", Port = smtp.Port, Security = "none", Auth = "login", User = "hub", Password = "secret", To = "ops@example.com" },
        };
        await using var services = Services(o);
        var states = new List<(Server, IReadOnlyList<StageImageState>?)> { (Dev, [State("stale", profile: "dev")]) };

        await services.GetRequiredService<ImageLagAlerts>().CheckAsync(states, Now, default);
        var mail = Assert.Single(smtp.Messages);
        Assert.Equal("LOGIN", smtp.Mechanism);
        Assert.Contains("RCPT TO:<ops@example.com>", mail.Envelope);
        Assert.Contains("Subject: HostControl: 1 Stage bei Image-Updates im", mail.Data);
        Assert.Contains("text/html", mail.Data);

        // The same state after a restart of the hub: no second mail.
        await using (var again = Services(o))
            await again.GetRequiredService<ImageLagAlerts>().CheckAsync(states, Now.AddHours(1), default);
        Assert.Single(smtp.Messages);

        // Current again: one mail saying so.
        await services.GetRequiredService<ImageLagAlerts>().CheckAsync([(Dev, [State("stale", profile: "dev", digest: NewDigest)])], Now.AddHours(2), default);
        Assert.Equal(2, smtp.Messages.Count);
        Assert.Contains("wieder aktuell", smtp.Messages[1].Data);

        await using var scope = services.CreateAsyncScope();
        Assert.Equal(2, await scope.ServiceProvider.GetRequiredService<HubDbContext>().Audit.CountAsync(a => a.Action == "image-lag-mail" && a.Success));
    }

    private ServiceProvider Services(HubOptions o)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpContextAccessor();
        var name = "lag-" + Path.GetFileName(_root);
        services.AddDbContext<HubDbContext>(b => b.UseInMemoryDatabase(name));
        services.Configure<Microsoft.AspNetCore.Identity.IdentityOptions>(x => x.Stores.SchemaVersion = Microsoft.AspNetCore.Identity.IdentitySchemaVersions.Version3);
        services.AddScoped<AuditService>();
        services.AddSingleton(Options.Create(o));
        services.AddSingleton(Images(o));
        services.AddSingleton<MailService>();
        services.AddSingleton<ImageLagAlerts>();
        return services.BuildServiceProvider();
    }

    // ---- the relay settings ----

    [Theory]
    [InlineData("plain", "PLAIN")]
    [InlineData("login", "LOGIN")]
    [InlineData("cram-md5", "CRAM-MD5")]
    public async Task Relay_uses_the_chosen_authentication(string auth, string mechanism)
    {
        using var smtp = new FakeSmtp("hub", "p@ss wörd");
        var mail = Mailer(new MailOptions { Host = "127.0.0.1", Port = smtp.Port, Security = "none", Auth = auth, User = "hub", Password = "p@ss wörd", From = "hc@example.com" });
        await mail.SendAsync(["a@example.com", "b@example.com"], "Betreff ü", "<p>x</p>", "x", default);
        Assert.Equal(mechanism, smtp.Mechanism);
        var m = Assert.Single(smtp.Messages);
        Assert.Contains("MAIL FROM:<hc@example.com>", m.Envelope);
        Assert.Contains("RCPT TO:<b@example.com>", m.Envelope);
    }

    [Fact]
    public async Task Relay_without_user_does_not_authenticate_and_wrong_password_fails()
    {
        using var smtp = new FakeSmtp("hub", "secret");
        await Mailer(new MailOptions { Host = "127.0.0.1", Port = smtp.Port, Security = "none" }).SendAsync(["a@example.com"], "s", "<p>x</p>", "x", default);
        Assert.Null(smtp.Mechanism);
        Assert.Single(smtp.Messages);

        var wrong = Mailer(new MailOptions { Host = "127.0.0.1", Port = smtp.Port, Security = "none", Auth = "plain", User = "hub", Password = "nope" });
        await Assert.ThrowsAsync<MailKit.Security.AuthenticationException>(() => wrong.SendAsync(["a@example.com"], "s", "<p>x</p>", "x", default));
        Assert.Single(smtp.Messages);
    }

    [Fact]
    public void Relay_settings_are_checked()
    {
        Assert.Contains("Relay-Host", Mailer(new MailOptions()).Problem);
        Assert.Contains("Anmeldung", Mailer(new MailOptions { Host = "x", Auth = "kerberos" }).Problem);
        Assert.Contains("Verschlüsselung", Mailer(new MailOptions { Host = "x", Security = "tls13" }).Problem);
        Assert.Contains("Passwort", Mailer(new MailOptions { Host = "x", User = "u" }).Problem);
        Assert.Null(Mailer(new MailOptions { Host = "x", Security = "", Auth = "" }).Problem);
        Assert.Equal(MailKit.Security.SecureSocketOptions.SslOnConnect, MailService.SocketOptions("SSL"));
        Assert.Equal(MailKit.Security.SecureSocketOptions.StartTls, MailService.SocketOptions(null));
        var m = Mailer(new MailOptions { Host = "relay", Port = 465, Security = "ssl", User = "u", Password = "geheim" });
        Assert.Equal("hostcontrol@hc.example.com", m.Sender);
        Assert.DoesNotContain("geheim", m.Describe());
        // Without own recipients: those of the monitor.
        Assert.Equal(["mon@example.com"], m.Recipients);
    }

    private static MailService Mailer(MailOptions mail) =>
        new(Options.Create(new HubOptions { PublicUrl = "https://hc.example.com", MonitorMailTo = "mon@example.com", Mail = mail }), NullLogger<MailService>.Instance);

    /// <summary>A minimal SMTP relay on loopback: AUTH PLAIN, LOGIN and CRAM-MD5, records what it got.</summary>
    internal sealed class FakeSmtp : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly string _user, _password;

        public sealed record Received(string Envelope, string Data);

        public List<Received> Messages { get; } = [];
        public string? Mechanism { get; private set; }
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public FakeSmtp(string user, string password)
        {
            (_user, _password) = (user, password);
            _listener.Start();
            _ = Task.Run(AcceptAsync);
        }

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                catch { return; }
                try { await ServeAsync(client); }
                catch (IOException) { }
                finally { client.Dispose(); }
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, new UTF8Encoding(false));
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("220 fake ESMTP");
            var envelope = new StringBuilder();
            while (await reader.ReadLineAsync() is { } line)
            {
                var upper = line.ToUpperInvariant();
                if (upper.StartsWith("EHLO", StringComparison.Ordinal))
                    await writer.WriteAsync("250-fake\r\n250-AUTH PLAIN LOGIN CRAM-MD5\r\n250 8BITMIME\r\n");
                else if (upper.StartsWith("AUTH PLAIN", StringComparison.Ordinal))
                {
                    var arg = line.Length > 11 ? line[11..] : await Ask(writer, reader, "");
                    var parts = Encoding.UTF8.GetString(Convert.FromBase64String(arg)).Split('\0');
                    await Auth(writer, "PLAIN", parts[1] == _user && parts[2] == _password);
                }
                else if (upper.StartsWith("AUTH LOGIN", StringComparison.Ordinal))
                {
                    var user = Encoding.UTF8.GetString(Convert.FromBase64String(await Ask(writer, reader, "VXNlcm5hbWU6")));
                    var password = Encoding.UTF8.GetString(Convert.FromBase64String(await Ask(writer, reader, "UGFzc3dvcmQ6")));
                    await Auth(writer, "LOGIN", user == _user && password == _password);
                }
                else if (upper.StartsWith("AUTH CRAM-MD5", StringComparison.Ordinal))
                {
                    const string challenge = "<1896.697170952@fake>";
                    var answer = Encoding.UTF8.GetString(Convert.FromBase64String(await Ask(writer, reader, Convert.ToBase64String(Encoding.ASCII.GetBytes(challenge))))).Split(' ');
                    var expected = Convert.ToHexStringLower(HMACMD5.HashData(Encoding.UTF8.GetBytes(_password), Encoding.ASCII.GetBytes(challenge)));
                    await Auth(writer, "CRAM-MD5", answer[0] == _user && answer[1] == expected);
                }
                else if (upper.StartsWith("MAIL FROM", StringComparison.Ordinal) || upper.StartsWith("RCPT TO", StringComparison.Ordinal))
                {
                    envelope.AppendLine(line);
                    await writer.WriteLineAsync("250 ok");
                }
                else if (upper == "DATA")
                {
                    await writer.WriteLineAsync("354 go on");
                    var data = new StringBuilder();
                    while (await reader.ReadLineAsync() is { } d && d != ".") data.AppendLine(d);
                    lock (Messages) Messages.Add(new Received(envelope.ToString(), data.ToString()));
                    envelope.Clear();
                    await writer.WriteLineAsync("250 queued");
                }
                else if (upper == "QUIT")
                {
                    await writer.WriteLineAsync("221 bye");
                    return;
                }
                else await writer.WriteLineAsync("250 ok");
            }
        }

        private static async Task<string> Ask(StreamWriter writer, StreamReader reader, string prompt)
        {
            await writer.WriteLineAsync("334 " + prompt);
            return await reader.ReadLineAsync() ?? "";
        }

        private async Task Auth(StreamWriter writer, string mechanism, bool ok)
        {
            if (ok) Mechanism = mechanism;
            await writer.WriteLineAsync(ok ? "235 authenticated" : "535 authentication failed");
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }
    }
}
