using RamReady.Core;

namespace RamReady.Tests;

public sealed class PreparerTests
{
    private readonly Queue<uint> _loads = new();
    private readonly List<TimeSpan> _waits = [];
    private ulong _commit = 50;
    private int _reclaims;
    private bool _recent;
    private Exception? _failure;

    private sealed class LoadMetrics(PreparerTests owner) : IMetricsReader
    {
        public MemorySample Read(double offsetSec) => new()
        {
            OffsetSec = offsetSec,
            LoadPercent = owner._loads.Count > 1 ? owner._loads.Dequeue() : owner._loads.Peek(),
            CommitBytes = owner._commit * 100,
            CommitLimitBytes = 10000,
        };
        public void Dispose() { }
    }

    private (ExitCode Code, PrepareInfo Info, MemorySample Sample) Run(params uint[] loads)
    {
        foreach (var load in loads) _loads.Enqueue(load);
        return new Preparer(new LoadMetrics(this), _ => _recent, () =>
        {
            _reclaims++;
            if (_failure is not null) throw _failure;
        }, (d, _) => _waits.Add(d)).Run(80, TimeSpan.FromMinutes(10), default);
    }

    [Fact]
    public void 低於門檻時不回收直接可以執行()
    {
        var (code, info, _) = Run(79);
        Assert.Equal((ExitCode.Success, false, 0), (code, info.Reclaimed, _reclaims));
    }

    [Fact]
    public void 剛好達到門檻時回收()
    {
        var (code, info, _) = Run(80, 60);
        Assert.Equal((ExitCode.Success, true, 1), (code, info.Reclaimed, _reclaims));
        Assert.Empty(_waits);
    }

    [Fact]
    public void 等到使用率下降就提早結束()
    {
        Assert.Equal(ExitCode.Success, Run(95, 85, 82, 70).Code);
        Assert.Equal(2, _waits.Count);
    }

    [Fact]
    public void 一直太滿時只回收一次並回報不要執行()
    {
        var (code, info, _) = Run(95);
        Assert.Equal((ExitCode.InsufficientAvailable, false, 1), (code, info.Ready, _reclaims));
        Assert.Equal(60, _waits.Sum(w => w.TotalSeconds));
    }

    [Fact]
    public void 間隔內不重複回收()
    {
        _recent = true;
        var (code, info, _) = Run(95);
        Assert.Equal((ExitCode.InsufficientAvailable, "recentlyReclaimed", 0), (code, info.Reason, _reclaims));
    }

    [Fact]
    public void 認可記憶體接近上限時不回收()
    {
        _commit = 95;
        Assert.Equal(ExitCode.InsufficientCommit, Run(95).Code);
        Assert.Equal(0, _reclaims);
    }

    [Fact]
    public void 別的代理正在回收時等待它的效果()
    {
        _failure = new RamReadyException(ExitCode.Busy, "");
        var (code, info, _) = Run(95, 90, 60);
        Assert.Equal((ExitCode.Success, false), (code, info.Reclaimed));
    }
}

public sealed class SettingsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ramready-test").FullName;

    private Settings Load(string? json)
    {
        var path = Path.Combine(_folder, "config.json");
        if (json is not null) File.WriteAllText(path, json);
        return Settings.Load(path);
    }

    public void Dispose() => Directory.Delete(_folder, true);

    [Fact]
    public void 沒有檔案或欄位時用預設值()
    {
        Assert.Equal((80, 10), (Load(null).MaxLoadPercent, Load(null).ReclaimIntervalMinutes));
        var partial = Load("""{"maxLoadPercent": 70}""");
        Assert.Equal((70, 10, 0), (partial.MaxLoadPercent, partial.ReclaimIntervalMinutes, partial.Exclude.Count));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("""{"maxLoad": 70}""")]
    [InlineData("""{"maxLoadPercent": 0}""")]
    [InlineData("""{"maxLoadPercent": "80"}""")]
    [InlineData("""{"reclaimIntervalMinutes": 1}""")]
    [InlineData("""{"exclude": null}""")]
    [InlineData("""{"exclude": [""]}""")]
    public void 內容有誤時報錯(string json) =>
        Assert.Equal(ExitCode.InvalidArguments, Assert.Throws<RamReadyException>(() => Load(json)).Code);

    [Fact]
    public void 全面回收的時間不會被單一程序的紀錄清掉()
    {
        var clock = new FakeClock();
        var store = new CooldownStore(Path.Combine(_folder, "cooldown.json"), TimeSpan.FromSeconds(120), clock);
        store.MarkAll();
        clock.Now += TimeSpan.FromMinutes(5);
        store.Mark(10, DateTimeOffset.UnixEpoch);
        Assert.True(store.ReclaimedAllWithin(TimeSpan.FromMinutes(10)));
        Assert.Null(store.RemainingAll());
        clock.Now += TimeSpan.FromMinutes(5);
        Assert.False(store.ReclaimedAllWithin(TimeSpan.FromMinutes(10)));
    }
}
