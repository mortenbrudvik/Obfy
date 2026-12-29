using System.Diagnostics;

namespace Obfy.VisualStudio.Services;

/// <summary>Structured outcome from running the <c>obfy</c> CLI process.</summary>
public sealed record ObfyCliRunResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    TimeSpan Elapsed,
    bool Cancelled)
{
    public bool Succeeded => !Cancelled && ExitCode == 0;
}

/// <summary>Abstraction for running the <c>obfy</c> CLI from Visual Studio commands.</summary>
public interface IObfyCliRunner
{
    Task<ObfyCliRunResult> RunAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        Action<string>? onOutputLine,
        CancellationToken cancellationToken);
}

/// <summary>Executes <c>obfy</c> out-of-process with live stdout/stderr streaming and cancellation support.</summary>
public sealed class ObfyCliRunner : IObfyCliRunner
{
    public async Task<ObfyCliRunResult> RunAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        Action<string>? onOutputLine,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(arguments);

        var psi = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
                ? Environment.CurrentDirectory
                : workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        var sw = Stopwatch.StartNew();
        using var process = new Process { StartInfo = psi };

        var stdoutLines = new List<string>();
        var stderrLines = new List<string>();
        var gate = new object();

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (gate) stdoutLines.Add(e.Data);
            onOutputLine?.Invoke(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (gate) stderrLines.Add(e.Data);
            onOutputLine?.Invoke(e.Data);
        };

        if (!process.Start())
            throw new InvalidOperationException($"Failed to start Obfy CLI: {executablePath}");

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var cancelled = false;
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Best-effort process cleanup on cancellation.
            }
        }

        sw.Stop();
        string stdout;
        string stderr;
        lock (gate)
        {
            stdout = string.Join(Environment.NewLine, stdoutLines);
            stderr = string.Join(Environment.NewLine, stderrLines);
        }

        return new ObfyCliRunResult(
            ExitCode: cancelled ? -1 : process.ExitCode,
            StandardOutput: stdout,
            StandardError: stderr,
            Elapsed: sw.Elapsed,
            Cancelled: cancelled);
    }
}
