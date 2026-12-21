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
            return _partial is { Length: > 0 } ? FinishLine(0, 0) : null;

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
        int start = _position;
        _position += end + 1;
        return FinishLine(start, end);
    }

    private string FinishLine(int start, int length)
    {
        ReadOnlySpan<char> tail = _buffer.AsSpan(start, length);
        if (_partial is not { Length: > 0 })
            return prefix is null ? tail.ToString() : string.Concat(prefix.AsSpan(), tail);

        // Write the final segment directly into the result without growing the builder.
        string line = string.Create(_partial.Length + length, (Partial: _partial, Tail: _buffer.AsMemory(start, length)), static (destination, state) =>
        {
            int count = state.Partial.Length;
            state.Partial.CopyTo(0, destination, count);
            state.Tail.Span.CopyTo(destination[count..]);
        });
        _partial.Clear();
        return line;
    }

    public void Dispose() => ArrayPool<char>.Shared.Return(_buffer);
}
