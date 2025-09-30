using Microsoft.Playwright;
using Serilog;
using System.Text.RegularExpressions;

namespace ChatReader;

public sealed class PlaywrightChatReader : IAsyncDisposable
{
    private readonly CommandConfig _config;
    private readonly IEventSink _sink;
    private readonly CancellationToken _ct;
    private readonly Regex _commandRegex;
    private readonly VoteAggregator? _votes;
    private readonly bool _sessionMode;
    private DateTimeOffset _lastVoteWindowEndEmitted = DateTimeOffset.MinValue; // track emitted window to prevent duplicates

    public PlaywrightChatReader(CommandConfig cfg, IEventSink sink, CancellationToken ct, bool sessionMode = false)
    {
        _config = cfg;
        _sink = sink;
        _ct = ct;
        _sessionMode = sessionMode;
        var flags = cfg.CaseInsensitive ? RegexOptions.IgnoreCase | RegexOptions.Compiled : RegexOptions.Compiled;
        var escaped = cfg.Commands.Select(Regex.Escape);
        var alternation = string.Join("|", escaped);
        var pattern = $@"(?<=^|\s)({alternation})(?=$|\s)"; // tokens already include any prefix characters user desires
        _commandRegex = new Regex(pattern, flags);
        if (cfg.VoteModeEnabled)
            _votes = new VoteAggregator(TimeSpan.FromSeconds(Math.Max(5, cfg.VoteWindowSeconds)), cfg.EnforceOneVotePerUser);
    }

    private async Task<IBrowser> LaunchBrowserAsync(IPlaywright playwright)
    {
        // Visible browser in session mode; otherwise headless unless debug / failure.
        var edgeOptions = new BrowserTypeLaunchOptions
        {
            Channel = "msedge",
            Headless = !_sessionMode, // show UI if session mode
            Args = _sessionMode
                ? new[] { "--disable-blink-features=AutomationControlled" }
                : new[] { "--headless=new", "--disable-blink-features=AutomationControlled", "--mute-audio" }
        };
        try
        {
            Log.Debug("Attempting to launch Edge (msedge) {Mode}...", _sessionMode ? "(visible)" : "headless");
            return await playwright.Chromium.LaunchAsync(edgeOptions);
        }
        catch (PlaywrightException ex)
        {
            Log.Warning(ex, "Edge launch failed. Falling back to bundled Chromium.");
        }

        var chromiumOptions = new BrowserTypeLaunchOptions
        {
            Headless = !_sessionMode,
            Args = _sessionMode
                ? new[] { "--disable-blink-features=AutomationControlled" }
                : new[] { "--headless=new", "--disable-blink-features=AutomationControlled", "--mute-audio" }
        };
        Log.Debug("Launching bundled Chromium {Mode}...", _sessionMode ? "(visible)" : "headless");
        return await playwright.Chromium.LaunchAsync(chromiumOptions);
    }

    public async Task RunAsync(string token)
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await LaunchBrowserAsync(playwright);
        await using var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = null,
            UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36",
            StorageStatePath = System.IO.File.Exists("./sessions.data") ? "./sessions.data" : null
        });
        var page = await context.NewPageAsync();
        var url = $"https://pump.fun/coin/{token}";
        Log.Information("Navigating to {Url}", url);
        await page.GotoAsync(url);

        if (_sessionMode)
        {
            Log.Information("SESSION MODE: Waiting (up to 5 minutes) for chat to appear so session data can be stored...");
            try
            {
                var chatRootSession = page.Locator("div:has-text('live chat'):has(div[data-message-id])").First;
                await chatRootSession.WaitForAsync(new LocatorWaitForOptions { Timeout = 300_000 }); // 5 minutes
                Log.Information("Chat detected. Saving storage state to ./sessions.data ...");
                await context.StorageStateAsync(new BrowserContextStorageStateOptions { Path = "./sessions.data" });
                Log.Information("Session storage saved. You can now re-run without --session to start capturing commands.");
            }
            catch (TimeoutException)
            {
                Log.Error("Chat did not appear within the allotted time (5 minutes). No session saved.");
            }
            return; // end after session capture attempt
        }

        try
        {
            // Wait for chat root (more robust selector fallback)
            var chatRoot = page.Locator("div:has-text('live chat'):has(div[data-message-id])").First;
            await chatRoot.WaitForAsync(new LocatorWaitForOptions { Timeout = 15000 });
            Log.Information("Chat located – starting scan loop.");
        }
        catch (TimeoutException)
        {
            Log.Error("Timed out waiting for chat root. Page content length: {Len}", (await page.ContentAsync()).Length);
            return;
        }

        var known = new HashSet<string>();
        while (!_ct.IsCancellationRequested)
        {
            try
            {
                var nodes = page.Locator("div[data-message-id]");
                var count = await nodes.CountAsync();
                int start = Math.Max(0, count - 30);
                for (int i = start; i < count; i++)
                {
                    var node = nodes.Nth(i);
                    var id = await node.GetAttributeAsync("data-message-id");
                    if (string.IsNullOrEmpty(id) || !known.Add(id)) continue;

                    // raw lines: user, content, time etc
                    string block;
                    try { block = await node.InnerTextAsync(); }
                    catch { continue; }
                    if (string.IsNullOrWhiteSpace(block)) continue;

                    var parts = block.Split("\n\n", StringSplitOptions.None);
                    if (parts.Length < 2) continue;
                    var user = parts[0].Trim();
                    var content = parts[1].Trim();

                    foreach (Match m in _commandRegex.Matches(content))
                    {
                        if (!m.Success) continue;
                        var cmd = m.Groups[1].Value; // keep original case; downstream can lower if needed
                        if (_votes != null) { _votes.Add(user, cmd); }
                        else { await _sink.EmitAsync($"command|{DateTimeOffset.UtcNow:O}|{user}|{cmd}"); }
                    }
                }

                // voting emission logic (once per window end, even if no new votes)
                if (_votes != null && _config.EmitOnWindowClose)
                {
                    var snap = _votes.Snapshot();
                    if (DateTimeOffset.UtcNow >= snap.WindowEnd && snap.WindowEnd != _lastVoteWindowEndEmitted)
                    {
                        var outcome = string.IsNullOrEmpty(snap.WinningCommand) ? "NOTHING" : snap.WinningCommand;
                        var line = $"vote_result|{DateTimeOffset.UtcNow:O}|{snap.WindowStart:O}|{snap.WindowEnd:O}|{outcome}|{snap.Count}";
                        await _sink.EmitAsync(line);
                        Log.Information("Vote window {Start} - {End} result: {Outcome} (count={Count})", snap.WindowStart, snap.WindowEnd, outcome, snap.Count);
                        _lastVoteWindowEndEmitted = snap.WindowEnd;
                    }
                }
            }
            catch (PlaywrightException pex) when (pex.Message.Contains("Target page", StringComparison.OrdinalIgnoreCase))
            {
                Log.Error(pex, "Browser/page closed unexpectedly. Exiting read loop.");
                break;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Loop iteration failed");
            }
            await Task.Delay(250, _ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _sink.DisposeAsync();
    }
}
