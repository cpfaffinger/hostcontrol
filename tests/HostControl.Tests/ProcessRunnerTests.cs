using System.Diagnostics;
using HostControl.Agent;

namespace HostControl.Tests;

/// <summary>The real process runner: its timeout must hold whatever the program does.</summary>
public sealed class ProcessRunnerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private static (string File, string[] Args) Shell(string windows, string unix) =>
        OperatingSystem.IsWindows() ? ("cmd", ["/c", windows]) : ("sh", ["-c", unix]);

    private static async Task<(ProcResult Result, TimeSpan Took)> RunAsync((string File, string[] Args) command, string? input = null)
    {
        var watch = Stopwatch.StartNew();
        var result = await new ProcessRunner().RunAsync(command.File, command.Args, Timeout, input: input);
        return (result, watch.Elapsed);
    }

    [Fact]
    public async Task Output_input_and_exit_code_are_passed_on()
    {
        var (file, args) = Shell("findstr x & exit 3", "cat; echo err >&2; exit 3");
        var result = await new ProcessRunner().RunAsync(file, args, TimeSpan.FromSeconds(30), input: "x1\nx2\n");
        Assert.Equal((3, false), (result.ExitCode, result.TimedOut));
        Assert.Contains("x1", result.Output);
        Assert.Contains("x2", result.Output);
    }

    [Fact]
    public async Task Timeout_holds_when_a_background_child_keeps_the_output_open()
    {
        var (result, took) = await RunAsync(Shell("start /b ping -n 20 127.0.0.1", "sleep 20 &"));
        Assert.True(result.TimedOut);
        Assert.True(took < Limit, $"took {took}");
    }

    [Fact]
    public async Task Timeout_holds_when_the_program_does_not_read_its_input()
    {
        var (result, took) = await RunAsync(Shell("ping -n 20 127.0.0.1", "sleep 20"), new string('x', 4 * 1024 * 1024));
        Assert.True(result.TimedOut);
        Assert.True(took < Limit, $"took {took}");
    }
}
