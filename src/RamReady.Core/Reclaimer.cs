using System.Diagnostics;

using static RamReady.Core.Lang;

namespace RamReady.Core;

/// <summary>Process 為 null 表示全面回收；Exclude 只在全面回收時使用，可以是名稱或 PID。</summary>
public sealed record ReclaimRequest(string? Process, bool AllMatching, bool Execute, TimeSpan Observe)
{
    public IReadOnlyList<string> Exclude { get; init; } = [];
    public bool All => Process is null;
}

public sealed record ReclaimOutcome(
    ExitCode Code,
    IReadOnlyList<TargetResult> Targets,
    double? DurationMs,
    IReadOnlyList<MemorySample> Samples,
    IReadOnlyList<ReclaimDelta> Deltas,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 縮減指定程序或全部程序的工作集。這是原型唯一會影響其他程序的功能。
/// 不變條件：沒有 Execute 就不會呼叫 EmptyWorkingSet；受保護程序永遠不會被開啟。
/// </summary>
public sealed class Reclaimer(IProcessAccess processes, IMetricsReader metrics, CooldownStore cooldown, Action<TimeSpan, CancellationToken> wait, string mutexName = @"Local\ramready-reclaim")
{
    private static readonly double[] Offsets = [10, 30, 60, 300];

    public ReclaimOutcome Run(ReclaimRequest request, CancellationToken cancellation)
    {
        var snapshot = processes.Snapshot();
        var plan = new Plan(
            request.Process is { } process ? Resolve(process, request.AllMatching, snapshot.Processes) : snapshot.Processes,
            snapshot.TakenAt,
            processes.ForegroundPid(),
            request.Exclude);
        return request.Execute ? Execute(request, plan, cancellation) : Preview(request, plan);
    }

    private sealed record Plan(IReadOnlyList<ProcessSample> Matches, DateTimeOffset TakenAt, int Foreground, IReadOnlyList<string> Exclude);

    private static bool Matches(ProcessSample process, string selector)
    {
        if (int.TryParse(selector, out var pid)) return process.Pid == pid;
        var name = selector.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? selector[..^4] : selector;
        return process.Name.Equals(name, StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<ProcessSample> Resolve(string selector, bool allMatching, IReadOnlyList<ProcessSample> all)
    {
        var matches = all.Where(p => Matches(p, selector)).ToList();

        if (matches.Count == 0) throw new RamReadyException(ExitCode.TargetNotResolved, T($"No such process: {selector}", $"找不到程序：{selector}"));
        if (matches.Count > 1 && !allMatching)
        {
            throw new RamReadyException(ExitCode.TargetNotResolved,
                T($"\"{selector}\" matches {matches.Count} processes (PID {string.Join(", ", matches.Select(m => m.Pid))}); use a PID or add --all-matching", $"「{selector}」對應 {matches.Count} 個程序（PID {string.Join("、", matches.Select(m => m.Pid))}）；請改用 PID，或加上 --all-matching"));
        }
        if (matches.All(m => ProtectedProcesses.Contains(m.Pid, m.Name)))
        {
            throw new RamReadyException(ExitCode.TargetProtected, T($"This process is protected: {selector}", $"受保護的程序不能回收：{selector}"));
        }
        return matches;
    }

    private ReclaimOutcome Preview(ReclaimRequest request, Plan plan)
    {
        var results = plan.Matches.Select(m => Visit(m, plan, (_, result) => result with { Result = "ready" })).ToList();
        return new(Summarize(results, "ready", request.All), results, null, [metrics.Read(0)], [], Warnings(results, plan));
    }

    private ReclaimOutcome Execute(ReclaimRequest request, Plan plan, CancellationToken cancellation)
    {
        // 觀察只是讀取，不佔用鎖，否則別的代理要白等數十秒。
        return Observe(request, plan, TrimExclusively(request, plan, cancellation), cancellation);
    }

    // 離開時連 handle 一起關閉：以系統管理員建立的鎖只要還存在，一般權限就會誤以為正在回收。
    private Trimmed TrimExclusively(ReclaimRequest request, Plan plan, CancellationToken cancellation)
    {
        using var mutex = OpenMutex();
        var owned = false;
        try
        {
            try
            {
                owned = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                // 前一個執行異常結束；鎖已轉移給我們，沒有需要修復的共用狀態。
                owned = true;
            }
            if (!owned) throw new RamReadyException(ExitCode.Busy, T("Another ramready is already reclaiming", "另一個 ramready 正在回收"));
            return Trim(request, plan, cancellation);
        }
        finally
        {
            if (owned) mutex.ReleaseMutex();
        }
    }

    private Mutex OpenMutex()
    {
        try
        {
            return new Mutex(false, mutexName);
        }
        catch (UnauthorizedAccessException)
        {
            // 以系統管理員執行的 ramready 建立的鎖，一般權限無法開啟；鎖存在就表示它正在執行。
            throw new RamReadyException(ExitCode.Busy, T("Another ramready is already reclaiming", "另一個 ramready 正在回收"));
        }
    }

    private sealed record Trimmed(MemorySample Before, MemorySample After, IReadOnlyList<TargetResult> Results, double DurationMs);

    private Trimmed Trim(ReclaimRequest request, Plan plan, CancellationToken cancellation)
    {
        if (request.All && cooldown.RemainingAll() is { } left)
        {
            throw new RamReadyException(ExitCode.Busy, T($"Memory was reclaimed a moment ago; wait {Math.Ceiling(left.TotalSeconds)} s", $"距離上次全面回收太近，請等 {Math.Ceiling(left.TotalSeconds)} 秒"));
        }
        // 先等一秒，讓執行前的速率欄位有基準。
        if (!TryWait(TimeSpan.FromSeconds(1), cancellation)) throw new RamReadyException(ExitCode.Timeout, T("Timed out or cancelled before anything was reclaimed", "尚未執行回收就已逾時或取消"));
        var before = metrics.Read(-1);
        if (request.All) cooldown.MarkAll();

        var timer = Stopwatch.StartNew();
        var results = new List<TargetResult>();
        foreach (var match in plan.Matches)
        {
            results.Add(cancellation.IsCancellationRequested
                ? new TargetResult { Pid = match.Pid, Name = match.Name, Result = "skipped" }
                : Visit(match, plan, (target, result) => Reclaim(target, result, request.All)));
        }
        var duration = timer.Elapsed.TotalMilliseconds;
        return new(before, metrics.Read(0), results, duration);
    }

    private ReclaimOutcome Observe(ReclaimRequest request, Plan plan, Trimmed trimmed, CancellationToken cancellation)
    {
        var (before, results) = (trimmed.Before, trimmed.Results);
        var samples = new List<MemorySample> { before, trimmed.After };
        var interrupted = results.Any(r => r.Result == "skipped");
        var reclaimed = results.Any(r => r.Result == "ok");
        if (reclaimed)
        {
            var elapsed = 0d;
            foreach (var offset in Offsets.Where(o => o <= request.Observe.TotalSeconds))
            {
                if (!TryWait(TimeSpan.FromSeconds(offset - elapsed), cancellation))
                {
                    interrupted = true;
                    break;
                }
                elapsed = offset;
                samples.Add(metrics.Read(offset));
            }
        }

        var warnings = Warnings(results, plan);
        if (interrupted) warnings.Add(T("Timed out or cancelled: finished trims cannot be undone, and the observation is incomplete", "逾時或取消：已完成的回收無法撤回，後續觀察不完整"));
        var code = interrupted ? ExitCode.Timeout : Summarize(results, "ok", request.All);
        // 沒有任何回收時，差值只是系統自然波動，不列出以免被誤讀成效果。
        IReadOnlyList<ReclaimDelta> deltas = reclaimed ? samples.Skip(1).Select(s => Delta(before, s)).ToList() : [];
        return new(code, results, Math.Round(trimmed.DurationMs, 2), samples, deltas, warnings);
    }

    private TargetResult Reclaim(IProcessTarget target, TargetResult result, bool all)
    {
        var left = all ? cooldown.RemainingOwn(result.Pid, target.StartedAt) : cooldown.Remaining(result.Pid, target.StartedAt);
        if (left is not null) return result with { Result = "cooldown" };

        // 先記錄再執行：若寫不進紀錄就不回收，否則冷卻保護會失效。全面回收已在開始前記錄。
        if (!all) cooldown.Mark(result.Pid, target.StartedAt);
        var error = target.EmptyWorkingSet();
        var after = target.ReadMemory();
        return result with
        {
            Result = error == 0 ? "ok" : "failed",
            Win32Error = error == 0 ? null : error,
            WorkingSetAfterBytes = after?.WorkingSet,
            PrivateAfterBytes = after?.Private,
        };
    }

    private TargetResult Visit(ProcessSample match, Plan plan, Func<IProcessTarget, TargetResult, TargetResult> action)
    {
        var result = new TargetResult { Pid = match.Pid, Name = match.Name, Result = "protected", Foreground = match.Pid == plan.Foreground, WorkingSetBeforeBytes = (ulong)match.WorkingSetBytes };
        if (ProtectedProcesses.Contains(match.Pid, match.Name)) return result;
        if (plan.Exclude.Any(e => Matches(match, e))) return result with { Result = "excluded" };

        var (target, error) = processes.Open(match.Pid);
        if (target is null)
        {
            return result with
            {
                Result = error switch
                {
                    Native.ErrorAccessDenied => "accessDenied",
                    Native.ErrorInvalidParameter => "exited",
                    _ => "failed",
                },
                Win32Error = error,
            };
        }

        using (target)
        {
            // 列舉後 PID 可能已換人：列舉之後才啟動的就不是原本的程序。
            // 不用檔名核對，因為程式自動更新時會把執行中的檔案改名。
            if (target.StartedAt > plan.TakenAt) return result with { Result = "exited" };
            var memory = target.ReadMemory();
            return action(target, result with
            {
                StartedAt = target.StartedAt.ToLocalTime(),
                WorkingSetBeforeBytes = memory?.WorkingSet ?? result.WorkingSetBeforeBytes,
                PrivateBeforeBytes = memory?.Private,
            });
        }
    }

    private static ExitCode Summarize(IReadOnlyList<TargetResult> results, string success, bool all)
    {
        var attempted = results.Where(r => r.Result is not ("protected" or "excluded")).ToList();
        // 全面回收一定會遇到無權處理或剛結束的程序，不算失敗；處理不到的數量另外在警告中說明。
        if (all && attempted.Any(r => r.Result == success) && !attempted.Any(r => r.Result == "failed")) return ExitCode.Success;
        if (attempted.All(r => r.Result == success)) return ExitCode.Success;
        if (attempted.Any(r => r.Result == success)) return ExitCode.PartialSuccess;
        if (attempted.Any(r => r.Result == "accessDenied")) return ExitCode.ElevationRequired;
        if (attempted.Any(r => r.Result == "cooldown")) return ExitCode.Busy;
        if (attempted.All(r => r.Result == "exited")) return ExitCode.TargetNotResolved;
        return ExitCode.InternalError;
    }

    private static List<string> Warnings(IReadOnlyList<TargetResult> results, Plan plan)
    {
        var warnings = new List<string>();
        // 排除名稱打錯時，使用者以為受保護的程式其實會被回收，必須提醒。
        foreach (var unused in plan.Exclude.Where(e => !plan.Matches.Any(m => Matches(m, e)))) warnings.Add(T($"--exclude matches no running process: {unused}", $"--exclude 沒有對應到任何程序：{unused}"));
        if (results.Count(r => r.Result == "accessDenied") is > 0 and var denied) warnings.Add(T($"{denied} processes were skipped because access was denied", $"有 {denied} 個程序因權限不足無法處理"));
        if (results.Any(r => r.Foreground)) warnings.Add(T("The foreground program is included and may stutter briefly", "目標包含前景程序，回收後可能短暫卡頓"));
        if (results.Any(r => r.Result == "protected")) warnings.Add(T("Protected processes were skipped", "已略過受保護的程序"));
        return warnings;
    }

    private bool TryWait(TimeSpan duration, CancellationToken cancellation)
    {
        try
        {
            wait(duration, cancellation);
            return !cancellation.IsCancellationRequested;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static ReclaimDelta Delta(MemorySample before, MemorySample after) => new(
        after.OffsetSec,
        (long)after.AvailableBytes - (long)before.AvailableBytes,
        (long?)after.StandbyBytes - (long?)before.StandbyBytes,
        (long?)after.ModifiedBytes - (long?)before.ModifiedBytes,
        (long)after.CommitBytes - (long)before.CommitBytes,
        (long?)after.CompressionBytes - (long?)before.CompressionBytes);
}
