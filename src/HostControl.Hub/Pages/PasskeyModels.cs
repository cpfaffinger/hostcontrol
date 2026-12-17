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
        "stopped" => "gestoppt",
        "missing" => "kein Container",
        _ => u.State,
    };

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
        _ when u.UnitActive == "active" => "bad", // unit says active, containers are not running
        _ => "",
    };

    public static bool IsProblem(UnitSummary u) => Tone(u) is "bad" or "warn";

    /// <summary>
    /// Containers run although the unit's systemd service is inactive or failed - started by hand with
    /// <c>docker compose up</c>. The monitor leaves such a unit alone (it counts as stopped on purpose), and after a
    /// reboot it does not come back through systemd.
    /// </summary>
    public static bool IsUnmanaged(UnitSummary u) => u.State is "running" or "partial" && u.UnitActive is "inactive" or "failed";

    /// <summary>Stages without containers whose unit is not active: shown collapsed.</summary>
    public static bool IsDormant(UnitSummary u) => u.State == "missing" && u.UnitActive != "active";

    /// <summary>Badge tone for an agent's build state.</summary>
    public static string Tone(HostControl.Hub.Services.AgentBuildState state) => state switch
    {
        HostControl.Hub.Services.AgentBuildState.Current => "ok",
        HostControl.Hub.Services.AgentBuildState.Outdated or HostControl.Hub.Services.AgentBuildState.Updating
            or HostControl.Hub.Services.AgentBuildState.Unsupported => "warn",
        HostControl.Hub.Services.AgentBuildState.Failed or HostControl.Hub.Services.AgentBuildState.Unreachable => "bad",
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
        "skipped" => ("neutral", "übersprungen"),
        "running" => ("neutral", "läuft"),
        "pending" => ("warn", "neues Image bereit"),
        "held" => ("warn", "zurückgehalten"),
        "partial" => ("warn", "teilweise"),
        _ => ("bad", "fehlgeschlagen"),
    };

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
