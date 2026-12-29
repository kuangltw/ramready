using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Devmem.Core;

public static class ProcessList
{
    /// <summary>列出所有程序。Process 類別以系統查詢取得數據，不需要開啟各程序。</summary>
    public static IReadOnlyList<ProcessSample> Snapshot()
    {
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
        return result;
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

/// <summary>開啟失敗時 Target 為 null，Win32Error 為原因。</summary>
public readonly record struct OpenResult(IProcessTarget? Target, int Win32Error);

public interface IProcessTarget : IDisposable
{
    /// <summary>不含 .exe 的名稱，取自已開啟的程序。</summary>
    string? ImageName { get; }
    DateTimeOffset StartedAt { get; }
    (ulong WorkingSet, ulong Private)? ReadMemory();
    /// <summary>將頁面移出工作集。成功傳回 0，否則為 Win32 錯誤碼。不讀寫程序內容。</summary>
    int EmptyWorkingSet();
}

public interface IProcessAccess
{
    IReadOnlyList<ProcessSample> Snapshot();
    int ForegroundPid();
    OpenResult Open(int pid);
}

public sealed class ProcessAccess : IProcessAccess
{
    public IReadOnlyList<ProcessSample> Snapshot() => ProcessList.Snapshot();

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

        public string? ImageName { get; } = ReadImageName(handle);

        private static unsafe string? ReadImageName(SafeProcessHandle handle)
        {
            var buffer = new char[32768];
            var length = (uint)buffer.Length;
            fixed (char* pointer = buffer)
            {
                return Native.QueryFullProcessImageName(handle, 0, pointer, ref length)
                    ? Path.GetFileNameWithoutExtension(new string(buffer, 0, (int)length))
                    : null;
            }
        }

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
