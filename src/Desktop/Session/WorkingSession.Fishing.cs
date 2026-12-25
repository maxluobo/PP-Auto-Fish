using System.Diagnostics;
using System.IO;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Windows.Inference;
using XXB.Windows.Input;

namespace XXB.Desktop.Session;

internal sealed partial class WorkingSession
{
    private static readonly TimeSpan DefaultFishingFrameDelay = TimeSpan.FromMilliseconds(33);
    private static readonly TimeSpan TransientCaptureGracePeriod = TimeSpan.FromSeconds(1);
    private const float DragFishDetectionThreshold = .30f;
    /// <summary>
    /// 转向速度整体缩放。决定“看起来转多快”，与配置里的 TurnSpeed 相乘；
    /// 调小更稳，调大更灵敏。改这一个常量即可微调，不用动配置。
    /// </summary>
    private const double CoastTurnScale = 0.55;
    /// <summary>右下角 Tab 缺失时，两次尝试点击恢复之间的间隔（秒）。</summary>
    private const int NavigationTabRetrySeconds = 3;
    /// <summary>失败尝试放弃目标、转入寻路后，暂停找鱼的时长（让巡逻先走开一点，不立刻重认同一条鱼）。</summary>
    private static readonly TimeSpan FishSearchMute = TimeSpan.FromSeconds(3);
    /// <summary>按左键进入抛竿阶段后多久存一帧探针画面（诊断「按了左键没出落点圈」）。</summary>
    private static readonly TimeSpan CastProbeDelay = TimeSpan.FromMilliseconds(300);
    /// <summary>对齐阶段跟踪目标持续失配多久，才退回原始检测重新锁定离它最近的候选（同 tracker 的重捕获时长）。</summary>
    private static readonly TimeSpan AlignRetargetDelay = TimeSpan.FromMilliseconds(250);
    /// <summary>
    /// 对齐阶段改锁新目标允许的最大跳跃距离（px）。镜头被甩到另一条鱼时，新旧鱼在屏幕上的距离远超这个值：
    /// 此时不改锁（让 1 秒丢鱼兜底放弃这条鱼），避免在几条相隔很远的鱼之间来回甩镜头。
    /// </summary>
    private const double AlignRetargetRadius = 450;
    /// <summary>调整视角里短按 W 松开后的停顿，让视角落稳再继续微调。</summary>
    private const int ForwardSettleMilliseconds = 100;
    /// <summary>进入寻路阶段后先等画面稳定，再开始右下角 Tab 采样，避免起步瞬间误判缺失。</summary>
    private static readonly TimeSpan NavigationTabWarmup = TimeSpan.FromSeconds(1);
    /// <summary>检测到体力耗尽后，等待右下角 Tab 恢复确认的最长时长。</summary>
    private static readonly TimeSpan StaminaTabConfirmationWindow = TimeSpan.FromSeconds(2);
    private readonly FishingInput input = new();
    private MouseMotionController? mouseMotion;
    private KeyboardPulseController? keyboard;
    private TimeSpan lastCoastTurnAt;
    private long patrolMovementUntil;
    private bool isReeling;

    internal static int NextNewCatchClickIntervalMilliseconds() => Random.Shared.Next(200, 601);

    /// <summary>失败尝试放弃目标时的日志说明（每种回到找鱼的原因一句短描述）。</summary>
    private static double FishDistance(FishingPoint a, FishingPoint b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static string FishingGiveUpReason(FishingTransitionReason reason) => reason switch
    {
        FishingTransitionReason.CastUnreachable => "多次凑近仍抛不到（鱼可能在出钩距离外）",
        FishingTransitionReason.DragLimit => "拖漂超限",
        FishingTransitionReason.FloatLost => "水漂在拖漂中反复丢失",
        FishingTransitionReason.FloatMisplaced => "落点圈离鱼太远",
        FishingTransitionReason.BiteTimeout => "12 秒未等到咬钩",
        FishingTransitionReason.DragFishLostTimeout => "拖漂中鱼消失超时",
        FishingTransitionReason.FishLost => "对齐时目标丢失",
        FishingTransitionReason.AlignStuck => "调整视角过久未到位（疑似卡死）",
        FishingTransitionReason.ReelTimeout => "收线超时",
        _ => reason.ToString()
    };

    internal static bool IsStaminaTabConfirmationPending(
        long staminaDetectedAt, long confirmedForStaminaAt, long now) =>
        staminaDetectedAt != 0 && confirmedForStaminaAt != staminaDetectedAt &&
        Stopwatch.GetElapsedTime(staminaDetectedAt, now) < StaminaTabConfirmationWindow;

    internal static bool ShouldWaitForFishingWindow(bool safeMode, bool isForeground, bool backgroundReel) =>
        !safeMode && !isForeground && !backgroundReel;

    /// <summary>
    /// 按离岸距误差把纵向修正拆成点按/短按/按住。
    /// 误差在 CoastlinePatrol 的 ±35 死区内时 vertical 本来就是 None，这里不再重复判断。
    /// </summary>
    internal static (VerticalPulseKind Kind, int Milliseconds) VerticalPulseFor(
        int absError, MovementKeys vertical)
    {
        if (vertical == MovementKeys.None)
            return (VerticalPulseKind.None, 0);
        return absError switch
        {
            <= 60 => (VerticalPulseKind.Tap, 60),
            <= 160 => (VerticalPulseKind.Short, 140),
            <= 260 => (VerticalPulseKind.Short, 220),
            _ => (VerticalPulseKind.Hold, 0)
        };
    }

    private async Task RunFishingAsync(CancellationToken cancellationToken, FishingRunLog? runLog = null)
    {
        var options = settings.Fishing ?? new();
        var nextFootprintClaimAt = options.FootprintClaimEnabled
            ? FootprintClaimSchedule.NextOccurrence(DateTime.Now, options.FootprintClaimTime)
            : DateTime.MaxValue;
        using var fish = options.AutoFind ? new YoloRoute(this, YoloModelKind.Fish, cancellationToken) : null;
        using var vision = options.Reel || options.Stamina || options.AutoFind || options.AutoPatrol ||
            options.MonthlyCard || options.FootprintClaimEnabled
            ? new FishingVision(Path.Combine(AppContext.BaseDirectory, "assets", "templates"),
                options.ReelVision, options.Reel, store.DataDirectory,
                toolDetectionEnabled: options.AutoPatrol || options.FootprintClaimEnabled,
                monthCardDetectionEnabled: options.MonthlyCard)
            : null;
        // 月卡检测由主循环调度；运行时与足迹领取共用输入暂停边界。
        using MonthCardWorker? monthCard = options.MonthlyCard
            ? new MonthCardWorker(
                () => capture.Latest.Frame,
                () => vision,
                () => SafeMode,
                message => Log(LogLevel.Normal, "钓鱼", message),
                Path.Combine(AppContext.BaseDirectory, "assets", "ocr"),
                cancellationToken,
                fishingInputGate)
            : null;
        var useCoast = options.PatrolMethod == PatrolMethod.Coastline;
        var coastOptions = options.Coastline ?? new();
        using var line = new YoloRoute(this, useCoast ? YoloModelKind.Coastline : YoloModelKind.WhiteLine, cancellationToken);
        var cycle = new FishingCycle(options);
        var castTarget = new FishingTargetTracker();
        // 本次尝试确认到的那条鱼：对齐阶段重新选目标时优先沿用，保证「对齐的鱼」就是之后要抛的鱼。
        FishingPoint? alignSeed = null;
        // 对齐阶段跟踪目标从什么时候开始连续失配：持续失配达到 AlignRetargetDelay 才允许退回原始检测换目标。
        TimeSpan? alignTargetLostSince = null;
        FishCandidate? fishHeadAnalysisSource = null;
        double? fishHeadOffsetX = null;
        double? fishHeadOffsetY = null;
        (nint Window, uint ProcessId) castWindow = default;
        var lineOptions = options.WhiteLine ?? new();
        var findOptions = options.Find ?? new();
        using var detector = new FishingDetectionLoop(capture, fish, line, vision,
            lineOptions, coastOptions, useCoast, cancellationToken);
        using var mouseMotion = new MouseMotionController(coastOptions.MouseStepMilliseconds, fishingInputGate);
        using var keyboard = new KeyboardPulseController(fishingInputGate);
        this.mouseMotion = mouseMotion;
        this.keyboard = keyboard;
        string? lastModelError = null;
        WhiteLinePatrol? patrol = null;
        CoastlinePatrol? coast = null;
        var coastPatrolActive = false;
        var lastCoastPhase = string.Empty;
        // 本次寻路是否已经做过"压低视角"；停止寻路后复位，下次重新下压。
        var patrolPulledDown = false;
        var clock = Stopwatch.StartNew();
        var lastPatrolMode = (bool?)null;
        var alignEnteredAt = TimeSpan.Zero;
        var nextAlignDiagnostic = TimeSpan.Zero;
        var nextSearchDiagnostic = TimeSpan.Zero;
        // 找鱼诊断只在"卡住的原因"变化时打，外加 30 秒心跳，避免每 2 秒刷屏。
        string? lastSearchDiagnosticKey = null;
        var nextSearchHeartbeat = TimeSpan.Zero;
        var biteCaptureDelay = TimeSpan.FromMilliseconds(Math.Clamp(options.BiteCaptureIntervalMilliseconds,
            FishingOptions.MinimumBiteCaptureIntervalMilliseconds,
            FishingOptions.MaximumBiteCaptureIntervalMilliseconds));
        var redLineAllowedAt = TimeSpan.Zero;
        var redLineClicking = false;
        var nextBiteScan = TimeSpan.Zero;
        // 「无鱼等待」冷却已删除：收杆结束立刻允许寻路。
        // 唯一保留的冷却：巡线判定 Stop 后的 2 秒（见下方 FromSeconds(2)）。
        var searchCooldown = TimeSpan.Zero;
        var fishMuteUntil = TimeSpan.Zero;
        TimeSpan? navigationTabMissingSince = null;
        TimeSpan? navigationTabClickedAt = null;
        TimeSpan? navigationTabNextClickAt = null;
        TimeSpan? patrolStartedAt = null;
        var lastFishSeenAt = TimeSpan.MinValue;
        var lastNavigationTabCheckedAt = TimeSpan.MinValue;
        long confirmedStaminaTabAt = 0;
        var lastFriendshipPromptCheckedAt = TimeSpan.MinValue;
        var dPulseHolding = false;
        var dPulseStartedAt = TimeSpan.Zero;
        var nextDPulseAt = TimeSpan.Zero;
        long sequence = 0;
        string? loggedNewCatchCue = null;
        var shimmerCatchRecorded = false;
        // 本次运行已钓获数量：收线以「新收获」或「工具重现」正常结束计 1 条；达到目标数量即自动停止。
        var caughtFishCount = 0;
        var nextNewCatchClick = TimeSpan.Zero;
        var redLineClickHoldMilliseconds = Math.Clamp(options.ReelVision.RedLineClickHoldMilliseconds,
            ReelVisionOptions.MinimumRedLineClickTimingMilliseconds, ReelVisionOptions.MaximumRedLineClickTimingMilliseconds);
        var redLineClickIntervalMilliseconds = Math.Clamp(options.ReelVision.RedLineClickIntervalMilliseconds,
            ReelVisionOptions.MinimumRedLineClickTimingMilliseconds, ReelVisionOptions.MaximumRedLineClickTimingMilliseconds);
        var currentCaptureDelay = DefaultFishingFrameDelay;
        TimeSpan? transientCaptureMissingSince = null;
        capture.SetFrameDelay(currentCaptureDelay);
        #if PPAF_LITE
        // 精简版：不开钓鱼诊断日志、失败帧与抽样采集，只保留普通运行日志。
        FishingTelemetry? telemetry = null;
        FishingFailureFrames? failureFrames = null;
#else
        // 钓鱼诊断日志（设置页开关，默认开启）：一次抛竿尝试从确认目标到收线结束的测量值写成 JSONL。
        using var telemetry = settings.FishingDiagnosticLog
            ? new FishingTelemetry(store.LogDirectory) : null;
        // 失败帧采集：尝试失败时保存前后画面到 data/failure-frames，供人工审核标注后用于找鱼模型训练。
        using var failureFrames = settings.FishingDiagnosticLog
            ? new FishingFailureFrames(store.DataDirectory) : null;
#endif
        var loggedFailureFrameCap = false;
        var nextFailureSampleAt = TimeSpan.Zero;
        // 抛竿探针：按左键进入 Cast 后约 0.3 秒存一帧，确认「没出落点圈」时游戏画面是什么（收杆动画/红圈/空画面）。
        var castProbePressedAt = TimeSpan.Zero;
        var castProbePending = false;
        var telemetryRunLogged = false;
        var telemetryModelKey = string.Empty;
        var telemetryAttempt = 0;
        var telemetryAttemptsStarted = 0;
        var telemetryCaught = 0;
        var telemetryAttemptStartedAt = TimeSpan.Zero;
        var telemetryStageMs = new Dictionary<string, double>(StringComparer.Ordinal);
        var telemetryFailureCounts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var telemetryLastLoopAt = TimeSpan.Zero;
        var telemetryLastTickMs = 0d;
        var telemetryLastLatencyMs = 0d;
        var telemetryLatencySumMs = 0d;
        var telemetryLatencyMaxMs = 0d;
        var telemetryLatencyCount = 0;
        var telemetryTickSumMs = 0d;
        var telemetryTickMaxMs = 0d;
        var telemetryTickCount = 0;
        var telemetryAlignTicks = 0;
        var telemetryAlignMoves = 0;
        var telemetryAlignForwards = 0;
        var telemetryAlignApproaches = 0;
        var telemetryAlignSentX = 0;
        var telemetryCastPresses = 0;
        var telemetryCastTimeouts = 0;
        var telemetryDragTicks = 0;
        var telemetryDragMoves = 0;
        var telemetryDragMissing = 0;
        var telemetryDragSentX = 0;
        var telemetryDragSentY = 0;
        var telemetryDragMinEdge = double.NaN;
        var telemetryBiteTicks = 0;
        var telemetryBiteMaxScore = -1d;
        var telemetryBiteMaxAtMs = -1d;
        var telemetryBiteEnteredAt = TimeSpan.Zero;
        var telemetryBiteFishPxMin = double.NaN;
        var telemetryBiteFishPxLast = double.NaN;
        var telemetryBiteAnchorX = double.NaN;
        var telemetryBiteAnchorY = double.NaN;
        var telemetryBiteNearMinPx = double.NaN;
        var telemetryBiteNearLastPx = double.NaN;
        var telemetryBiteNearTicks = 0;
        var telemetryBiteNearCloseTicks = 0;
        FishCandidate? telemetryLastDragTarget = null;
        var telemetryReelTicks = 0;
        var telemetryRedLineTicks = 0;
        var telemetrySightedAt = TimeSpan.Zero;
        var telemetrySightingConfirmed = false;
        var telemetrySightingStops = 0;
        var telemetryPullDowns = 0;
        ResetAttemptTelemetry();
        void ResetAttemptTelemetry()
        {
            telemetryStageMs.Clear();
            telemetryLatencySumMs = telemetryLatencyMaxMs = 0;
            telemetryLatencyCount = 0;
            telemetryTickSumMs = telemetryTickMaxMs = 0;
            telemetryTickCount = 0;
            telemetryAlignTicks = telemetryAlignMoves = telemetryAlignForwards = telemetryAlignApproaches = telemetryAlignSentX = 0;
            telemetryCastPresses = telemetryCastTimeouts = 0;
            telemetryDragTicks = telemetryDragMoves = telemetryDragMissing = telemetryDragSentX = telemetryDragSentY = 0;
            telemetryDragMinEdge = double.NaN;
            telemetryBiteTicks = 0;
            telemetryBiteMaxScore = -1d;
            telemetryBiteMaxAtMs = -1d;
            telemetryBiteFishPxMin = double.NaN;
            telemetryBiteFishPxLast = double.NaN;
            telemetryBiteAnchorX = double.NaN;
            telemetryBiteAnchorY = double.NaN;
            telemetryBiteNearMinPx = double.NaN;
            telemetryBiteNearLastPx = double.NaN;
            telemetryBiteNearTicks = 0;
            telemetryBiteNearCloseTicks = 0;
            telemetryLastDragTarget = null;
            telemetryReelTicks = telemetryRedLineTicks = 0;
        }
        double? TelemetryRound(double? value, int digits = 1) =>
            value is { } number ? FishingTelemetry.Round(number, digits) : null;
        void AddBiteAnchorFields(Dictionary<string, object?> fields)
        {
            fields["biteAnchor"] = double.IsNaN(telemetryBiteAnchorX) ? null
                : $"{FishingTelemetry.Round(telemetryBiteAnchorX, 0)},{FishingTelemetry.Round(telemetryBiteAnchorY, 0)}";
            fields["biteNearMinPx"] = double.IsNaN(telemetryBiteNearMinPx)
                ? null : FishingTelemetry.Round(telemetryBiteNearMinPx);
            fields["biteNearLastPx"] = double.IsNaN(telemetryBiteNearLastPx)
                ? null : FishingTelemetry.Round(telemetryBiteNearLastPx);
            fields["biteNearTicks"] = telemetryBiteNearTicks;
            fields["biteNearClose"] = telemetryBiteNearCloseTicks;
        }
        static double TelemetryEdgeDistance(FishCandidate target, FishingPoint bobber)
        {
            var dx = Math.Max(Math.Abs(bobber.X - target.Point.X) - target.Width / 2, 0);
            var dy = Math.Max(Math.Abs(bobber.Y - target.Point.Y) - target.Height / 2, 0);
            return Math.Sqrt(dx * dx + dy * dy);
        }
        (string Kind, int X, int Y, int HoldMs) TelemetryActions(FishingAction[] list)
        {
            if (list.Length == 0)
                return ("none", 0, 0, 0);
            var kinds = new List<string>(list.Length);
            var x = 0;
            var y = 0;
            var hold = 0;
            foreach (var action in list)
            {
                switch (action.Kind)
                {
                    case ActionKind.Move:
                        x += (int)Math.Clamp(action.X * options.MouseScaleX, -1000, 1000);
                        y += (int)Math.Clamp(action.Y * options.MouseScaleY, -1000, 1000);
                        kinds.Add("move");
                        break;
                    case ActionKind.Forward:
                        hold = action.X > 0 ? action.X : options.ForwardMilliseconds;
                        kinds.Add(action.X > 0 ? "approach" : "forward");
                        break;
                    case ActionKind.PressLeft:
                        kinds.Add("press");
                        break;
                    case ActionKind.ReleaseLeft:
                        kinds.Add("release");
                        break;
                    case ActionKind.ClickLeft:
                        kinds.Add("click");
                        break;
                    default:
                        kinds.Add("other");
                        break;
                }
            }
            return (string.Join("+", kinds), x, y, hold);
        }
        // 失败帧预标注：用当前找鱼模型在低阈值下再跑一遍画面，把所有候选框（含低分）当草稿标签交给人工审核。
        IReadOnlyList<DetectionBox>? PreLabelFailureFrame(CapturedFrame source)
        {
            if (fish?.Model is not { } model)
                return null;
            var labeled = model.DetectDetailed(source, FishingFailureFrames.PreLabelThreshold,
                FishingFailureFrames.PreLabelThreshold, FishingFailureFrames.PreLabelThreshold,
                includeBoxes: true, searchRegion: null, overlapThreshold: findOptions.OverlapThreshold);
            return labeled.Boxes;
        }
        void EndAttempt(string outcome, string? cause)
        {
            if (telemetry is null || telemetryAttempt == 0)
                return;
            if (outcome == "failed" && cause is not null)
                telemetryFailureCounts[cause] = telemetryFailureCounts.GetValueOrDefault(cause) + 1;
            telemetry.Emit("attempt_end", new Dictionary<string, object?>
            {
                ["att"] = telemetryAttempt,
                ["outcome"] = outcome,
                ["cause"] = cause,
                ["durMs"] = FishingTelemetry.Round((clock.Elapsed - telemetryAttemptStartedAt).TotalMilliseconds, 0),
                ["alignMs"] = FishingTelemetry.Round(telemetryStageMs.GetValueOrDefault(nameof(FishingStage.Align)), 0),
                ["castMs"] = FishingTelemetry.Round(telemetryStageMs.GetValueOrDefault(nameof(FishingStage.Cast)), 0),
                ["dragMs"] = FishingTelemetry.Round(telemetryStageMs.GetValueOrDefault(nameof(FishingStage.Drag)), 0),
                ["biteMs"] = FishingTelemetry.Round(telemetryStageMs.GetValueOrDefault(nameof(FishingStage.Bite)), 0),
                ["reelMs"] = FishingTelemetry.Round(telemetryStageMs.GetValueOrDefault(nameof(FishingStage.Reel)), 0),
                ["alignTicks"] = telemetryAlignTicks,
                ["alignMoves"] = telemetryAlignMoves,
                ["alignForward"] = telemetryAlignForwards,
                ["approach"] = telemetryAlignApproaches,
                ["alignSentX"] = telemetryAlignSentX,
                ["castPress"] = telemetryCastPresses,
                ["floatTimeout"] = telemetryCastTimeouts,
                ["dragTicks"] = telemetryDragTicks,
                ["dragMoves"] = telemetryDragMoves,
                ["dragMissing"] = telemetryDragMissing,
                ["dragSentX"] = telemetryDragSentX,
                ["dragSentY"] = telemetryDragSentY,
                ["dragMinEdgePx"] = double.IsNaN(telemetryDragMinEdge) ? null : FishingTelemetry.Round(telemetryDragMinEdge),
                ["biteTicks"] = telemetryBiteTicks,
                ["biteMaxScore"] = telemetryBiteMaxScore < 0 ? null : FishingTelemetry.Round(telemetryBiteMaxScore, 3),
                ["biteMaxAtMs"] = telemetryBiteMaxAtMs < 0 ? null : FishingTelemetry.Round(telemetryBiteMaxAtMs, 0),
                ["reelTicks"] = telemetryReelTicks,
                ["redLineTicks"] = telemetryRedLineTicks,
                ["tickAvgMs"] = telemetryTickCount == 0 ? null : FishingTelemetry.Round(telemetryTickSumMs / telemetryTickCount),
                ["tickMaxMs"] = telemetryTickCount == 0 ? null : FishingTelemetry.Round(telemetryTickMaxMs),
                ["latencyAvgMs"] = telemetryLatencyCount == 0 ? null : FishingTelemetry.Round(telemetryLatencySumMs / telemetryLatencyCount),
                ["latencyMaxMs"] = telemetryLatencyCount == 0 ? null : FishingTelemetry.Round(telemetryLatencyMaxMs),
                ["runCaught"] = telemetryCaught
            });
            telemetryAttempt = 0;
        }
        void ResetFishHeadCache()
        {
            fishHeadAnalysisSource = null;
            fishHeadOffsetX = null;
            fishHeadOffsetY = null;
        }
        void ResetCycle()
        {
            EndAttempt("reset", null);
            cycle.Reset(clock.Elapsed);
            castTarget.Reset();
            alignSeed = null;
            alignTargetLostSince = null;
            ResetFishHeadCache();
            castWindow = default;
            patrolPulledDown = false;
        }
        // 每次左键的「出杆/收杆」动作都写一行普通日志：阶段切换原因 + 当前画面识别结果 + 左键状态，
        // 便于对照游戏画面复现「反复出钩与收杆」时定位是哪条路径发出的按键。
        void LogLeftAction(FishingAction action, FishingFrame observedFrame, FishingTransition? transitionInfo,
            FishingStage stageBefore, int attempt, bool safeMode, bool backgroundReel, bool leftHeldBefore)
        {
            var what = action.Kind switch
            {
                ActionKind.PressLeft => action.ReelOnly ? "收杆(收线按下左键)" : "出杆(按下左键)",
                ActionKind.ReleaseLeft => action.ReelOnly ? "收杆(收线松开左键)" : "松开左键(结束瞄准)",
                ActionKind.ClickLeft => "收杆(点击左键)",
                _ => action.Kind.ToString()
            };
            var repeat = action.Kind == ActionKind.ClickLeft && action.X > 1 ? $"×{action.X}" : "";
            var fish = observedFrame.Fish is { } fishPoint ? $"有({fishPoint.X:F0},{fishPoint.Y:F0})" : "无";
            var bobber = observedFrame.Float is { } floatPoint
                ? $"有(cls{floatPoint.ClassId},{floatPoint.X:F0},{floatPoint.Y:F0})" : "无";
            Log(LogLevel.Normal, "钓鱼",
                $"左键动作｜{what}{repeat}｜阶段 {stageBefore}->{cycle.Stage}｜" +
                $"原因 {transitionInfo?.Reason.ToString() ?? "无"}｜尝试 #{attempt}｜" +
                $"鱼={fish} 水漂={bobber} 咬钩图标={(observedFrame.Bite ? "是" : "否")}｜" +
                $"左键此前={(leftHeldBefore ? "按住" : "松开")} 安全模式={(safeMode ? "是" : "否")} 后台收线={(backgroundReel ? "是" : "否")}");
        }
        FishCandidate AttachFishHead(CapturedFrame currentFrame, FishCandidate candidate)
        {
            if (!options.FishHeadCast)
                return candidate with { HeadPoint = null };

            if (fishHeadAnalysisSource is not { } source || !SameFishBox(source, candidate))
            {
                FishingPoint? head;
                try
                {
                    head = FishHeadDetector.Find(currentFrame, candidate);
                }
                catch (OpenCvSharp.OpenCvSharpException)
                {
                    head = null;
                }
                fishHeadAnalysisSource = candidate;
                if (head is { } point)
                {
                    fishHeadOffsetX = (point.X - candidate.Point.X) / Math.Max(1, candidate.Width);
                    fishHeadOffsetY = (point.Y - candidate.Point.Y) / Math.Max(1, candidate.Height);
                }
                else
                {
                    fishHeadOffsetX = null;
                    fishHeadOffsetY = null;
                }
            }

            if (fishHeadOffsetX is not { } offsetX || fishHeadOffsetY is not { } offsetY)
                return candidate with { HeadPoint = null };

            var left = candidate.Point.X - candidate.Width / 2;
            var top = candidate.Point.Y - candidate.Height / 2;
            var right = candidate.Point.X + candidate.Width / 2;
            var bottom = candidate.Point.Y + candidate.Height / 2;
            return candidate with
            {
                HeadPoint = new FishingPoint(
                    Math.Clamp(candidate.Point.X + offsetX * candidate.Width, left, right),
                    Math.Clamp(candidate.Point.Y + offsetY * candidate.Height, top, bottom),
                    candidate.Point.ClassId)
            };
        }
        static bool SameFishBox(FishCandidate previous, FishCandidate current)
        {
            var width = Math.Min(previous.Width, current.Width);
            var height = Math.Min(previous.Height, current.Height);
            if (width < 1 || height < 1)
                return false;

            var centerDistance = Math.Sqrt(
                Math.Pow(previous.Point.X - current.Point.X, 2) +
                Math.Pow(previous.Point.Y - current.Point.Y, 2));
            return centerDistance <= Math.Max(24, Math.Min(width, height) * .65) &&
                Math.Abs(previous.Width - current.Width) <= Math.Max(20, width * .45) &&
                Math.Abs(previous.Height - current.Height) <= Math.Max(20, height * .45);
        }
        void ResetNavigationTabGuard()
        {
            navigationTabMissingSince = null;
            navigationTabClickedAt = null;
            navigationTabNextClickAt = null;
            lastNavigationTabCheckedAt = TimeSpan.MinValue;
        }
        void PauseCoastPatrol()
        {
            coast?.ResetNavigation();
            coastPatrolActive = false;
        }
        void ResetAfterScheduledAction()
        {
            ResetCycle();
            ResetNavigationTabGuard();
            patrol = null;
            PauseCoastPatrol();
            ReleasePatrolMovement();
            mouseMotion?.StopImmediate();
            keyboard?.StopAll();
            nextBiteScan = clock.Elapsed + TimeSpan.FromSeconds(2);
            isReeling = false;
        }
        void UpdateCaptureDelay(FishingStage stage)
        {
            var requestedDelay = stage == FishingStage.Bite
                ? biteCaptureDelay
                : DefaultFishingFrameDelay;
            if (requestedDelay == currentCaptureDelay)
                return;

            currentCaptureDelay = requestedDelay;
            capture.SetFrameDelay(requestedDelay);
        }
        bool PauseForTransientCaptureGap(CaptureResult result)
        {
            if (result.RetryDelay is null)
            {
                transientCaptureMissingSince = null;
                return false;
            }

            var firstTransientFrameGap = transientCaptureMissingSince is null;
            transientCaptureMissingSince ??= clock.Elapsed;
            if (capture.LastCapturedFrame is { } lastCapture)
                sequence = Math.Max(sequence, lastCapture.Sequence);
            if (clock.Elapsed - transientCaptureMissingSince.Value >= TransientCaptureGracePeriod)
                return false;

            // Cast/Drag 阶段按住左键是瞄准，截图瞬态缺帧时松手会被游戏当成出钩，提前打掉这一杆；其余阶段保持原样释放。
            if (!(input.IsLeftHeld && cycle.Stage is FishingStage.Cast or FishingStage.Drag))
                ReleaseFishingInput();
            if (firstTransientFrameGap)
            {
                patrol = null;
                PauseCoastPatrol();
                SetPhase(ModuleId.Fishing, result.Reason ?? "等待截图");
            }
            return true;
        }
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                UpdateCaptureDelay(cycle.Stage);
                var frameStage = cycle.Stage;
                var needsFishDetection = frameStage is FishingStage.Search or FishingStage.Align or
                    FishingStage.Cast or FishingStage.Drag or FishingStage.Bite or FishingStage.Reel;
                var needPatrol = options.AutoPatrol && frameStage == FishingStage.Search &&
                    clock.Elapsed >= searchCooldown;
                // 记录「进入寻路」的时刻：起步后先给画面 1 秒稳定期，再开始 Tab 采样。
                if (needPatrol)
                {
                    patrolStartedAt ??= clock.Elapsed;
                    if (lastFishSeenAt == TimeSpan.MinValue)
                        lastFishSeenAt = clock.Elapsed;
                }
                else
                {
                    patrolStartedAt = null;
                    lastFishSeenAt = TimeSpan.MinValue;
                }
                if (SafeMode)
                    ResetNavigationTabGuard();
                var navigationTabRecovery = navigationTabMissingSince.HasValue;
                var patrolWarm = patrolStartedAt is { } patrolStarted &&
                    clock.Elapsed - patrolStarted >= NavigationTabWarmup;
                var staminaAt = Volatile.Read(ref staminaEmptyAt);
                var staminaTabConfirmationPending = IsStaminaTabConfirmationPending(
                    staminaAt, confirmedStaminaTabAt, Stopwatch.GetTimestamp());
                var footprintClaimDue = options.FootprintClaimEnabled &&
                    DateTime.Now >= nextFootprintClaimAt;
                // 体力耗尽后两秒内持续确认 Tab；其余阶段沿用原有 Tab 采样条件。
                var checkNavigationTab = !SafeMode &&
                    (options.AutoPatrol &&
                        (staminaTabConfirmationPending ||
                         frameStage == FishingStage.Search &&
                            ((needPatrol && patrolWarm) || navigationTabRecovery) ||
                         frameStage is FishingStage.Reel or FishingStage.Bite) ||
                     footprintClaimDue && frameStage == FishingStage.Search);
                var checkFriendshipPrompt = options.AutoPatrol && !staminaTabConfirmationPending &&
                    checkNavigationTab && frameStage != FishingStage.Bite;

                var live = capture.Latest;
                if (live.Frame is not { } liveFrame)
                {
                    if (PauseForTransientCaptureGap(live))
                    {
                        await Task.Delay(40, cancellationToken);
                        continue;
                    }

                    FishingPreview = null;
                    detector.Submit(new FishingDetectionRequest { Stage = frameStage });
                    ResetNavigationTabGuard();
                    ReleaseFishingInput();
                    patrol = null;
                    PauseCoastPatrol();
                    ResetCycle();
                    SetPhase(ModuleId.Fishing, live.Reason ?? "等待画面");
                    await Task.Delay(40, cancellationToken);
                    continue;
                }
                transientCaptureMissingSince = null;
                if (telemetry is not null && !telemetryRunLogged)
                {
                    telemetryRunLogged = true;
                    CaptureCoordinateMapper.TryGetClientArea(liveFrame, out var telemetryClient);
                    var castMotion = options.CastMotion ?? new();
                    var biteSearch = options.ReelVision.ImageSearch(FishingImageSlot.Bite);
                    var patrolRegion = findOptions.Region(patrolling: true);
                    var generalRegion = findOptions.Region(patrolling: false);
                    telemetry.Emit("run_start", new Dictionary<string, object?>
                    {
                        ["template"] = SelectedFishingTemplate,
                        ["safeMode"] = SafeMode,
                        ["backgroundReel"] = BackgroundReel,
                        ["patrolMethod"] = options.PatrolMethod.ToString(),
                        ["modules"] = $"patrol={options.AutoPatrol} sprint={options.Sprint} find={options.AutoFind} cast={options.Cast} reel={options.Reel} stamina={options.Stamina} headCast={options.FishHeadCast}",
                        ["captureMethod"] = settings.CaptureMethod.ToString(),
                        ["frameW"] = liveFrame.Width,
                        ["frameH"] = liveFrame.Height,
                        ["client"] = telemetryClient.Width > 0
                            ? $"{telemetryClient.X},{telemetryClient.Y} {telemetryClient.Width}x{telemetryClient.Height}" : null,
                        ["detThreshold"] = GetInference(InferenceTask.Detection).Threshold,
                        ["detBackend"] = GetInference(InferenceTask.Detection).Backend.ToString(),
                        ["detModel"] = fish?.CurrentFile ?? fish?.Current?.Model ?? settings.Fish.Model,
                        ["lineThreshold"] = GetInference(InferenceTask.LineSegmentation).Threshold,
                        ["lineBackend"] = GetInference(InferenceTask.LineSegmentation).Backend.ToString(),
                        ["lineModel"] = line?.CurrentFile ?? line?.Current?.Model ?? settings.Line.Model,
                        ["dragFishThreshold"] = (double)DragFishDetectionThreshold,
                        ["floatThreshold"] = options.FloatThreshold,
                        ["altFloatThreshold"] = options.AlternateFloatThreshold,
                        ["overlapThreshold"] = findOptions.OverlapThreshold,
                        ["schoolMinCount"] = options.FishSchoolMinimumCount,
                        ["schoolCenterDistPx"] = options.FishSchoolCenterDistancePixels,
                        ["sightingWindowMs"] = findOptions.SightingWindowMilliseconds,
                        ["sightingHitPercent"] = findOptions.SightingHitPercent,
                        ["patrolFindRegion"] = $"{patrolRegion.X},{patrolRegion.Y} {patrolRegion.Width}x{patrolRegion.Height}",
                        ["generalFindRegion"] = $"{generalRegion.X},{generalRegion.Y} {generalRegion.Width}x{generalRegion.Height}",
                        ["turnSpeed"] = findOptions.TurnSpeed,
                        ["leftStart"] = options.LeftStart,
                        ["leftEnd"] = options.LeftEnd,
                        ["rightStart"] = options.RightStart,
                        ["rightEnd"] = options.RightEnd,
                        ["rangeDwellMs"] = FishingTelemetry.Round(options.RangeDwell * 1000, 0),
                        ["forwardMs"] = options.ForwardMilliseconds,
                        ["approachMs"] = options.ApproachForwardMilliseconds,
                        ["castRetryLimit"] = options.CastRetryLimit,
                        ["mouseScaleX"] = options.MouseScaleX,
                        ["mouseScaleY"] = options.MouseScaleY,
                        ["floatTimeoutMs"] = FishingTelemetry.Round(options.FloatTimeout * 1000, 0),
                        ["dragSpeed"] = castMotion.DragSpeed,
                        ["arrivalPx"] = castMotion.Arrival,
                        ["closedLoop"] = castMotion.ClosedLoop,
                        ["biteThreshold"] = biteSearch.Similarity,
                        ["biteScaleMin"] = biteSearch.MinimumScalePercent,
                        ["biteScaleMax"] = biteSearch.MaximumScalePercent,
                        ["biteRegion"] = $"{options.ReelVision.BiteRegion.X},{options.ReelVision.BiteRegion.Y} {options.ReelVision.BiteRegion.Width}x{options.ReelVision.BiteRegion.Height}",
                        ["biteCaptureIntervalMs"] = options.BiteCaptureIntervalMilliseconds,
                        ["biteTimeoutMs"] = FishingTelemetry.Round(options.BiteTimeout * 1000, 0),
                        ["whiteLine"] = new Dictionary<string, object?>
                        {
                            ["feet"] = $"{lineOptions.FeetX},{lineOptions.FeetY}",
                            ["innerRadius"] = lineOptions.InnerRadius,
                            ["outerRadius"] = lineOptions.OuterRadius,
                            ["radiusGrowth"] = lineOptions.RadiusGrowth,
                            ["arc"] = $"{lineOptions.SectorStart}-{lineOptions.ArcEnd}",
                            ["minPoints"] = lineOptions.MinimumPoints,
                            ["maxHalfWidth"] = lineOptions.MaximumHalfWidth,
                            ["topComponents"] = lineOptions.TopComponents,
                            ["feetGap"] = lineOptions.FeetGap,
                            ["lineTurn"] = options.LineTurn,
                            ["dPulse"] = $"{lineOptions.DPulseMilliseconds}/{lineOptions.DPulseIntervalMilliseconds}",
                            ["innerRing"] = lineOptions.InnerRing,
                            ["resume"] = $"{lineOptions.ResumeFrom}-{lineOptions.ResumeTo}",
                            ["turnDecayPercent"] = lineOptions.TurnDecayPercent,
                            ["weave"] = $"{lineOptions.WeavePeriodMilliseconds}/{lineOptions.WeaveMilliseconds}"
                        }
                    });
                    Log(LogLevel.Normal, "钓鱼", $"钓鱼诊断日志已开启：{telemetry.FilePath}");
                    if (failureFrames is not null)
                        Log(LogLevel.Normal, "钓鱼",
                            $"失败帧采集已开启：{failureFrames.RootDirectory}（失败时保存前后画面；每 " +
                            $"{FishingFailureFrames.SampleInterval.TotalSeconds:F0} 秒抽存一帧正常画面）");
                }
                if (ShouldWaitForFishingWindow(SafeMode, FishingInput.IsForeground(liveFrame), BackgroundReel))
                {
                    FishingPreview = null;
                    detector.Submit(new FishingDetectionRequest { Stage = frameStage });
                    ResetNavigationTabGuard();
                    ReleaseFishingInput();
                    patrol = null;
                    PauseCoastPatrol();
                    ResetCycle();
                    SetPhase(ModuleId.Fishing, "等待目标窗口回到前台");
                    await Task.Delay(100, cancellationToken);
                    continue;
                }

                var listen = options.Reel && frameStage == FishingStage.Search && clock.Elapsed >= nextBiteScan;
                var patrolModeNow = needPatrol && (patrol is not null || coast is not null);
                var showPreview = PreviewVisible;
                var radius = patrol?.Radius ?? lineOptions.OuterRadius;
                var confidence = GetInference(InferenceTask.Detection).Threshold / 100f;
                detector.Submit(new FishingDetectionRequest
                {
                    Stage = frameStage,
                    DetectFish = needsFishDetection && fish is not null,
                    DetectLine = needPatrol && !navigationTabRecovery && !useCoast && line is not null,
                    DetectCoast = needPatrol && !navigationTabRecovery && useCoast && line is not null,
                    ListenForBite = listen,
                    DetectNavigationTab = checkNavigationTab,
                    DetectFriendshipPrompt = checkFriendshipPrompt,
                    ShowPreview = showPreview,
                    FishThreshold = frameStage == FishingStage.Drag
                        ? Math.Min(confidence, DragFishDetectionThreshold)
                        : confidence,
                    FloatThreshold = options.FloatThreshold / 100f,
                    AlternateFloatThreshold = options.AlternateFloatThreshold / 100f,
                    SearchRegion = needsFishDetection && fish is not null ? findOptions.Region(patrolModeNow) : null,
                    OverlapThreshold = findOptions.OverlapThreshold,
                    IncludeFishCandidates = frameStage is FishingStage.Align or FishingStage.Cast or FishingStage.Drag or FishingStage.Bite,
                    LineThreshold = GetInference(InferenceTask.LineSegmentation).Threshold / 100f,
                    LineRadius = radius,
                    SafeMode = SafeMode,
                    FishModel = GetInference(InferenceTask.Detection),
                    LineModel = GetInference(InferenceTask.LineSegmentation),
                });

                // 咬钩阶段对时延最敏感，其余阶段放宽等待，避免检测慢时空转。
                var waitTimeout = frameStage is FishingStage.Bite or FishingStage.Reel
                    ? TimeSpan.FromMilliseconds(10)
                    : TimeSpan.FromMilliseconds(30);
                var snapshot = await detector.WaitAsync(sequence, waitTimeout, cancellationToken);
                if (snapshot is null)
                    continue;

                sequence = snapshot.FrameSequence;
                var frame = snapshot.Frame;
                var currentCapture = capture.Latest;
                if (currentCapture.Frame is null)
                {
                    if (PauseForTransientCaptureGap(currentCapture))
                    {
                        await Task.Delay(40, cancellationToken);
                        continue;
                    }

                    ReleaseFishingInput();
                    ResetCycle();
                    continue;
                }
                if (snapshot.ModelError is { } modelError && modelError != lastModelError)
                {
                    lastModelError = modelError;
                    Log(LogLevel.Error, "推理", modelError);
                }
                if (frameStage is (FishingStage.Cast or FishingStage.Drag) &&
                    castWindow != (frame.Window, frame.ProcessId))
                {
                    ReleaseFishingInput();
                    ResetCycle();
                    continue;
                }
                WindowRegion? searchRegion = snapshot.SearchRegion;
                if (lastPatrolMode != patrolModeNow)
                {
                    lastPatrolMode = patrolModeNow;
                    var region = findOptions.Region(patrolModeNow);
                    Log(LogLevel.Normal, "钓鱼",
                        $"鱼检测区域切换为{(patrolModeNow ? "寻路带" : "全屏")}｜" +
                        $"{region.X},{region.Y} {region.Width}x{region.Height}");
                }
                var now = clock.Elapsed;
                var tabConfirmationPendingForSnapshot = IsStaminaTabConfirmationPending(
                    staminaAt, confirmedStaminaTabAt, snapshot.CapturedAt);
                // 窗口内的阴性样本只消费时间戳，不触发 Tab 缺失恢复流程。
                if (tabConfirmationPendingForSnapshot && checkNavigationTab &&
                    snapshot.CapturedAt >= staminaAt &&
                    snapshot.NavigationTabCheckedAt > lastNavigationTabCheckedAt &&
                    snapshot.NavigationTabVisible is { } tabVisibleDuringStaminaCheck)
                {
                    if (tabVisibleDuringStaminaCheck)
                    {
                        confirmedStaminaTabAt = staminaAt;
                        Log(LogLevel.Normal, "钓鱼", "体力补充后两秒内检测到右下角 Tab，已确认恢复");
                        if (frameStage is not (FishingStage.Search or FishingStage.Bite))
                            lastNavigationTabCheckedAt = snapshot.NavigationTabCheckedAt;
                    }
                    else
                    {
                        lastNavigationTabCheckedAt = snapshot.NavigationTabCheckedAt;
                    }
                }

                if (monthCard?.IsDue(DateTime.Now) == true)
                {
                    Log(LogLevel.Normal, "钓鱼", "月/季卡跳过时间已到，暂停钓鱼并开始搜索");
                    fishingInputGate.Pause(ReleaseFishingInput);
                    SetPhase(ModuleId.Fishing, "月/季卡跳过");
                    try
                    {
                        monthCard.RunScheduledSearch();
                        SetPhase(ModuleId.Fishing, "月/季卡跳过后等待");
                        await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
                        monthCard.CompleteScheduledRun(DateTime.Now);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception error)
                    {
                        Log(LogLevel.Error, "钓鱼",
                            $"月/季卡跳过失败，钓鱼保持暂停：{error.GetBaseException().Message}");
                        SetPhase(ModuleId.Fishing, "月/季卡跳过失败，已暂停");
                        await Task.Delay(Timeout.Infinite, cancellationToken);
                        throw;
                    }

                    ResetAfterScheduledAction();
                    fishingInputGate.Resume();
                    Log(LogLevel.Normal, "钓鱼", "月/季卡跳过完成，从找鱼阶段重新开始");
                    continue;
                }

                // A due appointment waits for a new, visible Tab sample in Search; consume it before
                // patrol, fish-cycle or Tab-recovery logic can issue another action from this frame.
                if (frameStage == FishingStage.Search && footprintClaimDue &&
                    checkNavigationTab &&
                    snapshot.NavigationTabStage == FishingStage.Search &&
                    snapshot.NavigationTabVisible == true &&
                    snapshot.NavigationTabCheckedAt > lastNavigationTabCheckedAt)
                {
                    lastNavigationTabCheckedAt = snapshot.NavigationTabCheckedAt;
                    if (capture.Latest.Frame is not { } claimFrame ||
                        claimFrame.Window != frame.Window || claimFrame.ProcessId != frame.ProcessId ||
                        !FishingInput.IsForeground(claimFrame))
                    {
                        ReleaseFishingInput();
                        ResetCycle();
                        continue;
                    }

                    Log(LogLevel.Normal, "钓鱼", "足迹领取时间已到且检测到新的寻路 Tab，暂停钓鱼输入");
                    fishingInputGate.Pause(ReleaseFishingInput);
                    SetPhase(ModuleId.Fishing, "足迹领取");
                    try
                    {
                        await RunScheduledFootprintClaimAsync(claimFrame, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception error)
                    {
                        Log(LogLevel.Error, "钓鱼", $"足迹领取失败，钓鱼保持暂停：{error.GetBaseException().Message}");
                        SetPhase(ModuleId.Fishing, "足迹领取失败，已暂停");
                        await Task.Delay(Timeout.Infinite, cancellationToken);
                        throw;
                    }

                    nextFootprintClaimAt = FootprintClaimSchedule.NextOccurrence(
                        DateTime.Now, options.FootprintClaimTime);
                    ResetAfterScheduledAction();
                    fishingInputGate.Resume();
                    Log(LogLevel.Normal, "钓鱼", "足迹领取完成，从找鱼阶段重新开始");
                    continue;
                }

                // 白线巡逻：每 1 秒点按一次 D，按住时长由参数页「寻路 D 按住」决定。
                // 只有 A、S 都按住时才补 D；任一个松开就停发并释放。
                var dPulseWindow = options.PatrolMethod == PatrolMethod.WhiteLine && needPatrol && !SafeMode &&
                    FishingInput.IsAAndSHeld();
                if (dPulseWindow)
                {
                    if (!dPulseHolding && now >= nextDPulseAt)
                    {
                        dPulseHolding = input.PressDPulse();
                        dPulseStartedAt = now;
                        // 间隔不小于按住时长，避免还没松开就排下一次。
                        var interval = Math.Max(lineOptions.DPulseIntervalMilliseconds,
                            lineOptions.DPulseMilliseconds);
                        nextDPulseAt = now + TimeSpan.FromMilliseconds(interval);
                    }
                    if (dPulseHolding &&
                        now - dPulseStartedAt >= TimeSpan.FromMilliseconds(lineOptions.DPulseMilliseconds))
                    {
                        input.ReleaseDPulse();
                        dPulseHolding = false;
                    }
                }
                else if (dPulseHolding)
                {
                    input.ReleaseDPulse();
                    dPulseHolding = false;
                }
                // Bite 命中 Tab 时结束等咬钩并重新抛竿。
                if (frameStage == FishingStage.Bite && checkNavigationTab &&
                    snapshot.NavigationTabVisible == true &&
                    snapshot.NavigationTabCheckedAt > lastNavigationTabCheckedAt)
                {
                    lastNavigationTabCheckedAt = snapshot.NavigationTabCheckedAt;
                    if (capture.Latest.Frame is not { } tabClickFrame ||
                        tabClickFrame.Window != frame.Window || tabClickFrame.ProcessId != frame.ProcessId)
                    {
                        Log(LogLevel.Warning, "钓鱼", "等咬钩时识别到 Tab，但目标窗口已变化，跳过点击");
                        continue;
                    }

                    Log(LogLevel.Normal, "钓鱼", "等咬钩时识别到右下角 Tab，点击后等待 1 秒并重新抛竿");
                    input.Apply(tabClickFrame,
                        new FishingAction(ActionKind.PressLeft, ReelOnly: BackgroundReel), SafeMode, BackgroundReel);
                    try { await Task.Delay(50, cancellationToken); }
                    finally { input.ReleaseMouse(); }
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);

                    if (capture.Latest.Frame is not { } castFrame ||
                        castFrame.Window != frame.Window || castFrame.ProcessId != frame.ProcessId)
                    {
                        Log(LogLevel.Warning, "钓鱼", "Tab 点击后目标窗口已变化，返回找鱼阶段");
                        ResetCycle();
                        ResetNavigationTabGuard();
                        continue;
                    }

                    var castActions = cycle.RestartCast(clock.Elapsed);
                    castTarget.Reset();
                    ResetFishHeadCache();
                    castWindow = default;
                    ResetNavigationTabGuard();
                    UpdateCaptureDelay(cycle.Stage);
                    isReeling = false;
                    foreach (var action in castActions)
                        input.Apply(castFrame, action with { ReelOnly = BackgroundReel }, SafeMode, BackgroundReel);
                    SetPhase(ModuleId.Fishing, "抛竿");
                    if (cycle.LastTransition is { } tabRecastTransition)
                        LogFishingTransition(tabRecastTransition, "抛竿");
                    continue;
                }

                // 只有找鱼阶段处理「缺失 → 暂停/点击恢复」；收线阶段的采样只刷新可见性。
                if (frameStage == FishingStage.Search && options.AutoPatrol && checkNavigationTab &&
                    snapshot.NavigationTabVisible is { } tabVisible &&
                    snapshot.NavigationTabCheckedAt > lastNavigationTabCheckedAt)
                {
                    lastNavigationTabCheckedAt = snapshot.NavigationTabCheckedAt;
                    if (tabVisible)
                    {
                        if (navigationTabMissingSince.HasValue)
                        {
                            Log(LogLevel.Normal, "钓鱼", "寻路 Tab 已恢复，清空找鱼样本并继续");
                            ResetNavigationTabGuard();
                            ResetCycle();
                            patrol = null;
                            PauseCoastPatrol();
                            ReleasePatrolMovement();
                        }
                    }
                    else if (!tabConfirmationPendingForSnapshot)
                    {
                        if (!navigationTabMissingSince.HasValue)
                        {
                            navigationTabMissingSince = now;
                            Log(LogLevel.Normal, "钓鱼", "寻路时未检测到右下角 Tab，暂停巡路并继续确认");
                            patrol = null;
                            PauseCoastPatrol();
                            ReleasePatrolMovement();
                        }

                        if (navigationTabClickedAt is null &&
                            navigationTabMissingSince is { } missingSince &&
                            now - missingSince >= TimeSpan.FromSeconds(1))
                        {
                            navigationTabClickedAt = now;
                            navigationTabNextClickAt = now + TimeSpan.FromSeconds(NavigationTabRetrySeconds);
                            Log(LogLevel.Warning, "钓鱼", "右下角 Tab 连续缺失 1 秒，点击左键尝试恢复");
                            // 先看左键是否还按着：按着就先松开，等 400ms 让游戏收到抬起，再执行点击。
                            if (input.IsLeftHeld)
                            {
                                input.ReleaseMouse();
                                await Task.Delay(400, cancellationToken);
                            }
                            input.Apply(frame, new FishingAction(ActionKind.PressLeft), SafeMode, false);
                            try { await Task.Delay(50, cancellationToken); }
                            finally { input.ReleaseMouse(); }
                        }
                        else if (navigationTabClickedAt is { } clickedAt &&
                            now - clickedAt >= TimeSpan.FromSeconds(10))
                        {
                            Log(LogLevel.Error, "钓鱼", "左键点击后等待 10 秒，右下角 Tab 仍未恢复，停止钓鱼");
                            runLog?.SetStopReason("寻路 Tab 恢复失败，已停止钓鱼");
                            SetModuleRunning(ModuleId.Fishing, false);
                            throw new OperationCanceledException(cancellationToken);
                        }
                        else if (navigationTabNextClickAt is { } nextClickAt && now >= nextClickAt)
                        {
                            navigationTabNextClickAt = now + TimeSpan.FromSeconds(NavigationTabRetrySeconds);
                            Log(LogLevel.Warning, "钓鱼",
                                $"右下角 Tab 仍未恢复，间隔 {NavigationTabRetrySeconds} 秒再次点击左键");
                            input.ReleaseMouse();
                            input.Apply(frame, new FishingAction(ActionKind.PressLeft), SafeMode, false);
                            try { await Task.Delay(50, cancellationToken); }
                            finally { input.ReleaseMouse(); }
                        }
                    }
                }

                // 暂停只作用于找鱼阶段：拉线中点出「缺失」不能冻结收杆状态机。
                var navigationTabPaused = frameStage == FishingStage.Search && navigationTabMissingSince.HasValue;
                var detections = snapshot.Detections;
                var floatPosition = detections.Float;
                // 对齐阶段与抛竿/拖漂共用同一个目标选择（鱼群折叠 + tracker），对齐的鱼就是之后要抛的鱼。
                if (frameStage is FishingStage.Align or FishingStage.Cast or FishingStage.Drag)
                {
                    var lockSchoolTarget = castTarget.IsSchoolTarget;
                    var allowSwitch = frameStage == FishingStage.Drag && !lockSchoolTarget &&
                        floatPosition.HasValue && !cycle.IsDragArrivalPending;
                    var candidates = detections.FishCandidates ?? [];
                    var targets = lockSchoolTarget
                        ? candidates
                        : FishSchoolGrouping.CollapseToTargets(candidates,
                            options.FishSchoolMinimumCount, options.FishSchoolCenterDistancePixels);
                    // 首次选目标时：对齐阶段沿用确认到的鱼，抛竿/拖漂按离脚点最近。
                    var preferredOrigin = frameStage == FishingStage.Align && alignSeed is { } seed
                        ? seed
                        : new FishingPoint(lineOptions.FeetX, lineOptions.FeetY, 0);
                    var selected = castTarget.Select(targets, now, allowSwitch,
                        candidate => cycle.IsAtDragArrival(candidate, floatPosition),
                        preferredOrigin);
                    if (selected is not null)
                    {
                        alignTargetLostSince = null;
                    }
                    else if (frameStage == FishingStage.Align)
                    {
                        // 对齐时镜头转动会把鱼甩出 tracker 的关联半径，鱼检测也会偶发漏帧：
                        // 只有跟踪目标连续失配 AlignRetargetDelay 之后，才退回原始检测重新锁定离它最近的候选；
                        // 短暂漏帧时保持原目标，避免在几条轮流被检出的鱼之间来回换目标。
                        alignTargetLostSince ??= now;
                        if (detections.Fish is { } rawFish &&
                            now - alignTargetLostSince.Value >= AlignRetargetDelay &&
                            (castTarget.CurrentTarget is not { } lostTarget ||
                             FishDistance(rawFish, lostTarget.Point) <= AlignRetargetRadius))
                        {
                            castTarget.Reset();
                            selected = castTarget.Select(targets, now, allowSwitch: false,
                                candidate => cycle.IsAtDragArrival(candidate, floatPosition), rawFish);
                            if (selected is not null)
                                alignTargetLostSince = null;
                        }
                    }
                    if (castTarget.LastSwitch is not null)
                    {
                        fishHeadAnalysisSource = null;
                        fishHeadOffsetX = null;
                        fishHeadOffsetY = null;
                    }
                    var selectedTarget = selected.HasValue && castTarget.CurrentTarget is { } current
                        ? AttachFishHead(frame, current)
                        : (FishCandidate?)null;
                    detections = detections with
                    {
                        Fish = selected,
                        SelectedFish = selectedTarget
                    };
                    if (castTarget.LastSwitch is { } change)
                        Log(LogLevel.Normal, "钓鱼",
                            $"拖漂换鱼｜原鱼 {change.PreviousScore:F2} → 新鱼 {change.NewScore:F2}｜持续领先 {change.LeadTime.TotalMilliseconds:F0} ms");
                }
                // 连续两次拖漂超限后静默找鱼 3 秒：期间当没看到鱼，人继续巡线走。
                var fishMuted = clock.Elapsed < fishMuteUntil;
                var fishPosition = fishMuted ? null : detections.Fish;
                var fishSighted = !fishMuted && cycle.HasRecentFishHit(now);
                if (telemetry is not null && telemetrySightedAt != TimeSpan.Zero && !fishSighted)
                {
                    telemetry.Emit("sighting_end", new Dictionary<string, object?>
                    {
                        ["att"] = telemetryAttempt,
                        ["durMs"] = FishingTelemetry.Round((now - telemetrySightedAt).TotalMilliseconds, 0),
                        ["confirmed"] = telemetrySightingConfirmed,
                        ["stage"] = cycle.Stage.ToString()
                    });
                    telemetrySightedAt = TimeSpan.Zero;
                    telemetrySightingConfirmed = false;
                }
                var direction = snapshot.Direction;
                var patrolPreview = snapshot.Patrol;
                var coastObservation = snapshot.Coast;
                if (needPatrol && !navigationTabPaused && snapshot.LineReady && !fishSighted)
                {
                    CoastlineDecision decision;
                    if (coastObservation is { } observation)
                    {
                        coast ??= new CoastlinePatrol(coastOptions);
                        coastPatrolActive = true;
                        decision = coast.Update(observation, now, SafeMode);
                        if (decision.Phase != lastCoastPhase)
                        {
                            lastCoastPhase = decision.Phase;
                            // 只在换向或进入"找海岸/扫描海岸"时回报，避免绕码头阶段刷屏。
                            if (decision.DirectionChanged || decision.Phase is "寻找海岸" or "扫描海岸")
                                Log(LogLevel.Normal, "钓鱼", decision.Phase);
                        }
                    }
                    else if (useCoast)
                    {
                        // 海钓也可能拿到"上一轮没请求海岸检测"的滞后快照；此时原地等待，
                        // 不能退回白线巡线，否则状态栏会闪"寻找白线"，持续缺失还会误判白线丢失。
                        patrol = null;
                        decision = new(MovementKeys.None, 0, "等待海岸");
                    }
                    else
                    {
                        PauseCoastPatrol();
                        patrol ??= new WhiteLinePatrol(lineOptions);
                        var white = patrol.Update(direction, now, SafeMode, options.LineTurn);
                        decision = new(white.Keys,
                            white.Turn ? (white.TurnLeft ? -white.TurnAmount : white.TurnAmount) : 0,
                            white.Keys == MovementKeys.None ? "寻找白线" : "沿白线巡线", white.Stop);
                    }
                    if (!patrolPulledDown)
                    {
                        patrolPulledDown = true;
                        var pullDownCounts = (int)Math.Clamp(FishingCycle.InitialDown * options.MouseScaleY * .5, -1000, 1000);
                        // 每次开始寻路前先把视角下压一次（位移减半，同样按 MouseScaleY 缩放），本帧不走位。
                        input.Apply(frame, new FishingAction(ActionKind.Move, 0, pullDownCounts),
                            SafeMode, false);
                        if (telemetry is not null)
                        {
                            telemetryPullDowns++;
                            telemetry.Emit("patrol_pulldown", new Dictionary<string, object?>
                            {
                                ["n"] = telemetryPullDowns,
                                ["my"] = pullDownCounts,
                                ["stopping"] = decision.Stop
                            });
                        }
                        if (!decision.Stop)
                            decision = new(MovementKeys.None, 0, "寻路前压低视角");
                    }
                    // 横向键（A/D）常按；纵向修正（W/S）按离岸距误差拆成点按/短按/按住，
                    // 由独立键盘线程执行，脉冲走完并等到新帧才继续判断。
                    var lateral = decision.Keys & (MovementKeys.Left | MovementKeys.Right);
                    var vertical = decision.Keys & (MovementKeys.Forward | MovementKeys.Back);
                    var gapError = coastObservation?.Gap is { } gapValue
                        ? (int)Math.Round(gapValue - coastOptions.ShoreGap)
                        : 0;
                    // 绕码头是定时序列，必须整段长按；白线模式的 S/A 也是持续巡线键。
                    // 只有海岸正常巡线才把 W/S 按离岸距拆成点按/短按。
                    var (pulseKind, pulseMs) = decision.DockDetour
                        ? (Kind: VerticalPulseKind.Hold, Milliseconds: 0)
                        : coastObservation is not null
                            ? VerticalPulseFor(Math.Abs(gapError), vertical)
                            : vertical == MovementKeys.None
                                ? (Kind: VerticalPulseKind.None, Milliseconds: 0)
                                : (Kind: VerticalPulseKind.Hold, Milliseconds: 0);
                    // 海钓寻路超过设定秒数没识别到鱼：按巡路方向水平挪一下鼠标，换个视角再找。
                    if (useCoast && !SafeMode && fish is not null)
                    {
                        if (snapshot.Detections.Fish is not null)
                        {
                            lastFishSeenAt = now;
                        }
                        else if (now - lastFishSeenAt >= TimeSpan.FromSeconds(coastOptions.NoFishNudgeSeconds))
                        {
                            var nudgeDirection = coastOptions.Direction switch
                            {
                                CoastlineDirection.Left => -1,
                                CoastlineDirection.Right => 1,
                                _ => (decision.Keys & MovementKeys.Left) != 0 ? -1 : 1
                            };
                            FishingInput.MoveRelativeMouse(
                                nudgeDirection * Math.Max(1, coastOptions.NoFishNudgePixels), 0);
                            lastFishSeenAt = now;
                        }
                    }
                    keyboard?.Drive(new MovementIntent(
                        lateral, vertical, pulseKind, pulseMs, snapshot.FrameSequence,
                        !SafeMode && FishingInput.IsForeground(frame)));
                    patrolMovementUntil = 0;

                    // 转向交给独立鼠标线程：主循环只给速度，线程按发送周期平滑发出。
                    // 安全模式完全不控制键鼠：转向速度恒为零。
                    if (!SafeMode && decision.Turn != 0)
                    {
                        var turnDelta = lastCoastTurnAt == TimeSpan.Zero
                            ? 0.033
                            : Math.Max(0.016, (now - lastCoastTurnAt).TotalSeconds);
                        lastCoastTurnAt = now;
                        mouseMotion?.SetTargetSpeed(
                            decision.Turn * options.MouseScaleX * CoastTurnScale / turnDelta);
                    }
                    else
                    {
                        lastCoastTurnAt = now;
                        mouseMotion?.SetTargetSpeed(0);
                    }
                    if (decision.Stop)
                    {
                        Log(LogLevel.Warning, "钓鱼", $"{decision.Phase}，已停止巡线");
                        keyboard?.StopAll();
                        mouseMotion?.StopImmediate();
                        patrol = null;
                        PauseCoastPatrol();
                        searchCooldown = now + TimeSpan.FromSeconds(2);
                        patrolPulledDown = false;
                    }
                    // 开了奔跑就全程按住 Shift：含纯 W/S 岸距修正，也含绕码头的 S/D/W 序列。
                    // 只有停止巡线（decision.Stop）或安全模式才松。
                    keyboard?.SetSprint(!SafeMode && options.Sprint && !decision.Stop);
                    SetPhase(ModuleId.Fishing, decision.Phase);
                }
                else if (patrol is not null || coastPatrolActive)
                {
                    var stopReason = !needPatrol
                        ? frameStage == FishingStage.Search ? "检测冷却中" : "已离开找鱼阶段"
                        : !snapshot.LineReady ? "巡线模型未就绪" : "已检测到目标";
                    if (telemetry is not null && stopReason == "已检测到目标")
                    {
                        var (sightSamples, sightHits) = cycle.SightingWindowCounts(now);
                        telemetrySightingStops++;
                        telemetrySightedAt = now;
                        telemetrySightingConfirmed = false;
                        telemetry.Emit("sighting_stop", new Dictionary<string, object?>
                        {
                            ["att"] = telemetryAttempt,
                            ["samples"] = sightSamples,
                            ["hits"] = sightHits,
                            ["windowMs"] = findOptions.SightingWindowMilliseconds,
                            ["hitPercent"] = findOptions.SightingHitPercent,
                            ["patrol"] = patrol is not null,
                            ["region"] = searchRegion is { } sightRegion
                                ? $"{sightRegion.X},{sightRegion.Y} {sightRegion.Width}x{sightRegion.Height}" : null
                        });
                    }
                    Log(LogLevel.Normal, "钓鱼",
                        $"停止{(useCoast ? "海岸巡逻" : "白线巡线")}（{stopReason}）");
                    patrol = null;
                    PauseCoastPatrol();
                    ReleasePatrolMovement();   // 内部 StopAll 会一并松开 Shift
                    // 巡线退出时必须把鼠标目标速度清零，否则会保持最后一次转向速度一直横移。
                    mouseMotion?.StopImmediate();
                    patrolPulledDown = false;
                }
                else
                {
                    mouseMotion?.StopImmediate();
                    keyboard?.StopAll();
                }

                var stage = cycle.Stage;
                if (stage != FishingStage.Reel)
                {
                    loggedNewCatchCue = null;
                    shimmerCatchRecorded = false;
                }
                var biteRecognitionElapsed = snapshot.BiteRecognitionElapsed;
                // 画面抓取时刻换算到主循环时钟：对齐阶段据此判断画面是否已经包含上次转向的效果。
                TimeSpan? frameCapturedAt = frame.CapturedAtTimestamp != 0
                    ? now - Stopwatch.GetElapsedTime(frame.CapturedAtTimestamp)
                    : null;
                if (frameCapturedAt < TimeSpan.Zero)
                    frameCapturedAt = TimeSpan.Zero;
                // 对齐/拖漂阶段可能已重新选定目标鱼，状态机必须看到筛选后的坐标。
                var observed = snapshot.Observation with
                {
                    Fish = fishPosition,
                    Float = floatPosition,
                    FishTarget = detections.SelectedFish,
                    CapturedAt = frameCapturedAt
                };
                var biteDetectedAt = observed.Bite ? snapshot.CapturedAt : (long?)null;
                cancellationToken.ThrowIfCancellationRequested();
                var activeCapture = capture.Latest;
                if (activeCapture.Frame is not { } active ||
                    active.Window != frame.Window || active.ProcessId != frame.ProcessId)
                {
                    // 先判是否只是截图瞬态缺帧：此时不能提前松手（Cast/Drag 里松左键=出钩），交给 Pause 内部按阶段决定。
                    if (PauseForTransientCaptureGap(activeCapture))
                    {
                        await Task.Delay(40, cancellationToken);
                        continue;
                    }

                    ReleaseFishingInput();
                    ResetCycle();
                    continue;
                }
                if (PreviewVisible && showPreview)
                    FishingPreview = new(frame, detections, patrolPreview, direction, coastObservation?.Heading,
                        radius, Environment.TickCount64, searchRegion);
                now = clock.Elapsed;
                failureFrames?.Add(frame, now, frameStage.ToString());
                // 正常画面定期抽样：补齐非失败场景的训练数据（收线阶段界面会遮挡画面，跳过）。
                if (failureFrames is not null && frameStage != FishingStage.Reel && now >= nextFailureSampleAt)
                {
                    nextFailureSampleAt = now + FishingFailureFrames.SampleInterval;
                    failureFrames.SaveSample(telemetryAttempt, frame, frameStage.ToString(), PreLabelFailureFrame);
                }
                if (telemetry is not null)
                {
                    // 主循环节拍与「抓帧 → 快照产出」时延，是判断视角/拖漂跟手程度的基础数据。
                    telemetryLastTickMs = telemetryLastLoopAt == TimeSpan.Zero ? 0 : (now - telemetryLastLoopAt).TotalMilliseconds;
                    telemetryLastLoopAt = now;
                    if (telemetryLastTickMs is > 0 and < 5000)
                    {
                        telemetryTickSumMs += telemetryLastTickMs;
                        telemetryTickMaxMs = Math.Max(telemetryTickMaxMs, telemetryLastTickMs);
                        telemetryTickCount++;
                    }
                    if (frame.CapturedAtTimestamp != 0)
                    {
                        telemetryLastLatencyMs = Stopwatch.GetElapsedTime(frame.CapturedAtTimestamp, snapshot.CapturedAt).TotalMilliseconds;
                        if (telemetryLastLatencyMs is >= 0 and < 5000)
                        {
                            telemetryLatencySumMs += telemetryLastLatencyMs;
                            telemetryLatencyMaxMs = Math.Max(telemetryLatencyMaxMs, telemetryLastLatencyMs);
                            telemetryLatencyCount++;
                        }
                    }
                }
                if (runLog is not null && runLog.ObserveRedLine(stage, observed.RedLine))
                    Log(LogLevel.Normal, "钓鱼", "检测到红线");
                if (runLog is not null && stage == FishingStage.Reel &&
                    observed.NewCatchCue is { } cue && loggedNewCatchCue is null)
                {
                    loggedNewCatchCue = cue;
                    Log(LogLevel.Normal, "钓鱼", $"新收获对话模板命中：{cue}，开始点击识别区域");
                }
                if (stage == FishingStage.Reel && observed.ShimmerDetected && !shimmerCatchRecorded)
                {
                    shimmerCatchRecorded = true;
                    RecordShimmerScreenshot(LatestRecognizedFish ?? "未识别鱼种", frame);
                }
                FishingAction[] actions = navigationTabPaused ? [] : cycle.Tick(observed, now);
                var tickActions = actions;
                // 一次尝试以失败告终回到找鱼（拖漂超限、多次凑近仍抛不到、水漂反复丢失、12 秒没咬钩、
                // 拖漂中鱼消失超时、对齐时鱼丢失、收线超时）：先暂停找鱼几秒，人沿巡逻线走开一点再继续找。
                // 否则眼前的鱼 0.2~0.3 秒后就会被立刻重新确认，同一条不咬钩/拖不到/够不到的鱼会被连续反复尝试。
                if (cycle.Stage == FishingStage.Search &&
                    cycle.LastTransition is { Reason: FishingTransitionReason reason } &&
                    reason is FishingTransitionReason.DragLimit or FishingTransitionReason.CastUnreachable
                        or FishingTransitionReason.FloatLost or FishingTransitionReason.FloatMisplaced
                        or FishingTransitionReason.BiteTimeout
                        or FishingTransitionReason.DragFishLostTimeout or FishingTransitionReason.FishLost
                        or FishingTransitionReason.AlignStuck
                        or FishingTransitionReason.ReelTimeout)
                {
                    fishMuteUntil = clock.Elapsed + FishSearchMute;
                    Log(LogLevel.Normal, "钓鱼",
                        $"{FishingGiveUpReason(reason)}，放弃这条鱼并暂停找鱼 {FishSearchMute.TotalSeconds:F0} 秒");
                }
                var transition = navigationTabPaused ? null : cycle.LastTransition;
                if (transition is { Reason: FishingTransitionReason.CastAligned })
                {
                    castProbePressedAt = now;
                    castProbePending = failureFrames is not null;
                }
                else if (cycle.Stage == FishingStage.Cast && castProbePending &&
                    now - castProbePressedAt >= CastProbeDelay)
                {
                    // 抛竿探针帧：按下约 0.3 秒后还停在 Cast（没出圈/还没圈）才存一帧，
                    // 用来确认「按了左键却没反应」时游戏画面是收杆动画、红圈还是别的。
                    castProbePending = false;
                    failureFrames?.SaveCastProbe(telemetryAttempt, frame, frameStage.ToString(),
                        now - castProbePressedAt, PreLabelFailureFrame);
                }
                else if (cycle.Stage != FishingStage.Cast)
                {
                    castProbePending = false;
                }

                // 新一次尝试确认到目标：重置目标跟踪，记下确认到的鱼作为对齐选目标的种子。
                if (transition?.Reason == FishingTransitionReason.FishLocated)
                {
                    alignSeed = observed.Fish;
                    alignTargetLostSince = null;
                    castTarget.Reset();
                }
                else if (transition?.Reason == FishingTransitionReason.ApproachNeeded)
                {
                    // 凑近会改变站位和视角：重新选离脚点最近的鱼。
                    alignSeed = null;
                    alignTargetLostSince = null;
                    castTarget.Reset();
                }
                if (stage == FishingStage.Align && cycle.Stage == FishingStage.Cast)
                    castWindow = (frame.Window, frame.ProcessId);
                if (stage is (FishingStage.Cast or FishingStage.Drag) &&
                    cycle.Stage is not (FishingStage.Cast or FishingStage.Drag))
                {
                    castTarget.Reset();
                    alignSeed = null;
                    ResetFishHeadCache();
                    castWindow = default;
                }
                TimeSpan? bitePressElapsed = null;
                if (transition is { Reason: FishingTransitionReason.BiteDetected } &&
                    biteDetectedAt is { } detectedAt && actions.Length == 1 &&
                    actions[0].Kind == ActionKind.PressLeft)
                {
                    var heldBeforeBitePress = input.IsLeftHeld;
                    input.Apply(frame, actions[0], SafeMode, BackgroundReel);
                    LogLeftAction(actions[0], observed, transition, stage, telemetryAttempt, SafeMode, BackgroundReel,
                        heldBeforeBitePress);
                    bitePressElapsed = Stopwatch.GetElapsedTime(detectedAt);
                    actions = [];
                }
                if (telemetry is not null)
                {
                    var modelKey = $"{fish?.CurrentFile}|{fish?.Current?.Backend}|{line?.CurrentFile}|{line?.Current?.Backend}";
                    if (modelKey != telemetryModelKey && (fish?.CurrentFile is not null || line?.CurrentFile is not null))
                    {
                        telemetryModelKey = modelKey;
                        telemetry.Emit("models", new Dictionary<string, object?>
                        {
                            ["fish"] = fish?.CurrentFile ?? fish?.Current?.Model,
                            ["fishBackend"] = fish?.Current?.Backend.ToString(),
                            ["line"] = line?.CurrentFile ?? line?.Current?.Model,
                            ["lineBackend"] = line?.Current?.Backend.ToString()
                        });
                    }

                    var cursorPosition = FishingInput.CursorPosition();
                    var cursorText = cursorPosition is { } cursorPoint ? $"{cursorPoint.X},{cursorPoint.Y}" : null;
                    // 本条循环的尝试号：转入 Search 的收尾拍会先 EndAttempt 清零，逐拍日志仍记到所属尝试上。
                    var tickAttempt = telemetryAttempt;
                    if (transition is { } telemTransition)
                    {
                        if (telemTransition.Reason == FishingTransitionReason.FishLocated && telemetryAttempt == 0)
                        {
                            ResetAttemptTelemetry();
                            telemetryAttempt = ++telemetryAttemptsStarted;
                            failureFrames?.BeginAttempt();
                            failureFrames?.Mark("confirm", frame, now, stage.ToString());
                            telemetryAttemptStartedAt = now;
                            telemetrySightingConfirmed = telemetrySightedAt != TimeSpan.Zero;
                            telemetry.Emit("attempt_start", new Dictionary<string, object?>
                            {
                                ["att"] = telemetryAttempt,
                                ["searchSamples"] = cycle.SearchWindowSamples,
                                ["searchHits"] = cycle.SearchWindowHits,
                                ["searchSpanMs"] = FishingTelemetry.Round(cycle.SearchWindowSpan(now).TotalMilliseconds, 0),
                                ["searchSpreadPx"] = FishingTelemetry.Round(cycle.SearchHitSpread),
                                ["searchRegion"] = searchRegion is { } findRegion
                                    ? $"{findRegion.X},{findRegion.Y} {findRegion.Width}x{findRegion.Height}" : null,
                                ["fishX"] = TelemetryRound(observed.Fish?.X),
                                ["fishY"] = TelemetryRound(observed.Fish?.Y),
                                ["sightingMs"] = telemetrySightedAt == TimeSpan.Zero ? null
                                    : FishingTelemetry.Round((now - telemetrySightedAt).TotalMilliseconds, 0)
                            });
                        }

                        var fromName = stage.ToString();
                        telemetryStageMs[fromName] = telemetryStageMs.GetValueOrDefault(fromName) +
                            telemTransition.StageElapsed.TotalMilliseconds;
                        var telemFields = new Dictionary<string, object?>
                        {
                            ["att"] = telemetryAttempt,
                            ["from"] = fromName,
                            ["to"] = cycle.Stage.ToString(),
                            ["reason"] = telemTransition.Reason.ToString(),
                            ["elapsedMs"] = FishingTelemetry.Round(telemTransition.StageElapsed.TotalMilliseconds, 0),
                            ["cur"] = cursorText
                        };
                        if (telemTransition.Evidence is { } evidence)
                            telemFields["evidence"] = evidence;
                        switch (telemTransition.Reason)
                        {
                            case FishingTransitionReason.CastAligned:
                                telemetryCastPresses++;
                                failureFrames?.Mark("cast", frame, now, stage.ToString());
                                if (observed.Fish is { } alignedFish)
                                {
                                    telemFields["fishX"] = TelemetryRound(alignedFish.X);
                                    telemFields["fishY"] = TelemetryRound(alignedFish.Y);
                                }
                                if (castTarget.CurrentTarget is { } chosenTarget)
                                {
                                    telemFields["targetX"] = TelemetryRound(chosenTarget.Point.X);
                                    telemFields["targetY"] = TelemetryRound(chosenTarget.Point.Y);
                                    telemFields["targetW"] = TelemetryRound(chosenTarget.Width);
                                    telemFields["targetH"] = TelemetryRound(chosenTarget.Height);
                                    telemFields["targetScore"] = TelemetryRound(chosenTarget.Score, 3);
                                    telemFields["sameTarget"] = observed.Fish is { } alignedFishPoint &&
                                        Math.Abs(alignedFishPoint.X - chosenTarget.Point.X) <= Math.Max(24, chosenTarget.Width * .5) &&
                                        Math.Abs(alignedFishPoint.Y - chosenTarget.Point.Y) <= Math.Max(24, chosenTarget.Height * .5);
                                }
                                break;
                            case FishingTransitionReason.FloatLocated:
                                failureFrames?.Mark("float", frame, now, stage.ToString());
                                if (floatPosition is { } locatedFloat)
                                {
                                    telemFields["floatX"] = TelemetryRound(locatedFloat.X);
                                    telemFields["floatY"] = TelemetryRound(locatedFloat.Y);
                                    telemFields["floatClass"] = locatedFloat.ClassId;
                                }
                                telemFields["targetX"] = TelemetryRound(observed.FishTarget?.Point.X);
                                telemFields["targetY"] = TelemetryRound(observed.FishTarget?.Point.Y);
                                break;
                            case FishingTransitionReason.FloatTimeout:
                                telemetryCastTimeouts++;
                                break;
                            case FishingTransitionReason.DragAligned:
                            case FishingTransitionReason.DragFishLost:
                                {
                                    failureFrames?.Mark("release", frame, now, stage.ToString());
                                    // 鱼丢失兜底那条路径状态机内部用的是上一次拖漂目标，这里也取最近一次看到的目标。
                                    var releaseTarget = observed.FishTarget ?? telemetryLastDragTarget;
                                    var releaseBobber = floatPosition;
                                    double? releaseEdge = releaseTarget is { } edgeTarget && releaseBobber is { } edgeBobber
                                        ? TelemetryEdgeDistance(edgeTarget, edgeBobber) : null;
                                    if (releaseEdge is { } edgeValue)
                                        telemetryDragMinEdge = double.IsNaN(telemetryDragMinEdge)
                                            ? edgeValue : Math.Min(telemetryDragMinEdge, edgeValue);
                                    FishingPoint? finalTarget = releaseTarget is { } final ? final.HeadPoint ?? final.Point : null;
                                    if (finalTarget is { } biteAnchor)
                                    {
                                        // 落点作为咬钩阶段的参照点：之后逐拍看鱼候选还在不在它附近（判断不咬钩时鱼是否游走）。
                                        telemetryBiteAnchorX = biteAnchor.X;
                                        telemetryBiteAnchorY = biteAnchor.Y;
                                        telemetryBiteNearMinPx = double.NaN;
                                        telemetryBiteNearLastPx = double.NaN;
                                        telemetryBiteNearTicks = 0;
                                        telemetryBiteNearCloseTicks = 0;
                                    }
                                    var releaseCastMotion = options.CastMotion ?? new();
                                    var releaseFields = new Dictionary<string, object?>
                                    {
                                        ["att"] = telemetryAttempt,
                                        ["mode"] = telemTransition.Reason == FishingTransitionReason.DragAligned
                                            ? "arrival" : "fish_lost_reach",
                                        ["edgePx"] = TelemetryRound(releaseEdge),
                                        ["arrivalPx"] = releaseCastMotion.Arrival,
                                        ["fishX"] = TelemetryRound(releaseTarget?.Point.X),
                                        ["fishY"] = TelemetryRound(releaseTarget?.Point.Y),
                                        ["fishW"] = TelemetryRound(releaseTarget?.Width),
                                        ["fishH"] = TelemetryRound(releaseTarget?.Height),
                                        ["headX"] = TelemetryRound(releaseTarget?.HeadPoint?.X),
                                        ["headY"] = TelemetryRound(releaseTarget?.HeadPoint?.Y),
                                        ["bobX"] = TelemetryRound(releaseBobber?.X),
                                        ["bobY"] = TelemetryRound(releaseBobber?.Y),
                                        ["finalX"] = TelemetryRound(finalTarget?.X),
                                        ["finalY"] = TelemetryRound(finalTarget?.Y),
                                        ["nudgeX"] = finalTarget is { } nudgeTarget && releaseBobber is { } nudgeBobber
                                            ? (int)Math.Clamp((int)((nudgeTarget.X - nudgeBobber.X) * .5) * options.MouseScaleX, -1000, 1000)
                                            : 0,
                                        ["nudgeY"] = finalTarget is { } nudgeTargetY && releaseBobber is { } nudgeBobberY
                                            ? (int)Math.Clamp((int)((nudgeTargetY.Y - nudgeBobberY.Y) * .5) * options.MouseScaleY, -1000, 1000)
                                            : 0
                                    };
                                    telemetry.Emit("release", releaseFields);
                                }
                                break;
                            case FishingTransitionReason.BiteDetected:
                                telemFields["biteScore"] = observed.BiteScore is { } detectedScore
                                    ? FishingTelemetry.Round(detectedScore, 3) : null;
                                telemFields["biteTicks"] = telemetryBiteTicks;
                                telemFields["biteMaxScore"] = telemetryBiteMaxScore < 0
                                    ? null : FishingTelemetry.Round(telemetryBiteMaxScore, 3);
                                telemFields["recognitionMs"] = snapshot.BiteRecognitionElapsed is { } recognition
                                    ? FishingTelemetry.Round(recognition.TotalMilliseconds, 0) : null;
                                telemFields["pressMs"] = bitePressElapsed is { } press
                                    ? FishingTelemetry.Round(press.TotalMilliseconds) : null;
                                telemFields["bitePxMin"] = double.IsNaN(telemetryBiteFishPxMin)
                                    ? null : FishingTelemetry.Round(telemetryBiteFishPxMin);
                                telemFields["bitePxLast"] = double.IsNaN(telemetryBiteFishPxLast)
                                    ? null : FishingTelemetry.Round(telemetryBiteFishPxLast);
                                AddBiteAnchorFields(telemFields);
                                break;
                            case FishingTransitionReason.BiteTimeout:
                                telemFields["biteTicks"] = telemetryBiteTicks;
                                telemFields["biteMaxScore"] = telemetryBiteMaxScore < 0
                                    ? null : FishingTelemetry.Round(telemetryBiteMaxScore, 3);
                                telemFields["bitePxMin"] = double.IsNaN(telemetryBiteFishPxMin)
                                    ? null : FishingTelemetry.Round(telemetryBiteFishPxMin);
                                telemFields["bitePxLast"] = double.IsNaN(telemetryBiteFishPxLast)
                                    ? null : FishingTelemetry.Round(telemetryBiteFishPxLast);
                                AddBiteAnchorFields(telemFields);
                                telemFields["fishX"] = TelemetryRound(observed.Fish?.X);
                                telemFields["fishY"] = TelemetryRound(observed.Fish?.Y);
                                telemFields["floatX"] = TelemetryRound(floatPosition?.X);
                                telemFields["floatY"] = TelemetryRound(floatPosition?.Y);
                                telemFields["floatClass"] = floatPosition?.ClassId;
                                break;
                        }
                        telemetry.Emit("transition", telemFields);

                        if (cycle.Stage == FishingStage.Bite)
                            telemetryBiteEnteredAt = now;
                        if (telemTransition.Reason is FishingTransitionReason.NewCatch or FishingTransitionReason.ToolVisible)
                        {
                            telemetryCaught++;
                            EndAttempt("caught", telemTransition.Reason.ToString());
                        }
                        else if (cycle.Stage == FishingStage.Search)
                        {
                            var failedAttempt = telemetryAttempt;
                            EndAttempt("failed", telemTransition.Reason.ToString());
                            if (failureFrames is not null)
                            {
                                var queued = failureFrames.SaveFailure(failedAttempt,
                                    telemTransition.Reason.ToString(), stage.ToString(), cycle.Stage.ToString(),
                                    telemFields, frame, now, stage.ToString(), PreLabelFailureFrame);
                                if (queued > 0)
                                    Log(LogLevel.Normal, "钓鱼",
                                        $"失败帧已保存（{telemTransition.Reason}，{queued} 帧）：{failureFrames.RootDirectory}");
                                else if (queued < 0 && !loggedFailureFrameCap)
                                {
                                    loggedFailureFrameCap = true;
                                    Log(LogLevel.Warning, "钓鱼",
                                        $"失败帧已达单次运行上限 {FishingFailureFrames.DefaultMaximumFramesPerRun} 帧，本次运行不再保存");
                                }
                            }
                        }
                    }

                    // 调整视角与拖漂是调参重点：逐拍记录目标位置、实际发出的位移与检测流水线时延。
                    if (stage == FishingStage.Align)
                    {
                        var (kind, moveX, moveY, holdMs) = TelemetryActions(tickActions);
                        telemetryAlignTicks++;
                        if (kind.Contains("move", StringComparison.Ordinal))
                        {
                            telemetryAlignMoves++;
                            telemetryAlignSentX += moveX;
                        }
                        if (kind.Contains("forward", StringComparison.Ordinal) ||
                            kind.Contains("approach", StringComparison.Ordinal))
                            telemetryAlignForwards++;
                        if (kind.Contains("approach", StringComparison.Ordinal))
                            telemetryAlignApproaches++;
                        var fishNow = observed.Fish;
                        var inBand = fishNow is { } bandFish &&
                            (bandFish.X / 19.2 >= options.LeftStart && bandFish.X / 19.2 <= options.LeftEnd ||
                             bandFish.X / 19.2 >= options.RightStart && bandFish.X / 19.2 <= options.RightEnd);
                        var alignCandidate = observed.FishTarget;
                        telemetry.Emit("align_tick", new Dictionary<string, object?>
                        {
                            ["att"] = tickAttempt,
                            ["tMs"] = FishingTelemetry.Round((now - telemetryAttemptStartedAt).TotalMilliseconds, 0),
                            ["fishX"] = TelemetryRound(fishNow?.X),
                            ["fishY"] = TelemetryRound(fishNow?.Y),
                            ["fishW"] = TelemetryRound(alignCandidate?.Width),
                            ["fishH"] = TelemetryRound(alignCandidate?.Height),
                            ["fishScore"] = TelemetryRound(alignCandidate?.Score, 3),
                            ["posPct"] = fishNow is { } positioned ? FishingTelemetry.Round(positioned.X / 19.2, 2) : null,
                            ["centered"] = cycle.IsCentered,
                            ["inBand"] = inBand,
                            ["dwellMs"] = cycle.AlignmentReadySince is { } readySince
                                ? FishingTelemetry.Round((now - readySince).TotalMilliseconds, 0) : null,
                            ["act"] = kind,
                            ["mx"] = moveX,
                            ["my"] = moveY,
                            ["holdMs"] = holdMs,
                            ["tickMs"] = FishingTelemetry.Round(telemetryLastTickMs),
                            ["latMs"] = FishingTelemetry.Round(telemetryLastLatencyMs),
                            ["cur"] = cursorText
                        });
                    }
                    else if (stage == FishingStage.Cast)
                    {
                        // 等水漂期间逐拍记录：水漂是否检出、原始最高分、光标位置，用来定位 FloatTimeout 的原因。
                        telemetry.Emit("cast_tick", new Dictionary<string, object?>
                        {
                            ["att"] = tickAttempt,
                            ["tMs"] = FishingTelemetry.Round((now - telemetryAttemptStartedAt).TotalMilliseconds, 0),
                            ["floatX"] = TelemetryRound(floatPosition?.X),
                            ["floatY"] = TelemetryRound(floatPosition?.Y),
                            ["floatClass"] = floatPosition?.ClassId,
                            ["floatTop"] = detections.FloatScore is { } topFloat
                                ? FishingTelemetry.Round(topFloat, 3) : null,
                            ["floatBest"] = detections.BestFloatScore is { } bestFloat
                                ? FishingTelemetry.Round(bestFloat, 3) : null,
                            ["tickMs"] = FishingTelemetry.Round(telemetryLastTickMs),
                            ["latMs"] = FishingTelemetry.Round(telemetryLastLatencyMs),
                            ["cur"] = cursorText
                        });
                    }
                    else if (stage == FishingStage.Drag)
                    {
                        var (kind, moveX, moveY, _) = TelemetryActions(tickActions);
                        var dragTarget = observed.FishTarget ?? detections.SelectedFish;
                        var dragBobber = floatPosition;
                        if (dragTarget is { } trackedTarget)
                            telemetryLastDragTarget = trackedTarget;
                        double? dragEdge = dragTarget is { } edgeTarget && dragBobber is { } edgeBobber
                            ? TelemetryEdgeDistance(edgeTarget, edgeBobber) : null;
                        telemetryDragTicks++;
                        if (kind.Contains("move", StringComparison.Ordinal))
                        {
                            telemetryDragMoves++;
                            telemetryDragSentX += moveX;
                            telemetryDragSentY += moveY;
                        }
                        if (dragTarget is null || dragBobber is null)
                            telemetryDragMissing++;
                        else if (dragEdge is { } currentEdge)
                            telemetryDragMinEdge = double.IsNaN(telemetryDragMinEdge)
                                ? currentEdge : Math.Min(telemetryDragMinEdge, currentEdge);
                        telemetry.Emit("drag_tick", new Dictionary<string, object?>
                        {
                            ["att"] = tickAttempt,
                            ["tMs"] = FishingTelemetry.Round((now - telemetryAttemptStartedAt).TotalMilliseconds, 0),
                            ["fishX"] = TelemetryRound(dragTarget?.Point.X),
                            ["fishY"] = TelemetryRound(dragTarget?.Point.Y),
                            ["fishW"] = TelemetryRound(dragTarget?.Width),
                            ["fishH"] = TelemetryRound(dragTarget?.Height),
                            ["fishScore"] = TelemetryRound(dragTarget?.Score, 3),
                            ["headX"] = TelemetryRound(dragTarget?.HeadPoint?.X),
                            ["headY"] = TelemetryRound(dragTarget?.HeadPoint?.Y),
                            ["bobX"] = TelemetryRound(dragBobber?.X),
                            ["bobY"] = TelemetryRound(dragBobber?.Y),
                            ["bobClass"] = dragBobber?.ClassId,
                            ["floatTop"] = detections.FloatScore is { } dragFloat
                                ? FishingTelemetry.Round(dragFloat, 3) : null,
                            ["floatBest"] = detections.BestFloatScore is { } dragBestFloat
                                ? FishingTelemetry.Round(dragBestFloat, 3) : null,
                            ["edgePx"] = TelemetryRound(dragEdge),
                            ["offX"] = TelemetryRound(dragTarget is { } offTarget && dragBobber is { } offBobber
                                ? offTarget.Point.X + 30 - offBobber.X : null),
                            ["offY"] = TelemetryRound(dragTarget is { } offTargetY && dragBobber is { } offBobberY
                                ? offTargetY.Point.Y - 30 - offBobberY.Y : null),
                            ["act"] = kind,
                            ["mx"] = moveX,
                            ["my"] = moveY,
                            ["tickMs"] = FishingTelemetry.Round(telemetryLastTickMs),
                            ["latMs"] = FishingTelemetry.Round(telemetryLastLatencyMs),
                            ["cur"] = cursorText
                        });
                    }
                    else if (stage == FishingStage.Bite)
                    {
                        telemetryBiteTicks++;
                        if (observed.BiteScore is { } biteScore && biteScore > telemetryBiteMaxScore)
                        {
                            telemetryBiteMaxScore = biteScore;
                            telemetryBiteMaxAtMs = telemetryBiteEnteredAt == TimeSpan.Zero
                                ? 0 : (now - telemetryBiteEnteredAt).TotalMilliseconds;
                        }
                        if (observed.Fish is { } biteFish && floatPosition is { } biteBobber)
                        {
                            var bitePx = Math.Sqrt(
                                Math.Pow(biteFish.X - biteBobber.X, 2) + Math.Pow(biteFish.Y - biteBobber.Y, 2));
                            telemetryBiteFishPxLast = bitePx;
                            telemetryBiteFishPxMin = double.IsNaN(telemetryBiteFishPxMin)
                                ? bitePx : Math.Min(telemetryBiteFishPxMin, bitePx);
                        }
                        if (!double.IsNaN(telemetryBiteAnchorX) && detections.FishCandidates is { Count: > 0 } biteCandidates)
                        {
                            // 落点附近最近的鱼候选框中心离落点多远：没咬钩时鱼是还停在落点附近，还是已经游走。
                            var nearest = double.PositiveInfinity;
                            foreach (var candidate in biteCandidates)
                            {
                                var dx = candidate.Point.X - telemetryBiteAnchorX;
                                var dy = candidate.Point.Y - telemetryBiteAnchorY;
                                var distance = Math.Sqrt(dx * dx + dy * dy);
                                if (distance < nearest)
                                    nearest = distance;
                            }
                            telemetryBiteNearLastPx = nearest;
                            telemetryBiteNearMinPx = double.IsNaN(telemetryBiteNearMinPx)
                                ? nearest : Math.Min(telemetryBiteNearMinPx, nearest);
                            telemetryBiteNearTicks++;
                            if (nearest <= 120)
                                telemetryBiteNearCloseTicks++;
                        }
                    }
                    else if (stage == FishingStage.Reel)
                    {
                        telemetryReelTicks++;
                        if (observed.RedLine)
                            telemetryRedLineTicks++;
                    }
                }
                UpdateCaptureDelay(cycle.Stage);
                if (stage != FishingStage.Search && cycle.Stage == FishingStage.Search)
                    nextBiteScan = now + TimeSpan.FromSeconds(2);
                if (stage == FishingStage.Search && cycle.Stage == FishingStage.Reel)
                {
                    ReleasePatrolMovement();
                    patrol = null;
                    PauseCoastPatrol();
                }
                isReeling = cycle.Stage is FishingStage.Bite or FishingStage.Reel;
                var phase = cycle.Stage switch
                {
                    FishingStage.Search when footprintClaimDue => "等待寻路 Tab",
                    FishingStage.Search when navigationTabPaused => "等待 Tab 恢复",
                    FishingStage.Search when patrol is not null || coastPatrolActive => phases.GetValueOrDefault(ModuleId.Fishing, "寻路"),
                    FishingStage.Search when options.AutoFind => "找鱼",
                    FishingStage.Search when options.Reel => "等待咬钩",
                    FishingStage.Search when options.AutoPatrol => "等待寻路",
                    FishingStage.Search => "待命",
                    FishingStage.Align => "调整视角",
                    FishingStage.Cast => "抛竿",
                    FishingStage.Drag => "拖动水漂",
                    FishingStage.Bite => "等待咬钩",
                    _ => observed.LowStamina ? "等待体力恢复" : "收线"
                };
                SetPhase(ModuleId.Fishing, phase);
                if (runLog is not null && transition is { } loggedTransition)
                    LogFishingTransition(loggedTransition, phase, biteRecognitionElapsed, bitePressElapsed);
                if (transition is { Reason: FishingTransitionReason.NewCatch or FishingTransitionReason.ToolVisible })
                {
                    caughtFishCount++;
                    Interlocked.Exchange(ref fishingCaughtCount, caughtFishCount);
                    Notify();
                    if (options.TargetFishCount > 0)
                    {
                        Log(LogLevel.Normal, "钓鱼", $"已钓获 {caughtFishCount} 条（目标 {options.TargetFishCount} 条）");
                        if (caughtFishCount >= options.TargetFishCount)
                        {
                            runLog?.SetStopReason($"已钓获 {caughtFishCount} 条，达到目标数量，自动停止");
                            SetModuleRunning(ModuleId.Fishing, false);
                            throw new OperationCanceledException(cancellationToken);
                        }
                    }
                }
                if (cycle.Stage == FishingStage.Align)
                {
                    if (stage != FishingStage.Align)
                        alignEnteredAt = now;
                    if (now >= nextAlignDiagnostic)
                    {
                        nextAlignDiagnostic = now + TimeSpan.FromSeconds(2);
                        var target = observed.Fish;
                        var percent = target is { } located ? located.X / 19.2 : double.NaN;
                        var inRange = target is { } sample &&
                            (sample.X / 19.2 >= options.LeftStart && sample.X / 19.2 <= options.LeftEnd ||
                             sample.X / 19.2 >= options.RightStart && sample.X / 19.2 <= options.RightEnd);
                        var stalled = now - alignEnteredAt;
                        Log(stalled > TimeSpan.FromSeconds(3) ? LogLevel.Warning : LogLevel.Normal, "钓鱼",
                            $"调整视角｜停留 {stalled.TotalSeconds:F1}s｜" +
                            $"鱼 {(target is { } found ? $"x={found.X:F0} 位置={percent:F1}%" : "未检出")}｜" +
                            $"到位区间 {options.LeftStart}-{options.LeftEnd}/{options.RightStart}-{options.RightEnd}｜" +
                            $"居中={(cycle.IsCentered ? "是" : "否")} 区间内={(inRange ? "是" : "否")}｜" +
                            $"到位计时 {(cycle.AlignmentReadySince is { } ready ? $"{(now - ready).TotalMilliseconds:F0}ms" : "无")}");
                    }
                }
                else
                {
                    nextAlignDiagnostic = TimeSpan.Zero;
                    if (cycle.Stage != FishingStage.Search)
                    {
                        lastSearchDiagnosticKey = null;
                        nextSearchHeartbeat = TimeSpan.Zero;
                    }
                    if (cycle.Stage == FishingStage.Search && options.AutoFind && now >= nextSearchDiagnostic)
                    {
                        nextSearchDiagnostic = now + TimeSpan.FromSeconds(2);
                        var area = searchRegion is { } region
                            ? $"{region.X},{region.Y} {region.Width}x{region.Height}"
                            : "未检测";
                        var samples = cycle.SearchWindowSamples;
                        var hits = cycle.SearchWindowHits;
                        var hitRate = samples == 0 ? 0 : hits * 100 / samples;
                        var span = cycle.SearchWindowSpan(now);
                        var spread = cycle.SearchHitSpread;
                        var blocking = observed.Fish is null
                            ? "当前帧无目标"
                            : hits < 2
                                ? $"命中 {hits} 帧，需≥2"
                                : hits * 2 < samples
                                    ? $"命中率 {hitRate}%，需≥50%"
                                    : span < TimeSpan.FromMilliseconds(FishingCycle.ConfirmSpanMilliseconds)
                                        ? $"观察 {span.TotalMilliseconds:F0}ms，需≥{FishingCycle.ConfirmSpanMilliseconds}ms"
                                        : "条件已满足";
                        var patrolState = patrol is not null || coastPatrolActive
                            ? "进行中"
                            : !needPatrol && searchCooldown > now
                                ? $"冷却{(searchCooldown - now).TotalSeconds:F0}s"
                                : !snapshot.LineReady ? "模型未就绪" : "未启用";
                        var find = options.Find ?? new();
                        var (sightingSamples, sightingHits) = cycle.SightingWindowCounts(now);
                        var sightingRate = sightingSamples == 0 ? 0 : sightingHits * 100 / sightingSamples;
                        var sighting = fishSighted
                            ? $"已看到鱼(停巡线) {sightingHits}/{sightingSamples}"
                            : $"{find.SightingWindowMilliseconds}ms 内 {sightingHits}/{sightingSamples}" +
                            $"({sightingRate}%)，需≥{find.SightingHitPercent}%";
                        var key = $"{blocking}|{patrolState}|{fishSighted}";
                        if (key != lastSearchDiagnosticKey || now >= nextSearchHeartbeat)
                        {
                            lastSearchDiagnosticKey = key;
                            nextSearchHeartbeat = now + TimeSpan.FromSeconds(30);
                            Log(LogLevel.Normal, "钓鱼",
                                $"找鱼｜检测区 {area}｜" +
                                $"目标 {(observed.Fish is { } seed ? $"x={seed.X:F0} y={seed.Y:F0}" : "未检出")}｜" +
                                $"1秒采样 {samples}帧(跨度{span.TotalMilliseconds:F0}ms) 跳动{spread:F0}px｜{blocking}｜" +
                                $"巡线 {patrolState}｜停巡线 {sighting}");
                        }
                    }
                }
                // 红线消失后重置循环，下次红线出现时重新从“松手等 interval”开始。
                if (!observed.RedLine)
                    redLineClicking = false;
                foreach (var action in actions)
                {
                    if (action.Kind == ActionKind.ClickLeft)
                    {
                        if (action.ReelOnly)
                        {
                            // 红线循环：出现后先松手等 interval，再按下 hold，松开后重新等 interval。
                            // 首次出现同样要走这段等待，不在第一帧就点。
                            if (!redLineClicking)
                            {
                                redLineClicking = true;
                                redLineAllowedAt = now + TimeSpan.FromMilliseconds(redLineClickIntervalMilliseconds);
                            }
                            if (now < redLineAllowedAt)
                                continue;
                        }
                        if (action.X > 1)
                            await Task.Delay(30, cancellationToken);
                        var clickAttempted = false;
                        for (var click = 0; click < Math.Max(1, action.X); click++)
                        {
                            if (click != 0)
                                await Task.Delay(redLineClickIntervalMilliseconds, cancellationToken);
                            cancellationToken.ThrowIfCancellationRequested();
                            if (capture.Latest.Frame is not { } clickFrame || clickFrame.Window != frame.Window ||
                                clickFrame.ProcessId != frame.ProcessId)
                                break;
                            var heldBeforeClick = input.IsLeftHeld;
                            input.Apply(frame, action with { Kind = ActionKind.PressLeft }, SafeMode, BackgroundReel);
                            LogLeftAction(action, observed, transition, stage, telemetryAttempt, SafeMode, BackgroundReel,
                                heldBeforeClick);
                            clickAttempted = true;
                            try { await Task.Delay(redLineClickHoldMilliseconds, cancellationToken); }
                            finally { input.ReleaseMouse(); }
                        }
                        // 从这一组松开的那一刻起，重新等待 interval 才允许下一次按下。
                        if (action.ReelOnly && clickAttempted)
                            redLineAllowedAt = clock.Elapsed + TimeSpan.FromMilliseconds(redLineClickIntervalMilliseconds);
                    }
                    else if (action.Kind == ActionKind.ClickNewCatchRegion)
                    {
                        if (now < nextNewCatchClick || SafeMode)
                            continue;
                        if (capture.Latest.Frame is not { } clickFrame || clickFrame.Window != frame.Window ||
                            clickFrame.ProcessId != frame.ProcessId)
                            continue;

                        input.ClickRegion(frame, FishingVision.NewCatchRegion, SafeMode,
                            backgroundClick: action.ReelOnly && BackgroundReel);
                        nextNewCatchClick = clock.Elapsed +
                            TimeSpan.FromMilliseconds(NextNewCatchClickIntervalMilliseconds());
                    }
                    else if (action.Kind == ActionKind.Forward)
                    {
                        // 动作里的 X > 0 表示这次 W 的自定义时长；0 走默认短按时长。
                        var holdMilliseconds = action.X > 0 ? action.X : options.ForwardMilliseconds;
                        if (!SafeMode && FishingInput.IsForeground(frame))
                            keyboard?.HoldFor(MovementKeys.Forward, holdMilliseconds);
                        try { await Task.Delay(holdMilliseconds, cancellationToken); }
                        finally { keyboard?.StopAll(); }
                        // W 松开后停一拍，等视角落稳再继续横移微调。
                        await Task.Delay(ForwardSettleMilliseconds, cancellationToken);
                    }
                    else
                    {
                        // 对准鱼、拖漂、下压视角等一次性鼠标移动：直接 SendInput 一次到位，
                        // 不经过 MouseMotionController 的 8ms 顺滑。只有巡线的 decision.Turn 走顺滑。
                        var adjusted = action.Kind == ActionKind.Move ? action with
                        {
                            X = (int)Math.Clamp(action.X * options.MouseScaleX, -1000, 1000),
                            Y = (int)Math.Clamp(action.Y * options.MouseScaleY, -1000, 1000)
                        } : action;
                        if (adjusted.Kind is ActionKind.PressLeft or ActionKind.ReleaseLeft)
                        {
                            var heldBeforeApply = input.IsLeftHeld;
                            input.Apply(frame, adjusted, SafeMode, BackgroundReel);
                            LogLeftAction(adjusted, observed, transition, stage, telemetryAttempt, SafeMode, BackgroundReel,
                                heldBeforeApply);
                        }
                        else
                        {
                            input.Apply(frame, adjusted, SafeMode, BackgroundReel);
                        }
                        // 到位补移动后等 33ms 再执行下一条（松手）：同一帧连发时游戏可能来不及应用位移。
                        if (action.DelayAfterMoveMilliseconds > 0)
                            await Task.Delay(action.DelayAfterMoveMilliseconds, cancellationToken);
                    }
                }
                if (checkFriendshipPrompt &&
                    snapshot.FriendshipPromptVisible is { } friendshipPromptVisible &&
                    snapshot.FriendshipPromptCheckedAt > lastFriendshipPromptCheckedAt)
                {
                    lastFriendshipPromptCheckedAt = snapshot.FriendshipPromptCheckedAt;
                    if (friendshipPromptVisible)
                    {
                        if (capture.Latest.Frame is { } friendshipClickFrame &&
                            friendshipClickFrame.Window == frame.Window &&
                            friendshipClickFrame.ProcessId == frame.ProcessId)
                        {
                            var clicked = input.ClickRegion(friendshipClickFrame,
                                FishingVision.FriendshipPromptClickRegion, SafeMode, BackgroundReel);
                            Log(clicked ? LogLevel.Normal : LogLevel.Warning, "钓鱼",
                                clicked
                                    ? "结成挚友图标命中，已点击 (1595,190)"
                                    : "结成挚友图标命中，但点击 (1595,190) 未执行");
                        }
                        else
                        {
                            Log(LogLevel.Warning, "钓鱼", "结成挚友图标命中，但目标窗口已变化，跳过点击");
                        }
                    }
                }
            }
        }
        finally
        {
            if (telemetry is not null)
            {
                failureFrames?.WaitForIdle();
                EndAttempt("stopped", null);
                telemetry.Emit("run_end", new Dictionary<string, object?>
                {
                    ["durMs"] = FishingTelemetry.Round(clock.Elapsed.TotalMilliseconds, 0),
                    ["attempts"] = telemetryAttemptsStarted,
                    ["caught"] = telemetryCaught,
                    ["caughtCount"] = caughtFishCount,
                    ["failures"] = telemetryFailureCounts.Count == 0
                        ? null
                        : string.Join(",", telemetryFailureCounts.Select(pair => $"{pair.Key}:{pair.Value}")),
                    ["sightingStops"] = telemetrySightingStops,
                    ["pulldowns"] = telemetryPullDowns,
                    ["failureFrames"] = failureFrames is { SavedFrames: > 0 } savedFrames
                        ? $"{savedFrames.SavedFailures}次/{savedFrames.SavedFrames}帧" : null,
                    ["sampleFrames"] = failureFrames is { SavedSamples: > 0 } savedSamples
                        ? savedSamples.SavedSamples : null,
                    ["castProbeFrames"] = failureFrames is { SavedProbes: > 0 } savedProbes
                        ? savedProbes.SavedProbes : null,
                    ["result"] = runLog?.Summary("正常结束")
                });
                if (telemetry.Failure is { } telemetryFailure)
                    Log(LogLevel.Warning, "钓鱼", $"钓鱼诊断日志写入失败：{telemetryFailure}");
                if (failureFrames?.Failure is { } failureFrameError)
                    Log(LogLevel.Warning, "钓鱼", $"失败帧保存出错：{failureFrameError}");
            }
            capture.SetFrameDelay(DefaultFishingFrameDelay);
            FishingPreview = null;
            ReleaseFishingInput();
            fishingInputGate.Resume();
        }
    }

    private string FishingStartMessage()
    {
        var options = FishingOptions;
        var steps = new List<string>(8);
        if (options.AutoPatrol)
            steps.Add(options.PatrolMethod == PatrolMethod.Coastline ? "海岸环行" : "白线巡线");
        if (options.AutoPatrol && options.Sprint) steps.Add("奔跑");
        if (options.AutoFind) steps.Add("找鱼");
        if (options.Cast) steps.Add("抛竿");
        if (options.Reel) steps.Add("收线");
        if (options.Stamina) steps.Add("体力检测");
        if (options.MonthlyCard) steps.Add("月/季卡跳过");
        if (options.FootprintClaimEnabled) steps.Add("足迹领取");
        return $"已启动｜模板：{SelectedFishingTemplate ?? "未选择"}｜安全模式：{(SafeMode ? "开启" : "关闭")}" +
            $"｜启用项：{(steps.Count == 0 ? "无" : string.Join(" - ", steps))}" +
            (options.TargetFishCount > 0 ? $"｜目标：{options.TargetFishCount} 条" : "");
    }

    private void LogFishingTransition(
        FishingTransition transition, string phase, TimeSpan? biteRecognitionElapsed = null,
        TimeSpan? bitePressElapsed = null)
    {
        var message = transition.Reason switch
        {
            FishingTransitionReason.FishLocated => "已稳定检测到目标，开始调整视角",
            FishingTransitionReason.FishLost => $"目标丢失，返回{phase}",
            FishingTransitionReason.AlignStuck => $"调整视角超过 15 秒仍未到位，放弃这条鱼返回{phase}",
            FishingTransitionReason.DragFishLost => $"鱼消失时水漂仍在 1.5n 范围内，松手进入{phase}",
            FishingTransitionReason.DragFishLostTimeout => $"鱼消失超过 1.5 秒未恢复，松手返回{phase}",
            FishingTransitionReason.CastDisabled => $"抛竿未启用，返回{phase}",
            FishingTransitionReason.CastAligned => "目标已到位，进入抛竿阶段",
            FishingTransitionReason.FloatLocated => "已检测到水漂，进入拖漂阶段",
            FishingTransitionReason.FloatTimeout => "未检测到水漂，退回调整视角",
            FishingTransitionReason.ApproachNeeded => "连续 3 次未等到水漂，重新面向鱼并凑近后再抛",
            FishingTransitionReason.CastUnreachable => $"多次凑近仍抛不到（鱼可能在出钩距离外），放弃这条鱼返回{phase}",
            FishingTransitionReason.FloatLost => $"水漂丢失，返回{phase}",
            FishingTransitionReason.FloatMisplaced => $"落点圈离鱼太远，返回{phase}",
            FishingTransitionReason.DragUnverified or FishingTransitionReason.DragAligned =>
                $"拖漂阶段结束，进入{phase}",
            FishingTransitionReason.DragLimit => $"拖漂达到调整上限，返回{phase}",
            FishingTransitionReason.BiteDetected when biteRecognitionElapsed is { } recognition &&
                bitePressElapsed is { } press =>
                $"检测到咬钩，识别耗时{recognition.TotalMilliseconds:F0}ms，按键投递延迟{press.TotalMilliseconds:F1}ms，进入{phase}",
            FishingTransitionReason.BiteDetected when biteRecognitionElapsed is { } recognition =>
                $"检测到咬钩，识别耗时{recognition.TotalMilliseconds:F0}ms，进入{phase}",
            FishingTransitionReason.BiteDetected when bitePressElapsed is { } press =>
                $"检测到咬钩，按键投递延迟{press.TotalMilliseconds:F1}ms，进入{phase}",
            FishingTransitionReason.BiteDetected => $"检测到咬钩，进入{phase}",
            FishingTransitionReason.BiteTimeout => $"未检测到咬钩，返回{phase}",
            FishingTransitionReason.TabRecast => "等待 1 秒结束，重新进入抛竿阶段",
            FishingTransitionReason.NewCatch => $"识别到新收获｜对话模板：{transition.Evidence ?? "未知"}｜返回{phase}",
            FishingTransitionReason.ToolVisible => "收线阶段结束",
            FishingTransitionReason.ReelTimeout => $"收线超时，返回{phase}｜未确认收获",
            _ => phase
        };
        var level = transition.Reason is FishingTransitionReason.FloatTimeout or FishingTransitionReason.DragLimit
            or FishingTransitionReason.DragFishLostTimeout or FishingTransitionReason.ReelTimeout
            or FishingTransitionReason.CastUnreachable or FishingTransitionReason.FloatMisplaced
            or FishingTransitionReason.AlignStuck
            ? LogLevel.Warning : LogLevel.Normal;
        Log(level, "钓鱼", message);
    }

    internal sealed class FishingRunLog
    {
        private bool redLineDetected;
        private string? stopReason;

        public bool ObserveRedLine(FishingStage stage, bool detected)
        {
            var currentDetection = stage == FishingStage.Reel && detected;
            var shouldLog = currentDetection && !redLineDetected;
            redLineDetected = currentDetection;
            return shouldLog;
        }

        public void SetStopReason(string reason) => stopReason = reason;

        public string Summary(string result) => stopReason ?? result;
    }

    private void CheckFishingInput(CapturedFrame? frame)
    {
        if (patrolMovementUntil != 0 && Environment.TickCount64 >= patrolMovementUntil)
            ReleasePatrolMovement();
        if (SafeMode)
        {
            ReleaseFishingInput();
            return;
        }
        // 截图瞬时缺帧（WGC 这一拍没新画面）时 Latest.Frame 为 null，不代表失焦：
        // 此时绝不能松手——按住左键瞄准/拖漂中途松开等于直接出钩，会把落点圈打没。
        if (frame is null)
            return;
        if (!FishingInput.IsForeground(frame))
        {
            ReleasePatrolMovement();   // 内部 StopAll 会一并松开 Shift
            mouseMotion?.StopImmediate();
            if (!(isReeling && BackgroundReel))
            {
                var releasedOnFocusLoss = input.IsLeftHeld;
                input.ReleaseMouse();
                if (releasedOnFocusLoss)
                    Log(LogLevel.Normal, "钓鱼", "左键动作｜松开左键(窗口失焦)｜左键此前=按住");
            }
        }
    }

    private void ReleaseFishingInput()
    {
        if (input.IsLeftHeld)
            Log(LogLevel.Normal, "钓鱼", "左键动作｜松开左键(强制释放)｜左键此前=按住");
        patrolMovementUntil = 0;
        keyboard?.StopAll();
        mouseMotion?.StopImmediate();
        input.ReleaseAll();
        isReeling = false;
    }

    private void ReleasePatrolMovement()
    {
        patrolMovementUntil = 0;
        keyboard?.StopAll();
    }

    private YoloModel OpenYoloModel(YoloModelKind kind, string model, Backend backend, CancellationToken cancellationToken)
    {
        var label = YoloModelLabel(kind);
        var requested = string.IsNullOrWhiteSpace(model) ? "自动选择" : model;
        Log(LogLevel.Normal, "模型", $"开始加载{label}：{requested}（{backend}）");
        var startedAt = Stopwatch.GetTimestamp();
        try
        {
            var settings = this.ResolveYolo(kind, model, backend);
            var loaded = new YoloModel(settings.Path, settings.Backend, settings.CacheDirectory, cancellationToken);
            Log(LogLevel.Normal, "模型",
                $"{label}加载完成：{Path.GetFileName(settings.Path)}（{settings.Backend}），" +
                $"耗时 {Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:F0} ms");
            return loaded;
        }
        catch (OperationCanceledException)
        {
            Log(LogLevel.Warning, "模型", $"{label}加载已取消：{requested}（{backend}）");
            throw;
        }
        catch (Exception error)
        {
            Log(LogLevel.Error, "模型",
                $"{label}加载失败：{requested}（{backend}），" +
                $"耗时 {Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:F0} ms：" +
                error.GetBaseException().Message);
            throw;
        }
    }

    private static string YoloModelLabel(YoloModelKind kind) => kind switch
    {
        YoloModelKind.Fish => "找鱼模型",
        YoloModelKind.WhiteLine => "白线模型",
        YoloModelKind.Coastline => "海岸线模型",
        YoloModelKind.Keng => "砖位模型",
        _ => "YOLO 模型"
    };

    internal sealed class YoloRoute(WorkingSession session, YoloModelKind kind, CancellationToken cancellationToken) : IDisposable
    {
        private Task<YoloModel>? pending;
        private (string Model, Backend Backend)? requested;
        public (string Model, Backend Backend)? Current { get; private set; }
        /// <summary>当前已加载模型的文件名（诊断日志用）；模型未加载时为 null。</summary>
        public string? CurrentFile { get; private set; }
        public YoloModel? Model { get; private set; }

        public Exception? Poll(InferenceOptions options)
        {
            var choice = (options.Model, options.Backend);
            if (pending is { IsCompleted: true } loaded)
            {
                pending = null;
                if (requested != choice)
                {
                    DisposeResult(loaded);
                }
                else if (loaded.IsCompletedSuccessfully)
                {
                    Model?.Dispose();
                    Model = loaded.Result;
                    Current = choice;
                    CurrentFile = TryModelFile(choice);
                }
                else
                {
                    return loaded.Exception?.GetBaseException() ?? new TaskCanceledException(loaded);
                }
            }

            if (pending is null && Current != choice)
            {
                requested = choice;
                pending = Task.Run(() => session.OpenYoloModel(kind, choice.Model, choice.Backend, cancellationToken),
                    cancellationToken);
            }
            return null;
        }

        public void Dispose()
        {
            Model?.Dispose();
            if (pending is not null)
                _ = pending.ContinueWith(DisposeResult, TaskScheduler.Default);
        }

        private string? TryModelFile((string Model, Backend Backend) choice)
        {
            try { return Path.GetFileName(session.ResolveYolo(kind, choice.Model, choice.Backend).Path); }
            catch { return null; }
        }

        private static void DisposeResult(Task<YoloModel> task)
        {
            if (task.IsCompletedSuccessfully)
                task.Result.Dispose();
            else
                _ = task.Exception;
        }
    }
}
