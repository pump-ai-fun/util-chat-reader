using System.IO.Pipes;
using System.Text;
using Serilog;
using ChatReader.Pipes;

namespace ChatReader;

/// <summary>
/// Multi-client control pipe server that accepts simple line commands and returns an ACK string.
/// Each client connection is handled on its own task. The server continuously accepts new clients.
/// </summary>
public sealed class PipeControlServer : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly CancellationToken _ct;
    private readonly Func<string, Task<string>> _handler;
    private readonly List<Task> _clientHandlers = new();
    private Task? _acceptLoop;
    private bool _disposed;

    public PipeControlServer(string pipeName, Func<string, Task<string>> handler, CancellationToken ct)
    {
        _pipeName = pipeName;
        _handler = handler;
        _ct = ct;
        _acceptLoop = AcceptLoopAsync();
    }

    private NamedPipeServerStream CreateServerInstance()
    {
        // Allow multiple server instances for the same pipe name
        return new NamedPipeServerStream(_pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_ct.IsCancellationRequested && !_disposed)
            {
                var server = CreateServerInstance();
                try
                {
                    await server.WaitForConnectionAsync(_ct);
                    Log.Information("Client connected to control pipe '{Pipe}'", _pipeName);
                    var handlerTask = Task.Run(() => HandleClientAsync(server), _ct);
                    lock (_clientHandlers) { _clientHandlers.Add(handlerTask); }
                    _ = handlerTask.ContinueWith(t =>
                    {
                        lock (_clientHandlers) { _clientHandlers.Remove(t); }
                        try { server.Dispose(); } catch { }
                    });
                }
                catch (OperationCanceledException)
                {
                    try { server.Dispose(); } catch { }
                    break;
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Control accept loop error");
                    try { server.Dispose(); } catch { }
                    await Task.Delay(250, _ct);
                }
            }
        }
        finally { }
    }

    private async Task HandleClientAsync(NamedPipeServerStream server)
    {
        var lineReader = new NamedPipeServer.AsyncLineReader(server);
        while (!_ct.IsCancellationRequested && server.IsConnected)
        {
            string? line = null;
            try { line = await lineReader.ReadLineAsync(_ct); }
            catch (IOException ioEx)
            {
                Log.Information(ioEx, "Control pipe read failed (client likely disconnected).");
                break;
            }
            catch (ObjectDisposedException odEx)
            {
                Log.Debug(odEx, "Control pipe disposed during read.");
                break;
            }
            if (line == null) break;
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
            try { await NamedPipeServer.WriteLineAsync(server, reply, _ct); }
            catch (IOException ioEx)
            {
                Log.Information(ioEx, "Control pipe write failed (Pipe is broken). Ending client handler.");
                break;
            }
            catch (ObjectDisposedException odEx)
            {
                Log.Debug(odEx, "Control pipe disposed during write.");
                break;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        try { if (_acceptLoop != null) await _acceptLoop; } catch { }
        List<Task> handlers;
        lock (_clientHandlers) { handlers = _clientHandlers.ToList(); }
        try { await Task.WhenAll(handlers); } catch { }
    }
}
