using System.Collections.Concurrent;
using System.Text;
using HostControl.Protocol;

namespace HostControl.Agent;

/// <summary>
/// Long actions (start/stop, backup, restore) run as jobs: the request returns at once with a job id,
/// the hub polls the job. One running job per unit at a time.
/// </summary>
public sealed class JobManager(ILogger<JobManager> log)
{
    private const int MaxOutputChars = 512 * 1024;
    private static readonly TimeSpan Keep = TimeSpan.FromHours(24);
    private readonly ConcurrentDictionary<string, Job> _jobs = new();
    private bool _closed;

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
                if (Output.Length > MaxOutputChars) Output.Remove(0, Output.Length - MaxOutputChars);
            }
        }
    }

    public JobInfo? Get(string id) => _jobs.TryGetValue(id, out var job) ? job.ToInfo() : null;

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

    /// <summary>Starts a job, or returns null when another job for the same unit is still running.</summary>
    public JobInfo? Start(UnitDef unit, string action, Func<Action<string>, CancellationToken, Task<int>> work)
    {
        Purge();
        lock (_jobs)
        {
            if (_closed || IsBusy(unit)) return null;
            var job = new Job { Id = Guid.NewGuid().ToString("n"), Kind = unit.Kind, Name = unit.Name, Action = action };
            _jobs[job.Id] = job;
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
                job.State = code == 0 ? JobStates.Succeeded : JobStates.Failed;
                log.LogInformation("job {Id}: {Action} {Unit} finished with {Code}", job.Id, action, unit.Key, code);
            });
            return job.ToInfo();
        }
    }

    private void Purge()
    {
        var limit = DateTimeOffset.UtcNow - Keep;
        foreach (var (id, job) in _jobs)
            if (job.FinishedAt < limit) _jobs.TryRemove(id, out _);
    }
}

/// <summary>Executes the unit actions with fixed command lines.</summary>
public sealed class UnitOperations(IProcessRunner runner, JobManager jobs)
{
    private static readonly TimeSpan ServiceTimeout = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan BackupTimeout = TimeSpan.FromMinutes(60);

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
                    return await Compose(unit, ["down"], append, ct);
                case "restart" when idle:
                    append($"[hostcontrol] {unit.SystemdUnit} is not active - removing containers that run without it first");
                    var down = await Compose(unit, ["down"], append, ct);
                    if (down != 0) return down;
                    break;
            }

            append($"$ systemctl {verb} {unit.SystemdUnit}");
            var r = await runner.RunAsync("systemctl", [verb, service], ServiceTimeout, onLine: append, ct: ct);
            return r.ExitCode;
        });

    private async Task<int> Compose(UnitDef unit, string[] args, Action<string> append, CancellationToken ct)
    {
        append($"$ docker compose {string.Join(' ', args)}  (in {unit.Path})");
        var r = await runner.RunAsync("docker", ["compose", .. args], ServiceTimeout, workDir: unit.Path, onLine: append, ct: ct);
        return r.ExitCode;
    }

    public JobInfo? BackupSave(UnitDef unit, int slot) =>
        jobs.Start(unit, $"backup-save {slot}", (append, ct) => Dockerweb(unit, ["save", slot.ToString(System.Globalization.CultureInfo.InvariantCulture)], append, ct));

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
        return r.Output;
    }
}
