# ramready

**English** · [正體中文](README.zh-TW.md)

Keep AI coding agents from filling up your RAM on Windows. An agent calls `ramready prepare` before a heavy job; if memory is too full it is reclaimed once, and the agent is told whether to start.

```text
> ramready prepare
Ready: memory use fell below 80% after reclaiming
```

- **Made for agents:** one command, a clear yes or no through the exit code, JSON when needed, no prompts and no administrator rights to wait for.
- **Safe to leave alone:** it never closes a program, never reads or writes another program's memory, and nothing keeps running in the background.
- **Self-contained:** documented Windows APIs only, no driver, no network access, no telemetry. Works from WSL.

People can use it too: `ramready` on its own trims everything at once. In one real run on a 64 GB PC, where a game was holding 38 GiB, memory use went from 95% to 38%. Your result depends on what is running; see [What to expect](#what-to-expect).

> Early version (0.x). Tested on Windows 11 x64 only.

| Environment | Supported |
|---|---|
| Windows 11 x64 | Yes |
| WSL | Yes, by calling `ramready.exe`. It measures and trims the Windows side. Memory used inside WSL is left to WSL's own [`autoMemoryReclaim`](https://learn.microsoft.com/en-us/windows/wsl/wsl-config) |
| macOS, native Linux | No. Trimming relies on a Windows feature |

## Install

Download the zip from [Releases](https://github.com/kuangltw/ramready/releases), unzip it, and add that folder to your user `PATH` so that agents can find `ramready`. Nothing else is needed.

The file is not code-signed, so Windows may show an "unknown publisher" warning. Every release is built by GitHub Actions from the tagged source. You can check that yourself:

```powershell
gh attestation verify ramready-0.1.0-win-x64.zip --repo kuangltw/ramready
```

## For AI agents

There are two ways. We suggest the hook: the program does the checking, so nothing is added to the agent's context until it has something to say. In our own use, agents that only had the skill installed could see it and never used it.

### Enforced by a hook (Claude Code, Codex)

The program checks before each test or build, so you do not need to add any rules to `AGENTS.md` or `CLAUDE.md`.

> **Check `ramready --version` first: it must be 0.2.0 or later.** Older versions do not know `hook` and return 2, which makes the agent block every shell command.

Add this to `~/.claude/settings.json` for Claude Code, or `~/.codex/hooks.json` for Codex, which also asks you to trust it once through `/hooks`. Inside WSL, use `ramready.exe hook`.

```json
{
  "hooks": {
    "PreToolUse": [
      { "matcher": "Bash|PowerShell", "hooks": [{ "type": "command", "command": "ramready hook", "timeout": 30 }] }
    ]
  }
}
```

You choose how strict it is with `hookMode` in the [settings](#settings):

| `hookMode` | When memory use is at the threshold or above |
|---|---|
| `enforce` (default) | The command is blocked, and the agent is told to run `ramready prepare` or to wait |
| `remind` | The command runs, and the agent only gets a reminder |
| `off` | Nothing is checked |

- It recognises common test and build commands, such as `dotnet test`, `npm run build`, `pytest`, `cargo test`, `gradle build` and `docker compose up`. Add your own scripts with `hookCommands`.
- Other commands pass through without a memory check.
- It is a resource check, not a security feature: it goes by the text of the command, and if the hook itself fails, the command runs.
- The hook never trims anything by itself.
- We tested it with Claude Code. The Codex setup follows its documentation and uses the same format; please open an issue if it does not work for you.

### By written instructions (any agent)

Paste this into `AGENTS.md` or `CLAUDE.md`, or copy [`skills/ramready`](skills/ramready/SKILL.md) into your agent's skills folder:

```markdown
Before a memory-heavy job (full test suite, build, simulation, local model, many browsers), run
`ramready prepare`. From WSL, run `ramready.exe prepare`. Allow it 2 minutes.
- Exit 0: start the job.
- Exit 3: do not start. Run fewer jobs in parallel or wait for running ones, then try again.
  If it still fails, tell the user which programs use the most memory (they are in the output).
- Exit 4: do not start. Reclaiming cannot help; ask the user to close programs.
- Other codes: report the message. Do not retry in a loop, and do not close programs you did not start.
- Never run `ramready` without arguments to explore it: that trims every program at once. Use `ramready --help`.
```

Or let the shell decide:

```bash
ramready prepare && dotnet test                              # Bash, PowerShell 7
ramready prepare; if ($LASTEXITCODE -eq 0) { dotnet test }   # Windows PowerShell 5.1
```

### How `prepare` decides

It looks once, at the moment it is called. The first row that matches applies:

| Situation | What happens | Exit code |
|---|---|---|
| Committed memory is at 95% of its limit or more | Not trimmed, because it would not help | 4 |
| Memory use is below the threshold | Nothing is trimmed | 0 |
| Another agent trimmed within the last minute | Waits up to 60 s for the effect | 0 or 3 |
| Memory was trimmed in the last 10 minutes | Not repeated; only reports | 3 |
| Otherwise | Trims **once**, waits up to 60 s, looks again | 0 or 3 |

Nothing keeps running afterwards, so it cannot trim over and over in the background. It does not reserve memory either: two jobs that pass the check together can still fill the RAM.

## Other commands

```powershell
ramready                         # trim every process now
ramready --exclude Code,node     # keep some programs untouched
ramready --dry-run               # show what would be done
ramready prepare --max-load 60   # a different threshold, this time only
ramready status --top 10         # current memory use
```

### Settings

Optional file `%LOCALAPPDATA%\ramready\config.json`. `--max-load` wins over it, and `--exclude` adds to it. A mistake in the file is reported, never ignored.

```json
{
  "maxLoadPercent": 80,
  "reclaimIntervalMinutes": 10,
  "exclude": [],
  "hookMode": "enforce",
  "hookCommands": ["run-simulation.sh"]
}
```

The first two apply to `prepare` and the hook; `exclude` applies whenever every process is trimmed. `hookMode` is `enforce`, `remind` or `off`. `hookCommands` adds to the commands the hook checks: a command that contains one of these texts counts as heavy. Changes take effect at once. Version 0.1.0 rejects the two hook settings, so remove them if you go back to it. Set `RAMREADY_LANG` to `en` or `zh` to choose the message language.

### Advanced

| Command | Purpose |
|---|---|
| `check --min-available 16GB --min-commit-headroom 8GB` | Pass or fail, changes nothing |
| `record --duration 300 --out run.jsonl --process game` | One sample per second to a file |
| `reclaim --all` / `reclaim --process <PID or name>` | Preview; add `--execute` to trim, `--observe 60` to watch the effect (changes made by other programs meanwhile are included) |

Add `--json` to any command, and `--details` to list each process when trimming all of them.

## What to expect

Trimming moves a program's pages out of its *working set*. Pages it still needs come back as soon as it touches them; pages it has not used for a while stay out, and that is the memory you gain.

- It helps most when a program holds a lot of memory it is not using, such as files a game loaded earlier.
- It helps little when everything in memory is in use. In one of our runs, active development tools took back about 87% within 5 minutes.
- **It does not fix a memory leak** and does not lower committed memory. Only closing the program does that.
- Programs may stutter for a moment. Save your work first. A similar tool has [a report](https://github.com/IgorMundstein/WinMemoryCleaner/issues/131) of programs crashing when clicked during cleaning. We have not seen that, but our testing is limited to a few runs on one PC.
- File cache is not cleared, because Windows already counts it as available.

Core system processes, Windows Defender, the WSL virtual machine and Memory Compression are never touched. Services and programs running as administrator are skipped unless you run `ramready` as administrator.

Some online games have strict rules about third-party tools. Check them, or use `--exclude`.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | Success, or ready |
| 2 | Wrong arguments or settings |
| 3 | Not enough memory available |
| 4 | Committed memory is short: close programs, do not reclaim |
| 5 | Access denied |
| 6 | Process not found, or the name is ambiguous |
| 7 | Process is protected |
| 8 | Reclaimed a moment ago, or another run is in progress |
| 9 | Timed out or cancelled |
| 10 | Not supported |
| 11 | Partly done |
| 20 | Internal error |

`ramready hook` is different: it always returns 0, or 1 if it failed, because agents treat 2 as "block".

In scripts, rely on exit codes and the JSON fields `code`, `reason` and `result`, not on message text. Within schema version 1, fields are only added. Sizes are in bytes. Top-level fields that do not apply are left out; a value that could not be read is `null`.

## Build

Needs the exact .NET SDK version in [`global.json`](global.json), so that every build uses the same packages.

```powershell
dotnet build
dotnet test
```

See [CONTRIBUTING.md](CONTRIBUTING.md). Licensed under [MIT](LICENSE).
