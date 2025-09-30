using System.IO.Pipes;
using System.Text;

namespace ChatReader;

public interface IEventSink : IAsyncDisposable
{
    Task EmitAsync(string line, CancellationToken ct = default);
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

/// <summary>Named pipe (server) sink. Creates (server) and writes each event line.</summary>
public sealed class PipeEventSink : IEventSink
{
    private readonly string _pipeName;
    private readonly NamedPipeServerStream _pipe;
    private readonly SemaphoreSlim _gate = new(1,1);

    public PipeEventSink(string pipeName)
    {
        _pipeName = pipeName;
        _pipe = new NamedPipeServerStream(_pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        _ = WaitForConnectionAsync();
    }

    private async Task WaitForConnectionAsync()
    {
        try { await _pipe.WaitForConnectionAsync(); } catch { }
    }

    public async Task EmitAsync(string line, CancellationToken ct = default)
    {
        if (!_pipe.IsConnected) return; // drop until listener connects
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await _gate.WaitAsync(ct);
        try { await _pipe.WriteAsync(bytes.AsMemory(0, bytes.Length), ct); await _pipe.FlushAsync(ct); }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try { _pipe.Dispose(); }
        finally { _gate.Release(); _gate.Dispose(); }
    }
}
