using ChatReader;
using Serilog;
using Spectre.Console.Cli;
using System.ComponentModel;

[Description("Reads live Pump.fun chat for a given token, detects configured commands and optional voting windows, emitting events to file or named pipe.")]
public sealed class ReadChatSettings : CommandSettings
{
    [CommandOption("--token <TOKEN>")][Description("Pump.fun token address (ending with 'pump')")] public string Token { get; init; } = string.Empty;
    [CommandOption("--mode <MODE>")][Description("Output mode: file | pipe")] public string Mode { get; init; } = "file";
    [CommandOption("--path <PATH>")][Description("File path or pipe name (depending on mode)")] public string Path { get; init; } = "./chat-output.out";
    [CommandOption("--cfg <CFG>")][Description("Command config JSON path (default ./command-config.json)")] public string ConfigPath { get; init; } = "./command-config.json";
    [CommandOption("--verbose")][Description("Enable verbose logging")] public bool Verbose { get; init; } = false;
    [CommandOption("--session")][Description("Interactive session setup: opens visible browser, wait for chat to appear, saves ./sessions.data then exits.")] public bool Session { get; init; } = false;
}

public sealed class ReadChatCommand : AsyncCommand<ReadChatSettings>
{
    private static void PrintDescription()
    {
        Console.Error.WriteLine("pump-chat-reader: Reads live Pump.fun chat and emits command / vote events.");
        Console.Error.WriteLine("Usage:");
        Console.Error.WriteLine("  pump-chat-reader --token <TOKEN> [--mode file|pipe] [--path <OUTPUT>] [--cfg <CONFIG>] [--session] [--verbose]");
        Console.Error.WriteLine();
        Console.Error.WriteLine("--session launches a non-headless browser allowing you to login; once chat appears the session storage/cookies are saved to ./sessions.data and the program exits.");
        Console.Error.WriteLine();
        Console.Error.WriteLine("Examples:");
        Console.Error.WriteLine("  pump-chat-reader --token 123...pump");
        Console.Error.WriteLine("  pump-chat-reader --token 123...pump --session");
        Console.Error.WriteLine("  pump-chat-reader --token 123...pump --mode pipe --path chat_events_pipe");
        Console.Error.WriteLine();
        Console.Error.WriteLine("Run with --help to see generated help.");
        Console.Error.WriteLine();
    }

    private static bool Validate(ReadChatSettings s, out string error)
    {
        if (string.IsNullOrWhiteSpace(s.Token)) { error = "--token is required"; return false; }
        if (!s.Token.EndsWith("pump", StringComparison.OrdinalIgnoreCase)) { error = "--token must end with 'pump'"; return false; }
        var m = s.Mode.ToLowerInvariant();
        if (m is not ("file" or "pipe")) { error = "--mode must be 'file' or 'pipe'"; return false; }
        if (string.IsNullOrWhiteSpace(s.Path)) { error = "--path is required"; return false; }
        error = string.Empty; return true;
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
            .WriteTo.Console()
            .WriteTo.File(
                path: "logs/pump-chat-reader.log",
                fileSizeLimitBytes: 5_000_000,
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: 3,
                shared: false,
                flushToDiskInterval: TimeSpan.FromSeconds(1))
            .CreateLogger();

        var cfg = CommandConfig.Load(settings.ConfigPath);
        Log.Information("Loaded {Count} commands. VoteMode={Vote}", cfg.Commands.Count, cfg.VoteModeEnabled);

        if (settings.Session)
        {
            Log.Information("SESSION MODE: A visible browser will open. Login / perform actions until chat loads. Session data will be saved then the app exits.");
        }

        IEventSink sink = settings.Mode.Equals("pipe", StringComparison.OrdinalIgnoreCase)
            ? new PipeEventSink(settings.Path)
            : new FileEventSink(settings.Path);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        try
        {
            var reader = new PlaywrightChatReader(cfg, sink, cts.Token, settings.Session);
            await reader.RunAsync(settings.Token);
            await reader.DisposeAsync();
            return 0;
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
