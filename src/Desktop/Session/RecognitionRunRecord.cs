using System.Text.Json.Serialization;

namespace XXB.Desktop.Session;

/// <summary>一次获取识别运行的统计记录，按运行次数持久化到本地，供事后按次回看。</summary>
internal sealed record RecognitionRunRecord(
    int RunNumber,
    DateTime StartedAt,
    DateTime EndedAt,
    Dictionary<string, int> Counts,
    int ShimmerCount)
{
    [JsonIgnore]
    public int TotalCount => Counts.Values.Sum();

    [JsonIgnore]
    public string DurationText => (EndedAt - StartedAt).ToString(@"h\:mm\:ss");

    [JsonIgnore]
    public string Label => $"第 {RunNumber} 次 · {StartedAt:MM-dd HH:mm} · {TotalCount} 条 · {DurationText}";
}
