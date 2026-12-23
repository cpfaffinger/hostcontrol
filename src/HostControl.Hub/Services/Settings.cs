using System.Globalization;
using System.Text.RegularExpressions;
using HostControl.Hub.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MimeKit;

namespace HostControl.Hub.Services;

public enum SettingType { Bool, Int, Text, Choice, Secret, Addresses, Window, TimeZone }

/// <summary>One setting of the settings page: where it lives in <see cref="HubOptions"/> and how it is checked.</summary>
public sealed record SettingDef(string Key, string Section, string Label, string Help, SettingType Type,
    Func<HubOptions, string> Get, Action<HubOptions, string> Set, IReadOnlyList<(string Value, string Label)>? Choices = null,
    int Min = 0, int Max = int.MaxValue, string? Placeholder = null)
{
    public string FieldId => "s-" + Key.Replace(':', '-');

    /// <summary>The value as stored, or an error text.</summary>
    public (string? Value, string? Error) Normalize(string? input)
    {
        var v = (input ?? "").Trim();
        switch (Type)
        {
            case SettingType.Secret:
                // A space may belong to a password; a line break or tab at its end only gets there by pasting.
                var secret = (input ?? "").Trim('\r', '\n', '\t');
                return secret.Length > 1000 ? (null, "zu lang") : secret.Any(char.IsControl) ? (null, "enthält ein Steuerzeichen") : (secret, null);
            case SettingType.Bool:
                return (v is "true" or "on" or "1" ? "true" : "false", null);
            case SettingType.Int:
                if (!int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < Min || n > Max)
                    return (null, Max == int.MaxValue ? $"ganze Zahl ab {Min}" : $"ganze Zahl von {Min} bis {Max}");
                return (n.ToString(CultureInfo.InvariantCulture), null);
            case SettingType.Choice:
                return Choices!.Any(c => c.Value == v) ? (v, null) : (null, "ungültige Auswahl");
            case SettingType.Addresses:
                var list = MailOptions.SplitAddresses(v);
                var bad = list.FirstOrDefault(a => !MailboxAddress.TryParse(a, out var m) || !m.Address.Contains('@'));
                return bad is null ? (string.Join(", ", list), null) : (null, $"keine gültige Adresse: {bad}");
            case SettingType.Window:
                if (!Regex.IsMatch(v, @"^([01]\d|2[0-3]):[0-5]\d\s*[-–]\s*([01]\d|2[0-3]):[0-5]\d$")) return (null, "Zeitspanne wie 03:00-05:00");
                // Without length it would never be open.
                return v[..5] == v[^5..] ? (null, "Beginn und Ende müssen verschieden sein") : (Regex.Replace(v, @"\s*[-–]\s*", "-"), null);
            case SettingType.TimeZone:
                return TimeZoneInfo.TryFindSystemTimeZoneById(v, out _) ? (v, null) : (null, "unbekannte Zeitzone (IANA-Name wie Europe/Vienna)");
            default:
                if (v.Length > 1000) return (null, "zu lang");
                if (Key == "Mail:From" && v.Length > 0 && (!MailboxAddress.TryParse(v, out var from) || !from.Address.Contains('@')))
                    return (null, "keine gültige Adresse");
                return (v, null);
        }
    }
}

/// <summary>
/// The hub's settings live in the database (table settings) and are changed on the settings page; the environment
/// only holds what the hub needs before it can read them (public URL, database, port). At the first start with this
/// table the values the environment had (or the defaults) are taken over once. Secrets are stored encrypted.
/// </summary>
public sealed class SettingsStore(IServiceScopeFactory scopes, IOptions<HubOptions> options, IDataProtectionProvider protection,
    ILogger<SettingsStore> log)
{
    private readonly IDataProtector _protector = protection.CreateProtector("HostControl.Settings");
    private readonly SemaphoreSlim _gate = new(1, 1);

    public static readonly IReadOnlyList<(string Id, string Title, string Text)> Sections =
    [
        ("mail", "E-Mail-Versand", "SMTP-Relay für die Mails des Hubs (Warnungen). Ohne Relay verschickt der Hub keine Mails."),
        ("lag", "Warnung bei Rückstand", "Mail, wenn das automatische Image-Update einer Stage nach den Regeln fällig ist und nicht passiert – z. B. Produktion zurückgehalten, Update zurückgerollt, Agent nachts nicht erreichbar."),
        ("images", "Image-Updates (dockerweb)", "Nachts zieht der Hub neuere Builds des Tags jeder Stage und erstellt den Container neu, mit Rückfall auf das alte Image."),
        ("compose", "Compose-Updates", "Im selben Fenster: Images der laufenden Compose-Projekte ziehen und bauen, nur geänderte Container neu erstellen."),
        ("agents", "Agents", "Der Hub hält die Agents auf seinem Build und erzeugt die Installationsbefehle für neue Server."),
        ("monitor", "Überwachung", "Vorgaben für die Überwachung durch die Agents; deren Mails verschickt jeder Host über sein eigenes sendmail."),
        ("dns", "DNS (Cloudflare)", "Optional: beim Anlegen eines Servers den Agent-Namen als CNAME bei Cloudflare eintragen."),
    ];

    private static readonly (string, string)[] SecurityChoices =
        [("starttls", "STARTTLS (meist Port 587)"), ("ssl", "TLS ab Verbindungsbeginn (meist Port 465)"), ("none", "unverschlüsselt (nur im LAN)"), ("auto", "automatisch nach Port")];

    private static readonly (string, string)[] AuthChoices =
        [("auto", "automatisch (beste angebotene)"), ("plain", "PLAIN"), ("login", "LOGIN"), ("cram-md5", "CRAM-MD5"), ("none", "keine Anmeldung")];

    private static string B(bool v) => v ? "true" : "false";
    private static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
    private static int P(string v) => int.Parse(v, CultureInfo.InvariantCulture);

    public static readonly IReadOnlyList<SettingDef> All =
    [
        new("Mail:Host", "mail", "Relay-Host", "Name oder Adresse des SMTP-Servers; leer: keine Mails.", SettingType.Text,
            o => o.Mail.Host, (o, v) => o.Mail.Host = v, Placeholder: "smtp.example.com"),
        new("Mail:Port", "mail", "Port", "587 für STARTTLS, 465 für TLS, 25 im LAN.", SettingType.Int,
            o => I(o.Mail.Port), (o, v) => o.Mail.Port = P(v), Min: 1, Max: 65535),
        new("Mail:Security", "mail", "Verschlüsselung", "", SettingType.Choice,
            o => MailService.SecurityMode(o.Mail.Security), (o, v) => o.Mail.Security = v, SecurityChoices),
        new("Mail:Auth", "mail", "Anmeldung", "Ohne Benutzer meldet sich der Hub nicht an.", SettingType.Choice,
            o => string.IsNullOrWhiteSpace(o.Mail.Auth) ? "auto" : o.Mail.Auth.Trim().ToLowerInvariant(), (o, v) => o.Mail.Auth = v, AuthChoices),
        new("Mail:User", "mail", "Benutzer", "", SettingType.Text, o => o.Mail.User, (o, v) => o.Mail.User = v),
        new("Mail:Password", "mail", "Passwort", "Wird verschlüsselt gespeichert und nie angezeigt.", SettingType.Secret,
            o => o.Mail.Password, (o, v) => o.Mail.Password = v),
        new("Mail:From", "mail", "Absender", "Leer: hostcontrol@ und der Name des Hubs.", SettingType.Text,
            o => o.Mail.From, (o, v) => o.Mail.From = v, Placeholder: "hostcontrol@example.com"),
        new("Mail:To", "mail", "Empfänger", "Mehrere mit Komma; leer: die Vorgabe-Empfänger der Überwachung.", SettingType.Addresses,
            o => o.Mail.To, (o, v) => o.Mail.To = v, Placeholder: "ops@example.com"),

        new("ImageLagWarnHours", "lag", "Warnen nach (Stunden)", "So lange nach Fälligkeit; 30 h heißt: mindestens ein Nachtfenster verpasst. 0: aus.", SettingType.Int,
            o => I(o.ImageLagWarnHours), (o, v) => o.ImageLagWarnHours = P(v), Max: 24 * 30),
        new("ImageLagRemindHours", "lag", "Erinnern alle (Stunden)", "Solange Stages im Rückstand sind; 0: nur einmal.", SettingType.Int,
            o => I(o.ImageLagRemindHours), (o, v) => o.ImageLagRemindHours = P(v), Max: 24 * 30),

        new("ImageAutoUpdate", "images", "Automatisch aktualisieren", "Aus: der Hub zeigt nur den Stand, Updates von Hand.", SettingType.Bool,
            o => B(o.ImageAutoUpdate), (o, v) => o.ImageAutoUpdate = v == "true"),
        new("ImageUpdateWindow", "images", "Zeitfenster", "Ortszeit; gilt auch für Compose-Updates (sie melden die Benutzer einer Stage ab).", SettingType.Window,
            o => o.ImageUpdateWindow, (o, v) => o.ImageUpdateWindow = v, Placeholder: "03:00-05:00"),
        new("ImageUpdateTimeZone", "images", "Zeitzone", "IANA-Name, z. B. Europe/Vienna.", SettingType.TimeZone,
            o => o.ImageUpdateTimeZone, (o, v) => o.ImageUpdateTimeZone = v),
        new("ImageProductionDelayHours", "images", "Wartezeit Produktion (Stunden)",
            "Produktion bekommt nur Images, die auf einem Server ohne Produktion erfolgreich laufen, und erst so lange nach dem ersten neueren Image dort.",
            SettingType.Int, o => I(o.ImageProductionDelayHours), (o, v) => o.ImageProductionDelayHours = P(v), Max: 24 * 30),
        new("ImageTakeOverLegacy", "images", "dockerweb-update auf den Hosts abschalten", "Damit eine Stage nicht doppelt aktualisiert wird.", SettingType.Bool,
            o => B(o.ImageTakeOverLegacy), (o, v) => o.ImageTakeOverLegacy = v == "true"),

        new("ComposeAutoUpdate", "compose", "Automatisch aktualisieren", "HOSTCONTROL_AUTOUPDATE=0 in der .env eines Projekts nimmt es aus.", SettingType.Bool,
            o => B(o.ComposeAutoUpdate), (o, v) => o.ComposeAutoUpdate = v == "true"),
        new("ComposeDatabaseAutoUpdate", "compose", "Datenbank-Images in Produktion automatisch aktualisieren",
            "Aus: neue Images von Datenbanken (Postgres, TimescaleDB, MariaDB, MongoDB …) wendet der Hub auf Produktions-Servern nachts nicht an, sie warten auf ein Update von Hand. Hat eine Datenbank mit dem neuen Image schon geschrieben, hilft der Rückfall auf das alte nicht immer.",
            SettingType.Bool, o => B(o.ComposeDatabaseAutoUpdate), (o, v) => o.ComposeDatabaseAutoUpdate = v == "true"),
        new("ComposeTakeOverLegacy", "compose", "Compose-Phase von docker-housekeeping abschalten", "", SettingType.Bool,
            o => B(o.ComposeTakeOverLegacy), (o, v) => o.ComposeTakeOverLegacy = v == "true"),

        new("AgentAutoUpdate", "agents", "Agents automatisch aktualisieren", "Aus: nur mit dem Knopf auf der Server-Seite.", SettingType.Bool,
            o => B(o.AgentAutoUpdate), (o, v) => o.AgentAutoUpdate = v == "true"),
        new("AgentUpdateIntervalMinutes", "agents", "Prüfen alle (Minuten)", "", SettingType.Int,
            o => I(o.AgentUpdateIntervalMinutes), (o, v) => o.AgentUpdateIntervalMinutes = P(v), Min: 1, Max: 24 * 60),
        new("AgentProductionUpdateDelayMinutes", "agents", "Produktion erst nach (Minuten)", "So lange muss der neue Build auf einem Server ohne Produktion laufen; gibt es keinen, zählt der Start des Hubs.", SettingType.Int,
            o => I(o.AgentProductionUpdateDelayMinutes), (o, v) => o.AgentProductionUpdateDelayMinutes = P(v), Max: 7 * 24 * 60),
        new("AgentUrlTemplate", "agents", "Vorschlag Agent-Adresse", "{name} ist der Servername.", SettingType.Text,
            o => o.AgentUrlTemplate, (o, v) => o.AgentUrlTemplate = v, Placeholder: "https://{name}-agent.example.com"),
        new("AgentPort", "agents", "Lokaler Port des Agents", "Auf jedem Host, hinter dessen Reverse Proxy.", SettingType.Int,
            o => I(o.AgentPort), (o, v) => o.AgentPort = P(v), Min: 1, Max: 65535),
        new("AgentTlsCert", "agents", "Zertifikat auf den Hosts", "Pfad für den nginx-vhost des Agents; leer: das Installationsskript sucht selbst.", SettingType.Text,
            o => o.AgentTlsCert, (o, v) => o.AgentTlsCert = v, Placeholder: "/etc/ssl/certs/origin.pem"),
        new("AgentTlsKey", "agents", "Schlüssel auf den Hosts", "", SettingType.Text,
            o => o.AgentTlsKey, (o, v) => o.AgentTlsKey = v, Placeholder: "/etc/ssl/private/origin.key"),

        new("MonitorMailTo", "monitor", "Vorgabe-Empfänger", "Für Server, deren Überwachung ohne eigene Empfänger eingeschaltet wird.", SettingType.Addresses,
            o => o.MonitorMailTo, (o, v) => o.MonitorMailTo = v),
        new("MonitorMailFrom", "monitor", "Absender", "{host} wird der Hostname, z. B. {host}@example.com; leer: hostcontrol@{host}.", SettingType.Text,
            o => o.MonitorMailFrom, (o, v) => o.MonitorMailFrom = v),
        new("MonitorTakeOverLegacy", "monitor", "Alte Überwachungs-Skripte übernehmen", "Nur wenn jeder Eintrag zu einer Unit gehört.", SettingType.Bool,
            o => B(o.MonitorTakeOverLegacy), (o, v) => o.MonitorTakeOverLegacy = v == "true"),

        new("Dns:CloudflareApiToken", "dns", "API-Token", "Nur „DNS bearbeiten“ auf der Zone der Agent-Namen. Verschlüsselt gespeichert.", SettingType.Secret,
            o => o.Dns.CloudflareApiToken, (o, v) => o.Dns.CloudflareApiToken = v),
        new("Dns:ZoneId", "dns", "Zonen-ID", "", SettingType.Text, o => o.Dns.ZoneId, (o, v) => o.Dns.ZoneId = v),
        new("Dns:TargetTemplate", "dns", "CNAME-Ziel", "{name} ist der Servername.", SettingType.Text,
            o => o.Dns.TargetTemplate, (o, v) => o.Dns.TargetTemplate = v, Placeholder: "{name}.example.net"),
    ];

    public static SettingDef? Find(string key) => All.FirstOrDefault(d => d.Key == key);

    /// <summary>
    /// Takes over what is not in the database yet (from the environment or the defaults) and puts the stored values
    /// into <see cref="HubOptions"/>. Called once at startup, before the background services run.
    /// </summary>
    public async Task LoadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
            var rows = await db.Settings.ToDictionaryAsync(r => r.Key, StringComparer.Ordinal, ct);
            var o = options.Value;
            var taken = new List<string>();
            foreach (var def in All)
            {
                if (rows.ContainsKey(def.Key)) continue;
                var current = def.Get(o) ?? "";
                var row = new HubSetting { Key = def.Key, Value = Protect(def, current), UpdatedBy = "environment" };
                db.Settings.Add(row);
                rows[def.Key] = row;
                taken.Add(def.Key);
            }
            if (taken.Count > 0)
            {
                await db.SaveChangesAsync(ct);
                log.LogInformation("settings taken over from the environment or defaults: {Keys}", string.Join(", ", taken));
            }
            foreach (var def in All)
            {
                var raw = Unprotect(def, rows[def.Key].Value);
                if (raw is null) continue;
                var (value, error) = def.Normalize(raw);
                if (value is null)
                {
                    log.LogWarning("setting {Key} ignored: {Error}", def.Key, error);
                    continue;
                }
                def.Set(o, value);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The value for the page; secrets are never shown (see <see cref="HasSecret"/>).</summary>
    public string Value(SettingDef def) => def.Type == SettingType.Secret ? "" : def.Get(options.Value) ?? "";

    public bool HasSecret(SettingDef def) => def.Type == SettingType.Secret && !string.IsNullOrEmpty(def.Get(options.Value));

    /// <summary>
    /// Checks and stores the page's values; an empty secret keeps the stored one unless <paramref name="clear"/> names
    /// it. <paramref name="original"/> has the values the page was opened with: what the user left alone is not stored,
    /// and what somebody else has changed meanwhile is an error instead of being overwritten. Nothing is stored when one
    /// value is wrong. Returns the changed keys or the errors per key.
    /// </summary>
    public async Task<(IReadOnlyList<string> Changed, IReadOnlyDictionary<string, string> Errors)> SaveAsync(
        IReadOnlyDictionary<string, string?> input, IReadOnlySet<string> clear, string? user, CancellationToken ct = default,
        IReadOnlyDictionary<string, string?>? original = null)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var def in All)
        {
            if (def.Type == SettingType.Secret)
            {
                if (clear.Contains(def.Key))
                {
                    values[def.Key] = "";
                    continue;
                }
                if (string.IsNullOrWhiteSpace(input.GetValueOrDefault(def.Key))) continue;
            }
            // Unchecked check boxes are not sent: false.
            else if (!input.ContainsKey(def.Key) && def.Type != SettingType.Bool || !IsChanged(def, input, original)) continue;
            var (value, error) = def.Normalize(input.GetValueOrDefault(def.Key));
            if (value is null) errors[def.Key] = error!;
            else values[def.Key] = value;
        }
        if (errors.Count > 0) return ([], errors);

        await _gate.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
            var rows = await db.Settings.ToDictionaryAsync(r => r.Key, StringComparer.Ordinal, ct);
            var o = options.Value;
            foreach (var (key, value) in values)
            {
                var def = Find(key)!;
                if (original?.GetValueOrDefault(key) is not { } opened || def.Type == SettingType.Secret) continue;
                var current = def.Get(o) ?? "";
                if (current != value && Comparable(def, current) != Comparable(def, opened))
                    errors[key] = $"inzwischen geändert, gespeichert ist jetzt: {Show(def, current)}";
            }
            if (errors.Count > 0) return ([], errors);
            var changed = new List<string>();
            foreach (var (key, value) in values)
            {
                var def = Find(key)!;
                if ((def.Get(o) ?? "") == value) continue;
                if (!rows.TryGetValue(key, out var row)) db.Settings.Add(row = new HubSetting { Key = key });
                row.Value = Protect(def, value);
                row.UpdatedAt = DateTimeOffset.UtcNow;
                row.UpdatedBy = user;
                changed.Add(key);
            }
            if (changed.Count == 0) return ([], errors);
            await db.SaveChangesAsync(ct);
            foreach (var key in changed) Find(key)!.Set(o, values[key]);
            return (changed, errors);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Whether the posted value differs from the one the page was opened with; without that one it counts as changed.</summary>
    public static bool IsChanged(SettingDef def, IReadOnlyDictionary<string, string?> input, IReadOnlyDictionary<string, string?>? original) =>
        original?.GetValueOrDefault(def.Key) is not { } opened || Comparable(def, input.GetValueOrDefault(def.Key)) != Comparable(def, opened);

    private static string Comparable(SettingDef def, string? value) => def.Normalize(value).Value ?? value?.Trim() ?? "";

    private static string Show(SettingDef def, string value) => def.Type == SettingType.Bool ? value == "true" ? "ein" : "aus"
        : def.Choices?.FirstOrDefault(c => c.Value == value).Label ?? (value.Length == 0 ? "leer" : $"„{Shorten(value)}“");

    /// <summary>For the audit log: the changed settings with their new values, secrets only by name.</summary>
    public string Describe(IEnumerable<string> keys) => string.Join("; ", keys.Select(k => Find(k) is { } d
        ? d.Type == SettingType.Secret ? $"{k} (geheim)" : $"{k} = {Shorten(d.Get(options.Value))}"
        : k));

    private static string Shorten(string? s) => s is null ? "" : s.Length > 80 ? s[..80] + "…" : s;

    private string Protect(SettingDef def, string value) =>
        def.Type == SettingType.Secret && value.Length > 0 ? "enc:" + _protector.Protect(value) : value;

    private string? Unprotect(SettingDef def, string stored)
    {
        if (def.Type != SettingType.Secret || !stored.StartsWith("enc:", StringComparison.Ordinal)) return stored;
        try
        {
            return _protector.Unprotect(stored[4..]);
        }
        catch (System.Security.Cryptography.CryptographicException ex)
        {
            log.LogWarning(ex, "secret {Key} cannot be decrypted (Data Protection keys changed?) - enter it again on the settings page", def.Key);
            return null;
        }
    }
}
