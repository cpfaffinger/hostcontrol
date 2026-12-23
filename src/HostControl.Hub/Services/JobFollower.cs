using HostControl.Hub.Data;
using HostControl.Protocol;
using Microsoft.EntityFrameworkCore;

namespace HostControl.Hub.Services;

/// <summary>
/// Follows a job that the hub started on an agent (start, stop, restart, backup, restore) to its end and writes the
/// "...-done" audit entry with the user who started it - also when nobody watches the page.
/// </summary>
public sealed class JobFollower(IServiceScopeFactory scopes, JobAuditTracker audited, UnitCache units, ILogger<JobFollower> log)
{
    /// <summary>Shortest pause between two questions; a long job is asked for less often (see <see cref="Pause"/>).</summary>
    internal TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How long an agent may stay away before its job counts as lost: a restore or a reboot can take the network along.</summary>
    internal TimeSpan MaxSilence { get; set; } = TimeSpan.FromMinutes(30);

    // Above the agent's own limits (15 minutes per systemctl call, 8 hours for a backup or restore): a job that
    // reaches those still ends by itself, with a result.
    internal static TimeSpan LimitFor(string action) =>
        action.StartsWith("backup-", StringComparison.Ordinal) ? TimeSpan.FromHours(9) : TimeSpan.FromHours(1);

    /// <summary>Follows the job in the background; returns at once.</summary>
    public void Follow(Server server, JobInfo job, string? user)
    {
        // Now, not at the end: whoever polls the job meanwhile must not write the entry too.
        if (!audited.TryMarkAudited(server.Id, job.Id)) return;
        // Not in the flow of the request: the entry is not written from its address, and its context is gone by then.
        using (ExecutionContext.SuppressFlow())
            _ = Task.Run(() => FollowAsync(server.Id, server.Name, $"{job.Kind}/{job.Name}", job.Action, job.Id, job.StartedAt, user));
    }

    /// <summary>
    /// Follows the jobs again that were running when the hub stopped (an update of the hub is enough): the audit log has
    /// their start, but no end. The agent keeps finished jobs for a day.
    /// </summary>
    public async Task ResumeAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
        var since = DateTimeOffset.UtcNow.AddHours(-24);
        var recent = await db.Audit.AsNoTracking().Where(a => a.At > since && a.Server != null && a.Unit != null && a.Detail != null && a.Detail.StartsWith("job "))
            .OrderBy(a => a.Id).ToListAsync(ct);
        var ended = recent.Where(a => a.Action.EndsWith("-done", StringComparison.Ordinal)).Select(a => a.Detail!.Split(' ', ',')[1]).ToHashSet();
        var servers = await db.Servers.AsNoTracking().Where(s => s.AgentPublicKeyPem != null).ToDictionaryAsync(s => s.Name, ct);
        foreach (var a in recent)
        {
            // Only entries of single jobs ("job <id>"); image and compose updates have their own history and wording.
            if (!a.Success || a.Action.EndsWith("-done", StringComparison.Ordinal) || a.Detail!.Split(' ') is not [_, { Length: 32 } id] || ended.Contains(id)) continue;
            if (a.Unit!.Split('/') is not [var kind, var name] || !servers.TryGetValue(a.Server!, out var server)) continue;
            Follow(server, new JobInfo(id, kind, name, a.Action, JobStates.Running, a.At, null, null, ""), a.User);
        }
    }

    private async Task FollowAsync(Guid serverId, string serverName, string unit, string action, string jobId, DateTimeOffset started, string? user)
    {
        var (ok, detail) = await WaitAsync(serverId, action, jobId, started);
        units.Invalidate(serverId);
        // The result is known; a database that is down for a moment must not lose it.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<AuditService>().WriteAsync($"{action}-done", ok, server: serverName, unit: unit, detail: detail, user: user);
                return;
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "{Action} of {Server} {Unit}: end of {Detail} not written to the audit log (attempt {Attempt})", action, serverName, unit, detail, attempt);
                if (attempt >= 60) return;
                await Task.Delay(PollInterval * 10);
            }
        }
    }

    private async Task<(bool Ok, string Detail)> WaitAsync(Guid serverId, string action, string jobId, DateTimeOffset started)
    {
        var begun = DateTimeOffset.UtcNow;
        var deadline = begun + LimitFor(action);
        var answered = begun;
        while (true)
        {
            await Task.Delay(Pause(DateTimeOffset.UtcNow - started));
            string error;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var server = await scope.ServiceProvider.GetRequiredService<HubDbContext>().Servers.AsNoTracking().FirstOrDefaultAsync(s => s.Id == serverId);
                if (server is null) return (false, $"job {jobId}, Ergebnis unbekannt: Server wurde entfernt");
                var r = await scope.ServiceProvider.GetRequiredService<AgentClient>().GetAsync(server, $"v1/jobs/{jobId}", ProtocolJson.Default.JobInfo, CancellationToken.None);
                if (r.Ok && r.Value is { } job)
                {
                    if (job.State != JobStates.Running) return (job.State == JobStates.Succeeded, $"job {jobId}, exit {job.ExitCode}");
                    answered = DateTimeOffset.UtcNow;
                }
                else if (r.Status == StatusCodes.Status404NotFound)
                    return (false, $"job {jobId}, Ergebnis unbekannt: auf dem Agent nicht mehr vorhanden (Agent neu gestartet?)");
                error = r.Error ?? "";
            }
            catch (Exception ex)
            {
                // Usually the database; the job goes on without it.
                log.LogWarning(ex, "{Action} job {Job}: asking for its state failed", action, jobId);
                error = "Fehler im Hub, siehe dessen Log";
            }
            var now = DateTimeOffset.UtcNow;
            if (now - answered > MaxSilence) return (false, $"job {jobId}, Ergebnis unbekannt: keine Antwort seit {MaxSilence.TotalMinutes:0} min ({error})");
            if (now > deadline) return (false, $"job {jobId}, Ergebnis unbekannt: läuft nach {LimitFor(action).TotalHours:0} h noch");
        }
    }

    /// <summary>Every second at first (a restart is quick), every 15 seconds for a job that takes hours.</summary>
    private TimeSpan Pause(TimeSpan age) => PollInterval * (age.TotalMinutes < 1 ? 1 : age.TotalMinutes < 10 ? 5 : 15);
}
