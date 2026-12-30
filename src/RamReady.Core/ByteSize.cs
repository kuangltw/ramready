using System.Globalization;

namespace RamReady.Core;

public static class ByteSize
{
    /// <summary>
    /// 解析 16GB、512MB、1.5GiB 等寫法。GB 與 GiB 都以 1024 為底，與工作管理員一致。
    /// 必須寫單位，避免把 16 誤當成 16 位元組而讓檢查永遠通過。
    /// </summary>
    public static bool TryParse(string? text, out ulong bytes)
    {
        bytes = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var value = text.Trim().ToUpperInvariant().Replace("IB", "B");
        var shift = value switch
        {
            _ when value.EndsWith("KB") => 10,
            _ when value.EndsWith("MB") => 20,
            _ when value.EndsWith("GB") => 30,
            _ when value.EndsWith("TB") => 40,
            _ => 0,
        };
        if (shift == 0) return false;
        if (!decimal.TryParse(value[..^2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)) return false;
        if (number > (decimal)ulong.MaxValue / (1UL << shift)) return false;
        bytes = (ulong)(number * (1UL << shift));
        return true;
    }

    public static string Format(double bytes) =>
        Math.Abs(bytes) >= 1UL << 30
            ? string.Create(CultureInfo.InvariantCulture, $"{bytes / (1UL << 30):0.0} GiB")
            : string.Create(CultureInfo.InvariantCulture, $"{(long)Math.Round(bytes / (1UL << 20))} MiB");
}
