# pump-chat-reader

Reads live Pump.fun token chat using Playwright, detects configured command tokens (e.g., !wave), optionally aggregates time-based vote windows, and emits normalized events to either a file, named pipes, or returns a winning command via std mode.

Note: Named pipes are Windows-only. File and std modes are cross-platform.

## Quick start
- Requires .NET 8 SDK
- Build: `dotnet build -c Release`
- First run creates a sample `command-config.json` if missing

Examples:
- Pipe mode (default):
  - `pump-chat-reader --token <TOKEN_ENDING_WITH_pump>`
- File mode:
  - `pump-chat-reader --token <TOKEN> --mode file --pipe-name ./events.log`
- Std mode (exit code = winning token index):
  - `pump-chat-reader --token <TOKEN> --mode std --commands "!a,!b,!c"`

## Usage
```
pump-chat-reader --token <TOKEN> [--mode file|pipe|std] [--pipe-name <PATH>] [--cfg <CONFIG>] [--commands <TOKENS>] [--vote-window <SECONDS>] [--session] [--verbose]
```
Options:
- `--token <TOKEN>`: Pump.fun token address (must end with `pump`). Required.
- `--mode <MODE>`: `pipe` (default), `file`, or `std`.
- `--pipe-name <PATH>`: Base pipe name when `mode=pipe` (creates `<base>-vote` and `<base>-listen`, and a control pipe at `<base>`). When `mode=file`, this is the output file path.
- `--cfg <CONFIG>`: Path to command config JSON. Default `./command-config.json`.
- `--commands <TOKENS>`: Comma-separated command tokens to override config (e.g., `"!glow,!wave,!shake"`).
- `--vote-window <SECONDS>`: Vote window length in seconds (min enforced = 5).
- `--session`: Opens a visible browser; waits for chat; saves `./sessions.data` then exits. Use for initial login/cookies.
- `--verbose`: Enable verbose logging.

## Emitted events
- Vote results (when vote mode is enabled):
  - `vote_result|<EmitTS>|<WindowStart>|<WindowEnd>|<WinningCommandOrNOTHING>|<WinningCount>`
- Immediate detections (when not in vote mode or when listen mode is enabled):
  - `command|<ISO8601_TS>|<User>|<Command>`
  - or `listen|<ISO8601_TS>|<User>|<Command>` in listen mode
- Heartbeats (manual pipe mode only if enabled in config):
  - `heartbeat|<ISO8601_TS>|votingActive=<bool>|listenActive=<bool>`

In pipe mode, events are written to two data pipes:
- `<base>-vote` for voting events
- `<base>-listen` for command/listen/heartbeat events

A command/control pipe `<base>` accepts:
- `vote-start`: begin a new vote window and start tallying
- `vote-end`: end current vote window and emit a `vote_result`
- `listen`: enable immediate command notifications (`listen|...`)

## Std mode exit code
- After the first vote window completes, the process exits with:
  - 0: no votes (NOTHING) or winner not in the provided command list
  - N (1-based): index of winning token in the active command list

## Config file (command-config.json)
```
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
Notes:
- `Commands` are matched as whole tokens (case-insensitive by default).
- `VoteModeEnabled` is forced ON for `pipe` and `std` modes.

## Troubleshooting
- No events: verify token and that chat loads; try `--session` once to persist cookies.
- Pipe not receiving: ensure a client connects; server recreates on disconnect and buffers events.
- Increase verbosity with `--verbose` and check `./logs/pump-chat-reader.log`.

## License
Choose a license (MIT/Apache-2.0/etc.).
