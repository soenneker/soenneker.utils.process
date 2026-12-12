using Microsoft.Extensions.Logging;
using System;
using System.Diagnostics;

namespace Soenneker.Utils.Process.Dtos;

internal sealed class DetachedProcessState(ILogger logger, bool log, Action<string>? outputCallback, Action<string>? errorCallback)
{
    public void OnOutput(object? sender, DataReceivedEventArgs e)
    {
        if (e.Data is not { } data)
            return;

        try
        {
            outputCallback?.Invoke(data);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Detached process output callback failed");
        }

        if (log)
            ProcessUtil.LogInformationData(logger, data);
    }

    public void OnError(object? sender, DataReceivedEventArgs e)
    {
        if (e.Data is not { } data)
            return;

        try
        {
            errorCallback?.Invoke(data);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Detached process error callback failed");
        }

        if (log)
            ProcessUtil.LogErrorData(logger, data);
    }
}
