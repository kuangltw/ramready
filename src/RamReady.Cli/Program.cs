using System.Text;
using RamReady.Cli;

Console.OutputEncoding = new UTF8Encoding(false);
using var interrupt = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    // 讓指令正常收尾並輸出已完成的結果。
    e.Cancel = true;
    interrupt.Cancel();
};
return App.Run(args, Console.Out, Console.Error, interrupt.Token);
