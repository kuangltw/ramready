using System.Text.Json;
using System.Text.Json.Serialization;

using static RamReady.Core.Lang;

namespace RamReady.Core;

/// <summary>使用者設定。檔案不存在時用預設值；內容有誤時報錯，不默默改用預設值。</summary>
/// <remarks>必須用 set：JSON 原始碼產生器會把 init 屬性一律賦值，缺少的欄位會變成 0 而不是預設值。</remarks>
public sealed record Settings
{
    /// <summary>prepare 的使用率門檻（百分比），達到才回收。</summary>
    public int MaxLoadPercent { get; set; } = 80;

    /// <summary>prepare 兩次回收的最短間隔，避免使用率一直偏高時反覆搬動資料。</summary>
    public int ReclaimIntervalMinutes { get; set; } = 10;

    /// <summary>全面回收時保留的程序名稱或 PID。</summary>
    public IReadOnlyList<string> Exclude { get; set; } = [];

    public const string HookEnforce = "enforce", HookRemind = "remind", HookOff = "off";

    /// <summary>ramready hook 的行為：太滿時擋下指令、只提醒，或完全不檢查。</summary>
    public string HookMode { get; set; } = HookEnforce;

    /// <summary>額外視為吃記憶體的指令；指令包含其中任何文字就檢查。</summary>
    public IReadOnlyList<string> HookCommands { get; set; } = [];

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ramready", "config.json");

    public static Settings Load(string path)
    {
        if (!File.Exists(path)) return new Settings();
        try
        {
            var settings = JsonSerializer.Deserialize(File.ReadAllText(path), SettingsJson.Default.Settings)
                ?? throw new JsonException(T("the content is null", "內容是 null"));
            if (settings.MaxLoadPercent is < 1 or > 99) throw new JsonException(T("maxLoadPercent must be from 1 to 99", "maxLoadPercent 必須是 1 到 99"));
            if (settings.ReclaimIntervalMinutes is < 2 or > 1440) throw new JsonException(T("reclaimIntervalMinutes must be from 2 to 1440", "reclaimIntervalMinutes 必須是 2 到 1440"));
            if (settings.Exclude is null || settings.Exclude.Any(string.IsNullOrWhiteSpace)) throw new JsonException(T("exclude must be a list of process names", "exclude 必須是程序名稱的清單"));
            if (settings.HookMode is not (HookEnforce or HookRemind or HookOff)) throw new JsonException(T("hookMode must be enforce, remind or off", "hookMode 必須是 enforce、remind 或 off"));
            if (settings.HookCommands is null || settings.HookCommands.Any(string.IsNullOrWhiteSpace)) throw new JsonException(T("hookCommands must be a list of texts", "hookCommands 必須是文字清單"));
            return settings;
        }
        catch (JsonException e)
        {
            throw new RamReadyException(ExitCode.InvalidArguments, T($"Invalid settings file ({path}): {e.Message}", $"設定檔有誤（{path}）：{e.Message}"));
        }
    }
}

// 不認得的欄位要報錯，否則打錯欄位名稱會變成沒有生效。
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(Settings))]
internal sealed partial class SettingsJson : JsonSerializerContext;
