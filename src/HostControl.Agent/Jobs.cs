using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using HostControl.Protocol;

namespace HostControl.Agent;

/// <summary>
/// Long actions (start/stop, backup, restore) run as jobs: the request returns at once with a job id,
/// the hub polls the job. One running job per unit at a time.
/// </summary>
/// <param name="log">For the start and end of every job.</param>
/// <param name="runningFile">
/// Lists the running jobs, one per line, for the install script: it must not restart the agent (and with it the
/// programs the agent started) meanwhile. The file is missing while nothing runs. Null: not written.
/// </param>
public sealed class JobManager(ILogger<JobManager> log, string? runningFile = null)
{
    private const int MaxOutputChars = 512 * 1024;
    private static readonly TimeSpan Keep = TimeSpan.FromHours(24);
    private readonly ConcurrentDictionary<string, Job> _jobs = new();
    private readonly string? _runningFile = WithoutOldEntries(runningFile);
    private bool _closed;

    public static string RunningPath(string dir) => Path.Combine(dir, "jobs-running");

    private sealed class Job
    {
        public required string Id;
        public required string Kind;
        public required string Name;
        public required string Action;
        public string State = JobStates.Running;
        public DateTimeOffset StartedAt = DateTimeOffset.UtcNow;
        public DateTimeOffset? FinishedAt;
        public int? ExitCode;
        public readonly StringBuilder Output = new();

        public JobInfo ToInfo()
        {
            lock (Output)
                return new JobInfo(Id, Kind, Name, Action, State, StartedAt, FinishedAt, ExitCode, Output.ToString());
        }

        public void Append(string line)
        {
            lock (Output)
            {
                Output.Append(line).Append('\n');
                // Trim in larger steps: removing from the front on every line copies a megabyte per line.
                if (Output.Length > MaxOutputChars + MaxOutputChars / 4) Output.Remove(0, Output.Length - MaxOutputChars);
            }
        }
    }

    public JobInfo? Get(string id)
    {
        Purge();
        return _jobs.TryGetValue(id, out var job) ? job.ToInfo() : null;
    }

    /// <summary>True while the agent takes no jobs (it is about to restart for an update).</summary>
    public bool IsClosed
    {
        get { lock (_jobs) return _closed; }
    }

    /// <summary>True while a job for this unit is running.</summary>
    public bool IsBusy(UnitDef unit) =>
        _jobs.Values.Any(j => j.State == JobStates.Running && j.Kind == unit.Kind && j.Name == unit.Name);

    /// <summary>Units with a running job, not counting <paramref name="except"/>.</summary>
    public IReadOnlyList<string> RunningUnits(UnitDef except) =>
        _jobs.Values.Where(j => j.State == JobStates.Running && !(j.Kind == except.Kind && j.Name == except.Name))
            .Select(j => $"{j.Kind}/{j.Name}").Distinct().ToList();

    /// <summary>
    /// Stops accepting jobs before the agent restarts itself. Fails (and changes nothing) while a job other
    /// than the one of <paramref name="except"/> is running.
    /// </summary>
    public bool TryClose(UnitDef except)
    {
        lock (_jobs)
        {
            if (RunningUnits(except).Count > 0) return false;
            _closed = true;
            return true;
        }
    }

    /// <summary>Takes jobs again after <see cref="TryClose"/> when the restart is not going to happen.</summary>
    public void Reopen()
    {
        lock (_jobs) _closed = false;
    }

    /// <summary>
    /// Keeps the unit busy for an action that is no job: until the result is disposed no job of the unit starts and the
    /// agent does not restart for an update. Null when the unit is busy already. Other units are not held up.
    /// </summary>
    public IDisposable? Reserve(UnitDef unit, string action)
    {
        lock (_jobs)
        {
            if (_closed || IsBusy(unit)) return null;
            var job = new Job { Id = Guid.NewGuid().ToString("n"), Kind = unit.Kind, Name = unit.Name, Action = action };
            _jobs[job.Id] = job;
            SaveRunning();
            return new Reservation(() =>
            {
                lock (_jobs)
                {
                    _jobs.TryRemove(job.Id, out _);
                    SaveRunning();
                }
            });
        }
    }

    private sealed class Reservation(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    /// <summary>
    /// Starts a job, or returns null when another job for the same unit is still running. <paramref name="refuse"/> can
    /// say no as well (null then, too); it is asked while no job of the unit runs and none can start.
    /// </summary>
    public JobInfo? Start(UnitDef unit, string action, Func<Action<string>, CancellationToken, Task<int>> work, Func<bool>? refuse = null)
    {
        Purge();
        lock (_jobs)
        {
            if (_closed || IsBusy(unit) || refuse?.Invoke() == true) return null;
            var job = new Job { Id = Guid.NewGuid().ToString("n"), Kind = unit.Kind, Name = unit.Name, Action = action };
            _jobs[job.Id] = job;
            SaveRunning();
            _ = Task.Run(async () =>
            {
                log.LogInformation("job {Id}: {Action} {Unit} started", job.Id, action, unit.Key);
                int code;
                try
                {
                    code = await work(job.Append, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    job.Append("[hostcontrol] " + ex.Message);
                    code = 1;
                }
                job.ExitCode = code;
                job.FinishedAt = DateTimeOffset.UtcNow;
                lock (_jobs)
                {
                    job.State = code == 0 ? JobStates.Succeeded : JobStates.Failed;
                    SaveRunning();
                }
                log.LogInformation("job {Id}: {Action} {Unit} finished with {Code}", job.Id, action, unit.Key, code);
            });
            return job.ToInfo();
        }
    }

    /// <summary>Called with the lock held. The list only helps the install script: a full disk must not stop a job.</summary>
    private void SaveRunning()
    {
        if (_runningFile is null) return;
        try
        {
            var running = _jobs.Values.Where(j => j.State == JobStates.Running).OrderBy(j => j.StartedAt).Select(j => $"{j.Kind}/{j.Name} {j.Action}\n").ToList();
            if (running.Count == 0) File.Delete(_runningFile);
            else AgentConfig.WriteOwnerOnly(_runningFile, string.Concat(running));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("list of running jobs not saved: {Error}", ex.Message);
        }
    }

    /// <summary>The jobs of the previous process ended with it.</summary>
    private static string? WithoutOldEntries(string? path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // written anew with the next job
        }
        return path;
    }

    private void Purge()
    {
        var limit = DateTimeOffset.UtcNow - Keep;
        foreach (var (id, job) in _jobs)
            if (job.FinishedAt < limit) _jobs.TryRemove(id, out _);
    }
}

/// <summary>Executes the unit actions with fixed command lines.</summary>
public sealed partial class UnitOperations(IProcessRunner runner, JobManager jobs)
{
    private static readonly TimeSpan ServiceTimeout = TimeSpan.FromMinutes(15);
    // Generous on purpose: stopping the "docker exec" client does not stop dockerweb inside the container, so a
    // timeout would free the stage for the next save or restore while the first one is still writing.
    private static readonly TimeSpan BackupTimeout = TimeSpan.FromHours(8);

    /// <summary>
    /// Start, stop or restart through the unit's systemd service. The services are oneshot units that stay
    /// "active" after <c>docker compose up -d</c>, so systemd does nothing for a start on an active unit or a
    /// stop on an inactive one - even when the containers were stopped or started by hand in between. In those
    /// cases the same compose command the service would run is executed directly.
    /// </summary>
    public JobInfo? Lifecycle(UnitDef unit, string verb) =>
        jobs.Start(unit, verb, async (append, ct) =>
        {
            var service = unit.SystemdUnit + ".service";
            var state = await runner.RunAsync("systemctl", ["is-active", service], TimeSpan.FromSeconds(20), ct: ct);
            var active = state.Output.Trim() == "active";
            // Not while systemd is busy with the unit ("activating", "deactivating"): then it queues the request itself.
            var idle = state.Output.Trim() is "inactive" or "failed";

            switch (verb)
            {
                case "start" when active:
                    append($"[hostcontrol] {unit.SystemdUnit} is already active - bringing its containers up");
                    return await Compose(unit, ["up", "-d", "--remove-orphans"], append, ct);
                case "stop" when idle:
                    append($"[hostcontrol] {unit.SystemdUnit} is not active - removing containers that run without it");
                    var stopped = await Compose(unit, ["down"], append, ct);
                    return state.Output.Trim() == "failed" ? await StoppedAsync(stopped) : stopped;
                case "restart" when idle:
                    append($"[hostcontrol] {unit.SystemdUnit} is not active - removing containers that run without it first");
                    var down = await Compose(unit, ["down"], append, ct);
                    if (down != 0) return down;
                    break;
            }

            append($"$ systemctl {verb} {unit.SystemdUnit}");
            var r = await runner.RunAsync("systemctl", [verb, service], ServiceTimeout, onLine: append, ct: ct);
            // systemctl reports success also when the service's stop command has failed.
            if (verb == "stop" && r.Ok && (await runner.RunAsync("systemctl", ["is-active", service], TimeSpan.FromSeconds(20), ct: ct)).Output.Trim() == "failed")
            {
                append($"[hostcontrol] the stop command of {unit.SystemdUnit} failed (see journalctl -u {unit.SystemdUnit})");
                return await StoppedAsync(1);
            }
            return r.ExitCode;

            // systemd would go on calling the unit "failed", which the monitor takes for down, not for stopped on purpose.
            // "docker compose down" can also fail when all containers are gone, e.g. because its network is still in use.
            async Task<int> StoppedAsync(int exitCode)
            {
                if (exitCode != 0)
                {
                    var left = await runner.RunAsync("docker", ["compose", "ps", "-aq"], TimeSpan.FromSeconds(60), workDir: unit.Path, ct: ct);
                    // Only ids count: compose also prints warnings about the file.
                    if (!left.Ok || left.Output.Split('\n').Any(l => l.Trim() is { Length: >= 12 } id && id.All(char.IsAsciiHexDigit))) return exitCode;
                    append("[hostcontrol] all containers are gone, so it is stopped");
                }
                append($"$ systemctl reset-failed {unit.SystemdUnit}");
                return (await runner.RunAsync("systemctl", ["reset-failed", service], TimeSpan.FromSeconds(20), onLine: append, ct: ct)).ExitCode;
            }
        });

    private async Task<int> Compose(UnitDef unit, string[] args, Action<string> append, CancellationToken ct)
    {
        append($"$ docker compose {string.Join(' ', args)}  (in {unit.Path})");
        var r = await runner.RunAsync("docker", ["compose", .. args], ServiceTimeout, workDir: unit.Path, onLine: append, ct: ct);
        return r.ExitCode;
    }

    /// <summary>
    /// Saves a backup. Without <paramref name="overwrite"/> only into a free slot; <c>SlotUsed</c> tells why there is no job then.
    /// </summary>
    public (JobInfo? Job, bool SlotUsed) BackupSave(UnitDef unit, int slot, bool overwrite)
    {
        var used = false;
        var job = jobs.Start(unit, $"backup-save {slot}",
            (append, ct) => Dockerweb(unit, ["save", slot.ToString(System.Globalization.CultureInfo.InvariantCulture)], append, ct),
            // Asked by the job manager, not before: a save that is just ending may be filling the slot.
            refuse: () => used = !overwrite && HostInventory.Backups(unit).Any(b => b.Slot == slot));
        return (job, used);
    }

    public JobInfo? BackupRestore(UnitDef unit, int slot) =>
        jobs.Start(unit, $"backup-restore {slot}", (append, ct) => Dockerweb(unit, ["restore", slot.ToString(System.Globalization.CultureInfo.InvariantCulture)], append, ct));

    private async Task<int> Dockerweb(UnitDef unit, string[] args, Action<string> append, CancellationToken ct)
    {
        var running = await runner.RunAsync("docker", ["inspect", "-f", "{{.State.Running}}", unit.ContainerName!], TimeSpan.FromSeconds(20), ct: ct);
        if (running.Output.Trim() != "true")
        {
            append($"[hostcontrol] container {unit.ContainerName} is not running - start the stage first");
            return 1;
        }
        append($"$ docker exec {unit.ContainerName} dockerweb {string.Join(' ', args)}");
        var r = await runner.RunAsync("docker", ["exec", unit.ContainerName!, "dockerweb", .. args], BackupTimeout, onLine: append, ct: ct);
        return r.ExitCode;
    }

    /// <summary>Removes a backup slot on the host side (database dump and webroot copy).</summary>
    public static string BackupDelete(UnitDef unit, int slot)
    {
        var removed = new List<string>();
        foreach (var file in Directory.Exists(unit.BackupDir) ? Directory.EnumerateFiles(unit.BackupDir, $"backup{slot}.sql*") : [])
        {
            File.Delete(file);
            removed.Add(Path.GetFileName(file));
        }
        var web = Path.Combine(unit.BackupDir, $"webroot.backup{slot}");
        if (Directory.Exists(web))
        {
            Directory.Delete(web, recursive: true);
            removed.Add(Path.GetFileName(web));
        }
        return removed.Count == 0 ? $"slot {slot} was empty" : "removed " + string.Join(", ", removed);
    }

    public async Task<string> LogsAsync(UnitDef unit, int tail, CancellationToken ct)
    {
        var n = Math.Clamp(tail, 10, 5000).ToString(System.Globalization.CultureInfo.InvariantCulture);
        ProcResult r = unit.Kind == UnitKinds.Dockerweb
            ? await runner.RunAsync("docker", ["logs", "--tail", n, "--timestamps", unit.ContainerName!], TimeSpan.FromSeconds(30), ct: ct)
            : await runner.RunAsync("docker", ["compose", "logs", "--tail", n, "--timestamps", "--no-color"], TimeSpan.FromSeconds(30), workDir: unit.Path, ct: ct);
        return SortLog(r.Output);
    }

    // "2026-12-01T10:00:00.123456789Z text", from docker compose behind "web-1  | ".
    [GeneratedRegex(@"^(?:\S+\s*\| )?(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)(?:\.(\d+))?Z ", RegexOptions.CultureInvariant)]
    private static partial Regex LogTime();

    /// <summary>
    /// The lines by docker's timestamps: stdout and stderr (and with docker compose the containers) are separate streams
    /// that arrive in any order. A line without a timestamp stays behind the one before it.
    /// </summary>
    internal static string SortLog(string output)
    {
        var last = "";
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line =>
        {
            if (LogTime().Match(line) is { Success: true } m) last = m.Groups[1].Value + m.Groups[2].Value.PadRight(9, '0');
            return (Time: last, Line: line);
        }).ToList();
        return string.Concat(lines.OrderBy(l => l.Time, StringComparer.Ordinal).Select(l => l.Line + "\n"));
    }
}
