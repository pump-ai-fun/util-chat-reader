using System.Text;
using System.IO.Pipes;

namespace ChatReader.Pipes;

/// <summary>
/// Shared helpers for named pipe servers (line-oriented protocol):
/// - WriteLineAsync: writes a single UTF-8 line + newline.
/// - AsyncLineReader: reads until newline and returns UTF-8 string without trailing CR.
/// </summary>
public static class NamedPipeServer
{
    private static readonly UTF8Encoding Utf8 = new(false);

    public static async Task WriteLineAsync(NamedPipeServerStream stream, string text, CancellationToken ct)
    {
        var bytes = Utf8.GetBytes(text + "\n");
        await stream.WriteAsync(bytes.AsMemory(0, bytes.Length), ct);
        await stream.FlushAsync(ct);
    }

    /// <summary>
    /// Minimal line reader that buffers until a '\n' is received, trimming a trailing '\r'.
    /// </summary>
    public sealed class AsyncLineReader
    {
        private readonly NamedPipeServerStream _stream;
        private readonly byte[] _buffer = new byte[1024];
        private int _bufStart = 0;
        private int _bufLen = 0;

        public AsyncLineReader(NamedPipeServerStream stream)
        {
            _stream = stream;
        }

        public async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            using var ms = new MemoryStream();
            while (true)
            {
                if (_bufLen > 0)
                {
                    int idx = Array.IndexOf(_buffer, (byte)'\n', _bufStart, _bufLen);
                    if (idx >= 0)
                    {
                        int take = idx - _bufStart;
                        if (take > 0) ms.Write(_buffer, _bufStart, take);
                        _bufStart = idx + 1;
                        _bufLen -= (take + 1);
                        var bytes = ms.ToArray();
                        int end = bytes.Length;
                        if (end > 0 && bytes[end - 1] == (byte)'\r') end--;
                        return Utf8.GetString(bytes, 0, end);
                    }
                    ms.Write(_buffer, _bufStart, _bufLen);
                    _bufStart = 0; _bufLen = 0;
                }

                int n = await _stream.ReadAsync(_buffer.AsMemory(0, _buffer.Length), ct);
                if (n == 0)
                {
                    if (ms.Length == 0) return null;
                    var bytes = ms.ToArray();
                    int end = bytes.Length;
                    if (end > 0 && bytes[end - 1] == (byte)'\r') end--;
                    return Utf8.GetString(bytes, 0, end);
                }
                _bufStart = 0; _bufLen = n;
            }
        }
    }
}
