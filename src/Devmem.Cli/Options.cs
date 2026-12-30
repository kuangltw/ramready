using System.Globalization;
using Devmem.Core;

namespace Devmem.Cli;

/// <summary>各指令只接受自己的選項；打錯字必須報錯，不能默默忽略而改變行為。</summary>
public sealed class Options
{
    private static readonly HashSet<string> Flags = ["--json", "--dry-run", "--execute", "--all-matching", "--all", "--details"];

    private static readonly Dictionary<string, string[]> Allowed = new()
    {
        ["status"] = ["--json", "--top"],
        ["check"] = ["--json", "--min-available", "--min-commit-headroom"],
        ["record"] = ["--json", "--duration", "--interval", "--out", "--process"],
        ["reclaim"] = ["--json", "--mechanism", "--process", "--all", "--exclude", "--details", "--all-matching", "--dry-run", "--execute", "--observe", "--timeout"],
    };

    private readonly Dictionary<string, string> _values = [];

    public string Command { get; }

    public Options(string[] args)
    {
        Command = args.Length > 0 ? args[0] : throw Invalid("請指定指令：status、check、record、reclaim");
        if (!Allowed.TryGetValue(Command, out var allowed)) throw Invalid($"沒有這個指令：{Command}");
        for (var i = 1; i < args.Length; i++)
        {
            var name = args[i];
            if (!allowed.Contains(name)) throw Invalid($"{Command} 不支援 {name}");
            var value = "true";
            if (!Flags.Contains(name))
            {
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--")) throw Invalid($"{name} 需要指定值");
                value = args[++i];
            }
            if (!_values.TryAdd(name, value)) throw Invalid($"{name} 重複指定");
        }
    }

    public bool Has(string name) => _values.ContainsKey(name);

    public string? Text(string name) => _values.GetValueOrDefault(name);

    public string Required(string name) => Text(name) ?? throw Invalid($"{Command} 必須指定 {name}");

    public int Integer(string name, int fallback, int min, int max)
    {
        if (Text(name) is not { } text) return fallback;
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max
            ? value
            : throw Invalid($"{name} 必須是 {min} 到 {max} 的整數");
    }

    public ulong? Size(string name)
    {
        if (Text(name) is not { } text) return null;
        return ByteSize.TryParse(text, out var bytes) ? bytes : throw Invalid($"{name} 格式錯誤，請寫成 16GB 或 512MB");
    }

    public static DevmemException Invalid(string message) => new(ExitCode.InvalidArguments, message);
}
