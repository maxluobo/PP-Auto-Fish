namespace XXB.Core.Fishing;

public sealed record WhiteLineOptions(int FeetX = 960, int FeetY = 680, int InnerRadius = 150,
    int OuterRadius = 500, int RadiusGrowth = 50, int FeetGap = 45, int Arc = 110, int MinimumPoints = 25,
    int MaximumHalfWidth = 80, int TopComponents = 3, int MinimumRadialSpan = 0, int ResumeFrom = 133, int ResumeTo = 165,
    bool InnerRing = true, int DPulseMilliseconds = 300, int DPulseIntervalMilliseconds = 5000,
    int ArcStart = 105, int TurnDecayPercent = 4,
    int WeavePeriodMilliseconds = 1800, int WeaveMilliseconds = 220)
{
    /// <summary>扇区起点归一化到 0–360（0=右、90=下、180=左、270=上）。</summary>
    public int SectorStart => ((ArcStart % 360) + 360) % 360;

    /// <summary>扇区终点（不含起点本身），跨 360 时自动回绕。</summary>
    public int ArcEnd => (SectorStart + Arc) % 360;

    /// <summary>扇区是否覆盖脚点上方（角度 &gt; 180），决定要不要采上半屏。</summary>
    public bool CoversFront => SectorStart + Arc > 180;

    /// <summary>
    /// 沿白线前进时的小幅 S 形摆动：每个 <see cref="WeavePeriodMilliseconds"/> 周期里，
    /// 前半段短暂向左偏一档、后半段短暂向右偏一档，其余时间沿原方向直走。
    /// 幅度（单侧偏转时长）由 <see cref="WeaveMilliseconds"/> 控制，设为 0 关闭摆动。
    /// </summary>
    public int WeaveHalfPeriodMilliseconds => Math.Max(WeaveMilliseconds * 2, WeavePeriodMilliseconds) / 2;
}

[Flags]
public enum MovementKeys { None = 0, Forward = 1, Left = 2, Back = 4, Right = 8 }

public readonly record struct PatrolDecision(MovementKeys Keys, bool Turn = false, bool Stop = false,
    bool TurnLeft = false, int TurnAmount = 0);
public readonly record struct WhiteLineSample(double Angle, bool WithinInitialRadius);

public sealed class WhiteLinePatrol(WhiteLineOptions options)
{
    private TimeSpan? lostSince;
    private int growth;
    private bool searching;
    private int totalTurn;
    public int Radius => options.OuterRadius + growth;

    public PatrolDecision Update(WhiteLineSample? sample, TimeSpan now, bool safeMode, int turnAmount)
    {
        if (sample is { } line)
        {
            // 恢复窗口与采样扇区有交集时按窗口筛：角度没落进窗口就继续转。
            // 两者完全不交集时窗口会让所有采样角度都判成"没对准"、只能转到累计上限，
            // 那种配置下自动跳过窗口，采到线即恢复行走。
            if (searching && ResumeWindowApplies &&
                (line.Angle < options.ResumeFrom || line.Angle > options.ResumeTo) && totalTurn < TotalTurnLimit)
                return Turn(turnAmount);
            lostSince = null;
            searching = false;
            totalTurn = 0;
            if (line.WithinInitialRadius)
                growth = 0;
            var keys = ((int)Math.Round(line.Angle / 45) % 8) switch
            {
                3 => MovementKeys.Left | MovementKeys.Back,
                4 => MovementKeys.Left,
                5 => MovementKeys.Left | MovementKeys.Forward,
                6 => MovementKeys.Forward,
                7 => MovementKeys.Right | MovementKeys.Forward,
                _ => MovementKeys.Back
            };
            return new(ApplyWeave(keys, now));
        }

        var lostFor = now - (lostSince ??= now);
        if (!safeMode && lostFor >= TimeSpan.FromSeconds(7))
            return new(MovementKeys.None, Stop: true);
        // 丢线不再按时间逐步扩半径：直接拉到最大搜索范围，省掉那段"慢慢扫"的等待。
        growth = options.RadiusGrowth;
        if (lostFor >= TimeSpan.FromMilliseconds(400))
        {
            searching = true;
            return Turn(turnAmount);
        }
        return new(MovementKeys.None);
    }

    /// <summary>
    /// 给「带前进方向」的巡线移动叠加小幅 S 形摆动：只偏转横向一档，不改变前进/后退。
    /// 偏转时机按主循环时钟的绝对时间取周期，丢线转身期间时钟继续走，恢复直行后相位自然延续。
    /// </summary>
    private MovementKeys ApplyWeave(MovementKeys keys, TimeSpan now)
    {
        if (options.WeaveMilliseconds <= 0 ||
            (keys & MovementKeys.Forward) == 0)
            return keys;
        var period = options.WeaveHalfPeriodMilliseconds * 2;
        var phase = now.TotalMilliseconds % period;
        if (phase < 0)
            phase += period;
        var half = options.WeaveHalfPeriodMilliseconds;
        if (phase < options.WeaveMilliseconds)
            return WeaveToward(keys, MovementKeys.Right, MovementKeys.Left);
        if (phase >= half && phase < half + options.WeaveMilliseconds)
            return WeaveToward(keys, MovementKeys.Left, MovementKeys.Right);
        return keys;

        // 朝 side 方向偏一档：反向横键按着就先松开（回到正前），否则补上同向横键。
        static MovementKeys WeaveToward(MovementKeys current, MovementKeys opposite, MovementKeys side) =>
            (current & opposite) != 0 ? current & ~opposite : current | side;
    }

    /// <summary>恢复窗口与采样扇区是否相交：不相交时窗口永远无法满足，直接跳过。</summary>
    private bool ResumeWindowApplies
    {
        get
        {
            var windowSweep = (((options.ResumeTo - options.ResumeFrom) % 360) + 360) % 360;
            var ahead = (((options.ResumeFrom - options.SectorStart) % 360) + 360) % 360;
            var behind = (((options.SectorStart - options.ResumeFrom) % 360) + 360) % 360;
            return ahead < options.Arc || behind < windowSweep;
        }
    }

    /// <summary>累计转向量的归零上限（超过后不再转），也是衰减进度的分母。</summary>
    private const int TotalTurnLimit = 12000;
    /// <summary>衰减后的速度下限比例：不管转多久，转向量都不会衰减到 0。</summary>
    private const double MinimumTurnRatio = 0.1;

    private PatrolDecision Turn(int amount)
    {
        var decay = Math.Clamp(options.TurnDecayPercent, 0, 90) / 100d;
        var progress = Math.Min(1, (double)totalTurn / TotalTurnLimit);
        var ratio = Math.Max(MinimumTurnRatio, 1 - progress * decay);
        var scaled = Math.Max(1, (int)Math.Round(amount * ratio));
        totalTurn += Math.Abs(amount);
        // 内圈寻路找不到线时向左转，外圈保持向右；其余逻辑完全一致。
        return new(MovementKeys.None, Turn: true, TurnLeft: options.InnerRing, TurnAmount: scaled);
    }
}
