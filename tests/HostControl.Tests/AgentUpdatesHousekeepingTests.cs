using System.Security.Cryptography;
using HostControl.Agent;
using HostControl.Protocol;

namespace HostControl.Tests;

/// <summary>Switching off the phases of docker-housekeeping, whose config bash sources: the last assignment counts.</summary>
public sealed class AgentUpdatesHousekeepingTests : IDisposable
{
    private const string Compose = "COMPOSE_ENABLED";

    private readonly string _root = Directory.CreateTempSubdirectory("hc-housekeeping").FullName;
    private readonly ImageOptions _options;
    private readonly HostTools _tools = new();
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly LegacyComposeUpdater _compose;
    private readonly LegacyImageUpdater _images;

    public AgentUpdatesHousekeepingTests()
    {
        _options = new ImageOptions(_root)
        {
            HousekeepingConfig = Path.Combine(_root, "docker-housekeeping.conf"),
            HousekeepingScript = Path.Combine(_root, "docker-housekeeping"),
            UpdaterScript = Path.Combine(_root, "dockerweb-update"),
        };
        File.WriteAllText(_options.HousekeepingScript, "#!/bin/bash");
        File.WriteAllText(_options.UpdaterScript, "#!/bin/bash");
        var composeRoot = Directory.CreateDirectory(Path.Combine(_root, "compose")).FullName;
        _compose = new LegacyComposeUpdater(new AgentState(new AgentConfig { ComposeRoot = composeRoot }, _key), _tools, _options);
        _images = new LegacyImageUpdater(_tools, _options);
    }

    public void Dispose()
    {
        _key.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData("COMPOSE_ENABLED=\"true\"")]
    [InlineData("export COMPOSE_ENABLED=auto   # by hand")]
    public void Line_added_behind_the_own_one_is_switched_off_as_well(string added)
    {
        var off = HousekeepingSwitch.Rewrite("COMPOSE_ENABLED=\"auto\"\nMAIL_TO=\"\"\n", Compose, "by HostControl", enabled: false)!;
        var overridden = off + added + "\n";
        Assert.NotEqual("false", HousekeepingSwitch.Value(overridden, Compose));

        var again = HousekeepingSwitch.Rewrite(overridden, Compose, "by HostControl", enabled: false)!;
        Assert.Equal("false", HousekeepingSwitch.Value(again, Compose));
        Assert.Contains(HousekeepingSwitch.OwnMarker, again.TrimEnd().Split('\n')[^1]);
        Assert.Single(again.Split('\n'), l => l.Contains(HousekeepingSwitch.OwnMarker, StringComparison.Ordinal));
        Assert.Null(HousekeepingSwitch.Rewrite(again, Compose, "by HostControl", enabled: false));
        Assert.Equal("COMPOSE_ENABLED=\"auto\"\nMAIL_TO=\"\"\n" + added + "\n", HousekeepingSwitch.Rewrite(again, Compose, "", enabled: true));
    }

    [Fact]
    public void Own_line_that_was_edited_to_true_is_written_again()
    {
        var off = HousekeepingSwitch.Rewrite("", Compose, "by HostControl", enabled: false)!;
        var again = HousekeepingSwitch.Rewrite(off.Replace("\"false\"", "\"true\""), Compose, "by HostControl", enabled: false);
        Assert.Equal(off, again);
    }

    [Fact]
    public async Task Housekeeping_without_a_config_file_is_reported_and_switched_off()
    {
        // The script's defaults are "auto": it updates although there is no config.
        Assert.Equal(new LegacyComposeUpdaterInfo(true, false), await _compose.ReadAsync(default));
        Assert.True((await _images.ReadAsync(default))!.HousekeepingActive);

        var (ok, text) = await _compose.SetAsync(enabled: false, default);
        Assert.True(ok, text);
        Assert.Contains("switched off", text);
        (ok, text) = await _images.SetAsync(enabled: false, default);
        Assert.True(ok, text);
        Assert.Equal(new LegacyComposeUpdaterInfo(false, true), await _compose.ReadAsync(default));
        Assert.Equal(new LegacyImageUpdaterInfo(false, false, true), await _images.ReadAsync(default));

        (ok, text) = await _compose.SetAsync(enabled: true, default);
        Assert.True(ok, text);
        Assert.Equal(new LegacyComposeUpdaterInfo(true, false), await _compose.ReadAsync(default));
    }

    [Fact]
    public async Task Every_word_the_script_takes_for_yes_counts()
    {
        File.WriteAllText(_options.HousekeepingConfig, "DOCKERWEB_ENABLED=on\nCOMPOSE_ENABLED=on\n");
        Assert.True((await _images.ReadAsync(default))!.HousekeepingActive);
        Assert.True((await _compose.ReadAsync(default))!.HousekeepingActive);
    }

    [Fact]
    public async Task Host_without_housekeeping_gets_no_config_file()
    {
        File.Delete(_options.HousekeepingScript);
        Assert.Null(await _compose.ReadAsync(default));
        var (ok, _) = await _compose.SetAsync(enabled: false, default);
        Assert.True(ok);
        Assert.False(File.Exists(_options.HousekeepingConfig));
    }

    [Fact]
    public async Task Config_that_cannot_be_written_completely_stays_as_it_was()
    {
        const string conf = "COMPOSE_ENABLED=\"auto\"\nMAIL_SMTP_HOST=\"mail\"\n";
        File.WriteAllText(_options.HousekeepingConfig, conf);
        _tools.CopyError = "cp: cannot create regular file: No space left on device";
        var (ok, text) = await _compose.SetAsync(enabled: false, default);
        Assert.False(ok);
        Assert.Contains("No space left", text);
        Assert.Equal(conf, File.ReadAllText(_options.HousekeepingConfig));

        _tools.CopyError = null;
        (ok, text) = await _compose.SetAsync(enabled: false, default);
        Assert.True(ok, text);
        // The new file took owner and mode of the old one before the content (it can hold the SMTP password) went in.
        Assert.Equal((_options.HousekeepingConfig, 0L), (_tools.CopiedFrom, _tools.SizeOfCopy));
        Assert.Equal(["docker-housekeeping", "docker-housekeeping.conf", "dockerweb-update"], Directory.GetFiles(_root).Select(Path.GetFileName).Order());
    }
}

/// <summary>The host's tools around docker-housekeeping: the timer of dockerweb-update, and "cp --attributes-only", which creates an empty file.</summary>
internal sealed class HostTools : IProcessRunner
{
    public bool TimerEnabled { get; set; }
    public List<string> Calls { get; } = [];
    public string? CopyError { get; set; }
    public string? CopiedFrom { get; private set; }
    public long SizeOfCopy { get; private set; } = -1;

    public Task<ProcResult> RunAsync(string file, IReadOnlyList<string> args, TimeSpan timeout, string? workDir = null,
        Action<string>? onLine = null, CancellationToken ct = default, string? input = null)
    {
        Calls.Add(file + " " + string.Join(' ', args));
        if (file == "cp")
        {
            if (CopyError is not null) return Task.FromResult(new ProcResult(1, CopyError + "\n", false));
            CopiedFrom = args[^2];
            File.Create(args[^1]).Dispose();
            SizeOfCopy = new FileInfo(args[^1]).Length;
            return Task.FromResult(new ProcResult(0, "", false));
        }
        if (args[0] is "enable" or "disable") TimerEnabled = args[0] == "enable";
        return Task.FromResult(args[0] != "is-enabled" ? new ProcResult(0, "", false) : TimerEnabled ? new ProcResult(0, "enabled\n", false) : new ProcResult(1, "disabled\n", false));
    }
}
