using NUnit.Framework;
using XXB.Core.Fishing;

[TestFixture]
[Category("Unit")]
public sealed class WhiteLinePatrolWeaveTests
{
    private static PatrolDecision At(WhiteLinePatrol patrol, double angle, double milliseconds) =>
        patrol.Update(new WhiteLineSample(angle, true), TimeSpan.FromMilliseconds(milliseconds), false, 40);

    [Test]
    public void Forward_walk_weaves_left_then_right_with_a_small_amplitude()
    {
        var patrol = new WhiteLinePatrol(new WhiteLineOptions());
        // 默认周期 1800ms：0–220ms 向左偏一档，900–1120ms 向右偏一档，其余时间直走
        Assert.That(At(patrol, 270, 0).Keys, Is.EqualTo(MovementKeys.Left | MovementKeys.Forward));
        Assert.That(At(patrol, 270, 219).Keys, Is.EqualTo(MovementKeys.Left | MovementKeys.Forward));
        Assert.That(At(patrol, 270, 220).Keys, Is.EqualTo(MovementKeys.Forward));
        Assert.That(At(patrol, 270, 899).Keys, Is.EqualTo(MovementKeys.Forward));
        Assert.That(At(patrol, 270, 900).Keys, Is.EqualTo(MovementKeys.Right | MovementKeys.Forward));
        Assert.That(At(patrol, 270, 1119).Keys, Is.EqualTo(MovementKeys.Right | MovementKeys.Forward));
        Assert.That(At(patrol, 270, 1120).Keys, Is.EqualTo(MovementKeys.Forward));
        Assert.That(At(patrol, 270, 1799).Keys, Is.EqualTo(MovementKeys.Forward));
        Assert.That(At(patrol, 270, 1800).Keys, Is.EqualTo(MovementKeys.Left | MovementKeys.Forward));
    }

    [Test]
    public void Diagonal_walk_weaves_toward_the_opposite_side_by_dropping_the_lateral_key()
    {
        var patrol = new WhiteLinePatrol(new WhiteLineOptions());
        // 线在左前（Left|Forward）：左摆维持斜走，右摆松掉 Left 回到直走
        Assert.That(At(patrol, 225, 0).Keys, Is.EqualTo(MovementKeys.Left | MovementKeys.Forward));
        Assert.That(At(patrol, 225, 900).Keys, Is.EqualTo(MovementKeys.Forward));
        Assert.That(At(patrol, 225, 300).Keys, Is.EqualTo(MovementKeys.Left | MovementKeys.Forward));
        // 线在右前（Right|Forward）：左摆松掉 Right 回到直走，右摆维持斜走
        Assert.That(At(patrol, 315, 0).Keys, Is.EqualTo(MovementKeys.Forward));
        Assert.That(At(patrol, 315, 900).Keys, Is.EqualTo(MovementKeys.Right | MovementKeys.Forward));
        Assert.That(At(patrol, 315, 300).Keys, Is.EqualTo(MovementKeys.Right | MovementKeys.Forward));
    }

    [Test]
    public void Backward_walk_is_not_weaved()
    {
        var patrol = new WhiteLinePatrol(new WhiteLineOptions());
        Assert.That(At(patrol, 135, 0).Keys, Is.EqualTo(MovementKeys.Left | MovementKeys.Back));
        Assert.That(At(patrol, 135, 900).Keys, Is.EqualTo(MovementKeys.Left | MovementKeys.Back));
        Assert.That(At(patrol, 0, 0).Keys, Is.EqualTo(MovementKeys.Back));
    }

    [Test]
    public void Weave_can_be_disabled_or_tuned_by_options()
    {
        var off = new WhiteLinePatrol(new WhiteLineOptions(WeaveMilliseconds: 0));
        Assert.That(At(off, 270, 0).Keys, Is.EqualTo(MovementKeys.Forward));
        Assert.That(At(off, 270, 900).Keys, Is.EqualTo(MovementKeys.Forward));

        var wide = new WhiteLinePatrol(new WhiteLineOptions(
            WeavePeriodMilliseconds: 2000, WeaveMilliseconds: 400));
        Assert.That(At(wide, 270, 399).Keys, Is.EqualTo(MovementKeys.Left | MovementKeys.Forward));
        Assert.That(At(wide, 270, 400).Keys, Is.EqualTo(MovementKeys.Forward));
        Assert.That(At(wide, 270, 1000).Keys, Is.EqualTo(MovementKeys.Right | MovementKeys.Forward));
        Assert.That(At(wide, 270, 1400).Keys, Is.EqualTo(MovementKeys.Forward));
        Assert.That(At(wide, 270, 2000).Keys, Is.EqualTo(MovementKeys.Left | MovementKeys.Forward));
    }
}
