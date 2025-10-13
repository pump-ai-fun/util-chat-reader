using System.IO.Pipes;
using System.Text;

namespace NamedPipeClientDemo;

public sealed class Voting : IAsyncDisposable
{
    public sealed class Config
    {
        public required string PipeName { get; init; }
        public string ControlPipeName => PipeName + "-control";
        public bool ReuseConnections { get; init; } = true;
        public int AckTimeoutMs { get; init; } = 4000;
    }

    private readonly Config _cfg;
    private readonly CancellationToken _ct;

    private NamedPipeClientStream? _data;
    private NamedPipeClientStream? _control;
    private StreamReader? _dataReader;
    private StreamReader? _controlReader;

    // single pending read for non-blocking read loop semantics
    private Task<string?>? _pendingDataRead;

    public Voting(Config cfg, CancellationToken ct)
    {
        _cfg = cfg;
        _ct = ct;
    }

    private async Task EnsureConnectedAsync()
    {
        if (_data != null && _control != null && _data.IsConnected && _control.IsConnected)
            return;

        await DisposeClientsAsync();

        _data = new NamedPipeClientStream(".", _cfg.PipeName, PipeDirection.In, PipeOptions.Asynchronous);
        _control = new NamedPipeClientStream(".", _cfg.ControlPipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await _data.ConnectAsync(30000, _ct);
        await _control.ConnectAsync(30000, _ct);

        _controlReader = new StreamReader(_control, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
        _dataReader = new StreamReader(_data, new UTF8Encoding(false));
        _pendingDataRead = null;
    }

    private static async Task WriteLineAsync(NamedPipeClientStream stream, string text, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(text + "\n");
        await stream.WriteAsync(bytes, 0, bytes.Length, ct);
        await stream.FlushAsync(ct);
    }

    private async Task<bool> SendAndAckAsync(string verb)
    {
        if (_control == null || _controlReader == null) throw new InvalidOperationException("Not connected");
        try
        {
            await WriteLineAsync(_control, verb, _ct);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[CTRL] send '{verb}' failed: {ex.Message}");
            return false;
        }
        try
        {
            var ackTask = _controlReader.ReadLineAsync();
            var completed = await Task.WhenAny(ackTask, Task.Delay(_cfg.AckTimeoutMs, _ct));
            if (completed == ackTask)
            {
                var ack = await ackTask;
                Console.WriteLine($"[CTRL] {verb} -> {ack}");
                return string.Equals(ack, "OK", StringComparison.OrdinalIgnoreCase);
            }
            Console.WriteLine($"[CTRL] {verb} -> (timeout waiting for ACK)");
            return false;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[CTRL] {verb} ACK failed: {ex.Message}");
            return false;
        }
    }

    public async Task<bool> StartAsync()
    {
        await EnsureConnectedAsync();
        var ok = await SendAndAckAsync("start");
        return ok;
    }

    public async Task<bool> EndAsync()
    {
        if (_control == null) return false;
        var ok = await SendAndAckAsync("end");
        // IMPORTANT: do not dispose here; caller may still need to read vote_result on the data pipe.
        // Disposal is handled by the caller (await using) or explicitly after WaitForVoteResultAsync.
        return ok;
    }

    /// <summary>
    /// Returns the next data line or null if timeout.
    /// </summary>
    public async Task<string?> ReadDataLineAsync(int timeoutMs)
    {
        if (_dataReader == null) return null;
        try
        {
            _pendingDataRead ??= _dataReader.ReadLineAsync();
            var completed = await Task.WhenAny(_pendingDataRead, Task.Delay(timeoutMs, _ct));
            if (completed == _pendingDataRead)
            {
                var line = await _pendingDataRead;
                _pendingDataRead = null;
                return line;
            }
            return null;
        }
        catch
        {
            _pendingDataRead = null;
            return null;
        }
    }

    /// <summary>
    /// Waits up to timeoutMs for a vote_result line and returns it (or null on timeout).
    /// </summary>
    public async Task<string?> WaitForVoteResultAsync(int timeoutMs = 2000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < until && !_ct.IsCancellationRequested)
        {
            var line = await ReadDataLineAsync(500);
            if (line == null) continue;
            if (line.StartsWith("vote_result|", StringComparison.Ordinal)) return line;
            // Optional: surface other data lines after end
            Console.WriteLine($"[DATA] {line}");
        }
        return null;
    }

    /// <summary>
    /// Waits up to timeoutMs for a vote_start line and returns it (or null on timeout).
    /// </summary>
    public async Task<string?> WaitForVoteStartAsync(int timeoutMs = 2000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < until && !_ct.IsCancellationRequested)
        {
            var line = await ReadDataLineAsync(500);
            if (line == null) continue;
            if (line.StartsWith("vote_start|", StringComparison.Ordinal)) return line;
            // Optional: surface other data lines after end
            Console.WriteLine($"[DATA] {line}");
        }
        return null;
    }

    private async Task DisposeClientsAsync()
    {
        _pendingDataRead = null;
        try { _dataReader?.Dispose(); } catch { }
        try { _controlReader?.Dispose(); } catch { }
        try { _data?.Dispose(); } catch { }
        try { _control?.Dispose(); } catch { }
        _dataReader = null; _controlReader = null; _data = null; _control = null;
        await Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await DisposeClientsAsync();
    }
}
