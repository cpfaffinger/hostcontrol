using System.Diagnostics;
using System.Text;

namespace HostControl.Agent;

public sealed record ProcResult(int ExitCode, string Output, bool TimedOut)
{
    public bool Ok => ExitCode == 0 && !TimedOut;
}

public interface IProcessRunner
{
    /// <summary>
    /// Runs a program with a fixed argument list (never through a shell). stdout and stderr are merged;
    /// <paramref name="input"/> is written to its stdin (closed right away without).
    /// </summary>
    Task<ProcResult> RunAsync(string file, IReadOnlyList<string> args, TimeSpan timeout, string? workDir = null,
        Action<string>? onLine = null, CancellationToken ct = default, string? input = null);
}

public sealed class ProcessRunner : IProcessRunner
{
    private const int MaxOutputChars = 2 * 1024 * 1024;

    /// <summary>How long the output of a stopped program is still read: a child it left behind may keep the pipes open.</summary>
    private static readonly TimeSpan DrainTime = TimeSpan.FromSeconds(2);

    /// <summary>Exit code reported when the program could not be started at all (not installed).</summary>
    public const int CannotStart = 127;

    public async Task<ProcResult> RunAsync(string file, IReadOnlyList<string> args, TimeSpan timeout, string? workDir = null,
        Action<string>? onLine = null, CancellationToken ct = default, string? input = null)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            WorkingDirectory = workDir ?? "/",
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["LC_ALL"] = "C";
        psi.Environment["NO_COLOR"] = "1";

        var output = new StringBuilder();
        var gate = new object();
        void Append(string? line)
        {
            if (line is null) return;
            lock (gate)
            {
                output.Append(line).Append('\n');
                // Trim in larger steps: removing from the front on every line copies megabytes per line.
                if (output.Length > MaxOutputChars + MaxOutputChars / 4) output.Remove(0, output.Length - MaxOutputChars);
            }
            onLine?.Invoke(line);
        }

        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) => Append(e.Data);
        proc.ErrorDataReceived += (_, e) => Append(e.Data);
        try
        {
            proc.Start();
        }
        catch (Exception ex)
        {
            return new ProcResult(CannotStart, $"cannot start {file}: {ex.Message}\n", false);
        }
        // Read before writing: a program that prints while it reads its input would block on a full pipe.
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var timedOut = false;
        try
        {
            // Detached: a program that does not read its input blocks the write, not the timeout.
            await Task.Run(() => WriteInput(proc, input), CancellationToken.None).WaitAsync(cts.Token);
            // Also waits until stdout and stderr are closed.
            await proc.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            timedOut = !ct.IsCancellationRequested;
            try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
            try
            {
                using var drain = new CancellationTokenSource(DrainTime);
                await proc.WaitForExitAsync(drain.Token);
            }
            catch (OperationCanceledException) { /* still open: take what has been read so far */ }
            Append(timedOut ? $"[hostcontrol] stopped after {timeout.TotalSeconds:0} s" : "[hostcontrol] cancelled");
        }
        string text;
        lock (gate) text = output.ToString();
        return new ProcResult(timedOut ? 124 : proc.HasExited ? proc.ExitCode : -1, text, timedOut);
    }

    private static void WriteInput(Process proc, string? input)
    {
        try
        {
            if (input is not null) proc.StandardInput.Write(input);
            proc.StandardInput.Close();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // the program exited (or was stopped) without reading it all
        }
    }
}
