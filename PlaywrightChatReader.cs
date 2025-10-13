using Microsoft.Playwright;
using Serilog;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;

namespace ChatReader;

public sealed class PlaywrightChatReader : IAsyncDisposable
{
    private readonly CommandConfig _config;
    private readonly IEventSink _sink;
    private readonly CancellationToken _ct;
    private readonly Regex _commandRegex;
    private readonly VoteAggregator? _votes;
    private readonly bool _sessionMode;
    private readonly string? _sessionProfileName; // e.g. "Profile 1", "Profile 2", or "Default"
    private readonly bool _manualControl; // if true, voting is driven by external start/end commands
    private bool _votingActive;
    private DateTimeOffset _lastVoteWindowEndEmitted = DateTimeOffset.MinValue; // track emitted window to prevent duplicates

    // Console recent votes rendering state
    private readonly List<(DateTimeOffset Start, DateTimeOffset End, string Outcome, int Count)> _recentVotes = new();
    private int _renderedRecentLines = 0;
    private readonly object _consoleRenderGate = new();

    // First vote window result (for std mode consumers)
    private readonly TaskCompletionSource<VoteResult> _firstVoteTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<VoteResult> FirstVoteWindowResult => _firstVoteTcs.Task;

    private DateTimeOffset _lastProgressEmit = DateTimeOffset.MinValue;

    public PlaywrightChatReader(CommandConfig cfg, IEventSink sink, CancellationToken ct, bool sessionMode = false, string? sessionProfileName = null, bool manualControl = false)
    {
        _config = cfg;
        _sink = sink;
        _ct = ct;
        _sessionMode = sessionMode;
        _sessionProfileName = sessionProfileName;
        _manualControl = manualControl;
        _votingActive = !_manualControl; // default active unless manual control engaged
        var flags = cfg.CaseInsensitive ? RegexOptions.IgnoreCase | RegexOptions.Compiled : RegexOptions.Compiled;
        var escaped = cfg.Commands.Select(Regex.Escape);
        var alternation = string.Join("|", escaped);
        var pattern = $@"(?<=^|\s)({alternation})(?=$|\s)"; // tokens already include any prefix characters user desires
        _commandRegex = new Regex(pattern, flags);
        if (cfg.VoteModeEnabled)
            _votes = new VoteAggregator(TimeSpan.FromSeconds(Math.Max(5, cfg.VoteWindowSeconds)), cfg.EnforceOneVotePerUser, timeBasedRollover: !_manualControl);
    }

    public async Task StartVotingAsync()
    {
        if (_votes == null) return;
        _votingActive = true;
        _votes.BeginNewWindow();
        var now = DateTimeOffset.UtcNow;
        // Emit minimal feedback to sink and console
        await _sink.EmitAsync($"vote_start|{now:O}");
        try { Console.Error.WriteLine($"[control] voting started at {now:O}"); } catch { }
        Log.Information("Voting window started (via command)");
    }

    public async Task EndVotingAsync()
    {
        if (_votes == null) return;
        if (!_votingActive) { try { Console.Error.WriteLine("[control] voting already stopped"); } catch { } return; }
        var snap = _votes.Snapshot();
        var outcome = string.IsNullOrEmpty(snap.WinningCommand) ? "NOTHING" : snap.WinningCommand;
        var line = $"vote_result|{DateTimeOffset.UtcNow:O}|{snap.WindowStart:O}|{snap.WindowEnd:O}|{outcome}|{snap.Count}";
        await _sink.EmitAsync(line);
        AppendAndRenderRecentVotes((snap.WindowStart, snap.WindowEnd, outcome, snap.Count));
        if (!_firstVoteTcs.Task.IsCompleted) _firstVoteTcs.TrySetResult(snap);
        _lastVoteWindowEndEmitted = snap.WindowEnd;
        _votes.BeginNewWindow();
        _votingActive = false;
        try { Console.Error.WriteLine($"[control] voting ended: {outcome} ({snap.Count})"); } catch { }
        Log.Information("Voting window ended (via command): {Outcome} count={Count}", outcome, snap.Count);
    }

    private async Task<IBrowser> LaunchBrowserAsync(IPlaywright playwright)
    {
        // Visible browser in session mode; otherwise headless unless debug / failure.
        var edgeOptions = new BrowserTypeLaunchOptions
        {
            Channel = "chrome",
            Headless = !_sessionMode, // show UI if session mode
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

    private static (string? rootPath, string? profileArg) ResolveChromeUserDataRootAndProfile(string? profileName)
    {
        try
        {
            string baseDir;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "User Data");
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Personal), "Library", "Application Support", "Google", "Chrome");
            }
            else // Linux
            {
                // Stable channel directory name can vary; google-chrome or chromium. Use google-chrome first.
                var candidate = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Personal), ".config", "google-chrome");
                baseDir = Directory.Exists(candidate) ? candidate : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Personal), ".config", "chromium");
            }
            if (!Directory.Exists(baseDir)) return (null, null);
            if (string.IsNullOrWhiteSpace(profileName)) return (baseDir, null);
            // Profile directories are named 'Default', 'Profile 1', 'Profile 2', etc.
            var profileDir = Path.Combine(baseDir, profileName);
            if (!Directory.Exists(profileDir)) return (null, null);
            return (baseDir, $"--profile-directory={profileName}");
        }
        catch
        {
            return (null, null);
        }
    }

    private async Task<IBrowserContext?> TryLaunchPersistentProfileAsync(IPlaywright playwright)
    {
        if (!_sessionMode || string.IsNullOrWhiteSpace(_sessionProfileName)) return null;
        var (root, profileArg) = ResolveChromeUserDataRootAndProfile(_sessionProfileName);
        if (root == null)
        {
            Log.Warning("Could not resolve Chrome user data root or profile '{Profile}'. Continuing with ephemeral context (no extensions).", _sessionProfileName);
            return null;
        }
        // IMPORTANT: user must have Chrome closed or a separate copy of the profile to avoid DB locks.
        Log.Information("Launching persistent Chrome with user data dir {Root} and profile '{Profile}'.", root, _sessionProfileName);
        try
        {
            var args = new List<string> { "--disable-blink-features=AutomationControlled" };
            if (profileArg != null) args.Add(profileArg);
            var ctx = await playwright.Chromium.LaunchPersistentContextAsync(root, new BrowserTypeLaunchPersistentContextOptions
            {
                Channel = "chrome",
                Headless = false,
                Args = args.ToArray()
            });
            return ctx;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to launch persistent context with extensions; falling back to ephemeral context.");
            return null;
        }
    }

    private void AppendAndRenderRecentVotes((DateTimeOffset Start, DateTimeOffset End, string Outcome, int Count) v)
    {
        if (Console.IsOutputRedirected) return; // avoid garbling redirected output
        lock (_consoleRenderGate)
        {
            _recentVotes.Add(v);
            while (_recentVotes.Count > 3) _recentVotes.RemoveAt(0);

            // Move cursor up the lines we printed last time
            if (_renderedRecentLines > 0)
            {
                Console.Write($"\x1b[{_renderedRecentLines}A");
            }

            var lines = new List<string>
            {
                "Recent votes (last 3):"
            };
            // newest first
            foreach (var item in _recentVotes.AsEnumerable().Reverse())
            {
                var label = string.IsNullOrEmpty(item.Outcome) || item.Outcome == "NOTHING" ? "No votes" : item.Outcome;
                lines.Add($"- {item.End:HH:mm:ss} | {label} ({item.Count})");
            }
            // ensure consistent number of lines (pad if fewer than 3 entries)
            while (lines.Count < 1 + 3) lines.Add(string.Empty);

            // Render: clear each line then write
            foreach (var line in lines)
            {
                Console.Write("\x1b[2K"); // clear entire line
                Console.WriteLine(line);
            }
            _renderedRecentLines = lines.Count;
        }
    }

    public async Task RunAsync(string token)
    {
        using var playwright = await Playwright.CreateAsync();

        IBrowser? browser = null;
        IBrowserContext? context = await TryLaunchPersistentProfileAsync(playwright);
        bool persistent = context != null;
        if (context == null)
        {
            browser = await LaunchBrowserAsync(playwright);
            context = await browser.NewContextAsync(new BrowserNewContextOptions
            {
                ViewportSize = null,
                UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36",
                StorageStatePath = System.IO.File.Exists("./sessions.data") ? "./sessions.data" : null
            });
        }

        var page = context.Pages.FirstOrDefault() ?? await context.NewPageAsync();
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
                if (!persistent) // only save storage state for ephemeral context
                {
                    Log.Information("Chat detected. Saving storage state to ./sessions.data ...");
                    await context.StorageStateAsync(new BrowserContextStorageStateOptions { Path = "./sessions.data" });
                    Log.Information("Session storage saved. You can now re-run without --session to start capturing commands.");
                }
                else
                {
                    Log.Information("Chat detected using existing Chrome profile '{Profile}'. Extensions & cookies already active.", _sessionProfileName);
                }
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
            // enable vote collection only after chat is located (manual mode starts inactive until 'start')
            if (!_manualControl) _votingActive = true;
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
                        if (_votes != null)
                        {
                            if (_votingActive)
                            {
                                _votes.Add(user, cmd);
                            }
                        }
                        else { await _sink.EmitAsync($"command|{DateTimeOffset.UtcNow:O}|{user}|{cmd}"); }
                    }
                }

                // optional heartbeat (manual mode only)
                if (_manualControl && _config.HeartbeatEnabled)
                {
                    var now = DateTimeOffset.UtcNow;
                    var interval = TimeSpan.FromSeconds(Math.Max(1, _config.HeartbeatIntervalSeconds));
                    if (now - _lastProgressEmit > interval)
                    {
                        await _sink.EmitAsync($"heartbeat|{now:O}|votingActive={_votingActive}");
                        _lastProgressEmit = now;
                    }
                }

                // voting emission logic (automatic windows case only)
                if (_votes != null && _config.EmitOnWindowClose && !_manualControl)
                {
                    var snap = _votes.Snapshot();
                    if (DateTimeOffset.UtcNow >= snap.WindowEnd && snap.WindowEnd != _lastVoteWindowEndEmitted)
                    {
                        var outcome = string.IsNullOrEmpty(snap.WinningCommand) ? "NOTHING" : snap.WinningCommand;
                        var line = $"vote_result|{DateTimeOffset.UtcNow:O}|{snap.WindowStart:O}|{snap.WindowEnd:O}|{outcome}|{snap.Count}";
                        await _sink.EmitAsync(line);
                        Log.Information("Vote window {Start} - {End} result: {Outcome} (count={Count})", snap.WindowStart, snap.WindowEnd, outcome, snap.Count);
                        _lastVoteWindowEndEmitted = snap.WindowEnd;
                        _votes.BeginNewWindow();
                        AppendAndRenderRecentVotes((snap.WindowStart, snap.WindowEnd, outcome, snap.Count));
                        if (!_firstVoteTcs.Task.IsCompleted) _firstVoteTcs.TrySetResult(snap);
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

        if (!_firstVoteTcs.Task.IsCompleted && _votes != null)
        {
            // Ensure a result is available if loop ended unexpectedly: emit current snapshot
            try { _firstVoteTcs.TrySetResult(_votes.Snapshot()); } catch { }
        }

        if (persistent)
        {
            try { await context.CloseAsync(); } catch { }
        }
        else
        {
            try { await context.CloseAsync(); } catch { }
            if (browser != null) { try { await browser.CloseAsync(); } catch { } }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _sink.DisposeAsync();
    }
}
