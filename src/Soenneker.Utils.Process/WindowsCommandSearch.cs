using System;
using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Soenneker.Utils.Process;

internal static partial class WindowsCommandSearch
{
    // A null result defers unusual paths and network searches to the time-limited where.exe probe.
    internal static bool? Find(string command, CancellationToken token)
    {
        char[] buffer = ArrayPool<char>.Shared.Rent(32768);
        try
        {
            Span<char> extensions = stackalloc char[512];
            uint length = GetEnvironmentVariableW("PATHEXT", extensions, (uint)extensions.Length);
            if (length == 0 || length >= extensions.Length)
                return null;

            uint size = GetEnvironmentVariableW("PATH", buffer, (uint)buffer.Length);
            if (size >= buffer.Length)
                return null;

            ReadOnlySpan<char> path = buffer.AsSpan(0, (int)size);
            if (path.Contains(@"\\", StringComparison.Ordinal) || path.Contains('"'))
                return null;

            ReadOnlySpan<char> suffixes = extensions[..(int)length];
            Span<char> candidate = stackalloc char[1024];
            bool tryExe = !Path.HasExtension(command) && HasExeExtension(suffixes);
            if (tryExe)
            {
                bool? executable = Search(path, command, ".exe", candidate, token);
                if (executable != false)
                    return executable;
            }

            bool? exact = Search(path, command, default, candidate, token);
            if (exact != false)
                return exact;

            foreach (Range range in suffixes.Split(';'))
            {
                ReadOnlySpan<char> extension = suffixes[range].Trim();
                if (extension.IsEmpty || (tryExe && extension.Equals(".EXE", StringComparison.OrdinalIgnoreCase)))
                    continue;

                bool? result = Search(path, command, extension, candidate, token);
                if (result != false)
                    return result;
            }

            return false;
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    private static bool HasExeExtension(ReadOnlySpan<char> suffixes)
    {
        foreach (Range range in suffixes.Split(';'))
        {
            if (suffixes[range].Trim().Equals(".EXE", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool? Search(ReadOnlySpan<char> path, string command, ReadOnlySpan<char> extension, Span<char> candidate,
        CancellationToken token)
    {
        // An empty first directory checks the current directory before PATH.
        ReadOnlySpan<char> directory = default;
        var directories = path.Split(';');
        do
        {
            token.ThrowIfCancellationRequested();
            if (!Path.TryJoin(directory, command, candidate, out int written) || extension.Length >= candidate.Length - written)
                return null;

            extension.CopyTo(candidate[written..]);
            candidate[written + extension.Length] = '\0';
            uint attributes = GetFileAttributesW(candidate);
            if (attributes != uint.MaxValue && (attributes & (uint)FileAttributes.Directory) == 0)
                return true;

            if (!directories.MoveNext())
                return false;

            directory = path[directories.Current].Trim();
        } while (true);
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetEnvironmentVariableW(string name, Span<char> buffer, uint size);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetFileAttributesW(ReadOnlySpan<char> path);
}
