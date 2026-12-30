[assembly: CollectionBehavior(DisableTestParallelization = true)]

internal static class TestLanguage
{
    // 部分測試比對中文訊息；固定語言，才能在英文的電腦與 GitHub 上得到相同結果。
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Use() => RamReady.Core.Lang.Chinese = true;
}
