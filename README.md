# pump-chat-reader

Reads live [Pump.fun](https://pump.fun) token chat in real time with Playwright, detects configured command tokens (e.g. `!wave`, `#boom`), optionally aggregates *vote windows*, and emits normalized events to either a flat file or a named pipe for downstream consumers (game engines, bots, overlays, lighting controllers, etc.).

---
## Table of Contents
1. Features
2. Quick Start
3. Installation
4. Usage
5. Command / Vote Configuration
6. Event Output Formats
7. Session Mode (Login & Persisting Cookies)
8. Architecture Overview
9. Integrating with Other Apps
10. Troubleshooting
11. Roadmap / Ideas
12. Contributing
13. License

---
## 1. Features
- Headless (or visible) Playwright browser scrapes live Pump.fun chat.
- Simple JSON config defines any number of command tokens (case-insensitive by default).
- Optional voting mode with rolling time windows (e.g. 60s) and per-user vote enforcement.
- Emits lightweight, line-oriented events (easy to parse in any language).
- Output targets:
  - Append to UTF-8 file.
  - Named pipe (Windows) for near-zero latency IPC.
- Robust tokenized command detection using safe, pre-escaped regex alternation.
- Session bootstrap mode to persist authenticated context (storage state) to `./sessions.data`.
- Structured logging with Serilog (console + rolling log files under `./logs`).
- Minimal external dependencies: Playwright + Spectre.Console.Cli + Serilog.

---
## 2. Quick Start
```bash
# Clone
git clone <your-fork-or-repo-url>
cd util-chat-reader

# Restore & build (.NET 8 SDK required)
dotnet build -c Release

# First run will auto-create a sample command-config.json
./bin/Release/net8.0/pump-chat-reader --token <TOKEN_ADDRESS_ENDING_WITH_pump>
```
Example:
```bash
pump-chat-reader --token 7abc1234567890abcdef1234567890abcdef1234567890abcdefpump
```

---
## 3. Installation
### Prerequisites
- .NET 8 SDK: https://dotnet.microsoft.com/en-us/download
- Playwright browsers (first run will download automatically). If you ever need: `pwsh -c "npx playwright install"` (normally not required because the NuGet package manages it).

### Build From Source
```bash
dotnet restore
dotnet publish -c Release -r win-x64 --self-contained false -o publish/
```
Run from publish folder:
```bash
./publish/pump-chat-reader --help
```

### (Optional) Global Tool Packaging (Future)
Planned: pack as a dotnet tool for `dotnet tool install -g pump-chat-reader`.

---
## 4. Usage
```
pump-chat-reader --token <TOKEN> [--mode file|pipe] [--path <OUTPUT>] [--cfg <CONFIG>] [--session] [--verbose]
```
| Option | Description | Default |
|--------|-------------|---------|
| `--token` | Pump.fun token address (must end with `pump`). | (required) |
| `--mode` | Output sink: `file` or `pipe`. | `file` |
| `--path` | File path (when mode=file) or named pipe name (when mode=pipe). | `./chat-output.out` |
| `--cfg` | Path to command config JSON. | `./command-config.json` |
| `--session` | Launch visible browser to capture login/auth session then exit. | off |
| `--verbose` | Enable verbose (Debug) logging. | off |

### Examples
Output to file:
```bash
pump-chat-reader --token <TOKEN> --cfg ./command-config.json --mode file --path ./events.log
```
Output to a named pipe (consumer connects separately):
```bash
pump-chat-reader --token <TOKEN> --mode pipe --path pump_chat_pipe
```
Verbose + custom config:
```bash
pump-chat-reader --token <TOKEN> --cfg ./my-commands.json --verbose
```

---
## 5. Command / Vote Configuration
`command-config.json` (auto-created if missing):
```json
{
  "Commands": ["!glow", "!wave", "!shake"],
  "VoteModeEnabled": true,
  "VoteWindowSeconds": 60,
  "EnforceOneVotePerUser": true,
  "EmitOnWindowClose": true,
  "CaseInsensitive": true,
  "HeartbeatEnabled": false,
  "HeartbeatIntervalSeconds": 2
}
```
Fields:
- `Commands`: Exact tokens to search for (include prefix like `!` if desired). Matching is word/token based (ensures boundaries).
- `VoteModeEnabled`: If true, commands are tallied instead of emitted individually.
- `VoteWindowSeconds`: Rolling window length (min enforced internally = 5s).
- `EnforceOneVotePerUser`: One command counted per user per active window.
- `EmitOnWindowClose`: Emit a vote_result line once each window completes.
- `CaseInsensitive`: Case-insensitive detection.
- `HeartbeatEnabled`: When true and running in manual pipe mode, emits a heartbeat line periodically for liveness.
- `HeartbeatIntervalSeconds`: Interval (in seconds) for heartbeats; ignored when `HeartbeatEnabled` is false.

Change config while the app is stopped; restart to apply.

---
## 6. Event Output Formats
All events are single UTF-8 lines (newline terminated). Fields use pipe `|` delimiters for easy splitting.

### a) Command Events (when VoteModeEnabled = false)
```
command|<ISO8601_TS>|<User>|<Command>
```
Example:
```
command|2024-09-09T12:34:56.7890123Z|AlphaTrader|!wave
```

### b) Vote Result Events (when VoteModeEnabled = true)
```
vote_result|<EmitTS>|<WindowStart>|<WindowEnd>|<WinningCommandOrNOTHING>|<WinningCount>
```
Example:
```
vote_result|2024-09-09T12:35:00.005Z|2024-09-09T12:34:00.000Z|2024-09-09T12:35:00.000Z|!glow|17
```
If no votes were cast, `WinningCommandOrNOTHING` is `NOTHING` and count is `0`.

(Internal tally per command is retained only in-memory; expose if needed in future.)

---
## 7. Session Mode (Login & Persisting Cookies)
Some chats may require you to be authenticated for full content. Use session mode once:
```bash
pump-chat-reader --token <TOKEN> --session
```
This launches a **visible** Edge (or Chromium fallback) window. Log in / solve captchas / accept cookies. When the chat appears, the tool saves storage state to `./sessions.data` and exits. Subsequent non-session runs reuse that file (cookies / local storage) headlessly.

If the chat does not appear within 5 minutes, it times out (no session saved).

Delete `sessions.data` to force a fresh login.

---
## 8. Architecture Overview
```
??????????????????     ??????????????????????     ????????????????????????
? Playwright Page ? ??? ? PlaywrightChatReader? ??? ? IEventSink (file/pipe)?
??????????????????     ??????????????????????     ????????????????????????
           ?                         ?
           ?  Regex token scan       ? VoteAggregator (optional)
           ?                         ?
      Raw chat nodes           Window tally & snapshot
```
Core components:
- `PlaywrightChatReader`: Navigates to token page, locates chat root, incremental poll, regex command extraction.
- `VoteAggregator`: Maintains a rolling window + per-user vote sets.
- `IEventSink` & implementations: Abstraction for event emission (file or named pipe).
- `CommandConfig`: JSON-configurable behavior.

Polling loop intentionally simple (250ms delay) to avoid over-complication while keeping latency low.

---
## 9. Integrating with Other Apps
### File Tail
Any language can tail the output file:
```bash
powershell -Command "Get-Content -Path events.log -Wait"
```
### Named Pipe (C# consumer example)
```csharp
using var client = new NamedPipeClientStream(".", "pump_chat_pipe", PipeDirection.In);
client.Connect();
using var reader = new StreamReader(client);
while (true)
{
    var line = reader.ReadLine();
    if (line == null) break;
    // parse
}
```
### Game Engine / OBS / Lights
- Pipe is ideal for low-latency triggers (e.g. `!wave` triggers particle system).
- Vote results can drive periodic larger effects.

---
## 10. Troubleshooting
| Issue | Cause | Fix |
|-------|-------|-----|
| No events emitted | Wrong token or chat not yet loaded | Verify token page manually / use `--session` first |
| Session mode never saves | Chat selector not matched | Ensure chat actually appears; extend logic if UI changes |
| Pipe never outputs | Consumer not connected yet | Connect a pipe client; events before connection are buffered when using pipe mode |
| Regex misses commands | Token not isolated by whitespace | Add distinct prefixes or refine pattern in code (open issue) |
| Playwright launch error | Edge/Chromium channel mismatch | It auto-falls-back; try deleting browsers cache or update Playwright |

Increase verbosity with `--verbose` and check `./logs/pump-chat-reader.log`.

---
## 11. Roadmap / Ideas
- Emit full vote tallies JSON line (`vote_tally|...|{...}`) optionally.
- WebSocket output sink.
- Cross-platform named pipe / Unix domain socket support.
- Live reload of command config.
- Packaging as a global dotnet tool.
- Docker image.
- Test harness with synthetic chat HTML.

Open issues / PRs welcomed.

---
## 12. Contributing
1. Fork + branch (`feature/xyz`).
2. Add/update tests if/when they exist (future test project planned).
3. Run `dotnet format` (if configured) & ensure build passes.
4. Submit PR with concise description.

---
## 13. License
Choose a license (MIT / Apache-2.0 / etc.) and place it in `LICENSE`. (Current: UNLICENSED placeholder.)

---
## Appendix: Design Notes
- Chat scanning uses a sliding window of most recent ~30 nodes to reduce DOM calls.
- Regex pattern pre-compiles alternation of escaped tokens and applies word-boundary style lookarounds: `(?<=^|\s)(token1|token2)(?=$|\s)`.
- VoteAggregator resets window by time rather than by explicit tick to stay deterministic.
- Emission lines are intentionally narrow to keep overhead minimal.

Enjoy building reactive stream overlays, bots, and real-time experiences with pump-chat-reader!