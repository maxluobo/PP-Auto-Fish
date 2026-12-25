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
        // 转向量按「偏移×0.7 ÷ 静态响应模型（中心 0.4 像素/计数，随偏离屏心按透视放大）」换算：
        // 154px 偏移、偏屏心 154px → 响应约 0.477 → 整型 -70，比旧版（偏移×0.5×3.22 约 -77 的等效步幅）略快一点
        Assert.That(At(cycle, .3, offCenter).Single(), Is.EqualTo(new FishingAction(ActionKind.Move, -70)));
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
    public void Align_gives_up_when_the_fish_cannot_be_centered_within_the_stuck_timeout()
    {
        var cycle = new FishingCycle(new FishingOptions { RangeDwell = 0 });
        // 一条一直在屏心右侧远处的鱼：每次都被限幅转向，但永远到不了屏心 → 15 秒后放弃回找鱼
        var farFish = new FishingFrame(new FishingPoint(1500, 400, 0), null, false, false, false);
        for (var index = 0; index <= 2; index++)
            At(cycle, index * .1, farFish);
        Assert.That(cycle.Stage, Is.EqualTo(FishingStage.Align));
        At(cycle, 15.1, farFish);
        Assert.That(cycle.Stage, Is.EqualTo(FishingStage.Align), "just under 15 seconds still aligning");
        var giveUp = At(cycle, 15.25, farFish);
        Assert.That(cycle.Stage, Is.EqualTo(FishingStage.Search));
        Assert.That(cycle.LastTransition?.Reason, Is.EqualTo(FishingTransitionReason.AlignStuck));
        Assert.That(giveUp, Is.Empty, "giving up does not press or release anything");
    }

    [Test]
    public void Far_fish_converges_to_the_cast_without_swinging_across_the_screen()
    {
        // 模拟真实镜头响应：屏心约 0.5 像素/鼠标计数，偏离屏心按透视放大（与程序内部估计的 0.4/350 略有出入，
        // 靠每步实测校准）。旧逻辑（偏移×0.5×3.22 计数）在边缘增益 ~2.4，一步把鱼从 78% 甩到 10% 来回振荡；
        // 新逻辑按估计响应一步消除 85% 偏移，几步内收到屏心 → 按 W → 进左带 → 抛竿，且不会甩到另一侧。
        var cycle = new FishingCycle(new FishingOptions { RangeDwell = 0 });
        var mouseScaleX = new FishingOptions().MouseScaleX;
        var fishX = 1500.0;
        var time = 0.0;
        var minFishX = fishX;
        var pressed = false;
        var moves = 0;
        double TrueResponse(double x) => 0.5 * (1 + Math.Pow((x - 960) / 320, 2));
        double Step(double dt)
        {
            time += dt;
            var frame = new FishingFrame(new FishingPoint(fishX, 400, 0), null, false, false, false);
            var actions = cycle.Tick(frame, TimeSpan.FromSeconds(time));
            foreach (var action in actions)
            {
                if (action.Kind == ActionKind.Move)
                {
                    fishX -= action.X * mouseScaleX * TrueResponse(fishX);
                    moves++;
                }
                if (action.Kind == ActionKind.PressLeft)
                    pressed = true;
            }
            minFishX = Math.Min(minFishX, fishX);
            return time;
        }
        for (var index = 0; index <= 2; index++)
            Step(.1);
        Assert.That(cycle.Stage, Is.EqualTo(FishingStage.Align));
        var guard = 0;
        while (!pressed && guard++ < 60)
            Step(.15);
        Assert.That(pressed, Is.True, "the cast is eventually pressed");
        Assert.That(cycle.Stage, Is.EqualTo(FishingStage.Cast));
        Assert.That(moves, Is.LessThanOrEqualTo(8), $"the far fish converges quickly (took {moves} moves)");
        Assert.That(minFishX, Is.GreaterThan(450),
            $"the fish is never swung across the centre to the opposite side (min x {minFishX:F0})");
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
