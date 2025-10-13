using System.IO.Pipes;
using System.Text;
using Serilog;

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

public sealed class FileEventSink : IEventSink
{
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1,1);

    public FileEventSink(string path)
    {
        _path = path;
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
    }

    public async Task EmitAsync(string line, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { await File.AppendAllTextAsync(_path, line + Environment.NewLine, Encoding.UTF8, ct); }
        finally { _gate.Release(); }
    }

    public ValueTask DisposeAsync()
    {
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }
}

public sealed class PipeEventSink : IEventSink
{
    private readonly string _pipeName;
    private NamedPipeServerStream _pipe;
    private readonly SemaphoreSlim _gate = new(1,1);
    private readonly object _recreateGate = new();
    private readonly Queue<string> _pending = new();

    public PipeEventSink(string pipeName)
    {
        _pipeName = pipeName;
        _pipe = CreateServer();
        _ = WaitForConnectionAsync();
    }

    private NamedPipeServerStream CreateServer()
    {
        // Duplex to allow a background read for disconnect detection
        return new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    }

    private async Task WaitForConnectionAsync()
    {
        try
        {
            await _pipe.WaitForConnectionAsync();
            Log.Information("Client connected to data pipe '{Pipe}'", _pipeName);
            _ = MonitorDisconnectAsync(_pipe);
            await FlushPendingAsync();
        }
        catch { }
    }

    private async Task MonitorDisconnectAsync(NamedPipeServerStream pipe)
    {
        var buf = new byte[1];
        try
        {
            while (pipe.IsConnected)
            {
                // This will block until client closes (returns 0) or errors
                int n = await pipe.ReadAsync(buf.AsMemory(0, 1));
                if (n == 0) break;
            }
        }
        catch { }
        finally
        {
            Log.Information("Data pipe disconnect detected. Recreating server '{Pipe}'", _pipeName);
            ResetServer();
        }
    }

    private async Task FlushPendingAsync()
    {
        while (_pipe.IsConnected)
        {
            string? next = null;
            lock (_pending)
            {
                if (_pending.Count > 0) next = _pending.Dequeue();
            }
            if (next == null) break;
            var bytes = Encoding.UTF8.GetBytes(next + "\n");
            await _gate.WaitAsync();
            try
            {
                await _pipe.WriteAsync(bytes.AsMemory(0, bytes.Length));
                await _pipe.FlushAsync();
            }
            catch (IOException ioEx)
            {
                Log.Information(ioEx, "Data pipe write failed while flushing (Pipe is broken). Recreating server.");
                lock (_pending) { _pending.Enqueue(next); }
                ResetServer();
                break;
            }
            catch (ObjectDisposedException)
            {
                lock (_pending) { _pending.Enqueue(next); }
                ResetServer();
                break;
            }
            catch (InvalidOperationException)
            {
                lock (_pending) { _pending.Enqueue(next); }
                ResetServer();
                break;
            }
            finally { _gate.Release(); }
        }
    }

    private void ResetServer()
    {
        lock (_recreateGate)
        {
            try { _pipe.Dispose(); } catch { }
            _pipe = CreateServer();
            _ = WaitForConnectionAsync();
        }
    }

    public async Task EmitAsync(string line, CancellationToken ct = default)
    {
        if (!_pipe.IsConnected)
        {
            lock (_pending) { _pending.Enqueue(line); }
            return;
        }
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await _gate.WaitAsync(ct);
        try
        {
            await _pipe.WriteAsync(bytes.AsMemory(0, bytes.Length), ct);
            await _pipe.FlushAsync(ct);
        }
        catch (IOException ioEx)
        {
            Log.Information(ioEx, "Data pipe write failed (Pipe is broken). Recreating server.");
            lock (_pending) { _pending.Enqueue(line); }
            ResetServer();
        }
        catch (ObjectDisposedException)
        {
            lock (_pending) { _pending.Enqueue(line); }
            ResetServer();
        }
        catch (InvalidOperationException)
        {
            lock (_pending) { _pending.Enqueue(line); }
            ResetServer();
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try { _pipe.Dispose(); }
        finally { _gate.Release(); _gate.Dispose(); }
    }
}
