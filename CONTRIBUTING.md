# Contributing

Issues and pull requests are welcome in English or Traditional Chinese（歡迎使用正體中文）.

## Before you start

- Open an issue first for new features, so we can agree on the scope.
- Out of scope: closing other programs, background auto-cleaning, kernel drivers, changing system settings, network access and telemetry.
- **Do not copy code from GPL projects**, including Mem Reduct and WinMemoryCleaner. This project is MIT.

## Build and test

```powershell
dotnet build
dotnet test
```

The tests are safe to run: real trimming only targets a helper process that the tests start themselves.

**Never call `App.Run` with no arguments, `prepare`, or `--execute` from a test.** That would trim the whole computer. Test the logic through `Reclaimer` and `Preparer` with the fakes in `tests/RamReady.Tests/Fakes.cs`.

## Pull requests

- Add a test for each behaviour change.
- Keep both languages of user-facing messages (`Lang.T`) and both READMEs in step.
- When packages change, commit the updated `packages.lock.json`.
- JSON fields may be added but not renamed or removed. Exit codes must stay between 0 and 255 and keep their meaning.
- New Windows API calls need a link to the Microsoft documentation, error handling and, for structs, a size check in `NativeLayoutTests`.

Code comments are in Traditional Chinese for now; English comments are fine in new code.

## Releasing (maintainers)

1. Update the SDK in `global.json` to the newest 10.0.4xx, run `dotnet restore --force-evaluate`, and commit the lock files. The released exe contains the .NET runtime, so this is how it gets security fixes.
2. Update `<Version>` in `Directory.Build.props` and `CHANGELOG.md`.
3. Push a tag such as `v0.1.0`. GitHub Actions tests, builds and creates a **draft** release.
4. Try the zip, then publish the draft by hand.
