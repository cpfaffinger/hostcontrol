namespace HostControl.Hub.Services;

public sealed class HubOptions
{
    /// <summary>Public base URL of the hub, e.g. https://hostcontrol.example.com. Used for passkeys, links and install commands.</summary>
    public string PublicUrl { get; set; } = "http://localhost:8080";

    /// <summary>Suggested agent URL for a new server; {name} is replaced, e.g. https://{name}-agent.example.com.</summary>
    public string AgentUrlTemplate { get; set; } = "";

    /// <summary>Local port of the agent on its host (behind the host's reverse proxy).</summary>
    public int AgentPort { get; set; } = 33041;

    /// <summary>Optional TLS certificate/key paths on the agent hosts, passed to the install script for the nginx vhost.</summary>
    public string AgentTlsCert { get; set; } = "";
    public string AgentTlsKey { get; set; } = "";

    /// <summary>
    /// The hub keeps the agents on the build it ships: after its own update and then at every interval it orders
    /// each agent that runs another build to update itself. Off: only by hand (server page or CLI).
    /// </summary>
    public bool AgentAutoUpdate { get; set; } = true;

    /// <summary>Minutes between two checks of all agents.</summary>
    public int AgentUpdateIntervalMinutes { get; set; } = 30;

    /// <summary>
    /// Automatic updates reach production servers only once the hub's agent build has run this many minutes on a server
    /// not marked as production (without one that takes updates: after the hub started), and only while it failed on no
    /// other server. By hand it is always possible.
    /// </summary>
    public int AgentProductionUpdateDelayMinutes { get; set; } = 60;

    /// <summary>
    /// Seconds between two background refreshes of all servers' unit lists (the overview shows them at once and
    /// reloads older ones per server). 0: no background refresh.
    /// </summary>
    public int UnitRefreshSeconds { get; set; } = 60;

    /// <summary>
    /// Seconds between two fetches of every agent's monitor state; new monitor events go into the audit log.
    /// 0: not fetched in the background.
    /// </summary>
    public int MonitorRefreshSeconds { get; set; } = 60;

    /// <summary>
    /// When an agent reports an older monitoring cron script that is still active, the hub takes its checks over,
    /// switches the monitor on and then switches the script off - only when every entry of the script belongs to a unit.
    /// </summary>
    public bool MonitorTakeOverLegacy { get; set; } = true;

    /// <summary>Recipients (comma separated) put into the monitor settings of a server when its monitor is switched on without any.</summary>
    public string MonitorMailTo { get; set; } = "";

    /// <summary>Sender of the monitor mails, {host} becomes the host name (e.g. {host}@example.com); empty: hostcontrol@{host}.</summary>
    public string MonitorMailFrom { get; set; } = "";

    public IReadOnlyList<string> MonitorMailToList =>
        MonitorMailTo.Split([',', ';', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// The hub updates the images of dockerweb stages itself: every night in <see cref="ImageUpdateWindow"/> it pulls
    /// the tag of each stage whose image has a newer build in the registry and recreates the container (with a
    /// rollback when it does not get healthy). Off: the hub only shows the state; updates by hand.
    /// </summary>
    public bool ImageAutoUpdate { get; set; } = true;

    /// <summary>Local time span for automatic image updates (they log out the users of a stage), e.g. 03:00-05:00.</summary>
    public string ImageUpdateWindow { get; set; } = "03:00-05:00";

    /// <summary>Time zone of <see cref="ImageUpdateWindow"/> (IANA name).</summary>
    public string ImageUpdateTimeZone { get; set; } = "Europe/Vienna";

    /// <summary>
    /// Production units (server marked as production, or stage profile prd) get a new image automatically only when it
    /// was applied successfully on a server not marked as production, newer images have run there for this many hours
    /// and its update was not rolled back on another unit (without such a stage: when the image is this many hours old).
    /// DOCKERWEB_UPDATE_MIN_AGE in a stage's .env replaces this by a minimum age of the image for that stage.
    /// </summary>
    public int ImageProductionDelayHours { get; set; } = 24;

    /// <summary>Minutes between two looks at all servers' images (and the registry, which is asked at most every 10 minutes per tag).</summary>
    public int ImageCheckMinutes { get; set; } = 10;

    /// <summary>
    /// A stage whose automatic image update has been due (by the rules above) for this many hours without happening
    /// counts as lagging behind: the hub mails the recipients of <see cref="Mail"/>. 30 h: one nightly window was missed.
    /// 0: no such mails.
    /// </summary>
    public int ImageLagWarnHours { get; set; } = 30;

    /// <summary>While stages still lag behind, the mail is repeated after this many hours (0: only once per stage).</summary>
    public int ImageLagRemindHours { get; set; } = 24;

    /// <summary>The hub's own mails (warnings) through an SMTP relay.</summary>
    public MailOptions Mail { get; set; } = new();

    /// <summary>
    /// With automatic image updates on, the hub switches the host's own updater off (the dockerweb phase of
    /// docker-housekeeping, dockerweb-update.timer), so a stage is not updated twice.
    /// </summary>
    public bool ImageTakeOverLegacy { get; set; } = true;

    /// <summary>
    /// The hub updates the compose projects itself: every night in <see cref="ImageUpdateWindow"/> the agent pulls and
    /// builds each running project's images, recreates the containers whose image changed and rolls back when they
    /// do not get healthy. HOSTCONTROL_AUTOUPDATE=0 in a project's .env leaves it out. Off: updates by hand only.
    /// </summary>
    public bool ComposeAutoUpdate { get; set; } = true;

    /// <summary>
    /// Whether the nightly run also applies new database images (postgres, timescaledb, mariadb, ...) on servers marked
    /// as production. Off: they are named in the history and applied by hand only - a database that has written with a
    /// newer image cannot always go back to the old one, so the rollback does not protect it.
    /// </summary>
    public bool ComposeDatabaseAutoUpdate { get; set; }

    /// <summary>With automatic compose updates on, the hub switches the compose phase of docker-housekeeping off.</summary>
    public bool ComposeTakeOverLegacy { get; set; } = true;

    /// <summary>Directory for Data Protection keys (must survive container updates).</summary>
    public string DataPath { get; set; } = "/data";

    public int InviteHours { get; set; } = 24;
    public int DeviceCodeMinutes { get; set; } = 10;
    public int EnrollmentTokenHours { get; set; } = 24;

    /// <summary>Optional automatic DNS records for agents (Cloudflare).</summary>
    public DnsOptions Dns { get; set; } = new();

    public Uri PublicUri => new(PublicUrl.TrimEnd('/') + "/");
    public string PublicBase => PublicUrl.TrimEnd('/');

    public string SuggestAgentUrl(string name) =>
        string.IsNullOrWhiteSpace(AgentUrlTemplate) ? "" : AgentUrlTemplate.Replace("{name}", name, StringComparison.Ordinal);
}
