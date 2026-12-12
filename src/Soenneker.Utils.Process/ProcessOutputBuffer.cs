using System;
using System.Buffers;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Utils.Process;

internal sealed class ProcessOutputBuffer : IDisposable
{
    private byte[] _buffer = ArrayPool<byte>.Shared.Rent(4096);

    public int Length { get; private set; }

    public async Task Read(Stream stream, CancellationToken token)
    {
        while (true)
        {
            if (Length == _buffer.Length)
            {
                byte[] larger = ArrayPool<byte>.Shared.Rent(checked(Length + 1));
                _buffer.CopyTo(larger, 0);
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = larger;
            }

            int read = await stream.ReadAsync(_buffer.AsMemory(Length), token).ConfigureAwait(false);
            if (read == 0)
                return;

            Length += read;
        }
    }

    // Decode only the stream selected by the exit code. UTF-32 LE shares its prefix with UTF-16.
    public string Decode()
    {
        ReadOnlySpan<byte> bytes = _buffer.AsSpan(0, Length);
        return bytes switch
        {
            [0xEF, 0xBB, 0xBF, ..] => Encoding.UTF8.GetString(bytes[3..]),
            [0xFF, 0xFE, 0, 0, ..] => Encoding.UTF32.GetString(bytes[4..]),
            [0, 0, 0xFE, 0xFF, ..] => Encoding.GetEncoding(12001).GetString(bytes[4..]),
            [0xFF, 0xFE, ..] => Encoding.Unicode.GetString(bytes[2..]),
            [0xFE, 0xFF, ..] => Encoding.BigEndianUnicode.GetString(bytes[2..]),
            _ => Encoding.UTF8.GetString(bytes)
        };
    }

    public void Dispose() => ArrayPool<byte>.Shared.Return(_buffer);
}
