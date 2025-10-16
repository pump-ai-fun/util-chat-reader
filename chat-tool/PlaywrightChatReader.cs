using Microsoft.Playwright;
using Serilog;
using System;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace ChatReader;

/// <summary>
/// Headless (or session) Playwright-based chat reader that:
/// - navigates to a Pump.fun token page,
/// - locates the live chat,
/// - extracts raw messages,
/// - dispatches them to registered tool commands to handle custom logic.
/// </summary>
public sealed class PlaywrightChatReader : IAsyncDisposable
{
    private readonly CommandConfig _config;
    private readonly CancellationToken _ct;
    private readonly bool _sessionMode;

    public IPage Page { get; private set; } = null!;

    public IPlaywright Playwright { get; private set; } = null!;
    public IBrowser Browser { get; private set; } = null!;
    public IBrowserContext Context { get; private set; } = null!;
    // Dispatcher to fan-out messages to commands
    private readonly Tools.ToolCommandDispatcher _dispatcher;

    public PlaywrightChatReader(CommandConfig cfg, Tools.ToolCommandDispatcher dispatcher, CancellationToken ct, bool sessionMode = false)
    {
        _config = cfg;
        _dispatcher = dispatcher;
        _ct = ct;
        _sessionMode = sessionMode;
    }

    private async Task<IBrowser> LaunchBrowserAsync(IPlaywright playwright)
    {
        var edgeOptions = new BrowserTypeLaunchOptions
        {
            Channel = "chrome",
            Headless = !_sessionMode,
            Args = _sessionMode
                ? new[] { "--disable-blink-features=AutomationControlled" }
                : new[] { "--headless=new", "--disable-blink-features=AutomationControlled", "--mute-audio" }
        };
        try
        {
            Log.Debug("Attempting to launch Chrome (channel=chrome) {Mode}...", _sessionMode ? "(visible)" : "headless");
            return await playwright.Chromium.LaunchAsync(edgeOptions);
        }
        catch (PlaywrightException ex)
        {
            Log.Warning(ex, "Chrome channel launch failed. Falling back to bundled Chromium.");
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

    public async Task Load(string token)
    {
        Playwright = await Microsoft.Playwright.Playwright.CreateAsync();
        Browser = await LaunchBrowserAsync(Playwright);
        Context = await Browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = null,
            UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36",
            StorageStatePath = System.IO.File.Exists("./sessions.data") ? "./sessions.data" : null
        });

        Page = Context.Pages.FirstOrDefault() ?? await Context.NewPageAsync();
        var url = $"https://pump.fun/coin/{token}";
        Log.Information("Navigating to {Url}", url);
        await Page.GotoAsync(url);

        if (_sessionMode)
        {
            Log.Information("SESSION MODE: Waiting (up to 5 minutes) for chat to appear so session data can be stored...");
            try
            {
                var chatRootSession = Page.Locator("div:has-text('live chat'):has(div[data-message-id])").First;
                await chatRootSession.WaitForAsync(new LocatorWaitForOptions { Timeout = 300_000 });
                Log.Information("Chat detected. Saving storage state to ./sessions.data ...");
                await Context.StorageStateAsync(new BrowserContextStorageStateOptions { Path = "./sessions.data" });
                Log.Information("Session storage saved. You can now re-run without --session to start capturing commands.");
            }
            catch (TimeoutException)
            {
                Log.Error("Chat did not appear within the allotted time (5 minutes). No session saved.");
            }
            return;
        }

        try
        {
            var chatRoot = Page.Locator("div:has-text('live chat'):has(div[data-message-id])").First;
            await chatRoot.WaitForAsync(new LocatorWaitForOptions { Timeout = 15000 });
            Log.Information("Chat located – starting scan loop.");
        }
        catch (TimeoutException)
        {
            Log.Error("Timed out waiting for chat root. Page content length: {Len}", (await Page.ContentAsync()).Length);
            return;
        }
    }

    /// <summary>
    /// Launch browser, optionally capture session, and run the message scanning loop until cancelled.
    /// Calls command handlers with initial backlog and then per new message.
    /// </summary>
    public async Task RunAsync()
    {
        var known = new HashSet<string>();

        // initial backlog: get last X messages (e.g., 30)
        async Task DispatchLatestAsync(bool initial)
        {
            var nodes = Page.Locator("div[data-message-id]");
            var start = await nodes.CountAsync() - 1;
            int count = Math.Min(start, 30);
            var batch = new List<RawChatMessage>();
            for (int i = start; i > count; i--)
            {
                var node = nodes.Nth(i);
                var id = await node.GetAttributeAsync("data-message-id");
                if (string.IsNullOrEmpty(id)) continue;
                if (!initial && !known.Add(id)) continue;

                string block;
                try { block = await node.InnerTextAsync(); }
                catch { continue; }
                if (string.IsNullOrWhiteSpace(block)) continue;

                var parts = block.Split("\n\n", StringSplitOptions.None);
                if (parts.Length < 2) continue;
                var user = parts[0].Trim();
                var content = parts[1].Trim();

                batch.Add(new RawChatMessage(id, user, content, DateTimeOffset.UtcNow));
            }
            if (batch.Count > 0)
            {
                await _dispatcher.DispatchMessagesAsync(batch, _ct);
            }
        }

        // Initial backlog dispatch
        await DispatchLatestAsync(initial: true);

        while (!_ct.IsCancellationRequested)
        {
            try
            {
                await DispatchLatestAsync(initial: false);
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
        try { await Context.CloseAsync(); } catch { }
        if (Browser != null) { try { await Browser.CloseAsync(); } catch { } }
    }
}
