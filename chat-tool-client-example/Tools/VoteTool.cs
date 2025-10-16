using System.IO.Pipes;
using System.Text;

namespace NamedPipeClientDemo.Tools;

public sealed class VoteTool : IToolClientCommand
{
    public string Name => "vote";

    private NamedPipeClientStream? _data;
    private StreamReader? _reader;
    private readonly ControlClient _control;
    private readonly CancellationToken _ct;

    public VoteTool(ControlClient control, CancellationToken ct)
    {
        _control = control;
        _ct = ct;
    }

    public async Task ConnectAsync(string basePipeName, CancellationToken ct)
    {
        // Connect control first (caller should already have connected this control)
        _data = new NamedPipeClientStream(".", basePipeName + "-" + Name, PipeDirection.In, PipeOptions.Asynchronous);
        await _data.ConnectAsync(30000, ct);
        _reader = new StreamReader(_data, new UTF8Encoding(false));
    }

    private async Task<string?> ReadLineWithTimeoutAsync(int timeoutMs)
    {
        if (_reader == null) return null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        cts.CancelAfter(timeoutMs);
        try { return await _reader.ReadLineAsync(cts.Token); }
        catch (OperationCanceledException) { return null; }
    }

    // Added optional commands argument. Example: "!up!down!left!right"
    public async Task<string?> VoteStartAsync(int dataTimeoutMs = 5000, string? commandsArg = null)
    {
        var verb = string.IsNullOrWhiteSpace(commandsArg) ? "vote-start" : $"vote-start:{commandsArg}";
        if (!await _control.SendAndAckAsync(verb)) return "Vote Start failed";
        return await WaitForPrefixAsync("vote_start|", dataTimeoutMs);
    }

    public async Task<string?> VoteEndAsync(int dataTimeoutMs = 10000)
    {
        if (!await _control.SendAndAckAsync("vote-end")) return "Vote End failed";
        return await WaitForPrefixAsync("vote_result|", dataTimeoutMs);
    }

    private async Task<string?> WaitForPrefixAsync(string prefix, int timeoutMs)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < until && !_ct.IsCancellationRequested)
        {
            var line = await ReadLineWithTimeoutAsync(500);
            if (line == null) continue;
            if (line.StartsWith(prefix, StringComparison.Ordinal)) return line;
            Console.WriteLine($"[VOTE] {line}");
        }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        try { _reader?.Dispose(); } catch { }
        try { _data?.Dispose(); } catch { }
        await Task.CompletedTask;
    }
}
