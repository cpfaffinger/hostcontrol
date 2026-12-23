using System.ComponentModel;
using HostControl.Hub.Services;
using HostControl.Protocol;

namespace HostControl.Hub.Api;

[Description("The calling token and what it may do right now.")]
public sealed record ApiMe(
    [property: Description("User name of the token's owner. The token acts as this user.")] string User,
    [property: Description("Current role of the owner: admin, operator or viewer.")] string Role,
    [property: Description("Name the owner gave the token.")] string TokenName,
    [property: Description("Start of the token, to tell tokens apart.")] string TokenPrefix,
    [property: Description("Scopes the token may use now: its granted scopes limited by the owner's current role.")] IReadOnlyList<string> Scopes,
    [property: Description("Scopes chosen when the token was created.")] IReadOnlyList<string> GrantedScopes,
    [property: Description("Names of the servers the token is limited to; null when it may use all servers.")] IReadOnlyList<string>? Servers,
    [property: Description("When the token stops working; null: no expiry.")] DateTimeOffset? ExpiresAt);

[Description("A managed server (host with a HostControl agent).")]
public sealed record ApiServer(
    [property: Description("Stable id; can be used instead of the name in URLs.")] Guid Id,
    [property: Description("Unique name (a-z, 0-9, '-'); used in URLs.")] string Name,
    [property: Description("URL under which the hub reaches the agent.")] string AgentUrl,
    [property: Description("True once the agent has been installed and enrolled. Unit calls need an enrolled server.")] bool Enrolled,
    [property: Description("Production server: all its units follow the production rules and actions on them need scope production:control.")] bool Production,
    string? Hostname,
    string? Os,
    string? Arch,
    string? AgentVersion,
    DateTimeOffset CreatedAt,
    DateTimeOffset? EnrolledAt,
    [property: Description("Last time the agent answered the hub.")] DateTimeOffset? LastSeenAt,
    [property: Description("Last error when the hub could not reach the agent; null when the last contact worked.")] string? LastError,
    [property: Description("Agent build compared with the one this hub ships; null until checked after a hub start.")] ApiBuild? Build);

[Description("Whether the agent runs the build the hub ships.")]
public sealed record ApiBuild(
    [property: Description("current: runs the hub's build. outdated: an update is due (the hub orders it itself). updating: in progress, the agent is unreachable for up to a minute. failed: the last update failed (see detail). unsupported: too old for remote updates, run the install command once. unreachable: the agent did not answer. unknown: not checked yet.")] AgentBuildState State,
    [property: Description("What the state means.")] string Text,
    [property: Description("The hub's own message, with the reason when an update failed or the agent was unreachable (German).")] string? Detail,
    [property: Description("Short commit id of the agent build.")] string? Revision,
    DateTimeOffset CheckedAt);

[Description("Live answer of the agent.")]
public sealed record ApiAgentStatus(
    AgentInfo Info,
    ApiBuild Build,
    [property: Description("Agent clock minus hub clock in seconds. Requests fail beyond 60 s.")] double ClockSkewSeconds);

[Description("Units of one server, as part of the list over all servers.")]
public sealed record ApiServerUnits(
    string Server,
    Guid ServerId,
    [property: Description("Null when the server is not enrolled or its agent did not answer (see error).")] IReadOnlyList<UnitSummary>? Units,
    [property: Description("Why the units are missing; null on success.")] string? Error,
    [property: Description("When the hub got this list from the agent; null for servers that are not enrolled.")] DateTimeOffset? FetchedAt);

public sealed record ApiAddServerRequest(
    [property: Description("Server name: lower-case letters, digits and '-', at most 63 characters.")] string Name,
    [property: Description("http(s) URL of the agent without path, e.g. https://web1-agent.example.com.")] string AgentUrl,
    [property: Description("Mark as production server (default false).")] bool? Production = null);

public sealed record ApiProductionRequest([property: Description("True: production server. Removing the mark also needs scope production:control.")] bool Production);

public sealed record ApiAgentUrlRequest([property: Description("New http(s) URL of the agent without path, e.g. https://web1-agent.example.com.")] string AgentUrl);

[Description("The server with its new agent URL and what the host needs for it.")]
public sealed record ApiAgentUrlChanged(
    ApiServer Server,
    [property: Description("Run as root on the enrolled host: stores the new URL in the agent config and rewrites its nginx vhost. " +
        "No secret; null for a server that is not enrolled yet (its install command already uses the new URL).")] string? HostCommand);

[Description("A new server and the command that installs and enrolls its agent.")]
public sealed record ApiServerCreated(
    ApiServer Server,
    [property: Description("Run as root on the server. Contains a single-use enrollment token; treat as a secret.")] string InstallCommand,
    DateTimeOffset InstallCommandExpiresAt,
    [property: Description("Result of the automatic DNS record; null when DNS automation is not configured.")] string? Dns);

public sealed record ApiInstallCommand(
    [property: Description("Run as root on the server. Contains a single-use enrollment token; treat as a secret.")] string InstallCommand,
    DateTimeOffset ExpiresAt);

public sealed record ApiMessage(string Message);

[Description("The image of one dockerweb stage compared with the newest build of its tag.")]
public sealed record ApiStageImage(
    [property: Description("Stage name (unit dockerweb/<name>).")] string Name,
    string Container,
    [property: Description("Image reference of the container, e.g. ghcr.io/cpfaffinger/dockerweb:php85.")] string? Reference,
    [property: Description("current, update (a newer build exists), unknown (registry could not tell) or missing (no container).")] string State,
    [property: Description("Version label of the running image.")] string? Version,
    [property: Description("Registry digest of the running image.")] string? Digest,
    DateTimeOffset? Created,
    [property: Description("Version label of the newest build of the tag.")] string? LatestVersion,
    string? LatestDigest,
    DateTimeOffset? LatestCreated,
    [property: Description("dev or prd.")] string? Profile,
    [property: Description("False when the stage's .env has DOCKERWEB_AUTOUPDATE=0.")] bool AutoUpdate,
    [property: Description("True while the hub runs an image update of the stage.")] bool Updating,
    [property: Description("Why the nightly run does not update it (yet), e.g. the production delay; null when it would.")] string? AutoHold,
    [property: Description("Registry error or note.")] string? Note);

[Description("Images of the dockerweb stages of one server.")]
public sealed record ApiServerImages(
    string Server,
    IReadOnlyList<ApiStageImage> Stages,
    [property: Description("The host's own updater (dockerweb-update) that the hub replaces; null when there is none.")] LegacyImageUpdaterInfo? Legacy,
    DateTimeOffset FetchedAt,
    [property: Description("Set when the agent did not answer this time (stages then show the last known state, if any).")] string? Error);

[Description("One image update of a stage: the history per server, stage and container.")]
public sealed record ApiImageUpdate(
    long Id,
    string Server,
    [property: Description("Stage name.")] string Unit,
    string? Container,
    string? Reference,
    string? FromVersion,
    string? FromDigest,
    string? ToVersion,
    string? ToDigest,
    [property: Description("updated, current, rolled-back, rollback-failed (the old image could not be put back either: look at the unit), failed or skipped; compose also pending, held and partial; running while not finished.")] string Result,
    [property: Description("auto or manual.")] string Trigger,
    string? User,
    string? JobId,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    string? Detail,
    [property: Description("dockerweb (image update of a stage) or compose (update of a compose project; container lists the services that changed).")] string Kind = "dockerweb");

[Description("A compose project, the images of its containers and its last update.")]
public sealed record ApiComposeProject(
    [property: Description("Project name (unit compose/<name>).")] string Name,
    [property: Description("running, partial, stopped or missing.")] string State,
    [property: Description("False when the project's .env has HOSTCONTROL_AUTOUPDATE=0.")] bool AutoUpdate,
    [property: Description("True while the hub runs an update of the project.")] bool Updating,
    IReadOnlyList<ComposeServiceImage> Services,
    [property: Description("The last finished update or check, if any.")] ApiImageUpdate? LastRun);

[Description("Compose projects of one server.")]
public sealed record ApiServerCompose(
    string Server,
    IReadOnlyList<ApiComposeProject> Projects,
    [property: Description("docker-housekeeping's compose phase that the hub replaces; null when the host has no docker-housekeeping.")] LegacyComposeUpdaterInfo? Legacy,
    DateTimeOffset FetchedAt,
    [property: Description("Set when the agent did not answer this time (projects then show the last known state, if any).")] string? Error);

[Description("How the agent watches one unit, and what it last found.")]
public sealed record ApiUnitMonitor(
    [property: Description("containers: the containers must run and not be unhealthy; url: every URL must answer 2xx; off: not watched.")] string Mode,
    [property: Description("Local URLs the agent calls on its host (mode url).")] IReadOnlyList<string> Urls,
    [property: Description("Restart the unit through its systemd service when the check keeps failing.")] bool AutoRestart,
    [property: Description("False while the monitor of the server is off (then nothing is checked).")] bool MonitorEnabled,
    [property: Description("What the agent last found; null before its first round.")] MonitorUnitState? State,
    [property: Description("The unit's latest events, newest last.")] IReadOnlyList<MonitorEvent> Events);

[Description("How the agent shall watch one unit.")]
public sealed record ApiUnitMonitorRequest(
    [property: Description("containers, url or off.")] string Mode,
    [property: Description("Local URLs for mode url, e.g. http://127.0.0.1:28001/health.php; all must answer 2xx.")] IReadOnlyList<string>? Urls = null,
    [property: Description("Restart automatically (default true).")] bool AutoRestart = true);

[Description("One entry of the audit log.")]
public sealed record ApiAuditEntry(
    [property: Description("Increasing id; use it with ?before= to page back.")] long Id,
    [property: Description("When the hub wrote the entry. For -done entries: a few seconds after the job's finishedAt. For failed sign-ins and enrollments: the first attempt of the hour.")] DateTimeOffset At,
    [property: Description("Who: user name, with the token name in brackets for API calls (\"alice [deploy-bot]\"); \"auto\" for the hub itself, \"agent\" for enrollments, \"monitor\" for the agents' monitor, \"cli\" for the command line.")] string? User,
    [property: Description("What, e.g. restart, restart-done, backup-save 3, server-add; see the guide for the list.")] string Action,
    [property: Description("Server name.")] string? Server,
    [property: Description("Unit as kind/name.")] string? Unit,
    [property: Description("Details: \"job <id>\" for started actions, \"job <id>, exit <code>\" for -done entries (or why the result is unknown), else the reason or the change.")] string? Detail,
    [property: Description("False when the action was refused or failed.")] bool Success);

public sealed record ApiUser(
    string Id,
    string Name,
    [property: Description("admin, operator or viewer.")] string Role,
    int Passkeys,
    DateTimeOffset CreatedAt,
    [property: Description("Expiry of an unused one-time code, if any.")] DateTimeOffset? OpenCodeUntil);

public sealed record ApiInviteRequest(
    [property: Description("User name, 2-64 characters: letters, digits, . - _ @. An existing user gets a new code.")] string Name,
    [property: Description("Role for a new user: admin, operator or viewer (default viewer). For an existing user leave it out; another role than theirs is refused (409).")] string? Role = null);

[Description("One-time code with which the user registers a passkey at the enroll URL.")]
public sealed record ApiInvite(string User, string Code, DateTimeOffset ExpiresAt, string EnrollUrl);

public sealed record ApiRoleRequest([property: Description("admin, operator or viewer.")] string Role);
