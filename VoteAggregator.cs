namespace ChatReader;

/// <summary>
/// Aggregates votes over a moving window. Not thread heavy; single-producer pattern.
/// </summary>
public sealed class VoteAggregator
{
    private readonly TimeSpan _window;
    private readonly bool _enforcePerUser;
    private DateTimeOffset _windowStart;
    private readonly Dictionary<string,int> _tally = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _votedUsers = new(StringComparer.OrdinalIgnoreCase);

    public VoteAggregator(TimeSpan window, bool enforcePerUser)
    {
        _window = window;
        _enforcePerUser = enforcePerUser;
        _windowStart = DateTimeOffset.UtcNow;
    }

    public void Add(string user, string command)
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _windowStart > _window)
        {
            // rollover
            _tally.Clear();
            _votedUsers.Clear();
            _windowStart = now;
        }
        if (_enforcePerUser && _votedUsers.Contains(user)) return;
        if (_enforcePerUser) _votedUsers.Add(user);
        _tally.TryGetValue(command, out var cur);
        _tally[command] = cur + 1;
    }

    public VoteResult Snapshot()
    {
        var end = _windowStart + _window;
        if (_tally.Count == 0)
            return new VoteResult("", 0, _windowStart, end, new Dictionary<string,int>());
        var top = _tally.OrderByDescending(kv => kv.Value).First();
        return new VoteResult(top.Key, top.Value, _windowStart, end, new Dictionary<string,int>(_tally));
    }
}
