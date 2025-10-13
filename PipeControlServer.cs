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

    private async Task RunAsync()
    {
        try
        {
            while (!_ct.IsCancellationRequested && !_disposed)
            {
                try
                {
                    _server = await CreateServerAsync();
                    using var reader = new StreamReader(_server, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
                    while (!_ct.IsCancellationRequested && _server.IsConnected)
                    {
                        string? line = null;
                        try { line = await reader.ReadLineAsync(); }
                        catch (IOException) { break; }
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
                        try { await WriteLineAsync(_server, reply, _ct); } catch { }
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
                    _server = null;
                    // Loop to accept new client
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
