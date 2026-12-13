using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.Task;

namespace Soenneker.Utils.Process;

public sealed partial class ProcessUtil
{
    public async IAsyncEnumerable<string> StreamLines(string fileName, string? workingDirectory = null, string? arguments = null,
        bool redirectOutput = true, bool redirectError = true, IDictionary<string, string>? environmentVariables = null, ILogger? logger = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments ?? string.Empty,
            RedirectStandardOutput = redirectOutput,
            RedirectStandardError = redirectError,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory))
            psi.WorkingDirectory = workingDirectory;

        if (environmentVariables is {Count: > 0})
        {
            foreach ((string key, string value) in environmentVariables)
                psi.Environment[key] = value;
        }

        using var process = new System.Diagnostics.Process();
        process.StartInfo = psi;

        if (!process.Start())
            throw new InvalidOperationException($"Failed to start process \"{fileName}\".");

        // Kill the whole tree if the token is canceled or the enumerator is disposed early.
        using CancellationTokenRegistration killRegistration = cancellationToken.Register(static p =>
            TryKillProcessTree((System.Diagnostics.Process)p!), process);

        try
        {
            await foreach (ProcessOutputLine line in ReadProcessLines(process, redirectOutput, redirectError, cancellationToken, errorPrefix: "[stderr] ").ConfigureAwait(false))
            {
                string payload = line.Content;
                if (logger is not null)
                {
                    if (line.StandardError)
                        LogWarningLine(logger, payload);
                    else
                        LogInformationLine(logger, payload);
                }

                yield return payload;
            }

            // Closing the output pipes does not mean the process has exited.
            await process.WaitForExitAsync(cancellationToken).NoSync();

            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Process \"{fileName}\" exited with code {process.ExitCode}.");
        }
        finally
        {
            // Also runs when the consumer stops enumerating before the process exits.
            TryKillProcessTree(process);
        }
    }

    private static async IAsyncEnumerable<ProcessOutputLine> ReadProcessLines(System.Diagnostics.Process process, bool redirectOutput,
        bool redirectError, [EnumeratorCancellation] CancellationToken cancellationToken, string? errorPrefix = null)
    {
        if (!redirectOutput && !redirectError)
            yield break;

        // At most one pending read per pipe. Alternate ready buffers so neither pipe can starve.
        using var stdout = redirectOutput ? new ProcessLineReader(process.StandardOutput) : null;
        using var stderr = redirectError ? new ProcessLineReader(process.StandardError, errorPrefix) : null;
        using var stop = cancellationToken.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : new CancellationTokenSource();
        Task<int>? output = null;
        Task<int>? error = null;
        bool preferError = false;

        try
        {
            output = stdout?.Read(stop.Token);
            error = stderr?.Read(stop.Token);
            while (output is not null || error is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (output is { IsCompleted: false } && error is { IsCompleted: false })
                    await Task.WhenAny(output, error).ConfigureAwait(false);

                bool isError = output is null || (error is { IsCompleted: true } && (preferError || !output.IsCompleted));
                ProcessLineReader reader = (isError ? stderr : stdout)!;
                int count = await (isError ? error : output)!.ConfigureAwait(false);
                reader.SetCount(count);
                while (reader.NextLine() is { } line)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return new ProcessOutputLine(line, standardError: isError);
                }

                Task<int>? next = count == 0 ? null : reader.Read(stop.Token);
                if (isError)
                    error = next;
                else
                    output = next;
                preferError = !isError;
            }
        }
        finally
        {
            if (output is not null || error is not null)
            {
                // Early disposal must not return a buffer while a read still owns it.
                TryKillProcessTree(process);
                await stop.CancelAsync().ConfigureAwait(false);
                if (output is not null)
                    await ObserveCompletion(output).ConfigureAwait(false);
                if (error is not null)
                    await ObserveCompletion(error).ConfigureAwait(false);
            }
        }
    }
}
