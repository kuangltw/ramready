using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RamReady.Core;

public static class ProcessList
{
    /// <summary>列出所有程序。Process 類別以系統查詢取得數據，不需要開啟各程序。</summary>
    public static ProcessSnapshot Snapshot()
    {
        var takenAt = DateTimeOffset.UtcNow;
        var result = new List<ProcessSample>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    result.Add(new(process.Id, process.ProcessName, process.WorkingSet64, process.PrivateMemorySize64));
                }
                catch (InvalidOperationException)
                {
                    // 列舉期間已結束的程序。
                }
            }
        }
        return new(takenAt, result);
    }

    internal static ulong? CompressionWorkingSet()
    {
        var found = Process.GetProcessesByName("Memory Compression");
        ulong? bytes = found.Length > 0 ? (ulong)found[0].WorkingSet64 : null;
        foreach (var process in found) process.Dispose();
        return bytes;
    }

    public static int ForegroundPid()
    {
        var window = Native.GetForegroundWindow();
        if (window == 0) return 0;
        Native.GetWindowThreadProcessId(window, out var pid);
        return (int)pid;
    }
}

/// <summary>TakenAt 是列舉開始前的時間，用來判斷 PID 之後是否換成別的程序。</summary>
public sealed record ProcessSnapshot(DateTimeOffset TakenAt, IReadOnlyList<ProcessSample> Processes);

/// <summary>開啟失敗時 Target 為 null，Win32Error 為原因。</summary>
public readonly record struct OpenResult(IProcessTarget? Target, int Win32Error);

public interface IProcessTarget : IDisposable
{
    DateTimeOffset StartedAt { get; }
    (ulong WorkingSet, ulong Private)? ReadMemory();
    /// <summary>將頁面移出工作集。成功傳回 0，否則為 Win32 錯誤碼。不讀寫程序內容。</summary>
    int EmptyWorkingSet();
}

public interface IProcessAccess
{
    ProcessSnapshot Snapshot();
    int ForegroundPid();
    OpenResult Open(int pid);
}

public sealed class ProcessAccess : IProcessAccess
{
    public ProcessSnapshot Snapshot() => ProcessList.Snapshot();

    public int ForegroundPid() => ProcessList.ForegroundPid();

    /// <summary>只要求縮減工作集必要的兩項權限，不要求讀寫記憶體。</summary>
    public OpenResult Open(int pid)
    {
        var handle = Native.OpenProcess(Native.ProcessQueryLimitedInformation | Native.ProcessSetQuota, false, (uint)pid);
        var error = Marshal.GetLastPInvokeError();
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return new(null, error);
        }
        if (!Native.GetProcessTimes(handle, out var creation, out _, out _, out _))
        {
            error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            return new(null, error);
        }
        return new(new Target(handle, DateTimeOffset.FromFileTime(creation)), 0);
    }

    private sealed class Target(SafeProcessHandle handle, DateTimeOffset startedAt) : IProcessTarget
    {
        public DateTimeOffset StartedAt { get; } = startedAt;

        public (ulong WorkingSet, ulong Private)? ReadMemory()
        {
            var size = (uint)Marshal.SizeOf<Native.ProcessMemoryCountersEx>();
            var counters = new Native.ProcessMemoryCountersEx { Size = size };
            return Native.GetProcessMemoryInfo(handle, ref counters, size)
                ? (counters.WorkingSetSize, counters.PrivateUsage)
                : null;
        }

        public int EmptyWorkingSet() => Native.EmptyWorkingSet(handle) ? 0 : Marshal.GetLastPInvokeError();

        public void Dispose() => handle.Dispose();
    }
}
