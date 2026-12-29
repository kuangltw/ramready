using Devmem.Core;

namespace Devmem.Tests;

public sealed class ReclaimerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("devmem-test").FullName;
    private readonly FakeProcesses _processes = new();
    private readonly FakeClock _clock = new();
    private readonly string _mutex = @"Local\devmem-test-" + Guid.NewGuid();
    private readonly List<double> _waits = [];

    private string StorePath => Path.Combine(_folder, "cooldown.json");

    private ReclaimOutcome Run(string process, bool execute = true, bool all = false, int observe = 0, CancellationToken token = default) =>
        new Reclaimer(_processes, new FakeMetrics(), new CooldownStore(StorePath, TimeSpan.FromSeconds(120), _clock), (d, _) => _waits.Add(d.TotalSeconds), _mutex)
            .Run(new(process, all, execute, TimeSpan.FromSeconds(observe)), token);

    private ExitCode Error(Action action) => Assert.Throws<DevmemException>(action).Code;

    public void Dispose() => Directory.Delete(_folder, true);

    [Fact]
    public void 預覽不會執行回收也不留下冷卻紀錄()
    {
        var target = _processes.Add(10, "game");
        var outcome = Run("game", execute: false);
        Assert.Equal(ExitCode.Success, outcome.Code);
        Assert.Equal("ready", outcome.Targets[0].Result);
        Assert.Equal(0, target.EmptyCalls);
        Assert.False(File.Exists(StorePath));
    }

    [Fact]
    public void 執行後分別回報工作集與私有記憶體()
    {
        _processes.Add(10, "game");
        var result = Run("GAME.exe").Targets[0];
        Assert.Equal(("ok", 1000UL, 10UL, 900UL), (result.Result, result.WorkingSetBeforeBytes, result.WorkingSetAfterBytes, result.PrivateAfterBytes));
    }

    [Fact]
    public void 名稱對應多個程序時拒絕執行()
    {
        var a = _processes.Add(10, "game");
        var b = _processes.Add(11, "game");
        Assert.Equal(ExitCode.TargetNotResolved, Error(() => Run("game")));
        Assert.Equal(0, a.EmptyCalls + b.EmptyCalls);
        Assert.Equal(ExitCode.Success, Run("11").Code);
        Assert.Equal((0, 1), (a.EmptyCalls, b.EmptyCalls));
    }

    [Fact]
    public void 指定全部符合時處理每一個()
    {
        _processes.Add(10, "game");
        _processes.Add(11, "game");
        Assert.All(Run("game", all: true).Targets, t => Assert.Equal("ok", t.Result));
    }

    [Theory]
    [InlineData(20, "vmmemWSL")]
    [InlineData(21, "MsMpEng")]
    [InlineData(22, "Memory Compression")]
    [InlineData(4, "System")]
    public void 受保護的程序不會被開啟(int pid, string name)
    {
        _processes.Add(pid, name);
        Assert.Equal(ExitCode.TargetProtected, Error(() => Run(pid.ToString())));
        Assert.Equal(ExitCode.TargetProtected, Error(() => Run(name, all: true)));
        Assert.Empty(_processes.Opened);
    }

    [Fact]
    public void 不能回收自己()
    {
        _processes.Add(Environment.ProcessId, "devmem");
        Assert.Equal(ExitCode.TargetProtected, Error(() => Run("devmem")));
    }

    [Fact]
    public void 找不到程序時回報()
    {
        Assert.Equal(ExitCode.TargetNotResolved, Error(() => Run("nothing")));
    }

    [Fact]
    public void PID_已換成別的程式時不回收()
    {
        var target = _processes.Add(10, "game", actualImage: "other");
        Assert.Equal(ExitCode.TargetNotResolved, Run("game").Code);
        Assert.Equal(0, target.EmptyCalls);
    }

    [Fact]
    public void 冷卻期間拒絕同一程序_時間到後恢復()
    {
        var target = _processes.Add(10, "game");
        Run("game");
        _clock.Now += TimeSpan.FromSeconds(119);
        var blocked = Run("game");
        Assert.Equal(ExitCode.Busy, blocked.Code);
        Assert.Empty(blocked.Deltas);
        Assert.Equal(1, target.EmptyCalls);
        _clock.Now += TimeSpan.FromSeconds(1);
        Assert.Equal(ExitCode.Success, Run("game").Code);
    }

    [Fact]
    public void 冷卻紀錄損壞時先擋下_冷卻過後恢復()
    {
        var target = _processes.Add(10, "game");
        File.WriteAllText(StorePath, "{壞掉");
        File.SetLastWriteTimeUtc(StorePath, _clock.Now.UtcDateTime);
        Assert.Equal(ExitCode.Busy, Run("game").Code);
        Assert.Equal(0, target.EmptyCalls);
        _clock.Now += TimeSpan.FromSeconds(120);
        Assert.Equal(ExitCode.Success, Run("game").Code);
    }

    [Fact]
    public void 其他執行持有鎖時拒絕()
    {
        var target = _processes.Add(10, "game");
        using var ready = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            using var mutex = new Mutex(true, _mutex);
            ready.Set();
            release.Wait();
            mutex.ReleaseMutex();
        });
        holder.Start();
        ready.Wait();
        try
        {
            Assert.Equal(ExitCode.Busy, Error(() => Run("game")));
            Assert.Equal(0, target.EmptyCalls);
        }
        finally
        {
            release.Set();
            holder.Join();
        }
    }

    [Fact]
    public void 權限不足與部分成功有不同代碼()
    {
        _processes.Add(10, "game");
        _processes.OpenErrors[10] = 5;
        Assert.Equal(ExitCode.ElevationRequired, Run("game").Code);
        _processes.Add(11, "game");
        Assert.Equal(ExitCode.PartialSuccess, Run("game", all: true).Code);
    }

    [Fact]
    public void 系統呼叫失敗不會回報成功()
    {
        _processes.Add(10, "game").Error = 1450;
        var outcome = Run("game");
        Assert.Equal(ExitCode.InternalError, outcome.Code);
        Assert.Equal(1450, outcome.Targets[0].Win32Error);
    }

    [Fact]
    public void 依觀察時間取樣並計算差值()
    {
        _processes.Add(10, "game");
        var outcome = Run("game", observe: 60);
        Assert.Equal([-1, 0, 10, 30, 60], outcome.Samples.Select(s => s.OffsetSec));
        Assert.Equal([1, 10, 20, 30], _waits);
        Assert.Equal([50, 100, 150, 200], outcome.Deltas.Select(d => d.AvailableBytes));
        Assert.Null(outcome.Deltas[0].StandbyBytes);
    }

    [Fact]
    public void 執行前就取消時完全不回收()
    {
        var target = _processes.Add(10, "game");
        Assert.Equal(ExitCode.Timeout, Error(() => Run("game", token: new CancellationToken(true))));
        Assert.Equal(0, target.EmptyCalls);
    }

    [Fact]
    public void 前景程序會提出警告()
    {
        _processes.Add(10, "game");
        _processes.Foreground = 10;
        var outcome = Run("game", execute: false);
        Assert.True(outcome.Targets[0].Foreground);
        Assert.Contains(outcome.Warnings, w => w.Contains("前景"));
    }
}
