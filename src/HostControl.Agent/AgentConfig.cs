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

    /// <summary>
    /// false: this host does not take update orders from the hub ("selfUpdate": false in agent.json); the agent
    /// is then updated with the install command only.
    /// </summary>
    public bool SelfUpdate { get; set; } = true;

    public static string DefaultDir => Environment.GetEnvironmentVariable("HOSTCONTROL_AGENT_DIR") ?? "/etc/hostcontrol-agent";

    public static string ConfigPath(string dir) => Path.Combine(dir, "agent.json");
    public static string KeyPath(string dir) => Path.Combine(dir, "agent.key");

    public static AgentConfig? Load(string dir)
    {
        var path = ConfigPath(dir);
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize(File.ReadAllText(path), AgentJson.Default.AgentConfig);
    }

    public void Save(string dir) => WriteOwnerOnly(ConfigPath(dir), JsonSerializer.Serialize(this, AgentJson.Default.AgentConfig));

    /// <summary>Loads the agent key written by the enrollment, or null when there is none.</summary>
    public static ECDsa? LoadKey(string dir)
    {
        var path = KeyPath(dir);
        return File.Exists(path) ? Signing.ImportPem(File.ReadAllText(path)) : null;
    }

    public static void SaveKey(string dir, ECDsa key) => WriteOwnerOnly(KeyPath(dir), Signing.ExportPrivatePem(key));

    /// <summary>
    /// The key of an enrollment whose outcome is not known yet. It is on disk before the hub learns the public part, so
    /// the hub never trusts a key that is lost, and an interrupted enrollment can be repeated with the same key.
    /// </summary>
    public static string PendingKeyPath(string dir) => KeyPath(dir) + ".pending";

    public static ECDsa PendingKey(string dir)
    {
        var path = PendingKeyPath(dir);
        try
        {
            if (File.Exists(path)) return Signing.ImportPem(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            // no key: make a new one
        }
        var key = Signing.CreateKey();
        WriteOwnerOnly(path, Signing.ExportPrivatePem(key));
        return key;
    }

    /// <summary>
    /// The hub has accepted the pending key. The configuration comes first, because only writing it can fail (disk full):
    /// then the previous registration is still complete.
    /// </summary>
    public void SaveWithPendingKey(string dir)
    {
        Save(dir);
        File.Move(PendingKeyPath(dir), KeyPath(dir), overwrite: true);
    }

    /// <summary>
    /// Writes the file so that it is never readable by others (not even for a moment) and replaces the old
    /// one in a single step, so a crash cannot leave half a key or half a config behind.
    /// </summary>
    internal static void WriteOwnerOnly(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".new";
        File.Delete(temp);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var writer = new StreamWriter(temp, new System.Text.UTF8Encoding(false), options)) writer.Write(content);
        File.Move(temp, path, overwrite: true);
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

    /// <summary>
    /// How long all commands for one reading request may take together. Less than the 30 s the hub waits, so that it gets
    /// the agent's reason instead of "did not answer in time".
    /// </summary>
    public TimeSpan QueryBudget { get; init; } = TimeSpan.FromSeconds(20);
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true)]
[JsonSerializable(typeof(AgentConfig))]
[JsonSerializable(typeof(List<UnitMonitor.Memory>))]
public sealed partial class AgentJson : JsonSerializerContext;
