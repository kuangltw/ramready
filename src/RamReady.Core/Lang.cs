namespace RamReady.Core;

/// <summary>
/// 訊息語言：地區設定為中文時用正體中文，其他一律英文。可用環境變數 RAMREADY_LANG（en 或 zh）指定。
/// 自動化程式應依結束代碼與 JSON 的 code、reason、result 判斷，不要比對訊息文字。
/// </summary>
public static class Lang
{
    public static bool Chinese { get; set; } = Detect(Environment.GetEnvironmentVariable("RAMREADY_LANG"), Native.UserLocale());

    public static string T(string english, string chinese) => Chinese ? chinese : english;

    internal static bool Detect(string? setting, string locale) =>
        (string.IsNullOrWhiteSpace(setting) ? locale : setting).StartsWith("zh", StringComparison.OrdinalIgnoreCase);
}
