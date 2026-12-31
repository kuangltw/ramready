using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using RamReady.Core;
using static RamReady.Core.Lang;

namespace RamReady.Cli;

/// <summary>
/// 接在 Claude Code 與 Codex 的 PreToolUse：代理要執行吃記憶體的指令時，由程式檢查，不靠代理記得規定。
/// 不在這裡回收：prepare 最久約 2 分鐘，會超過 Hook 的時限，所以只告訴代理去執行。
/// </summary>
/// <remarks>
/// 結束代碼只用 0 與 1。這兩個工具把 2 當成「擋下」，設定寫錯時若回傳 2，代理的所有指令都會被擋。
/// </remarks>
public static partial class Hook
{
    // 只認指令位置上的名稱，搜尋或讀取同名檔案不算。
    [GeneratedRegex("""
        (?:^|[;&|(\n"']|\s--\s|\b(?:npx|uv\ run|python3?\ -m|timeout\ \d+[ms]?)\s)[^\S\n]*
        (?:\w+=\S*\s+){0,5}(?:[^\s"';&|]{0,200}[\\/])?
        (?:pytest|vitest|jest|ctest|msbuild|playwright\s+test
          |(?:npm|pnpm|yarn|bun)\s+(?:run\s+)?(?:test|e2e|build)
          |(?:cargo|go|dotnet)\s+(?:test|build)|dotnet\s+publish|node\s+--test
          |(?:mvn|gradle|gradlew)(?:\.cmd|\.bat)?\s+(?:[\w:-]+\s+){0,5}(?:test|build|package|verify|install)
          |docker\s+(?:compose\s+)?(?:up|build)|ollama\s+run)(?:\.exe)?(?![\w.])
        """, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace, 1000)]
    private static partial Regex Heavy();

    [GeneratedRegex("""\bramready(?:\.exe)?["']?\s+prepare\b""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Prepares();

    public static int Run(string[] options, TextReader? input, TextWriter output, TextWriter errors)
    {
        try
        {
            if (options.Length > 0) throw Options.Invalid(T("hook takes no options; use the settings file", "hook 沒有選項，請用設定檔"));
            if (input is null) throw Options.Invalid(T("hook is called by an AI agent, which sends the command on standard input", "hook 由 AI 代理呼叫，從標準輸入接收指令"));
            var settings = Settings.Load(Settings.DefaultPath);
            var reply = Respond(input.ReadToEnd(), settings, () =>
            {
                using var metrics = new MetricsReader();
                var recent = new CooldownStore(CooldownStore.DefaultPath, TimeSpan.FromSeconds(120), TimeProvider.System)
                    .ReclaimedAllWithin(TimeSpan.FromMinutes(settings.ReclaimIntervalMinutes));
                return (metrics.Read(0), recent);
            });
            if (reply is not null) output.WriteLine(reply);
            return 0;
        }
        catch (Exception e)
        {
            // 這是資源檢查，不是安全規則：出錯時讓代理繼續工作，但要看得到原因。
            errors.WriteLine($"ramready hook: {e.Message}");
            return 1;
        }
    }

    /// <summary>傳回要給代理工具的 JSON；null 表示不干涉。只有吃記憶體的指令才會讀取記憶體。</summary>
    public static string? Respond(string raw, Settings settings, Func<(MemorySample Sample, bool RecentlyReclaimed)> read)
    {
        if (settings.HookMode == Settings.HookOff || Command(raw) is not { } command || !IsHeavy(command, settings.HookCommands)) return null;
        var (sample, recent) = read();
        var enforce = settings.HookMode == Settings.HookEnforce;
        if (Problem(sample, recent, settings.MaxLoadPercent, enforce) is not { } problem) return null;

        var result = new JsonObject { ["hookEventName"] = "PreToolUse" };
        if (enforce)
        {
            result["permissionDecision"] = "deny";
            result["permissionDecisionReason"] = T("This command was not started. ", "這個指令沒有執行。") + problem;
        }
        else
        {
            // 不給 permissionDecision：提醒不能順便替使用者核准指令。
            result["additionalContext"] = T("Reminder from ramready; the command was not blocked. ", "ramready 提醒，沒有擋下指令。") + problem;
        }
        return new JsonObject { ["hookSpecificOutput"] = result }.ToJsonString();
    }

    public static bool IsHeavy(string command, IReadOnlyList<string> extra) =>
        !Prepares().IsMatch(command)
        && (Heavy().IsMatch(command) || extra.Any(text => command.Contains(text, StringComparison.OrdinalIgnoreCase)));

    private static string? Command(string raw)
    {
        using var json = JsonDocument.Parse(raw);
        return json.RootElement.ValueKind == JsonValueKind.Object
            && json.RootElement.TryGetProperty("tool_input", out var input) && input.ValueKind == JsonValueKind.Object
            && input.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.String
                ? command.GetString()
                : null;
    }

    // 判斷要與 prepare 一致，否則會出現 prepare 說可以、Hook 卻一直擋的情況。
    private static string? Problem(MemorySample sample, bool recentlyReclaimed, int maxLoad, bool enforce)
    {
        if (Preparer.CommitExhausted(sample))
            return T("Committed memory is almost used up, and reclaiming cannot help. Ask the user to close programs. Do not close programs you did not start.",
                "認可記憶體快用完了，回收沒有幫助。請使用者關閉一些程式；不要關閉不是自己啟動的程式。");
        if (sample.LoadPercent < maxLoad) return null;
        var use = T($"Memory use is {sample.LoadPercent}% (limit {maxLoad}%). ", $"記憶體使用率 {sample.LoadPercent}%（上限 {maxLoad}%）。");
        return use + (recentlyReclaimed
            ? T("It was reclaimed a moment ago, so do not reclaim again. Wait for running jobs to finish or run fewer in parallel, then try again. If it stays full, tell the user, who can close programs or change hookMode in the ramready settings.",
                "剛剛已經回收過，不要再回收。等執行中的工作完成，或減少同時執行的工作後再試。仍然太滿就告訴使用者，由使用者關閉程式，或調整 ramready 設定的 hookMode。")
            // 只提醒時指令已經在執行，不能叫代理再執行一次。
            : !enforce ? T("Before the next heavy job, run `ramready prepare` (`ramready.exe prepare` in WSL) and start only if its exit code is 0.",
                "下一個吃記憶體的工作開始前，請先執行 `ramready prepare`（WSL 用 `ramready.exe prepare`），結束代碼 0 才開始。")
            : T("First run `ramready prepare` on its own (`ramready.exe prepare` in WSL) and allow it 2 minutes. Exit code 0: run the original command right away. Any other code: do not start it; follow the message.",
                "請先單獨執行 `ramready prepare`（WSL 用 `ramready.exe prepare`），逾時設 2 分鐘。結束代碼 0：馬上重新執行原本的指令。其他代碼：先不要開始，依訊息處理。"));
    }
}
