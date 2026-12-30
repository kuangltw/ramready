# 定時記錄所有程序的記憶體用量，用來找出持續增加或閒置未關的程式。只讀取，不回收也不關閉程序。
# 刻意不記錄命令列：命令列可能含有金鑰。
# 提前停止：在輸出資料夾建立名為 stop 的空檔案，最多 5 秒內結束。
param(
    [Parameter(Mandatory)][string]$OutDir,
    [Parameter(Mandatory)][string]$RamReady,
    [ValidateRange(10, 3600)][int]$IntervalSeconds = 600,
    [ValidateRange(1, 168)][double]$Hours = 24
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$file = Join-Path $OutDir 'processes.jsonl'
$log = Join-Path $OutDir 'recorder.log'
$stop = Join-Path $OutDir 'stop'
$utf8 = New-Object Text.UTF8Encoding($false)
$end = (Get-Date).AddHours($Hours)
[IO.File]::AppendAllText($log, "start $(Get-Date -Format o) pid $PID end $($end.ToString('o'))`n", $utf8)
$reason = 'finished'
while ((Get-Date) -lt $end) {
    $next = (Get-Date).AddSeconds($IntervalSeconds)
    try {
        $system = (& $RamReady check --min-available 1MB --json | ConvertFrom-Json).samples[0]
        $list = Get-CimInstance Win32_Process -Property Name, ProcessId, ParentProcessId, CreationDate, WorkingSetSize, PrivatePageCount, KernelModeTime, UserModeTime
        $processes = @($list | ForEach-Object {
            [ordered]@{
                name = $_.Name; pid = $_.ProcessId; ppid = $_.ParentProcessId
                started = if ($_.CreationDate) { $_.CreationDate.ToString('o') } else { $null }
                ws = $_.WorkingSetSize; private = $_.PrivatePageCount
                cpuMs = [math]::Round(($_.KernelModeTime + $_.UserModeTime) / 10000)
            }
        })
        $line = [ordered]@{ timestamp = (Get-Date).ToString('o'); system = $system; processes = $processes } | ConvertTo-Json -Depth 5 -Compress
        [IO.File]::AppendAllText($file, $line + "`n", $utf8)
    }
    catch {
        # 單次失敗不中斷整個記錄，但要留下痕跡，分析時才知道有缺口。
        [IO.File]::AppendAllText($log, "error $(Get-Date -Format o) $($_.Exception.Message)`n", $utf8)
    }
    while ((Get-Date) -lt $next -and (Get-Date) -lt $end -and -not (Test-Path -LiteralPath $stop)) { Start-Sleep -Seconds 5 }
    if (Test-Path -LiteralPath $stop) { $reason = 'stopped'; break }
}
[IO.File]::AppendAllText($log, "$reason $(Get-Date -Format o)`n", $utf8)
