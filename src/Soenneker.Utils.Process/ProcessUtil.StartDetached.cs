using Microsoft.Extensions.Logging;
using Soenneker.Extensions.String;
using Soenneker.Utils.Process.Dtos;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Utils.Process;

public sealed partial class ProcessUtil
{
    private static readonly System.Text.UTF8Encoding s_inputEncoding = new(false);

    public ValueTask<System.Diagnostics.Process?> StartDetached(ProcessStartDto dto, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(dto);
        ArgumentException.ThrowIfNullOrWhiteSpace(dto.FileName);
        if (dto.ArgumentList is { Count: > 0 } && !string.IsNullOrEmpty(dto.Arguments))
            throw new ArgumentException("Specify ArgumentList or Arguments, not both.", nameof(dto));

        var psi = new ProcessStartInfo
        {
            FileName = dto.FileName,
            Arguments = dto.Arguments ?? string.Empty,
            WorkingDirectory = dto.WorkingDirectory.HasContent() ? dto.WorkingDirectory! : Environment.CurrentDirectory,
            UseShellExecute = false,
            CreateNoWindow = dto.CreateNoWindow,
            RedirectStandardInput = dto.RedirectStandardInput,
            RedirectStandardOutput = dto.RedirectStandardOutput || dto.OutputCallback is not null,
            RedirectStandardError = dto.RedirectStandardError || dto.ErrorCallback is not null
        };

        if (dto.RedirectStandardInput)
            psi.StandardInputEncoding = s_inputEncoding;
        if (dto.ArgumentList is not null)
            foreach (string argument in dto.ArgumentList)
                psi.ArgumentList.Add(argument);

        if (psi.RedirectStandardOutput)
            psi.StandardOutputEncoding = System.Text.Encoding.UTF8;

        if (psi.RedirectStandardError)
            psi.StandardErrorEncoding = System.Text.Encoding.UTF8;

        if (dto.EnvironmentVariables is { Count: > 0 })
        {
            foreach (KeyValuePair<string, string> kvp in dto.EnvironmentVariables)
            {
                psi.Environment[kvp.Key] = kvp.Value;
            }
        }

        var process = new System.Diagnostics.Process
        {
            StartInfo = psi,
            EnableRaisingEvents = true
        };

        DetachedProcessState? handlers = null;
        if ((psi.RedirectStandardOutput || psi.RedirectStandardError) && (dto.Log || dto.OutputCallback is not null || dto.ErrorCallback is not null))
        {
            handlers = new DetachedProcessState(_logger, dto.Log, dto.OutputCallback, dto.ErrorCallback);
            if (psi.RedirectStandardOutput)
                process.OutputDataReceived += handlers.OnOutput;
            if (psi.RedirectStandardError)
                process.ErrorDataReceived += handlers.OnError;
        }

        try
        {
            if (!process.Start())
            {
                if (dto.Log && _logger.IsEnabled(LogLevel.Error))
                    _logger.LogError("Failed to start process '{FileName}' with arguments '{Arguments}'", dto.FileName, psi.Arguments);

                process.Dispose();
                return ValueTask.FromResult<System.Diagnostics.Process?>(null);
            }

            if (dto.Log && _logger.IsEnabled(LogLevel.Information))
            {
                LogStarted(_logger, dto.FileName, psi.Arguments, process.Id);
            }

            if (psi.RedirectStandardOutput)
                process.BeginOutputReadLine();

            if (psi.RedirectStandardError)
                process.BeginErrorReadLine();

            CancellationTokenRegistration registration = default;
            if (cancellationToken.CanBeCanceled)
            {
                registration = cancellationToken.Register(static state =>
                {
                    var proc = (System.Diagnostics.Process)state!;

                    TryKillProcessTree(proc);
                }, process);
            }

            // Exited can fire before redirected output reaches EOF, or even before a handler is attached.
            // WaitForExitAsync handles both cases and lets callers await complete callback delivery.
            if (handlers is not null || cancellationToken.CanBeCanceled)
                _ = CleanupDetachedAfterExit(process, handlers, registration);
            return ValueTask.FromResult<System.Diagnostics.Process?>(process);
        }
        catch (Exception ex)
        {
            process.Dispose();

            if (dto.Log && _logger.IsEnabled(LogLevel.Error))
                _logger.LogError(ex, "Error starting process '{FileName}' with arguments '{Arguments}'", dto.FileName, psi.Arguments);

            return ValueTask.FromResult<System.Diagnostics.Process?>(null);
        }
    }

    private static async Task CleanupDetachedAfterExit(System.Diagnostics.Process process, DetachedProcessState? handlers,
        CancellationTokenRegistration registration)
    {
        try
        {
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // The caller may dispose the process before it exits.
        }
        finally
        {
            registration.Dispose();
            if (handlers is not null)
            {
                process.OutputDataReceived -= handlers.OnOutput;
                process.ErrorDataReceived -= handlers.OnError;
            }
        }
    }
}
