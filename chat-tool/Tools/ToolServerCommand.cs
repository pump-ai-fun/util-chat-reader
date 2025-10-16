using Serilog;
using Microsoft.Playwright;
using ChatReader;

namespace ChatReader.Tools;

/// <summary>
/// Command interface for small pipe-exposed tools (vote, listen).
/// Also acts as a chat message handler when the reader dispatches scraped messages.
/// </summary>
public delegate void EnqueueToolWork(Func<Task> work);

public interface IToolServerCommand
{
    string Name { get; }
    PlaywrightChatReader Chat { get; }
    bool Matches(string verb);

    // Updated: receive verb and optional payload (after colon) separately
    Task<string> OnCmdCallAsync(string verb, string? payload, EnqueueToolWork enqueue);

    /// <summary>
    /// Handle a batch of new messages scraped from the chat. Called once with initial backlog
    /// (last N messages) and then for each new message (batch size can be 1).
    /// </summary>
    Task OnChatMessagesAsync(IReadOnlyList<RawChatMessage> messages, CancellationToken ct);
}

/// <summary>
/// Routes control commands to registered tool handlers and starts their pipe servers.
/// Also fans out chat messages to all registered handlers.
/// </summary>
public sealed class ToolCommandDispatcher
{
    private readonly Dictionary<string, IToolServerCommand> _commands = new(StringComparer.OrdinalIgnoreCase);

    public ToolCommandDispatcher Register(IToolServerCommand cmd)
    {
        _commands[cmd.Name] = cmd;
        return this;
    }

    public async Task<string> DispatchAsync(string input, EnqueueToolWork enqueue)
    {
        if (string.IsNullOrWhiteSpace(input)) return await Task.FromResult("ERROR");
        var idx = input.IndexOf(':');
        var verb = idx >= 0 ? input[..idx] : input;
        var payload = idx >= 0 ? input[(idx + 1)..] : null;

        foreach (var kv in _commands)
        {
            if (kv.Value.Matches(verb))
            {
                return await kv.Value.OnCmdCallAsync(verb, payload, enqueue);
            }
        }
        Serilog.Log.Warning("Unknown command: {Input}", input);
        return await Task.FromResult("ERROR");
    }

    public async Task DispatchMessagesAsync(IReadOnlyList<RawChatMessage> messages, CancellationToken ct)
    {
        foreach (var cmd in _commands.Values)
        {
            try { await cmd.OnChatMessagesAsync(messages, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Serilog.Log.Warning(ex, "Message dispatch failed for {Name}", cmd.Name); }
        }
    }
}
