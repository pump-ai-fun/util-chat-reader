using System.IO.Pipes;
using System.Text;
using Serilog;

namespace ChatReader;

public interface IEventSink : IAsyncDisposable
{
    Task EmitAsync(string line, CancellationToken ct = default);
}

/// <summary>No-op sink. Drops all events.</summary>
public sealed class NullEventSink : IEventSink
{
    public Task EmitAsync(string line, CancellationToken ct = default) => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>File sink (append lines, UTF8, auto-create dir).</summary>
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

/// <summary>Named pipe (server) sink. Buffers events until a client connects. Resilient to client disconnects.</summary>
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
        return new NamedPipeServerStream(_pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    }

    private async Task WaitForConnectionAsync()
    {
        try
        {
            await _pipe.WaitForConnectionAsync();
            Log.Information("Client connected to data pipe '{Pipe}'", _pipeName);
            await FlushPendingAsync();
        }
        catch { }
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
            catch (IOException)
            {
                // disconnected while flushing; requeue and recreate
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
                // "Pipe hasn't been connected yet" or similar race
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
        catch (IOException)
        {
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
            // e.g., "Pipe hasn't been connected yet" race; buffer and recreate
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
