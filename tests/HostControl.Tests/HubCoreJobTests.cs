using System.Net;
using System.Net.Http.Json;
using HostControl.Hub.Api;
using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HostControl.Tests;

/// <summary>The end of every job is in the audit log, once and with the user who started it, whoever looks at it or not (F71, F79).</summary>
public sealed class HubCoreJobTests : IAsyncLifetime
{
    private HubCoreHarness _h = null!;

    public async Task InitializeAsync()
    {
        _h = await HubCoreHarness.StartAsync();
        Follower.PollInterval = TimeSpan.FromMilliseconds(10);
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private JobFollower Follower => _h.Hub.Services.GetRequiredService<JobFollower>();
    private Task<List<AuditEntry>> DoneAsync(string action, int count = 1) => HubCoreHarness.EventuallyAsync(() => _h.AuditAsync(action), l => l.Count >= count);

    private async Task<JobInfo> StartAsync(HttpClient http, string path)
    {
        var r = await http.PostAsync("servers/web1/units/dockerweb/dev1/" + path, null);
        Assert.Equal(HttpStatusCode.Accepted, r.StatusCode);
        return (await r.Content.ReadFromJsonAsync<JobInfo>())!;
    }

    [Fact]
    public async Task The_end_is_logged_with_the_user_who_started_it_though_nobody_looks()
    {
        var olga = await _h.ApiAsync("olga", ApiScopes.UnitsControl, ApiScopes.BackupsWrite);
        var job = await StartAsync(olga, "restart");
        _h.Finish(job.Id);
        var done = Assert.Single(await DoneAsync("restart-done"));
        Assert.Equal(("olga [bot]", "web1", "dockerweb/dev1", $"job {job.Id}, exit 0", true), (done.User, done.Server, done.Unit, done.Detail, done.Success));

        var save = await StartAsync(olga, "backups/2/save");
        _h.Finish(save.Id, exitCode: 3);
        var failed = Assert.Single(await DoneAsync("backup-save 2-done"));
        Assert.Equal((false, $"job {save.Id}, exit 3"), (failed.Success, failed.Detail));
    }

    [Fact]
    public async Task Job_is_followed_although_the_database_did_not_take_its_start()
    {
        var olga = await _h.ApiAsync("olga", ApiScopes.UnitsControl);
        var failed = 0;
        _h.OnSaving = db =>
        {
            if (db.ChangeTracker.Entries<AuditEntry>().Any(e => e.Entity.Action == "restart") && Interlocked.Increment(ref failed) == 1) throw new InvalidOperationException("database is down");
        };
        var job = await StartAsync(olga, "restart"); // 202 with the job: the agent works on it already
        Assert.Equal(1, failed);
        _h.Finish(job.Id);
        Assert.Equal($"job {job.Id}, exit 0", Assert.Single(await DoneAsync("restart-done")).Detail);
    }

    [Fact]
    public async Task Who_polls_the_job_is_not_named_and_writes_no_second_entry()
    {
        var job = await StartAsync(await _h.ApiAsync("olga", ApiScopes.UnitsControl), "restart");
        _h.Finish(job.Id);
        var vic = await _h.ApiAsync("vic", ApiScopes.UnitsRead);
        for (var i = 0; i < 3; i++) Assert.Equal(JobStates.Succeeded, (await vic.GetFromJsonAsync<JobInfo>($"servers/web1/jobs/{job.Id}"))!.State);
        await DoneAsync("restart-done");
        await vic.GetFromJsonAsync<JobInfo>($"servers/web1/jobs/{job.Id}");
        await Task.Delay(100);
        Assert.Equal("olga [bot]", Assert.Single(await _h.AuditAsync("restart-done")).User);
        // The unit page of the web UI asks the same tracker before it writes an entry.
        Assert.False(_h.Hub.Services.GetRequiredService<JobAuditTracker>().TryMarkAudited(_h.Web1, job.Id));
    }

    [Fact]
    public async Task Errors_on_the_way_do_not_lose_the_result()
    {
        var normal = _h.Agent;
        var asked = 0;
        // First the agent is away, then something in the hub breaks, then a proxy answers 404 for it.
        _h.Agent = (c, ct) => !c.Path.Contains("/jobs/") ? normal(c, ct) : ++asked switch
        {
            1 or 2 => throw new HttpRequestException("connection refused"),
            3 => throw new InvalidOperationException("database"),
            4 => Task.FromResult(new HubCoreHarness.Answer(404, "", Signed: false)),
            _ => normal(c, ct),
        };
        var refused = 0;
        _h.OnSaving = db =>
        {
            if (db.ChangeTracker.Entries<AuditEntry>().Any(e => e.Entity.Action == "restart-done") && ++refused <= 3) throw new DbUpdateException("database is down");
        };
        var job = await StartAsync(await _h.ApiAsync("olga", ApiScopes.UnitsControl), "restart");
        _h.Finish(job.Id);
        Assert.Equal($"job {job.Id}, exit 0", Assert.Single(await DoneAsync("restart-done")).Detail);
        Assert.Equal(4, refused);
    }

    [Fact]
    public async Task A_job_the_agent_lost_or_that_never_answers_ends_as_failed()
    {
        var olga = await _h.ApiAsync("olga", ApiScopes.UnitsControl);
        var lost = await StartAsync(olga, "restart");
        _h.Jobs.TryRemove(lost.Id, out _); // the agent restarted
        var entry = Assert.Single(await DoneAsync("restart-done"));
        Assert.False(entry.Success);
        Assert.Contains(lost.Id, entry.Detail);
        Assert.Contains("nicht mehr vorhanden", entry.Detail);

        Follower.MaxSilence = TimeSpan.FromMilliseconds(100);
        var normal = _h.Agent;
        _h.Agent = (c, ct) => c.Path.Contains("/jobs/") ? throw new HttpRequestException("connection refused") : normal(c, ct);
        await StartAsync(olga, "stop");
        Assert.Contains("keine Antwort", Assert.Single(await DoneAsync("stop-done")).Detail);
        // Above the agent's own limits, so that a job that reaches those still ends with its result.
        Assert.True(JobFollower.LimitFor("backup-restore 3") > TimeSpan.FromHours(8));
        Assert.True(JobFollower.LimitFor("restart") > TimeSpan.FromMinutes(15));
    }

    [Fact]
    public async Task Jobs_that_ran_while_the_hub_restarted_are_followed_again()
    {
        var ids = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid().ToString("n")).ToArray();
        foreach (var id in ids) _h.Jobs[id] = new JobInfo(id, "dockerweb", "dev1", "backup-restore 1", JobStates.Failed, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1, "");
        await _h.DbAsync(async db =>
        {
            AuditEntry Entry(string action, string detail, bool ok = true, int hoursAgo = 1) => new()
            {
                At = DateTimeOffset.UtcNow.AddHours(-hoursAgo), Action = action, Detail = detail, Success = ok, Server = "web1", Unit = "dockerweb/dev1", User = "cp",
            };
            db.Audit.AddRange(Entry("backup-restore 1", $"job {ids[0]}"),
                Entry("restart", $"job {ids[1]}"), Entry("restart-done", $"job {ids[1]}, exit 0"), // has its end
                Entry("image-update", $"manual, job {ids[2]}"), // followed by ImageService
                Entry("restart", $"job {ids[3]}", hoursAgo: 30)); // the agent has forgotten it
            return await db.SaveChangesAsync();
        });
        await Follower.ResumeAsync(default);
        var done = Assert.Single(await DoneAsync("backup-restore 1-done"));
        Assert.Equal(("cp", false, $"job {ids[0]}, exit 1"), (done.User, done.Success, done.Detail));
        await Task.Delay(100);
        Assert.Equal(2, await _h.DbAsync(db => db.Audit.CountAsync(a => a.Action.EndsWith("-done"))));
    }
}
