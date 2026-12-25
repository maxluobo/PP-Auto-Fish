namespace XXB.Core.Fishing;

using XXB.Core.Abstractions;

public enum FishingStage { Search, Align, Cast, Drag, Bite, Reel }
public enum FishingTransitionReason
{
    FishLocated, FishLost, CastDisabled, CastAligned, FloatLocated, FloatTimeout, FloatLost, FloatMisplaced,
    DragUnverified, DragAligned, DragLimit, DragFishLost, DragFishLostTimeout,
    BiteDetected, BiteTimeout, NewCatch, ToolVisible, ReelTimeout, ApproachNeeded, TabRecast, CastUnreachable,
    AlignStuck
}

public readonly record struct FishingTransition(FishingTransitionReason Reason, TimeSpan StageElapsed, string? Evidence = null);
public enum ActionKind { Move, Forward, PressLeft, ReleaseLeft, ClickLeft, ClickNewCatchRegion }
public readonly record struct FishingAction(ActionKind Kind, int X = 0, int Y = 0, bool ReelOnly = false,
    int DelayAfterMoveMilliseconds = 0);
public readonly record struct FishingPoint(double X, double Y, int ClassId);
public readonly record struct FishingFrame(FishingPoint? Fish, FishingPoint? Float, bool Bite,
    bool Tool, bool RedLine, bool LowStamina = false, bool NewCatch = false, string? NewCatchCue = null,
    bool ShimmerSearchComplete = true, bool ShimmerDetected = false)
{
    public FishCandidate? FishTarget { get; init; }
    /// <summary>咬钩图标模板匹配的最高分（0–1），仅诊断日志使用；未做匹配时为 null。</summary>
    public double? BiteScore { get; init; }
    /// <summary>本帧抓取时刻（与 Tick 的 now 同一时钟）；仅对齐阶段用于判断画面是否已包含上次转向的效果，null 表示未知、不做等待。</summary>
    public TimeSpan? CapturedAt { get; init; }
}

public sealed class FishingCycle(FishingOptions? settings = null)
{
    /// <summary>进入调整视角、以及开始寻路前的视角下压量（鼠标单位，按 MouseScaleY 缩放前）。</summary>
    public const int InitialDown = 750;
    private const int LostGraceMilliseconds = 1000;
    /// <summary>拖漂中水漂丢失的宽限：实测丢失后几乎不会恢复，缩短等待，按一次失败的抛竿重试。</summary>
    private const int FloatLostGraceMilliseconds = 450;
    /// <summary>对齐转向后到相机响应的等待：捕获时间早于「上次转向时刻 + 该延迟」的画面不用于决策，避免按滞后画面重复推杆。</summary>
    public const int AlignSettleMilliseconds = 180;
    /// <summary>
    /// 对齐转向的目标闭环增益：一步朝目标消除偏移的 85%（接近一步到位）。实际镜头响应由每步实测自适应估计，
    /// 不再按“最坏 1.6 像素/鼠标计数”的保守值限幅——那样屏心附近正常响应只有约 0.4 像素/计数，一步只挪 10% 不到，太慢。
    /// </summary>
    private const double AlignGain = 0.85;
    /// <summary>
    /// 屏幕中心处「鼠标计数 → 鱼屏幕位移」的初始估计（像素/计数），首次转向后按实测更新。
    /// 实测：鱼靠近屏心约 0.37–0.49，贴画面边缘（偏 500px 以上）约 1.1–1.5。
    /// </summary>
    private const double AlignInitialCenterResponse = 0.4;
    /// <summary>透视放大因子：响应 ≈ 中心响应 × (1 + (偏离屏心像素/f)²)，f 由实测拟合（偏 535px 时约 3.8 倍）。</summary>
    private const double AlignFovPixels = 350;
    private const double AlignMinCenterResponse = 0.12;
    private const double AlignMaxCenterResponse = 1.5;
    /// <summary>屏幕参考中心 X（1920 参考坐标的 50%）。</summary>
    private const double AlignScreenCenterX = 960;
    /// <summary>
    /// 单次对齐（一次 Align 停留）的最长时间：超过就放弃这条鱼回找鱼。
    /// 正常对齐 99% 在 12 秒内完成（本轮 171 次对齐里除两次卡死外最长 11.4 秒，卡死的两次分别 164 秒、247 秒）。
    /// </summary>
    private const int AlignStuckMilliseconds = 15000;
    /// <summary>
    /// 按 W 前要求鱼落在屏心 ±该百分比的窗口内：按 W 后玩家会转向镜头正前方（屏幕正中），
    /// 鱼不在屏心附近时落点圈会刷在镜头中心而不是鱼的位置，得拖很远（实测偏移 400px 以上基本必丢圈）。
    /// </summary>
    private const int CenterTolerancePercent = 5;
    /// <summary>紧贴左右画面边缘这个百分比内的鱼检出视为贴边残影，不参与确认目标。</summary>
    private const int EdgeExcludePercent = 6;
    /// <summary>同一次尝试里水漂丢失的次数上限：第 1 次保留对齐重抛、第 2 次凑近重抛、第 3 次放弃回找鱼。</summary>
    private const int FloatLostStrikeLimit = 3;
    /// <summary>同一次尝试里「凑近」的次数上限（重新面向鱼并按 W 靠近）：用完仍抛不到，判定鱼在出钩距离外，放弃这条鱼。</summary>
    private const int ApproachRoundLimit = 2;
    /// <summary>拖漂移动次数上限。</summary>
    private const int DragMoveLimit = 50;
    /// <summary>连续多少次拖漂移动没能把到鱼框边缘的距离再缩短 DragProgressPixels，判定落点到了距离上限、鱼够不到。</summary>
    private const int DragStallMoveLimit = 20;
    private const double DragProgressPixels = 5;
    /// <summary>拖漂中鱼消失后的监测窗口：窗口内鱼重新出现就继续拖漂，超时才放弃本次抛竿。</summary>
    private const int DragLostMonitorMilliseconds = 1500;
    /// <summary>鱼消失时按「最后位置到水漂的距离」放行的倍数：小于 1.5 倍到位阈值即松手等咬钩。</summary>
    private const double DragLostReleaseFactor = 1.5;
    /// <summary>确认目标所需的观察跨度；低帧率下也能凑齐样本，替代原先「≥5 帧」的绝对帧数门槛。</summary>
    public const int ConfirmSpanMilliseconds = 200;
    /// <summary>巡线停手窗口与命中率的合法范围，供参数页复用。</summary>
    public const int MinimumSightingWindowMilliseconds = 200;
    public const int MaximumSightingWindowMilliseconds = 5000;
    public const int MinimumSightingHitPercent = 5;
    private readonly FishingOptions options = settings ?? new();
    private readonly CastMotionOptions cast = settings?.CastMotion ?? new();
    private readonly int sightingWindowMilliseconds = Math.Clamp(
        (settings?.Find ?? new()).SightingWindowMilliseconds,
        MinimumSightingWindowMilliseconds, MaximumSightingWindowMilliseconds);
    private readonly int sightingHitPercent = Math.Clamp(
        (settings?.Find ?? new()).SightingHitPercent, MinimumSightingHitPercent, 100);
    private readonly Queue<(TimeSpan Time, bool Seen, double X, double Y)> detections = new();
    private TimeSpan entered;
    private TimeSpan? readySince;
    private TimeSpan? fishLostSince;
    private TimeSpan? floatLostSince;
    private TimeSpan lastTick;
    private TimeSpan? lastAlignMoveAt;
    // 对齐转向的实测响应估计：上一拍转向的起点鱼位置与发出的鼠标计数，下一张新帧到了用它校准响应。
    private double alignCenterResponse = AlignInitialCenterResponse;
    private bool alignMovePending;
    private double alignMoveFromX;
    private int alignMoveCounts;
    private int floatLostStrikes;
    private int approachRounds;
    private double dragBestEdge = double.PositiveInfinity;
    private int dragStallMoves;
    private FishCandidate? lastDragTarget;
    private int castRetries;
    private int dragLimitStrikes;
    private bool approachPending;
    private double moveSeconds = .2;
    private bool centerAligned;
    private int moves;
    public FishingStage Stage { get; private set; }
    public FishingTransition? LastTransition { get; private set; }
    public bool IsDragArrivalPending => Stage == FishingStage.Drag && readySince.HasValue;
    /// <summary>Align 阶段是否已完成首次居中（只读，供日志诊断）。</summary>
    public bool IsCentered => centerAligned;
    /// <summary>Align 阶段到位停留的起算点，未到位时为 null（只读，供日志诊断）。</summary>
    public TimeSpan? AlignmentReadySince => readySince;
    /// <summary>Search 阶段 1 秒滑动窗口内的采样帧数（只读，供日志诊断）。</summary>
    public int SearchWindowSamples => detections.Count;
    /// <summary>Search 阶段 1 秒滑动窗口内检出目标的帧数（只读，供日志诊断）。</summary>
    public int SearchWindowHits => detections.Count(sample => sample.Seen);
    /// <summary>1 秒窗口内命中点的最大偏移（px，只读，供日志诊断）。</summary>
    public double SearchHitSpread
    {
        get
        {
            var hits = detections.Where(sample => sample.Seen).ToList();
            if (hits.Count < 2)
                return 0;
            return Math.Max(hits.Max(sample => sample.X) - hits.Min(sample => sample.X),
                hits.Max(sample => sample.Y) - hits.Min(sample => sample.Y));
        }
    }

    /// <summary>1 秒窗口内最早样本到当前的跨度（只读，供日志诊断）。</summary>
    public TimeSpan SearchWindowSpan(TimeSpan now) =>
        detections.Count == 0 ? TimeSpan.Zero : now - detections.Peek().Time;

    /// <summary>
    /// 寻路中是否已"看到鱼"：最近 N 毫秒窗口内命中率达标，不要求连续命中。
    /// N 与命中率来自参数页「停巡线窗口 / 停巡线命中率」。窗口滑出后自动恢复巡线；
    /// 样本不足 2 帧时不停，避免单帧误检。
    /// </summary>
    public bool HasRecentFishHit(TimeSpan now)
    {
        var (samples, hits) = SightingWindowCounts(now);
        return samples >= 2 && hits * 100 >= samples * sightingHitPercent;
    }

    /// <summary>停巡线判据所用窗口内的样本数与命中数（只读，供日志诊断）。</summary>
    public (int Samples, int Hits) SightingWindowCounts(TimeSpan now)
    {
        var samples = 0;
        var hits = 0;
        var window = TimeSpan.FromMilliseconds(sightingWindowMilliseconds);
        foreach (var sample in detections)
        {
            if (now - sample.Time > window)
                continue;

            samples++;
            if (sample.Seen)
                hits++;
        }

        return (samples, hits);
    }

    /// <summary>
    /// 是否已确认目标：观察跨度 ≥200ms、≥2 帧命中、命中率 ≥50%。
    /// 时间制判据在 3Hz 低帧率下同样成立，原先「≥5 帧」在低帧率下永远凑不齐。
    /// 不再限制命中点跳动：鱼本来就在游、巡线时视角也在转，跳动限制会让确认一直卡住。
    /// </summary>
    public bool IsFishConfirmed(TimeSpan now)
    {
        var samples = 0;
        var hits = 0;
        var firstSample = now;

        foreach (var sample in detections)
        {
            if (now - sample.Time > TimeSpan.FromSeconds(1))
                continue;

            if (samples++ == 0)
                firstSample = sample.Time;
            if (!sample.Seen)
                continue;

            hits++;
        }

        return samples >= 2 &&
            now - firstSample >= TimeSpan.FromMilliseconds(ConfirmSpanMilliseconds) &&
            hits >= 3 &&
            hits * 2 >= samples;
    }

    /// <summary>贴左右画面边缘的检出多半是只露半条的残影，不当作看到鱼（也不参与确认）。</summary>
    private static bool IsOffEdge(FishingPoint fish) =>
        fish.X < WindowRegion.ReferenceWidth * EdgeExcludePercent / 100d ||
        fish.X > WindowRegion.ReferenceWidth * (100 - EdgeExcludePercent) / 100d;

    public bool IsAtDragArrival(FishingPoint target, FishingPoint? bobber)
        => IsAtDragArrival(new FishCandidate(target, 0, 0, 0), bobber);

    public bool IsAtDragArrival(FishCandidate target, FishingPoint? bobber)
    {
        if (!cast.ClosedLoop || bobber is not { ClassId: 1 } current)
            return false;
        return EdgeDistance(target, current) <= cast.Arrival;
    }

    /// <summary>检测框边缘到水漂的距离（框外距离，框内记 0）。</summary>
    private static double EdgeDistance(FishCandidate target, FishingPoint bobber)
    {
        var dx = Math.Max(Math.Abs(bobber.X - target.Point.X) - target.Width / 2, 0);
        var dy = Math.Max(Math.Abs(bobber.Y - target.Point.Y) - target.Height / 2, 0);
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>
    /// 鱼消失后，用「最后出现的位置」判断还能不能救：距离小于 1.5 倍到位阈值就松手等咬钩。
    /// 与到位判定同一套度量（检测框边缘距离），阈值放宽以吸收鱼消失前最后几帧的移动。
    /// </summary>
    private bool WithinDragLostReach(FishCandidate last, FishingPoint bobber) =>
        EdgeDistance(last, bobber) < cast.Arrival * DragLostReleaseFactor;

    private static (double X, double Y) DragOffset(FishingPoint target, FishingPoint bobber) =>
        (target.X + 30 - bobber.X, target.Y - 30 - bobber.Y);

    public FishingAction[] Tick(FishingFrame frame, TimeSpan now)
    {
        LastTransition = null;
        if (now > lastTick)
            moveSeconds = Math.Clamp((now - lastTick).TotalSeconds, .01, .2);
        lastTick = now;
        switch (Stage)
        {
            case FishingStage.Search:
                if (options.Reel && frame.Bite)
                {
                    Enter(FishingStage.Reel, now, FishingTransitionReason.BiteDetected);
                    return [new(ActionKind.PressLeft, ReelOnly: true)];
                }
                if (!options.AutoFind)
                    return [];
                var fishSeen = frame.Fish is { } seenFish && !IsOffEdge(seenFish);
                detections.Enqueue((now, fishSeen,
                    frame.Fish?.X ?? double.NaN, frame.Fish?.Y ?? double.NaN));
                while (detections.Count > 0 && now - detections.Peek().Time > TimeSpan.FromSeconds(1))
                    detections.Dequeue();
                if (fishSeen && IsFishConfirmed(now))
                {
                    // 确认鱼只切阶段，不再附带下压移动；下压只留给寻路开始时那一次。
                    Enter(FishingStage.Align, now, FishingTransitionReason.FishLocated);
                    return [];
                }
                return [];

            case FishingStage.Align:
                if (now - entered >= TimeSpan.FromMilliseconds(AlignStuckMilliseconds))
                {
                    // 卡死保护：对齐迟迟对不上（典型是画面里几条鱼轮流出现、镜头在它们之间来回甩），
                    // 不能无限原地转向，放弃这条鱼回找鱼（主循环会静默 3 秒让巡逻走开）。
                    Enter(FishingStage.Search, now, FishingTransitionReason.AlignStuck);
                    return [];
                }
                if (frame.Fish is not { } fish)
                {
                    if (LostFor(ref fishLostSince, now, LostGraceMilliseconds))
                        Enter(FishingStage.Search, now, FishingTransitionReason.FishLost);
                    return [];
                }
                fishLostSince = null;
                // 相机对鼠标转向有响应延迟：判断用的帧若是在上次转向后不足 AlignSettleMilliseconds 时抓的，
                // 画面还没反映那次转向，先等新画面，不重复推杆。
                if (frame.CapturedAt is { } capturedAt && lastAlignMoveAt is { } lastMove &&
                    capturedAt < lastMove + TimeSpan.FromMilliseconds(AlignSettleMilliseconds))
                    return [];
                // 这张新画面已经反映了上一次转向：用实际位移校准镜头响应估计。
                MeasurePendingAlignMove(fish);
                if (!centerAligned)
                {
                    // 先把鱼收到屏心 ±CenterTolerancePercent 再按 W：W 会把玩家转向镜头正前方（屏幕正中），
                    // 鱼离屏心越远，落点圈刷出的位置离鱼越远。
                    var low = (50 - CenterTolerancePercent) * 19.2;
                    var high = (50 + CenterTolerancePercent) * 19.2;
                    if (fish.X < low || fish.X > high)
                        return [AlignMove(fish.X - (low + high) / 2, fish.X, now)];
                    centerAligned = true;
                    // 抛竿连续失败后的凑近：W 时长从默认的短按换成 200ms，走得更远。
                    if (approachPending)
                    {
                        approachPending = false;
                        return [new(ActionKind.Forward, Math.Max(1, options.ApproachForwardMilliseconds))];
                    }
                    return [new(ActionKind.Forward)];
                }
                var position = fish.X / 19.2;
                if (!(position >= options.LeftStart && position <= options.LeftEnd ||
                      position >= options.RightStart && position <= options.RightEnd))
                {
                    readySince = null;
                    // 单调瞄向左带中心（不按鱼在屏心哪一侧换边）：从屏心附近翻边追带会在 50% 处形成来回振荡。
                    return [AlignMove(fish.X - (options.LeftStart + options.LeftEnd) * 9.6, fish.X, now)];
                }
                if (!options.Cast)
                {
                    Enter(FishingStage.Search, now, FishingTransitionReason.CastDisabled);
                    return [];
                }
                readySince ??= now;
                if (now - readySince >= TimeSpan.FromSeconds(options.RangeDwell))
                {
                    Enter(FishingStage.Cast, now, FishingTransitionReason.CastAligned);
                    return [new(ActionKind.PressLeft)];
                }
                return [];

            case FishingStage.Cast:
                // 按下后一直盯着水漂：任何一拍出现就进拖漂，不用等到超时。
                if (frame.Float.HasValue)
                {
                    castRetries = 0;
                    Enter(FishingStage.Drag, now, FishingTransitionReason.FloatLocated);
                    // 记下此刻的鱼位置当拖漂起点目标：后续帧鱼检测短暂闪断时也能继续朝它拖（Enter 会清空 lastDragTarget，所以放在其后）。
                    if (frame.Fish is { } locatedTarget)
                        lastDragTarget = frame.FishTarget ?? new FishCandidate(locatedTarget, 0, 0, 0);
                    return [];
                }
                if (now - entered < TimeSpan.FromSeconds(options.FloatTimeout))
                    return [];
                castRetries++;
                if (castRetries < Math.Max(1, options.CastRetryLimit))
                {
                    // 没等到落点圈：这一杆的朝向/位置多半是无效的（日志里等满 1 秒 floatBest≈0，圈根本没出现）。
                    // 松手在游戏里等于出钩、无法取消；松手后立刻原地重按往往还是无效甚至被当成收杆，
                    // 改为完整重新对齐：重新把鱼收到屏心并按 W 重新面向鱼后再抛。
                    Enter(FishingStage.Align, now, FishingTransitionReason.FloatTimeout);
                    return [new(ActionKind.ReleaseLeft)];
                }
                // 连续 CastRetryLimit 次没等到水漂：多半是鱼太远抛不到，
                // 回调整视角先重新面向鱼、再按一次更长的 W 凑近，然后重新抛。
                castRetries = 0;
                if (!TryApproach())
                {
                    // 凑近次数用完还是抛不到：鱼在出钩距离之外（隔着水面走不过去），
                    // 放弃这条鱼回找鱼，不再原地反复抛。
                    Enter(FishingStage.Search, now, FishingTransitionReason.CastUnreachable);
                    return [new(ActionKind.ReleaseLeft)];
                }
                approachPending = true;
                Enter(FishingStage.Align, now, FishingTransitionReason.ApproachNeeded);
                return [new(ActionKind.ReleaseLeft)];

            case FishingStage.Drag:
                if (frame.Fish is { } seen)
                {
                    fishLostSince = null;
                    lastDragTarget = frame.FishTarget ?? new FishCandidate(seen, 0, 0, 0);
                }
                if (frame.Float.HasValue)
                    floatLostSince = null;
                if (frame.Fish is not { } target || frame.Float is not { } bobber)
                {
                    readySince = null;
                    if (frame.Fish is null)
                    {
                        // 鱼消失：最后出现的位置若仍在 1.5n 内，说明这次拖漂其实已经贴到鱼了。
                        // 松手前先补一次「水漂 → 消失前鱼框目标点」的移动，把水漂真正落到目标点，
                        // 同一拍再抬左键等咬钩；不够近才按住原地监测 1.5 秒。
                        // 只认 id1 正常水漂（失败水漂 id2 等咬钩没有意义，见到位判定同一约束）。
                        if (options.Reel && frame.Float is { ClassId: 1 } floatPos &&
                            lastDragTarget is { } last && WithinDragLostReach(last, floatPos))
                        {
                            Enter(FishingStage.Bite, now, FishingTransitionReason.DragFishLost);
                            var finalTarget = last.HeadPoint ?? last.Point;
                            return
                            [
                                // 与到位那条一致：移动和松手隔 33ms，否则游戏来不及在抬起前应用位移；位移同样减半。
                                new(ActionKind.Move,
                                    (int)((finalTarget.X - floatPos.X) * .5), (int)((finalTarget.Y - floatPos.Y) * .5),
                                    DelayAfterMoveMilliseconds: 33),
                                new(ActionKind.ReleaseLeft)
                            ];
                        }
                        if (LostFor(ref fishLostSince, now, DragLostMonitorMilliseconds))
                        {
                            Enter(FishingStage.Search, now, FishingTransitionReason.DragFishLostTimeout);
                            return [new(ActionKind.ReleaseLeft)];
                        }
                    }
                    if (frame.Float is null && LostFor(ref floatLostSince, now, FloatLostGraceMilliseconds))
                        return FloatStrike(now, FishingTransitionReason.FloatLost);
                    if (frame.Fish is null && frame.Float is { ClassId: 1 } carryBobber &&
                        lastDragTarget is { } carryTarget && options.Reel && options.Cast)
                    {
                        // 鱼检测短暂闪断时继续朝最后看到的目标拖：落点圈停着不动很快会被游戏自动出钩/超时，白白丢掉这一杆。
                        var (carryDx, carryDy) = DragOffset(carryTarget.Point, carryBobber);
                        return [Move(carryDx, carryDy, cast.DragSpeed)];
                    }
                    return [];
                }
                // 游戏里松开左键就是出钩、没有取消瞄准的操作：落点圈离鱼再远也不能松手重来，只能继续拖着靠近，
                // 还没拖到鱼就丢圈由下面的 FloatLost 宽限处理。
                var (dx, dy) = DragOffset(target, bobber);
                if (!cast.ClosedLoop)
                {
                    Enter(options.Reel ? FishingStage.Bite : FishingStage.Search, now, FishingTransitionReason.DragUnverified);
                    return [new(ActionKind.Move, (int)dx, (int)dy), new(ActionKind.ReleaseLeft)];
                }
                var arrivalTarget = frame.FishTarget ?? new FishCandidate(target, 0, 0, 0);
                // 进入到位阈值（框边缘距离 ≤ Arrival）后不马上松手，也不原地干等：
                // 同一拍先补一次「水漂 → 鱼框目标点」的移动，把水漂真正落到目标点，再直接松手。
                // 这一步不限速（不走 DragSpeed），要一次落点；动作顺序由输入层保证：先移动、后抬左键。
                if (IsAtDragArrival(arrivalTarget, bobber))
                {
                    Enter(options.Reel ? FishingStage.Bite : FishingStage.Search, now, FishingTransitionReason.DragAligned);
                    var finalTarget = frame.FishTarget is { HeadPoint: { } head } ? head : target;
                    return
                    [
                        // 移动和松手隔 33ms：两个 SendInput 同帧连发时游戏来不及在抬起前应用位移，看起来像没动。
                        // 位移减半：一次给满容易把水漂甩过框中心，取一半更稳。
                        new(ActionKind.Move, (int)((finalTarget.X - bobber.X) * .5), (int)((finalTarget.Y - bobber.Y) * .5),
                            DelayAfterMoveMilliseconds: 33),
                        new(ActionKind.ReleaseLeft)
                    ];
                }
                // 进度追踪：落点圈被拖到最大距离后就不动了，命令还一直在发但边缘距离不再缩小。
                var edgeDistance = EdgeDistance(arrivalTarget, bobber);
                if (edgeDistance < dragBestEdge - DragProgressPixels)
                {
                    dragBestEdge = edgeDistance;
                    dragStallMoves = 0;
                }
                else
                {
                    dragStallMoves++;
                }
                if (++moves > DragMoveLimit || dragStallMoves >= DragStallMoveLimit)
                {
                    // 第一次超限回调整视角重抛（重新面向鱼并按 W 凑近，计入凑近次数）；
                    // 连续第二次或者凑近次数用完，才放弃找鱼，进寻路并停找鱼（主循环负责静默）。
                    if (++dragLimitStrikes >= 2 || !TryApproach())
                    {
                        dragLimitStrikes = 0;
                        Enter(FishingStage.Search, now, FishingTransitionReason.DragLimit);
                        return [new(ActionKind.ReleaseLeft)];
                    }
                    Enter(FishingStage.Align, now, FishingTransitionReason.DragLimit);
                    return [new(ActionKind.ReleaseLeft)];
                }
                return [Move(dx, dy, cast.DragSpeed)];

            case FishingStage.Bite:
                if (frame.Bite)
                {
                    Enter(FishingStage.Reel, now, FishingTransitionReason.BiteDetected);
                    return [new(ActionKind.PressLeft, ReelOnly: true)];
                }
                if (now - entered >= TimeSpan.FromSeconds(options.BiteTimeout))
                {
                    Enter(FishingStage.Search, now, FishingTransitionReason.BiteTimeout);
                    return [new(ActionKind.ClickLeft, ReelOnly: true)];
                }
                return [];

            case FishingStage.Reel:
                if (frame.NewCatch && !frame.ShimmerSearchComplete)
                    return [new(ActionKind.ReleaseLeft, ReelOnly: true)];
                if (frame.NewCatch && frame.Tool)
                {
                    Enter(FishingStage.Search, now, FishingTransitionReason.NewCatch, frame.NewCatchCue);
                    return [new(ActionKind.ReleaseLeft, ReelOnly: true)];
                }
                if (frame.NewCatch)
                {
                    if (now - entered > TimeSpan.FromSeconds(60))
                    {
                        Enter(FishingStage.Search, now, FishingTransitionReason.ReelTimeout);
                        return [new(ActionKind.ReleaseLeft, ReelOnly: true)];
                    }
                    return [
                        new(ActionKind.ReleaseLeft, ReelOnly: true),
                        new(ActionKind.ClickNewCatchRegion, ReelOnly: true)
                    ];
                }
                if ((frame.Tool && now - entered > TimeSpan.FromSeconds(1)) ||
                    now - entered > TimeSpan.FromSeconds(60))
                {
                    Enter(FishingStage.Search, now,
                        frame.Tool && now - entered > TimeSpan.FromSeconds(1)
                            ? FishingTransitionReason.ToolVisible
                            : FishingTransitionReason.ReelTimeout);
                    return [new(ActionKind.ReleaseLeft, ReelOnly: true)];
                }
                if (options.Stamina && frame.LowStamina)
                    return [new(ActionKind.ReleaseLeft, ReelOnly: true)];
                return frame.RedLine
                    ? [new(ActionKind.ReleaseLeft, ReelOnly: true),
                        new(ActionKind.ClickLeft, X: Math.Clamp(options.ReelVision.RedLineClickCount, 1, 10), ReelOnly: true)]
                    : [new(ActionKind.PressLeft, ReelOnly: true)];

            default:
                return [];
        }
    }

    public void Reset(TimeSpan now) => Enter(FishingStage.Search, now);

    public FishingAction[] RestartCast(TimeSpan now)
    {
        Enter(FishingStage.Cast, now, FishingTransitionReason.TabRecast);
        return [new(ActionKind.PressLeft)];
    }

    private static bool LostFor(ref TimeSpan? since, TimeSpan now, int milliseconds)
    {
        since ??= now;
        return now - since >= TimeSpan.FromMilliseconds(milliseconds);
    }

    private void Enter(FishingStage stage, TimeSpan now, FishingTransitionReason? reason = null, string? evidence = null,
        bool keepAlignment = false)
    {
        LastTransition = reason is { } value ? new(value, now - entered, evidence) : null;
        Stage = stage;
        entered = now;
        readySince = null;
        fishLostSince = floatLostSince = null;
        lastDragTarget = null;
        moves = 0;
        // keepAlignment：抛竿/水漂失败后的重试沿用已有对齐（玩家朝向、镜头都没变），不再重新居中、不再按 W。
        centerAligned = keepAlignment;
        lastAlignMoveAt = null;
        alignMovePending = false;
        dragBestEdge = double.PositiveInfinity;
        dragStallMoves = 0;
        if (stage == FishingStage.Search)
        {
            detections.Clear();
            floatLostStrikes = 0;
            // 抛竿重试计数与凑近次数按「一次尝试（一条鱼）」计：放弃回找鱼时清零，
            // 否则上个目标累计的次数会带进下一条鱼。
            castRetries = 0;
            approachRounds = 0;
        }
        if (reason == FishingTransitionReason.DragAligned)
            dragLimitStrikes = 0;
    }

    /// <summary>消耗一次「凑近」机会（重新面向鱼并按 W 靠近）；达到上限返回 false，由调用方放弃本次尝试。</summary>
    private bool TryApproach() => ++approachRounds <= ApproachRoundLimit;

    /// <summary>
    /// 水漂丢失的统一处理：第 1 次松手后完整重新对齐（重新居中到屏心并按 W 重新面向鱼；
    /// 不再保留对齐原地重按——日志里丢圈后原地重按只有约 9% 能再刷出落点圈），
    /// 第 2 次重新面向鱼并凑近，第 3 次放弃本次尝试回找鱼。
    /// </summary>
    private FishingAction[] FloatStrike(TimeSpan now, FishingTransitionReason reason)
    {
        floatLostStrikes++;
        if (floatLostStrikes < FloatLostStrikeLimit)
        {
            if (floatLostStrikes == 1)
            {
                Enter(FishingStage.Align, now, reason);
                return [new(ActionKind.ReleaseLeft)];
            }
            if (TryApproach())
            {
                approachPending = true;
                Enter(FishingStage.Align, now, reason);
                return [new(ActionKind.ReleaseLeft)];
            }
        }
        floatLostStrikes = 0;
        Enter(FishingStage.Search, now, reason);
        return [new(ActionKind.ReleaseLeft)];
    }

    /// <summary>
    /// 用上一拍转向后第一张有效新画面校准「镜头响应」：实测屏幕位移 / 发出的鼠标计数，
    /// 再按透视因子（偏离屏心越远响应越大）折回屏心处的响应估计。
    /// </summary>
    private void MeasurePendingAlignMove(FishingPoint fish)
    {
        if (!alignMovePending)
            return;
        alignMovePending = false;
        if (Math.Abs(alignMoveCounts) < 16)
            return;
        // 镜头右转（正计数）时鱼在屏幕上左移：起点 X − 终点 X 与计数同号。
        var shift = alignMoveFromX - fish.X;
        if (shift * alignMoveCounts <= 0 || Math.Abs(shift) < 10)
            return;
        var measured = Math.Abs(shift) / Math.Abs(alignMoveCounts);
        var midOffset = (Math.Abs(alignMoveFromX - AlignScreenCenterX) +
            Math.Abs(fish.X - AlignScreenCenterX)) / 2;
        var perspective = 1 + Math.Pow(midOffset / AlignFovPixels, 2);
        var centerResponse = Math.Clamp(measured / perspective, AlignMinCenterResponse, AlignMaxCenterResponse);
        alignCenterResponse = alignCenterResponse * .5 + centerResponse * .5;
    }

    /// <summary>
    /// 对齐阶段的一次横向转向：目标是一步消除偏移的 AlignGain（85%，接近一步到位）。
    /// 鼠标计数 = 期望屏幕位移 / 估计的响应；响应随鱼偏离屏心的距离按透视放大（中心约 0.4 像素/计数，
    /// 贴边时 1.1–1.5），且每步按实测校准，避免贴边时一步把鱼甩过屏心、在两条鱼之间来回甩镜头。
    /// TurnSpeed × Δt（Δt 上限 0.2s）仍是速度预算上限。
    /// </summary>
    private FishingAction AlignMove(double offsetX, double fishX, TimeSpan now)
    {
        var since = lastAlignMoveAt is { } last ? now - last : now - entered;
        var seconds = Math.Clamp(since.TotalSeconds, .01, .2);
        var scale = Math.Max(1, options.MouseScaleX);
        var screenOffset = Math.Abs(fishX - AlignScreenCenterX);
        var response = alignCenterResponse * (1 + Math.Pow(screenOffset / AlignFovPixels, 2));
        var counts = offsetX * AlignGain / Math.Max(AlignMinCenterResponse, response);
        var dx = counts / scale;
        var budget = options.Find.TurnSpeed * seconds;
        if (Math.Abs(dx) > budget)
            dx = Math.CopySign(budget, dx);
        var maxDx = 1000 / scale;
        if (Math.Abs(dx) > maxDx)
            dx = Math.CopySign(maxDx, dx);
        var sent = (int)dx;
        lastAlignMoveAt = now;
        alignMovePending = true;
        alignMoveFromX = fishX;
        alignMoveCounts = (int)(sent * options.MouseScaleX);
        return new(ActionKind.Move, sent, 0);
    }

    private FishingAction Move(double x, double y, int speed)
    {
        var distance = Math.Sqrt(x * x + y * y);
        var scale = distance == 0 ? 1 : Math.Min(1, speed * moveSeconds / distance);
        return new(ActionKind.Move, (int)(x * scale), (int)(y * scale));
    }
}
