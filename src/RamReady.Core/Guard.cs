using System.Text.Json;

namespace RamReady.Core;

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
/// 寫入只能在持有執行鎖時進行；讀取可以不持有鎖。
/// </summary>
public sealed class CooldownStore(string path, TimeSpan cooldown, TimeProvider clock)
{
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ramready", "cooldown.json");

    // PID 會重複使用，必須加上啟動時間才能識別同一個程序。
    private static string Key(int pid, DateTimeOffset startedAt) => $"{pid}:{startedAt.UtcTicks}";

    // 全面回收只記一筆，不為數百個程序各寫一次檔案。
    private const string AllKey = "all";

    /// <summary>指定程序還需等待的時間；可以執行時為 null。</summary>
    public TimeSpan? Remaining(int pid, DateTimeOffset startedAt) => Find(entries =>
        entries.TryGetValue(Key(pid, startedAt), out var own) && Left(own) is { } left ? left
        // 全面回收之後才啟動的程序沒有被回收過，不受影響。
        : entries.TryGetValue(AllKey, out var all) && startedAt < all ? Left(all) : null);

    /// <summary>下一次全面回收還需等待的時間。</summary>
    public TimeSpan? RemainingAll() => Find(entries => entries.TryGetValue(AllKey, out var last) ? Left(last) : null);

    /// <summary>指定時間內是否做過全面回收。</summary>
    public bool ReclaimedAllWithin(TimeSpan interval) =>
        Find(entries => entries.TryGetValue(AllKey, out var last) ? Left(last, interval) : null, interval) is not null;

    /// <summary>只看該程序自己的紀錄；全面回收進行中使用，否則會被自己剛寫的紀錄擋下。</summary>
    public TimeSpan? RemainingOwn(int pid, DateTimeOffset startedAt) =>
        Find(entries => entries.TryGetValue(Key(pid, startedAt), out var last) ? Left(last) : null);

    // 紀錄損壞時不能當作沒有紀錄，改以檔案時間保守計算；冷卻過後會自動恢復。
    private TimeSpan? Find(Func<Dictionary<string, DateTimeOffset>, TimeSpan?> lookup, TimeSpan? window = null) => TryLoad(out var entries)
        ? lookup(entries)
        : Left(new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero), window);

    private TimeSpan? Left(DateTimeOffset last, TimeSpan? window = null)
    {
        var limit = window ?? cooldown;
        var elapsed = clock.GetUtcNow() - last;
        // 系統時鐘倒退會得到負值；忽略該筆，否則可能長時間無法執行。
        return elapsed >= TimeSpan.Zero && elapsed < limit ? limit - elapsed : null;
    }

    public void Mark(int pid, DateTimeOffset startedAt) => Write(Key(pid, startedAt));

    public void MarkAll() => Write(AllKey);

    private void Write(string entry)
    {
        TryLoad(out var entries);
        var now = clock.GetUtcNow();
        foreach (var key in entries.Where(e => e.Key != AllKey && now - e.Value >= cooldown).Select(e => e.Key).ToList()) entries.Remove(key);
        entries[entry] = now;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(entries, RamReadyJson.Default.DictionaryStringDateTimeOffset);
        // 直接覆寫，不用暫存檔替換：Windows 在有人開著舊檔時會拒絕替換，一直有人讀取就永遠寫不進去。
        // 寫到一半被讀到時，內容不是完整的 JSON，讀取端會重試。
        Retry(() =>
        {
            using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
            file.Write(bytes);
            file.SetLength(bytes.Length);
            return true;
        });
    }

    // 允許讀取期間寫入，否則一直有人在讀時，寫入會等不到機會而失敗。
    private string Read()
    {
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return reader.ReadToEnd();
    }

    private bool TryLoad(out Dictionary<string, DateTimeOffset> entries)
    {
        entries = [];
        try
        {
            entries = Retry(() => JsonSerializer.Deserialize(Read(), RamReadyJson.Default.DictionaryStringDateTimeOffset)) ?? [];
            return true;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // prepare 會在沒有執行鎖時讀取，可能剛好遇到另一個代理正在寫入；稍等重試即可。
    private static T Retry<T>(Func<T> action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception e) when (attempt < 20 && e is (IOException or UnauthorizedAccessException or JsonException) and not (FileNotFoundException or DirectoryNotFoundException))
            {
                Thread.Sleep(10);
            }
        }
    }
}
