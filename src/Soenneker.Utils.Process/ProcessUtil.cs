using Microsoft.Extensions.Logging;
using Soenneker.Utils.Process.Abstract;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Utils.Runtime;

namespace Soenneker.Utils.Process;

public sealed partial class ProcessUtil : IProcessUtil
{
    private readonly ILogger<ProcessUtil> _logger;

    private readonly bool _isWindows = RuntimeUtil.IsWindows();

    public ProcessUtil(ILogger<ProcessUtil> logger)
    {
        _logger = logger;
    }

    public async ValueTask<bool> CommandExists(string command, CancellationToken ct = default)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(command))
                return false;

            if (_isWindows)
            {
                if (command.AsSpan().IndexOfAny("\\/:*?\"; \0".AsSpan()) < 0 && WindowsCommandSearch.Find(command, ct) is bool found)
                    return found;

                return await Probe(CreateCaptureInfo("where.exe", command), TimeSpan.FromSeconds(2), ct).NoSync();
            }

            // Preserve login-shell resolution and pass the name as data.
            ProcessStartInfo info = CreateCaptureInfo("/usr/bin/env", "");
            info.ArgumentList.Add("bash");
            info.ArgumentList.Add("-lc");
            info.ArgumentList.Add("command -v -- \"$1\"");
            info.ArgumentList.Add("bash");
            info.ArgumentList.Add(command);
            return await Probe(info, TimeSpan.FromSeconds(2), ct).NoSync();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    public async ValueTask<bool> CommandExistsAndRuns(string command, string versionArgs = "--version", TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Starting the executable already performs command resolution.
            return await Probe(CreateCaptureInfo(command, versionArgs), timeout ?? TimeSpan.FromSeconds(3), cancellationToken).NoSync();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static async ValueTask<bool> Probe(ProcessStartInfo info, TimeSpan timeout, CancellationToken token)
    {
        using var process = new System.Diagnostics.Process { StartInfo = info };
        if (!process.Start())
            return false;

        CloseInput(process);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task completion = DrainAndWait(process, cancellation.Token);
        await AwaitCapture(process, completion, timeout, cancellation, token).NoSync();
        return process.ExitCode == 0;
    }

    private static ProcessStartInfo CreateCaptureInfo(string fileName, string arguments, string workingDirectory = "") => new()
    {
        FileName = fileName,
        Arguments = arguments,
        WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? string.Empty : workingDirectory,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        RedirectStandardInput = true,
        UseShellExecute = false,
        CreateNoWindow = true,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8
    };

    private static void CloseInput(System.Diagnostics.Process process)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The child may have already closed its end of the pipe.
        }
    }

    public async ValueTask<string> StartAndGetOutput(string fileName = "", string arguments = "", string workingDirectory = "", TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LogStarting(_logger, fileName, arguments, workingDirectory);

        using var process = new System.Diagnostics.Process { StartInfo = CreateCaptureInfo(fileName, arguments, workingDirectory) };
        if (!process.Start())
            throw new InvalidOperationException($"Failed to start '{fileName}'.");

        CloseInput(process);
        using var stdout = new ProcessOutputBuffer();
        using var stderr = new ProcessOutputBuffer();
        using var cancellation = timeout.HasValue ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : null;
        CancellationToken token = cancellation?.Token ?? cancellationToken;
        Task completion = Task.WhenAll(stdout.Read(process.StandardOutput.BaseStream, token), stderr.Read(process.StandardError.BaseStream, token),
            process.WaitForExitAsync(token));
        await AwaitCapture(process, completion, timeout, cancellation, cancellationToken).NoSync();

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"'{fileName} {arguments}' exited with {process.ExitCode}" +
                                                (stderr.Length > 0 ? Environment.NewLine + stderr.Decode() : string.Empty));

        return stdout.Decode();
    }

    private static async Task AwaitCapture(System.Diagnostics.Process process, Task completion, TimeSpan? timeout,
        CancellationTokenSource? cancellation, CancellationToken token)
    {
        try
        {
            if (timeout.HasValue)
                await completion.WaitAsync(timeout.Value, token).NoSync();
            else
                await completion.NoSync();
        }
        catch (Exception ex)
        {
            TryKillProcessTree(process);
            if (cancellation is not null)
                await cancellation.CancelAsync().NoSync();
            // Both readers must finish before their pooled buffers can be returned.
            await ObserveCompletion(completion).NoSync();
            token.ThrowIfCancellationRequested();
            if (ex is TimeoutException && timeout.HasValue)
                throw new TimeoutException($"Process '{process.StartInfo.FileName}' did not exit within {timeout.Value.TotalMilliseconds} ms.");
            throw;
        }
    }

    public ValueTask<List<string>> StartIfNotRunning(string name, string? directory = null, string? arguments = null, bool admin = false,
        bool waitForExit = false, TimeSpan? timeout = null, bool log = true, Dictionary<string, string>? environmentalVars = null,
        CancellationToken cancellationToken = default)
    {
        return IsRunning(name)
            ? ValueTask.FromResult(new List<string>(0))
            : Start(name, directory, arguments, admin, waitForExit, timeout, log, environmentalVars, cancellationToken);
    }

    public async ValueTask KillByNames(IEnumerable<string> processNames, bool waitForExit = false, CancellationToken cancellationToken = default)
    {
        foreach (string name in processNames)
        {
            await Kill(name, waitForExit, cancellationToken: cancellationToken)
                .NoSync();
        }
    }

    public async Task Kill(string name, bool waitForExit = false, CancellationToken cancellationToken = default)
    {
        System.Diagnostics.Process[] processes = System.Diagnostics.Process.GetProcessesByName(name);

        if (processes.Length == 0)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("No processes found with name '{Name}'", name);
            return;
        }

        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Killing first of {Count} process(es) named '{Name}'", processes.Length, name);
        System.Diagnostics.Process? first = null;

        try
        {
            first = processes[0];

            for (var i = 1; i < processes.Length; i++)
                processes[i]
                    .Dispose();

            await Kill(first, waitForExit, cancellationToken)
                .NoSync();
        }
        finally
        {
            // Ensure we release the handle for the process we waited on too.
            if (first is not null)
            {
                try
                {
                    first.Dispose();
                }
                catch
                {
                }
            }
        }
    }

    public async ValueTask KillThatStartWith(string prefix, bool waitForExit = false, CancellationToken cancellationToken = default)
    {
        System.Diagnostics.Process[] total = System.Diagnostics.Process.GetProcesses();
        var killed = 0;

        foreach (System.Diagnostics.Process process in total)
        {
            try
            {
                if (process.ProcessName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    await Kill(process, waitForExit, cancellationToken: cancellationToken)
                        .NoSync();
                    killed++;
                }
            }
            finally
            {
                process.Dispose();
            }
        }

        if (killed == 0)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("No processes found starting with '{Prefix}'", prefix);
        }
        else
        {
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("Killed {Count} process(es) starting with '{Prefix}'", killed, prefix);
        }
    }

    public Task Kill(System.Diagnostics.Process process, bool waitForExit = false, CancellationToken cancellationToken = default)
    {
        try
        {
            if (_logger.IsEnabled(LogLevel.Information))
                _logger.LogInformation("Killing process '{Name}' (PID {Id})...", process.ProcessName, process.Id);
            process.Kill(entireProcessTree: false);
        }
        catch (InvalidOperationException)
        {
            /* already exited */
        }
        catch (System.ComponentModel.Win32Exception)
        {
            /* access/privilege issues */
        }

        return waitForExit ? process.WaitForExitAsync(cancellationToken) : Task.CompletedTask;
    }

    public bool IsRunning(string name)
    {
        System.Diagnostics.Process[] processes = System.Diagnostics.Process.GetProcessesByName(name);
        bool running = processes.Length > 0;

        for (var i = 0; i < processes.Length; i++)
            processes[i]
                .Dispose();

        LogRunning(_logger, name, running ? "running" : "not running");

        return running;
    }

    public async ValueTask BashRun(string command, string workingDir, Dictionary<string, string>? environmentalVars = null,
        CancellationToken cancellationToken = default)
    {
        LogBash(_logger, command, workingDir);

        var startInfo = new ProcessStartInfo
        {
            FileName = "/bin/bash",
            Arguments = $"-lc \"{command.Replace("\"", "\\\"")}\"",
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };

        if (environmentalVars is { Count: > 0 })
        {
            foreach ((string k, string v) in environmentalVars)
                startInfo.Environment[k] = v;
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var proc = new System.Diagnostics.Process { StartInfo = startInfo };

        try
        {
            if (!proc.Start())
                throw new InvalidOperationException("Failed to start bash process.");

            if (!_logger.IsEnabled(LogLevel.Information) && !_logger.IsEnabled(LogLevel.Warning))
                await DrainAndWait(proc, cancellationToken).NoSync();
            else
            {
                await foreach (ProcessOutputLine line in ReadProcessLines(proc, true, true, cancellationToken).ConfigureAwait(false))
                {
                    if (line.StandardError)
                        LogStandardError(_logger, line.Content);
                    else
                        LogStandardOutput(_logger, line.Content);
                }

                await proc.WaitForExitAsync(cancellationToken).NoSync();
            }

            if (proc.ExitCode != 0)
                throw new InvalidOperationException($"Run failed with exit code {proc.ExitCode} for command: {command}");
        }
        finally
        {
            TryKillProcessTree(proc);
        }
    }

    public async ValueTask CmdRun(string command, string workingDirectory, Dictionary<string, string>? environmentalVars = null,
        CancellationToken cancellationToken = default)
    {
        LogCmd(_logger, command, workingDirectory);

        var startInfo = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c {command}",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };

        if (environmentalVars is { Count: > 0 })
        {
            foreach ((string k, string v) in environmentalVars)
                startInfo.Environment[k] = v;
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var proc = new System.Diagnostics.Process { StartInfo = startInfo };

        try
        {
            if (!proc.Start())
                throw new InvalidOperationException("Failed to start cmd.exe");

            if (!_logger.IsEnabled(LogLevel.Information) && !_logger.IsEnabled(LogLevel.Error))
                await DrainAndWait(proc, cancellationToken).NoSync();
            else
            {
                await foreach (ProcessOutputLine line in ReadProcessLines(proc, true, true, cancellationToken).ConfigureAwait(false))
                {
                    if (line.StandardError)
                        LogErrorLine(_logger, line.Content);
                    else
                        LogInformationLine(_logger, line.Content);
                }

                await proc.WaitForExitAsync(cancellationToken).NoSync();
            }

            if (proc.ExitCode != 0)
                throw new InvalidOperationException($"CMD '{command}' exited with code {proc.ExitCode}.");
        }
        finally
        {
            TryKillProcessTree(proc);
        }
    }

    private static void TryKillProcessTree(System.Diagnostics.Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best-effort cleanup during cancellation or early termination.
        }
    }
}
