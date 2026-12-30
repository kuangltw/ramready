using System.Runtime.InteropServices;
using RamReady.Core;

namespace RamReady.Tests;

public class NativeLayoutTests
{
    [Fact]
    public void 結構大小符合_x64_定義()
    {
        Assert.Equal(64, Marshal.SizeOf<Native.MemoryStatusEx>());
        Assert.Equal(104, Marshal.SizeOf<Native.PerformanceInformation>());
        Assert.Equal(80, Marshal.SizeOf<Native.ProcessMemoryCountersEx>());
        Assert.Equal(16, Marshal.SizeOf<Native.PdhCounterValue>());
    }

    [Fact]
    public void 實際讀取的數據彼此一致()
    {
        using var reader = new MetricsReader();
        Thread.Sleep(1000);
        var s = reader.Read(0);
        Assert.InRange(s.AvailableBytes, 1UL, s.TotalBytes);
        Assert.InRange(s.CommitBytes, 1UL, s.CommitLimitBytes);
        Assert.NotNull(s.StandbyBytes);
        Assert.NotNull(s.ModifiedBytes);
        Assert.NotNull(s.FreeZeroBytes);
        Assert.NotNull(s.PageReadsPerSec);
        Assert.NotNull(s.DiskReadBytesPerSec);
        // 可用 = 待命 + 閒置 + 歸零；兩個來源取樣時間略有差異，容許 2 GiB。
        var sum = (double)(s.StandbyBytes + s.FreeZeroBytes);
        Assert.InRange(Math.Abs(sum - s.AvailableBytes), 0, 2d * (1UL << 30));
        Assert.Null(reader.Read(0).PageReadsPerSec);
    }
}
