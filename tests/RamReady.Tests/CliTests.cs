using System.Text.Json;
using RamReady.Cli;
using RamReady.Core;

namespace RamReady.Tests;

public class CliTests
{
    private static (int Code, JsonElement Json) Run(params string[] args)
    {
        var output = new StringWriter();
        var code = App.Run([.. args, "--json"], output, new StringWriter(), CancellationToken.None);
        return (code, JsonDocument.Parse(output.ToString()).RootElement);
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("status", "--topp", "3")]
    [InlineData("status", "--top", "0")]
    [InlineData("check")]
    [InlineData("check", "--min-available", "16")]
    [InlineData("check", "--min-available")]
    [InlineData("reclaim", "--mechanism", "process-ws")]
    [InlineData("record", "--out", "")]
    [InlineData("reclaim")]
    [InlineData("reclaim", "--all", "--process", "x")]
    [InlineData("reclaim", "--all", "--all-matching")]
    [InlineData("reclaim", "--all", "--exclude", ",")]
    [InlineData("reclaim", "--process", "x", "--exclude", "y")]
    [InlineData("reclaim", "--mechanism", "magic", "--process", "x")]
    [InlineData("reclaim", "--mechanism", "process-ws", "--process", "x", "--execute", "--dry-run")]
    public void 錯誤參數一律回傳_2_且輸出仍是_JSON(params string[] args)
    {
        var (code, json) = Run(args);
        Assert.Equal(2, code);
        Assert.Equal("InvalidArguments", json.GetProperty("error").GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("system-ws")]
    [InlineData("file-cache")]
    [InlineData("standby-low")]
    [InlineData("standby-all")]
    [InlineData("modified-flush")]
    public void 全系統機制不提供(string mechanism) => Assert.Equal(10, Run("reclaim", "--mechanism", mechanism, "--process", "x", "--execute").Code);

    // 不帶參數與 prepare 會真的回收整台電腦，這裡只測解析，不可呼叫 App.Run。
    [Fact]
    public void 沒有指令時就是立即全面回收()
    {
        Assert.Equal("now", new Options([]).Command);
        Assert.Equal("now", new Options(["--json", "--exclude", "Code"]).Command);
    }

    [Theory]
    [InlineData("--al")]
    [InlineData("--process", "x")]
    [InlineData("--max-load", "80")]
    [InlineData("prepare", "--max-load", "0")]
    [InlineData("prepare", "--max-load", "100")]
    [InlineData("prepare", "--execute")]
    public void 打錯選項時報錯而不是回收(params string[] args) => Assert.Equal(2, Run(args).Code);

    [Theory]
    [InlineData(null, "zh-TW", true)]
    [InlineData("", "en-US", false)]
    [InlineData("en", "zh-TW", false)]
    [InlineData("zh", "en-US", true)]
    public void 依地區或環境變數決定語言(string? setting, string locale, bool chinese) => Assert.Equal(chinese, Lang.Detect(setting, locale));

    [Fact]
    public void 顯示版本()
    {
        var output = new StringWriter();
        Assert.Equal(0, App.Run(["--version"], output, new StringWriter(), default));
        Assert.Matches(@"^\d+\.\d+\.\d+\s*$", output.ToString());
    }

    [Fact]
    public void 命令列的排除會加到設定檔而不是取代()
    {
        Assert.Equal(["game", "Code"], App.MergeExclude(["game"], "Code, GAME"));
        Assert.Equal(["game"], App.MergeExclude(["game"], null));
    }

    [Fact]
    public void 說明不會執行任何動作()
    {
        var output = new StringWriter();
        Assert.Equal(0, App.Run(["--help"], output, new StringWriter(), default));
        Assert.Contains("prepare", output.ToString());
    }

    [Fact]
    public void 狀態輸出包含版本與程序清單()
    {
        var (code, json) = Run("status", "--top", "3");
        Assert.Equal(0, code);
        Assert.Equal("1.0", json.GetProperty("schemaVersion").GetString());
        Assert.Equal(3, json.GetProperty("samples")[0].GetProperty("processes").GetArrayLength());
        Assert.False(json.TryGetProperty("error", out _), "不適用的欄位應省略");
    }

    [Fact]
    public void 認可空間不足優先於可用不足()
    {
        var sample = new MemorySample { AvailableBytes = 10, CommitBytes = 95, CommitLimitBytes = 100 };
        Assert.Equal(ExitCode.InsufficientCommit, App.Evaluate(sample, 20, 6).Code);
        Assert.Equal(ExitCode.InsufficientAvailable, App.Evaluate(sample, 20, 5).Code);
        Assert.Equal(ExitCode.Success, App.Evaluate(sample, 10, 5).Code);
        Assert.Equal(ExitCode.InsufficientCommit, App.Evaluate(sample with { CommitBytes = 101 }, null, 1).Code);
    }

    [Fact]
    public void 記錄檔每行都是_JSON_且不覆蓋既有檔案()
    {
        var folder = Directory.CreateTempSubdirectory("ramready-test");
        try
        {
            var path = Path.Combine(folder.FullName, "run.jsonl");
            Assert.Equal(0, Run("record", "--duration", "2", "--out", path, "--process", Environment.ProcessId.ToString()).Code);
            var lines = File.ReadAllLines(path);
            Assert.Equal(3, lines.Length);
            Assert.All(lines, l => JsonDocument.Parse(l));
            Assert.Equal(1, JsonDocument.Parse(lines[2]).RootElement.GetProperty("processes").GetArrayLength());
            Assert.Equal(20, Run("record", "--duration", "1", "--out", path).Code);
            Assert.Equal(3, File.ReadAllLines(path).Length);
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Fact]
    public void 結束代碼都在一個位元組內且不為_1() =>
        Assert.All(Enum.GetValues<ExitCode>(), c => Assert.True((int)c is >= 0 and <= 255 and not 1));
}
