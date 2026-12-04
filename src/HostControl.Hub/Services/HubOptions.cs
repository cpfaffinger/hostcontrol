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
    /// Automatic updates reach production servers only this many minutes after the hub (with its new agent build)
    /// started, and only while no update of that build failed on another server. By hand it is always possible.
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
    /// When an agent reports an active pulseservice cron (the monitor's predecessor), the hub takes its checks over,
    /// switches the monitor on and then switches the cron off - only when every pulseservice entry belongs to a unit.
    /// </summary>
    public bool MonitorTakeOverPulseservice { get; set; } = true;

    /// <summary>Recipients (comma separated) put into the monitor settings of a server when its monitor is switched on without any.</summary>
    public string MonitorMailTo { get; set; } = "";

    /// <summary>Sender of the monitor mails, {host} becomes the host name (e.g. {host}@example.com); empty: hostcontrol@{host}.</summary>
    public string MonitorMailFrom { get; set; } = "";

    public IReadOnlyList<string> MonitorMailToList =>
        MonitorMailTo.Split([',', ';', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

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
