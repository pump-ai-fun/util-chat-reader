using System.IO.Pipes;
using System.Text;
using Serilog;
using System.Collections.Concurrent;

namespace ChatReader;

public interface IEventSink : IAsyncDisposable
{
    Task EmitAsync(string line, CancellationToken ct = default);
}

public sealed class NullEventSink : IEventSink
{
    public Task EmitAsync(string line, CancellationToken ct = default) => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class PipeEventSink : IEventSink
{
    private readonly string _pipeName;
    private readonly object _clientsGate = new();
    private readonly List<NamedPipeServerStream> _clients = new();
    private readonly ConcurrentDictionary<NamedPipeServerStream, SemaphoreSlim> _clientGates = new();
    private readonly Queue<string> _pending = new();
    private volatile bool _disposed;

    // Write timeout per client to avoid blocking on non-reading clients
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromMilliseconds(750);

    public PipeEventSink(string pipeName)
    {
        _pipeName = pipeName;
        _ = AcceptLoopAsync();
    }

    private NamedPipeServerStream CreateServer()
    {
        return new NamedPipeServerStream(_pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_disposed)
            {
                var server = CreateServer();
                try
                {
                    await server.WaitForConnectionAsync();
                    int connected;
                    lock (_clientsGate) { _clients.Add(server); connected = _clients.Count; }
                    _clientGates[server] = new SemaphoreSlim(1, 1);
                    Log.Information("Client connected to data pipe '{Pipe}' (clients={Count})", _pipeName, connected);
                    _ = MonitorDisconnectAsync(server);
                    await FlushPendingToClientAsync(server);
                }
                catch
                {
                    try { server.Dispose(); } catch { }
                    if (_disposed) break;
                    await Task.Delay(100);
                }
            }
        }
        catch { }
    }

    private async Task MonitorDisconnectAsync(NamedPipeServerStream pipe)
    {
        var buf = new byte[1];
        try
        {
            while (pipe.IsConnected && !_disposed)
            {
                int n = await pipe.ReadAsync(buf.AsMemory(0, 1));
                if (n == 0) break;
            }
        }
        catch { }
        finally
        {
            int remaining;
            lock (_clientsGate) { _clients.Remove(pipe); remaining = _clients.Count; }
            if (_clientGates.TryRemove(pipe, out var sem)) { try { sem.Dispose(); } catch { } }
            try { pipe.Dispose(); } catch { }
            Log.Information("Data pipe disconnect detected. Removing client from '{Pipe}' (clients={Count})", _pipeName, remaining);
        }
    }

    private async Task FlushPendingToClientAsync(NamedPipeServerStream client)
    {
        while (client.IsConnected)
        {
            string? next = null;
            lock (_pending)
            {
                if (_pending.Count > 0) next = _pending.Dequeue();
            }
            if (next == null) break;
            var bytes = Encoding.UTF8.GetBytes(next + "\n");
            if (!_clientGates.TryGetValue(client, out var gate)) gate = new SemaphoreSlim(1, 1);
            await gate.WaitAsync();
            try
            {
                using var cts = new CancellationTokenSource(WriteTimeout);
                await client.WriteAsync(bytes.AsMemory(0, bytes.Length), cts.Token);
                await client.FlushAsync(cts.Token);
            }
            catch
            {
                // Put back and let another client flush later
                lock (_pending) { _pending.Enqueue(next); }
                break;
            }
            finally { gate.Release(); }
        }
    }

    public async Task EmitAsync(string line, CancellationToken ct = default)
    {
        List<NamedPipeServerStream> clientsSnapshot;
        lock (_clientsGate) { clientsSnapshot = _clients.ToList(); }
        if (clientsSnapshot.Count == 0)
        {
            lock (_pending) { _pending.Enqueue(line); }
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        foreach (var client in clientsSnapshot)
        {
            try
            {
                if (!_clientGates.TryGetValue(client, out var gate))
                {
                    gate = new SemaphoreSlim(1, 1);
                    _clientGates[client] = gate;
                }
                await gate.WaitAsync(ct);
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(WriteTimeout);
                    await client.WriteAsync(bytes.AsMemory(0, bytes.Length), cts.Token);
                    await client.FlushAsync(cts.Token);
                }
                finally { gate.Release(); }
            }
            catch
            {
                // Remove bad or non-responsive client
                lock (_clientsGate) { _clients.Remove(client); }
                if (_clientGates.TryRemove(client, out var sem)) { try { sem.Dispose(); } catch { } }
                try { client.Dispose(); } catch { }
                int remaining;
                lock (_clientsGate) { remaining = _clients.Count; }
                Log.Information("Data pipe write failed. Removing client from '{Pipe}' (clients={Count})", _pipeName, remaining);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        List<NamedPipeServerStream> clients;
        lock (_clientsGate) { clients = _clients.ToList(); _clients.Clear(); }
        foreach (var c in clients)
        {
            try { c.Dispose(); } catch { }
        }
        foreach (var kv in _clientGates) { try { kv.Value.Dispose(); } catch { } }
        _clientGates.Clear();
        await Task.CompletedTask;
    }
}
