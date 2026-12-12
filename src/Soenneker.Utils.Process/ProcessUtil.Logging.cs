using Microsoft.Extensions.Logging;

namespace Soenneker.Utils.Process;

public sealed partial class ProcessUtil
{
    [LoggerMessage(EventId = 0, Level = LogLevel.Information, Message = "{Data}")]
    internal static partial void LogInformationData(ILogger logger, string data);

    [LoggerMessage(EventId = 0, Level = LogLevel.Error, Message = "{Data}")]
    internal static partial void LogErrorData(ILogger logger, string data);

    [LoggerMessage(EventId = 0, Level = LogLevel.Information, Message = "{Line}")]
    private static partial void LogInformationLine(ILogger logger, string line);

    [LoggerMessage(EventId = 0, Level = LogLevel.Warning, Message = "{Line}")]
    private static partial void LogWarningLine(ILogger logger, string line);

    [LoggerMessage(EventId = 0, Level = LogLevel.Error, Message = "{Line}")]
    private static partial void LogErrorLine(ILogger logger, string line);

    [LoggerMessage(EventId = 0, Level = LogLevel.Information, Message = "[stdout] {Line}")]
    private static partial void LogStandardOutput(ILogger logger, string line);

    [LoggerMessage(EventId = 0, Level = LogLevel.Warning, Message = "[stderr] {Line}")]
    private static partial void LogStandardError(ILogger logger, string line);

    [LoggerMessage(EventId = 0, Level = LogLevel.Information, Message = "🟢 Starting: {file} {args} (in {cwd})")]
    private static partial void LogStarting(ILogger logger, string file, string args, string cwd);

    [LoggerMessage(EventId = 0, Level = LogLevel.Information, Message = "🟢 Running command: {command} (in {cwd})")]
    private static partial void LogBash(ILogger logger, string command, string cwd);

    [LoggerMessage(EventId = 0, Level = LogLevel.Information, Message = "🔧 Running CMD command: {Command} (in {Cwd})")]
    private static partial void LogCmd(ILogger logger, string command, string cwd);

    [LoggerMessage(EventId = 0, Level = LogLevel.Information, Message = "Started process '{FileName}' with arguments '{Arguments}' (PID {Pid})")]
    private static partial void LogStarted(ILogger logger, string fileName, string arguments, int pid);

    [LoggerMessage(EventId = 0, Level = LogLevel.Information, Message = "{Name} is {State}")]
    private static partial void LogRunning(ILogger logger, string name, string state);
}
