using System.IO.Pipes;
using System.Text;

namespace NamedPipeClientDemo.Tools;

public sealed class ListenTool : IToolClientCommand
{
    public string Name => "listen";

    private NamedPipeClientStream? _data;
    private StreamReader? _reader;
    private readonly ControlClient _control;
    private readonly CancellationToken _ct;
    private string? _basePipeName;

    private Func<string, Task>? _onEvent;
    private CancellationTokenSource? _runnerCts;
    private Task? _runnerTask;

    public ListenTool(ControlClient control, CancellationToken ct)
    {
        _control = control;
        _ct = ct;
    }

    public async Task ConnectAsync(string basePipeName, CancellationToken ct)
    {
        _basePipeName = basePipeName;
        _data = new NamedPipeClientStream(".", basePipeName + "-" + Name, PipeDirection.In, PipeOptions.Asynchronous);
        await _data.ConnectAsync(30000, ct);
        _reader = new StreamReader(_data, new UTF8Encoding(false));
    }

    private async Task<string?> ReadLineWithTimeoutAsync(int timeoutMs, CancellationToken linked)
    {
        if (_reader == null) return null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct, linked);
        cts.CancelAfter(timeoutMs);
        try { return await _reader.ReadLineAsync(cts.Token); }
        catch (OperationCanceledException) { return null; }
    }

    // Overload to support existing callers that don't have a linked token
    private Task<string?> ReadLineWithTimeoutAsync(int timeoutMs)
        => ReadLineWithTimeoutAsync(timeoutMs, CancellationToken.None);

    public async Task<string?> WaitForPrefixAsync(string prefix, int timeoutMs)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < until && !_ct.IsCancellationRequested)
        {
            var line = await ReadLineWithTimeoutAsync(500);
            if (line == null) continue;
            if (line.StartsWith(prefix, StringComparison.Ordinal)) return line;
            Console.WriteLine($"[LISTEN] {line}");
        }
        return null;
    }

    // Added optional commandsArg to forward to server (listen or listen:<arg>)
    public async Task ListenStartAsync(Func<string, Task> onEvent, CancellationToken ct, string? commandsArg = null)
    {
        if (onEvent == null) throw new ArgumentNullException(nameof(onEvent));
        if (_basePipeName == null) throw new InvalidOperationException("ListenTool not connected. Call ConnectAsync first.");
        // signal server to enable listen
        var verb = string.IsNullOrWhiteSpace(commandsArg) ? "listen" : $"listen:{commandsArg}";
        await _control.SendAndAckAsync(verb);

        _onEvent = onEvent;
        _runnerCts?.Cancel();
        _runnerCts?.Dispose();
        _runnerCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _ct);
        var linked = _runnerCts.Token;

        _runnerTask = Task.Run(async () =>
        {
            while (!linked.IsCancellationRequested)
            {
                try
                {
                    if (_reader == null || _data == null || !_data.IsConnected)
                    {
                        try { _reader?.Dispose(); _data?.Dispose(); } catch { }
                        _data = new NamedPipeClientStream(".", _basePipeName + "-" + Name, PipeDirection.In, PipeOptions.Asynchronous);
                        await _data.ConnectAsync(30000, linked);
                        _reader = new StreamReader(_data, new UTF8Encoding(false));
                    }

                    var line = await ReadLineWithTimeoutAsync(2000, linked);
                    if (line == null) continue;
                    try { await _onEvent!(line); } catch (Exception ex) { Console.Error.WriteLine($"[LISTEN] handler error: {ex.Message}"); }
                }
                catch (OperationCanceledException) { break; }
                catch { await Task.Delay(500, linked); }
            }
        }, linked);
    }

    public async Task ListenStopAsync()
    {
        try { _runnerCts?.Cancel(); } catch { }
        try { if (_runnerTask != null) await _runnerTask; } catch { }
        _runnerTask = null;
        _runnerCts?.Dispose();
        _runnerCts = null;
    }

    public async ValueTask DisposeAsync()
    {
        await ListenStopAsync();
        try { _reader?.Dispose(); } catch { }
        try { _data?.Dispose(); } catch { }
        await Task.CompletedTask;
    }
}
