using ChatReader;
using ChatReader.Tools;
using Serilog;
using Spectre.Console.Cli;
using System;
using System.ComponentModel;

/// <summary>
/// CLI settings for the chat reader.
/// </summary>
[Description("Reads live Pump.fun chat for a given token, detects configured commands and optional voting windows, emitting events to file or named pipe.")]
public sealed class ReadChatSettings : CommandSettings
{
    /// <summary>Pump.fun token address (must end with 'pump').</summary>
    [CommandOption("--token <TOKEN>")]
    [Description("Pump.fun token address (ending with 'pump')")] 
    public string Token { get; init; } = string.Empty;

    /// <summary>Output mode: pipe (default), file, or std.</summary>
    [CommandOption("--mode <MODE>")]
    [Description("Output mode: pipe | std")] 
    public string Mode { get; init; } = "pipe";

    /// <summary>
    /// Base pipe name when mode=pipe (creates '<base>-vote' and '<base>-listen' + control pipe '<base>'),
    /// or output file path when mode=file.
    /// </summary>
    [CommandOption("--pipe-name <PATH>")]
    [Description("Base path or base pipe name (without command suffix)")] 
    public string Path { get; init; } = "chat_tool_pipe";

    /// <summary>Path to command config JSON file.</summary>
    [CommandOption("--cfg <CFG>")]
    [Description("Command config JSON path (default ./command-config.json)")] 
    public string ConfigPath { get; init; } = "./command-config.json";

    /// <summary>Comma-separated list of command tokens to override config.</summary>
    [CommandOption("--commands <TOKENS>")]
    [Description("Optional comma-separated list of command tokens to override config (e.g. '!glow,!wave,!shake')")] 
    public string? CommandsOverride { get; init; }

    /// <summary>Override vote window length in seconds (min 5 enforced).</summary>
    [CommandOption("--vote-window <SECONDS>")]
    [Description("Optional override for vote window length in seconds (min 5)")] 
    public int? VoteWindowSecondsOverride { get; init; }

    /// <summary>Enable verbose logging.</summary>
    [CommandOption("--verbose")]
    [Description("Enable verbose logging")] 
    public bool Verbose { get; init; } = false;

    /// <summary>Interactive session: opens visible browser, waits for chat, saves ./sessions.data then exits.</summary>
    [CommandOption("--session")]
    [Description("Interactive session setup: opens visible browser, wait for chat to appear, saves ./sessions.data then exits.")] 
    public bool Session { get; init; } = false;
}

/// <summary>
/// Spectre.Console command that orchestrates config, sinks, and the Playwright-based chat reader.
/// </summary>
public sealed class ReadChatCommand : AsyncCommand<ReadChatSettings>
{
    /// <summary>
    /// Prints a concise description and examples to STDERR.
    /// </summary>
    private static void PrintDescription()
    {
        Console.Error.WriteLine("pump-chat-reader: Reads live Pump.fun chat and emits command / vote events.");
        Console.Error.WriteLine("Usage:");
        Console.Error.WriteLine("  pump-chat-reader --token <TOKEN> [--mode file|pipe|std] [--pipe-name <PATH>] [--cfg <CONFIG>] [--commands <TOKENS>] [--vote-window <SECONDS>] [--session] [--verbose]");
        Console.Error.WriteLine();
        Console.Error.WriteLine("--session launches a non-headless browser allowing you to login; once chat appears the session storage/cookies are saved to ./sessions.data and the program exits.");
        Console.Error.WriteLine();
        Console.Error.WriteLine("Examples:");
        Console.Error.WriteLine("  pump-chat-reader --token 123...pump");
        Console.Error.WriteLine("  pump-chat-reader --token 123...pump --session");
        Console.Error.WriteLine("  pump-chat-reader --token 123...pump --mode pipe --pipe-name chat_tool_pipe");
        Console.Error.WriteLine("  pump-chat-reader --token 123...pump --mode std --commands '!a,!b,!c'  (exit code maps to winning token index)");
        Console.Error.WriteLine();
        Console.Error.WriteLine("Run with --help to see generated help.");
        Console.Error.WriteLine();
    }

    /// <summary>
    /// Validates user input and CLI invariants.
    /// </summary>
    private static bool Validate(ReadChatSettings s, out string error)
    {
        if (string.IsNullOrWhiteSpace(s.Token)) { error = "--token is required"; return false; }
        if (!s.Token.EndsWith("pump", StringComparison.OrdinalIgnoreCase)) { error = "--token must end with 'pump'"; return false; }
        var m = s.Mode.ToLowerInvariant();
        if (m is not ("file" or "pipe" or "std")) { error = "--mode must be 'file', 'pipe' or 'std'"; return false; }
        if (m != "std" && string.IsNullOrWhiteSpace(s.Path)) { error = "--pipe-name is required"; return false; }
        if (s.VoteWindowSecondsOverride.HasValue && s.VoteWindowSecondsOverride.Value < 1)
        {
            error = "--vote-window must be a positive integer (seconds)"; return false;
        }
        if (!string.IsNullOrWhiteSpace(s.CommandsOverride))
        {
            var tokens = s.CommandsOverride.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (tokens.Length == 0) { error = "--commands must specify at least one token"; return false; }
        }
        error = string.Empty; return true;
    }

    /// <summary>
    /// Maps a winning command token (or NOTHING) to a process exit code (1-based index; 0 for NOTHING/unknown).
    /// </summary>
    private static int MapOutcomeToExitCode(string? outcome, List<string> commands)
    {
        if (string.IsNullOrWhiteSpace(outcome) || string.Equals(outcome, "NOTHING", StringComparison.OrdinalIgnoreCase))
            return 0;
        var idx = commands.FindIndex(c => string.Equals(c, outcome, StringComparison.OrdinalIgnoreCase));
        return idx >= 0 ? idx + 1 : 0;
    }

    /// <summary>
    /// Entrypoint for the command: configures logging, builds sinks, starts the reader, and manages pipe servers.
    /// </summary>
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
            Log.Information("SESSION MODE: A visible browser will open. Login / perform actions until chat loads. Session data will be saved to ./sessions.data and exits.");
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        try
        {
            var dispatcher = new ToolCommandDispatcher();
            var chatReader = new PlaywrightChatReader(cfg, dispatcher, cts.Token, settings.Session);
            await chatReader.Load(settings.Token);
            
            // Register vote command (notification of commands counts between start and end)
            IEventSink voteSink = isPipe ? new PipeEventSink(settings.Path + "-vote") : new NullEventSink();
            var voteTool = new VoteToolCommand(cfg, voteSink, manualControl: isPipe, chatReader);
            dispatcher.Register(voteTool);

            // Register listen command (notification as soon as any command happens)
            IEventSink listenSink = isPipe ? new PipeEventSink(settings.Path + "-listen") : new NullEventSink();
            var listenTool = new ListenToChatToolCommand(cfg, listenSink, chatReader);
            dispatcher.Register(listenTool);

            // Register write to chat command (notification as soon as any command happens)
            IEventSink writeSink = isPipe ? new PipeEventSink(settings.Path + "-write") : new NullEventSink();
            var writeTool = new WriteToChatToolCommand(cfg, writeSink, chatReader);
            dispatcher.Register(writeTool);

            // Control server: base pipe dispatches control commands
            PipeControlServer? control = null;
            if (isPipe)
            {
                Log.Information("Base command pipe server starting on '{Pipe}'", settings.Path);

                Task controlQueue = Task.CompletedTask;
                object queueGate = new object();

                control = new PipeControlServer(settings.Path, async cmd =>
                {
                    void Enqueue(Func<Task> work)
                    {
                        lock (queueGate)
                        {
                            controlQueue = controlQueue.ContinueWith(async _ => { try { await work(); } catch (Exception ex) { Log.Warning(ex, "Command failed"); } }).Unwrap();
                        }
                    }
                    var ack = await dispatcher.DispatchAsync(cmd, Enqueue);
                    return ack;
                }, cts.Token);
            }

            await chatReader.RunAsync();
            await chatReader.DisposeAsync();
            if (control != null) await control.DisposeAsync();
            return 0;

            //if (isStd)
            //{
            //    var run = chatReader.RunAsync(settings.Token);
            //    var first = await voteTool.FirstVoteWindowResult;
            //    int exitCode2 = MapOutcomeToExitCode(string.IsNullOrEmpty(first.WinningCommand) ? "NOTHING" : first.WinningCommand, cfg.Commands);

            //    cts.Cancel();
            //    try { await run; } catch { }
            //    await chatReader.DisposeAsync();
            //    if (control != null) await control.DisposeAsync();
            //    return exitCode2;
            //}
            //else
            //{
            //    await chatReader.RunAsync(settings.Token);
            //    await chatReader.DisposeAsync();
            //    if (control != null) await control.DisposeAsync();
            //    return 0;
            //}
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
    /// <summary>
    /// Main entry point: wires up Spectre command and runs it.
    /// </summary>
    public static async Task<int> Main(string[] args)
    {
        var app = new CommandApp<ReadChatCommand>();
        app.Configure(cfg =>
        {
            cfg.SetApplicationName("util-pump-chat");
            cfg.SetApplicationVersion("1.0.0");
        });
        return await app.RunAsync(args);
    }
}
