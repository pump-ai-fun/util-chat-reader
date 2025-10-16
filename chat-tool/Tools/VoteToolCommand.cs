using Microsoft.Playwright;
using Serilog;
using System.Text.RegularExpressions;

namespace ChatReader.Tools;

public sealed class VoteToolCommand : IToolServerCommand, IAsyncDisposable
{
    private readonly CommandConfig _config;
    private readonly IEventSink _voteSink;
    private readonly bool _manualControl;
    private Regex _commandRegex;

    private readonly VoteAggregator _votes;
    private bool _votingActive;
    private DateTimeOffset _lastVoteWindowEndEmitted = DateTimeOffset.MinValue;

    private readonly TaskCompletionSource<VoteResult> _firstVoteTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<VoteResult> FirstVoteWindowResult => _firstVoteTcs.Task;

    public VoteToolCommand(CommandConfig config, IEventSink voteSink, bool manualControl, PlaywrightChatReader chat)
    {
        _config = config;
        _voteSink = voteSink;
        _manualControl = manualControl;
        Chat = chat;
        _commandRegex = BuildRegex(_config);

        _votes = new VoteAggregator(TimeSpan.FromSeconds(Math.Max(5, config.VoteWindowSeconds)), config.EnforceOneVotePerUser, timeBasedRollover: !_manualControl);
        _votingActive = !_manualControl;
    }

    private static Regex BuildRegex(CommandConfig config)
    {
        var flags = config.CaseInsensitive ? RegexOptions.IgnoreCase | RegexOptions.Compiled : RegexOptions.Compiled;
        var escaped = config.Commands.Select(Regex.Escape);
        var alternation = string.Join("|", escaped);
        var pattern = $@"(?<=^|\s)({alternation})(?=$|\s)";
        return new Regex(pattern, flags);
    }

    public string Name => "vote";

    public PlaywrightChatReader Chat { get; }

    public bool Matches(string verb) => verb.StartsWith("vote-", StringComparison.OrdinalIgnoreCase);

    public async Task<string> OnCmdCallAsync(string verb, string? payload, EnqueueToolWork enqueue)
    {
        var lower = verb.ToLowerInvariant();
        switch (lower)
        {
            case "vote-start":
                if (!string.IsNullOrWhiteSpace(payload))
                {
                    var tokens = ParseBangSeparatedCommands(payload);
                    if (tokens.Count > 0)
                    {
                        _config.Commands = tokens;
                        _commandRegex = BuildRegex(_config);
                        Log.Information("Vote commands overridden via payload: {List}", string.Join(", ", tokens));
                    }
                }
                // Update state immediately; emit asynchronously to avoid delaying ACK
                _votingActive = true;
                _votes.BeginNewWindow();
                var now = DateTimeOffset.UtcNow;
                enqueue(async () => await _voteSink.EmitAsync($"vote_start|{now:O}"));
                return "OK";
            case "vote-end":
                if (!_votingActive) return "OK";
                var snap = _votes.Snapshot();
                _votes.BeginNewWindow();
                _votingActive = false;
                enqueue(async () => await EmitResultAsync(snap, CancellationToken.None));
                return "OK";
            default:
                Log.Warning("Unknown vote subcommand: {Cmd}", verb);
                return "ERROR";
        }
    }

    public async Task OnChatMessagesAsync(IReadOnlyList<RawChatMessage> messages, CancellationToken ct)
    {
        foreach (var msg in messages)
        {
            foreach (Match m in _commandRegex.Matches(msg.Content))
            {
                if (!m.Success) continue;
                var cmd = m.Groups[1].Value;
                if (_votingActive) _votes.Add(msg.User, cmd);
            }
        }

        if (!_manualControl && _config.EmitOnWindowClose)
        {
            var snap = _votes.Snapshot();
            if (DateTimeOffset.UtcNow >= snap.WindowEnd && snap.WindowEnd != _lastVoteWindowEndEmitted)
            {
                await EmitResultAsync(snap, ct);
                _votes.BeginNewWindow();
            }
        }
    }

    private async Task EmitResultAsync(VoteResult snap, CancellationToken ct)
    {
        var outcome = string.IsNullOrEmpty(snap.WinningCommand) ? "NOTHING" : snap.WinningCommand;
        var line = $"vote_result|{DateTimeOffset.UtcNow:O}|{snap.WindowStart:O}|{snap.WindowEnd:O}|{outcome}|{snap.Count}";
        await _voteSink.EmitAsync(line, ct);
        _lastVoteWindowEndEmitted = snap.WindowEnd;
        if (!_firstVoteTcs.Task.IsCompleted) _firstVoteTcs.TrySetResult(snap);
        Log.Information("Vote window {Start} - {End} result: {Outcome} (count={Count})", snap.WindowStart, snap.WindowEnd, outcome, snap.Count);
    }

    public ValueTask DisposeAsync()
    {
        return ValueTask.CompletedTask;
    }

    private static List<string> ParseBangSeparatedCommands(string payload)
    {
        return payload
            .Split('!', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.StartsWith('!') ? p : "!" + p)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
