using NUnit.Framework;
using XXB.Core.Fishing;

[TestFixture]
[Category("Unit")]
public sealed class WhiteLinePatrolRecoveryTests
{
    private static PatrolDecision At(WhiteLinePatrol patrol, double angle, double milliseconds) =>
        patrol.Update(new WhiteLineSample(angle, true), TimeSpan.FromMilliseconds(milliseconds), false, 150);

    [Test]
    public void Stuck_pure_left_probes_neighbouring_directions_then_resumes_when_the_line_moves()
    {
        var patrol = new WhiteLinePatrol(new WhiteLineOptions());
        // 与视频里卡在池塘墙角时一致：白线方向冻结在 159.8°，映射为纯左（A）。
        Assert.That(At(patrol, 159.8, 0).Keys, Is.EqualTo(MovementKeys.Left));
        Assert.That(At(patrol, 159.8, 500).Keys, Is.EqualTo(MovementKeys.Left));
        Assert.That(At(patrol, 159.8, 1099).Keys, Is.EqualTo(MovementKeys.Left));
        // 冻结满 1.1 秒：依次试探「左后」→「左前」→「后退」，每步 700ms
        Assert.That(At(patrol, 159.8, 1100).Keys, Is.EqualTo(MovementKeys.Left | MovementKeys.Back));
        Assert.That(At(patrol, 159.8, 1799).Keys, Is.EqualTo(MovementKeys.Left | MovementKeys.Back));
        Assert.That(At(patrol, 159.8, 1800).Keys, Is.EqualTo(MovementKeys.Left | MovementKeys.Forward));
        Assert.That(At(patrol, 159.8, 2499).Keys, Is.EqualTo(MovementKeys.Left | MovementKeys.Forward));
        Assert.That(At(patrol, 159.8, 2500).Keys, Is.EqualTo(MovementKeys.Back));
        Assert.That(At(patrol, 159.8, 3200).Keys, Is.EqualTo(MovementKeys.Left | MovementKeys.Back));
        // 角色绕开墙角后白线方向变化 → 立刻恢复正常巡线（3300ms 位于 S 摆动的直走段）
        Assert.That(At(patrol, 226, 3300).Keys, Is.EqualTo(MovementKeys.Left | MovementKeys.Forward));
    }

    [Test]
    public void Slight_angle_jitter_beyond_tolerance_resets_the_stuck_timer()
    {
        var patrol = new WhiteLinePatrol(new WhiteLineOptions());
        Assert.That(At(patrol, 160, 0).Keys, Is.EqualTo(MovementKeys.Left));
        Assert.That(At(patrol, 160, 600).Keys, Is.EqualTo(MovementKeys.Left));
        // 角度变化 3° 超过 1.5° 容差：认为画面在动，重新计时
        Assert.That(At(patrol, 163, 1200).Keys, Is.EqualTo(MovementKeys.Left));
        Assert.That(At(patrol, 163, 2299).Keys, Is.EqualTo(MovementKeys.Left));
        Assert.That(At(patrol, 163, 2300).Keys, Is.EqualTo(MovementKeys.Left | MovementKeys.Back));
    }

    [Test]
    public void Frozen_forward_or_diagonal_walk_never_triggers_recovery()
    {
        var patrol = new WhiteLinePatrol(new WhiteLineOptions());
        // 直走时画面相对静止也会让角度稳定，但前进类指令不触发脱困，保持 S 摆动节奏
        Assert.That(At(patrol, 270, 300).Keys, Is.EqualTo(MovementKeys.Forward));
        Assert.That(At(patrol, 270, 1200).Keys, Is.EqualTo(MovementKeys.Forward));
        Assert.That(At(patrol, 270, 3000).Keys, Is.EqualTo(MovementKeys.Forward));
        Assert.That(At(patrol, 270, 5000).Keys, Is.EqualTo(MovementKeys.Forward));

        var diagonal = new WhiteLinePatrol(new WhiteLineOptions());
        Assert.That(At(diagonal, 225, 300).Keys, Is.EqualTo(MovementKeys.Left | MovementKeys.Forward));
        Assert.That(At(diagonal, 225, 1200).Keys, Is.EqualTo(MovementKeys.Left | MovementKeys.Forward));
        Assert.That(At(diagonal, 225, 4000).Keys, Is.EqualTo(MovementKeys.Left | MovementKeys.Forward));
    }

    [Test]
    public void Stuck_backward_walk_also_recovers()
    {
        var patrol = new WhiteLinePatrol(new WhiteLineOptions());
        Assert.That(At(patrol, 0, 0).Keys, Is.EqualTo(MovementKeys.Back));
        Assert.That(At(patrol, 0, 600).Keys, Is.EqualTo(MovementKeys.Back));
        Assert.That(At(patrol, 0, 1100).Keys, Is.EqualTo(MovementKeys.Left | MovementKeys.Back));
        Assert.That(At(patrol, 0, 1800).Keys, Is.EqualTo(MovementKeys.Right | MovementKeys.Forward));
    }
}