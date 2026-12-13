using System;
using System.Buffers;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Utils.Process;

internal sealed class ProcessLineReader(StreamReader reader, string? prefix = null) : IDisposable
{
    private readonly char[] _buffer = ArrayPool<char>.Shared.Rent(4096);
    private StringBuilder? _partial;
    private int _position;
    private int _count;
    private bool _afterCr;

    public Task<int> Read(CancellationToken token) => reader.ReadAsync(_buffer.AsMemory(), token).AsTask();

    public void SetCount(int count)
    {
        _position = 0;
        _count = count;
    }

    public string? NextLine()
    {
        if (_count == 0)
            return _partial is { Length: > 0 } ? FinishLine(default) : null;

        if (_afterCr && _position < _count)
        {
            if (_buffer[_position] == '\n')
                _position++;
            _afterCr = false;
        }

        ReadOnlySpan<char> remaining = _buffer.AsSpan(_position, _count - _position);
        int end = remaining.IndexOfAny('\r', '\n');
        if (end < 0)
        {
            if (!remaining.IsEmpty)
            {
                _partial ??= new StringBuilder(remaining.Length + (prefix?.Length ?? 0));
                if (_partial.Length == 0)
                    _partial.Append(prefix);
                _partial.Append(remaining);
            }
            _position = _count;
            return null;
        }

        _afterCr = remaining[end] == '\r';
        _position += end + 1;
        return FinishLine(remaining[..end]);
    }

    private string FinishLine(ReadOnlySpan<char> tail)
    {
        if (_partial is not { Length: > 0 })
            return prefix is null ? tail.ToString() : string.Concat(prefix.AsSpan(), tail);

        string line = _partial.Append(tail).ToString();
        _partial.Clear();
        return line;
    }

    public void Dispose() => ArrayPool<char>.Shared.Return(_buffer);
}
