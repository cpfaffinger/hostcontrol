using System.Net;
using System.Runtime.InteropServices;
using HostControl.Agent;
using HostControl.Protocol;

return args.FirstOrDefault() switch
{
    null or "serve" => await Serve(args.Skip(1).ToArray()),
    "enroll" => await Enroll.RunAsync(args.Skip(1).ToArray()),
    "identity" => Enroll.PrintIdentity(args.Skip(1).ToArray()),
    "version" or "--version" => PrintVersion(),
    _ => Usage(),
};

static int PrintVersion()
{
    var revision = ProtocolInfo.Revision is { } r ? "+" + r : "";
    Console.WriteLine($"hostcontrol-agent {ProtocolInfo.ProductVersion}{revision} (api {ProtocolInfo.ApiVersion}, {RuntimeInformation.RuntimeIdentifier})");
    return 0;
}

static int Usage()
{
    Console.Error.WriteLine("""
        usage: hostcontrol-agent [serve]                      run the agent (config in $HOSTCONTROL_AGENT_DIR or /etc/hostcontrol-agent)
               hostcontrol-agent enroll --hub URL --token T   register this host with a hub (token also from $HOSTCONTROL_ENROLL_TOKEN)
               hostcontrol-agent identity [--dir DIR]         print the stored registration as KEY=VALUE lines (exit 1: not enrolled)
               hostcontrol-agent version
        """);
    return 2;
}

static async Task<int> Serve(string[] args)
{
    // First of all: whatever else fails in a program that was just installed by an update counts against it.
    var selfUpdate = new SelfUpdateOptions();
    var trial = new UpdateTrial(selfUpdate.BinaryPath);
    if (!trial.Begin(Console.Error.WriteLine)) return 1; // systemd starts the previous program

    var dir = AgentConfig.DefaultDir;
    var config = AgentConfig.Load(dir);
    // Never make up a key here: the hub only trusts the one it pinned at enrollment.
    var key = AgentConfig.LoadKey(dir);
    if (config is null || key is null || string.IsNullOrEmpty(config.ServerId) || config.HubPublicKeysPem.Count == 0)
    {
        Console.Error.WriteLine($"not enrolled: {AgentConfig.ConfigPath(dir)} or {AgentConfig.KeyPath(dir)} is missing or incomplete - run 'hostcontrol-agent enroll' first");
        return 1;
    }
    var state = new AgentState(config, key);

    var app = AgentHost.Build(state, new ProcessRunner(), args, selfUpdate: selfUpdate, monitor: new MonitorOptions(dir), images: new ImageOptions(dir), trial: trial);
    app.Logger.LogInformation("hostcontrol-agent {Version} ({Revision}) for server {Name} ({Id}) listening on {Listen}",
        ProtocolInfo.ProductVersion, ProtocolInfo.Revision ?? "local build", config.Name, config.ServerId, config.Listen);
    await app.RunAsync();
    return 0;
}

namespace HostControl.Agent
{
    public static class AgentHost
    {
        /// <summary>Builds the agent web app; the listen address comes from the config unless <paramref name="listenOverride"/> is given (tests).</summary>
        public static WebApplication Build(AgentState state, IProcessRunner runner, string[] args, string? listenOverride = null,
            SelfUpdateOptions? selfUpdate = null, MonitorOptions? monitor = null, ImageOptions? images = null, UpdateTrial? trial = null)
        {
            // systemd starts the agent in "/". Watching appsettings.json there makes .NET put an inotify watch on
            // every directory of the host (all root watches on a web server with many sites), so the content root
            // is the program's own directory and the agent never reloads its configuration from files.
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                Args = [.. args, "--hostBuilder:reloadConfigOnChange=false"],
                ContentRootPath = AppContext.BaseDirectory,
            });
            builder.Logging.AddSimpleConsole(o =>
            {
                o.SingleLine = true;
                o.TimestampFormat = null; // journald adds the time
            });
            // Not five journal lines per request; rejected requests and failures are logged by the agent itself.
            builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
            builder.WebHost.ConfigureKestrel(k =>
            {
                k.Limits.MaxRequestBodySize = 1024 * 1024;
                k.AddServerHeader = false;
            });
            builder.WebHost.UseUrls(listenOverride ?? $"http://{state.Config.Listen}");
            builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, ProtocolJson.Default));
            builder.Services.AddSingleton(state);
            builder.Services.AddSingleton<NonceCache>();
            // Registered services start before the server listens (the web host's own service starts last);
            // Agent_accepts_connections_only_after_its_start_second checks this by watching the port.
            builder.Services.AddHostedService<StartSecondGate>();
            builder.Services.AddSingleton(runner);
            builder.Services.AddSingleton<HostInventory>();
            builder.Services.AddSingleton(sp => new JobManager(sp.GetRequiredService<ILogger<JobManager>>(), JobManager.RunningPath(sp.GetRequiredService<MonitorOptions>().Dir)));
            builder.Services.AddSingleton<UnitOperations>();
            selfUpdate ??= new SelfUpdateOptions();
            trial ??= new UpdateTrial(selfUpdate.BinaryPath);
            builder.Services.AddSingleton(selfUpdate);
            builder.Services.AddSingleton(trial);
            builder.Services.AddSingleton<SelfUpdater>();
            // Without options (tests) the monitor keeps its files in a temporary directory, never in the real config directory.
            builder.Services.AddSingleton(monitor ?? new MonitorOptions(Directory.CreateTempSubdirectory("hostcontrol-monitor").FullName));
            builder.Services.AddSingleton<UnitMonitor>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<UnitMonitor>());
            builder.Services.AddSingleton<LegacyMonitor>();
            // Without options (tests) nothing of the host's own updater is touched: the paths point into a temporary directory.
            builder.Services.AddSingleton(images ?? TestImageOptions());
            builder.Services.AddSingleton<ImageOperations>();
            builder.Services.AddSingleton<LegacyImageUpdater>();
            builder.Services.AddSingleton<ComposeOperations>();
            builder.Services.AddSingleton<LegacyComposeUpdater>();

            var app = builder.Build();
            app.UseMiddleware<SignatureMiddleware>();
            AgentApi.Map(app);
            app.Lifetime.ApplicationStarted.Register(() => _ = Task.Delay(selfUpdate.TrialTime, app.Lifetime.ApplicationStopping)
                .ContinueWith(_ => trial.Confirm(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default));
            return app;
        }

        private static ImageOptions TestImageOptions()
        {
            var dir = Directory.CreateTempSubdirectory("hostcontrol-images").FullName;
            return new ImageOptions(dir)
            {
                HousekeepingConfig = Path.Combine(dir, "docker-housekeeping.conf"),
                UpdaterScript = Path.Combine(dir, "dockerweb-update"),
                HousekeepingScript = Path.Combine(dir, "docker-housekeeping"),
            };
        }
    }

    public static class AgentApi
    {
        private static IResult Error(string message, int status) =>
            Results.Json(new ErrorResult(message), ProtocolJson.Default.ErrorResult, statusCode: status);

        private static IResult Busy() => Error("another job for this unit is still running, or the agent is restarting after an update", StatusCodes.Status409Conflict);

        public static void Map(WebApplication app)
        {
            // Unsigned liveness probe for the install script and monitoring; reveals nothing.
            app.MapGet("/healthz", () => Results.Text("ok"));

            var v1 = app.MapGroup("/v1");

            v1.MapGet("/info", async (AgentState state, IProcessRunner runner, SelfUpdater updater, CancellationToken ct) =>
            {
                var docker = await runner.RunAsync("docker", ["version", "-f", "{{.Server.Version}}"], TimeSpan.FromSeconds(10), ct: ct);
                // "/" on the hosts; the drive of the program when the tests run on Windows.
                var drive = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(AppContext.BaseDirectory)! : "/");
                return Results.Json(new AgentInfo(state.Config.ServerId, Dns.GetHostName(), ProtocolInfo.ProductVersion, ProtocolInfo.ApiVersion,
                    RuntimeInformation.OSDescription, RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
                    docker.Ok ? docker.Output.Trim() : null, drive.TotalSize, drive.AvailableFreeSpace, DateTimeOffset.UtcNow,
                    ProtocolInfo.Revision, updater.CurrentSha256),
                    ProtocolJson.Default.AgentInfo);
            });

            v1.MapGet("/units", async (HostInventory inv, CancellationToken ct) =>
                Results.Json(await inv.ListAsync(ct), ProtocolJson.Default.ListUnitSummary));

            v1.MapGet("/units/{kind}/{name}", async (string kind, string name, HostInventory inv, CancellationToken ct) =>
                await inv.DetailAsync(kind, name, ct) is { } detail
                    ? Results.Json(detail, ProtocolJson.Default.UnitDetail)
                    : Error("unit not found", StatusCodes.Status404NotFound));

            v1.MapGet("/units/{kind}/{name}/logs", async (string kind, string name, int? tail, HostInventory inv, UnitOperations ops, CancellationToken ct) =>
            {
                if (inv.Find(kind, name) is not { } unit) return Error("unit not found", StatusCodes.Status404NotFound);
                if (await TakenByTwinAsync(unit, inv, ct) is { } taken) return taken;
                var t = tail ?? 300;
                return Results.Json(new LogResult(kind, name, t, await ops.LogsAsync(unit, t, ct)), ProtocolJson.Default.LogResult);
            });

            v1.MapPost("/units/{kind}/{name}/{action}", async (string kind, string name, string action, HttpRequest req, HostInventory inv, UnitOperations ops,
                ImageOperations images, CancellationToken ct) =>
            {
                if (inv.Find(kind, name) is not { } unit) return Error("unit not found", StatusCodes.Status404NotFound);
                if (action is not ("start" or "stop" or "restart" or "image-update")) return Error("unknown action", StatusCodes.Status404NotFound);
                if (await Refused(unit, action, req) is { } refused) return refused;
                // Stopping only touches the project of the unit's own directory.
                if (action != "stop" && await TakenByTwinAsync(unit, inv, ct) is { } taken) return taken;
                ImageUpdateRequest? order = null;
                if (action == "image-update" && req.Body is MemoryStream { Length: > 0 } buffered)
                {
                    buffered.Position = 0; // Refused may have read it
                    try { order = await System.Text.Json.JsonSerializer.DeserializeAsync(buffered, ProtocolJson.Default.ImageUpdateRequest); }
                    catch (System.Text.Json.JsonException) { return Error("invalid request body", StatusCodes.Status400BadRequest); }
                }
                var job = action == "image-update" ? images.Update(unit, order) : ops.Lifecycle(unit, action);
                return job is not null ? Results.Json(job, ProtocolJson.Default.JobInfo, statusCode: 202) : Busy();
            });

            // The images of the dockerweb stages and the host's old updater (see ImageOperations, LegacyImageUpdater).
            v1.MapGet("/images", async (ImageOperations images, LegacyImageUpdater legacy, CancellationToken ct) =>
                Results.Json(new ImagesStatus(await images.StagesAsync(ct), await legacy.ReadAsync(ct)), ProtocolJson.Default.ImagesStatus));

            v1.MapPost("/images/legacy/{action}", async (string action, LegacyImageUpdater legacy, CancellationToken ct) =>
            {
                if (action is not ("disable" or "enable")) return Error("unknown action", StatusCodes.Status404NotFound);
                var (ok, text) = await legacy.SetAsync(action == "enable", ct);
                return ok ? Results.Json(new ErrorResult(text), ProtocolJson.Default.ErrorResult) : Error(text, StatusCodes.Status500InternalServerError);
            });

            // Updates of the compose projects and docker-housekeeping's compose phase (see ComposeOperations, LegacyComposeUpdater).
            v1.MapGet("/compose", async (ComposeOperations compose, LegacyComposeUpdater legacy, CancellationToken ct) =>
                Results.Json(new ComposeStatus(await compose.ProjectsAsync(ct), await legacy.ReadAsync(ct)), ProtocolJson.Default.ComposeStatus));

            v1.MapPost("/compose/legacy/{action}", async (string action, LegacyComposeUpdater legacy, CancellationToken ct) =>
            {
                if (action is not ("disable" or "enable")) return Error("unknown action", StatusCodes.Status404NotFound);
                var (ok, text) = await legacy.SetAsync(action == "enable", ct);
                return ok ? Results.Json(new ErrorResult(text), ProtocolJson.Default.ErrorResult) : Error(text, StatusCodes.Status500InternalServerError);
            });

            v1.MapPost("/units/{kind}/{name}/compose-update", async (string kind, string name, HttpRequest req, HostInventory inv, ComposeOperations compose) =>
            {
                if (inv.Find(kind, name) is not { } unit) return Error("unit not found", StatusCodes.Status404NotFound);
                if (!Policy.AllowedActions(unit).Contains("compose-update")) return Error($"'compose-update' is not allowed for {unit.Key}", StatusCodes.Status403Forbidden);
                ComposeUpdateRequest? body = null;
                if (req.Body is MemoryStream { Length: > 0 } || req.ContentLength > 0)
                {
                    try { body = await req.ReadFromJsonAsync(ProtocolJson.Default.ComposeUpdateRequest); }
                    catch (System.Text.Json.JsonException) { return Error("invalid request body", StatusCodes.Status400BadRequest); }
                }
                if (Policy.NeedsConfirmation(unit, "compose-update") && body?.Confirm != unit.Name)
                    return Error($"'compose-update' on {unit.Key} needs the unit name as confirmation", StatusCodes.Status428PreconditionRequired);
                var job = compose.Update(unit, body?.Apply ?? true, body?.Hold, body?.HoldReferences);
                return job is not null ? Results.Json(job, ProtocolJson.Default.JobInfo, statusCode: 202) : Busy();
            });

            v1.MapPost("/units/{kind}/{name}/backups/{slot:int}/{action}", async (string kind, string name, int slot, string action, HttpRequest req, HostInventory inv, UnitOperations ops, CancellationToken ct) =>
            {
                if (inv.Find(kind, name) is not { } unit) return Error("unit not found", StatusCodes.Status404NotFound);
                if (slot is < 0 or > 9) return Error("backup slot must be 0-9", StatusCodes.Status400BadRequest);
                var op = action switch { "save" => "backup-save", "restore" => "backup-restore", _ => null };
                if (op is null) return Error("unknown action", StatusCodes.Status404NotFound);
                if (await Refused(unit, op, req) is { } refused) return refused;
                if (await TakenByTwinAsync(unit, inv, ct) is { } taken) return taken;
                var (body, unreadable) = await ReadActionAsync(req);
                if (unreadable is not null) return unreadable;
                var (job, slotUsed) = op == "backup-save" ? ops.BackupSave(unit, slot, overwrite: body?.Overwrite ?? true) : (ops.BackupRestore(unit, slot), false);
                if (slotUsed) return Error($"backup slot {slot} of {unit.Key} already holds a backup - nothing was saved", StatusCodes.Status409Conflict);
                return job is not null ? Results.Json(job, ProtocolJson.Default.JobInfo, statusCode: 202) : Busy();
            });

            v1.MapDelete("/units/{kind}/{name}/backups/{slot:int}", async (string kind, string name, int slot, HttpRequest req, HostInventory inv, JobManager jobs, AgentState state,
                ILogger<JobManager> log) =>
            {
                if (inv.Find(kind, name) is not { } unit) return Error("unit not found", StatusCodes.Status404NotFound);
                if (slot is < 0 or > 9) return Error("backup slot must be 0-9", StatusCodes.Status400BadRequest);
                if (await Refused(unit, "backup-delete", req) is { } refused) return refused;
                // A save or restore of this stage may be reading or writing exactly these files; none may start meanwhile.
                if (jobs.Reserve(unit, $"backup-delete {slot}") is not { } reserved) return Busy();
                var deletion = Task.Run(() => { using (reserved) return UnitOperations.BackupDelete(unit, slot); });
                // A webroot with very many files takes longer than the hub waits for an answer; the stage stays busy meanwhile.
                if (await Task.WhenAny(deletion, Task.Delay(state.QueryBudget)) == deletion) return Results.Json(new ErrorResult(await deletion), ProtocolJson.Default.ErrorResult);
                _ = deletion.ContinueWith(d => log.LogWarning("backup slot {Slot} of {Unit} not deleted: {Error}", slot, unit.Key, d.Exception!.InnerException!.Message),
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                return Results.Json(new ErrorResult($"slot {slot} is still being deleted (many files)"), ProtocolJson.Default.ErrorResult);
            });

            // The hub orders the agent to replace itself with the program the hub ships (see SelfUpdater).
            v1.MapPost("/agent/update", async (HttpRequest req, SelfUpdater updater) =>
            {
                UpdateRequest? body;
                try { body = await req.ReadFromJsonAsync(ProtocolJson.Default.UpdateRequest); }
                catch (System.Text.Json.JsonException) { return Error("invalid request body", StatusCodes.Status400BadRequest); }
                var (job, status, error) = updater.Start(body);
                return job is not null ? Results.Json(job, ProtocolJson.Default.JobInfo, statusCode: status) : Error(error!, status);
            });

            // The monitor runs on the host itself (see UnitMonitor); the hub reads and changes its settings here.
            v1.MapGet("/monitor", async (UnitMonitor monitor, LegacyMonitor legacy, CancellationToken ct) =>
                Results.Json(monitor.Status(await legacy.ReadAsync(ct)), ProtocolJson.Default.MonitorStatus));

            v1.MapPut("/monitor", async (HttpRequest req, UnitMonitor monitor, LegacyMonitor legacy, CancellationToken ct) =>
            {
                MonitorSettings? body;
                try { body = await req.ReadFromJsonAsync(ProtocolJson.Default.MonitorSettings, ct); }
                catch (System.Text.Json.JsonException) { return Error("invalid request body", StatusCodes.Status400BadRequest); }
                var (settings, error) = UnitMonitor.Normalize(body);
                if (settings is null) return Error(error!, StatusCodes.Status400BadRequest);
                monitor.Apply(settings);
                return Results.Json(monitor.Status(await legacy.ReadAsync(ct)), ProtocolJson.Default.MonitorStatus);
            });

            v1.MapPost("/monitor/test-mail", async (HttpRequest req, UnitMonitor monitor, AgentState state, CancellationToken ct) =>
            {
                MailTestRequest? body = null;
                if (req.Body is MemoryStream { Length: > 0 } || req.ContentLength > 0)
                {
                    try { body = await req.ReadFromJsonAsync(ProtocolJson.Default.MailTestRequest, ct); }
                    catch (System.Text.Json.JsonException) { return Error("invalid request body", StatusCodes.Status400BadRequest); }
                }
                var to = string.IsNullOrWhiteSpace(body?.To) ? monitor.Settings.MailTo ?? [] : [body!.To!.Trim()];
                if (to.Count == 0) return Error("no recipient: set mailTo first or pass one", StatusCodes.Status400BadRequest);
                var (ok, err) = await monitor.SendMailAsync(monitor.Settings, to, $"[HostControl] {state.Config.Name}: Testmail der Überwachung",
                    $"Diese Testmail hat der HostControl-Agent auf {state.Config.Name} ({Dns.GetHostName()}) über das lokale sendmail verschickt.\n" +
                    "So kommen auch die Meldungen der Überwachung an.", null, ct);
                return ok ? Results.Json(new ErrorResult("sent to " + string.Join(", ", to)), ProtocolJson.Default.ErrorResult) : Error(err!, StatusCodes.Status502BadGateway);
            });

            v1.MapPost("/monitor/legacy/{action}", async (string action, LegacyMonitor legacy, CancellationToken ct) =>
            {
                if (action is not ("disable" or "enable")) return Error("unknown action", StatusCodes.Status404NotFound);
                var (ok, text) = await legacy.SetCronAsync(action == "enable", ct);
                return ok ? Results.Json(new ErrorResult(text), ProtocolJson.Default.ErrorResult) : Error(text, StatusCodes.Status500InternalServerError);
            });

            v1.MapGet("/jobs/{id}", (string id, JobManager jobs) =>
                jobs.Get(id) is { } job ? Results.Json(job, ProtocolJson.Default.JobInfo) : Error("job not found", StatusCodes.Status404NotFound));
        }

        /// <summary>The optional body of an action, or the answer to one that is no JSON of this kind.</summary>
        private static async Task<(ActionRequest? Body, IResult? Unreadable)> ReadActionAsync(HttpRequest req)
        {
            // The signature middleware has buffered the body: it can be read more than once, and its length is known even
            // when a proxy has dropped the Content-Length.
            if (req.Body is not MemoryStream { Length: > 0 } buffered) return (null, null);
            buffered.Position = 0;
            try { return (await System.Text.Json.JsonSerializer.DeserializeAsync(buffered, ProtocolJson.Default.ActionRequest), null); }
            catch (System.Text.Json.JsonException) { return (null, Error("invalid request body", StatusCodes.Status400BadRequest)); }
        }

        /// <summary>The answer when the stage's container is that of another stage with the same STAGENAME: the action would hit that one.</summary>
        private static async Task<IResult?> TakenByTwinAsync(UnitDef unit, HostInventory inv, CancellationToken ct) =>
            unit.Twins.Count > 0 && HostInventory.TakenByTwin(unit, await inv.ContainersAsync(ct)) is { } why ? Error(why, StatusCodes.Status409Conflict) : null;

        /// <summary>Applies the agent's own policy; returns an error result when the action is not allowed.</summary>
        private static async Task<IResult?> Refused(UnitDef unit, string action, HttpRequest req)
        {
            if (!Policy.AllowedActions(unit).Contains(action))
                return Error($"'{action}' is not allowed for {unit.Key}" + (unit.IsProduction ? " (production)" : ""), StatusCodes.Status403Forbidden);
            if (!Policy.NeedsConfirmation(unit, action)) return null;
            var (body, unreadable) = await ReadActionAsync(req);
            if (unreadable is not null) return unreadable;
            return body?.Confirm == unit.Name ? null : Error($"'{action}' on {unit.Key} needs the unit name as confirmation", StatusCodes.Status428PreconditionRequired);
        }
    }
}
