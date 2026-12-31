using System.Text.Json;
using RamReady.Cli;
using RamReady.Core;

namespace RamReady.Tests;

public class HookTests
{
    private static string Input(string command) => JsonSerializer.Serialize(new { tool_name = "Bash", tool_input = new { command } });

    private static JsonElement? Respond(string raw, uint load, string mode = "enforce", bool recent = false, ulong commit = 50, string[]? extra = null)
    {
        var settings = new Settings { HookMode = mode, HookCommands = extra ?? [] };
        var reply = Hook.Respond(raw, settings, () => (new MemorySample { LoadPercent = load, CommitBytes = commit, CommitLimitBytes = 100 }, recent));
        return reply is null ? null : JsonDocument.Parse(reply).RootElement.GetProperty("hookSpecificOutput");
    }

    [Theory]
    [InlineData("dotnet test")]
    [InlineData("cd app && npm run build")]
    [InlineData("CI=1 npx vitest run")]
    [InlineData("python -m pytest -q")]
    [InlineData("uv run pytest")]
    [InlineData("./gradlew clean build")]
    [InlineData("\"C:/tools/MSBuild.exe\" app.sln")]
    [InlineData("docker compose up -d")]
    [InlineData("git pull\ncargo test")]
    [InlineData("dotnet.exe test")]
    [InlineData("npm.cmd run build")]
    [InlineData("npm --prefix app run build")]
    [InlineData("python.exe -m pytest")]
    [InlineData("docker compose -f a.yml up -d")]
    [InlineData("./mvnw -q test")]
    [InlineData("gradlew.bat :app:test")]
    [InlineData("yarn jest")]
    [InlineData("& \"C:/Program Files/VS/MSBuild.exe\" app.sln")]
    [InlineData("bash -lc \"cd app && npm test\"")]
    [InlineData("powershell -NoProfile -Command 'dotnet test'")]
    [InlineData("NAME=\"a b\" npm test")]
    [InlineData("ramready prepare; dotnet test")]
    [InlineData("ramready prepare || dotnet test")]
    [InlineData("cmd /c \"npm test\"")]
    [InlineData("cat > a.txt <<EOF\nnote\nEOF\nnpm test")]
    [InlineData("cat <<EOF && npm test\nnote\nEOF")]
    public void 認得吃記憶體的指令(string command) => Assert.True(Hook.IsHeavy(command, []));

    [Theory]
    [InlineData("git status")]
    [InlineData("grep -rn pytest .")]
    [InlineData("cat docs/dotnet-test.md")]
    [InlineData("npm install")]
    [InlineData("git add tests/pytest.ini")]
    [InlineData("ramready prepare && dotnet test")]
    [InlineData("ramready.exe prepare && npm test")]
    [InlineData("\"C:/my tools/ramready.exe\" prepare --max-load 70 && npm test")]
    [InlineData("ramready prepare; if ($LASTEXITCODE -eq 0) { dotnet test }")]
    [InlineData("git commit -m \"dotnet test passes\"")]
    [InlineData("git commit -m \"fix\n\nnpm test passes\"")]
    [InlineData("rg \"npm run build\" docs")]
    [InlineData("grep 'pytest' .")]
    [InlineData("echo \"a; dotnet test\"")]
    [InlineData("docker ps")]
    [InlineData("grep -c \"npm test\" a.log")]
    [InlineData("ramready prepare 2>&1 && dotnet test")]
    [InlineData("ramready prepare || exit 1; dotnet test")]
    [InlineData("./gradlew --stop\ngit add build")]
    [InlineData("git commit -F - <<'EOF'\nnpm test passes\nEOF")]
    [InlineData("git commit -m \"$(cat <<'EOF'\nsay \"hi\"\n\nnpm test passes\nEOF\n)\"")]
    [InlineData("dotnet --version")]
    public void 其他指令不檢查(string command) => Assert.False(Hook.IsHeavy(command, []));

    [Fact]
    public void 可用設定加入自己的指令()
    {
        Assert.False(Hook.IsHeavy("bash tools/simulate.sh", []));
        Assert.True(Hook.IsHeavy("bash tools/simulate.sh", ["SIMULATE.sh"]));
        Assert.False(Hook.IsHeavy("ramready prepare && bash tools/simulate.sh", ["simulate.sh"]));
    }

    [Fact]
    public void 強制時擋下並說明下一步()
    {
        Assert.Null(Respond(Input("dotnet test"), 79));
        var reply = Respond(Input("dotnet test"), 80)!.Value;
        Assert.Equal("PreToolUse", reply.GetProperty("hookEventName").GetString());
        Assert.Equal("deny", reply.GetProperty("permissionDecision").GetString());
        Assert.Contains("ramready prepare", reply.GetProperty("permissionDecisionReason").GetString());
    }

    [Fact]
    public void 剛回收過仍太滿時繼續擋但不要求再回收()
    {
        var reply = Respond(Input("dotnet test"), 90, recent: true)!.Value;
        Assert.Equal("deny", reply.GetProperty("permissionDecision").GetString());
        Assert.DoesNotContain("ramready prepare", reply.GetProperty("permissionDecisionReason").GetString());
        Assert.Null(Respond(Input("dotnet test"), 70, recent: true));
    }

    [Fact]
    public void 認可記憶體用盡時即使使用率不高也擋下()
    {
        var reply = Respond(Input("dotnet test"), 40, commit: 95)!.Value;
        Assert.DoesNotContain("ramready prepare", reply.GetProperty("permissionDecisionReason").GetString());
    }

    [Fact]
    public void 只提醒時不擋也不替使用者核准()
    {
        var reply = Respond(Input("dotnet test"), 90, "remind")!.Value;
        Assert.False(reply.TryGetProperty("permissionDecision", out _));
        var text = reply.GetProperty("additionalContext").GetString()!;
        Assert.Contains("ramready prepare", text);
        Assert.DoesNotContain(Lang.T("original command", "原本的指令"), text);
    }

    [Fact]
    public void 剛回收過時的提醒不會叫代理重新執行()
    {
        var text = Respond(Input("dotnet test"), 90, "remind", recent: true)!.Value.GetProperty("additionalContext").GetString()!;
        Assert.DoesNotContain("ramready prepare", text);
        Assert.DoesNotContain(Lang.T("try again", "再試"), text);
    }

    [Fact]
    public void 關閉或不相關時不讀取記憶體()
    {
        static (MemorySample, bool) Fail() => throw new InvalidOperationException();
        Assert.Null(Hook.Respond(Input("dotnet test"), new Settings { HookMode = "off" }, Fail));
        Assert.Null(Hook.Respond(Input("git status"), new Settings(), Fail));
        foreach (var raw in new[] { "{}", "[]", """{"tool_input":{"file_path":"a"}}""", """{"tool_input":{"command":["dotnet","test"]}}""" })
            Assert.Null(Hook.Respond(raw, new Settings(), Fail));
    }

    // 代理工具把結束代碼 2 當成擋下；出錯時若回傳 2，所有指令都會被擋。
    [Fact]
    public void 出錯時回傳_1_而且沒有輸出()
    {
        var folder = Directory.CreateTempSubdirectory("ramready-test").FullName;
        var missing = Path.Combine(folder, "none.json");
        var invalid = Path.Combine(folder, "config.json");
        File.WriteAllText(invalid, "{\"hookMode\": \"on\"}");
        foreach (var (options, input, settings) in new (string[], TextReader?, string)[]
        {
            ([], new StringReader("{"), missing), (["--x"], new StringReader("{}"), missing), ([], null, missing), ([], new StringReader(Input("git status")), invalid),
        })
        {
            var output = new StringWriter();
            var errors = new StringWriter();
            Assert.Equal(1, Hook.Run(options, input, output, errors, settings));
            Assert.Empty(output.ToString());
            Assert.NotEmpty(errors.ToString());
        }
        Directory.Delete(folder, true);
    }

    [Fact]
    public void 很長的指令不會拖慢()
    {
        foreach (var part in new[] { "a=b ", "/", "; a/", " ", "\n", "(", "gradle a ", "docker -a ", "\"", "\\\"", "'", "npm --a b ", "<<a\n", "bash -a b " }) 
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Hook.IsHeavy(string.Concat(Enumerable.Repeat(part, 5000)), []);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"{part} {clock.Elapsed}");
        }
    }
}
