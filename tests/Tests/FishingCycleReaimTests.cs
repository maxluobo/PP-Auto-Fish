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
    public void A_far_landing_ring_still_keeps_holding_and_dragging_instead_of_releasing()
    {
        // 游戏里松开左键就是出钩且无法取消：圈离鱼再远也不能松手，只能继续按住左键往鱼那边拖
        var cycle = ConfirmedAtCenter(); // .3 已按 W
        var band = CenteredFish with { Fish = new FishingPoint(650, 400, 0) };
        Assert.That(At(cycle, .4, band).Single().Kind, Is.EqualTo(ActionKind.PressLeft));
        var farRing = band with { Float = new FishingPoint(1150, 400, 1) };
        At(cycle, .5, farRing);
        Assert.That(cycle.Stage, Is.EqualTo(FishingStage.Drag));
        var dragTick = At(cycle, .6, farRing);
        Assert.That(dragTick.Single().Kind, Is.EqualTo(ActionKind.Move),
            "a far ring keeps dragging toward the fish instead of releasing a mis-cast");
        Assert.That(cycle.Stage, Is.EqualTo(FishingStage.Drag));
        Assert.That(cycle.LastTransition, Is.Null);
        Assert.That(dragTick.Single().X, Is.LessThan(0), "the drag moves the ring left toward the fish");
    }

    [Test]
    public void Drag_keeps_moving_toward_last_target_while_fish_detection_flickers()
    {
        var cycle = ConfirmedAtCenter(); // .3 已按 W
        var band = CenteredFish with { Fish = new FishingPoint(650, 400, 0) };
        Assert.That(At(cycle, .4, band).Single().Kind, Is.EqualTo(ActionKind.PressLeft));
        var ring = band with { Float = new FishingPoint(700, 400, 1) };
        At(cycle, .5, ring); // Cast 看到落点圈 → 进入 Drag
        Assert.That(cycle.Stage, Is.EqualTo(FishingStage.Drag));
        // 稳定拖一拍，记下目标
        var normal = At(cycle, .6, ring);
        Assert.That(normal.Single().Kind, Is.EqualTo(ActionKind.Move));
        // 鱼检测闪断（Fish=null）但落点圈可见：不再原地停着，继续朝最后目标拖
        var flicker = At(cycle, .7, ring with { Fish = null });
        Assert.That(flicker.Single().Kind, Is.EqualTo(ActionKind.Move),
            "a fish detection gap during drag keeps dragging toward the last seen target");
        Assert.That(cycle.Stage, Is.EqualTo(FishingStage.Drag));
    }

    [Test]
    public void Float_located_seeds_the_drag_target_so_a_missing_fish_frame_still_moves()
    {
        var cycle = ConfirmedAtCenter();
        var band = CenteredFish with { Fish = new FishingPoint(650, 400, 0) };
        At(cycle, .4, band);
        // 落点圈出现这一拍鱼还在：进入拖漂并记下目标
        var located = band with { Float = new FishingPoint(700, 400, 1) };
        At(cycle, .5, located);
        Assert.That(cycle.Stage, Is.EqualTo(FishingStage.Drag));
        // 下一拍鱼检测丢失，仍应朝刚记下的目标移动
        var gap = at(cycle, .6, located with { Fish = null });
        Assert.That(gap.Single().Kind, Is.EqualTo(ActionKind.Move));
    }

    private static FishingAction[] at(FishingCycle cycle, double time, FishingFrame frame) =>
        cycle.Tick(frame, TimeSpan.FromSeconds(time));

    [Test]
    public void Cast_is_held_back_until_the_catch_settle_time_so_the_press_is_not_eaten_as_reel_in()
    {
        // 钓获后鱼线还挂着，游戏要过几秒才自动收竿；这期间按左键会被当成「收杆」。
        var cycle = new FishingCycle(new FishingOptions { RangeDwell = 0 });
        var fish = new FishingFrame(new FishingPoint(900, 400, 0), null, false, false, false);
        At(cycle, 0, fish);
        At(cycle, .1, fish);
        At(cycle, .2, fish);
        Assert.That(cycle.Stage, Is.EqualTo(FishingStage.Align));
        Assert.That(At(cycle, .3, fish).Single().Kind, Is.EqualTo(ActionKind.Forward));
        // 对齐完成（鱼在左侧区间）时正好被「收竿等待」挡住：不切 Cast、不按左键
        cycle.HoldCastUntil(TimeSpan.FromSeconds(2));
        var inBand = fish with { Fish = new FishingPoint(650, 400, 0) };
        Assert.That(At(cycle, .4, inBand), Is.Empty);
        Assert.That(cycle.Stage, Is.EqualTo(FishingStage.Align));
        Assert.That(At(cycle, 1.9, inBand), Is.Empty);
        Assert.That(cycle.Stage, Is.EqualTo(FishingStage.Align));
        // 等待结束后立即按左键抛竿，不需要重新对齐
        var cast = At(cycle, 2.0, inBand);
        Assert.That(cast.Single().Kind, Is.EqualTo(ActionKind.PressLeft));
        Assert.That(cycle.Stage, Is.EqualTo(FishingStage.Cast));
    }

    [Test]
    public void Low_stamina_holds_off_confirmation_alignment_and_casting_until_recovered()
    {
        var staminaEmpty = new FishingFrame(new FishingPoint(900, 400, 0), null, false, false, false,
            LowStamina: true);
        var cycle = new FishingCycle(new FishingOptions { RangeDwell = 0 });
        for (var tick = 0; tick < 6; tick++)
            At(cycle, tick * .05, staminaEmpty);
        Assert.That(cycle.Stage, Is.EqualTo(FishingStage.Search),
            "no fish is confirmed while stamina is depleted (the game rejects the rod anyway)");

        // 恢复后经过与之前空样本的窗口期才会确认；对齐中途再次耗尽则暂停在 Align，不转向也不按 W
        var recovered = staminaEmpty with { LowStamina = false };
        foreach (var time in new[] { .6, .7, .8, .9, 1.0 })
            At(cycle, time, recovered);
        Assert.That(cycle.Stage, Is.EqualTo(FishingStage.Search),
            "confirmation waits for the depleted samples to slide out of the window");
        At(cycle, 1.1, recovered);
        Assert.That(cycle.Stage, Is.EqualTo(FishingStage.Align));
        var alignedButTired = CenteredFish with { LowStamina = true };
        Assert.That(At(cycle, 1.2, alignedButTired), Is.Empty);
        Assert.That(cycle.IsCentered, Is.False, "no W press happens while stamina is depleted");
        Assert.That(At(cycle, 1.3, alignedButTired with { Fish = null }), Is.Empty);
        Assert.That(cycle.Stage, Is.EqualTo(FishingStage.Align), "a missing fish does not drop the attempt while waiting for stamina");
        Assert.That(At(cycle, 1.4, CenteredFish).Single().Kind, Is.EqualTo(ActionKind.Forward),
            "alignment resumes with the W press once stamina is back");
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
