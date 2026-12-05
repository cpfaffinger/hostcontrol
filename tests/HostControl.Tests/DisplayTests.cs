using HostControl.Hub.Pages;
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
}
