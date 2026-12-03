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
        File.Delete(path);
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
    public void Docker_inspect_output_is_parsed()
    {
        var list = HostInventory.ParseInspect("""
            [{"Name":"/web_stage01","State":{"Status":"running","StartedAt":"2026-12-01T10:00:00.123Z","Health":{"Status":"healthy"}},
              "Config":{"Image":"ghcr.io/x/dockerweb:php85","Labels":{"com.docker.compose.project.working_dir":"/home/dockerweb/stage01"}}},
             {"Name":"/other","State":{"Status":"exited","StartedAt":"0001-01-01T00:00:00Z"},"Config":{"Image":"busybox","Labels":null}}]
            """);
        Assert.Equal(2, list.Count);
        Assert.Equal("web_stage01", list[0].Name);
        Assert.Equal("healthy", list[0].Health);
        Assert.Equal("/home/dockerweb/stage01", list[0].WorkingDir);
        Assert.NotNull(list[0].StartedAt);
        Assert.Null(list[1].Health);
        Assert.Null(list[1].StartedAt);
        Assert.Null(list[1].WorkingDir);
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
