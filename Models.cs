namespace ChatReader;

public sealed record RawChatMessage(
    string Id,
    string User,
    string Content,
    DateTimeOffset Timestamp
);

public sealed record DetectedCommand(
    string Command,
    string User,
    DateTimeOffset Timestamp
);

public sealed record VoteResult(
    string WinningCommand,
    int Count,
    DateTimeOffset WindowStart,
    DateTimeOffset WindowEnd,
    IDictionary<string,int> Tally
);
