using NUnit.Framework;
using XXB.Core.Fishing;

[TestFixture]
[Category("Unit")]
public sealed class FishingCycleReaimTests
{
    private static readonly FishingFrame CenteredFish =
        new(new FishingPoint(960, 400, 0), null, false, false, false);

    private static FishingAction[] At(FishingCycle cycle, double time, FishingFrame frame) =>
        cycle.Tick(frame, TimeSpan.FromSeconds(time));

    /// <summary>喂 3 帧确认鱼并停到屏心：t=0/.1/.2 确认，t=.3 按 W。</summary>
    private static FishingCycle ConfirmedAtCenter()
    {
        var cycle = new FishingCycle(new FishingOptions { RangeDwell = 0 });
        for (var index = 0; index <= 3; index++)
            At(cycle, index / 10d, CenteredFish);
        return cycle;
    }

    [Test]
    public void Facing_W_waits_until_the_fish_is_inside_the_tight_center_window()
    {
        var cycle = new FishingCycle(new FishingOptions { RangeDwell = 0 });
        // 806 = 42%：旧的中心带 40–60% 会直接按 W，新逻辑要求先收到屏心 ±5%（864–1056）
        var offCenter = CenteredFish with { Fish = new FishingPoint(806, 400, 0) };
        At(cycle, 0, offCenter);
        At(cycle, .1, offCenter);
        At(cycle, .2, offCenter);
        Assert.That(At(cycle, .3, offCenter).Single(), Is.EqualTo(new FishingAction(ActionKind.Move, -77)));
        // 900 = 46.9%：进入屏心 ±5% 窗口，按 W 面向鱼
        var inside = CenteredFish with { Fish = new FishingPoint(900, 400, 0) };
        Assert.That(At(cycle, .4, inside).Single().Kind, Is.EqualTo(ActionKind.Forward));
        Assert.That(cycle.IsCentered, Is.True);
    }

    [Test]
    public void Far_landing_ring_aborts_the_drag_and_counts_as_a_float_strike()
    {
        var cycle = ConfirmedAtCenter(); // .3 已按 W
        var band = CenteredFish with { Fish = new FishingPoint(650, 400, 0) };
        Assert.That(At(cycle, .4, band).Single().Kind, Is.EqualTo(ActionKind.PressLeft));
        // 落点圈刷在离鱼 500px 的位置（超过 360px 上限）
        var farRing = band with { Float = new FishingPoint(1150, 400, 1) };
        At(cycle, .5, farRing);
        Assert.That(cycle.Stage, Is.EqualTo(FishingStage.Drag), "float appeared first so the far check runs in drag");
        var misplaced = At(cycle, .6, farRing);
        Assert.That(misplaced.Single().Kind, Is.EqualTo(ActionKind.ReleaseLeft));
        Assert.That(cycle.Stage, Is.EqualTo(FishingStage.Align));
        Assert.That(cycle.LastTransition?.Reason, Is.EqualTo(FishingTransitionReason.FloatMisplaced));
        Assert.That(cycle.IsCentered, Is.False, "far ring forces a full re-alignment instead of dragging");

        // 完整重对齐后再次远圈：第 2 档转为凑近重抛
        Assert.That(At(cycle, .7, CenteredFish).Single().Kind, Is.EqualTo(ActionKind.Forward));
        Assert.That(At(cycle, .8, band).Single().Kind, Is.EqualTo(ActionKind.PressLeft));
        At(cycle, .9, farRing);
        var second = At(cycle, 1.0, farRing);
        Assert.That(second.Single().Kind, Is.EqualTo(ActionKind.ReleaseLeft));
        Assert.That(cycle.LastTransition?.Reason, Is.EqualTo(FishingTransitionReason.FloatMisplaced));
        Assert.That(At(cycle, 1.1, CenteredFish).Single(),
            Is.EqualTo(new FishingAction(ActionKind.Forward, 500)), "the second far ring starts an approach");
    }

    [Test]
    public void Confirmation_needs_three_hits_and_ignores_edge_fish()
    {
        var fish = new FishingFrame(new FishingPoint(900, 400, 0), null, false, false, false);
        var cycle = new FishingCycle(new FishingOptions { RangeDwell = 0 });
        At(cycle, 0, fish);
        At(cycle, .1, fish);
        Assert.That(At(cycle, .2, fish with { Fish = null }).Length, Is.EqualTo(0));
        Assert.That(cycle.Stage, Is.EqualTo(FishingStage.Search), "two hits and a miss do not confirm the target");
        At(cycle, .3, fish);
        Assert.That(cycle.Stage, Is.EqualTo(FishingStage.Align), "a third hit confirms the target");

        foreach (var edgeX in new[] { 50, 1880 })
        {
            var edgeCycle = new FishingCycle(new FishingOptions { RangeDwell = 0 });
            var edge = new FishingFrame(new FishingPoint(edgeX, 400, 0), null, false, false, false);
            for (var tick = 0; tick < 10; tick++)
                At(edgeCycle, tick * .05, edge);
            Assert.That(edgeCycle.Stage, Is.EqualTo(FishingStage.Search),
                $"fish hugging the screen edge (x={edgeX}) is ignored for confirmation");
        }
    }
}
