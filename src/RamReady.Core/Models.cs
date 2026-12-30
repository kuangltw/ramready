using System.Text.Json;
using System.Text.Json.Serialization;

namespace RamReady.Core;

/// <summary>
/// 結束代碼必須在 0～255：WSL 只收到低 8 位元，256 會變成 0（成功）。
/// </summary>
public enum ExitCode
{
    Success = 0,
    InvalidArguments = 2,
    InsufficientAvailable = 3,
    InsufficientCommit = 4,
    ElevationRequired = 5,
    TargetNotResolved = 6,
    TargetProtected = 7,
    Busy = 8,
    Timeout = 9,
    Unsupported = 10,
    PartialSuccess = 11,
    InternalError = 20,
}

/// <summary>帶有結束代碼的預期錯誤，由 CLI 統一轉成輸出。</summary>
public sealed class RamReadyException(ExitCode code, string message) : Exception(message)
{
    public ExitCode Code { get; } = code;
}

/// <summary>系統記憶體快照。讀不到的欄位是 null，不以 0 代替。</summary>
public sealed record MemorySample
{
    public double OffsetSec { get; init; }
    public DateTimeOffset Timestamp { get; init; }
    public ulong TotalBytes { get; init; }
    /// <summary>待命、閒置、歸零三種清單的總和（MEMORYSTATUSEX 定義）。</summary>
    public ulong AvailableBytes { get; init; }
    public uint LoadPercent { get; init; }
    public ulong CommitBytes { get; init; }
    public ulong CommitLimitBytes { get; init; }
    public ulong PagedPoolBytes { get; init; }
    public ulong NonpagedPoolBytes { get; init; }
    public ulong? StandbyBytes { get; init; }
    public ulong? ModifiedBytes { get; init; }
    public ulong? FreeZeroBytes { get; init; }
    public ulong? CompressionBytes { get; init; }
    public double? PageFileUsagePercent { get; init; }
    /// <summary>以下速率為「與上一次取樣之間」的平均值。</summary>
    public double? PageReadsPerSec { get; init; }
    public double? PagesInputPerSec { get; init; }
    public double? TransitionFaultsPerSec { get; init; }
    public double? DiskReadBytesPerSec { get; init; }
    public double? DiskWriteBytesPerSec { get; init; }
    public IReadOnlyList<ProcessSample>? Processes { get; init; }
}

public sealed record ProcessSample(int Pid, string Name, long WorkingSetBytes, long PrivateBytes);

public sealed record TargetResult
{
    public required int Pid { get; init; }
    public required string Name { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    /// <summary>ready（預覽可執行）、ok、protected、excluded、accessDenied、exited、cooldown、failed、skipped。</summary>
    public required string Result { get; init; }
    public bool Foreground { get; init; }
    public ulong? WorkingSetBeforeBytes { get; init; }
    public ulong? WorkingSetAfterBytes { get; init; }
    public ulong? PrivateBeforeBytes { get; init; }
    public ulong? PrivateAfterBytes { get; init; }
    public int? Win32Error { get; init; }
}

/// <summary>最後一次取樣減去執行前的差值；刻意不提供單一的「已釋放」數字。</summary>
public sealed record ReclaimDelta(double OffsetSec, long AvailableBytes, long? StandbyBytes, long? ModifiedBytes, long CommitBytes, long? CompressionBytes);

/// <summary>
/// 各結果的程序數與工作集合計。工作集包含程序間共用的頁面，加總會重複計算，只能當作上限。
/// </summary>
public sealed record ReclaimSummary(IReadOnlyDictionary<string, ResultTotal> Results);

public sealed record ResultTotal(int Processes, ulong WorkingSetBytes);

public sealed record ErrorInfo(string Code, string Message);

public sealed record OsInfo(string Build);

public sealed record CheckInfo(ulong? MinAvailableBytes, bool? AvailableOk, ulong? MinCommitHeadroomBytes, ulong CommitHeadroomBytes, bool? CommitOk);

/// <summary>
/// 所有指令共用的輸出外層；同一主版號只增加欄位。
/// 不適用的欄位直接省略，減少 AI 代理讀取的內容；samples 內的 null 則表示讀不到。
/// </summary>
public sealed record Envelope
{
    public string SchemaVersion { get; init; } = "1.0";
    public required string Command { get; init; }
    public required string Status { get; init; }
    public required int ExitCode { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public required OsInfo Os { get; init; }
    public bool Elevated { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Mechanism { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? DryRun { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CheckInfo? Check { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PrepareInfo? Prepare { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReclaimSummary? Summary { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TargetResult>? Targets { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? DurationMs { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ReclaimDelta>? Deltas { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<MemorySample>? Samples { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OutputFile { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ErrorInfo? Error { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = false)]
[JsonSerializable(typeof(Envelope))]
[JsonSerializable(typeof(MemorySample))]
[JsonSerializable(typeof(Dictionary<string, DateTimeOffset>))]
public sealed partial class RamReadyJson : JsonSerializerContext
{
    /// <summary>中文不跳脫，方便直接閱讀；輸出只進終端與檔案，不嵌入 HTML。</summary>
    public static RamReadyJson Readable { get; } = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });
}
