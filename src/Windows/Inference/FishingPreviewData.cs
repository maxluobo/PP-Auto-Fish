using XXB.Core.Fishing;

namespace XXB.Windows.Inference;

public readonly record struct DetectionBox(int ClassId, double Left, double Top, double Right, double Bottom, float Score,
    bool IsPredicted = false)
{
    public double X => (Left + Right) / 2;
    public double Y => (Top + Bottom) / 2;
}

public readonly record struct FishingDetections(FishingPoint? Fish, FishingPoint? Float, IReadOnlyList<DetectionBox>? Boxes)
{
    public IReadOnlyList<FishCandidate>? FishCandidates { get; init; }
    public FishCandidate? SelectedFish { get; init; }
    /// <summary>水漂两类（正常/失败）在阈值之上的最高分；诊断日志用于区分「没检出」与「分数不够」。</summary>
    public double? FloatScore { get; init; }
    /// <summary>水漂两类在阈值筛选之前的最高原始分（0–1），不管是否达到阈值；没有任何候选时为 null。</summary>
    public double? BestFloatScore { get; init; }
}

public sealed record PatrolMask(byte[] Pixels, int Width, int Left, int Top, int Scale = 1, bool Coastline = false);

public sealed class PatrolPreview
{
    public PatrolMask? Mask { get; set; }
    public List<FishingPoint> Points { get; } = [];
}
