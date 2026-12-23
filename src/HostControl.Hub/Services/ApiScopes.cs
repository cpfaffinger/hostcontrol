namespace HostControl.Hub.Services;

/// <summary>
/// Permissions of an API token. A token carries the scopes chosen at creation; at every request they are cut down
/// to what the owner's current role allows, so a demoted user's tokens lose their write scopes at once.
/// </summary>
public static class ApiScopes
{
    public const string ServersRead = "servers:read";
    public const string ServersWrite = "servers:write";
    public const string UnitsRead = "units:read";
    public const string LogsRead = "logs:read";
    public const string UnitsControl = "units:control";
    public const string BackupsWrite = "backups:write";
    public const string BackupsRestore = "backups:restore";
    public const string AuditRead = "audit:read";
    public const string UsersRead = "users:read";
    public const string UsersWrite = "users:write";
    public const string ProductionControl = "production:control";

    /// <param name="Role">Lowest role that may use the scope.</param>
    /// <param name="Text">German, for the token page.</param>
    /// <param name="Doc">English, for the API description.</param>
    public sealed record Scope(string Name, string Role, bool Write, string Text, string Doc);

    public static readonly IReadOnlyList<Scope> All =
    [
        new(ServersRead, Roles.Viewer, false, "Server, Agent-Status und Build lesen", "List servers, read their agent info and build status."),
        new(UnitsRead, Roles.Viewer, false, "Units, Details, Backups und Jobs lesen (Geheimnisse maskiert)", "List units, read unit details (secrets masked), backups and job status."),
        new(LogsRead, Roles.Viewer, false, "Container-Logs lesen", "Read container logs of a unit (may contain sensitive application output)."),
        new(AuditRead, Roles.Viewer, false, "Protokoll lesen", "Read the audit log."),
        new(UnitsControl, Roles.Operator, true, "Units starten, stoppen, neu starten", "Start, stop and restart units."),
        new(BackupsWrite, Roles.Operator, true, "Backups speichern und löschen", "Save backups into a slot and delete backups."),
        new(BackupsRestore, Roles.Operator, true, "Backups wiederherstellen (überschreibt Daten)", "Restore a backup slot (overwrites the unit's database and files)."),
        new(ProductionControl, Roles.Operator, true, "Aktionen auch auf Produktions-Units (zusätzlich zur jeweiligen Berechtigung); mit users:write auch Operatoren und Admins",
            "Additionally needed for any action on a production unit (a unit on a server marked as production, or a dockerweb stage with profile prd) and for changing how it is monitored. " +
            "Also needed to unmark or remove a production server, and to create, promote or issue a one-time code to an operator or admin."),
        new(ServersWrite, Roles.Admin, true, "Server anlegen und entfernen, Install-Befehl, DNS, Agent-Update", "Add and remove servers, create install commands, DNS records, order agent updates."),
        new(UsersRead, Roles.Admin, false, "Benutzer und Rollen lesen", "List users and their roles."),
        new(UsersWrite, Roles.Admin, true, "Benutzer einladen, Rollen ändern, löschen. Vorsicht: Wer den Token hat, kann sich damit selbst ein Konto anlegen. Operatoren und Admins nur zusammen mit production:control",
            "Invite users (one-time codes), change roles, delete users. For operators and admins also production:control. Not part of a preset."),
    ];

    public static readonly IReadOnlyList<string> Names = All.Select(s => s.Name).ToArray();

    public static Scope? Find(string name) => All.FirstOrDefault(s => s.Name == name);

    public static bool Allows(string role, string scope) => Find(scope) is { } s && Roles.Rank(role) >= Roles.Rank(s.Role);

    /// <summary>Scopes of the "read" preset that this role may hold.</summary>
    public static IReadOnlyList<string> ReadPreset(string role) => All.Where(s => !s.Write && Allows(role, s.Name)).Select(s => s.Name).ToArray();

    /// <summary>
    /// The "read/write" preset: every scope this role may hold except those only given on purpose - production:control,
    /// and users:write, with which a token could make its holder an admin.
    /// </summary>
    public static IReadOnlyList<string> WritePreset(string role) =>
        All.Where(s => s.Name is not (ProductionControl or UsersWrite) && Allows(role, s.Name)).Select(s => s.Name).ToArray();

    /// <summary>Every scope this role may hold.</summary>
    public static IReadOnlyList<string> AllowedFor(string role) => All.Where(s => Allows(role, s.Name)).Select(s => s.Name).ToArray();

    public static string[] Parse(string? value) =>
        (value ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToArray();

    /// <summary>What a token may do now: its scopes, limited by the owner's current role.</summary>
    public static IReadOnlyList<string> Effective(IEnumerable<string> granted, string role) =>
        Names.Where(n => granted.Contains(n) && Allows(role, n)).ToArray();

    /// <summary>Canonical order, unknown names removed.</summary>
    public static string Join(IEnumerable<string> scopes) => string.Join(' ', Names.Where(scopes.Contains));
}
