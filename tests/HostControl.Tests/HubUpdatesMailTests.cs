using System.Text;
using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;

namespace HostControl.Tests;

/// <summary>The mail after the nightly window about automatic updates that failed (K2).</summary>
public sealed class HubUpdatesMailTests : HubUpdatesWorld
{
    private readonly ImageLagTests.FakeSmtp _relay = new("hub", "pw");

    public HubUpdatesMailTests() => Configure = o =>
    {
        o.PublicUrl = "https://hc.example.com";
        o.Mail = new MailOptions { Host = "127.0.0.1", Port = _relay.Port, Security = "none", To = "ops@example.com" };
    };

    public override void Dispose()
    {
        base.Dispose();
        _relay.Dispose();
    }

    private static ImageUpdate Row(Server server, string kind, string unit, string result, string? detail = null, string trigger = "auto", double hoursAgo = 3) => new()
    {
        ServerId = server.Id, Server = server.Name, Kind = kind, Unit = unit, Result = result, Detail = detail, Trigger = trigger,
        StartedAt = DateTimeOffset.UtcNow.AddHours(-hoursAgo), FinishedAt = result == "running" ? null : DateTimeOffset.UtcNow.AddHours(-hoursAgo),
    };

    private static Task AddAsync(ServiceProvider hub, params ImageUpdate[] rows) => DbAsync(hub, async db =>
    {
        foreach (var row in rows)
        {
            db.ImageUpdates.Add(row); // one by one: the order of the ids is the order in time
            await db.SaveChangesAsync();
        }
    });

    private static string TextOf(ImageLagTests.FakeSmtp.Received mail)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(mail.Data));
        var message = MimeMessage.Load(stream);
        Assert.NotNull(message.HtmlBody);
        return message.Subject + "\n" + message.TextBody!.ReplaceLineEndings("\n");
    }

    [Fact]
    public async Task One_mail_lists_what_failed_in_the_night_and_only_once()
    {
        var hub = await HubAsync(ClosedWindow(), _dev, _prd);
        await AddAsync(hub,
            Row(_dev, UnitKinds.Dockerweb, "a", "rolled-back", "container web_a did not get healthy within 180 s\nlog line"),
            Row(_dev, UnitKinds.Dockerweb, "b", "failed", "docker pull: timeout"),
            Row(_dev, UnitKinds.Dockerweb, "b", "updated"), // a later attempt went well
            Row(_dev, UnitKinds.Dockerweb, "c", "failed", "agent lost"),
            Row(_dev, UnitKinds.Dockerweb, "c", "current", trigger: "manual"), // a person took care of it
            Row(_dev, UnitKinds.Dockerweb, "d", "failed", "a person saw this", trigger: "manual"),
            Row(_dev, UnitKinds.Dockerweb, "e", "failed", "long ago", hoursAgo: 60),
            Row(_prd, UnitKinds.Compose, "wiki", "partial", "build: failed to solve"),
            Row(_prd, UnitKinds.Compose, "db", "rollback-failed", "db exited"),
            Row(_prd, UnitKinds.Compose, "held", "held", "Neues Datenbank-Image wartet"));
        await RoundAsync(hub);

        var text = TextOf(Assert.Single(_relay.Messages));
        Assert.Contains("ops@example.com", _relay.Messages[0].Envelope);
        Assert.StartsWith("HostControl: 3 automatische Updates fehlgeschlagen", text);
        Assert.Contains("- dev1 / a: zurückgerollt", text);
        Assert.Contains("\n  container web_a did not get healthy within 180 s\n", text);
        Assert.DoesNotContain("log line", text);
        Assert.Contains($"https://hc.example.com/Units/{_dev.Id}/dockerweb/a#image", text);
        Assert.Contains("- web1 / Compose-Projekt wiki: teilweise fehlgeschlagen", text);
        Assert.Contains("- web1 / Compose-Projekt db: Rollback fehlgeschlagen", text);
        foreach (var other in new[] { "/ b:", "/ c:", "/ d:", "/ e:", "held" }) Assert.DoesNotContain(other, text);
        Assert.True(Assert.Single(await AuditAsync(hub, "update-failure-mail")).Success);

        // Neither in the next round nor after a restart of the hub, until something else fails.
        await RoundAsync(hub);
        var again = await HubAsync(ClosedWindow(), _dev, _prd);
        await RoundAsync(again);
        Assert.Single(_relay.Messages);
        await AddAsync(again, Row(_dev, UnitKinds.Dockerweb, "b", "failed", "docker pull: timeout", hoursAgo: 0));
        await RoundAsync(again);
        Assert.Equal(2, _relay.Messages.Count);
        Assert.StartsWith("HostControl: 1 automatisches Update fehlgeschlagen", TextOf(_relay.Messages[1]));
    }

    [Fact]
    public async Task Mail_waits_for_the_end_of_the_window_and_of_the_last_update()
    {
        var hub = await HubAsync(OpenWindow(), _dev);
        Agent(_dev).Stages.Add(Stage("a", "dev"));
        Agent(_dev).OnUpdate = _ => Outcome("rolled-back", NewDigest, "not healthy");
        await RoundAsync(hub);
        await RoundAsync(hub);
        Assert.Empty(_relay.Messages);

        await AddAsync(hub, Row(_dev, UnitKinds.Compose, "wiki", "running", hoursAgo: 0));
        var after = DateTimeOffset.UtcNow.AddHours(3);
        await RoundAsync(hub, () => after);
        Assert.Empty(_relay.Messages);
        await DbAsync(hub, async db =>
        {
            db.ImageUpdates.Single(h => h.Result == "running").Result = "failed";
            await db.SaveChangesAsync();
        });
        await RoundAsync(hub, () => after);
        Assert.StartsWith("HostControl: 2 automatische Updates fehlgeschlagen", TextOf(Assert.Single(_relay.Messages)));
    }

    /// <summary>Stage a and the projects wiki and blog of dev1 are due, and the agent refuses the whole window.</summary>
    private async Task<ServiceProvider> RefusedNightAsync()
    {
        var hub = await HubAsync(OpenWindow(), _dev);
        var agent = Agent(_dev);
        agent.Stages.Add(Stage("a", "dev"));
        agent.Projects.AddRange([Project("wiki"), Project("blog")]);
        agent.Refuses = (409, "a job of this unit is running");
        await RoundAsync(hub);
        await RoundAsync(hub);
        Assert.Empty(await HistoryAsync(hub)); // the next round tries again
        return hub;
    }

    private static DateTimeOffset AfterWindow => DateTimeOffset.UtcNow.AddHours(3);

    [Fact]
    public async Task Updates_that_could_not_be_started_all_night_are_in_the_history_and_the_mail()
    {
        var hub = await RefusedNightAsync();
        // A person has updated the stage and only looked at blog.
        await AddAsync(hub, Row(_dev, UnitKinds.Dockerweb, "a", "updated", trigger: "manual", hoursAgo: 0), Row(_dev, UnitKinds.Compose, "blog", "pending", trigger: "manual", hoursAgo: 0));
        await RoundAsync(hub, () => AfterWindow);
        await RoundAsync(hub, () => AfterWindow);
        Assert.Equal([("blog", "failed"), ("wiki", "failed")], (await HistoryAsync(hub)).Where(h => h.Trigger == "auto").Select(h => (h.Unit, h.Result)).Order());
        var text = TextOf(Assert.Single(_relay.Messages));
        Assert.StartsWith("HostControl: 2 automatische Updates fehlgeschlagen", text);
        Assert.Contains("nicht gestartet: a job of this unit is running", text);

        // They were not updated, so the next window has them in it, however soon it opens.
        Agent(_dev).Refuses = null;
        await RoundAsync(hub);
        Assert.Equal(2, Agent(_dev).ComposeOrders.Count);
    }

    [Theory]
    [InlineData("done")] // the order arrived although its answer was lost, or a restart brought the image
    [InlineData("gone")]
    [InlineData("stopped")]
    [InlineData("excluded")]
    [InlineData("off")] // automatic updates switched off
    public async Task Update_that_is_not_due_any_more_is_no_failure(string why)
    {
        var hub = await RefusedNightAsync();
        var agent = Agent(_dev);
        var (stage, wiki) = (agent.Stages[0], agent.Projects[0]);
        agent.Stages.Clear();
        agent.Projects.Clear();
        if (why == "done") agent.Stages.Add(stage with { Digest = NewDigest });
        if (why == "stopped") (agent.Stages, agent.Projects).AddTo(stage with { State = "exited" }, wiki with { State = "stopped" });
        if (why == "excluded") (agent.Stages, agent.Projects).AddTo(stage with { AutoUpdate = false }, wiki with { AutoUpdate = false });
        if (why == "off")
        {
            (agent.Stages, agent.Projects).AddTo(stage, wiki);
            var o = hub.GetRequiredService<Microsoft.Extensions.Options.IOptions<HubOptions>>().Value;
            (o.ImageAutoUpdate, o.ComposeAutoUpdate) = (false, false);
        }
        await RoundAsync(hub, () => AfterWindow);
        Assert.Empty(await HistoryAsync(hub));
        Assert.Empty(_relay.Messages);
    }

    [Fact]
    public async Task Refused_retry_does_not_hide_why_the_update_failed()
    {
        var hub = await HubAsync(OpenWindow(), _dev);
        var agent = Agent(_dev);
        agent.Stages.Add(Stage("a", "dev"));
        agent.OnUpdate = _ => Outcome("failed", null, "pull failed: no space left on device");
        await RoundAsync(hub);
        agent.Refuses = (409, "busy");
        await RoundAsync(hub, () => DateTimeOffset.UtcNow.AddMinutes(61));
        await RoundAsync(hub, () => AfterWindow);
        Assert.Contains("no space left on device", Assert.Single(await HistoryAsync(hub)).Detail);
        Assert.Contains("no space left on device", TextOf(Assert.Single(_relay.Messages)));
    }

    [Fact]
    public async Task Production_stage_that_is_held_back_since_the_image_failed_elsewhere_is_no_failure()
    {
        var hub = await HubAsync(OpenWindow(), _dev, _prd);
        Agent(_prd).Stages.Add(Stage("shop", "prd"));
        Agent(_prd).Refuses = (409, "busy");
        await RoundAsync(hub);
        Agent(_dev).Stages.Add(Stage("b", "dev"));
        Agent(_dev).OnUpdate = _ => Outcome("rolled-back", NewDigest, "not healthy");
        await RoundAsync(hub);
        await RoundAsync(hub, () => AfterWindow);
        Assert.Equal(("b", "rolled-back"), (await HistoryAsync(hub)).Select(h => (h.Unit, h.Result)).Single());
        Assert.DoesNotContain("shop", TextOf(Assert.Single(_relay.Messages)));
    }

    [Fact]
    public async Task Night_without_an_agent_is_a_failure()
    {
        var hub = await RefusedNightAsync();
        Agent(_dev).Down = true;
        await RoundAsync(hub, () => AfterWindow);
        Assert.Equal(3, (await HistoryAsync(hub)).Count(h => h.Result == "failed"));
    }

    [Fact]
    public async Task Nothing_is_mailed_when_all_went_well()
    {
        var hub = await HubAsync(ClosedWindow(), _dev);
        await AddAsync(hub, Row(_dev, UnitKinds.Dockerweb, "a", "updated"), Row(_dev, UnitKinds.Compose, "wiki", "held"), Row(_dev, UnitKinds.Compose, "x", "pending"));
        await RoundAsync(hub);
        Assert.Empty(_relay.Messages);
        Assert.Empty(await AuditAsync(hub, "update-failure-mail"));
    }

    [Fact]
    public async Task Mail_that_the_relay_did_not_take_is_sent_again_after_an_hour()
    {
        var to = Configure;
        Configure = o =>
        {
            to(o);
            o.Mail.Port = 1; // nobody listens there
        };
        var hub = await HubAsync(ClosedWindow(), _dev);
        await AddAsync(hub, Row(_dev, UnitKinds.Dockerweb, "a", "failed", "agent lost"));
        await RoundAsync(hub);
        Assert.False(Assert.Single(await AuditAsync(hub, "update-failure-mail")).Success);
        hub.GetRequiredService<Microsoft.Extensions.Options.IOptions<HubOptions>>().Value.Mail.Port = _relay.Port;
        await RoundAsync(hub);
        Assert.Empty(_relay.Messages);
        await RoundAsync(hub, () => DateTimeOffset.UtcNow.AddMinutes(61));
        Assert.Single(_relay.Messages);
    }

    [Fact]
    public async Task Night_is_mailed_once_also_when_the_data_directory_cannot_be_written()
    {
        Directory.CreateDirectory(Path.Combine(_root, "update-failure-mail.json.tmp")); // in the way of the file
        var hub = await HubAsync(ClosedWindow(), _dev);
        await AddAsync(hub, Row(_dev, UnitKinds.Dockerweb, "a", "failed", "agent lost"));
        await RoundAsync(hub);
        await RoundAsync(hub);
        Assert.Single(_relay.Messages);
    }
}

internal static class UnitListExtensions
{
    public static void AddTo(this (List<StageImage> Stages, List<ComposeProjectImages> Projects) lists, StageImage stage, ComposeProjectImages project)
    {
        lists.Stages.Add(stage);
        lists.Projects.Add(project);
    }
}
