using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;

namespace HostControl.Hub.Pages;

/// <summary>Body of the passkey POST handlers: the credential as returned by <c>JSON.stringify(credential)</c>.</summary>
public sealed record PasskeyPost(string Credential, string? Name);

public static class Display
{
    public static string Time(DateTimeOffset? t) => t is null ? "–" : t.Value.ToLocalTime().ToString("dd.MM.yyyy HH:mm");

    public static string Ago(DateTimeOffset? t)
    {
        if (t is null) return "–";
        var d = DateTimeOffset.UtcNow - t.Value;
        if (d.TotalMinutes < 1) return "gerade eben";
        if (d.TotalHours < 1) return $"vor {(int)d.TotalMinutes} min";
        if (d.TotalDays < 1) return $"vor {(int)d.TotalHours} h";
        return (int)d.TotalDays == 1 ? "vor 1 Tag" : $"vor {(int)d.TotalDays} Tagen";
    }

    public static string Bytes(long b) => b switch
    {
        >= 1L << 30 => $"{b / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{b / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{b / (double)(1L << 10):0} KB",
        _ => $"{b} B",
    };

    public static string StateLabel(UnitSummary u) => u.State switch
    {
        "running" => u.Health is null ? "läuft" : u.Health == "healthy" ? "läuft · healthy" : "läuft · " + u.Health,
        "partial" => "teilweise",
        "stopped" => "gestoppt" + ServiceFailed(u),
        "missing" => "kein Container" + ServiceFailed(u),
        _ => u.State,
    };

    private static string ServiceFailed(UnitSummary u) => u.UnitActive == "failed" ? " · Dienst fehlgeschlagen" : "";

    public static string ShortState(UnitSummary u) => u.State switch
    {
        "running" => u.Health ?? "läuft",
        "partial" => "teilweise",
        "stopped" => "gestoppt",
        "missing" => "aus",
        _ => u.State,
    };

    /// <summary>Badge tone: ok, warn, bad or empty (neutral).</summary>
    public static string Tone(UnitSummary u) => (u.State, u.Health) switch
    {
        (_, "unhealthy") => "bad",
        ("running", "starting") => "warn",
        _ when IsUnmanaged(u) => "warn", // containers run, but systemd does not know: not watched, not started at boot
        ("running", _) => "ok",
        ("partial", _) => "warn",
        _ when u.UnitActive is "active" or "failed" => "bad", // unit says active, or did not start: containers should run and do not
        _ => "",
    };

    public static bool IsProblem(UnitSummary u) => Tone(u) is "bad" or "warn";

    /// <summary>Needs a look: by its containers and service, or because the monitor finds it down (e.g. its URL does not answer).</summary>
    public static bool IsProblem(UnitSummary u, string? monitorStatus) => IsProblem(u) || IsMonitorProblem(monitorStatus);

    /// <summary>
    /// Containers run although the unit's systemd service is inactive or failed - started by hand with
    /// <c>docker compose up</c>. The monitor leaves a unit with an inactive service alone (it counts as stopped on
    /// purpose), and after a reboot neither comes back through systemd.
    /// </summary>
    public static bool IsUnmanaged(UnitSummary u) => u.State is "running" or "partial" && u.UnitActive is "inactive" or "failed";

    /// <summary>Units without containers that are switched off: shown collapsed. One whose service failed is a problem instead.</summary>
    public static bool IsDormant(UnitSummary u) => u.State == "missing" && u.UnitActive is not ("active" or "failed");

    /// <summary>Badge tone for an agent's build state.</summary>
    public static string Tone(AgentBuildState state) => state switch
    {
        AgentBuildState.Current => "ok",
        AgentBuildState.Outdated or AgentBuildState.Updating
            or AgentBuildState.Unsupported => "warn",
        AgentBuildState.Failed or AgentBuildState.Unreachable => "bad",
        _ => "neutral",
    };

    /// <summary>Badge tone and German text of a monitor status of a unit.</summary>
    public static (string Tone, string Text) Monitor(string? status) => status switch
    {
        "ok" => ("ok", "gesund"),
        "failing" => ("bad", "gestört"),
        "restarted" => ("warn", "neu gestartet, noch gestört"),
        "suspended" => ("bad", "Neustarts ausgesetzt"),
        "stopped" => ("neutral", "gestoppt – nicht geprüft"),
        "busy" => ("neutral", "Auftrag läuft"),
        "off" => ("neutral", "nicht überwacht"),
        "pending" or null => ("neutral", "noch nicht geprüft"),
        _ => ("neutral", status),
    };

    public static bool IsMonitorProblem(string? status) => status is "failing" or "restarted" or "suspended";

    public static (string Tone, string Text) MonitorEvent(string type) => type switch
    {
        "down" => ("bad", "gestört"),
        "restarted" => ("warn", "neu gestartet"),
        "restart-failed" => ("bad", "Neustart fehlgeschlagen"),
        "recovered" => ("ok", "läuft wieder"),
        "suspended" => ("bad", "Neustarts ausgesetzt"),
        "mail-failed" => ("warn", "Mail fehlgeschlagen"),
        _ => ("neutral", type),
    };

    /// <summary>Badge for the outcome of an image update.</summary>
    public static (string Tone, string Text) ImageResult(string result) => result switch
    {
        "updated" => ("ok", "aktualisiert"),
        "current" => ("neutral", "war aktuell"),
        "rolled-back" => ("warn", "zurückgerollt"),
        "rollback-failed" => ("bad", "Rollback fehlgeschlagen"),
        "skipped" => ("neutral", "übersprungen"),
        "running" => ("neutral", "läuft"),
        "pending" => ("warn", "neues Image bereit"),
        "held" => ("neutral", "zurückgehalten"),
        "partial" => ("warn", "teilweise"),
        "failed" or "" => ("bad", "fehlgeschlagen"),
        _ => ("neutral", result), // a word of a newer agent: show it rather than guess
    };

    /// <summary>Results somebody should look into. held and skipped are none: nothing was changed, on purpose.</summary>
    public static bool IsFailedResult(string? result) => result is "failed" or "partial" or "rolled-back" or "rollback-failed";

    /// <summary>Headline badge of a server's stage images: green only when every stage was compared and is current.</summary>
    public static (string Tone, string Text) ImagesBadge(ServerImages images)
    {
        var stages = images.Stages ?? [];
        var updates = stages.Count(s => s.State == "update");
        var unclear = stages.Count(s => s.State != "current") - updates;
        return updates > 0 ? ("warn", updates == 1 ? "1 Update" : $"{updates} Updates")
            : unclear > 0 ? ("neutral", $"{unclear} unklar")
            : images.Error is not null ? ("neutral", "alter Stand")
            : ("ok", "aktuell");
    }

    /// <summary>
    /// Headline badge of a server's compose projects from their last finished run: green only when every running
    /// project was checked. Stopped projects are never pulled and do not count.
    /// </summary>
    public static (string Tone, string Text) ComposeBadge(ServerCompose compose, IReadOnlyDictionary<string, ImageUpdate> last)
    {
        var projects = compose.Projects ?? [];
        var failed = projects.Count(p => IsFailedResult(last.GetValueOrDefault(p.Name)?.Result));
        if (failed > 0) return ("bad", $"{failed} mit Fehler");
        var active = projects.Where(p => p.State is "running" or "partial").ToList();
        if (active.Count == 0) return ("neutral", "gestoppt");
        var ready = active.Count(p => ComposeReady(p, last.GetValueOrDefault(p.Name)));
        if (ready > 0) return ("warn", $"{ready} bereit");
        var held = active.Count(p => last.GetValueOrDefault(p.Name)?.Result == "held");
        if (held > 0) return ("neutral", $"{held} zurückgehalten");
        var open = active.Count(p => last.GetValueOrDefault(p.Name)?.Result is not ("updated" or "current"));
        return open > 0 ? ("neutral", $"{open} nicht geprüft")
            : compose.Error is not null ? ("neutral", "alter Stand")
            : ("ok", "aktuell");
    }

    /// <summary>
    /// A newer image waits for the project: its containers run older ones than their references name, or the last run
    /// only checked and found some (the agent then puts the references back, so the containers alone do not tell).
    /// </summary>
    public static bool ComposeReady(ComposeProjectImages project, ImageUpdate? last) => project.Services.Any(s => s.Outdated) || last?.Result == "pending";

    /// <summary>Badge for a stage's image state (current, update, unknown, missing).</summary>
    public static (string Tone, string Text) ImageState(string state) => state switch
    {
        "current" => ("ok", "aktuell"),
        "update" => ("warn", "Update verfügbar"),
        "missing" => ("neutral", "kein Container"),
        _ => ("neutral", "unbekannt"),
    };

    /// <summary>sha256:abcdef… → abcdef123456.</summary>
    public static string ShortDigest(string? digest) =>
        digest is null ? "–" : (digest.StartsWith("sha256:", StringComparison.Ordinal) ? digest[7..] : digest) is var d && d.Length > 12 ? d[..12] : d;

    public static string Initials(string? name) => string.IsNullOrEmpty(name) ? "?" : name.Length >= 2 ? name[..2] : name;
}
