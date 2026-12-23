using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using HostControl.Protocol;

namespace HostControl.Agent;

/// <summary>
/// <c>hostcontrol-agent enroll --hub URL --token TOKEN</c>: creates a new agent key, registers the host with
/// the hub once, and stores the key, the hub's public keys and the server identity in the config directory.
/// Prints KEY=VALUE lines that the install script reads.
/// </summary>
public static class Enroll
{
    public static async Task<int> RunAsync(string[] args)
    {
        string? hub = null, token = null;
        var dir = AgentConfig.DefaultDir;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--hub" when i + 1 < args.Length: hub = args[++i].TrimEnd('/'); break;
                case "--token" when i + 1 < args.Length: token = args[++i]; break;
                case "--dir" when i + 1 < args.Length: dir = args[++i]; break;
                default:
                    Console.Error.WriteLine($"unknown argument '{args[i]}'");
                    return 2;
            }
        }
        // The install script passes the token in the environment: a command line is readable by every local user.
        if (string.IsNullOrEmpty(token)) token = Environment.GetEnvironmentVariable("HOSTCONTROL_ENROLL_TOKEN");
        if (hub is null || string.IsNullOrEmpty(token))
        {
            Console.Error.WriteLine("usage: hostcontrol-agent enroll --hub URL --token TOKEN [--dir DIR]");
            return 2;
        }
        if (!Uri.TryCreate(hub, UriKind.Absolute, out var hubUri) || hubUri.Scheme is not ("https" or "http"))
        {
            Console.Error.WriteLine("--hub must be an absolute http(s) URL");
            return 2;
        }

        // Every enrollment gets a new key (or the one of an attempt that got no answer). It only replaces the stored one
        // after the hub has accepted it, so a refused token leaves a working agent untouched.
        ECDsa pending;
        try
        {
            pending = AgentConfig.PendingKey(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"cannot store the new key {AgentConfig.PendingKeyPath(dir)}: {ex.Message} - the hub was not asked, the token is still valid");
            return 1;
        }
        using var key = pending;
        const string again = "run the command again within a few minutes; if the hub refuses the token then, create a new one";
        var request = new EnrollRequest(token, System.Net.Dns.GetHostName(), RuntimeInformation.OSDescription,
            RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(), ProtocolInfo.ProductVersion, Signing.ExportPublicPem(key));

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"hostcontrol-agent/{ProtocolInfo.ProductVersion}");
        HttpResponseMessage response;
        try
        {
            response = await http.PostAsJsonAsync(new Uri(hubUri, "/api/agent/enroll"), request, ProtocolJson.Default.EnrollRequest);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"cannot reach the hub at {hub}: {ex.Message} - {again}");
            return 1;
        }
        if (!response.IsSuccessStatusCode)
        {
            var text = await response.Content.ReadAsStringAsync();
            Console.Error.WriteLine($"enrollment refused ({(int)response.StatusCode}): {text}");
            // A clear no. After a 5xx (a proxy that lost the hub) nobody knows whether the hub has taken the key.
            if ((int)response.StatusCode < 500) File.Delete(AgentConfig.PendingKeyPath(dir));
            return 1;
        }
        var answer = await response.Content.ReadFromJsonAsync(ProtocolJson.Default.EnrollResponse);
        if (answer is null || answer.HubPublicKeysPem.Count == 0)
        {
            Console.Error.WriteLine("enrollment answer is incomplete");
            return 1;
        }

        AgentConfig config;
        try
        {
            config = AgentConfig.Load(dir) ?? new AgentConfig();
            config.ServerId = answer.ServerId;
            config.Name = answer.Name;
            config.HubUrl = hub;
            config.AgentUrl = answer.AgentUrl;
            config.Listen = $"127.0.0.1:{answer.ListenPort}";
            config.HubPublicKeysPem = answer.HubPublicKeysPem.ToList();
            config.SaveWithPendingKey(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Console.Error.WriteLine($"the hub has registered this host, but the registration cannot be stored in {dir}: {ex.Message} - fix that and {again}");
            return 1;
        }
        Print(config);
        return 0;
    }

    /// <summary>
    /// <c>hostcontrol-agent identity</c>: prints the stored registration in the same form as <c>enroll</c>, so the
    /// install script can update an enrolled host without a new token. Exit code 1 when the host is not enrolled.
    /// <c>--agent-url URL</c> first stores a new address (after it was changed in the hub).
    /// </summary>
    public static int PrintIdentity(string[] args)
    {
        var dir = AgentConfig.DefaultDir;
        string? agentUrl = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--dir" when i + 1 < args.Length: dir = args[++i]; break;
                case "--agent-url" when i + 1 < args.Length: agentUrl = args[++i].TrimEnd('/'); break;
                default:
                    Console.Error.WriteLine("usage: hostcontrol-agent identity [--dir DIR] [--agent-url URL]");
                    return 2;
            }
        }
        if (agentUrl is not null)
        {
            if (!(Uri.TryCreate(agentUrl, UriKind.Absolute, out var u) && u.Scheme is "https" or "http"
                  && u.PathAndQuery == "/" && string.IsNullOrEmpty(u.UserInfo) && string.IsNullOrEmpty(u.Fragment)))
            {
                Console.Error.WriteLine("--agent-url must be an http(s) URL without path");
                return 2;
            }
            agentUrl = u.GetLeftPart(UriPartial.Authority); // what the install script and the nginx vhost expect
        }
        var config = AgentConfig.Load(dir);
        if (config is null || string.IsNullOrEmpty(config.ServerId) || !File.Exists(AgentConfig.KeyPath(dir)))
        {
            Console.Error.WriteLine($"not enrolled ({AgentConfig.ConfigPath(dir)})");
            return 1;
        }
        if (agentUrl is not null && config.AgentUrl != agentUrl)
        {
            config.AgentUrl = agentUrl;
            config.Save(dir);
        }
        Print(config);
        return 0;
    }

    private static void Print(AgentConfig config)
    {
        Console.WriteLine($"SERVER_NAME={config.Name}");
        Console.WriteLine($"SERVER_ID={config.ServerId}");
        Console.WriteLine($"AGENT_URL={config.AgentUrl}");
        Console.WriteLine($"LISTEN_PORT={config.ParseListen().Port}");
    }
}
