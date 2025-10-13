using System.IO.Pipes;
using System.Text;
using Serilog;

namespace ChatReader;

/// <summary>
/// Simple line-oriented control server over a named pipe for issuing commands to the running reader.
/// Supported commands (case-insensitive):
///   start
///   end
/// Replies with 'OK' on success or 'ERROR' on unsupported/failed command.
/// Server keeps running across client disconnects.
/// </summary>
public sealed class PipeControlServer : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly CancellationToken _ct;
    private readonly Func<string, Task<string>> _handler;
    private NamedPipeServerStream? _server;
    private Task? _loopTask;
    private bool _disposed;

    public PipeControlServer(string pipeName, Func<string, Task<string>> handler, CancellationToken ct)
    {
        _pipeName = pipeName;
        _handler = handler;
        _ct = ct;
        _loopTask = RunAsync();
    }

    private async Task<NamedPipeServerStream> CreateServerAsync()
    {
        var server = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await server.WaitForConnectionAsync(_ct);
        Log.Information("Client connected to control pipe '{Pipe}'", _pipeName);
        return server;
    }

    private static async Task WriteLineAsync(NamedPipeServerStream stream, string text, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(text + "\n");
        await stream.WriteAsync(bytes.AsMemory(0, bytes.Length), ct);
        await stream.FlushAsync(ct);
    }

    private sealed class AsyncLineReader
    {
        private readonly NamedPipeServerStream _stream;
        private readonly byte[] _buffer = new byte[1024];
        private int _bufStart = 0;
        private int _bufLen = 0;
        private static readonly UTF8Encoding Utf8 = new(false);

        public AsyncLineReader(NamedPipeServerStream stream) => _stream = stream;

        public async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            using var ms = new MemoryStream();
            while (true)
            {
                // Scan existing buffer for newline
                if (_bufLen > 0)
                {
                    int idx = Array.IndexOf(_buffer, (byte)'\n', _bufStart, _bufLen);
                    if (idx >= 0)
                    {
                        int take = idx - _bufStart;
                        if (take > 0) ms.Write(_buffer, _bufStart, take);
                        _bufStart = idx + 1; // move past \n
                        _bufLen -= (take + 1);
                        // decode and trim CR
                        var bytes = ms.ToArray();
                        int end = bytes.Length;
                        if (end > 0 && bytes[end - 1] == (byte)'\r') end--;
                        return Utf8.GetString(bytes, 0, end);
                    }
                    // no newline, consume all currently buffered bytes
                    ms.Write(_buffer, _bufStart, _bufLen);
                    _bufStart = 0; _bufLen = 0;
                }

                // Need more data
                int n = await _stream.ReadAsync(_buffer.AsMemory(0, _buffer.Length), ct);
                if (n == 0)
                {
                    // EOF / disconnect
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

    private async Task RunAsync()
    {
        try
        {
            while (!_ct.IsCancellationRequested && !_disposed)
            {
                try
                {
                    _server = await CreateServerAsync();
                    var lineReader = new AsyncLineReader(_server);
                    while (!_ct.IsCancellationRequested && _server.IsConnected)
                    {
                        string? line = null;
                        try { line = await lineReader.ReadLineAsync(_ct); }
                        catch (IOException ioEx)
                        {
                            Log.Information(ioEx, "Control pipe read failed (client likely disconnected). Restarting listener.");
                            break; // recreate server
                        }
                        catch (ObjectDisposedException odEx)
                        {
                            Log.Debug(odEx, "Control pipe disposed during read.");
                            break;
                        }
                        if (line == null) break; // disconnect
                        line = line.Trim();
                        Log.Information("Control RX: {Cmd}", line);
                        string reply;
                        if (line.Length == 0)
                        {
                            reply = "ERROR";
                        }
                        else
                        {
                            try { reply = await _handler(line); }
                            catch (Exception ex) { Log.Warning(ex, "Control handler failed for input: {Input}", line); reply = "ERROR"; }
                        }
                        Log.Information("Control TX: {Reply}", reply);
                        try { await WriteLineAsync(_server, reply, _ct); }
                        catch (IOException ioEx)
                        {
                            Log.Information(ioEx, "Control pipe write failed (Pipe is broken). Restarting listener.");
                            break;
                        }
                        catch (ObjectDisposedException odEx)
                        {
                            Log.Debug(odEx, "Control pipe disposed during write.");
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    Log.Warning(ex, "PipeControlServer loop error");
                }
                finally
                {
                    try { _server?.Dispose(); } catch { }
                    _server = null; // accept new client
                }
            }
        }
        finally { }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        try { if (_server != null) _server.Dispose(); } catch { }
        try { if (_loopTask != null) await _loopTask; } catch { }
    }
}
