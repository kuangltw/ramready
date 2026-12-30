namespace RamReady.Core;

public sealed record PrepareInfo(int MaxLoadPercent, bool Ready, bool Reclaimed, string Reason);

/// <summary>
/// 執行吃記憶體的工作前，檢查一次並在必要時回收一次。
/// 不變條件：每次呼叫最多回收一次，而且間隔內不再回收，不會因為使用率一直偏高而反覆觸發。
/// </summary>
public sealed class Preparer(IMetricsReader metrics, Func<TimeSpan, bool> reclaimedWithin, Action reclaim, Action<TimeSpan, CancellationToken> wait)
{
    private const int WaitSeconds = 60;
    private const int PollSeconds = 5;

    public (ExitCode Code, PrepareInfo Info, MemorySample Sample) Run(int maxLoad, TimeSpan interval, CancellationToken cancellation)
    {
        var sample = metrics.Read(0);
        // 認可空間用盡時，縮減工作集沒有幫助，只會多搬一次資料。
        if (sample.CommitBytes >= sample.CommitLimitBytes / 100 * 95) return Result(ExitCode.InsufficientCommit, false, "commitExhausted");
        if (sample.LoadPercent < maxLoad) return Result(ExitCode.Success, false, "belowThreshold");
        if (reclaimedWithin(interval)) return Result(ExitCode.InsufficientAvailable, false, "recentlyReclaimed");

        var reclaimed = true;
        try
        {
            reclaim();
        }
        catch (RamReadyException e) when (e.Code == ExitCode.Busy)
        {
            // 別的代理正在回收，等它的效果即可，不需要再做一次。
            reclaimed = false;
        }

        // 移出的頁面要先寫出或壓縮才算可用，實測約 30～60 秒達到最佳，因此要等一下再判斷。
        for (var elapsed = 0; ; elapsed += PollSeconds)
        {
            sample = metrics.Read(elapsed);
            if (sample.LoadPercent < maxLoad) return Result(ExitCode.Success, reclaimed, "reclaimed");
            if (elapsed >= WaitSeconds) return Result(ExitCode.InsufficientAvailable, reclaimed, "stillAboveThreshold");
            wait(TimeSpan.FromSeconds(PollSeconds), cancellation);
            if (cancellation.IsCancellationRequested) return Result(ExitCode.Timeout, reclaimed, "cancelled");
        }

        (ExitCode, PrepareInfo, MemorySample) Result(ExitCode code, bool did, string reason) =>
            (code, new(maxLoad, code == ExitCode.Success, did, reason), sample);
    }
}
