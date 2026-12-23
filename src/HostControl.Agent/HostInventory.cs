using System.Text.Json;
using System.Text.RegularExpressions;
using HostControl.Protocol;

namespace HostControl.Agent;

/// <summary>A unit found on disk: a dockerweb stage or a compose project.</summary>
public sealed record UnitDef(
    string Kind,
    string Name,
    string Path,
    string SystemdUnit,
    string? ContainerName,
    IReadOnlyDictionary<string, string> Env,
    string? Profile,
    string? Hostname)
{
    public bool IsProduction => Profile == "prd";
    public string Key => $"{Kind}/{Name}";
    public string BackupDir => System.IO.Path.Combine(Path, "backups");

    /// <summary>
    /// Directories of other stages with the same STAGENAME (a stage directory was copied): they all claim one container,
    /// which belongs to the stage it was started from (see <see cref="HostInventory.Owns"/>).
    /// </summary>
    public IReadOnlyList<string> Twins { get; init; } = [];
}

public static partial class UnitNames
{
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$")]
    private static partial Regex NamePattern();

    public static bool IsValid(string name) => NamePattern().IsMatch(name) && !name.Contains("..", StringComparison.Ordinal);
}

/// <summary>Reads the units on this host and their live state from systemd and docker.</summary>
public sealed class HostInventory(AgentState state, IProcessRunner runner)
{
    private static readonly string[] ComposeFiles = ["docker-compose.yml", "docker-compose.yaml", "compose.yml", "compose.yaml"];
    // Per command. An answer to the hub has a budget for all of them together (AgentState.QueryBudget).
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(30);
    // systemd answers at once or not at all; then the containers are still worth showing.
    private static readonly TimeSpan SystemdTimeout = TimeSpan.FromSeconds(10);

    private AgentConfig Config => state.Config;

    public IReadOnlyList<UnitDef> Discover()
    {
        var list = new List<UnitDef>();
        if (Directory.Exists(Config.StagesRoot))
        {
            foreach (var dir in Directory.EnumerateDirectories(Config.StagesRoot).Order(StringComparer.Ordinal))
            {
                var name = System.IO.Path.GetFileName(dir);
                if (!UnitNames.IsValid(name) || !File.Exists(System.IO.Path.Combine(dir, "docker-compose.yml"))) continue;
                var env = EnvFile.Read(System.IO.Path.Combine(dir, ".env"));
                var stageName = env.GetValueOrDefault("STAGENAME");
                list.Add(new UnitDef(UnitKinds.Dockerweb, name, dir, $"dockerweb@{name}",
                    "web_" + (string.IsNullOrWhiteSpace(stageName) ? name : stageName),
                    env, Profile(env), env.GetValueOrDefault("STAGE_HOSTNAME")));
            }
            var byContainer = list.ToLookup(d => d.ContainerName, d => d.Path, StringComparer.Ordinal);
            list = list.Select(d => byContainer[d.ContainerName].Count() == 1 ? d : d with { Twins = byContainer[d.ContainerName].Where(p => p != d.Path).ToList() }).ToList();
        }
        if (Directory.Exists(Config.ComposeRoot))
        {
            foreach (var dir in Directory.EnumerateDirectories(Config.ComposeRoot).Order(StringComparer.Ordinal))
            {
                var name = System.IO.Path.GetFileName(dir);
                if (!UnitNames.IsValid(name) || !ComposeFiles.Any(f => File.Exists(System.IO.Path.Combine(dir, f)))) continue;
                var env = EnvFile.Read(System.IO.Path.Combine(dir, ".env"));
                list.Add(new UnitDef(UnitKinds.Compose, name, dir, $"docker-compose@{name}", null, env, null, null));
            }
        }
        return list;
    }

    public UnitDef? Find(string kind, string name) =>
        UnitKinds.IsValid(kind) && UnitNames.IsValid(name) ? Discover().FirstOrDefault(u => u.Kind == kind && u.Name == name) : null;

    public async Task<List<UnitSummary>> ListAsync(CancellationToken ct)
    {
        var defs = Discover();
        if (defs.Count == 0) return [];
        var containers = await ContainersAsync(ct);
        var (units, error) = await SystemdAsync(defs.Select(d => d.SystemdUnit).ToList(), ct);
        return defs.Select(d => Summarize(d, containers, units, error)).ToList();
    }

    public async Task<UnitDetail?> DetailAsync(string kind, string name, CancellationToken ct)
    {
        var def = Find(kind, name);
        if (def is null) return null;
        var containers = await ContainersAsync(ct);
        var (units, error) = await SystemdAsync([def.SystemdUnit], ct);
        var summary = Summarize(def, containers, units, error);
        var env = def.Env.OrderBy(e => e.Key, StringComparer.Ordinal)
            .Select(e => EnvFile.IsSecret(e.Key, e.Value) ? new EnvEntry(e.Key, "••••••", true) : new EnvEntry(e.Key, e.Value, false))
            .ToList();
        return new UnitDetail(summary, def.Path, Backups(def), env, Policy.AllowedActions(def));
    }

    public static IReadOnlyList<BackupInfo> Backups(UnitDef def)
    {
        if (def.Kind != UnitKinds.Dockerweb || !Directory.Exists(def.BackupDir)) return [];
        var list = new List<BackupInfo>();
        for (var slot = 0; slot <= 9; slot++)
        {
            var sql = new FileInfo(System.IO.Path.Combine(def.BackupDir, $"backup{slot}.sql"));
            var web = new DirectoryInfo(System.IO.Path.Combine(def.BackupDir, $"webroot.backup{slot}"));
            if (!sql.Exists && !web.Exists) continue;
            var at = sql.Exists ? sql.LastWriteTimeUtc : web.LastWriteTimeUtc;
            list.Add(new BackupInfo(slot, new DateTimeOffset(at, TimeSpan.Zero), sql.Exists ? sql.Length : 0, sql.Exists, web.Exists));
        }
        return list;
    }

    private static UnitSummary Summarize(UnitDef def, IReadOnlyList<DockerContainer> all, IReadOnlyDictionary<string, (string Active, string Enabled)> units,
        string? systemdError)
    {
        var mine = all.Where(c => Owns(def, c)).OrderBy(c => c.Name, StringComparer.Ordinal).ToList();

        // One-shot containers that finished fine (init, migrations) are shown but do not make a unit "partial".
        var services = mine.Where(c => !c.Completed).ToList();
        var running = services.Count(c => c.State == "running");
        var stateText = mine.Count == 0 ? "missing" : services.Count == 0 ? "stopped"
            : running == services.Count ? "running" : running == 0 ? "stopped" : "partial";
        string? health = null;
        if (mine.Any(c => c.Health == "unhealthy")) health = "unhealthy";
        else if (mine.Any(c => c.Health == "starting")) health = "starting";
        else if (mine.Any(c => c.Health == "healthy")) health = "healthy";

        var (active, enabled) = units.GetValueOrDefault(def.SystemdUnit, ("unknown", "unknown"));
        var lastBackup = Backups(def).Select(b => b.CreatedAt).Max();
        var containers = mine.Select(c => new ContainerInfo(c.Name, c.Completed ? "completed" : c.State, c.Health, c.Image, c.StartedAt,
            string.IsNullOrEmpty(c.ImageVersion) ? null : c.ImageVersion)).ToList();
        return new UnitSummary(def.Kind, def.Name, def.Hostname, def.Profile, def.SystemdUnit,
            string.IsNullOrEmpty(enabled) ? "not-found" : enabled, active, stateText, health, containers, lastBackup, TwinNote(def, all) ?? systemdError);
    }

    /// <summary>
    /// Whether the container belongs to the unit: it was started from the unit's directory, or it is the stage's container
    /// by its name - unless it was started from the directory of another stage with the same STAGENAME.
    /// </summary>
    public static bool Owns(UnitDef def, DockerContainer c) =>
        PathEquals(c.WorkingDir, def.Path)
        || def.Kind == UnitKinds.Dockerweb && c.Name == def.ContainerName && !def.Twins.Any(t => PathEquals(c.WorkingDir, t));

    /// <summary>Why nothing may be done with this stage: its container is that of another stage with the same STAGENAME. Null: all fine.</summary>
    public static string? TakenByTwin(UnitDef def, IReadOnlyList<DockerContainer> all) =>
        def.Twins.FirstOrDefault(t => all.Any(c => c.Name == def.ContainerName && PathEquals(c.WorkingDir, t))) is { } owner
            ? $"container {def.ContainerName} belongs to the stage in {owner}: both have the same STAGENAME in their .env - give one of them its own"
            : null;

    private static string? TwinNote(UnitDef def, IReadOnlyList<DockerContainer> all) =>
        def.Twins.Count == 0 ? null : TakenByTwin(def, all) ?? $"same STAGENAME in the .env as {string.Join(", ", def.Twins)}: only one of these stages can run";

    private static bool PathEquals(string? a, string b) =>
        a is not null && string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.Ordinal);

    /// <summary>
    /// "dev" only when the stage says so itself. dockerweb treats a stage without DOCKERWEB_PROFILE as prd and
    /// one without STAGE=DEV as not wipeable, so anything unclear gets the production rules here as well.
    /// </summary>
    public static string Profile(IReadOnlyDictionary<string, string> env)
    {
        var profile = Normalize(env.GetValueOrDefault("DOCKERWEB_PROFILE"));
        var stage = Normalize(env.GetValueOrDefault("STAGE"));
        if (IsProductionWord(profile) || IsProductionWord(stage)) return "prd";
        var decisive = profile.Length > 0 ? profile : stage;
        return decisive is "dev" or "development" ? "dev" : "prd";

        static string Normalize(string? value) => value?.Trim().ToLowerInvariant() ?? "";
        static bool IsProductionWord(string value) => value is "prd" or "prod" or "production" or "live";
    }

    public sealed record DockerContainer(string Name, string State, string? Health, string Image, DateTimeOffset? StartedAt, string? WorkingDir,
        int? ExitCode = null, string? RestartPolicy = null, string? ImageId = null, string? ImageVersion = null)
    {
        /// <summary>
        /// A one-shot container that did its job: exited with code 0 and is not meant to be restarted (compose
        /// init or migration services such as "data-init"). It is neither down nor running and counts for nothing.
        /// </summary>
        public bool Completed => State == "exited" && ExitCode == 0 && RestartPolicy is null or "" or "no" or "on-failure";
    }

    /// <summary>
    /// One small JSON object per container and line. The full inspect document is about 14 KB per container
    /// (health check log, mounts, network), which no longer fits the output limit on a host with many containers.
    /// </summary>
    internal const string InspectFormat =
        "{\"Name\":{{json .Name}},\"State\":{{json .State.Status}}," +
        "\"Health\":{{if .State.Health}}{{json .State.Health.Status}}{{else}}null{{end}}," +
        "\"Image\":{{json .Config.Image}},\"StartedAt\":{{json .State.StartedAt}}," +
        "\"WorkingDir\":{{json (index .Config.Labels \"com.docker.compose.project.working_dir\")}}," +
        "\"OneOff\":{{json (index .Config.Labels \"com.docker.compose.oneoff\")}}," +
        "\"ExitCode\":{{json .State.ExitCode}},\"Restart\":{{json .HostConfig.RestartPolicy.Name}}," +
        // The container's labels include those of its image.
        "\"ImageId\":{{json .Image}},\"ImageVersion\":{{json (index .Config.Labels \"org.opencontainers.image.version\")}}}";

    /// <summary>All containers of the host except those of "docker compose run"; throws when docker does not (completely) answer.</summary>
    public async Task<IReadOnlyList<DockerContainer>> ContainersAsync(CancellationToken ct)
    {
        var ids = await runner.RunAsync("docker", ["ps", "-aq", "--no-trunc"], QueryTimeout, ct: ct);
        // No docker on this host at all: the units exist, they just have no containers.
        if (ids.ExitCode == ProcessRunner.CannotStart) return [];
        if (!ids.Ok) throw new InvalidOperationException("docker ps failed: " + ids.Output.Trim());
        // stderr is merged in: keep only container ids, not warnings such as an unreadable ~/.docker/config.json.
        var idList = ids.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(id => id.Length is >= 12 and <= 64 && id.All(char.IsAsciiHexDigitLower)).ToArray();
        if (idList.Length == 0) return [];
        var inspect = await runner.RunAsync("docker", ["inspect", "--format", InspectFormat, .. idList], QueryTimeout, ct: ct);
        // A container removed between ps and inspect makes inspect exit 1 but still print the others. With any other error
        // containers may be missing in the answer that do run: they would count as down.
        if (!inspect.Ok && (inspect.TimedOut || !OnlyGoneContainers(inspect.Output, idList.Length)))
            throw new InvalidOperationException("docker inspect failed: " +
                string.Join(" | ", Lines(inspect.Output).Where(l => l[0] != '{').DefaultIfEmpty("incomplete answer").TakeLast(3)));
        return ParseContainers(inspect.Output);
    }

    private static string[] Lines(string output) => output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool OnlyGoneContainers(string output, int asked)
    {
        var lines = Lines(output).Where(l => !l.StartsWith("WARNING", StringComparison.OrdinalIgnoreCase)).ToList();
        var gone = lines.Count(l => l.Contains("no such object", StringComparison.OrdinalIgnoreCase) || l.Contains("no such container", StringComparison.OrdinalIgnoreCase));
        var printed = lines.Count(l => l[0] == '{');
        return gone + printed == lines.Count && gone + printed >= asked;
    }

    /// <summary>
    /// Parses the lines written with <see cref="InspectFormat"/>; other lines (stderr) are skipped, and so are the containers
    /// of "docker compose run": they are no part of the unit, and one that ended with an error does not make it down.
    /// </summary>
    public static IReadOnlyList<DockerContainer> ParseContainers(string output)
    {
        var list = new List<DockerContainer>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line[0] != '{') continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var c = doc.RootElement;
                var name = Text(c, "Name")?.TrimStart('/');
                if (string.IsNullOrEmpty(name) || string.Equals(Text(c, "OneOff"), "true", StringComparison.OrdinalIgnoreCase)) continue;
                DateTimeOffset? started = DateTimeOffset.TryParse(Text(c, "StartedAt"), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var sa) && sa.Year > 2000 ? sa : null;
                var workingDir = Text(c, "WorkingDir");
                int? exitCode = c.TryGetProperty("ExitCode", out var ec) && ec.ValueKind == JsonValueKind.Number ? ec.GetInt32() : null;
                list.Add(new DockerContainer(name, Text(c, "State") ?? "unknown", Text(c, "Health"), Text(c, "Image") ?? "",
                    started, string.IsNullOrEmpty(workingDir) ? null : workingDir, exitCode, Text(c, "Restart"), Text(c, "ImageId"), Text(c, "ImageVersion")));
            }
            catch (JsonException)
            {
                // not one of our lines
            }
        }
        return list;

        static string? Text(JsonElement e, string property) =>
            e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    /// <summary>
    /// The state of the units in systemd. With an <c>Error</c> systemctl failed or did not answer. The state of a unit that is
    /// missing here is unknown, which must not be taken for "not active".
    /// </summary>
    public async Task<(IReadOnlyDictionary<string, (string Active, string Enabled)> Units, string? Error)> SystemdAsync(IReadOnlyList<string> unitNames, CancellationToken ct)
    {
        if (unitNames.Count == 0) return (new Dictionary<string, (string, string)>(), null);
        var r = await runner.RunAsync("systemctl", ["show", "--property=Id,ActiveState,UnitFileState", "--", .. unitNames.Select(u => u + ".service")], SystemdTimeout, ct: ct);
        if (!r.Ok) return (new Dictionary<string, (string, string)>(), "systemctl show failed: " + Lines(r.Output).LastOrDefault($"exit {r.ExitCode}"));
        return (ParseSystemdShow(r.Output), null);
    }

    /// <summary>The state of one unit in systemd right now (active, inactive, failed, activating, ...); null when systemd does not say.</summary>
    public async Task<string?> ActiveStateAsync(UnitDef def, CancellationToken ct)
    {
        // Exits with 3 for everything that is not active: only the word counts.
        var r = await runner.RunAsync("systemctl", ["is-active", def.SystemdUnit + ".service"], SystemdTimeout, ct: ct);
        var state = r.Output.Trim();
        return !r.TimedOut && state is "active" or "reloading" or "refreshing" or "inactive" or "failed" or "activating" or "deactivating" or "maintenance" ? state : null;
    }

    public static Dictionary<string, (string Active, string Enabled)> ParseSystemdShow(string output)
    {
        var result = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        foreach (var block in output.Replace("\r", "").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            string? id = null, active = null, enabled = null;
            foreach (var line in block.Split('\n'))
            {
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var (k, v) = (line[..eq], line[(eq + 1)..]);
                if (k == "Id") id = v.EndsWith(".service", StringComparison.Ordinal) ? v[..^8] : v;
                else if (k == "ActiveState") active = v;
                else if (k == "UnitFileState") enabled = v;
            }
            if (id is not null) result[id] = (active ?? "unknown", enabled ?? "");
        }
        return result;
    }
}

public static class EnvFile
{
    private static readonly string[] SecretMarkers = ["PASS", "PWD", "SECRET", "TOKEN", "KEY", "SALT", "CREDENTIAL", "AUTH", "PRIVATE"];

    // Parts of a key that mean a secret only as a whole word (SMTP_PW, DATABASE_DSN), not inside other words.
    private static readonly string[] SecretWords = ["PW", "DSN"];

    // scheme://user:password@host
    private static readonly System.Text.RegularExpressions.Regex UrlWithPassword =
        new(@"[a-z][a-z0-9+.\-]*://[^/@\s:]*:[^@\s]+@", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static bool IsSecret(string key, string? value = null) =>
        SecretMarkers.Any(m => key.Contains(m, StringComparison.OrdinalIgnoreCase))
        || key.Split('_', '-', '.').Any(part => SecretWords.Contains(part, StringComparer.OrdinalIgnoreCase))
        || (value is not null && UrlWithPassword.IsMatch(value));

    public static IReadOnlyDictionary<string, string> Read(string path)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(path)) return env;
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            if (line.StartsWith("export ", StringComparison.Ordinal)) line = line[7..].TrimStart();
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            env[key] = Value(line[(eq + 1)..]);
        }
        return env;
    }

    /// <summary>
    /// The value without quotes and without a comment behind it, as docker compose reads it: "#" starts a comment
    /// after the closing quote, or after white space when the value is not quoted.
    /// </summary>
    private static string Value(string text)
    {
        var value = text.Trim();
        if (value.Length > 0 && value[0] is '"' or '\'')
        {
            for (var i = 1; i < value.Length; i++)
            {
                if (value[0] == '"' && value[i] == '\\') i++; // an escaped character does not close the value
                else if (value[i] == value[0]) return value[1..i];
            }
            return value;
        }
        for (var i = 1; i < text.Length; i++)
            if (text[i] == '#' && char.IsWhiteSpace(text[i - 1])) return text[..i].Trim();
        return value;
    }
}

/// <summary>Rules the agent enforces itself, whatever the hub asks for.</summary>
public static class Policy
{
    public static IReadOnlyList<string> AllowedActions(UnitDef def)
    {
        var list = new List<string> { "start", "stop", "restart", "logs" };
        if (def.Kind == UnitKinds.Dockerweb)
        {
            list.Add("backup-save");
            list.Add("backup-restore");
            list.Add("image-update");
            if (!def.IsProduction) list.Add("backup-delete");
        }
        else
        {
            list.Add("compose-update");
        }
        return list;
    }

    /// <summary>Actions that need the unit name typed as confirmation.</summary>
    public static bool NeedsConfirmation(UnitDef def, string action) =>
        action == "backup-restore" || def.IsProduction && action is "stop" or "restart" or "image-update" or "compose-update";
}
