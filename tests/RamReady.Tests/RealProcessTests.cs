using System.Diagnostics;
using RamReady.Core;

namespace RamReady.Tests;

/// <summary>對自己啟動的測試程序做真實回收，不碰其他程序。</summary>
public sealed class RealProcessTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ramready-test").FullName;
    private readonly Process _target;

    public RealProcessTests()
    {
        _target = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "RamReady.TestTarget.exe"), "128")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        Assert.Equal("ready", _target.StandardOutput.ReadLine());
    }

    public void Dispose()
    {
        if (!_target.HasExited)
        {
            _target.StandardInput.WriteLine("exit");
            if (!_target.WaitForExit(5000)) _target.Kill();
        }
        _target.Dispose();
        Directory.Delete(_folder, true);
    }

    [Fact]
    public void 真實回收會縮小工作集_但不減少私有記憶體也不損壞內容()
    {
        using var metrics = new MetricsReader();
        var cooldown = new CooldownStore(Path.Combine(_folder, "cooldown.json"), TimeSpan.FromSeconds(120), TimeProvider.System);
        var reclaimer = new Reclaimer(new ProcessAccess(), metrics, cooldown, (d, t) => t.WaitHandle.WaitOne(d), @"Local\ramready-test-real");
        var request = new ReclaimRequest(_target.Id.ToString(), false, false, TimeSpan.Zero);

        var preview = reclaimer.Run(request, default);
        Assert.Equal("ready", preview.Targets[0].Result);
        Assert.True(preview.Targets[0].WorkingSetBeforeBytes > 128UL << 20);

        var result = reclaimer.Run(request with { Execute = true }, default).Targets[0];
        Assert.Equal("ok", result.Result);
        // 預覽沒有縮減工作集，所以執行前仍大於 128 MiB。
        Assert.True(result.WorkingSetBeforeBytes > 128UL << 20);
        Assert.True(result.WorkingSetAfterBytes < 32UL << 20, $"回收後仍有 {result.WorkingSetAfterBytes}");
        Assert.InRange((double)result.PrivateAfterBytes! / (double)result.PrivateBeforeBytes!, 0.95, 1.05);

        _target.StandardInput.WriteLine("verify");
        Assert.Equal("intact", _target.StandardOutput.ReadLine());
        _target.Refresh();
        Assert.True(_target.WorkingSet64 > 128L << 20, "再次存取後工作集應該長回來");
    }
}
