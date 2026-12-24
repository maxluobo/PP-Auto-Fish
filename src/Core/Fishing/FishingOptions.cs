using XXB.Core.Abstractions;

namespace XXB.Core.Fishing;

public sealed record FishingOptions
{
    public const int MinimumBiteCaptureIntervalMilliseconds = 5;
    public const int MaximumBiteCaptureIntervalMilliseconds = 100;
    public const int DefaultBiteCaptureIntervalMilliseconds = 20;
    public const int DefaultFishSchoolMinimumCount = 3;
    public const int DefaultFishSchoolCenterDistancePixels = 150;
    /// <summary>水漂检测框边缘到鱼框的到位距离（px）。</summary>
    public const int DefaultCastArrival = 30;

    public int LeftStart { get; init; } = 20;
    public int LeftEnd { get; init; } = 40;
    public int RightStart { get; init; } = 60;
    public int RightEnd { get; init; } = 80;
    public double RangeDwell { get; init; } = 0.15;
    /// <summary>按左键后等落点圈出现的最长时间（秒）。正常出圈历史全部 ≤0.46s（个别慢帧到 0.65/0.83s），
    /// 取 0.7 秒：没圈时（误收杆动画等）少空等，又能覆盖慢帧的真圈。</summary>
    public const double DefaultFloatTimeout = 0.7;
    public double FloatTimeout { get; init; } = DefaultFloatTimeout;
    public double BiteTimeout { get; init; } = 12;
    public int BiteCaptureIntervalMilliseconds { get; init; } = DefaultBiteCaptureIntervalMilliseconds;
    public int FishSchoolMinimumCount { get; init; } = DefaultFishSchoolMinimumCount;
    public int FishSchoolCenterDistancePixels { get; init; } = DefaultFishSchoolCenterDistancePixels;
    public double MouseScaleX { get; init; } = 3.22;
    public double MouseScaleY { get; init; } = 4.60;
    public const int DefaultForwardMilliseconds = 600;
    public int ForwardMilliseconds { get; init; } = DefaultForwardMilliseconds;
    /// <summary>抛竿连续失败多少次后执行凑近重抛。</summary>
    public int CastRetryLimit { get; init; } = 2;
    /// <summary>凑近重抛时 W 的按住时长（ms）。</summary>
    public int ApproachForwardMilliseconds { get; init; } = 500;
    public int FloatThreshold { get; init; } = 50;
    public int AlternateFloatThreshold { get; init; } = 50;
    public int LineTurn { get; init; } = 150;
    public CastMotionOptions CastMotion { get; init; } = new();
    public FindFishOptions Find { get; init; } = new();
    public StaminaVisionOptions StaminaVision { get; init; } = new();
    public WhiteLineOptions WhiteLine { get; init; } = new();
    public PatrolMethod PatrolMethod { get; init; }
    public CoastlineOptions Coastline { get; init; } = new();
    public ReelVisionOptions ReelVision { get; init; } = new();
    public bool AutoPatrol { get; init; } = true;
    /// <summary>寻路移动时按住左 Shift 奔跑；仅在 AutoPatrol 生效且方向键真的在按时按下。</summary>
    public bool Sprint { get; init; } = true;
    public bool AutoFind { get; init; } = true;
    public bool Cast { get; init; } = true;
    /// <summary>抛竿到位时优先瞄准鱼头；鱼头识别失败时回退到鱼框中心。</summary>
    public bool FishHeadCast { get; init; } = true;
    public bool Reel { get; init; } = true;
    public bool Stamina { get; init; } = true;
    /// <summary>识别统计：钓鱼运行时统计识别结果。开关只是偏好项，实际启停跟随钓鱼模块。</summary>
    public bool Recognition { get; init; } = true;
    /// <summary>每天 05:59:50 循环搜索月卡、季卡或奖励跳过提示，命中后按 Esc 关闭并结束搜图。</summary>
    public bool MonthlyCard { get; init; }
public bool FootprintClaimEnabled { get; init; }
    public TimeOnly FootprintClaimTime { get; init; } = new(5, 30);
    /// <summary>目标鱼数量：本次运行钓获达到该数量后自动停止；0 表示不限制。</summary>
    public int TargetFishCount { get; init; }
}

public sealed record CastMotionOptions(int DragSpeed = 1200, int Arrival = FishingOptions.DefaultCastArrival,
    bool ClosedLoop = true);

public sealed record FindFishOptions(int WaitSeconds = 0, int OverlapThreshold = 45, int TurnSpeed = 1400)
{
    public const int DefaultSightingWindowMilliseconds = 800;
    public const int DefaultSightingHitPercent = 50;
    /// <summary>寻路时找鱼的区域：左右拉满全屏宽，纵向保持中段条带。</summary>
    public WindowRegion PatrolRegion { get; init; } = new(0, 150, WindowRegion.ReferenceWidth, 469);
    public WindowRegion GeneralRegion { get; init; } = WindowRegion.Full;
    /// <summary>巡线停手判据的观察窗口（ms）。</summary>
    public int SightingWindowMilliseconds { get; init; } = DefaultSightingWindowMilliseconds;
    /// <summary>巡线停手所需的窗口命中率（%）。不要求连续命中。</summary>
    public int SightingHitPercent { get; init; } = DefaultSightingHitPercent;

    public WindowRegion Region(bool patrolling) => patrolling ? PatrolRegion : GeneralRegion;
}

public sealed record StaminaVisionOptions
{
    public WindowRegion Region { get; init; } = new(1528, 833, 27, 46);
    /// <summary>周期体力检测间隔（秒）。</summary>
    public int MonitoringSeconds { get; init; } = 3;
}

public sealed record ReelVisionOptions(int BiteThreshold = 80, int LineSegments = 12, int LooseSegments = 3, int SegmentPixels = 20)
{
    public const int MinimumRedLineClickTimingMilliseconds = 10;
    public const int MaximumRedLineClickTimingMilliseconds = 1000;
    public const int MinimumRedLineHue = 0;
    public const int MaximumRedLineHue = 179;
    public const int DefaultRedLineHueHighStart = 150;
    public const int DefaultRedLineHueLowEnd = 8;
    // 鱼线必然是斜的：实测真线 |dy/dx| 落在 0.30–0.53，水面/沙滩横向边界 0.00–0.02，
    // 竖向边框线 dx≈0。取 0.15–1.5 既能滤掉横竖干扰，又给弧顶段留出余量。
    public const double MinimumRedLineSlope = 0.15;
    public const double MaximumRedLineSlope = 1.5;

    public int RedLineThicknessThreshold { get; init; } = 8;
    public int RedLineClickCount { get; init; } = 1;
    public int RedLineClickHoldMilliseconds { get; init; } = 50;
    public int RedLineClickIntervalMilliseconds { get; init; } = 60;
    public int RedLineHueHighStart { get; init; } = DefaultRedLineHueHighStart;
    public int RedLineHueLowEnd { get; init; } = DefaultRedLineHueLowEnd;
    public WindowRegion BiteRegion { get; init; } = WindowRegion.Full;
    public WindowRegion TensionRegion { get; init; } = new(400, 300, 1380, 350);
    public WindowRegion NewCatchDialogueRegion { get; init; } = new(1328, 780, 120, 100);
    /// <summary>月卡和季卡图标共用搜索范围：整幅宽度，纵向 580–700。</summary>
    public WindowRegion MonthCardRegion { get; init; } = new(0, 580, WindowRegion.ReferenceWidth, 120);
    public Dictionary<FishingImageSlot, ImageSearchOptions>? ImageSearches { get; init; }

    public ImageSearchOptions ImageSearch(FishingImageSlot slot)
    {
        var options = ImageSearches?.GetValueOrDefault(slot) ?? new();
        return slot == FishingImageSlot.Bite ? options with { Similarity = BiteThreshold } : options;
    }
}
