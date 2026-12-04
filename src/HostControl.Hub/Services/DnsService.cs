using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace HostControl.Hub.Services;

public sealed class DnsOptions
{
    /// <summary>Cloudflare API token with DNS edit permission on the agent zone. Empty: DNS records are created by hand.</summary>
    public string CloudflareApiToken { get; set; } = "";

    /// <summary>Cloudflare zone id of the agent host names.</summary>
    public string ZoneId { get; set; } = "";

    /// <summary>CNAME target for a new agent record; {name} is the server name, e.g. {name}.example.net.</summary>
    public string TargetTemplate { get; set; } = "";

    public bool Enabled => CloudflareApiToken.Length > 0 && ZoneId.Length > 0 && TargetTemplate.Length > 0;
}

/// <summary>Checks whether an agent host name resolves and, if configured, creates its proxied CNAME at Cloudflare.</summary>
public sealed class DnsService(IHttpClientFactory httpFactory, IOptions<HubOptions> options, ILogger<DnsService> log)
{
    private DnsOptions Dns => options.Value.Dns;

    public bool CanCreate => Dns.Enabled;

    public string? TargetFor(string serverName) => Dns.Enabled ? Dns.TargetTemplate.Replace("{name}", serverName, StringComparison.Ordinal) : null;

    public static string HostOf(string agentUrl) => Uri.TryCreate(agentUrl, UriKind.Absolute, out var u) ? u.Host : agentUrl;

    public async Task<bool> ResolvesAsync(string host, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            return (await System.Net.Dns.GetHostAddressesAsync(host, cts.Token)).Length > 0;
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or OperationCanceledException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Creates a proxied CNAME host → target. Returns null on success, otherwise an error text.</summary>
    public async Task<string?> CreateCnameAsync(string host, string target, CancellationToken ct)
    {
        if (!Dns.Enabled) return "DNS-Automatik ist nicht eingerichtet";
        var http = httpFactory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://api.cloudflare.com/client/v4/zones/{Uri.EscapeDataString(Dns.ZoneId)}/dns_records")
        {
            Content = JsonContent.Create(new CfRecord("CNAME", host, target, true, 1, "hostcontrol")),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Dns.CloudflareApiToken);
        // Well below the hub proxy's timeout: the server is already saved, the page must still show its command.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var response = await http.SendAsync(request, timeout.Token);
            if (response.IsSuccessStatusCode) return null;
            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            log.LogWarning("cloudflare dns create {Host} failed: {Status} {Body}", host, (int)response.StatusCode, body);
            return body.Contains("already exists", StringComparison.OrdinalIgnoreCase) || body.Contains("81053", StringComparison.Ordinal)
                ? "Eintrag existiert schon"
                : $"Cloudflare antwortet mit {(int)response.StatusCode}";
        }
        catch (HttpRequestException ex)
        {
            return "Cloudflare nicht erreichbar: " + ex.Message;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return "Cloudflare antwortet nicht (Zeitüberschreitung)";
        }
    }

    private sealed record CfRecord(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("content")] string Content,
        [property: JsonPropertyName("proxied")] bool Proxied,
        [property: JsonPropertyName("ttl")] int Ttl,
        [property: JsonPropertyName("comment")] string Comment);
}
