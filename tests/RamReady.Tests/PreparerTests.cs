using RamReady.Core;

namespace RamReady.Tests;

public sealed class PreparerTests
{
    private readonly Queue<uint> _loads = new();
    private readonly List<TimeSpan> _waits = [];
    private ulong _commit = 50;
    private int _reclaims;
    private double _lastReclaimMinutes = double.MaxValue;
    private readonly Queue<Action> _reclaimSteps = new();
    private readonly CancellationTokenSource _cancel = new();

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
        return new Preparer(new LoadMetrics(this), window => _lastReclaimMinutes < window.TotalMinutes, () =>
        {
            _reclaims++;
            if (_reclaimSteps.Count > 0) _reclaimSteps.Dequeue()();
        }, (d, _) => _waits.Add(d)).Run(80, TimeSpan.FromMinutes(10), _cancel.Token);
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
        _lastReclaimMinutes = 5;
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
        _reclaimSteps.Enqueue(() =>
        {
            _lastReclaimMinutes = 0;
            throw new RamReadyException(ExitCode.Busy, "");
        });
        var (code, info, _) = Run(95, 90, 60);
        Assert.Equal((ExitCode.Success, false, 1), (code, info.Reclaimed, _reclaims));
    }

    [Fact]
    public void 別的代理剛回收完時等待效果而不是立刻回報不足()
    {
        _lastReclaimMinutes = 0.5;
        var (code, info, _) = Run(95, 90, 60);
        Assert.Equal((ExitCode.Success, false, 0), (code, info.Reclaimed, _reclaims));
    }

    [Fact]
    public void 對方只回收單一程序時稍後自己回收()
    {
        _reclaimSteps.Enqueue(() => throw new RamReadyException(ExitCode.Busy, ""));
        var (code, info, _) = Run(95, 60);
        Assert.Equal((ExitCode.Success, true, 2), (code, info.Reclaimed, _reclaims));
    }

    [Fact]
    public void 回收途中取消時即使低於門檻也不能開始()
    {
        _reclaimSteps.Enqueue(_cancel.Cancel);
        var (code, info, _) = Run(95, 50);
        Assert.Equal((ExitCode.Timeout, false), (code, info.Ready));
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

    [Fact]
    public void Hook_預設強制而且可以關閉()
    {
        Assert.Equal("enforce", Load(null).HookMode);
        Assert.Equal("off", Load("""{"hookMode": "off"}""").HookMode);
        Assert.Equal(["simulate.sh"], Load("""{"hookCommands": ["simulate.sh"]}""").HookCommands);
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
    [InlineData("""{"hookMode": "on"}""")]
    [InlineData("""{"hookMode": null}""")]
    [InlineData("""{"hookCommands": [""]}""")]
    public void 內容有誤時報錯(string json) =>
        Assert.Equal(ExitCode.InvalidArguments, Assert.Throws<RamReadyException>(() => Load(json)).Code);

    [Fact]
    public async Task 讀取與寫入同時發生時不會出錯()
    {
        var path = Path.Combine(_folder, "cooldown.json");
        var writer = new CooldownStore(path, TimeSpan.FromSeconds(120), TimeProvider.System);
        writer.MarkAll();
        using var stop = new CancellationTokenSource();
        var readers = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
        {
            var reader = new CooldownStore(path, TimeSpan.FromSeconds(120), TimeProvider.System);
            while (!stop.IsCancellationRequested) Assert.True(reader.ReclaimedAllWithin(TimeSpan.FromMinutes(10)));
        })).ToArray();
        try
        {
            for (var i = 0; i < 300; i++) writer.Mark(i, DateTimeOffset.UnixEpoch);
        }
        finally
        {
            stop.Cancel();
        }
        await Task.WhenAll(readers);
    }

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
