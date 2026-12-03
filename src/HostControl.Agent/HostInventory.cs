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
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(30);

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
        var containers = await ContainersAsync(ct);
        var units = await SystemdAsync(defs.Select(d => d.SystemdUnit).ToList(), ct);
        return defs.Select(d => Summarize(d, containers, units)).ToList();
    }

    public async Task<UnitDetail?> DetailAsync(string kind, string name, CancellationToken ct)
    {
        var def = Find(kind, name);
        if (def is null) return null;
        var containers = await ContainersAsync(ct);
        var units = await SystemdAsync([def.SystemdUnit], ct);
        var summary = Summarize(def, containers, units);
        var env = def.Env.OrderBy(e => e.Key, StringComparer.Ordinal)
            .Select(e => EnvFile.IsSecret(e.Key) ? new EnvEntry(e.Key, "••••••", true) : new EnvEntry(e.Key, e.Value, false))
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

    private static UnitSummary Summarize(UnitDef def, IReadOnlyList<DockerContainer> all, IReadOnlyDictionary<string, (string Active, string Enabled)> units)
    {
        var mine = all.Where(c => def.Kind == UnitKinds.Dockerweb
                ? c.Name == def.ContainerName || PathEquals(c.WorkingDir, def.Path)
                : PathEquals(c.WorkingDir, def.Path))
            .Select(c => new ContainerInfo(c.Name, c.State, c.Health, c.Image, c.StartedAt))
            .OrderBy(c => c.Name, StringComparer.Ordinal)
            .ToList();

        var running = mine.Count(c => c.State == "running");
        var stateText = mine.Count == 0 ? "missing" : running == mine.Count ? "running" : running == 0 ? "stopped" : "partial";
        string? health = null;
        if (mine.Any(c => c.Health == "unhealthy")) health = "unhealthy";
        else if (mine.Any(c => c.Health == "starting")) health = "starting";
        else if (mine.Any(c => c.Health == "healthy")) health = "healthy";

        var (active, enabled) = units.GetValueOrDefault(def.SystemdUnit, ("unknown", ""));
        var lastBackup = Backups(def).Select(b => b.CreatedAt).Max();
        return new UnitSummary(def.Kind, def.Name, def.Hostname, def.Profile, def.SystemdUnit,
            string.IsNullOrEmpty(enabled) ? "not-found" : enabled, active, stateText, health, mine, lastBackup, null);
    }

    private static bool PathEquals(string? a, string b) =>
        a is not null && string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.Ordinal);

    private static string? Profile(IReadOnlyDictionary<string, string> env)
    {
        var raw = env.GetValueOrDefault("DOCKERWEB_PROFILE");
        if (string.IsNullOrWhiteSpace(raw)) raw = env.GetValueOrDefault("STAGE");
        return raw?.Trim().ToLowerInvariant() switch
        {
            "prd" or "prod" or "production" or "live" => "prd",
            _ => "dev",
        };
    }

    public sealed record DockerContainer(string Name, string State, string? Health, string Image, DateTimeOffset? StartedAt, string? WorkingDir);

    public async Task<IReadOnlyList<DockerContainer>> ContainersAsync(CancellationToken ct)
    {
        var ids = await runner.RunAsync("docker", ["ps", "-aq", "--no-trunc"], QueryTimeout, ct: ct);
        if (!ids.Ok) throw new InvalidOperationException("docker ps failed: " + ids.Output.Trim());
        var idList = ids.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (idList.Length == 0) return [];
        var inspect = await runner.RunAsync("docker", ["inspect", .. idList], QueryTimeout, ct: ct);
        // A container removed between ps and inspect makes inspect exit 1 but still print the others.
        var json = inspect.Output;
        var start = json.IndexOf('[');
        if (start < 0) throw new InvalidOperationException("docker inspect failed: " + json.Trim());
        return ParseInspect(json[start..(json.LastIndexOf(']') + 1)]);
    }

    public static IReadOnlyList<DockerContainer> ParseInspect(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<DockerContainer>();
        foreach (var c in doc.RootElement.EnumerateArray())
        {
            var name = c.GetProperty("Name").GetString()?.TrimStart('/') ?? "";
            var st = c.GetProperty("State");
            string? health = st.TryGetProperty("Health", out var h) && h.ValueKind == JsonValueKind.Object ? h.GetProperty("Status").GetString() : null;
            DateTimeOffset? started = st.TryGetProperty("StartedAt", out var s) && DateTimeOffset.TryParse(s.GetString(), out var sa) && sa.Year > 2000 ? sa : null;
            var cfg = c.GetProperty("Config");
            string? wd = null;
            if (cfg.TryGetProperty("Labels", out var labels) && labels.ValueKind == JsonValueKind.Object
                && labels.TryGetProperty("com.docker.compose.project.working_dir", out var w))
                wd = w.GetString();
            list.Add(new DockerContainer(name, st.GetProperty("Status").GetString() ?? "unknown", health,
                cfg.GetProperty("Image").GetString() ?? "", started, wd));
        }
        return list;
    }

    public async Task<IReadOnlyDictionary<string, (string Active, string Enabled)>> SystemdAsync(IReadOnlyList<string> unitNames, CancellationToken ct)
    {
        var result = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        if (unitNames.Count == 0) return result;
        var r = await runner.RunAsync("systemctl", ["show", "--property=Id,ActiveState,UnitFileState", "--", .. unitNames.Select(u => u + ".service")], QueryTimeout, ct: ct);
        return ParseSystemdShow(r.Output);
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

    public static bool IsSecret(string key) => SecretMarkers.Any(m => key.Contains(m, StringComparison.OrdinalIgnoreCase));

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
            var value = line[(eq + 1)..].Trim();
            if (value.Length >= 2 && (value[0] == '"' && value[^1] == '"' || value[0] == '\'' && value[^1] == '\'')) value = value[1..^1];
            env[key] = value;
        }
        return env;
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
            if (!def.IsProduction) list.Add("backup-delete");
        }
        return list;
    }

    /// <summary>Actions that need the unit name typed as confirmation.</summary>
    public static bool NeedsConfirmation(UnitDef def, string action) =>
        action == "backup-restore" || def.IsProduction && action is "stop" or "restart";
}
