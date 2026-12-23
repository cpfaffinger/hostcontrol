using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HostControl.Agent;
using HostControl.Protocol;
using Microsoft.Extensions.Logging.Abstractions;

namespace HostControl.Tests;

/// <summary>
/// A docker host for the update tests: images, tags, containers, compose projects and a registry, with the behaviour of
/// docker 29 that the updates depend on (as seen on the live hosts). One tag is shared by all units; "compose up"
/// recreates what differs from the tag and pulls a tag that is missing; "--format" fails on a missing key as soon as the
/// template names a field the typed answer does not have (.Id instead of .ID).
/// </summary>
internal sealed class FakeDocker : IProcessRunner
{
    public sealed record Image(string Id, string Content, Dictionary<string, string>? Labels = null, string? RegistryDigest = null);

    public sealed class Container
    {
        public required string Name;
        public required string Dir;
        public required string Service;
        public required string Reference;
        public required string ImageId;
        public string Id = Guid.NewGuid().ToString("n") + Guid.NewGuid().ToString("n");
        public string State = "running";
        public string? Health;
        public int ExitCode;
        public int RestartCount;
        public string Restart = "unless-stopped";
        public string Created = Now();
        public string StartedAt = Now();
        public int Looks;

        /// <summary>Restarted by docker because its process ended (restart policy).</summary>
        public void Crash()
        {
            State = "running";
            RestartCount++;
            StartedAt = Now();
        }
    }

    public sealed class Service
    {
        public required string Name;
        public string? Reference;
        public JsonObject? Build;
        public string Restart = "unless-stopped";
        public string? Health;
        /// <summary>depends_on with condition service_healthy.</summary>
        public string? NeedsHealthy;
        /// <summary>network_mode: service:...</summary>
        public string? NetworkOf;
        /// <summary>depends_on with restart: true.</summary>
        public string? RestartsWith;
    }

    private static readonly Lock Clock = new();
    private static DateTimeOffset _last;

    /// <summary>The time, never the same twice: docker's times tell one start of a container from another.</summary>
    private static string Now()
    {
        lock (Clock)
        {
            var now = DateTimeOffset.UtcNow;
            return (_last = now > _last ? now : _last.AddTicks(1)).ToString("O");
        }
    }

    /// <summary>containerd image store: ids are digests, a rebuild drops the record of the image it replaces.</summary>
    public bool Containerd { get; init; }
    public Dictionary<string, Image> Known { get; } = [];
    public HashSet<string> Present { get; } = [];
    public Dictionary<string, string> Tags { get; } = [];
    /// <summary>What the registry has under a reference now.</summary>
    public Dictionary<string, string> Registry { get; } = [];
    /// <summary>What a build of a reference produces.</summary>
    public Dictionary<string, string> Builds { get; } = [];
    public string? BuildError { get; set; }
    public string? PullError { get; set; }
    public string? UpError { get; set; }
    /// <summary>References "docker tag" fails for (disk full, content store broken).</summary>
    public HashSet<string> TagErrors { get; } = [];
    /// <summary>So many of the next "docker ps" calls fail.</summary>
    public int PsFails { get; set; }
    /// <summary>So many of the next "docker inspect" calls for several containers break off after the first one.</summary>
    public int InspectBreaks { get; set; }
    /// <summary>So many of the next "docker inspect" calls get no answer from the daemon.</summary>
    public int InspectFails { get; set; }
    /// <summary>A container "docker ps" still lists and "docker inspect" does not know any more.</summary>
    public string? Gone { get; set; }
    /// <summary>References docker does not answer for, with its error.</summary>
    public Dictionary<string, string> InspectErrors { get; } = [];
    // containerd: an image pulled by digest keeps the name repo@digest, whatever happens to its tag.
    private readonly HashSet<string> _digestNames = [];
    public Dictionary<string, (string Project, List<Service> Services)> Projects { get; } = [];
    public List<Container> Containers { get; } = [];
    /// <summary>What a container of this image does each time docker is asked for it (its look count is up to date).</summary>
    public Dictionary<string, Action<Container>> Behaviour { get; } = [];
    public List<string> Calls { get; } = [];
    /// <summary>Runs before each call, e.g. to look at the tags at that moment.</summary>
    public Action<string>? OnCall { get; set; }
    /// <summary>Lets commands wait before they run (to have two jobs at the same time).</summary>
    public Func<string, Task>? Delay { get; set; }

    // ---- set up ----

    public Image Add(string id, string content, string? version = null, bool labels = true, string? digest = null, bool present = true)
    {
        var image = new Image(id, content, labels ? version is null ? new() { ["maintainer"] = "x" } : new()
        {
            ["org.opencontainers.image.version"] = version,
            ["org.opencontainers.image.created"] = "2026-12-03T10:00:00Z",
        } : null, digest);
        Known[id] = image;
        if (present) Present.Add(id);
        return image;
    }

    public void Project(string dir, params Service[] services)
    {
        Directory.CreateDirectory(dir);
        Projects[Path.GetFileName(dir)] = (Path.GetFileName(dir), [.. services]);
    }

    public Container Run(string dir, string service, string reference, string imageId, string? name = null)
    {
        var c = new Container { Name = name ?? $"{Path.GetFileName(dir)}-{service}-1", Dir = dir, Service = service, Reference = reference, ImageId = imageId };
        Containers.Add(c);
        return c;
    }

    public Container this[string name] => Containers.Single(c => c.Name == name);

    public string? Tag(string reference) => Tags.GetValueOrDefault(Full(reference));

    public void SetTag(string reference, string? id)
    {
        if (id is null) Tags.Remove(Full(reference));
        else Tags[Full(reference)] = id;
    }

    private static string Full(string reference)
    {
        foreach (var hub in new[] { "docker.io/library/", "docker.io/" })
            if (reference.StartsWith(hub, StringComparison.Ordinal)) reference = reference[hub.Length..];
        return reference.Contains('@') || reference.LastIndexOf(':') > reference.LastIndexOf('/') ? reference : reference + ":latest";
    }

    // ---- the command line ----

    public async Task<ProcResult> RunAsync(string file, IReadOnlyList<string> args, TimeSpan timeout, string? workDir = null,
        Action<string>? onLine = null, CancellationToken ct = default, string? input = null)
    {
        var line = file + " " + string.Join(' ', args);
        if (workDir is not null && args.Contains("compose")) line += " @" + Path.GetFileName(workDir);
        if (Delay is { } delay) await delay(line);
        int exit;
        string output;
        lock (Calls)
        {
            Calls.Add(line);
            OnCall?.Invoke(line);
            var a = file == "env" ? args.SkipWhile(x => x != "docker").Skip(1).ToArray() : args.ToArray();
            (exit, output) = a switch
            {
                ["version", ..] => (0, "linux/amd64\n"),
                ["ps", "-aq", ..] when PsFails > 0 => (1, $"Cannot connect to the Docker daemon ({PsFails--})\n"),
                ["ps", "-aq", ..] => (0, string.Concat(Containers.Select(c => c.Id).Prepend(Gone).Where(id => id is not null).Select(id => id + "\n"))),
                ["inspect", ..] when InspectFails > 0 => (1, $"error during connect: context deadline exceeded ({InspectFails--})\n"),
                ["inspect", "--format", var format, var first, _, ..] when InspectBreaks > 0 =>
                    (1, Inspect(format, [first]).Item2 + $"error during connect: Get \"http://%2Fvar%2Frun%2Fdocker.sock\": EOF ({InspectBreaks--})\n"),
                ["inspect", "--format" or "-f", var format, .. var names] => Inspect(format, names),
                ["image", "inspect", "--platform", _, "-f", "{{.Id}}", var what] => Find(what) is { } id ? (0, Manifest(id) + "\n") : NoImage(what),
                ["image", "inspect", "--format" or "-f", var format, .. var refs] => InspectImages(format, refs),
                ["image", "rm", "-f", .. var refs] => Remove(refs),
                ["tag", var from, var to] => TagImage(from, to),
                ["pull", var what] => Pull(what),
                ["compose", "config", "--format", "json"] => (0, Config(workDir!)),
                ["compose", "pull", .. var rest] => ComposePull(workDir!, rest),
                ["compose", "build", .. var rest] => Build(workDir!, rest),
                ["compose", "up", .. var rest] => Up(workDir!, rest),
                _ => (0, ""),
            };
        }
        if (onLine is not null)
            foreach (var l in output.Split('\n', StringSplitOptions.RemoveEmptyEntries)) onLine(l);
        return new ProcResult(exit, output, false);
    }

    private static (int, string) NoImage(string what) => (1, $"Error response from daemon: No such image: {what}\n");

    /// <summary>The image a reference, id or repo@digest names on this host.</summary>
    private string? Find(string what)
    {
        if (what.StartsWith("sha256:", StringComparison.Ordinal)) return Present.Contains(what) ? what : null;
        if (what.IndexOf('@') is > 0 and var at) return Known.Values.FirstOrDefault(i => Present.Contains(i.Id) && i.RegistryDigest == what[(at + 1)..])?.Id;
        return Tag(what) is { } id && Present.Contains(id) ? id : null;
    }

    /// <summary>The platform manifest inside an image: the same for two ids with the same content (with and without attestations).</summary>
    private string Manifest(string id) => Containerd ? "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Known[id].Content))) : id;

    private (int, string) TagImage(string from, string to)
    {
        if (Find(from) is not { } id) return NoImage(from);
        if (TagErrors.Contains(Full(to))) return (1, "Error response from daemon: no space left on device\n");
        Tags[Full(to)] = id;
        return (0, "");
    }

    private (int, string) Remove(IEnumerable<string> refs)
    {
        foreach (var r in refs)
            if (Tags.Remove(Full(r), out var id) && !Tags.ContainsValue(id) && Containers.All(c => c.ImageId != id)) Present.Remove(id);
        return (0, "");
    }

    private (int, string) Pull(string what)
    {
        if (PullError is not null) return (1, PullError + "\n");
        if (what.IndexOf('@') is > 0 and var at)
        {
            if (Known.Values.FirstOrDefault(i => i.RegistryDigest == what[(at + 1)..]) is not { } exact) return (1, "manifest unknown\n");
            Present.Add(exact.Id);
            _digestNames.Add(exact.Id);
            return (0, "Status: Downloaded newer image\n");
        }
        if (!Registry.TryGetValue(Full(what), out var id)) return (1, $"pull access denied for {what}\n");
        Present.Add(id);
        Tags[Full(what)] = id;
        return (0, "Status: Downloaded newer image\n");
    }

    private static string DirName(string dir) => Path.GetFileName(dir);
    private static string Ref(string project, Service s) => s.Reference ?? $"{project}-{s.Name}";

    private string Config(string dir)
    {
        var (project, services) = Projects[DirName(dir)];
        var list = new JsonObject();
        foreach (var s in services)
        {
            var o = new JsonObject();
            if (s.Reference is not null) o["image"] = s.Reference;
            if (s.Build is not null) o["build"] = s.Build.DeepClone();
            if (s.NetworkOf is not null) o["network_mode"] = "service:" + s.NetworkOf;
            if (s.RestartsWith is not null) o["depends_on"] = new JsonObject { [s.RestartsWith] = new JsonObject { ["condition"] = "service_started", ["restart"] = true, ["required"] = true } };
            else if (s.NeedsHealthy is not null) o["depends_on"] = new JsonObject { [s.NeedsHealthy] = new JsonObject { ["condition"] = "service_healthy", ["required"] = true } };
            list[s.Name] = o;
        }
        return "time=\"2026-12-23T03:00:00Z\" level=warning msg=\"version is obsolete\"\n" + new JsonObject { ["name"] = project, ["services"] = list }.ToJsonString() + "\n";
    }

    private (int, string) ComposePull(string dir, string[] rest)
    {
        if (PullError is not null) return (1, PullError + "\n");
        var (project, services) = Projects[DirName(dir)];
        var names = rest.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToHashSet();
        foreach (var s in services.Where(s => names.Count == 0 || names.Contains(s.Name)))
        {
            if (s.Build is not null && rest.Contains("--ignore-buildable")) continue;
            var (exit, text) = Pull(Ref(project, s));
            // As compose: an image that is built elsewhere in the project may be missing in the registry.
            if (exit != 0 && !services.Any(o => o.Build is not null && Ref(project, o) == Ref(project, s))) return (exit, text);
        }
        return (0, "");
    }

    private (int, string) Build(string dir, string[] rest)
    {
        var (project, services) = Projects[DirName(dir)];
        var names = rest.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToHashSet();
        foreach (var s in services.Where(s => s.Build is not null && (names.Count == 0 || names.Contains(s.Name))))
        {
            var context = s.Build!["context"]!.GetValue<string>();
            var file = Path.Combine(context, s.Build["dockerfile"]?.GetValue<string>() ?? "Dockerfile");
            if (!context.Contains("://", StringComparison.Ordinal) && s.Build["dockerfile_inline"] is null && !File.Exists(file))
                return (1, $"target {s.Name}: failed to solve: failed to read dockerfile: open Dockerfile: no such file or directory\n");
            if (BuildError is not null) return (17, BuildError + "\n");
            var reference = Full(Ref(project, s));
            if (!Builds.TryGetValue(reference, out var id) || Tags.GetValueOrDefault(reference) == id) continue;
            var old = Tags.GetValueOrDefault(reference);
            Present.Add(id);
            Tags[reference] = id;
            if (Containerd && old is not null && !Tags.ContainsValue(old)) Present.Remove(old);
        }
        return (0, "#1 [internal] load build definition from Dockerfile\n#5 [web 1/2] FROM base\n#5 CACHED\n");
    }

    private (int, string) Up(string dir, string[] rest)
    {
        if (UpError is not null) return (1, UpError + "\n");
        var (project, services) = Projects[DirName(dir)];
        var names = rest.Where(a => !a.StartsWith('-')).ToHashSet();
        var log = "";
        if (names.FirstOrDefault(n => services.All(s => s.Name != n)) is { } unknown) return (1, $"no such service: {unknown}\n");
        var selected = services.Where(s => names.Count == 0 || names.Contains(s.Name)).ToList();
        // As compose: it looks at the images of all selected services first, and only "no such image" is not an error.
        if (selected.Select(s => Ref(project, s)).FirstOrDefault(InspectErrors.ContainsKey) is { } unreadable)
            return (1, $"unable to get image '{unreadable}': {InspectErrors[unreadable]}\n");
        foreach (var s in selected)
        {
            var reference = Ref(project, s);
            if (Find(reference) is not { } id)
            {
                var (exit, text) = Pull(reference);
                if (exit != 0) return (exit, text);
                id = Find(reference)!;
            }
            var mine = Containers.Where(c => c.Dir == dir && c.Service == s.Name).ToList();
            if (mine.Count == 0) mine.Add(new Container { Name = $"{project}-{s.Name}-1", Dir = dir, Service = s.Name, Reference = "", ImageId = "" });
            foreach (var c in mine)
            {
                if (c.ImageId == id && c.Reference == reference)
                {
                    if (c.State is "exited" or "created") c.State = "running";
                    continue;
                }
                Containers.Remove(c);
                Containers.Add(new Container
                {
                    Name = c.Name, Dir = dir, Service = s.Name, Reference = reference, ImageId = id, Restart = s.Restart, Health = s.Health,
                });
                // The new container is there, but it waits for its dependency (one that is not selected does not count).
                if (selected.Any(o => o.Name == s.NeedsHealthy) && Containers.First(o => o.Dir == dir && o.Service == s.NeedsHealthy) is { Health: "unhealthy" } bad)
                {
                    this[c.Name].State = "created";
                    return (1, log + $"dependency failed to start: container {bad.Name} is unhealthy\n");
                }
                log += $" Container {c.Name}  Started\n";
            }
        }
        return (0, log);
    }

    // ---- inspect ----

    private (int, string) Inspect(string format, IEnumerable<string> names)
    {
        var output = "";
        var exit = 0;
        foreach (var n in names)
        {
            if (Containers.FirstOrDefault(c => c.Id == n || c.Name == n) is not { } c)
            {
                (exit, output) = (1, output + $"Error: No such object: {n}\n");
                continue;
            }
            c.Looks++;
            if (Behaviour.TryGetValue(c.ImageId, out var act)) act(c);
            var state = new JsonObject { ["Status"] = c.State, ["ExitCode"] = c.ExitCode, ["StartedAt"] = c.StartedAt, ["Running"] = c.State == "running" };
            if (c.Health is not null) state["Health"] = new JsonObject { ["Status"] = c.Health };
            var labels = new JsonObject
            {
                ["com.docker.compose.service"] = c.Service, ["com.docker.compose.oneoff"] = "False",
                ["com.docker.compose.project.working_dir"] = c.Dir,
            };
            foreach (var (k, v) in Known[c.ImageId].Labels ?? []) labels[k] = v;
            var doc = new JsonObject
            {
                ["Id"] = c.Id, ["Created"] = c.Created, ["Name"] = "/" + c.Name, ["Image"] = c.ImageId, ["RestartCount"] = c.RestartCount, ["State"] = state,
                ["HostConfig"] = new JsonObject { ["RestartPolicy"] = new JsonObject { ["Name"] = c.Restart } },
                ["Config"] = new JsonObject { ["Image"] = c.Reference, ["Labels"] = labels },
            };
            if (Containerd) doc["ImageManifestDescriptor"] = new JsonObject { ["digest"] = Manifest(c.ImageId) };
            var (e, text) = Template.Render(format, doc);
            exit = Math.Max(exit, e);
            output += text + "\n";
        }
        return (exit, output);
    }

    private (int, string) InspectImages(string format, IEnumerable<string> refs)
    {
        var output = "";
        var exit = 0;
        foreach (var r in refs)
        {
            if (InspectErrors.TryGetValue(r, out var error)) return (1, error + "\n");
            if (Find(r) is not { } id)
            {
                (exit, output) = (1, output + NoImage(r).Item2);
                continue;
            }
            var image = Known[id];
            var config = new JsonObject { ["Env"] = new JsonArray("CONTENT=" + image.Content) };
            if (image.Labels is not null) config["Labels"] = JsonSerializer.SerializeToNode(image.Labels);
            var tags = Tags.Where(t => t.Value == id).Select(t => t.Key).ToList();
            var doc = new JsonObject
            {
                ["Id"] = id, ["RepoTags"] = new JsonArray([.. tags.Select(t => JsonValue.Create(t))]), ["Created"] = "2026-12-03T09:59:00Z", ["Config"] = config,
                ["RootFS"] = new JsonObject { ["Type"] = "layers", ["Layers"] = new JsonArray("layers-of-" + image.Content) },
            };
            // containerd: only a name leads to a repo digest; the old store keeps it for every image that was pulled.
            var digest = Containerd ? tags.Count > 0 || _digestNames.Contains(id) ? id : null : image.RegistryDigest;
            var repo = tags.Count > 0 ? ImageRef.Repository(tags[0]) : Registry.Keys.Select(ImageRef.Repository).FirstOrDefault();
            if (Containerd) doc["Descriptor"] = new JsonObject { ["mediaType"] = "application/vnd.oci.image.index.v1+json", ["digest"] = id };
            doc["RepoDigests"] = digest is not null && repo is not null ? new JsonArray($"{repo}@{digest}") : new JsonArray();
            var (e, text) = Template.Render(format, doc);
            exit = Math.Max(exit, e);
            output += text + "\n";
        }
        return (exit, output);
    }

    /// <summary>
    /// "--format" of docker inspect: rendered on the typed answer (missing values are zero values), and when that fails
    /// (field .Id is called ID there, index into a struct) on the raw JSON, where a missing key is an error.
    /// </summary>
    private sealed class Template
    {
        private readonly bool _typed;
        private readonly JsonObject _doc;
        private readonly List<string> _parts;
        private int _at;

        private sealed class Failed(string message) : Exception(message);

        private Template(string format, JsonObject doc, bool typed)
        {
            (_doc, _typed) = (doc, typed);
            _parts = [.. Regex.Split(format, @"(\{\{.*?\}\})").Where(p => p.Length > 0)];
        }

        public static (int, string) Render(string format, JsonObject doc)
        {
            try { return (0, new Template(format, doc, typed: true).Block(doc, true)); }
            catch (Failed) { }
            try { return (0, new Template(format, doc, typed: false).Block(doc, true)); }
            catch (Failed ex) { return (1, "\ntemplate parsing error: " + ex.Message); }
        }

        private string Block(JsonNode? dot, bool active)
        {
            var text = "";
            while (_at < _parts.Count)
            {
                var part = _parts[_at++];
                if (!part.StartsWith("{{", StringComparison.Ordinal))
                {
                    if (active) text += part;
                    continue;
                }
                var code = part[2..^2].Trim();
                if (code is "end" or "else")
                {
                    _at--;
                    return text;
                }
                if (code.StartsWith("if ", StringComparison.Ordinal) || code.StartsWith("with ", StringComparison.Ordinal))
                {
                    var value = active ? Value(code[(code.IndexOf(' ') + 1)..], dot) : null;
                    var yes = value is not null && value.ToString() is not ("" or "false" or "0");
                    var inner = Block(code[0] == 'w' ? value : dot, active && yes);
                    var other = "";
                    if (_parts[_at] == "{{else}}")
                    {
                        _at++;
                        other = Block(dot, active && !yes);
                    }
                    _at++; // {{end}}
                    if (active) text += yes ? inner : other;
                    continue;
                }
                if (!active) continue;
                text += code.StartsWith("json ", StringComparison.Ordinal) ? Value(code[5..], dot)?.ToJsonString() ?? "null" : Value(code, dot)?.ToString() ?? "";
            }
            return text;
        }

        private JsonNode? Value(string code, JsonNode? dot)
        {
            code = code.Trim();
            if (code.StartsWith('(') && code.EndsWith(')')) return Value(code[1..^1], dot);
            if (Regex.Match(code, "^index (.+) \"([^\"]+)\"$") is { Success: true } m)
            {
                if (_typed && m.Groups[1].Value == ".") throw new Failed("can't index item of type v1.Descriptor");
                var map = Value(m.Groups[1].Value, dot) as JsonObject;
                return map is not null && map.TryGetPropertyValue(m.Groups[2].Value, out var v) ? v : _typed ? JsonValue.Create("") : null;
            }
            var node = dot;
            foreach (var name in code.Split('.', StringSplitOptions.RemoveEmptyEntries))
            {
                if (_typed && name == "Id") throw new Failed("can't evaluate field Id in type image.InspectResponse");
                var key = _typed && name == "ID" ? "Id" : name;
                if (node is JsonObject o && o.TryGetPropertyValue(key, out var next)) node = next;
                else if (_typed) return null;
                else throw new Failed($"template: :1:86: executing \"\" at <{code}>: map has no entry for key \"{name}\"");
            }
            return node;
        }
    }
}

/// <summary>Runs update jobs of the agent against a <see cref="FakeDocker"/>.</summary>
internal sealed class UpdateHost : IDisposable
{
    private readonly System.Security.Cryptography.ECDsa _key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);

    public UpdateHost(FakeDocker docker)
    {
        Docker = docker;
        Root = Directory.CreateTempSubdirectory("hc-updates").FullName;
        Stages = Directory.CreateDirectory(Path.Combine(Root, "stages")).FullName;
        Compose = Directory.CreateDirectory(Path.Combine(Root, "compose")).FullName;
        Options = new ImageOptions(Root)
        {
            HealthTimeout = TimeSpan.FromSeconds(1), ComposeHealthTimeout = TimeSpan.FromSeconds(1), PollInterval = TimeSpan.FromMilliseconds(15),
            StablePeriod = TimeSpan.FromMilliseconds(100),
        };
        Jobs = new JobManager(NullLogger<JobManager>.Instance);
        var inventory = new HostInventory(new AgentState(new AgentConfig { StagesRoot = Stages, ComposeRoot = Compose }, _key), docker);
        Images = new ImageOperations(inventory, docker, Jobs, Options);
        Projects = new ComposeOperations(inventory, Images, docker, Jobs, Options);
    }

    public FakeDocker Docker { get; }
    public string Root { get; }
    public string Stages { get; }
    public string Compose { get; }
    public ImageOptions Options { get; }
    public JobManager Jobs { get; }
    public ImageOperations Images { get; }
    public ComposeOperations Projects { get; }

    public void Dispose()
    {
        _key.Dispose();
        Directory.Delete(Root, recursive: true);
    }

    /// <summary>A stage with a running container of this image.</summary>
    public UnitDef Stage(string name, string reference, string imageId, string? asksFor = null)
    {
        var dir = Path.Combine(Stages, name);
        Docker.Project(dir, new FakeDocker.Service { Name = "web", Reference = asksFor ?? reference, Health = "healthy" }, new FakeDocker.Service { Name = "db", Reference = "mariadb:11" });
        File.WriteAllText(Path.Combine(dir, "docker-compose.yml"), "");
        Docker.Run(dir, "web", reference, imageId, "web_" + name).Health = "healthy";
        return new UnitDef(UnitKinds.Dockerweb, name, dir, $"dockerweb@{name}", "web_" + name, new Dictionary<string, string>(), "dev", null);
    }

    public string ComposeDir(string name) => Path.Combine(Compose, name);

    public UnitDef Project(string name) => new(UnitKinds.Compose, name, ComposeDir(name), $"docker-compose@{name}", null, new Dictionary<string, string>(), null, null);

    public async Task<JobInfo> WaitAsync(JobInfo job)
    {
        for (var i = 0; i < 1500 && Jobs.Get(job.Id)!.State == JobStates.Running; i++) await Task.Delay(20);
        var done = Jobs.Get(job.Id)!;
        Assert.NotEqual(JobStates.Running, done.State);
        return done;
    }

    /// <summary>
    /// Starts the second job while the first (of unit <paramref name="unit"/>) stands in the middle of its update, before
    /// its first "compose up", and lets that go on once the second one waits for it.
    /// </summary>
    public async Task OverlapAsync(string unit, Func<JobInfo> first, Func<JobInfo> second)
    {
        var (reached, goOn) = (new TaskCompletionSource(), new TaskCompletionSource());
        Docker.Delay = line =>
        {
            if (!line.Contains("compose up", StringComparison.Ordinal) || !line.EndsWith("@" + unit, StringComparison.Ordinal)) return Task.CompletedTask;
            reached.TrySetResult();
            return goOn.Task;
        };
        var a = first();
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var b = second();
        for (var i = 0; i < 100 && !Jobs.Get(b.Id)!.Output.Contains("waiting for another update", StringComparison.Ordinal); i++) await Task.Delay(20);
        var waited = Jobs.Get(b.Id)!.Output.Contains("waiting for another update", StringComparison.Ordinal);
        goOn.SetResult();
        await WaitAsync(a);
        await WaitAsync(b);
        Assert.True(waited, "the second job did not wait for the first one");
    }

    public async Task<(ImageUpdateOutcome Outcome, JobInfo Job)> UpdateStageAsync(UnitDef stage, ImageUpdateRequest? order = null)
    {
        var job = await WaitAsync(Images.Update(stage, order)!);
        return (HostControl.Hub.Services.ImageService.OutcomeOf(job), job);
    }

    public async Task<(ComposeUpdateOutcome Outcome, JobInfo Job)> UpdateProjectAsync(UnitDef project, bool apply = true, string[]? hold = null, string[]? holdReferences = null)
    {
        var job = await WaitAsync(Projects.Update(project, apply, hold, holdReferences)!);
        return (HostControl.Hub.Services.ComposeService.OutcomeOf(job), job);
    }
}
