using System.Text;
using System.Text.Json;
using RamReady.Core;
using static RamReady.Core.Lang;
using Microsoft.Win32;

namespace RamReady.Cli;

public static class App
{
    private static readonly HashSet<string> SystemWideMechanisms = ["system-ws", "file-cache", "standby-low", "standby-all", "modified-flush"];

    public static int Run(string[] args, TextWriter output, TextWriter errors, CancellationToken cancellation)
    {
        if (args is ["--help"] or ["-h"] or ["help"])
        {
            output.WriteLine(Help);
            return 0;
        }
        if (args is ["--version"])
        {
            output.WriteLine(typeof(App).Assembly.GetName().Version?.ToString(3));
            return 0;
        }
        var json = args.Contains("--json");
        var name = args.Length > 0 && !args[0].StartsWith("--") ? args[0] : Options.Now;
        var frame = new Envelope
        {
            Command = name,
            Status = "completed",
            ExitCode = 0,
            StartedAt = DateTimeOffset.Now,
            Os = new(OsBuild()),
            Elevated = Environment.IsPrivilegedProcess,
        };

        Envelope result;
        try
        {
            var options = new Options(args);
            result = options.Command switch
            {
                Options.Now => ReclaimNow(options, frame, cancellation),
                "prepare" => Prepare(options, frame, cancellation),
                "status" => Status(options, frame),
                "check" => Check(options, frame),
                "record" => Record(options, frame, cancellation),
                _ => Reclaim(options, frame, cancellation),
            };
        }
        catch (RamReadyException e)
        {
            result = Fail(frame, e.Code, e.Message);
        }
        catch (Exception e)
        {
            // 代理只看結束代碼與 JSON；任何未預期的錯誤都要轉成文件列出的格式，不能直接崩潰。
            result = Fail(frame, ExitCode.InternalError, e.Message);
        }

        if (json) output.WriteLine(JsonSerializer.Serialize(result, RamReadyJson.Readable.Envelope));
        else TextReport.Write(result, output, errors);
        return result.ExitCode;
    }

    private static Envelope Fail(Envelope frame, ExitCode code, string message) =>
        frame with { Status = "error", ExitCode = (int)code, Error = new(code.ToString(), message) };

    private static Envelope Status(Options options, Envelope frame)
    {
        var top = options.Integer("--top", 15, 1, 1000);
        using var metrics = new MetricsReader();
        Thread.Sleep(1000);
        var sample = metrics.Read(0) with
        {
            Processes = ProcessList.Snapshot().Processes.OrderByDescending(p => p.WorkingSetBytes).Take(top).ToList(),
        };
        return frame with { Samples = [sample], Warnings = MissingFields(sample) };
    }

    private static Envelope Check(Options options, Envelope frame)
    {
        var minAvailable = options.Size("--min-available");
        var minHeadroom = options.Size("--min-commit-headroom");
        if (minAvailable is null && minHeadroom is null) throw Options.Invalid(T("check needs --min-available or --min-commit-headroom", "check 至少要指定 --min-available 或 --min-commit-headroom"));
        using var metrics = new MetricsReader();
        var sample = metrics.Read(0);
        var (code, info) = Evaluate(sample, minAvailable, minHeadroom);
        return frame with { Status = code == ExitCode.Success ? "completed" : "insufficient", ExitCode = (int)code, Check = info, Samples = [sample] };
    }

    /// <summary>
    /// 認可空間不足優先回報：這種情況回收沒有幫助，代理不應因為看到「可用不足」就去回收。
    /// </summary>
    public static (ExitCode Code, CheckInfo Info) Evaluate(MemorySample sample, ulong? minAvailable, ulong? minHeadroom)
    {
        var headroom = sample.CommitLimitBytes > sample.CommitBytes ? sample.CommitLimitBytes - sample.CommitBytes : 0;
        bool? availableOk = minAvailable is { } a ? sample.AvailableBytes >= a : null;
        bool? commitOk = minHeadroom is { } h ? headroom >= h : null;
        var code = commitOk == false ? ExitCode.InsufficientCommit
            : availableOk == false ? ExitCode.InsufficientAvailable
            : ExitCode.Success;
        return (code, new(minAvailable, availableOk, minHeadroom, headroom, commitOk));
    }

    private static Envelope Record(Options options, Envelope frame, CancellationToken cancellation)
    {
        var duration = options.Integer("--duration", 300, 1, 86400);
        var interval = options.Integer("--interval", 1, 1, 3600);
        var target = options.Required("--out");
        if (string.IsNullOrWhiteSpace(target)) throw Options.Invalid(T("--out needs a file name", "--out 需要檔案名稱"));
        var path = Path.GetFullPath(target);
        var process = options.Text("--process");
        if (process?.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) == true) process = process[..^4];

        using var metrics = new MetricsReader();
        // CreateNew：不覆蓋既有紀錄，避免蓋掉先前的測試證據。
        using var file = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(false));
        file.WriteLine(JsonSerializer.Serialize(frame with { Status = "recording" }, RamReadyJson.Readable.Envelope));

        var clock = System.Diagnostics.Stopwatch.StartNew();
        MemorySample? last = null;
        for (var next = (double)interval; next <= duration; next += interval)
        {
            var remaining = next - clock.Elapsed.TotalSeconds;
            if (remaining > 0 && cancellation.WaitHandle.WaitOne(TimeSpan.FromSeconds(remaining))) break;
            last = metrics.Read(Math.Round(clock.Elapsed.TotalSeconds, 2));
            if (process is not null)
            {
                last = last with
                {
                    Processes = ProcessList.Snapshot().Processes
                        .Where(p => p.Name.Equals(process, StringComparison.OrdinalIgnoreCase) || p.Pid.ToString() == process).ToList(),
                };
            }
            file.WriteLine(JsonSerializer.Serialize(last, RamReadyJson.Readable.MemorySample));
            file.Flush();
        }

        return frame with
        {
            OutputFile = path,
            Samples = last is null ? [] : [last],
            Warnings = cancellation.IsCancellationRequested ? [T("Stopped early; the file keeps the samples taken so far", "已提前停止，檔案保留到停止前的紀錄")] : [],
        };
    }

    private static string Help => T("""
        ramready                    Trim every process now
        ramready prepare            Before a heavy job: trim once if memory is too full, then report whether to start
        ramready hook               Called by Claude Code or Codex: stops heavy commands while memory is too full
        ramready status             Show memory use
        ramready check              Check whether enough memory is available
        ramready record             Write samples to a file
        ramready reclaim            Advanced trimming; previews by default
        ramready --version          Show the version
        Options and exit codes: https://github.com/kuangltw/ramready
        """, """
        ramready                    立即全面回收
        ramready prepare            執行測試前使用：太滿才回收一次，並回報能不能執行
        ramready hook               由 Claude Code 或 Codex 呼叫：記憶體太滿時擋下吃記憶體的指令
        ramready status             查看記憶體現況
        ramready check              檢查可用記憶體是否足夠
        ramready record             定時記錄到檔案
        ramready reclaim            進階回收，預設只預覽
        ramready --version          顯示版本
        選項與結束代碼：https://github.com/kuangltw/ramready
        """);

    private static IReadOnlyList<string> Excluded(Options options)
    {
        // 先讀設定檔：有誤時一定要報錯，而且設定檔的保護不能因為命令列多排除一個程式就失效。
        return MergeExclude(Settings.Load(Settings.DefaultPath).Exclude, options.Text("--exclude"));
    }

    public static IReadOnlyList<string> MergeExclude(IReadOnlyList<string> configured, string? option)
    {
        if (option is null) return configured;
        var names = option.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return names.Length > 0 ? [.. configured.Union(names, StringComparer.OrdinalIgnoreCase)] : throw Options.Invalid(T("--exclude names no process", "--exclude 沒有指定任何程序"));
    }

    private static CooldownStore Cooldown() => new(CooldownStore.DefaultPath, TimeSpan.FromSeconds(120), TimeProvider.System);

    private static ReclaimOutcome ReclaimAll(IReadOnlyList<string> exclude, bool execute, int observeSeconds, IMetricsReader metrics, CancellationToken cancellation) =>
        new Reclaimer(new ProcessAccess(), metrics, Cooldown(), Wait)
            .Run(new(null, false, execute, TimeSpan.FromSeconds(observeSeconds)) { Exclude = exclude }, cancellation);

    private static void Wait(TimeSpan duration, CancellationToken cancellation) => cancellation.WaitHandle.WaitOne(duration);

    private static Envelope ReclaimNow(Options options, Envelope frame, CancellationToken cancellation)
    {
        var exclude = Excluded(options);
        var execute = !options.Has("--dry-run");
        using var metrics = new MetricsReader();
        // 剛移出的頁面約 10 秒後才大致反映在可用記憶體，太早回報會低估效果。
        return Report(frame, "process-ws", execute, options.Has("--details"), ReclaimAll(exclude, execute, 10, metrics, cancellation));
    }

    private static Envelope Prepare(Options options, Envelope frame, CancellationToken cancellation)
    {
        var settings = Settings.Load(Settings.DefaultPath);
        var maxLoad = options.Integer("--max-load", settings.MaxLoadPercent, 1, 99);
        var exclude = Excluded(options);
        using var metrics = new MetricsReader();
        ReclaimOutcome? outcome = null;
        var preparer = new Preparer(metrics, Cooldown().ReclaimedAllWithin, () => outcome = ReclaimAll(exclude, true, 0, metrics, cancellation), Wait);
        var (code, info, sample) = preparer.Run(maxLoad, TimeSpan.FromMinutes(settings.ReclaimIntervalMinutes), cancellation);
        if (!info.Ready)
        {
            // 剛回收完工作集都很小，看不出誰占用多，改以私有記憶體排序。
            sample = sample with { Processes = ProcessList.Snapshot().Processes.OrderByDescending(p => p.PrivateBytes).Take(10).ToList() };
        }
        return frame with
        {
            Status = info.Ready ? "ready" : "notReady",
            ExitCode = (int)code,
            Prepare = info,
            Summary = outcome is null ? null : Summarize(outcome.Targets),
            Samples = [sample],
            Warnings = outcome?.Warnings ?? [],
        };
    }

    private static Envelope Reclaim(Options options, Envelope frame, CancellationToken cancellation)
    {
        var mechanism = options.Text("--mechanism") ?? "process-ws";
        if (SystemWideMechanisms.Contains(mechanism)) throw new RamReadyException(ExitCode.Unsupported, T($"This system-wide mechanism is not provided: {mechanism}", $"原型沒有提供全系統機制：{mechanism}"));
        if (mechanism != "process-ws") throw Options.Invalid(T($"Unknown mechanism: {mechanism}", $"沒有這個機制：{mechanism}"));
        var process = options.Text("--process");
        var all = options.Has("--all");
        if (all == (process is not null)) throw Options.Invalid(T("reclaim needs exactly one of --all or --process", "reclaim 必須指定 --all 或 --process 其中一個"));
        if (all && options.Has("--all-matching")) throw Options.Invalid(T("--all-matching only works with --process", "--all-matching 只能搭配 --process"));
        if (!all && options.Has("--exclude")) throw Options.Invalid(T("--exclude only works with --all", "--exclude 只能搭配 --all"));
        var exclude = all ? Excluded(options) : [];
        if (options.Has("--execute") && options.Has("--dry-run")) throw Options.Invalid(T("--execute and --dry-run cannot be combined", "--execute 與 --dry-run 不能同時使用"));
        var execute = options.Has("--execute");
        var observe = options.Integer("--observe", 60, 0, 300);
        var timeout = options.Integer("--timeout", observe + 30, 1, 3600);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeout));
        using var metrics = new MetricsReader();
        var reclaimer = new Reclaimer(new ProcessAccess(), metrics, Cooldown(), Wait);
        var request = new ReclaimRequest(process, options.Has("--all-matching"), execute, TimeSpan.FromSeconds(observe)) { Exclude = exclude };
        var outcome = reclaimer.Run(request, deadline.Token);
        return Report(frame, mechanism, execute, !all || options.Has("--details"), outcome);
    }

    private static Envelope Report(Envelope frame, string mechanism, bool execute, bool details, ReclaimOutcome outcome) =>
        frame with
        {
            Status = outcome.Code == ExitCode.Success ? "completed" : "incomplete",
            ExitCode = (int)outcome.Code,
            Mechanism = mechanism,
            DryRun = !execute,
            Summary = Summarize(outcome.Targets),
            // 全面回收有數百個程序，明細預設不輸出，避免佔用代理的上下文。
            Targets = details ? outcome.Targets : null,
            DurationMs = outcome.DurationMs,
            Samples = outcome.Samples,
            Deltas = outcome.Deltas,
            Warnings = outcome.Warnings,
        };

    private static ReclaimSummary Summarize(IReadOnlyList<TargetResult> targets) => new(targets
        .GroupBy(t => t.Result)
        .ToDictionary(g => g.Key, g => new ResultTotal(g.Count(), g.Aggregate(0UL, (sum, t) => sum + (t.WorkingSetBeforeBytes ?? 0)))));

    private static List<string> MissingFields(MemorySample sample) =>
        sample.StandbyBytes is null || sample.ModifiedBytes is null || sample.FreeZeroBytes is null
            ? [T("Some performance counters could not be read; those fields are null", "部分效能計數器讀不到，欄位以 null 表示")]
            : [];

    private static string OsBuild()
    {
        var revision = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "UBR", null);
        return revision is int number ? $"{Environment.OSVersion.Version.Build}.{number}" : $"{Environment.OSVersion.Version.Build}";
    }
}
