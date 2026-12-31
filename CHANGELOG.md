# Changelog

## 0.2.0 (unreleased)

- `ramready hook`: a PreToolUse hook for Claude Code and Codex that checks memory before tests and builds.
- Settings `hookMode` (`enforce`, `remind` or `off`) and `hookCommands`.

## 0.1.0 (2026-12-30)

First version.

- `prepare`: for AI agents; trims at most once before a heavy job and reports whether to start.
- An agent skill in `skills/ramready`.
- `ramready`: trim every process now, with `--exclude` and `--dry-run`.
- `status`, `check`, `record` and `reclaim`.
- JSON output, stable exit codes, optional settings file, English and Traditional Chinese messages.
