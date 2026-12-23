using HostControl.Hub.Data;
using HostControl.Hub.Pages;
using HostControl.Hub.Services;
using HostControl.Protocol;

namespace HostControl.Tests;

public sealed class DisplayTests
{
    private static UnitSummary Unit(string state, string active, string? health = "healthy") =>
        new(UnitKinds.Compose, "wikijs3", null, null, "docker-compose@wikijs3", "disabled", active, state, health, [], null, null);

    [Fact]
    public void Containers_running_without_their_systemd_service_are_flagged()
    {
        // wikijs3 on host0: started by hand with docker compose up, service never enabled - the monitor skipped it.
        Assert.True(Display.IsUnmanaged(Unit("running", "inactive")));
        Assert.True(Display.IsUnmanaged(Unit("partial", "failed")));
        Assert.Equal("warn", Display.Tone(Unit("running", "inactive")));
        Assert.True(Display.IsProblem(Unit("running", "inactive")));

        Assert.False(Display.IsUnmanaged(Unit("running", "active")));
        Assert.Equal("ok", Display.Tone(Unit("running", "active")));
        Assert.False(Display.IsUnmanaged(Unit("stopped", "inactive")));
        Assert.False(Display.IsUnmanaged(Unit("missing", "inactive")));
        // unhealthy stays the louder signal
        Assert.Equal("bad", Display.Tone(Unit("running", "inactive", "unhealthy")));
    }

    [Theory]
    [InlineData("missing", "failed", "bad", "kein Container · Dienst fehlgeschlagen", false)] // did not start after a reboot
    [InlineData("stopped", "failed", "bad", "gestoppt · Dienst fehlgeschlagen", false)]
    [InlineData("missing", "active", "bad", "kein Container", false)]
    [InlineData("missing", "inactive", "", "kein Container", true)]
    [InlineData("stopped", "inactive", "", "gestoppt", false)]
    public void Unit_whose_service_failed_is_a_problem_not_a_switched_off_one(string state, string active, string tone, string label, bool dormant)
    {
        var u = Unit(state, active, null);
        Assert.Equal(tone, Display.Tone(u));
        Assert.Equal(tone == "bad", Display.IsProblem(u));
        Assert.Equal(label, Display.StateLabel(u));
        Assert.Equal(dormant, Display.IsDormant(u));
    }

    [Fact]
    public void Failing_check_of_the_monitor_makes_a_running_unit_a_problem()
    {
        var u = Unit("running", "active");
        Assert.False(Display.IsProblem(u, null));
        Assert.False(Display.IsProblem(u, "ok"));
        Assert.True(Display.IsProblem(u, "failing"));
        Assert.True(Display.IsProblem(u, "suspended"));
        Assert.True(Display.IsProblem(Unit("missing", "active"), "ok"));
    }

    [Theory]
    [InlineData("rollback-failed", "bad", "Rollback fehlgeschlagen", true)]
    [InlineData("failed", "bad", "fehlgeschlagen", true)]
    [InlineData("rolled-back", "warn", "zurückgerollt", true)]
    [InlineData("partial", "warn", "teilweise", true)]
    [InlineData("held", "neutral", "zurückgehalten", false)]
    [InlineData("skipped", "neutral", "übersprungen", false)]
    [InlineData("running", "neutral", "läuft", false)]
    [InlineData("word-of-tomorrow", "neutral", "word-of-tomorrow", false)] // of a newer agent
    public void Result_of_an_update_is_shown_as_what_it_is(string result, string tone, string text, bool failed)
    {
        Assert.Equal((tone, text), Display.ImageResult(result));
        Assert.Equal(failed, Display.IsFailedResult(result));
    }

    private static StageImageState Stage(string state) =>
        new(new StageImage("shop", "web_shop", "ghcr.io/x/y:1", "sha256:1", "sha256:1", null, null, true, null, "running", "dev"), null, state, "");

    [Fact]
    public void Image_badge_is_green_only_when_every_stage_was_compared()
    {
        static (string, string) Badge(string? error, params string[] states) =>
            Display.ImagesBadge(new ServerImages(states.Select(Stage).ToList(), null, error, DateTimeOffset.UtcNow));
        Assert.Equal(("ok", "aktuell"), Badge(null, "current", "current"));
        Assert.Equal(("neutral", "2 unklar"), Badge(null, "current", "unknown", "word-of-tomorrow"));
        Assert.Equal(("warn", "1 Update"), Badge(null, "update", "unknown"));
        Assert.Equal(("warn", "2 Updates"), Badge(null, "update", "update"));
        Assert.Equal(("neutral", "alter Stand"), Badge("timeout", "current"));
    }

    [Fact]
    public void Compose_badge_does_not_count_stopped_projects_as_unchecked()
    {
        static ComposeProjectImages Project(string name, string state, bool outdated = false) =>
            new(name, state, true, [new ComposeServiceImage("app", "app-1", state, "x:1", "sha256:1", "sha256:1", outdated, false, null)]);
        static (string, string) Badge(string? error, Dictionary<string, string> last, params ComposeProjectImages[] projects) =>
            Display.ComposeBadge(new ServerCompose(projects, null, error, DateTimeOffset.UtcNow), last.ToDictionary(p => p.Key, p => new ImageUpdate { Result = p.Value }));
        Assert.Equal(("neutral", "gestoppt"), Badge(null, [], Project("a", "stopped")));
        Assert.Equal(("ok", "aktuell"), Badge(null, new() { ["a"] = "updated" }, Project("a", "running"), Project("b", "stopped")));
        Assert.Equal(("neutral", "1 nicht geprüft"), Badge(null, new() { ["a"] = "current" }, Project("a", "running"), Project("b", "partial")));
        Assert.Equal(("warn", "2 bereit"), Badge(null, new() { ["b"] = "pending" }, Project("a", "running", outdated: true), Project("b", "running")));
        Assert.Equal(("bad", "1 mit Fehler"), Badge(null, new() { ["a"] = "rolled-back", ["b"] = "pending" }, Project("a", "running"), Project("b", "running")));
        Assert.Equal(("neutral", "alter Stand"), Badge("timeout", new() { ["a"] = "current" }, Project("a", "running")));
    }
}
