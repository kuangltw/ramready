using System.Text;
using RamReady.Cli;

// 編碼是整個主控台共用的設定，結束前要還原，否則同一視窗之後的程式可能顯示亂碼。
var encoding = Console.OutputEncoding;
Console.OutputEncoding = new UTF8Encoding(false);
try
{
    using var interrupt = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        // 讓指令正常收尾並輸出已完成的結果。
        e.Cancel = true;
        interrupt.Cancel();
    };
    return App.Run(args, Console.Out, Console.Error, interrupt.Token);
}
finally
{
    Console.OutputEncoding = encoding;
}
