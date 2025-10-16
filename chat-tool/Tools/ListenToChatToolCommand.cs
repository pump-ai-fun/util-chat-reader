using Microsoft.Playwright;
using Serilog;
using System.Text.RegularExpressions;
using System.Linq;

namespace ChatReader.Tools;

/// <summary>
/// Control to enable "listen" mode (immediate command notifications).
/// Logic: when enabled via control command 'listen', it scans incoming messages for configured tokens
/// and emits listen events using the provided sink.
/// </summary>
public sealed class ListenToChatToolCommand : IToolServerCommand, IAsyncDisposable
{
    private readonly CommandConfig _config;
    private readonly IEventSink _listenSink;
    private Regex _commandRegex;
    private volatile bool _enabled;

    public ListenToChatToolCommand(CommandConfig config, IEventSink listenSink, PlaywrightChatReader chat)
    {
        _config = config;
        _listenSink = listenSink;
        Chat = chat;
        _commandRegex = BuildRegex(_config);
    }

    private static Regex BuildRegex(CommandConfig config)
    {
        var flags = config.CaseInsensitive ? RegexOptions.IgnoreCase | RegexOptions.Compiled : RegexOptions.Compiled;
        var escaped = config.Commands.Select(Regex.Escape);
        var alternation = string.Join("|", escaped);
        var pattern = $@"(?<=^|\s)({alternation})(?=$|\s)";
        return new Regex(pattern, flags);
    }

    public PlaywrightChatReader Chat { get; }
    public string Name => "listen";

    public bool Matches(string verb) => string.Equals(verb, Name, StringComparison.OrdinalIgnoreCase);

    public async Task<string> OnCmdCallAsync(string verb, string? payload, EnqueueToolWork enqueue)
    {
        // Optional payload like "!up!down!left!right" to override commands used for listen
        if (!string.IsNullOrWhiteSpace(payload))
        {
            var tokens = payload
                .Split('!', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(p => p.StartsWith('!') ? p : "!" + p)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (tokens.Count > 0)
            {
                _config.Commands = tokens;
                _commandRegex = BuildRegex(_config);
                Log.Information("Listen commands overridden via payload: {List}", string.Join(", ", tokens));
            }
        }
        _enabled = true;
        Log.Information("Listen mode enabled: emitting immediate notifications for matched commands");
        return await Task.FromResult("OK");
    }

    public async Task OnChatMessagesAsync(IReadOnlyList<RawChatMessage> messages, CancellationToken ct)
    {
        if (!_enabled) return;
        foreach (var msg in messages)
        {
            foreach (Match m in _commandRegex.Matches(msg.Content))
            {
                if (!m.Success) continue;
                var cmd = m.Groups[1].Value;
                await _listenSink.EmitAsync($"listen|{DateTimeOffset.UtcNow:O}|{msg.User}|{cmd}", ct);
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        return ValueTask.CompletedTask;
    }
}
