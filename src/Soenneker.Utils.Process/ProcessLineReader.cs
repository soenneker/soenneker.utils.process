using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Utils.Process;

internal sealed class ProcessLineReader(StreamReader reader, string? prefix = null) : IDisposable
{
    private readonly char[] _buffer = ArrayPool<char>.Shared.Rent(4096);
    private char[]? _partial;
    private int _partialLength;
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
            return _partialLength != 0 ? FinishLine(0, 0) : null;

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
                int required = checked(_partialLength + remaining.Length);
                if (_partial is null || required > _partial.Length)
                {
                    char[] larger = ArrayPool<char>.Shared.Rent(required);
                    if (_partial is not null)
                    {
                        _partial.AsSpan(0, _partialLength).CopyTo(larger);
                        ArrayPool<char>.Shared.Return(_partial, clearArray: true);
                    }
                    _partial = larger;
                }
                remaining.CopyTo(_partial.AsSpan(_partialLength));
                _partialLength = required;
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
        if (_partialLength == 0)
            return prefix is null ? tail.ToString() : string.Concat(prefix.AsSpan(), tail);

        string line = string.Concat(prefix.AsSpan(), _partial.AsSpan(0, _partialLength), tail);
        _partialLength = 0;
        return line;
    }

    public void Dispose()
    {
        ArrayPool<char>.Shared.Return(_buffer);
        if (_partial is not null)
            ArrayPool<char>.Shared.Return(_partial, clearArray: true);
    }
}
