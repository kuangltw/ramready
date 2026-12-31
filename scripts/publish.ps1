# Builds the native single-file ramready.exe, checks that it runs, and packs it into dist/.
# Needs the Visual Studio "Desktop development with C++" tools (present on GitHub's runners).
param([Parameter(Mandatory)][string]$Version)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$out = Join-Path $root 'out'
$dist = Join-Path $root 'dist'
foreach ($folder in $out, $dist) {
    if (Test-Path $folder) { throw "$folder already exists; remove it first" }
}

# The native compiler package is not in the committed lock files, so that building and testing do
# not download it. Its version follows the SDK version in global.json. A separate lock file is used,
# because NuGet refuses to restore with locking off while packages.lock.json exists (NU1005).
dotnet publish "$root/src/RamReady.Cli" -c Release -r win-x64 -o $out `
    -p:PublishAot=true -p:NuGetLockFilePath=obj/publish.lock.json "-p:Version=$Version"
if ($LASTEXITCODE) { throw "publish failed: $LASTEXITCODE" }

# Only commands that change nothing. JSON in particular can break in a native build.
$exe = Join-Path $out 'ramready.exe'
& $exe --version
if ($LASTEXITCODE) { throw 'ramready --version failed' }
$status = & $exe status --top 3 --json | ConvertFrom-Json
if ($status.samples[0].totalBytes -le 0 -or $status.samples[0].processes.Count -ne 3) { throw 'ramready status is wrong' }
$preview = & $exe --dry-run --json | ConvertFrom-Json
if (-not $preview.dryRun -or $preview.summary.results.ready.processes -le 0) { throw 'ramready --dry-run is wrong' }

# An unrelated command must pass through the hook without output.
$reply = '{"tool_input":{"command":"git status"}}' | & $exe hook
if ($LASTEXITCODE -or $reply) { throw 'ramready hook is wrong' }

# The blocking answer is JSON as well. This needs a settings file, so only do it on a build machine.
if ($env:CI) {
    $config = Join-Path $env:LOCALAPPDATA 'ramready/config.json'
    if (Test-Path $config) { throw "$config already exists" }
    New-Item -ItemType Directory -Force (Split-Path $config) | Out-Null
    try {
        '{"maxLoadPercent":1}' | Set-Content $config
        $reply = '{"tool_input":{"command":"dotnet test"}}' | & $exe hook | ConvertFrom-Json
    }
    finally { Remove-Item $config }
    if ($reply.hookSpecificOutput.permissionDecision -ne 'deny') { throw 'ramready hook does not block' }
}

New-Item -ItemType Directory $dist | Out-Null
$zip = Join-Path $dist "ramready-$Version-win-x64.zip"
Compress-Archive -DestinationPath $zip -Path $exe, "$root/LICENSE", "$root/THIRD-PARTY-NOTICES.md", "$root/README.md", "$root/README.zh-TW.md"
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
# LF, because sha256sum -c would take a CR as part of the file name.
[IO.File]::WriteAllText((Join-Path $dist 'SHA256SUMS.txt'), "$hash  $(Split-Path $zip -Leaf)`n")
"$hash  $(Split-Path $zip -Leaf)  exe $((Get-Item $exe).Length) bytes"
