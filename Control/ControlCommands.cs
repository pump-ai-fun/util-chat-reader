using Serilog;

namespace ChatReader.Control;

public delegate void EnqueueWork(Func<Task> work);

public interface IControlCommand
{
    string Name { get; }
    bool Matches(string input);
    Task<string> ScheduleAsync(string input, EnqueueWork enqueue);
}

public sealed class ControlCommandDispatcher
{
    private readonly Dictionary<string, IControlCommand> _commands = new(StringComparer.OrdinalIgnoreCase);

    public ControlCommandDispatcher Register(IControlCommand cmd)
    {
        _commands[cmd.Name] = cmd;
        return this;
    }

    public Task<string> DispatchAsync(string input, EnqueueWork enqueue)
    {
        if (string.IsNullOrWhiteSpace(input)) return Task.FromResult("ERROR");
        foreach (var kv in _commands)
        {
            if (kv.Value.Matches(input)) return kv.Value.ScheduleAsync(input, enqueue);
        }
        Log.Warning("Unknown control command: {Input}", input);
        return Task.FromResult("ERROR");
    }
}

public sealed class VoteStartCommand : IControlCommand
{
    private readonly PlaywrightChatReader _reader;
    public string Name => "start";
    public VoteStartCommand(PlaywrightChatReader reader) => _reader = reader;

    public bool Matches(string input) => string.Equals(input, Name, StringComparison.OrdinalIgnoreCase);

    public Task<string> ScheduleAsync(string input, EnqueueWork enqueue)
    {
        enqueue(async () => await _reader.StartVotingAsync());
        return Task.FromResult("OK");
    }
}

public sealed class VoteEndCommand : IControlCommand
{
    private readonly PlaywrightChatReader _reader;
    public string Name => "end";
    public VoteEndCommand(PlaywrightChatReader reader) => _reader = reader;

    public bool Matches(string input) => string.Equals(input, Name, StringComparison.OrdinalIgnoreCase);

    public Task<string> ScheduleAsync(string input, EnqueueWork enqueue)
    {
        enqueue(async () => await _reader.EndVotingAsync());
        return Task.FromResult("OK");
    }
}
