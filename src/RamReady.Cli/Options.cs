using System.Globalization;
using RamReady.Core;
using static RamReady.Core.Lang;

namespace RamReady.Cli;

/// <summary>各指令只接受自己的選項；打錯字必須報錯，不能默默忽略而改變行為。</summary>
public sealed class Options
{
    private static readonly HashSet<string> Flags = ["--json", "--dry-run", "--execute", "--all-matching", "--all", "--details"];

    private static readonly Dictionary<string, string[]> Allowed = new()
    {
        [Now] = ["--json", "--exclude", "--details", "--dry-run"],
        ["prepare"] = ["--json", "--max-load", "--exclude"],
        ["status"] = ["--json", "--top"],
        ["check"] = ["--json", "--min-available", "--min-commit-headroom"],
        ["record"] = ["--json", "--duration", "--interval", "--out", "--process"],
        ["reclaim"] = ["--json", "--mechanism", "--process", "--all", "--exclude", "--details", "--all-matching", "--dry-run", "--execute", "--observe", "--timeout"],
    };

    /// <summary>沒有打指令時的動作：立即全面回收。</summary>
    public const string Now = "now";

    private readonly Dictionary<string, string> _values = [];

    public string Command { get; }

    public Options(string[] args)
    {
        // 沒有指令，或第一個就是選項（例如 ramready --json），都是立即全面回收。打錯的選項仍會報錯。
        if (args.Length == 0 || args[0].StartsWith("--")) args = [Now, .. args];
        Command = args[0];
        if (!Allowed.TryGetValue(Command, out var allowed)) throw Invalid(T($"Unknown command: {Command}", $"沒有這個指令：{Command}"));
        for (var i = 1; i < args.Length; i++)
        {
            var name = args[i];
            if (!allowed.Contains(name)) throw Invalid(T($"{(Command == Now ? "ramready" : Command)} does not accept {name}; see ramready --help", $"{(Command == Now ? "ramready" : Command)} 不支援 {name}；可用 ramready --help 查看指令"));
            var value = "true";
            if (!Flags.Contains(name))
            {
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--")) throw Invalid(T($"{name} needs a value", $"{name} 需要指定值"));
                value = args[++i];
            }
            if (!_values.TryAdd(name, value)) throw Invalid(T($"{name} was given twice", $"{name} 重複指定"));
        }
    }

    public bool Has(string name) => _values.ContainsKey(name);

    public string? Text(string name) => _values.GetValueOrDefault(name);

    public string Required(string name) => Text(name) ?? throw Invalid(T($"{Command} needs {name}", $"{Command} 必須指定 {name}"));

    public int Integer(string name, int fallback, int min, int max)
    {
        if (Text(name) is not { } text) return fallback;
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max
            ? value
            : throw Invalid(T($"{name} must be a whole number from {min} to {max}", $"{name} 必須是 {min} 到 {max} 的整數"));
    }

    public ulong? Size(string name)
    {
        if (Text(name) is not { } text) return null;
        return ByteSize.TryParse(text, out var bytes) ? bytes : throw Invalid(T($"{name} must look like 16GB or 512MB", $"{name} 格式錯誤，請寫成 16GB 或 512MB"));
    }

    public static RamReadyException Invalid(string message) => new(ExitCode.InvalidArguments, message);
}
