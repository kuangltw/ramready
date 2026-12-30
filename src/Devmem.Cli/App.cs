using System.Text;
using System.Text.Json;
using Devmem.Core;
using Microsoft.Win32;

namespace Devmem.Cli;

public static class App
{
    private static readonly HashSet<string> SystemWideMechanisms = ["system-ws", "file-cache", "standby-low", "standby-all", "modified-flush"];

    public static int Run(string[] args, TextWriter output, TextWriter errors, CancellationToken cancellation)
    {
        var json = args.Contains("--json");
        var name = args.Length > 0 ? args[0] : "";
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
                "status" => Status(options, frame),
                "check" => Check(options, frame),
                "record" => Record(options, frame, cancellation),
                _ => Reclaim(options, frame, cancellation),
            };
        }
        catch (DevmemException e)
        {
            result = Fail(frame, e.Code, e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            result = Fail(frame, ExitCode.InternalError, e.Message);
        }

        if (json) output.WriteLine(JsonSerializer.Serialize(result, DevmemJson.Readable.Envelope));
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
        if (minAvailable is null && minHeadroom is null) throw Options.Invalid("check 至少要指定 --min-available 或 --min-commit-headroom");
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
        var path = Path.GetFullPath(options.Required("--out"));
        var process = options.Text("--process");
        if (process?.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) == true) process = process[..^4];

        using var metrics = new MetricsReader();
        // CreateNew：不覆蓋既有紀錄，避免蓋掉先前的測試證據。
        using var file = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(false));
        file.WriteLine(JsonSerializer.Serialize(frame with { Status = "recording" }, DevmemJson.Readable.Envelope));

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
            file.WriteLine(JsonSerializer.Serialize(last, DevmemJson.Readable.MemorySample));
            file.Flush();
        }

        return frame with
        {
            OutputFile = path,
            Samples = last is null ? [] : [last],
            Warnings = cancellation.IsCancellationRequested ? ["已提前停止，檔案保留到停止前的紀錄"] : [],
        };
    }

    private static Envelope Reclaim(Options options, Envelope frame, CancellationToken cancellation)
    {
        var mechanism = options.Text("--mechanism") ?? "process-ws";
        if (SystemWideMechanisms.Contains(mechanism)) throw new DevmemException(ExitCode.Unsupported, $"原型沒有提供全系統機制：{mechanism}");
        if (mechanism != "process-ws") throw Options.Invalid($"沒有這個機制：{mechanism}");
        var process = options.Text("--process");
        var all = options.Has("--all");
        if (all == (process is not null)) throw Options.Invalid("reclaim 必須指定 --all 或 --process 其中一個");
        if (all && options.Has("--all-matching")) throw Options.Invalid("--all-matching 只能搭配 --process");
        if (!all && options.Has("--exclude")) throw Options.Invalid("--exclude 只能搭配 --all");
        var exclude = (options.Text("--exclude") ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (options.Has("--exclude") && exclude.Length == 0) throw Options.Invalid("--exclude 沒有指定任何程序");
        if (options.Has("--execute") && options.Has("--dry-run")) throw Options.Invalid("--execute 與 --dry-run 不能同時使用");
        var execute = options.Has("--execute");
        var observe = options.Integer("--observe", 60, 0, 300);
        var timeout = options.Integer("--timeout", observe + 30, 1, 3600);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeout));
        using var metrics = new MetricsReader();
        var cooldown = new CooldownStore(CooldownStore.DefaultPath, TimeSpan.FromSeconds(120), TimeProvider.System);
        var reclaimer = new Reclaimer(new ProcessAccess(), metrics, cooldown, (duration, token) => token.WaitHandle.WaitOne(duration));
        var request = new ReclaimRequest(process, options.Has("--all-matching"), execute, TimeSpan.FromSeconds(observe)) { Exclude = exclude };
        var outcome = reclaimer.Run(request, deadline.Token);
        return frame with
        {
            Status = outcome.Code == ExitCode.Success ? "completed" : "incomplete",
            ExitCode = (int)outcome.Code,
            Mechanism = mechanism,
            DryRun = !execute,
            Summary = Summarize(outcome.Targets),
            // 全面回收有數百個程序，明細預設不輸出，避免佔用代理的上下文。
            Targets = !all || options.Has("--details") ? outcome.Targets : null,
            DurationMs = outcome.DurationMs,
            Samples = outcome.Samples,
            Deltas = outcome.Deltas,
            Warnings = outcome.Warnings,
        };
    }

    private static ReclaimSummary Summarize(IReadOnlyList<TargetResult> targets) => new(targets
        .GroupBy(t => t.Result)
        .ToDictionary(g => g.Key, g => new ResultTotal(g.Count(), g.Aggregate(0UL, (sum, t) => sum + (t.WorkingSetBeforeBytes ?? 0)))));

    private static List<string> MissingFields(MemorySample sample) =>
        sample.StandbyBytes is null || sample.ModifiedBytes is null || sample.FreeZeroBytes is null
            ? ["部分效能計數器讀不到，欄位以 null 表示"]
            : [];

    private static string OsBuild()
    {
        var revision = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "UBR", null);
        return revision is int number ? $"{Environment.OSVersion.Version.Build}.{number}" : $"{Environment.OSVersion.Version.Build}";
    }
}
