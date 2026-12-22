using HostControl.Agent;
using HostControl.Hub.Services;
using HostControl.Protocol;

namespace HostControl.Tests;

public sealed class AgentParsingTests
{
    [Fact]
    public void Env_file_is_parsed_and_secrets_are_recognised()
    {
        var path = Path.GetTempFileName();
        File.WriteAllText(path, """
            # comment
            STAGENAME=stage07
            export STAGE="PRD"
            DB_PASSWORD='s3cret'
            EMPTY=
            broken line
            """);
        var env = EnvFile.Read(path);
        Assert.Equal("stage07", env["STAGENAME"]);
        Assert.Equal("PRD", env["STAGE"]);
        Assert.Equal("s3cret", env["DB_PASSWORD"]);
        Assert.Equal("", env["EMPTY"]);
        Assert.False(env.ContainsKey("broken line"));
        Assert.True(EnvFile.IsSecret("DB_PASSWORD"));
        Assert.True(EnvFile.IsSecret("api_key"));
        Assert.False(EnvFile.IsSecret("STAGE_HOSTNAME"));
        Assert.True(EnvFile.IsSecret("SMTP_PW"));
        Assert.True(EnvFile.IsSecret("DATABASE_DSN"));
        Assert.False(EnvFile.IsSecret("UPWARD_LIMIT"));
        Assert.True(EnvFile.IsSecret("DATABASE_URL", "mysql://shop:geheim@db:3306/shop"));
        Assert.False(EnvFile.IsSecret("PUBLIC_URL", "https://shop.example.com/path"));
        File.Delete(path);
    }

    [Fact]
    public void Env_file_comments_after_a_value_are_dropped_as_docker_compose_does()
    {
        var path = Path.GetTempFileName();
        File.WriteAllText(path, """
            DOCKERWEB_AUTOUPDATE=0 # pinned until the shop update
            STAGENAME="shop"  # the name
            TITLE='a # b' # c
            QUOTED="say \"hi\" # now"
            EMPTY=   # nothing
            DB_PASSWORD=ab#c
            COLOR=#fff
            BROKEN="open
            """);
        var env = EnvFile.Read(path);
        File.Delete(path);
        Assert.Equal("0", env["DOCKERWEB_AUTOUPDATE"]);
        Assert.Equal("shop", env["STAGENAME"]);
        Assert.Equal("a # b", env["TITLE"]);
        Assert.Equal("say \\\"hi\\\" # now", env["QUOTED"]);
        Assert.Equal("", env["EMPTY"]);
        Assert.Equal("ab#c", env["DB_PASSWORD"]);
        Assert.Equal("#fff", env["COLOR"]);
        Assert.Equal("\"open", env["BROKEN"]);
    }

    [Fact]
    public void Extreme_timestamps_are_not_fresh_and_do_not_throw()
    {
        Assert.True(Signing.IsFresh(Signing.Now()));
        Assert.False(Signing.IsFresh(long.MinValue));
        Assert.False(Signing.IsFresh(long.MaxValue));
        Assert.False(Signing.IsFresh(Signing.Now() - 120));
    }

    [Fact]
    public void Systemctl_show_output_is_parsed()
    {
        var parsed = HostInventory.ParseSystemdShow("""
            Id=dockerweb@stage01.service
            ActiveState=active
            UnitFileState=enabled

            Id=docker-compose@wiki.service
            ActiveState=inactive
            UnitFileState=

            """);
        Assert.Equal(("active", "enabled"), parsed["dockerweb@stage01"]);
        Assert.Equal(("inactive", ""), parsed["docker-compose@wiki"]);
    }

    [Fact]
    public void Docker_inspect_lines_are_parsed_and_stderr_is_skipped()
    {
        // As printed by docker inspect --format InspectFormat; a container removed in between adds an error line.
        var list = HostInventory.ParseContainers("""
            {"Name":"/web_stage01","State":"running","Health":"healthy","Image":"ghcr.io/x/dockerweb:php85","StartedAt":"2026-12-01T10:00:00.123456789Z","WorkingDir":"/home/dockerweb/stage01"}
            error: no such object: 0123abcd
            {"Name":"/other","State":"exited","Health":null,"Image":"busybox","StartedAt":"0001-01-01T00:00:00Z","WorkingDir":""}
            {"Name":"/cut off
            """);
        Assert.Equal(2, list.Count);
        Assert.Equal("web_stage01", list[0].Name);
        Assert.Equal("running", list[0].State);
        Assert.Equal("healthy", list[0].Health);
        Assert.Equal("/home/dockerweb/stage01", list[0].WorkingDir);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), list[0].StartedAt!.Value.ToUnixTimeSeconds());
        Assert.Null(list[1].Health);
        Assert.Null(list[1].StartedAt);
        Assert.Null(list[1].WorkingDir);
    }

    [Fact]
    public void A_one_shot_container_that_exited_with_0_is_completed_not_down()
    {
        // chargeglobe on cweb2: data-init and db-extensions run once at start and exit 0.
        var list = HostInventory.ParseContainers("""
            {"Name":"/cg-web-1","State":"running","Health":null,"Image":"web","StartedAt":"2026-12-05T03:00:00Z","WorkingDir":"/etc/docker/compose/cg","ExitCode":0,"Restart":"unless-stopped"}
            {"Name":"/cg-data-init-1","State":"exited","Health":null,"Image":"init","StartedAt":"2026-12-05T03:00:00Z","WorkingDir":"/etc/docker/compose/cg","ExitCode":0,"Restart":"no"}
            {"Name":"/cg-migrate-1","State":"exited","Health":null,"Image":"init","StartedAt":"2026-12-05T03:00:00Z","WorkingDir":"/etc/docker/compose/cg","ExitCode":1,"Restart":"no"}
            {"Name":"/cg-worker-1","State":"exited","Health":null,"Image":"w","StartedAt":"2026-12-05T03:00:00Z","WorkingDir":"/etc/docker/compose/cg","ExitCode":0,"Restart":"unless-stopped"}
            """);
        Assert.Equal([false, true, false, false], list.Select(c => c.Completed));
        Assert.Equal(0, list[1].ExitCode);
        Assert.Equal("no", list[1].RestartPolicy);

        var unit = new UnitDef(UnitKinds.Compose, "cg", "/etc/docker/compose/cg", "docker-compose@cg", null, new Dictionary<string, string>(), null, null);
        // Only the init container besides the running one: fine.
        Assert.Null(UnitMonitor.ContainerProblem(unit, [list[0], list[1]]));
        // A failed migration or a stopped long-running service still counts.
        Assert.Contains("cg-migrate-1", UnitMonitor.ContainerProblem(unit, [list[0], list[1], list[2]]));
        Assert.Contains("cg-worker-1", UnitMonitor.ContainerProblem(unit, [list[0], list[1], list[3]]));
    }

    [Theory]
    [InlineData("dev", "DEV", "dev")]
    [InlineData("dev", null, "dev")]
    [InlineData(null, "DEV", "dev")]
    [InlineData("prd", "DEV", "prd")]
    [InlineData("dev", "PRD", "prd")]
    [InlineData(null, "PRD", "prd")]
    [InlineData("", "", "prd")]
    [InlineData(null, null, "prd")] // dockerweb's own default without DOCKERWEB_PROFILE is prd
    [InlineData("staging", null, "prd")]
    public void Stage_is_dev_only_when_it_says_so(string? profile, string? stage, string expected)
    {
        var env = new Dictionary<string, string>();
        if (profile is not null) env["DOCKERWEB_PROFILE"] = profile;
        if (stage is not null) env["STAGE"] = stage;
        Assert.Equal(expected, HostInventory.Profile(env));
    }

    [Fact]
    public void Agent_key_and_config_are_stored_owner_only_and_replaced_whole()
    {
        var dir = Directory.CreateTempSubdirectory("hc-agent").FullName;
        try
        {
            Assert.Null(AgentConfig.LoadKey(dir));
            using var first = Signing.CreateKey();
            using var second = Signing.CreateKey();
            AgentConfig.SaveKey(dir, first);
            AgentConfig.SaveKey(dir, second);
            new AgentConfig { ServerId = "id", Name = "web1" }.Save(dir);

            using var loaded = AgentConfig.LoadKey(dir);
            Assert.Equal(Signing.KeyId(second), Signing.KeyId(loaded!));
            Assert.Equal("web1", AgentConfig.Load(dir)!.Name);
            Assert.Equal(["agent.json", "agent.key"], Directory.GetFiles(dir).Select(Path.GetFileName).Order());
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(AgentConfig.KeyPath(dir)));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(AgentConfig.ConfigPath(dir)));
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("stage01_shop", true)]
    [InlineData("wiki.js", true)]
    [InlineData("../etc", false)]
    [InlineData("a/b", false)]
    [InlineData("", false)]
    [InlineData("-x", false)]
    public void Unit_names_are_validated(string name, bool valid) => Assert.Equal(valid, UnitNames.IsValid(name));

    [Fact]
    public void Production_policy_forbids_backup_delete_and_needs_confirmation()
    {
        var prd = new UnitDef(UnitKinds.Dockerweb, "shop", "/x", "dockerweb@shop", "web_shop", new Dictionary<string, string>(), "prd", null);
        var dev = prd with { Profile = "dev" };
        var compose = new UnitDef(UnitKinds.Compose, "wiki", "/y", "docker-compose@wiki", null, new Dictionary<string, string>(), null, null);

        Assert.DoesNotContain("backup-delete", Policy.AllowedActions(prd));
        Assert.Contains("backup-delete", Policy.AllowedActions(dev));
        Assert.DoesNotContain("backup-save", Policy.AllowedActions(compose));

        Assert.True(Policy.NeedsConfirmation(prd, "stop"));
        Assert.True(Policy.NeedsConfirmation(dev, "backup-restore"));
        Assert.False(Policy.NeedsConfirmation(dev, "stop"));
        Assert.False(Policy.NeedsConfirmation(compose, "restart"));
    }

    [Fact]
    public void Invite_codes_are_normalised()
    {
        var code = Secrets.NewCode();
        Assert.Equal(10, code.Length);
        Assert.Equal(code, Secrets.NormalizeCode(" " + Secrets.FormatCode(code).ToLowerInvariant() + " "));
        Assert.DoesNotContain(code, c => "01ILO".Contains(c));
    }

    [Theory]
    [InlineData("web1", true)]
    [InlineData("web-1", true)]
    [InlineData("Web1", false)]
    [InlineData("-web", false)]
    [InlineData("web_1", false)]
    public void Server_names_are_validated(string name, bool valid) => Assert.Equal(valid, ServerService.IsValidName(name));

    [Theory]
    [InlineData("https://web1-agent.example.com/", true)]
    [InlineData("http://127.0.0.1:33041/", true)]
    [InlineData("https://example.com/agent/", false)]
    [InlineData("ftp://example.com/", false)]
    [InlineData("https://user:pw@example.com/", false)]
    public void Agent_urls_are_validated(string url, bool valid) => Assert.Equal(valid, ServerService.IsValidAgentUrl(url));
}
