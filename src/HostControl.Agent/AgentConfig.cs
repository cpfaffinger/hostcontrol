using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using HostControl.Protocol;

namespace HostControl.Agent;

/// <summary>Configuration written by <c>hostcontrol-agent enroll</c> to &lt;dir&gt;/agent.json.</summary>
public sealed class AgentConfig
{
    public string ServerId { get; set; } = "";
    public string Name { get; set; } = "";
    public string HubUrl { get; set; } = "";
    public string AgentUrl { get; set; } = "";
    public string Listen { get; set; } = "127.0.0.1:33041";
    public List<string> HubPublicKeysPem { get; set; } = [];
    public string StagesRoot { get; set; } = "/home/dockerweb";
    public string ComposeRoot { get; set; } = "/etc/docker/compose";

    public static string DefaultDir => Environment.GetEnvironmentVariable("HOSTCONTROL_AGENT_DIR") ?? "/etc/hostcontrol-agent";

    public static string ConfigPath(string dir) => Path.Combine(dir, "agent.json");
    public static string KeyPath(string dir) => Path.Combine(dir, "agent.key");

    public static AgentConfig? Load(string dir)
    {
        var path = ConfigPath(dir);
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize(File.ReadAllText(path), AgentJson.Default.AgentConfig);
    }

    public void Save(string dir)
    {
        Directory.CreateDirectory(dir);
        var path = ConfigPath(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(this, AgentJson.Default.AgentConfig));
        TrySetOwnerOnly(path);
    }

    /// <summary>Loads the agent key, or creates one (owner-only file) when missing.</summary>
    public static ECDsa LoadOrCreateKey(string dir)
    {
        var path = KeyPath(dir);
        if (File.Exists(path)) return Signing.ImportPem(File.ReadAllText(path));
        Directory.CreateDirectory(dir);
        var key = Signing.CreateKey();
        File.WriteAllText(path, Signing.ExportPrivatePem(key));
        TrySetOwnerOnly(path);
        return key;
    }

    public static void TrySetOwnerOnly(string path)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    public (System.Net.IPAddress Address, int Port) ParseListen()
    {
        var idx = Listen.LastIndexOf(':');
        if (idx <= 0 || !int.TryParse(Listen[(idx + 1)..], out var port)) throw new InvalidOperationException($"invalid listen address '{Listen}'");
        return (System.Net.IPAddress.Parse(Listen[..idx].Trim('[', ']')), port);
    }
}

/// <summary>Runtime state shared by the request pipeline: config, own key, trusted hub keys.</summary>
public sealed class AgentState
{
    public AgentState(AgentConfig config, ECDsa agentKey)
    {
        Config = config;
        AgentKey = agentKey;
        AgentKeyId = Signing.KeyId(agentKey);
        HubKeys = config.HubPublicKeysPem.Select(pem =>
        {
            var key = Signing.ImportPem(pem);
            return (Id: Signing.KeyId(key), Key: key);
        }).ToList();
    }

    public AgentConfig Config { get; }
    public ECDsa AgentKey { get; }
    public string AgentKeyId { get; }
    public IReadOnlyList<(string Id, ECDsa Key)> HubKeys { get; }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true)]
[JsonSerializable(typeof(AgentConfig))]
public sealed partial class AgentJson : JsonSerializerContext;
