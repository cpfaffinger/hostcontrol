using System.Security.Cryptography;
using HostControl.Hub.Services;
using HostControl.Protocol;

namespace HostControl.Hub;

/// <summary>Anonymous endpoints used by hosts: the install script, the agent binaries and the one-time enrollment.</summary>
public static class InstallEndpoints
{
    private static readonly string[] Runtimes = ["linux-x64", "linux-arm64"];

    private static string InstallDir => Path.Combine(AppContext.BaseDirectory, "install");
    private static string AgentDir => Path.Combine(AppContext.BaseDirectory, "agent");

    public static void Map(WebApplication app)
    {
        app.MapGet("/install/agent.sh", () =>
        {
            var path = Path.Combine(InstallDir, "agent.sh");
            return File.Exists(path) ? Results.File(path, "text/x-shellscript; charset=utf-8") : Results.NotFound();
        });

        app.MapGet("/install/agent/{rid}", (string rid) =>
        {
            if (!Runtimes.Contains(rid)) return Results.NotFound();
            var path = Path.Combine(AgentDir, rid, "hostcontrol-agent");
            return File.Exists(path) ? Results.File(path, "application/octet-stream", "hostcontrol-agent") : Results.NotFound();
        });

        app.MapGet("/install/agent/{rid}.sha256", async (string rid) =>
        {
            if (!Runtimes.Contains(rid)) return Results.NotFound();
            var path = Path.Combine(AgentDir, rid, "hostcontrol-agent");
            if (!File.Exists(path)) return Results.NotFound();
            await using var stream = File.OpenRead(path);
            return Results.Text(Convert.ToHexString(await SHA256.HashDataAsync(stream)).ToLowerInvariant() + "\n");
        });

        app.MapPost("/api/agent/enroll", async (HttpRequest http, ServerService servers, AuditService audit) =>
        {
            EnrollRequest? request;
            try
            {
                request = await http.ReadFromJsonAsync(ProtocolJson.Default.EnrollRequest);
            }
            catch (System.Text.Json.JsonException)
            {
                return Results.Json(new ErrorResult("invalid request"), ProtocolJson.Default.ErrorResult, statusCode: 400);
            }
            if (request is null) return Results.Json(new ErrorResult("invalid request"), ProtocolJson.Default.ErrorResult, statusCode: 400);

            (HostControl.Hub.Data.Server Server, EnrollResponse Response)? result;
            try
            {
                result = await servers.EnrollAsync(request);
            }
            catch (Exception ex) when (ex is CryptographicException or ArgumentException)
            {
                return Results.Json(new ErrorResult("invalid agent public key"), ProtocolJson.Default.ErrorResult, statusCode: 400);
            }
            if (result is not { } ok)
            {
                await audit.WriteAsync("agent-enroll", false, detail: $"unknown, used or expired token from {request.Hostname}", user: "agent");
                return Results.Json(new ErrorResult("token unknown, used or expired"), ProtocolJson.Default.ErrorResult, statusCode: 403);
            }
            await audit.WriteAsync("agent-enroll", true, server: ok.Server.Name,
                detail: $"{request.Hostname}, {request.Arch}, agent {request.Version}", user: "agent");
            return Results.Json(ok.Response, ProtocolJson.Default.EnrollResponse);
        }).RequireRateLimiting("auth").DisableAntiforgery();
    }
}
