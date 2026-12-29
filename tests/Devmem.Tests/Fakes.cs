using Devmem.Core;

namespace Devmem.Tests;

internal sealed class FakeTarget(string image, DateTimeOffset startedAt) : IProcessTarget
{
    public int EmptyCalls;
    public int Error;
    public ulong WorkingSet = 1000;
    public string? ImageName => image;
    public DateTimeOffset StartedAt => startedAt;
    public (ulong WorkingSet, ulong Private)? ReadMemory() => (WorkingSet, 900);

    public int EmptyWorkingSet()
    {
        EmptyCalls++;
        if (Error == 0) WorkingSet = 10;
        return Error;
    }

    public void Dispose() { }
}

internal sealed class FakeProcesses : IProcessAccess
{
    public List<ProcessSample> List = [];
    public Dictionary<int, FakeTarget> Targets = [];
    public Dictionary<int, int> OpenErrors = [];
    public List<int> Opened = [];
    public int Foreground;

    public FakeTarget Add(int pid, string name, string? actualImage = null)
    {
        List.Add(new(pid, name, 1000, 900));
        return Targets[pid] = new(actualImage ?? name, DateTimeOffset.UnixEpoch.AddDays(pid));
    }

    public IReadOnlyList<ProcessSample> Snapshot() => List;
    public int ForegroundPid() => Foreground;

    public OpenResult Open(int pid)
    {
        Opened.Add(pid);
        return OpenErrors.TryGetValue(pid, out var error) ? new(null, error) : new(Targets[pid], 0);
    }
}

internal sealed class FakeMetrics : IMetricsReader
{
    private ulong _available = 100;
    public MemorySample Read(double offsetSec) => new() { OffsetSec = offsetSec, AvailableBytes = _available += 50, CommitBytes = 500 };
    public void Dispose() { }
}

internal sealed class FakeClock : TimeProvider
{
    public DateTimeOffset Now = new(2026, 12, 30, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
}
