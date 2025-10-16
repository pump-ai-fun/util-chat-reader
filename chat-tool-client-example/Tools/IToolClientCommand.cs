using System.IO.Pipes;
using System.Text;

namespace NamedPipeClientDemo.Tools;

public interface IToolClientCommand : IAsyncDisposable
{
    string Name { get; }
    Task ConnectAsync(string basePipeName, CancellationToken ct);
}

public sealed class ControlClient : IAsyncDisposable
{
    private NamedPipeClientStream? _control;
    private StreamReader? _reader;
    private readonly int _ackTimeoutMs;
    private readonly CancellationToken _ct;

    public ControlClient(int ackTimeoutMs, CancellationToken ct)
    {
        _ackTimeoutMs = ackTimeoutMs;
        _ct = ct;
    }

    public async Task ConnectAsync(string basePipeName)
    {
        _control = new NamedPipeClientStream(".", basePipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await _control.ConnectAsync(30000, _ct);
        _reader = new StreamReader(_control, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
    }

    private static async Task WriteLineAsync(NamedPipeClientStream stream, string text, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(text + "\n");
        await stream.WriteAsync(bytes, 0, bytes.Length, ct);
        await stream.FlushAsync(ct);
    }

    public async Task<bool> SendAndAckAsync(string verb)
    {
        if (_control == null || _reader == null) throw new InvalidOperationException("Control not connected");
        try { await WriteLineAsync(_control, verb, _ct); }
        catch (Exception ex) { Console.Error.WriteLine($"[CTRL] send '{verb}' failed: {ex.Message}"); return false; }
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            cts.CancelAfter(_ackTimeoutMs);
            var ack = await _reader.ReadLineAsync(cts.Token);
            Console.WriteLine($"[CTRL] {verb} -> {ack}");
            return string.Equals(ack, "OK", StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine($"[CTRL] {verb} -> (timeout waiting for ACK)");
            return false;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[CTRL] {verb} ACK failed: {ex.Message}");
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { _reader?.Dispose(); } catch { }
        try { _control?.Dispose(); } catch { }
        await Task.CompletedTask;
    }
}
