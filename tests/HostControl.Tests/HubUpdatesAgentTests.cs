using System.Security.Cryptography;
using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace HostControl.Tests;

/// <summary>Which agents get the build a new hub ships, and when (the update itself: <see cref="AgentUpdateTests"/>).</summary>
public sealed class HubUpdatesAgentTests : HubUpdatesWorld
{
    private readonly string _shipped;
    // An agent is not coming back in this test: do not wait long for it.
    private bool _dies;

    public HubUpdatesAgentTests()
    {
        var program = RandomNumberGenerator.GetBytes(512);
        _shipped = Convert.ToHexStringLower(SHA256.HashData(program));
        foreach (var runtime in AgentBinaries.Runtimes)
        {
            Directory.CreateDirectory(Path.Combine(_root, "shipped", runtime));
            File.WriteAllBytes(Path.Combine(_root, "shipped", runtime, "hostcontrol-agent"), program);
        }
        // The waiting time has a test of its own.
        Configure = o => o.AgentProductionUpdateDelayMinutes = 0;
    }

    /// <summary>A hub that has run long enough for production to follow.</summary>
    private async Task<(ServiceProvider Hub, AgentUpdater Updater, AgentAutoUpdateService Auto)> StartAsync(params Server[] servers)
    {
        var hub = await HubAsync(ClosedWindow(), servers);
        var updater = hub.GetRequiredService<AgentUpdater>();
        updater.PollInterval = TimeSpan.FromMilliseconds(5);
        updater.UpdateTimeout = TimeSpan.FromSeconds(_dies ? 1 : 20);
        var auto = hub.GetRequiredService<AgentAutoUpdateService>();
        auto.Started = DateTimeOffset.UtcNow.AddDays(-1);
        return (hub, updater, auto);
    }

    /// <summary>The program passes its check and dies at the start: the agent does not come back.</summary>
    private static (int, string) Dies(FakeAgent agent, string sha)
    {
        agent.Down = true;
        return (0, "");
    }

    [Fact]
    public async Task Build_that_kills_the_other_agent_never_reaches_production()
    {
        _dies = true;
        Agent(_dev).OnProgram = Dies;
        var (_, updater, auto) = await StartAsync(_dev, _prd);
        for (var round = 0; round < 3; round++)
        {
            await auto.RunOnceAsync(update: true, default);
            Assert.Empty(Agent(_prd).Orders);
            Assert.Equal(AgentBuildState.Outdated, updater.StatusOf(_prd.Id)!.State);
            Assert.Contains("für Produktion zurückgehalten, weil das Update auf dev1 fehlgeschlagen ist", updater.StatusOf(_prd.Id)!.Text);
        }
        Assert.Equal(AgentBuildState.Unreachable, updater.StatusOf(_dev.Id)!.State);

        // Nor after a restart of the hub, which knows only the audit log.
        var (_, again, later) = await StartAsync(_dev, _prd);
        await later.RunOnceAsync(update: true, default);
        Assert.Empty(Agent(_prd).Orders);
        Assert.Contains("auf dev1 fehlgeschlagen", again.StatusOf(_prd.Id)!.Text);

        // Also when the agent is back with its old program, until a person tries again.
        Agent(_dev).Down = false;
        Agent(_dev).OnProgram = (agent, sha) =>
        {
            agent.Build = sha;
            return (0, "");
        };
        await later.RunOnceAsync(update: true, default);
        Assert.Single(Agent(_dev).Orders);
        Assert.Empty(Agent(_prd).Orders);
        Assert.Equal(AgentBuildState.Current, (await again.CheckAsync(_dev.Id, update: true, retryFailed: true, "cp", default)).State);
        await later.RunOnceAsync(update: true, default);
        Assert.Equal(_shipped, Agent(_prd).Build);
    }

    [Fact]
    public async Task Production_waits_until_the_build_runs_on_another_server()
    {
        Agent(_dev).Down = true; // e.g. the host is switched off
        var (_, updater, auto) = await StartAsync(_dev, _prd);
        await auto.RunOnceAsync(update: true, default);
        Assert.Empty(Agent(_prd).Orders);
        Assert.Contains("wartet, bis dieser Build auf einem Server ohne Produktion läuft (dev1)", updater.StatusOf(_prd.Id)!.Text);

        // By hand it goes at any time.
        Assert.Equal(AgentBuildState.Current, (await updater.CheckAsync(_prd.Id, update: true, retryFailed: true, "cp", default)).State);
        Agent(_prd).Build = new string('0', 64);
        Agent(_prd).Orders.Clear();

        Agent(_dev).Down = false;
        var (_, _, next) = await StartAsync(_dev, _prd);
        await next.RunOnceAsync(update: true, default);
        Assert.Equal(_shipped, Agent(_dev).Build);
    }

    [Fact]
    public async Task Production_waits_until_the_build_has_run_long_enough_on_another_server()
    {
        // dev1 is busy when the hub starts and gets the build much later: the waiting time counts from then.
        Configure = o => o.AgentProductionUpdateDelayMinutes = 60;
        Agent(_dev).Refuses = (409, "jobs are running (dockerweb/shop)");
        var (hub, updater, auto) = await StartAsync(_dev, _prd);
        await auto.RunOnceAsync(update: true, default);
        Agent(_dev).Refuses = null;
        await auto.RunOnceAsync(update: true, default);
        Assert.Equal(_shipped, Agent(_dev).Build);
        Assert.Empty(Agent(_prd).Orders);
        Assert.Contains("kommt für Produktion automatisch ab", updater.StatusOf(_prd.Id)!.Text);
        var since = updater.RunsSince(_dev.Id);
        await auto.RunOnceAsync(update: true, default);
        Assert.Equal(since, updater.RunsSince(_dev.Id));

        // An agent that was gone in between has not run all the time.
        Agent(_dev).Down = true;
        await auto.RunOnceAsync(update: true, default);
        Assert.Null(updater.RunsSince(_dev.Id));
        Agent(_dev).Down = false;
        await auto.RunOnceAsync(update: true, default);
        Assert.True(updater.RunsSince(_dev.Id) > since);
        Assert.Empty(Agent(_prd).Orders);

        hub.GetRequiredService<IOptions<HubOptions>>().Value.AgentProductionUpdateDelayMinutes = 0;
        await auto.RunOnceAsync(update: true, default);
        Assert.Equal(_shipped, Agent(_prd).Build);
    }

    [Fact]
    public async Task Failure_with_a_long_text_is_known_after_a_restart_of_the_hub()
    {
        Agent(_dev).Refuses = (500, new string('x', 5000));
        var (_, _, auto) = await StartAsync(_dev, _prd);
        await auto.RunOnceAsync(update: true, default);
        Agent(_dev).Refuses = null;
        var (_, updater, later) = await StartAsync(_dev, _prd);
        await later.RunOnceAsync(update: true, default);
        Assert.True(updater.HasFailed(_dev.Id));
        Assert.Empty(Agent(_prd).Orders);
    }

    [Fact]
    public async Task Switching_automatic_updates_off_stops_the_running_round()
    {
        var second = Add("web2", production: true);
        var (hub, _, auto) = await StartAsync(_dev, _prd, second);
        Agent(_prd).OnProgram = (agent, sha) =>
        {
            hub.GetRequiredService<IOptions<HubOptions>>().Value.AgentAutoUpdate = false;
            agent.Build = sha;
            return (0, "");
        };
        await auto.RunOnceAsync(update: true, default);
        Assert.Equal(_shipped, Agent(_prd).Build);
        Assert.Empty(Agent(second).Orders);
    }

    [Theory]
    [InlineData("updates from the hub are switched off on this host (selfUpdate in agent.json)", true)]
    [InlineData("jobs are running (dockerweb/shop)", false)]
    public async Task Server_that_never_takes_a_build_from_the_hub_is_not_waited_for(string refusal, bool released)
    {
        Agent(_dev).Refuses = (409, refusal);
        var (_, updater, auto) = await StartAsync(_dev, _prd);
        await auto.RunOnceAsync(update: true, default);
        Assert.Equal(released ? 1 : 0, Agent(_prd).Orders.Count);
        Assert.Contains(refusal, updater.StatusOf(_dev.Id)!.Text);
    }

    [Fact]
    public async Task Production_goes_one_after_the_other_and_stops_at_the_first_failure()
    {
        var all = new[] { _prd, Add("web2", true), Add("web3", true), Add("web4", true) };
        _dies = true;
        foreach (var s in all) Agent(s).OnProgram = Dies;
        var (_, updater, auto) = await StartAsync([_dev, .. all]);
        await auto.RunOnceAsync(update: true, default);
        Assert.Equal(_shipped, Agent(_dev).Build);
        Assert.Equal(1, all.Count(s => Agent(s).Orders.Count > 0));
        Assert.Equal(3, all.Count(s => updater.StatusOf(s.Id)!.Text.Contains("auf web1 fehlgeschlagen")));
    }

    [Fact]
    public async Task Agent_that_falls_back_to_its_old_program_counts_as_a_failure()
    {
        var (hub, updater, auto) = await StartAsync(_dev);
        await auto.RunOnceAsync(update: true, default);
        Agent(_dev).Build = new string('0', 64); // the new program kept crashing, the host went back to the old one
        await auto.RunOnceAsync(update: true, default);
        Assert.Equal(AgentBuildState.Failed, updater.StatusOf(_dev.Id)!.State);
        Assert.True(updater.HasFailed(_dev.Id));
        Assert.Single(Agent(_dev).Orders);
        Assert.Equal([true, false], (await AuditAsync(hub, "agent-update")).Select(a => a.Success));
    }

    [Theory]
    [InlineData(JobExitCodes.Postponed, "[hostcontrol] downloading x\n[hostcontrol] verified: ok\n[hostcontrol] gave way to a job\n")]
    [InlineData(1, "[hostcontrol] downloading x\n[hostcontrol] verified: ok\n[hostcontrol] a job has started in the meantime - nothing installed, the hub will try again\n")]
    public async Task Update_that_gave_way_to_a_job_is_tried_again(int exitCode, string output)
    {
        var tries = 0;
        Agent(_dev).OnProgram = (agent, sha) =>
        {
            if (++tries == 1) return (exitCode, output);
            agent.Build = sha;
            return (0, "");
        };
        var (hub, updater, auto) = await StartAsync(_dev, _prd);
        await auto.RunOnceAsync(update: true, default);
        Assert.Equal(AgentBuildState.Outdated, updater.StatusOf(_dev.Id)!.State);
        Assert.StartsWith("Update verschoben", updater.StatusOf(_dev.Id)!.Text);
        Assert.False(updater.HasFailed(_dev.Id));
        Assert.Empty(await AuditAsync(hub, "agent-update"));

        await auto.RunOnceAsync(update: true, default);
        Assert.Equal(_shipped, Agent(_dev).Build);
        Assert.Equal(_shipped, Agent(_prd).Build);
    }

    [Fact]
    public async Task Failed_download_counts_as_a_failed_build_only_after_some_tries()
    {
        Agent(_dev).OnProgram = (_, _) => (1, "[hostcontrol] downloading https://hub/install/agent/linux-x64\n[hostcontrol] the hub answers 502 for https://hub/install/agent/linux-x64\n");
        var (_, updater, auto) = await StartAsync(_dev);
        for (var i = 0; i < 2; i++)
        {
            await auto.RunOnceAsync(update: true, default);
            Assert.Equal(AgentBuildState.Outdated, updater.StatusOf(_dev.Id)!.State);
            Assert.Contains("the hub answers 502", updater.StatusOf(_dev.Id)!.Text);
        }
        await auto.RunOnceAsync(update: true, default);
        Assert.Equal(AgentBuildState.Failed, updater.StatusOf(_dev.Id)!.State);
        await auto.RunOnceAsync(update: true, default);
        Assert.Equal(3, Agent(_dev).Orders.Count);
    }

    [Fact]
    public async Task Proxy_without_agent_behind_it_says_nothing_about_the_build()
    {
        Agent(_dev).Refuses = (502, "bad gateway");
        var (_, updater, auto) = await StartAsync(_dev);
        await auto.RunOnceAsync(update: true, default);
        Assert.Equal(AgentBuildState.Unreachable, updater.StatusOf(_dev.Id)!.State);
        Assert.False(updater.HasFailed(_dev.Id));
    }

    // ---- the service itself (F43, F47) ----

    [Fact]
    public async Task Service_survives_a_database_that_does_not_answer()
    {
        var (_, updater, auto) = await StartAsync(_dev);
        auto.StartDelay = TimeSpan.Zero;
        auto.Step = TimeSpan.FromMilliseconds(10);
        auto.Minute = TimeSpan.FromMilliseconds(1);
        DatabaseDown = true;
        await ((IHostedService)auto).StartAsync(default);
        await Task.Delay(200);
        Assert.False(auto.ExecuteTask!.IsCompleted);
        DatabaseDown = false;
        await UntilAsync(() => updater.StatusOf(_dev.Id)?.State == AgentBuildState.Current, "the round after the database came back");
        await ((IHostedService)auto).StopAsync(default);
    }

    [Fact]
    public async Task Shorter_interval_applies_to_the_pause_under_way()
    {
        Configure = o => o.AgentUpdateIntervalMinutes = 1440;
        var (hub, _, auto) = await StartAsync(_dev);
        auto.Step = TimeSpan.FromMilliseconds(10);
        auto.Minute = TimeSpan.FromMilliseconds(100);
        var pause = auto.PauseAsync(default);
        await Task.Delay(100);
        Assert.False(pause.IsCompleted);
        hub.GetRequiredService<IOptions<HubOptions>>().Value.AgentUpdateIntervalMinutes = 1;
        await pause.WaitAsync(TimeSpan.FromSeconds(20));
    }
}
