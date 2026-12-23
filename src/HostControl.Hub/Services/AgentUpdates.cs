using System.Collections.Concurrent;
using System.Diagnostics;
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
    // Build that could not be installed on a server: the automatic run does not order it again (a person can), and
    // production servers do not get it. An agent that no longer answers must not clear this: that may be the damage.
    private readonly ConcurrentDictionary<Guid, string> _failedBuild = new();
    // Build a server was seen running: an agent that runs another one again has fallen back from it.
    private readonly ConcurrentDictionary<Guid, string> _ran = new();
    // Since when a server runs the shipped build: how long it has proven itself there. Starts anew with the hub and after each gap.
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _runsSince = new();
    // Downloads that failed in a row: the hub or its proxy may just have been restarting.
    private readonly ConcurrentDictionary<Guid, (string Build, int Count)> _downloadErrors = new();
    // Servers whose agent takes no updates from the hub (switched off there, nobody would restart it).
    private readonly ConcurrentDictionary<Guid, byte> _refuses = new();
    private volatile bool _restored;
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();

    /// <summary>Pause between two looks at an agent that is updating.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>How long an agent may take to come back with the new build.</summary>
    public TimeSpan UpdateTimeout { get; set; } = TimeSpan.FromMinutes(4);

    /// <summary>So many failed downloads in a row are taken for a passing problem of the network or the hub.</summary>
    private const int DownloadAttempts = 3;

    // Answers with which an agent refuses updates for good (SelfUpdater); the other refusals pass.
    private static readonly string[] Refusals = ["switched off on this host", "not supported on this platform", "not run by a service manager", "does not know its hub"];

    public AgentBuildStatus? StatusOf(Guid serverId) => _status.GetValueOrDefault(serverId);

    /// <summary>True when the build this hub ships could not be installed on the server, or the agent did not keep running with it.</summary>
    public bool HasFailed(Guid serverId) => _failedBuild.TryGetValue(serverId, out var build) && AgentBinaries.Runtimes.Any(r => binaries.Sha256Of(r) == build);

    /// <summary>Since when, without a gap this hub knows of, the server has been running the shipped build; null when it does not.</summary>
    public DateTimeOffset? RunsSince(Guid serverId) => _runsSince.TryGetValue(serverId, out var since) ? since : null;

    /// <summary>False when it is known that the agent never takes a build from this hub: nothing to wait for there.</summary>
    public bool CanUpdate(Guid serverId) => !_refuses.ContainsKey(serverId)
        && StatusOf(serverId)?.State is not (AgentBuildState.Unsupported or AgentBuildState.Unknown);

    /// <summary>
    /// Reads once after the hub's start from the audit log which servers did not take the shipped build: a restart of
    /// the hub must not release it for production.
    /// </summary>
    public async Task RestoreAsync(CancellationToken ct)
    {
        if (_restored) return;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
        var servers = await db.Servers.AsNoTracking().Select(s => new { s.Id, s.Name }).ToListAsync(ct);
        foreach (var s in servers)
        {
            var last = await db.Audit.AsNoTracking().Where(a => a.Action == "agent-update" && a.Server == s.Name).OrderByDescending(a => a.Id).FirstOrDefaultAsync(ct);
            var build = AgentBinaries.Runtimes.Select(binaries.Sha256Of).FirstOrDefault(b => b is not null && last?.Detail?.Contains(BuildTag(b), StringComparison.Ordinal) == true);
            // An update ordered by hand meanwhile knows better.
            if (build is not null) (last!.Success ? _ran : _failedBuild).TryAdd(s.Id, build);
        }
        _restored = true;
    }

    /// <summary>How the audit log names a build, see <see cref="RestoreAsync"/>.</summary>
    private static string BuildTag(string sha256) => $"[Build {sha256[..12]}]";

    private AgentBuildStatus Set(Guid serverId, AgentBuildState state, string text, string? revision)
    {
        var now = DateTimeOffset.UtcNow;
        if (state == AgentBuildState.Current) _runsSince.TryAdd(serverId, now);
        else _runsSince.TryRemove(serverId, out _);
        return _status[serverId] = new AgentBuildStatus(state, text, revision, now);
    }

    /// <summary>An outdated agent that the automatic run leaves alone for now (production servers wait); <paramref name="why"/> is shown.</summary>
    public AgentBuildStatus Hold(Guid serverId, string why) =>
        Set(serverId, AgentBuildState.Outdated, "Update verfügbar – " + why, StatusOf(serverId)?.Revision);

    /// <summary>Compares what the agent reports about itself with the program the hub ships.</summary>
    public AgentBuildStatus Observe(Server server, AgentInfo info)
    {
        var expected = AgentBinaries.RuntimeFor(info.Arch) is { } runtime ? binaries.Sha256Of(runtime) : null;
        if (expected is null) return Set(server.Id, AgentBuildState.Unknown, $"Der Hub liefert kein Agent-Programm für {info.Arch} aus", info.Revision);
        if (info.BinarySha256 == expected)
        {
            _failedBuild.TryRemove(server.Id, out _);
            _ran[server.Id] = expected;
            return Set(server.Id, AgentBuildState.Current, "aktuell", info.Revision);
        }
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
            if (!retryFailed && _ran.GetValueOrDefault(serverId) == expected)
                return await FailAsync("der Agent lief schon mit diesem Build und läuft jetzt wieder mit einem anderen (zurückgefallen?)");

            Set(serverId, AgentBuildState.Updating, "Update läuft", before.Revision);
            var order = await agents.OrderUpdateAsync(server, expected, ct);
            if (!order.Ok || order.Value is not { } job)
            {
                // 409: the agent is busy (unit jobs running) - not a failure, the next run tries again.
                if (order.Status == StatusCodes.Status409Conflict)
                {
                    if (Refusals.Any(r => order.Error?.Contains(r, StringComparison.Ordinal) == true)) _refuses[serverId] = 0;
                    return Postpone(order.Error);
                }
                // The agent or the proxy in front of it did not answer: says nothing about the build.
                if (order.Status is 0 or StatusCodes.Status502BadGateway or StatusCodes.Status503ServiceUnavailable or StatusCodes.Status504GatewayTimeout)
                    return Set(serverId, AgentBuildState.Unreachable, "Agent nicht erreichbar: " + order.Error, before.Revision);
                return await FailAsync(order.Error ?? "Auftrag abgelehnt");
            }
            _refuses.TryRemove(serverId, out _);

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
                    _downloadErrors.TryRemove(serverId, out _);
                    _ran[serverId] = expected;
                    server.AgentVersion = after.Version;
                    server.LastSeenAt = DateTimeOffset.UtcNow;
                    server.LastError = null;
                    await db.SaveChangesAsync(ct);
                    await audit.WriteAsync("agent-update", true, server: server.Name,
                        detail: $"{before.Version} {before.Revision ?? "?"} → {after.Version} {after.Revision ?? "?"} {BuildTag(expected)}", user: actor);
                    return Set(serverId, AgentBuildState.Current, "aktuell", after.Revision);
                }
                var progress = await agents.GetAsync(server, $"v1/jobs/{job.Id}", ProtocolJson.Default.JobInfo, ct);
                if (progress.Ok && progress.Value is { State: JobStates.Failed } failed)
                {
                    var reason = failed.Output.Trim().Split('\n')[^1];
                    // A unit's job started during the download; agents before the exit code only say so.
                    if (failed.ExitCode == JobExitCodes.Postponed || failed.Output.Contains("the hub will try again", StringComparison.Ordinal))
                        return Postpone(reason);
                    if (IsDownloadError(failed.Output))
                    {
                        var tries = _downloadErrors.TryGetValue(serverId, out var e) && e.Build == expected ? e.Count + 1 : 1;
                        _downloadErrors[serverId] = (expected, tries);
                        if (tries < DownloadAttempts) return Postpone($"Download fehlgeschlagen (Versuch {tries} von {DownloadAttempts}): {reason}");
                    }
                    return await FailAsync(reason);
                }
            }
            return await FailAsync("Agent meldet sich nach dem Update nicht mit dem neuen Stand");

            // Nothing is wrong with the build: the next run tries again.
            AgentBuildStatus Postpone(string? why)
            {
                log.LogInformation("agent {Server}: update postponed: {Reason}", server.Name, why);
                return Set(serverId, AgentBuildState.Outdated, "Update verschoben: " + why, before.Revision);
            }

            async Task<AgentBuildStatus> FailAsync(string reason)
            {
                _failedBuild[serverId] = expected;
                _downloadErrors.TryRemove(serverId, out _);
                log.LogWarning("agent {Server}: update failed: {Reason}", server.Name, reason);
                // The audit log cuts long texts: the build must stay in it.
                await audit.WriteAsync("agent-update", false, server: server.Name, detail: $"{UpdateJobs.Cut(reason, 1900)} {BuildTag(expected)}", user: actor);
                return Set(serverId, AgentBuildState.Failed, "Update fehlgeschlagen: " + reason, before.Revision);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The job ended before it had the whole program; a wrong checksum or a program that does not start is no passing problem.</summary>
    private static bool IsDownloadError(string output) => output.Contains("] downloading ", StringComparison.Ordinal)
        && !output.Contains("checksum mismatch", StringComparison.Ordinal) && !output.Contains("does not start here", StringComparison.Ordinal)
        && !output.Contains("] verified:", StringComparison.Ordinal) && !output.Contains("larger than an agent program can be", StringComparison.Ordinal);
}

/// <summary>
/// Checks every enrolled agent shortly after the hub has started (a new hub image carries new agent programs)
/// and then at every interval; with <see cref="HubOptions.AgentAutoUpdate"/> it also orders the updates. Production
/// servers get a build only after it has run on another server for a while and failed on none (<see cref="HoldFor"/>),
/// one after the other.
/// </summary>
public sealed class AgentAutoUpdateService(AgentUpdater updater, IServiceScopeFactory scopes, IOptions<HubOptions> options, ILogger<AgentAutoUpdateService> log)
    : BackgroundService
{
    // Tests shorten these.
    internal TimeSpan StartDelay { get; set; } = TimeSpan.FromSeconds(45);
    internal TimeSpan Step { get; set; } = TimeSpan.FromSeconds(20);
    internal TimeSpan Minute { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// When this hub, and with it the agent build it ships, started: production waits from then on when there is no
    /// other server on which the build could run first.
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
                try
                {
                    await RunOnceAsync(o.AgentAutoUpdate, stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    // An exception that leaves this method would stop the whole hub.
                    log.LogWarning(ex, "agent update round failed");
                }
                await PauseAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // hub is shutting down
        }
    }

    /// <summary>Waits for the next round in short steps: a shorter interval on the settings page applies at once, not after the old one.</summary>
    internal async Task PauseAsync(CancellationToken ct)
    {
        var from = Stopwatch.GetTimestamp();
        while (Minute * Math.Max(1, options.Value.AgentUpdateIntervalMinutes) - Stopwatch.GetElapsedTime(from) is var left && left > TimeSpan.Zero)
            await Task.Delay(left < Step ? left : Step, ct);
    }

    internal async Task RunOnceAsync(bool update, CancellationToken ct)
    {
        await updater.RestoreAsync(ct);
        List<(Guid Id, string Name, bool Production)> servers;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
            servers = (await db.Servers.Where(s => s.AgentPublicKeyPem != null).OrderBy(s => s.Name)
                .Select(s => new { s.Id, s.Name, s.Production }).ToListAsync(ct)).Select(s => (s.Id, s.Name, s.Production)).ToList();
        }

        // A round can take a while: whether automatic updates are still on is asked again before each server.
        bool Update() => update && options.Value.AgentAutoUpdate;
        // Other servers first; production servers in a second round, and only when the build has proven itself.
        await CheckAllAsync(servers.Where(s => !s.Production).Select(s => s.Id), Concurrency, _ => (Update(), null), ct);
        // Production one at a time while updates go out: the first agent that does not come back stops the rest.
        // Decided once: when the waiting time ends in the middle of a round, the updates begin with the next one.
        var open = Update() && servers.Any(s => s.Production && HoldFor(s.Id, servers) is null);
        await CheckAllAsync(servers.Where(s => s.Production).Select(s => s.Id), open ? 1 : Concurrency,
            id => !Update() ? (false, null) : HoldFor(id, servers) is { } hold ? (false, hold) : (open, null), ct);
    }

    /// <summary>
    /// Why the automatic run does not give this production server the shipped build now, or null. The build must have
    /// run on a server without production for the waiting time. An agent that does not answer never counts as proof: it
    /// may be the one the build has brought down.
    /// </summary>
    private string? HoldFor(Guid id, IReadOnlyList<(Guid Id, string Name, bool Production)> servers)
    {
        if (servers.FirstOrDefault(s => s.Id != id && updater.HasFailed(s.Id)) is { Name: { } failed })
            return $"für Produktion zurückgehalten, weil das Update auf {failed} fehlgeschlagen ist";
        var others = servers.Where(s => !s.Production && updater.CanUpdate(s.Id)).ToList();
        // The first of them counts, not the hub's start: an agent that was busy or away gets the build hours later.
        var since = others.Count == 0 ? Started : others.Min(s => updater.RunsSince(s.Id));
        if (since is not { } from) return $"wartet, bis dieser Build auf einem Server ohne Produktion läuft ({string.Join(", ", others.Select(s => s.Name))})";
        var openAt = from.AddMinutes(Math.Max(0, options.Value.AgentProductionUpdateDelayMinutes));
        return DateTimeOffset.UtcNow < openAt ? $"kommt für Produktion automatisch ab {openAt.ToLocalTime():dd.MM. HH:mm}" : null;
    }

    private Task CheckAllAsync(IEnumerable<Guid> ids, int concurrency, Func<Guid, (bool Update, string? Hold)> decide, CancellationToken ct) =>
        // A few at a time: one dead agent (30 s timeout) or one slow update (minutes) must not hold up the rest,
        // and not every agent of the fleet should restart in the same moment.
        Parallel.ForEachAsync(ids, new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = ct }, async (id, token) =>
        {
            try
            {
                var (update, hold) = decide(id);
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
