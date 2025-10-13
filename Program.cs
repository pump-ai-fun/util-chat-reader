using ChatReader;
using Serilog;
using Spectre.Console.Cli;
using System.ComponentModel;

[Description("Reads live Pump.fun chat for a given token, detects configured commands and optional voting windows, emitting events to file or named pipe.")]
public sealed class ReadChatSettings : CommandSettings
{
    [CommandOption("--token <TOKEN>")][Description("Pump.fun token address (ending with 'pump')")] public string Token { get; init; } = string.Empty;
    [CommandOption("--mode <MODE>")][Description("Output mode: file | pipe | std")] public string Mode { get; init; } = "file";
    [CommandOption("--path <PATH>")][Description("File path or pipe name (depending on mode)")] public string Path { get; init; } = "./chat-output.out";
    [CommandOption("--cfg <CFG>")][Description("Command config JSON path (default ./command-config.json)")] public string ConfigPath { get; init; } = "./command-config.json";
    [CommandOption("--commands <TOKENS>")][Description("Optional comma-separated list of command tokens to override config (e.g. '!glow,!wave,!shake')")] public string? CommandsOverride { get; init; }
    [CommandOption("--vote-window <SECONDS>")][Description("Optional override for vote window length in seconds (min 5)")] public int? VoteWindowSecondsOverride { get; init; }
    [CommandOption("--test-out <VALUE>")][Description("In std mode, bypass live voting and return a specific outcome for testing. VALUE can be 'NOTHING', a command token, or a 1-based index.")] public string? TestOut { get; init; }
    [CommandOption("--verbose")][Description("Enable verbose logging")] public bool Verbose { get; init; } = false;
    [CommandOption("--session")][Description("Interactive session setup: opens visible browser, wait for chat to appear, saves ./sessions.data then exits.")] public bool Session { get; init; } = false;
    [CommandOption("--session-profile <PROFILE>")][Description("Optional Chrome profile name to use with --session (e.g. 'Default', 'Profile 1', 'Profile 2'). Loads existing extensions & cookies via persistent profile.")] public string? SessionProfile { get; init; }
}

public sealed class ReadChatCommand : AsyncCommand<ReadChatSettings>
{
    private static void PrintDescription()
    {
        Console.Error.WriteLine("pump-chat-reader: Reads live Pump.fun chat and emits command / vote events.");
        Console.Error.WriteLine("Usage:");
        Console.Error.WriteLine("  pump-chat-reader --token <TOKEN> [--mode file|pipe|std] [--path <OUTPUT>] [--cfg <CONFIG>] [--commands <TOKENS>] [--vote-window <SECONDS>] [--test-out <VALUE>] [--session] [--session-profile <PROFILE>] [--verbose]");
        Console.Error.WriteLine();
        Console.Error.WriteLine("--session launches a non-headless browser allowing you to login; once chat appears the session storage/cookies are saved to ./sessions.data and the program exits.");
        Console.Error.WriteLine("--session-profile lets you point at an existing Chrome profile directory name (e.g. 'Profile 1') to load its extensions/state instead of a fresh context.");
        Console.Error.WriteLine();
        Console.Error.WriteLine("Examples:");
        Console.Error.WriteLine("  pump-chat-reader --token 123...pump");
        Console.Error.WriteLine("  pump-chat-reader --token 123...pump --session --session-profile 'Profile 1'");
        Console.Error.WriteLine("  pump-chat-reader --token 123...pump --mode pipe --path chat_events_pipe");
        Console.Error.WriteLine("  pump-chat-reader --token 123...pump --mode std --commands '!a,!b,!c'  (exit code maps to winning token index)");
        Console.Error.WriteLine("  pump-chat-reader --token 123...pump --mode std --commands '!a,!b' --test-out '!b'  (exits 2 for testing)");
        Console.Error.WriteLine();
        Console.Error.WriteLine("Run with --help to see generated help.");
        Console.Error.WriteLine();
    }

    private static bool Validate(ReadChatSettings s, out string error)
    {
        if (string.IsNullOrWhiteSpace(s.Token)) { error = "--token is required"; return false; }
        if (!s.Token.EndsWith("pump", StringComparison.OrdinalIgnoreCase)) { error = "--token must end with 'pump'"; return false; }
        if (!string.IsNullOrWhiteSpace(s.SessionProfile) && !s.Session)
        {
            error = "--session-profile requires --session"; return false;
        }
        var m = s.Mode.ToLowerInvariant();
        if (m is not ("file" or "pipe" or "std")) { error = "--mode must be 'file', 'pipe' or 'std'"; return false; }
        if (m != "std" && string.IsNullOrWhiteSpace(s.Path)) { error = "--path is required"; return false; }
        if (s.VoteWindowSecondsOverride.HasValue && s.VoteWindowSecondsOverride.Value < 1)
        {
            error = "--vote-window must be a positive integer (seconds)"; return false;
        }
        if (!string.IsNullOrWhiteSpace(s.TestOut) && m != "std")
        {
            error = "--test-out is only valid with --mode std"; return false;
        }
        if (!string.IsNullOrWhiteSpace(s.CommandsOverride))
        {
            var tokens = s.CommandsOverride.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (tokens.Length == 0) { error = "--commands must specify at least one token"; return false; }
        }
        error = string.Empty; return true;
    }

    private static int MapOutcomeToExitCode(string? outcome, List<string> commands)
    {
        if (string.IsNullOrWhiteSpace(outcome) || string.Equals(outcome, "NOTHING", StringComparison.OrdinalIgnoreCase))
            return 0;
        var idx = commands.FindIndex(c => string.Equals(c, outcome, StringComparison.OrdinalIgnoreCase));
        return idx >= 0 ? idx + 1 : 0;
    }

    private static int MapTestOutToExitCode(string value, List<string> commands)
    {
        if (string.IsNullOrWhiteSpace(value)) return 0;
        if (string.Equals(value, "NOTHING", StringComparison.OrdinalIgnoreCase)) return 0;
        if (int.TryParse(value, out var numeric))
        {
            // numeric is 1-based index
            return numeric >= 0 ? numeric : 0;
        }
        return MapOutcomeToExitCode(value, commands);
    }

    public override async Task<int> ExecuteAsync(CommandContext context, ReadChatSettings settings)
    {
        if (!Validate(settings, out var err))
        {
            PrintDescription();
            Console.Error.WriteLine($"ERROR: {err}");
            return 1;
        }

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Is(settings.Verbose ? Serilog.Events.LogEventLevel.Debug : Serilog.Events.LogEventLevel.Information)
            // Route all logs to STDERR so STDOUT can be used for protocol messages (like pipe name)
            .WriteTo.Console(restrictedToMinimumLevel: settings.Verbose ? Serilog.Events.LogEventLevel.Debug : Serilog.Events.LogEventLevel.Information,
                             standardErrorFromLevel: Serilog.Events.LogEventLevel.Verbose)
            // Full detail to file.
            .WriteTo.File(
                path: "logs/pump-chat-reader.log",
                fileSizeLimitBytes: 5_000_000,
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: 3,
                shared: false,
                flushToDiskInterval: TimeSpan.FromSeconds(1))
            .CreateLogger();

        var cfg = CommandConfig.Load(settings.ConfigPath);

        // CLI has priority over config: apply overrides early
        if (!string.IsNullOrWhiteSpace(settings.CommandsOverride))
        {
            var tokens = settings.CommandsOverride
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            cfg.Commands = tokens;
            Log.Information("Overriding commands from CLI: {List}", string.Join(", ", tokens));
        }
        if (settings.VoteWindowSecondsOverride.HasValue)
        {
            cfg.VoteWindowSeconds = Math.Max(5, settings.VoteWindowSecondsOverride.Value);
            Log.Information("Overriding vote window: {Seconds}s", cfg.VoteWindowSeconds);
        }

        var isPipe = settings.Mode.Equals("pipe", StringComparison.OrdinalIgnoreCase);
        var isStd = settings.Mode.Equals("std", StringComparison.OrdinalIgnoreCase);

        // For std and pipe modes, ensure voting is enabled regardless of cfg (caller expects voting semantics)
        if (isStd || isPipe)
        {
            cfg.VoteModeEnabled = true;
            cfg.EmitOnWindowClose = true;
        }

        Log.Information("Loaded {Count} commands. VoteMode={Vote}", cfg.Commands.Count, cfg.VoteModeEnabled);

        if (settings.Session)
        {
            Log.Information("SESSION MODE: A visible browser will open. Login / perform actions until chat loads. Session data will be saved to ./sessions.data and/or persistent profile if specified.");
            if (!string.IsNullOrWhiteSpace(settings.SessionProfile))
                Log.Information("Using Chrome profile '{Profile}' (extensions/cookies will load if present).", settings.SessionProfile);
        }

        var sink = isPipe ? (IEventSink)new PipeEventSink(settings.Path)
            : isStd ? new NullEventSink()
            : new FileEventSink(settings.Path);

        // In pipe mode, write the pipe name to STDOUT once so caller can connect to it
        if (isPipe)
        {
            Log.Information("Pipe data server starting on '{Pipe}'. Control pipe at '{Control}'", settings.Path, settings.Path + "-control");
            //try { Console.Out.WriteLine(settings.Path); Console.Out.Flush(); } catch { }
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        try
        {
            var reader = new PlaywrightChatReader(cfg, sink, cts.Token, settings.Session, settings.SessionProfile, manualControl: isPipe);

            // Control server for pipe mode to receive start/end commands
            PipeControlServer? control = null;
            if (isPipe)
            {
                Log.Information("Control pipe server starting on '{Pipe}'", settings.Path + "-control");
                Task controlQueue = Task.CompletedTask;
                object queueGate = new object();

                control = new PipeControlServer(settings.Path + "-control", async cmd =>
                {
                    Log.Information("Control command received: {Cmd}", cmd);
                    string lower = cmd.ToLowerInvariant();
                    if (lower is not ("start" or "end"))
                    {
                        Log.Warning("Unknown control command: {Cmd}", cmd);
                        return "ERROR";
                    }

                    // Enqueue work to preserve ordering of emissions
                    lock (queueGate)
                    {
                        if (lower == "start")
                        {
                            controlQueue = controlQueue.ContinueWith(async _ =>
                            {
                                try { await reader.StartVotingAsync(); } catch (Exception ex) { Log.Warning(ex, "StartVoting failed"); }
                            }).Unwrap();
                        }
                        else // end
                        {
                            controlQueue = controlQueue.ContinueWith(async _ =>
                            {
                                try { await reader.EndVotingAsync(); } catch (Exception ex) { Log.Warning(ex, "EndVoting failed"); }
                            }).Unwrap();
                        }
                    }
                    return "OK"; // ACK immediately; execution happens serially in background
                }, cts.Token);
            }

            if (isStd)
            {
                // std test-out shortcut (respect vote window duration)
                if (!string.IsNullOrWhiteSpace(settings.TestOut))
                {
                    var exitCode = MapTestOutToExitCode(settings.TestOut!, cfg.Commands);
                    try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(5, cfg.VoteWindowSeconds)), cts.Token); } catch { }
                    return exitCode;
                }

                var run = reader.RunAsync(settings.Token);
                var first = await reader.FirstVoteWindowResult;

                int exitCode2 = MapOutcomeToExitCode(string.IsNullOrEmpty(first.WinningCommand) ? "NOTHING" : first.WinningCommand, cfg.Commands);

                // Attempt to cancel/run down
                cts.Cancel();
                try { await run; } catch { }
                await reader.DisposeAsync();
                if (control != null) await control.DisposeAsync();
                return exitCode2;
            }
            else
            {
                // file/pipe modes: long-running until Ctrl+C
                await reader.RunAsync(settings.Token);
                await reader.DisposeAsync();
                if (control != null) await control.DisposeAsync();
                return 0;
            }
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Fatal error");
            return 1;
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }
}

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var app = new CommandApp<ReadChatCommand>();
        app.Configure(cfg =>
        {
            cfg.SetApplicationName("pump-chat-reader");
            cfg.SetApplicationVersion("1.0.0");
        });
        return await app.RunAsync(args);
    }
}
