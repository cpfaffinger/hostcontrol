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
        return $"vor {(int)d.TotalDays} d";
    }

    public static string Bytes(long b) => b switch
    {
        >= 1L << 30 => $"{b / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{b / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{b / (double)(1L << 10):0} KB",
        _ => $"{b} B",
    };

    public static string StateLabel(string state) => state switch
    {
        "running" => "läuft",
        "partial" => "teilweise",
        "stopped" => "gestoppt",
        "missing" => "kein Container",
        _ => state,
    };

    public static string StateClass(string state, string? health) => (state, health) switch
    {
        ("running", "unhealthy") => "bad",
        ("running", "starting") => "warn",
        ("running", _) => "ok",
        ("partial", _) => "warn",
        ("stopped", _) => "off",
        _ => "off",
    };
}
