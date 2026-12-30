// 整合測試專用的回收對象：配置並寫滿記憶體，回收後再驗證內容沒有損壞。
var megabytes = int.Parse(args[0]);
var data = new byte[megabytes * 1024 * 1024];
for (var i = 0; i < data.Length; i += 4096) data[i] = (byte)(i / 4096 % 251);

Console.WriteLine("ready");
while (Console.ReadLine() is { } line && line != "exit")
{
    var intact = true;
    for (var i = 0; i < data.Length; i += 4096) intact &= data[i] == (byte)(i / 4096 % 251);
    Console.WriteLine(intact ? "intact" : "corrupt");
}
