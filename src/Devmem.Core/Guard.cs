using System.Text.Json;

namespace Devmem.Core;

public static class ProtectedProcesses
{
    // 縮減這些程序會拖慢整個系統、WSL 或防毒，因此沒有解除保護的選項。
    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        "Idle", "System", "Secure System", "Registry", "Memory Compression",
        "smss", "csrss", "wininit", "winlogon", "services", "lsass", "LsaIso", "svchost", "dwm", "fontdrvhost",
        "MsMpEng", "MpDefenderCoreService", "NisSrv", "SecurityHealthService",
        "vmmem", "vmmemWSL", "vmmemCmZygote", "vmwp", "vmcompute",
    };

    public static bool Contains(int pid, string name) => pid is 0 or 4 || pid == Environment.ProcessId || Names.Contains(name);
}

/// <summary>
/// 記錄每個程序上次回收的時間，跨執行保留，避免代理短時間重複回收。
/// 只能在持有執行鎖時呼叫。
/// </summary>
public sealed class CooldownStore(string path, TimeSpan cooldown, TimeProvider clock)
{
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "devmem", "cooldown.json");

    // PID 會重複使用，必須加上啟動時間才能識別同一個程序。
    private static string Key(int pid, DateTimeOffset startedAt) => $"{pid}:{startedAt.UtcTicks}";

    /// <summary>還需等待的時間；可以執行時為 null。</summary>
    public TimeSpan? Remaining(int pid, DateTimeOffset startedAt)
    {
        if (!TryLoad(out var entries))
        {
            // 紀錄損壞時不能當作沒有紀錄，改以檔案時間保守計算；冷卻過後會自動恢復。
            return Left(new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero));
        }
        return entries.TryGetValue(Key(pid, startedAt), out var last) ? Left(last) : null;
    }

    private TimeSpan? Left(DateTimeOffset last)
    {
        var elapsed = clock.GetUtcNow() - last;
        // 系統時鐘倒退會得到負值；忽略該筆，否則可能長時間無法執行。
        return elapsed >= TimeSpan.Zero && elapsed < cooldown ? cooldown - elapsed : null;
    }

    public void Mark(int pid, DateTimeOffset startedAt)
    {
        TryLoad(out var entries);
        var now = clock.GetUtcNow();
        foreach (var key in entries.Where(e => now - e.Value >= cooldown).Select(e => e.Key).ToList()) entries.Remove(key);
        entries[Key(pid, startedAt)] = now;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(entries, DevmemJson.Default.DictionaryStringDateTimeOffset));
        File.Move(temporary, path, overwrite: true);
    }

    private bool TryLoad(out Dictionary<string, DateTimeOffset> entries)
    {
        entries = [];
        if (!File.Exists(path)) return true;
        try
        {
            entries = JsonSerializer.Deserialize(File.ReadAllText(path), DevmemJson.Default.DictionaryStringDateTimeOffset) ?? [];
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
