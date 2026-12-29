using System.Diagnostics;

namespace Devmem.Core;

public sealed record ReclaimRequest(string Process, bool AllMatching, bool Execute, TimeSpan Observe);

public sealed record ReclaimOutcome(
    ExitCode Code,
    IReadOnlyList<TargetResult> Targets,
    double? DurationMs,
    IReadOnlyList<MemorySample> Samples,
    IReadOnlyList<ReclaimDelta> Deltas,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 縮減指定程序的工作集。這是原型唯一會影響其他程序的功能。
/// 不變條件：沒有 Execute 就不會呼叫 EmptyWorkingSet；受保護程序永遠不會被開啟。
/// </summary>
public sealed class Reclaimer(IProcessAccess processes, IMetricsReader metrics, CooldownStore cooldown, Action<TimeSpan, CancellationToken> wait, string mutexName = @"Local\devmem-reclaim")
{
    private static readonly double[] Offsets = [10, 30, 60, 300];

    public ReclaimOutcome Run(ReclaimRequest request, CancellationToken cancellation)
    {
        var matches = Resolve(request);
        return request.Execute ? Execute(request, matches, cancellation) : Preview(matches);
    }

    private IReadOnlyList<ProcessSample> Resolve(ReclaimRequest request)
    {
        var all = processes.Snapshot();
        IReadOnlyList<ProcessSample> matches;
        if (int.TryParse(request.Process, out var pid))
        {
            matches = all.Where(p => p.Pid == pid).ToList();
        }
        else
        {
            var name = request.Process.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? request.Process[..^4] : request.Process;
            matches = all.Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (matches.Count == 0) throw new DevmemException(ExitCode.TargetNotResolved, $"找不到程序：{request.Process}");
        if (matches.Count > 1 && !request.AllMatching)
        {
            throw new DevmemException(ExitCode.TargetNotResolved,
                $"「{request.Process}」對應 {matches.Count} 個程序（PID {string.Join("、", matches.Select(m => m.Pid))}）；請改用 PID，或加上 --all-matching");
        }
        if (matches.All(m => ProtectedProcesses.Contains(m.Pid, m.Name)))
        {
            throw new DevmemException(ExitCode.TargetProtected, $"受保護的程序不能回收：{request.Process}");
        }
        return matches;
    }

    private ReclaimOutcome Preview(IReadOnlyList<ProcessSample> matches)
    {
        var foreground = processes.ForegroundPid();
        var results = matches.Select(m => Visit(m, foreground, (_, result) => result with { Result = "ready" })).ToList();
        return new(Summarize(results, "ready"), results, null, [metrics.Read(0)], [], Warnings(results));
    }

    private ReclaimOutcome Execute(ReclaimRequest request, IReadOnlyList<ProcessSample> matches, CancellationToken cancellation)
    {
        using var mutex = new Mutex(false, mutexName);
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
            if (!owned) throw new DevmemException(ExitCode.Busy, "另一個 devmem 正在回收");
            return ExecuteLocked(request, matches, cancellation);
        }
        finally
        {
            if (owned) mutex.ReleaseMutex();
        }
    }

    private ReclaimOutcome ExecuteLocked(ReclaimRequest request, IReadOnlyList<ProcessSample> matches, CancellationToken cancellation)
    {
        // 先等一秒，讓執行前的速率欄位有基準。
        if (!TryWait(TimeSpan.FromSeconds(1), cancellation)) throw new DevmemException(ExitCode.Timeout, "尚未執行回收就已逾時或取消");
        var before = metrics.Read(-1);
        var foreground = processes.ForegroundPid();

        var timer = Stopwatch.StartNew();
        var results = new List<TargetResult>();
        foreach (var match in matches)
        {
            results.Add(cancellation.IsCancellationRequested
                ? new TargetResult { Pid = match.Pid, Name = match.Name, Result = "skipped" }
                : Visit(match, foreground, Reclaim));
        }
        var duration = timer.Elapsed.TotalMilliseconds;

        var samples = new List<MemorySample> { before, metrics.Read(0) };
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

        var warnings = Warnings(results);
        if (interrupted) warnings.Add("逾時或取消：已完成的回收無法撤回，後續觀察不完整");
        var code = interrupted ? ExitCode.Timeout : Summarize(results, "ok");
        // 沒有任何回收時，差值只是系統自然波動，不列出以免被誤讀成效果。
        IReadOnlyList<ReclaimDelta> deltas = reclaimed ? samples.Skip(1).Select(s => Delta(before, s)).ToList() : [];
        return new(code, results, Math.Round(duration, 2), samples, deltas, warnings);
    }

    private TargetResult Reclaim(IProcessTarget target, TargetResult result)
    {
        if (cooldown.Remaining(result.Pid, target.StartedAt) is not null) return result with { Result = "cooldown" };

        // 先記錄再執行：若寫不進紀錄就不回收，否則冷卻保護會失效。
        cooldown.Mark(result.Pid, target.StartedAt);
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

    private TargetResult Visit(ProcessSample match, int foreground, Func<IProcessTarget, TargetResult, TargetResult> action)
    {
        var result = new TargetResult { Pid = match.Pid, Name = match.Name, Result = "protected", Foreground = match.Pid == foreground };
        if (ProtectedProcesses.Contains(match.Pid, match.Name)) return result;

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
            // 列舉後 PID 可能已換人。程序開啟期間 PID 不會被重用，因此在這裡核對即可避免處理錯對象。
            if (!string.Equals(target.ImageName, match.Name, StringComparison.OrdinalIgnoreCase)) return result with { Result = "exited" };
            var memory = target.ReadMemory();
            return action(target, result with
            {
                StartedAt = target.StartedAt.ToLocalTime(),
                WorkingSetBeforeBytes = memory?.WorkingSet,
                PrivateBeforeBytes = memory?.Private,
            });
        }
    }

    private static ExitCode Summarize(IReadOnlyList<TargetResult> results, string success)
    {
        var attempted = results.Where(r => r.Result != "protected").ToList();
        if (attempted.All(r => r.Result == success)) return ExitCode.Success;
        if (attempted.Any(r => r.Result == success)) return ExitCode.PartialSuccess;
        if (attempted.Any(r => r.Result == "accessDenied")) return ExitCode.ElevationRequired;
        if (attempted.Any(r => r.Result == "cooldown")) return ExitCode.Busy;
        if (attempted.All(r => r.Result == "exited")) return ExitCode.TargetNotResolved;
        return ExitCode.InternalError;
    }

    private static List<string> Warnings(IReadOnlyList<TargetResult> results)
    {
        var warnings = new List<string>();
        if (results.Any(r => r.Foreground)) warnings.Add("目標包含前景程序，回收後可能短暫卡頓");
        if (results.Any(r => r.Result == "protected")) warnings.Add("已略過受保護的程序");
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
