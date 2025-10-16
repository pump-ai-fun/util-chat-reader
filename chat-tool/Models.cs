namespace ChatReader;

/// <summary>
/// Raw chat message as scraped from the DOM.
/// </summary>
public sealed record RawChatMessage(
    string Id,
    string User,
    string Content,
    DateTimeOffset Timestamp
);

/// <summary>
/// A detected command token in the chat along with user and timestamp.
/// </summary>
public sealed record DetectedCommand(
    string Command,
    string User,
    DateTimeOffset Timestamp
);

/// <summary>
/// Result of a vote window. Includes winning token, count, time bounds, and full tally map.
/// </summary>
public sealed record VoteResult(
    string WinningCommand,
    int Count,
    DateTimeOffset WindowStart,
    DateTimeOffset WindowEnd,
    IDictionary<string,int> Tally
);
