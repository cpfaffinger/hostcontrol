using HostControl.Hub.Services;
using Microsoft.Extensions.Options;

namespace HostControl.Hub;

/// <summary>Commands run inside the container, e.g. <c>docker compose exec hub hostcontrol admin invite alice</c>.</summary>
public static class Cli
{
    public static async Task<int> HealthcheckAsync()
    {
        var port = Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS")?.Split(';', ',')[0] ?? "8080";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var r = await http.GetAsync($"http://127.0.0.1:{port}/healthz");
            return r.IsSuccessStatusCode ? 0 : 1;
        }
        catch
        {
            return 1;
        }
    }

    public static async Task<int> AdminAsync(IServiceProvider services, string[] args)
    {
        if (args is ["server-add", var serverName, var agentUrl]) return await ServerAddAsync(services, serverName, agentUrl);
        if (args is ["server-url", var urlName, var newUrl]) return await ServerUrlAsync(services, urlName, newUrl);
        if (args is ["check", var checkName]) return await CheckAsync(services, checkName);
        if (args is ["update", var updateName]) return await UpdateAsync(services, updateName);
        if (args is ["mail-test"]) return await MailTestAsync(services, null);
        if (args is ["mail-test", var mailTo]) return await MailTestAsync(services, mailTo);
        var role = Roles.Admin; // the CLI runs as root on the hub host
        if (args is ["invite", var n, "--role", var r])
        {
            if (!Roles.IsValid(r)) { Console.Error.WriteLine("role: admin, operator or viewer"); return 2; }
            role = r;
            args = ["invite", n];
        }
        if (args is not ["invite", var name])
        {
            Console.Error.WriteLine("""
                usage: hostcontrol admin invite <name> [--role R]      create the user (role admin|operator|viewer, default admin) and print a one-time code
                       hostcontrol admin server-add <name> <agent-url>  register a server (or take an existing one) and print the agent install command
                       hostcontrol admin server-url <name> <agent-url>  change the agent URL and print the command for the host
                       hostcontrol admin check <server>                 call the agent (signed) and list its units
                       hostcontrol admin update <server>|--all          bring the agent to the build this hub ships and wait for it
                       hostcontrol admin mail-test [address]            send an example warning through the mail relay (default: the warning recipients)
                """);
            return 2;
        }
        await using var scope = services.CreateAsyncScope();
        var invites = scope.ServiceProvider.GetRequiredService<InviteService>();
        var options = scope.ServiceProvider.GetRequiredService<IOptions<HubOptions>>().Value;
        try
        {
            var created = await invites.CreateAsync(name, "cli", role);
            var audit = scope.ServiceProvider.GetRequiredService<AuditService>();
            await audit.WriteAsync("user-invite", true, detail: created.Describe(), user: "cli");
            Console.WriteLine($"user:    {created.User.UserName} ({created.Role})");
            if (created.Existing) Console.WriteLine($"note:    exists already: new code only, the role stays {created.Role}");
            Console.WriteLine($"code:    {Secrets.FormatCode(created.Code)}");
            Console.WriteLine($"valid:   until {created.ExpiresAt.ToLocalTime():yyyy-MM-dd HH:mm}");
            Console.WriteLine($"enroll:  {options.PublicBase}/Enroll");
            return 0;
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static async Task<int> CheckAsync(IServiceProvider services, string name)
    {
        name = ServerService.NormalizeName(name);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HostControl.Hub.Data.HubDbContext>();
        var agents = scope.ServiceProvider.GetRequiredService<AgentClient>();
        var server = db.Servers.FirstOrDefault(s => s.Name == name);
        if (server is null)
        {
            Console.Error.WriteLine($"unknown server {name}");
            return 1;
        }
        var info = await agents.GetAsync(server, "v1/info", HostControl.Protocol.ProtocolJson.Default.AgentInfo, default);
        if (!info.Ok)
        {
            server.LastError = info.Error;
            await db.SaveChangesAsync();
            Console.Error.WriteLine($"{name}: {info.Error}");
            return 1;
        }
        var i = info.Value!;
        Console.WriteLine($"{name}: {i.Hostname}, agent {i.Version}, {i.Arch}, docker {i.DockerVersion}, " +
                          $"disk {i.DiskFreeBytes / (1L << 30)} of {i.DiskTotalBytes / (1L << 30)} GB free, clock skew {(i.Now - DateTimeOffset.UtcNow).TotalSeconds:0} s");
        var build = scope.ServiceProvider.GetRequiredService<AgentUpdater>().Observe(server, i);
        Console.WriteLine($"  build {i.Revision ?? "?"}, api {i.ApiVersion}: {build.Text}");
        var units = await agents.GetAsync(server, "v1/units", HostControl.Protocol.ProtocolJson.Default.ListUnitSummary, default);
        if (!units.Ok)
        {
            Console.Error.WriteLine($"units: {units.Error}");
            return 1;
        }
        foreach (var u in units.Value!.OrderBy(u => u.Kind).ThenBy(u => u.Name))
            Console.WriteLine($"  {u.Kind,-9} {u.Name,-32} {u.State,-8} {u.Health ?? "-",-9} {u.UnitActive}/{u.UnitEnabled} {u.Profile}");
        server.LastSeenAt = DateTimeOffset.UtcNow;
        server.LastError = null;
        server.AgentVersion = i.Version;
        await db.SaveChangesAsync();
        return 0;
    }

    private static async Task<int> UpdateAsync(IServiceProvider services, string name)
    {
        name = ServerService.NormalizeName(name);
        List<HostControl.Hub.Data.Server> servers;
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HostControl.Hub.Data.HubDbContext>();
            servers = db.Servers.Where(s => s.AgentPublicKeyPem != null && (name == "--all" || s.Name == name)).OrderBy(s => s.Name).ToList();
        }
        if (servers.Count == 0)
        {
            Console.Error.WriteLine(name == "--all" ? "no enrolled server" : $"unknown or not enrolled server {name}");
            return 1;
        }
        var updater = services.GetRequiredService<AgentUpdater>();
        var failed = 0;
        foreach (var server in servers)
        {
            var status = await updater.CheckAsync(server.Id, update: true, retryFailed: true, actor: "cli", default);
            Console.WriteLine($"{server.Name}: {status.State.ToString().ToLowerInvariant()}, build {status.Revision ?? "?"} - {status.Text}");
            if (status.State != AgentBuildState.Current) failed++;
        }
        return failed == 0 ? 0 : 1;
    }

    private static async Task<int> MailTestAsync(IServiceProvider services, string? to)
    {
        var mail = services.GetRequiredService<MailService>();
        var options = services.GetRequiredService<IOptions<HubOptions>>().Value;
        if (mail.Problem is { } problem)
        {
            Console.Error.WriteLine($"mail: {problem}");
            return 1;
        }
        var recipients = to is null ? mail.Recipients : [to];
        if (recipients.Count == 0)
        {
            Console.Error.WriteLine("mail: no recipients (settings page: E-Mail-Versand → Empfänger), or give an address");
            return 1;
        }
        Console.WriteLine($"relay:   {mail.Describe()}");
        Console.WriteLine($"to:      {string.Join(", ", recipients)}");
        var (subject, html, text) = ImageLagAlerts.Example(options, DateTimeOffset.UtcNow);
        try
        {
            await mail.SendAsync(recipients, subject, html, text, default);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"mail: not sent - {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
        await using (var scope = services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AuditService>().WriteAsync("mail-test", true, detail: string.Join(", ", recipients), user: "cli");
        Console.WriteLine("sent");
        return 0;
    }

    private static async Task<int> ServerUrlAsync(IServiceProvider services, string name, string agentUrl)
    {
        name = ServerService.NormalizeName(name); // like server-add

        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HostControl.Hub.Data.HubDbContext>();
        var servers = scope.ServiceProvider.GetRequiredService<ServerService>();
        var server = db.Servers.FirstOrDefault(s => s.Name == name);
        if (server is null)
        {
            Console.Error.WriteLine($"unknown server {name}");
            return 1;
        }
        var old = server.AgentUrl;
        if (!await servers.SetAgentUrlAsync(server, agentUrl))
        {
            Console.Error.WriteLine("agent-url: http(s) URL without path (max 255)");
            return 2;
        }
        // The running hub reads the URL from the database at every agent call.
        if (server.AgentUrl != old)
            await scope.ServiceProvider.GetRequiredService<AuditService>().WriteAsync("server-url", true, server: name, detail: $"{old} → {server.AgentUrl}", user: "cli");
        Console.WriteLine($"{name}: agent url {server.AgentUrl}");
        if (server.IsEnrolled)
        {
            Console.WriteLine("run as root on the server (keeps the registration, rewrites the nginx vhost):");
            Console.WriteLine(servers.AgentUrlCommand(server));
        }
        return 0;
    }

    private static async Task<int> ServerAddAsync(IServiceProvider services, string name, string agentUrl)
    {
        name = ServerService.NormalizeName(name);
        agentUrl = ServerService.NormalizeAgentUrl(agentUrl);
        await using var scope = services.CreateAsyncScope();
        var servers = scope.ServiceProvider.GetRequiredService<ServerService>();
        var audit = scope.ServiceProvider.GetRequiredService<AuditService>();
        // The same way as the add page and the API, so that all leave the same trace in the audit log.
        var (server, refusal) = await servers.AddAsync(name, agentUrl);
        if (refusal is ServerService.AddRefusal.InvalidName or ServerService.AddRefusal.InvalidUrl)
        {
            Console.Error.WriteLine("name: a-z, 0-9 and '-' (max 63); agent-url: http(s) URL without path (max 255)");
            return 2;
        }
        if (server is not null) await audit.WriteAsync("server-add", true, server: name, detail: server.AgentUrl, user: "cli");
        else
        {
            server = scope.ServiceProvider.GetRequiredService<HostControl.Hub.Data.HubDbContext>().Servers.First(s => s.Name == name);
            if (ServerService.NormalizeAgentUrl(server.AgentUrl) != agentUrl)
            {
                Console.Error.WriteLine($"server {name} exists with agent url {server.AgentUrl}");
                return 1;
            }
        }
        var (token, expires) = await servers.NewEnrollmentTokenAsync(server);
        await audit.WriteAsync("server-token", true, server: name, user: "cli");
        Console.WriteLine($"server:  {name} ({server.Id})");
        Console.WriteLine($"valid:   until {expires.ToLocalTime():yyyy-MM-dd HH:mm}, single use");
        Console.WriteLine("run as root on the server:");
        Console.WriteLine(servers.InstallCommand(token));
        return 0;
    }
}
