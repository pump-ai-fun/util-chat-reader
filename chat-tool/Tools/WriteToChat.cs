using Microsoft.Playwright;
using Serilog;
using System.Text.RegularExpressions;
using System.Linq;

namespace ChatReader.Tools;

/// <summary>
/// Sends a message to chat via Playwright when receiving 'write:<text>' control command.
/// </summary>
public sealed class WriteToChatToolCommand : IToolServerCommand, IAsyncDisposable
{
    private readonly CommandConfig _config;
    private readonly IEventSink _listenSink;
    private readonly Regex _commandRegex;

    public WriteToChatToolCommand(CommandConfig config, IEventSink listenSink, PlaywrightChatReader chat)
    {
        _config = config;
        _listenSink = listenSink;
        Chat = chat;
        var flags = config.CaseInsensitive ? RegexOptions.IgnoreCase | RegexOptions.Compiled : RegexOptions.Compiled;
        var escaped = config.Commands.Select(Regex.Escape);
        var alternation = string.Join("|", escaped);
        var pattern = $@"(?<=^|\s)({alternation})(?=$|\s)";
        _commandRegex = new Regex(pattern, flags);
    }

    public string Name => "write";

    public PlaywrightChatReader Chat { get; }

    public bool Matches(string verb) => string.Equals(verb, Name, StringComparison.OrdinalIgnoreCase);

    public async Task<string> OnCmdCallAsync(string verb, string? payload, EnqueueToolWork enqueue)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            Log.Warning("Write command missing payload");
            return await Task.FromResult("ERROR");
        }

        try
        {
            var chatMsgInput = Chat.Page.Locator("input[placeholder=\"Write a message...\"]");
            await chatMsgInput.FillAsync(payload);
            await Task.Delay(800);
            var chatDiv = chatMsgInput.Locator("xpath=ancestor::div[2]");
            await chatDiv.Locator("button").Last.ClickAsync();
            await Task.Delay(800);
            Log.Information("Message wrote to chat");
            return await Task.FromResult("OK");
        }
        catch (Exception)
        {
            return await Task.FromResult("ERROR");
        }
    }

    public async Task OnChatMessagesAsync(IReadOnlyList<RawChatMessage> messages, CancellationToken ct)
    {
        // no-op for write tool in message flow
        await Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        return ValueTask.CompletedTask;
    }
}
