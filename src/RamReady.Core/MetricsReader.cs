using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RamReady.Core;

public interface IMetricsReader : IDisposable
{
    MemorySample Read(double offsetSec);
}

/// <summary>
/// 讀取系統記憶體數據，不改變系統狀態。
/// 速率是兩次取樣間的平均；間隔不到半秒時沒有代表性，速率欄位為 null。
/// </summary>
public sealed class MetricsReader : IMetricsReader
{
    private readonly nint _query;
    private readonly Dictionary<string, nint> _counters = [];
    private readonly Stopwatch _sinceCollect = new();

    public MetricsReader()
    {
        // PDH 失敗時只缺少補充欄位（輸出 null），基本數據仍可使用。
        if (Native.PdhOpenQuery(0, 0, out _query) != 0) return;
        foreach (var path in new[]
        {
            Core, Normal, Reserve, Modified, FreeZero, PageReads, PagesInput, Transition, DiskRead, DiskWrite, PageFile,
        })
        {
            if (Native.PdhAddEnglishCounter(_query, path, 0, out var counter) == 0) _counters[path] = counter;
        }
        Native.PdhCollectQueryData(_query);
        _sinceCollect.Start();
    }

    private const string Core = @"\Memory\Standby Cache Core Bytes";
    private const string Normal = @"\Memory\Standby Cache Normal Priority Bytes";
    private const string Reserve = @"\Memory\Standby Cache Reserve Bytes";
    private const string Modified = @"\Memory\Modified Page List Bytes";
    private const string FreeZero = @"\Memory\Free & Zero Page List Bytes";
    private const string PageReads = @"\Memory\Page Reads/sec";
    private const string PagesInput = @"\Memory\Pages Input/sec";
    private const string Transition = @"\Memory\Transition Faults/sec";
    private const string DiskRead = @"\PhysicalDisk(_Total)\Disk Read Bytes/sec";
    private const string DiskWrite = @"\PhysicalDisk(_Total)\Disk Write Bytes/sec";
    private const string PageFile = @"\Paging File(_Total)\% Usage";

    public MemorySample Read(double offsetSec)
    {
        var status = new Native.MemoryStatusEx { Length = (uint)Marshal.SizeOf<Native.MemoryStatusEx>() };
        if (!Native.GlobalMemoryStatusEx(ref status)) throw new Win32Exception(Marshal.GetLastPInvokeError());

        var size = (uint)Marshal.SizeOf<Native.PerformanceInformation>();
        var info = new Native.PerformanceInformation { Size = size };
        if (!Native.GetPerformanceInfo(ref info, size)) throw new Win32Exception(Marshal.GetLastPInvokeError());

        var ratesValid = _sinceCollect.Elapsed >= TimeSpan.FromSeconds(0.5);
        if (_query != 0) Native.PdhCollectQueryData(_query);
        _sinceCollect.Restart();
        var core = Counter(Core);
        var normal = Counter(Normal);
        var reserve = Counter(Reserve);

        return new MemorySample
        {
            OffsetSec = offsetSec,
            Timestamp = DateTimeOffset.Now,
            TotalBytes = status.TotalPhys,
            AvailableBytes = status.AvailPhys,
            LoadPercent = status.MemoryLoad,
            CommitBytes = (ulong)info.CommitTotal * info.PageSize,
            CommitLimitBytes = (ulong)info.CommitLimit * info.PageSize,
            PagedPoolBytes = (ulong)info.KernelPaged * info.PageSize,
            NonpagedPoolBytes = (ulong)info.KernelNonpaged * info.PageSize,
            StandbyBytes = (ulong?)(core + normal + reserve),
            ModifiedBytes = (ulong?)Counter(Modified),
            FreeZeroBytes = (ulong?)Counter(FreeZero),
            CompressionBytes = ProcessList.CompressionWorkingSet(),
            PageFileUsagePercent = Counter(PageFile),
            PageReadsPerSec = ratesValid ? Counter(PageReads) : null,
            PagesInputPerSec = ratesValid ? Counter(PagesInput) : null,
            TransitionFaultsPerSec = ratesValid ? Counter(Transition) : null,
            DiskReadBytesPerSec = ratesValid ? Counter(DiskRead) : null,
            DiskWriteBytesPerSec = ratesValid ? Counter(DiskWrite) : null,
        };
    }

    private double? Counter(string path) =>
        _counters.TryGetValue(path, out var counter)
        && Native.PdhGetFormattedCounterValue(counter, Native.PdhFmtDouble, 0, out var value) == 0
        && value.Status is 0 or 1
            ? Math.Round(value.Value, 2)
            : null;

    public void Dispose()
    {
        if (_query != 0) Native.PdhCloseQuery(_query);
    }
}
