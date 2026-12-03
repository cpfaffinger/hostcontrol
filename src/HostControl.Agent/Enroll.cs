using System.Net.Http.Json;
using System.Runtime.InteropServices;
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
        if (hub is null || token is null)
        {
            Console.Error.WriteLine("usage: hostcontrol-agent enroll --hub URL --token TOKEN [--dir DIR]");
            return 2;
        }
        if (!Uri.TryCreate(hub, UriKind.Absolute, out var hubUri) || hubUri.Scheme is not ("https" or "http"))
        {
            Console.Error.WriteLine("--hub must be an absolute http(s) URL");
            return 2;
        }

        // Every enrollment gets a new key. It only replaces the stored one after the hub has accepted it,
        // so a refused token leaves a working agent untouched.
        using var key = Signing.CreateKey();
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
            Console.Error.WriteLine($"cannot reach the hub at {hub}: {ex.Message}");
            return 1;
        }
        if (!response.IsSuccessStatusCode)
        {
            var text = await response.Content.ReadAsStringAsync();
            Console.Error.WriteLine($"enrollment refused ({(int)response.StatusCode}): {text}");
            return 1;
        }
        var answer = await response.Content.ReadFromJsonAsync(ProtocolJson.Default.EnrollResponse);
        if (answer is null || answer.HubPublicKeysPem.Count == 0)
        {
            Console.Error.WriteLine("enrollment answer is incomplete");
            return 1;
        }

        var config = AgentConfig.Load(dir) ?? new AgentConfig();
        config.ServerId = answer.ServerId;
        config.Name = answer.Name;
        config.HubUrl = hub;
        config.AgentUrl = answer.AgentUrl;
        config.Listen = $"127.0.0.1:{answer.ListenPort}";
        config.HubPublicKeysPem = answer.HubPublicKeysPem.ToList();
        AgentConfig.SaveKey(dir, key);
        config.Save(dir);

        Console.WriteLine($"SERVER_NAME={answer.Name}");
        Console.WriteLine($"SERVER_ID={answer.ServerId}");
        Console.WriteLine($"AGENT_URL={answer.AgentUrl}");
        Console.WriteLine($"LISTEN_PORT={answer.ListenPort}");
        return 0;
    }
}
