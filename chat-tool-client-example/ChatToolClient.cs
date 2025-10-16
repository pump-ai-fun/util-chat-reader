using NamedPipeClientDemo.Tools;
using System;

namespace NamedPipeClientDemo;

public sealed class ChatToolClient : IAsyncDisposable
{
    public sealed class Config
    {
        public required string PipeName { get; init; }
        public bool ReuseConnections { get; init; } = true;
        public int AckTimeoutMs { get; init; } = 4000;
    }

    private readonly Config _cfg;
    private readonly CancellationToken _ct;

    private ControlClient? _control;
    private VoteTool? _vote;
    private ListenTool? _listen;
    private WriteTool? _write;

    public ChatToolClient(Config cfg, CancellationToken ct)
    {
        _cfg = cfg;
        _ct = ct;
    }

    public async Task ConnectedAsync()
    {
        if (_control != null && _vote != null && _listen != null && _write != null) return;

        await DisposeAsync();

        _control = new ControlClient(_cfg.AckTimeoutMs, _ct);
        await _control.ConnectAsync(_cfg.PipeName);

        _vote = new VoteTool(_control, _ct);
        await _vote.ConnectAsync(_cfg.PipeName, _ct);

        _listen = new ListenTool(_control, _ct);
        await _listen.ConnectAsync(_cfg.PipeName, _ct);

        _write = new WriteTool(_control, _ct);
        await _write.ConnectAsync(_cfg.PipeName, _ct);
    }

    public async Task<string?> VoteStartAsync(int dataTimeoutMs = 5000, string? commandsArg = null)
    {
        await ConnectedAsync();
        return await _vote!.VoteStartAsync(dataTimeoutMs, commandsArg);
    }

    public async Task<string?> VoteEndAsync(int dataTimeoutMs = 10000)
    {
        await ConnectedAsync();
        return await _vote!.VoteEndAsync(dataTimeoutMs);
    }

    public async Task ListenStartAsync(Func<string, Task> onEvent, CancellationToken ct, string? commandsArg = null)
    {
        await ConnectedAsync();
        await _listen!.ListenStartAsync(onEvent, ct, commandsArg);
    }

    public async Task ListenStopAsync()
    {
        await ConnectedAsync();
        await _listen!.ListenStopAsync();
    }

    public async Task<string?> WaitForListenPrefixAsync(string prefix, int timeoutMs)
    {
        await ConnectedAsync();
        return await _listen!.WaitForPrefixAsync(prefix, timeoutMs);
    }

    public async Task<bool> WriteAsync(string text)
    {
        await ConnectedAsync();
        return await _write!.WriteAsync(text);
    }

    public async ValueTask DisposeAsync()
    {
        if (_write != null) await _write.DisposeAsync();
        if (_listen != null) await _listen.DisposeAsync();
        if (_vote != null) await _vote.DisposeAsync();
        if (_control != null) await _control.DisposeAsync();
        _write = null; _listen = null; _vote = null; _control = null;
    }
}
