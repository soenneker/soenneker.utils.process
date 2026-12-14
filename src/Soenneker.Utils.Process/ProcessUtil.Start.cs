using Microsoft.Extensions.Logging;
using Soenneker.Extensions.String;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Utils.Process;

public sealed partial class ProcessUtil
{
    public async ValueTask<List<string>> Start(string fileName, string? workingDirectory = null, string? arguments = null, bool admin = false,
        bool waitForExit = true, TimeSpan? timeout = null, bool log = true, Dictionary<string, string>? environmentalVars = null,
        CancellationToken cancellationToken = default)
    {
        bool runElevated = admin && _isWindows;
        bool captureOutput = waitForExit && !runElevated;

        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments ?? string.Empty,
            RedirectStandardOutput = captureOutput,
            RedirectStandardError = captureOutput,
            UseShellExecute = runElevated,
            CreateNoWindow = !runElevated
        };

        if (captureOutput)
        {
            psi.StandardOutputEncoding = System.Text.Encoding.UTF8;
            psi.StandardErrorEncoding = System.Text.Encoding.UTF8;
        }

        if (runElevated)
            psi.Verb = "runas";

        if (environmentalVars is { Count: > 0 })
        {
            foreach (KeyValuePair<string, string> pair in environmentalVars)
                psi.Environment[pair.Key] = pair.Value;
        }

        if (workingDirectory.HasContent())
            psi.WorkingDirectory = workingDirectory;

        using var process = new System.Diagnostics.Process { StartInfo = psi };
        List<string>? lines = captureOutput ? [] : null;
        Task? completion = null;

        try
        {
            if (!process.Start())
                throw new InvalidOperationException($"Failed to start process '{fileName}'.");

            if (!waitForExit)
                return [];

            if (captureOutput)
            {
                completion = CaptureLinesAndWait(process, lines!, _logger, log, cancellationToken);
            }
            else
            {
                completion = process.WaitForExitAsync(cancellationToken);
            }

            if (timeout.HasValue)
                await completion.WaitAsync(timeout.Value, cancellationToken).NoSync();
            else
                await completion.NoSync();

            if (process.ExitCode != 0)
            {
                string tail = lines is null ? string.Empty : GetTail(lines, 40);
                throw new InvalidOperationException(
                    $"Process '{fileName}' exited with code {process.ExitCode}.{(tail.Length > 0 ? Environment.NewLine + tail : string.Empty)}");
            }

            return lines ?? [];
        }
        catch (TimeoutException)
        {
            TryKillProcessTree(process);

            if (completion is not null)
                await ObserveCompletion(completion).NoSync();

            throw new TimeoutException($"Process '{fileName}' did not exit within {timeout!.Value.TotalMilliseconds} ms.");
        }
        catch (OperationCanceledException ex)
        {
            TryKillProcessTree(process);

            if (completion is not null)
                await ObserveCompletion(completion).NoSync();

            if (log && _logger.IsEnabled(LogLevel.Warning))
                _logger.LogWarning("Process '{Name}' was canceled.", fileName);

            throw new TaskCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (Exception ex)
        {
            if (log && _logger.IsEnabled(LogLevel.Error))
                _logger.LogError(ex, "Error while running process '{Name}'", fileName);

            string tail = lines is null ? string.Empty : GetTail(lines, 40);
            throw new InvalidOperationException($"Error running process '{fileName}'.{(tail.Length > 0 ? Environment.NewLine + tail : string.Empty)}", ex);
        }
    }

    public async ValueTask StartAndWait(string fileName, string? workingDirectory = null, string? arguments = null, bool admin = false,
        TimeSpan? timeout = null, bool log = true, Dictionary<string, string>? environmentalVars = null, CancellationToken cancellationToken = default)
    {
        bool runElevated = admin && _isWindows;
        bool redirectOutput = !runElevated;

        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments ?? string.Empty,
            RedirectStandardOutput = redirectOutput,
            RedirectStandardError = redirectOutput,
            UseShellExecute = runElevated,
            CreateNoWindow = !runElevated
        };

        if (runElevated)
            psi.Verb = "runas";

        if (environmentalVars is { Count: > 0 })
        {
            foreach (KeyValuePair<string, string> pair in environmentalVars)
                psi.Environment[pair.Key] = pair.Value;
        }

        if (workingDirectory.HasContent())
            psi.WorkingDirectory = workingDirectory;

        using var process = new System.Diagnostics.Process { StartInfo = psi };
        Task? completion = null;

        try
        {
            if (!process.Start())
                throw new InvalidOperationException($"Failed to start process '{fileName}'.");

            completion = redirectOutput ? DrainAndWait(process, cancellationToken) : process.WaitForExitAsync(cancellationToken);

            if (timeout.HasValue)
                await completion.WaitAsync(timeout.Value, cancellationToken).NoSync();
            else
                await completion.NoSync();

            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Process '{fileName}' exited with code {process.ExitCode}.");
        }
        catch (TimeoutException)
        {
            TryKillProcessTree(process);

            if (completion is not null)
                await ObserveCompletion(completion).NoSync();

            throw new TimeoutException($"Process '{fileName}' did not exit within {timeout!.Value.TotalMilliseconds} ms.");
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);

            if (log && _logger.IsEnabled(LogLevel.Warning))
                _logger.LogWarning("Process '{Name}' was canceled.", fileName);

            throw;
        }
        catch (Exception ex)
        {
            if (log && _logger.IsEnabled(LogLevel.Error))
                _logger.LogError(ex, "Error while running process '{Name}'", fileName);

            throw new InvalidOperationException($"Error running process '{fileName}'.", ex);
        }
    }

    private static async Task CaptureLinesAndWait(System.Diagnostics.Process process, List<string> lines, ILogger logger, bool log,
        CancellationToken cancellationToken)
    {
        // When logging is off the caller only needs the prefixed line.
        string? prefix = log ? null : "ERROR: ";
        await foreach (ProcessOutputLine line in ReadProcessLines(process, true, true, cancellationToken, prefix).ConfigureAwait(false))
        {
            lines.Add(log && line.StandardError ? string.Concat("ERROR: ", line.Content) : line.Content);

            if (log)
            {
                if (line.StandardError)
                    LogErrorData(logger, line.Content);
                else
                    LogInformationData(logger, line.Content);
            }
        }

        await process.WaitForExitAsync(cancellationToken).NoSync();
    }

    private static Task DrainAndWait(System.Diagnostics.Process process, CancellationToken token) =>
        Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, 16384, token),
            process.StandardError.BaseStream.CopyToAsync(Stream.Null, 16384, token), process.WaitForExitAsync(token));

    private static async Task ObserveCompletion(Task completion)
    {
        try
        {
            await completion.NoSync();
        }
        catch
        {
            // Preserve the original exception or early disposal.
        }
    }

    private static string GetTail(List<string> lines, int maxLines)
    {
        if (lines.Count == 0)
            return string.Empty;

        ReadOnlySpan<string> values = CollectionsMarshal.AsSpan(lines);
        int start = Math.Max(values.Length - maxLines, 0);
        return string.Join(Environment.NewLine, values[start..]);
    }
}
