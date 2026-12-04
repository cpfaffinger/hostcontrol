using System.Collections.Concurrent;
using System.Security.Cryptography;
using HostControl.Hub.Data;
using HostControl.Protocol;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HostControl.Hub.Services;

/// <summary>The agent programs this hub ships (directory "agent/&lt;runtime&gt;" of the image) and their SHA-256.</summary>
public sealed class AgentBinaries(string directory)
{
    public static readonly string[] Runtimes = ["linux-x64", "linux-arm64"];

    private readonly ConcurrentDictionary<string, (long Length, DateTime Modified, string Sha256)> _hashes = new();

    public AgentBinaries() : this(Path.Combine(AppContext.BaseDirectory, "agent")) { }

    /// <summary>Runtime for the architecture an agent reports ("x64", "arm64").</summary>
    public static string? RuntimeFor(string? arch) => arch?.Trim().ToLowerInvariant() switch
    {
        "x64" or "amd64" or "x86_64" => "linux-x64",
        "arm64" or "aarch64" => "linux-arm64",
        _ => null,
    };

    public string? PathOf(string runtime)
    {
        if (!Runtimes.Contains(runtime)) return null;
        var path = Path.Combine(directory, runtime, "hostcontrol-agent");
        return File.Exists(path) ? path : null;
    }

    /// <summary>SHA-256 (lower-case hex) of the shipped program, or null when the hub has none for this runtime.</summary>
    public string? Sha256Of(string runtime)
    {
        if (PathOf(runtime) is not { } path) return null;
        var file = new FileInfo(path);
        if (_hashes.TryGetValue(runtime, out var known) && known.Length == file.Length && known.Modified == file.LastWriteTimeUtc)
            return known.Sha256;
        using var stream = file.OpenRead();
        var sha = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        _hashes[runtime] = (file.Length, file.LastWriteTimeUtc, sha);
        return sha;
    }
}

public enum AgentBuildState
{
    /// <summary>Not checked yet, or the hub has no program to compare with.</summary>
    Unknown,
    Current,
    Outdated,
    Updating,
    Failed,
    /// <summary>The agent is older than the self-update; it needs the install command once.</summary>
    Unsupported,
    Unreachable,
}

/// <summary>What the hub last learned about an agent's build. <see cref="Text"/> is shown in the UI (German).</summary>
public sealed record AgentBuildStatus(AgentBuildState State, string Text, string? Revision, DateTimeOffset At);

/// <summary>
/// Keeps agents on the build the hub ships. The hub compares the SHA-256 of the program an agent runs with the
/// one in its own image and, if they differ, sends a signed order naming the expected hash; the agent downloads
/// the program from the hub, verifies it and restarts (see SelfUpdater in the agent). Agents never ask for
/// updates themselves.
/// </summary>
public sealed class AgentUpdater(IServiceScopeFactory scopes, AgentBinaries binaries, ILogger<AgentUpdater> log)
{
    private readonly ConcurrentDictionary<Guid, AgentBuildStatus> _status = new();
    // Build that could not be installed on a server: the automatic run does not order it again (a person can).
    private readonly ConcurrentDictionary<Guid, string> _failedBuild = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();

    /// <summary>Pause between two looks at an agent that is updating.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>How long an agent may take to come back with the new build.</summary>
    public TimeSpan UpdateTimeout { get; set; } = TimeSpan.FromMinutes(4);

    public AgentBuildStatus? StatusOf(Guid serverId) => _status.GetValueOrDefault(serverId);

    private AgentBuildStatus Set(Guid serverId, AgentBuildState state, string text, string? revision) =>
        _status[serverId] = new AgentBuildStatus(state, text, revision, DateTimeOffset.UtcNow);

    /// <summary>An outdated agent that the automatic run leaves alone for now (production servers wait); <paramref name="why"/> is shown.</summary>
    public AgentBuildStatus Hold(Guid serverId, string why) =>
        Set(serverId, AgentBuildState.Outdated, "Update verfügbar – " + why, StatusOf(serverId)?.Revision);

    /// <summary>Compares what the agent reports about itself with the program the hub ships.</summary>
    public AgentBuildStatus Observe(Server server, AgentInfo info)
    {
        var expected = AgentBinaries.RuntimeFor(info.Arch) is { } runtime ? binaries.Sha256Of(runtime) : null;
        if (expected is null) return Set(server.Id, AgentBuildState.Unknown, $"Der Hub liefert kein Agent-Programm für {info.Arch} aus", info.Revision);
        if (info.BinarySha256 == expected) return Set(server.Id, AgentBuildState.Current, "aktuell", info.Revision);
        if (info.ApiVersion < ProtocolInfo.SelfUpdateApiVersion || info.BinarySha256 is null)
            return Set(server.Id, AgentBuildState.Unsupported, "zu alt für die Fernaktualisierung – einmal den Installationsbefehl ohne Token ausführen", info.Revision);
        return Set(server.Id, AgentBuildState.Outdated, "Update verfügbar", info.Revision);
    }

    /// <summary>
    /// Runs <see cref="CheckAsync"/> detached from the calling request (an update outlives a page request) and
    /// returns its task, so the caller can wait for a while and then let it finish on its own.
    /// </summary>
    public Task<AgentBuildStatus> StartUpdate(Guid serverId, string? actor)
    {
        // Do not carry the request's HttpContext into the background: it is recycled when the request ends.
        using (ExecutionContext.SuppressFlow())
        {
            return Task.Run(async () =>
            {
                try
                {
                    return await CheckAsync(serverId, update: true, retryFailed: true, actor, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    log.LogError(ex, "agent update of server {Server} failed", serverId);
                    return Set(serverId, AgentBuildState.Failed, ex.Message, StatusOf(serverId)?.Revision);
                }
            });
        }
    }

    /// <summary>
    /// Asks the agent for its build and, with <paramref name="update"/>, orders an update if it differs from the
    /// hub's and waits until the agent is back with the new build (or has reported why not).
    /// </summary>
    public async Task<AgentBuildStatus> CheckAsync(Guid serverId, bool update, bool retryFailed, string? actor, CancellationToken ct)
    {
        var gate = _gates.GetOrAdd(serverId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
            var agents = scope.ServiceProvider.GetRequiredService<AgentClient>();
            var audit = scope.ServiceProvider.GetRequiredService<AuditService>();

            var server = await db.Servers.FirstOrDefaultAsync(s => s.Id == serverId, ct);
            if (server is null || !server.IsEnrolled) return Set(serverId, AgentBuildState.Unknown, "noch nicht angebunden", null);

            var info = await agents.GetAsync(server, "v1/info", ProtocolJson.Default.AgentInfo, ct);
            if (!info.Ok || info.Value is not { } before)
                return Set(serverId, AgentBuildState.Unreachable, "Agent nicht erreichbar: " + info.Error, StatusOf(serverId)?.Revision);

            var status = Observe(server, before);
            server.AgentVersion = before.Version;
            server.LastSeenAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            if (!update || status.State != AgentBuildState.Outdated) return status;

            var expected = binaries.Sha256Of(AgentBinaries.RuntimeFor(before.Arch)!)!;
            if (!retryFailed && _failedBuild.GetValueOrDefault(serverId) == expected)
                return Set(serverId, AgentBuildState.Failed, "letztes Update fehlgeschlagen – von Hand erneut auslösen", before.Revision);

            Set(serverId, AgentBuildState.Updating, "Update läuft", before.Revision);
            var order = await agents.OrderUpdateAsync(server, expected, ct);
            if (!order.Ok || order.Value is not { } job)
            {
                // 409: the agent is busy (unit jobs running) - not a failure, the next run tries again.
                if (order.Status == StatusCodes.Status409Conflict)
                    return Set(serverId, AgentBuildState.Outdated, "Update verschoben: " + order.Error, before.Revision);
                return await FailAsync(order.Error ?? "Auftrag abgelehnt");
            }

            log.LogInformation("agent {Server}: update ordered ({From} -> {To})", server.Name, before.Revision ?? "?", ProtocolInfo.Revision ?? expected[..12]);
            var deadline = DateTimeOffset.UtcNow + UpdateTimeout;
            while (DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(PollInterval, ct);
                // While the agent restarts it does not answer; that is expected.
                var now = await agents.GetAsync(server, "v1/info", ProtocolJson.Default.AgentInfo, ct);
                if (now.Ok && now.Value is { } after && after.BinarySha256 == expected)
                {
                    _failedBuild.TryRemove(serverId, out _);
                    server.AgentVersion = after.Version;
                    server.LastSeenAt = DateTimeOffset.UtcNow;
                    server.LastError = null;
                    await db.SaveChangesAsync(ct);
                    await audit.WriteAsync("agent-update", true, server: server.Name,
                        detail: $"{before.Version} {before.Revision ?? "?"} → {after.Version} {after.Revision ?? "?"}", user: actor);
                    return Set(serverId, AgentBuildState.Current, "aktuell", after.Revision);
                }
                var progress = await agents.GetAsync(server, $"v1/jobs/{job.Id}", ProtocolJson.Default.JobInfo, ct);
                if (progress.Ok && progress.Value is { State: JobStates.Failed } failed)
                    return await FailAsync(failed.Output.Trim().Split('\n')[^1]);
            }
            return await FailAsync("Agent meldet sich nach dem Update nicht mit dem neuen Stand");

            async Task<AgentBuildStatus> FailAsync(string reason)
            {
                _failedBuild[serverId] = expected;
                log.LogWarning("agent {Server}: update failed: {Reason}", server.Name, reason);
                await audit.WriteAsync("agent-update", false, server: server.Name, detail: reason, user: actor);
                return Set(serverId, AgentBuildState.Failed, "Update fehlgeschlagen: " + reason, before.Revision);
            }
        }
        finally
        {
            gate.Release();
        }
    }
}

/// <summary>
/// Checks every enrolled agent shortly after the hub has started (a new hub image carries new agent programs)
/// and then at every interval; with <see cref="HubOptions.AgentAutoUpdate"/> it also orders the updates.
/// </summary>
public sealed class AgentAutoUpdateService(AgentUpdater updater, IServiceScopeFactory scopes, IOptions<HubOptions> options, ILogger<AgentAutoUpdateService> log)
    : BackgroundService
{
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(45);

    /// <summary>
    /// When this hub, and with it the agent build it ships, started. Production servers get automatic updates only
    /// once the build has run this long on the other servers.
    /// </summary>
    internal DateTimeOffset Started { get; set; } = DateTimeOffset.UtcNow;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value;
        log.LogInformation("agent updates: {Mode}, every {Minutes} min", o.AgentAutoUpdate ? "automatic" : "by hand only", Math.Max(1, o.AgentUpdateIntervalMinutes));
        try
        {
            await Task.Delay(StartDelay, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                await RunOnceAsync(o.AgentAutoUpdate, stoppingToken);
                await Task.Delay(TimeSpan.FromMinutes(Math.Max(1, o.AgentUpdateIntervalMinutes)), stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // hub is shutting down
        }
    }

    internal async Task RunOnceAsync(bool update, CancellationToken ct)
    {
        List<(Guid Id, bool Production)> servers;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
            servers = (await db.Servers.Where(s => s.AgentPublicKeyPem != null).OrderBy(s => s.Name)
                .Select(s => new { s.Id, s.Production }).ToListAsync(ct)).Select(s => (s.Id, s.Production)).ToList();
        }

        // Other servers first; production servers in a second round, and only when the build has proven itself.
        await CheckAllAsync(servers.Where(s => !s.Production).Select(s => s.Id), update, null, ct);
        var openAt = Started.AddMinutes(Math.Max(0, options.Value.AgentProductionUpdateDelayMinutes));
        var failedElsewhere = servers.Any(s => !s.Production && updater.StatusOf(s.Id)?.State == AgentBuildState.Failed);
        var hold = !update ? null
            : failedElsewhere ? "für Produktion zurückgehalten, weil das Update auf einem anderen Server fehlgeschlagen ist"
            : DateTimeOffset.UtcNow < openAt ? $"kommt für Produktion automatisch ab {openAt.ToLocalTime():dd.MM. HH:mm}"
            : null;
        await CheckAllAsync(servers.Where(s => s.Production).Select(s => s.Id), update && hold is null, hold, ct);
    }

    private Task CheckAllAsync(IEnumerable<Guid> ids, bool update, string? hold, CancellationToken ct) =>
        // A few at a time: one dead agent (30 s timeout) or one slow update (minutes) must not hold up the rest,
        // and not every agent of the fleet should restart in the same moment.
        Parallel.ForEachAsync(ids, new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct }, async (id, token) =>
        {
            try
            {
                var status = await updater.CheckAsync(id, update, retryFailed: false, actor: "auto", token);
                if (hold is not null && status.State == AgentBuildState.Outdated) updater.Hold(id, hold);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "agent update check of server {Server} failed", id);
            }
        });

    private const int Concurrency = 4;
}
