using System.Text.Json;
using System.Text.Json.Serialization;

namespace ChatReader;

/// <summary>
/// Configuration for command detection & optional vote windows.
/// </summary>
public sealed class CommandConfig
{
    /// <summary>List of command tokens exactly as they should appear in chat (e.g. "!glow", "#wave", "shake").</summary>
    public List<string> Commands { get; set; } = new();

    /// <summary>Enable vote aggregation mode.</summary>
    public bool VoteModeEnabled { get; set; }

    /// <summary>Vote window duration in seconds (only if VoteModeEnabled).</summary>
    public int VoteWindowSeconds { get; set; } = 60;

    /// <summary>Maximum one vote per user per active window.</summary>
    public bool EnforceOneVotePerUser { get; set; } = true;

    /// <summary>Persist winning command to output immediately when window closes.</summary>
    public bool EmitOnWindowClose { get; set; } = true;

    /// <summary>Case-insensitive (default) command matching.</summary>
    public bool CaseInsensitive { get; set; } = true;

    /// <summary>
    /// Optional heartbeat emission when running in manual pipe mode. Default is false (no heartbeats).
    /// </summary>
    public bool HeartbeatEnabled { get; set; } = false;

    /// <summary>
    /// Heartbeat interval in seconds when HeartbeatEnabled is true. Default 2 seconds.
    /// </summary>
    public int HeartbeatIntervalSeconds { get; set; } = 2;

    /// <summary>
    /// Load config from disk; if missing, create a sample file and return defaults.
    /// </summary>
    public static CommandConfig Load(string path)
    {
        if (!File.Exists(path))
        {
            var sample = new CommandConfig
            {
                Commands = new() { "!glow", "!wave", "!shake" },
                VoteModeEnabled = true,
                VoteWindowSeconds = 60,
                HeartbeatEnabled = false,
                HeartbeatIntervalSeconds = 2
            };
            var jsonSample = JsonSerializer.Serialize(sample, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(path, jsonSample);
            return sample;
        }
        try
        {
            var json = File.ReadAllText(path);
            var cfg = JsonSerializer.Deserialize<CommandConfig>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
            return cfg ?? new CommandConfig();
        }
        catch
        {
            return new CommandConfig();
        }
    }
}
