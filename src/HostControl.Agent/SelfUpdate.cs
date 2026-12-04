using System.Runtime.InteropServices;
using System.Security.Cryptography;
using HostControl.Protocol;

namespace HostControl.Agent;

/// <summary>What the self-update needs from its surroundings (replaced in tests).</summary>
public sealed class SelfUpdateOptions
{
    /// <summary>The running agent program; this file gets replaced.</summary>
    public string BinaryPath { get; init; } = Environment.ProcessPath ?? "";

    /// <summary>
    /// True when a service manager starts the agent again after it exits. systemd sets INVOCATION_ID for its
    /// services; without it an update would simply end the agent.
    /// </summary>
    public bool Supervised { get; init; } = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("INVOCATION_ID"));

    /// <summary>Runtime the hub is asked for (linux-x64, linux-arm64); null on anything else.</summary>
    public string? RuntimeId { get; init; } = RuntimeInformation.OSArchitecture switch
    {
        Architecture.X64 => "linux-x64",
        Architecture.Arm64 => "linux-arm64",
        _ => null,
    };

    public Func<HttpMessageHandler>? HttpHandler { get; init; }

    /// <summary>Ends the process so the service manager starts the new program. Null: stop the host.</summary>
    public Action? Restart { get; init; }

    /// <summary>Time between "installed" and the restart, so the hub can still read the finished job.</summary>
    public TimeSpan RestartDelay { get; init; } = TimeSpan.FromSeconds(3);
}

/// <summary>
/// Replaces the agent program on the hub's order. The order is a signed request that names the SHA-256 of the
/// new program; the agent downloads it from its hub, installs it only if the hash matches, and exits so that
/// systemd (Restart=always) starts the new one. Nothing is replaced while unit jobs are running, because the
/// restart would kill their processes.
/// </summary>
public sealed class SelfUpdater(
    AgentState state,
    JobManager jobs,
    IProcessRunner runner,
    IHostApplicationLifetime lifetime,
    SelfUpdateOptions options,
    ILogger<SelfUpdater> log)
{
    private const long MaxBinaryBytes = 300L * 1024 * 1024;

    /// <summary>The agent itself as the owner of the update job (one update at a time).</summary>
    public static readonly UnitDef Self = new("agent", "self", "/", "hostcontrol-agent", null, new Dictionary<string, string>(), null, null);

    private readonly Lazy<string?> _currentSha256 = new(() =>
    {
        try
        {
            if (!File.Exists(options.BinaryPath)) return null;
            using var stream = File.OpenRead(options.BinaryPath);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    });

    /// <summary>SHA-256 (hex) of the program this process was started from.</summary>
    public string? CurrentSha256 => _currentSha256.Value;

    public static bool IsSha256(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    /// <summary>Starts the update job, or says why not (HTTP status and message).</summary>
    public (JobInfo? Job, int Status, string? Error) Start(UpdateRequest? request)
    {
        var sha = request?.Sha256?.Trim().ToLowerInvariant();
        if (!IsSha256(sha)) return (null, StatusCodes.Status400BadRequest, "sha256 must be 64 hex characters");
        if (sha == CurrentSha256) return (null, StatusCodes.Status409Conflict, "the agent already runs this build");
        if (!state.Config.SelfUpdate)
            return (null, StatusCodes.Status409Conflict, "updates from the hub are switched off on this host (selfUpdate in agent.json)");
        if (options.RuntimeId is null || options.BinaryPath.Length == 0)
            return (null, StatusCodes.Status409Conflict, "self-update is not supported on this platform");
        if (!options.Supervised)
            return (null, StatusCodes.Status409Conflict, "the agent is not run by a service manager that would restart it - update it by hand");
        if (string.IsNullOrEmpty(state.Config.HubUrl))
            return (null, StatusCodes.Status409Conflict, "the agent does not know its hub - enroll it again");
        if (jobs.RunningUnits(Self) is { Count: > 0 } busy)
            return (null, StatusCodes.Status409Conflict, "jobs are running (" + string.Join(", ", busy) + ") - the update would abort them");

        var job = jobs.Start(Self, "update", (append, ct) => RunAsync(sha!, append, ct));
        return job is not null ? (job, StatusCodes.Status202Accepted, null) : (null, StatusCodes.Status409Conflict, "an update is already running");
    }

    private async Task<int> RunAsync(string expected, Action<string> append, CancellationToken ct)
    {
        var url = $"{state.Config.HubUrl.TrimEnd('/')}/install/agent/{options.RuntimeId}";
        var temp = options.BinaryPath + ".update";
        try
        {
            append($"[hostcontrol] downloading {url}");
            var actual = await DownloadAsync(url, temp, ct);
            if (actual != expected)
            {
                append($"[hostcontrol] checksum mismatch: the hub ordered {expected}, the download is {actual} - nothing installed");
                return 1;
            }

            // Must start on this machine (right architecture, complete file) before it replaces the running one.
            var check = await runner.RunAsync(temp, ["version"], TimeSpan.FromSeconds(30), ct: ct);
            if (!check.Ok || !check.Output.Contains("hostcontrol-agent", StringComparison.Ordinal))
            {
                append("[hostcontrol] the new program does not start here - nothing installed: " + check.Output.Trim());
                return 1;
            }
            append("[hostcontrol] verified: " + check.Output.Trim());

            // From here on no new job may start: the restart would take it down with the agent.
            if (!jobs.TryClose(Self))
            {
                append("[hostcontrol] a job has started in the meantime - nothing installed, the hub will try again");
                return 1;
            }
            try
            {
                File.Move(temp, options.BinaryPath, overwrite: true);
            }
            catch
            {
                // No restart is coming: without this every later start, stop or backup would be refused as busy.
                jobs.Reopen();
                throw;
            }
            append($"[hostcontrol] installed {options.BinaryPath}, restarting");
            log.LogInformation("updated to build {Sha}, restarting", expected);

            var restart = options.Restart ?? lifetime.StopApplication;
            _ = Task.Delay(options.RestartDelay, CancellationToken.None).ContinueWith(_ => restart(), TaskScheduler.Default);
            return 0;
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { /* nothing to clean up */ }
        }
    }

    /// <summary>Downloads to <paramref name="path"/> (mode 755) and returns the SHA-256 (hex) of what was written.</summary>
    private async Task<string> DownloadAsync(string url, string path, CancellationToken ct)
    {
        using var http = options.HttpHandler is { } handler ? new HttpClient(handler()) : new HttpClient();
        http.Timeout = TimeSpan.FromMinutes(10);
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"hostcontrol-agent/{ProtocolInfo.ProductVersion}");
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"the hub answers {(int)response.StatusCode} for {url}");

        File.Delete(path);
        var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                                         | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var file = new FileStream(path, fileOptions))
        await using (var body = await response.Content.ReadAsStreamAsync(ct))
        {
            var buffer = new byte[128 * 1024];
            long total = 0;
            int read;
            while ((read = await body.ReadAsync(buffer, ct)) > 0)
            {
                total += read;
                if (total > MaxBinaryBytes) throw new InvalidOperationException("the download is larger than an agent program can be");
                hash.AppendData(buffer, 0, read);
                await file.WriteAsync(buffer.AsMemory(0, read), ct);
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
}
