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
        if (args is not ["invite", var name])
        {
            Console.Error.WriteLine("""
                usage: hostcontrol admin invite <name>                 create the user if needed and print a one-time code for a passkey
                       hostcontrol admin server-add <name> <agent-url>  register a server and print the agent install command
                """);
            return 2;
        }
        await using var scope = services.CreateAsyncScope();
        var invites = scope.ServiceProvider.GetRequiredService<InviteService>();
        var options = scope.ServiceProvider.GetRequiredService<IOptions<HubOptions>>().Value;
        try
        {
            var created = await invites.CreateAsync(name, "cli");
            var audit = scope.ServiceProvider.GetRequiredService<AuditService>();
            await audit.WriteAsync("user-invite", true, detail: created.User.UserName, user: "cli");
            Console.WriteLine($"user:    {created.User.UserName}");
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

    private static async Task<int> ServerAddAsync(IServiceProvider services, string name, string agentUrl)
    {
        name = name.Trim().ToLowerInvariant();
        agentUrl = agentUrl.Trim().TrimEnd('/');
        if (!ServerService.IsValidName(name) || !ServerService.IsValidAgentUrl(agentUrl + "/"))
        {
            Console.Error.WriteLine("name: a-z, 0-9 and '-' (max 63); agent-url: http(s) URL without path");
            return 2;
        }
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HostControl.Hub.Data.HubDbContext>();
        var servers = scope.ServiceProvider.GetRequiredService<ServerService>();
        var server = db.Servers.FirstOrDefault(s => s.Name == name);
        if (server is null)
        {
            server = new HostControl.Hub.Data.Server { Name = name, AgentUrl = agentUrl };
            db.Servers.Add(server);
            await db.SaveChangesAsync();
        }
        else if (server.AgentUrl != agentUrl)
        {
            Console.Error.WriteLine($"server {name} exists with agent url {server.AgentUrl}");
            return 1;
        }
        var (token, expires) = await servers.NewEnrollmentTokenAsync(server);
        await scope.ServiceProvider.GetRequiredService<AuditService>().WriteAsync("server-token", true, server: name, user: "cli");
        Console.WriteLine($"server:  {name} ({server.Id})");
        Console.WriteLine($"valid:   until {expires.ToLocalTime():yyyy-MM-dd HH:mm}, single use");
        Console.WriteLine("run as root on the server:");
        Console.WriteLine(servers.InstallCommand(token));
        return 0;
    }
}
