---
name: ramready
description: Check and reclaim RAM on Windows before memory-heavy work. Use before running a full test suite, build, simulation, local model or many browsers on Windows or WSL, or when the user says memory is full.
---

# ramready

Run this once before a memory-heavy job. Allow 2 minutes; it usually returns at once.

```bash
ramready prepare        # from WSL: ramready.exe prepare
```

| Exit code | Do this |
|---|---|
| 0 | Start the job right away. Memory fills up again within minutes, so if you start more than a few minutes later, run `ramready prepare` once more first |
| 3 | Do not start. Run fewer jobs in parallel, or wait for running ones to finish, then try again. If it still fails, tell the user which programs use the most memory; the output lists them |
| 4 | Do not start. Reclaiming cannot help. Ask the user to close programs |
| 9 | It was cancelled. Run it again only if the job is still needed |
| other | Report the message to the user |

If the command is not found, tell the user and continue without it. Do not install it yourself.

## Rules

- Do not call it in a loop. It trims at most once every 10 minutes, so repeating does not help.
- Do not close programs you did not start.
- Run `ramready` with no arguments only when the user asks to free memory now. It trims every program and ignores the threshold.
- Trimming does not fix a memory leak. If a process you started keeps growing, stop that process.
- Use `--max-load <percent>` only when the user or the project gives a different threshold.
