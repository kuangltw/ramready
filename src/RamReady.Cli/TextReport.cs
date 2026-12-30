using RamReady.Core;

namespace RamReady.Cli;

/// <summary>給人看的文字輸出；自動化請用 --json，文字格式不保證穩定。</summary>
internal static class TextReport
{
    public static void Write(Envelope result, TextWriter output, TextWriter errors)
    {
        if (result.Error is { } error)
        {
            errors.WriteLine($"錯誤（{result.ExitCode} {error.Code}）：{error.Message}");
            return;
        }
        if (result.Prepare is { } prepare)
        {
            output.WriteLine(prepare.Reason switch
            {
                "belowThreshold" => $"可以執行：使用率低於 {prepare.MaxLoadPercent}%，沒有回收",
                "reclaimed" => $"可以執行：回收後使用率低於 {prepare.MaxLoadPercent}%",
                "recentlyReclaimed" => $"不要執行：使用率達 {prepare.MaxLoadPercent}%，而且不久前才回收過，不再重複回收",
                "stillAboveThreshold" => $"不要執行：回收後使用率仍達 {prepare.MaxLoadPercent}%",
                "commitExhausted" => "不要執行：認可記憶體接近上限，回收沒有幫助，請關閉程式",
                _ => "不要執行：已取消",
            });
        }
        if (result.DryRun == true) output.WriteLine("預覽模式：沒有執行回收");
        if (result.Command == Options.Now && result.Samples is { Count: > 1 } both)
        {
            var (before, after) = (both[0], both[^1]);
            var gained = (double)after.AvailableBytes - before.AvailableBytes;
            output.WriteLine($"記憶體使用率 {before.LoadPercent}% → {after.LoadPercent}%");
            output.WriteLine($"可用記憶體 {Size(before.AvailableBytes)} → {Size(after.AvailableBytes)}（{(gained >= 0 ? "增加" : "減少")} {ByteSize.Format(Math.Abs(gained))}）");
            output.WriteLine($"已處理 {result.Summary?.Results.GetValueOrDefault("ok")?.Processes ?? 0} 個程序");
            foreach (var warning in result.Warnings) errors.WriteLine($"注意：{warning}");
            return;
        }
        if (result.Samples is { Count: > 0 } samples) WriteSample(samples[^1], output);
        if (result.Check is { } check)
        {
            if (check.AvailableOk is { } a) output.WriteLine($"可用記憶體：{(a ? "足夠" : "不足")}");
            if (check.CommitOk is { } c) output.WriteLine($"認可空間：{(c ? "足夠" : "不足；回收無法解決，請關閉程式")}");
        }
        foreach (var (name, total) in result.Summary?.Results ?? new Dictionary<string, ResultTotal>())
        {
            output.WriteLine($"{name}：{total.Processes} 個程序，工作集合計 {ByteSize.Format(total.WorkingSetBytes)}（含重複計算的共用頁面）");
        }
        foreach (var target in result.Targets ?? [])
        {
            output.WriteLine($"{target.Name}（{target.Pid}）：{target.Result}，工作集 {Size(target.WorkingSetBeforeBytes)} → {Size(target.WorkingSetAfterBytes)}，私有 {Size(target.PrivateBeforeBytes)} → {Size(target.PrivateAfterBytes)}");
        }
        foreach (var delta in result.Deltas ?? [])
        {
            output.WriteLine($"{delta.OffsetSec,4} 秒後：可用 {Signed(delta.AvailableBytes)}，待命 {Signed(delta.StandbyBytes)}，已修改 {Signed(delta.ModifiedBytes)}，認可 {Signed(delta.CommitBytes)}");
        }
        if (result.OutputFile is { } file) output.WriteLine($"紀錄檔：{file}");
        foreach (var warning in result.Warnings) errors.WriteLine($"注意：{warning}");
    }

    private static void WriteSample(MemorySample s, TextWriter output)
    {
        output.WriteLine($"記憶體使用率 {s.LoadPercent}%，可用 {Size(s.AvailableBytes)}／{Size(s.TotalBytes)}");
        output.WriteLine($"認可 {Size(s.CommitBytes)}／{Size(s.CommitLimitBytes)}，待命 {Size(s.StandbyBytes)}，已修改 {Size(s.ModifiedBytes)}，壓縮 {Size(s.CompressionBytes)}");
        foreach (var p in s.Processes ?? []) output.WriteLine($"  {p.Pid,7}  工作集 {ByteSize.Format(p.WorkingSetBytes),10}  私有 {ByteSize.Format(p.PrivateBytes),10}  {p.Name}");
    }

    private static string Size(ulong? bytes) => bytes is { } b ? ByteSize.Format(b) : "—";

    private static string Signed(long? bytes) => bytes is { } b ? (b >= 0 ? "+" : "") + ByteSize.Format(b) : "—";
}
