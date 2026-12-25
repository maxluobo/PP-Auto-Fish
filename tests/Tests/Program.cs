using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using XXB.Desktop;
using XXB.Desktop.Controls;
using XXB.Core.Abstractions;
using XXB.Core.CreatureOcr;
using XXB.Core.Fishing;
using XXB.Core.Runtime;
using XXB.Desktop.Session;
using XXB.Desktop.ViewModels;
using XXB.Desktop.Views;
using XXB.Windows.Capture;
using XXB.Windows.Inference;
using XXB.Windows.Input;
using XXB.Windows.Ocr;
using XXB.Windows.Storage;

internal static partial class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args is ["--capture-target", var title, .. var targetOptions])
        {
            var application = new Application();
            var content = new Grid { Background = Brushes.DeepSkyBlue };
            if (targetOptions is ["--recognition-label"])
                content.Children.Add(new TextBlock
                {
                    Text = "鲑鱼", FontFamily = new FontFamily("Microsoft YaHei"), FontSize = 19,
                    Foreground = Brushes.White, Background = Brushes.Black, Padding = new Thickness(5, 2, 5, 2),
                    Margin = new Thickness(90, 60, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top
                });
            var window = new Window
            {
                Title = title, Width = 345, Height = 240,
                Content = content
            };
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(90) };
            timer.Tick += (_, _) => application.Shutdown();
            timer.Start();
            application.Run(window);
            return;
        }
        if (args is ["--nunit-test", var testName, .. var testArguments])
        {
            if (!Enum.TryParse<NUnitTestCase>(testName, ignoreCase: true, out var testCase) ||
                !Enum.IsDefined(testCase))
                throw new ArgumentException($"Unknown NUnit test case '{testName}'.", nameof(args));

            RunNUnitTest(testCase, testArguments);
            return;
        }
    }

    private static void TestPortableStorePathSelection()
    {
        var testRoot = Path.Combine(AppContext.BaseDirectory, $"portable-store-path-{Guid.NewGuid():N}");
        var workspaceRoot = Path.Combine(testRoot, "source");
        var outputDirectory = Path.Combine(workspaceRoot, "src", "Desktop", "bin", "Debug", "net10.0-windows");

        try
        {
            Directory.CreateDirectory(outputDirectory);
            File.WriteAllText(Path.Combine(workspaceRoot, "XXB.slnx"), string.Empty);

            var sourceStore = PortableStore.ForApplication(outputDirectory, development: false);
            var developmentStore = PortableStore.ForApplication(outputDirectory, development: true);
            Check(sourceStore.DataDirectory == Path.Combine(workspaceRoot, "data"),
                "default source launch keeps its existing workspace data path");
            Check(developmentStore.DataDirectory == Path.Combine(workspaceRoot, "artifacts", "dev", "data"),
                "development launch isolates data under artifacts/dev");

            var packageRoot = Path.Combine(testRoot, "portable-package");
            var appDirectory = Path.Combine(packageRoot, "app");
            Directory.CreateDirectory(appDirectory);
            File.WriteAllText(Path.Combine(appDirectory, ".xxb-portable"), string.Empty);
            var portableStore = PortableStore.ForApplication(appDirectory, development: false);
            Check(portableStore.DataDirectory == Path.Combine(packageRoot, "data"),
                "portable launch keeps package-local data");
        }
        finally
        {
            if (Directory.Exists(testRoot))
                Directory.Delete(testRoot, recursive: true);
        }

        Console.WriteLine("PASS source, development and portable storage path selection");
    }

    private static void TestAdministratorPreference()
    {
        var root = Path.Combine(AppContext.BaseDirectory, $"administrator-preference-{Guid.NewGuid():N}");
        var store = new PortableStore(root);
        try
        {
            using (var session = new WorkingSession(store))
            {
                Check(!session.RunAsAdministrator, "administrator startup defaults off");
                session.SetRunAsAdministrator(true);
                Check(session.RunAsAdministrator, "administrator startup can be enabled");
            }

            using (var restored = new WorkingSession(store))
            {
                Check(restored.RunAsAdministrator, "administrator startup persists across sessions");
                restored.SetRunAsAdministrator(false);
            }

            using var disabled = new WorkingSession(store);
            Check(!disabled.RunAsAdministrator, "administrator startup can be disabled");
            var settings = store.Read<JsonElement>("config/settings.json");
            Check(settings.GetProperty("RunAsAdministrator").GetBoolean() == false,
                "administrator startup preference is stored in the portable settings file");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }

        Console.WriteLine("PASS administrator startup preference persistence");
    }

    private static void TestFirstRunNotice()
    {
        const string expectedMessage =
            "XXB 是免费开源的独立项目，可从 GitHub 获取。\n\n" +
            "本项目仅供技术学习与个人研究使用。使用前，请自行核对相关游戏的用户协议、平台规则及适用法律法规，确认使用本软件符合相关规定。" +
            "使用本软件可能产生的风险（包括但不限于账号封禁）由使用者自行承担；作者不承担因此产生的赔偿或补偿责任，也不提供申诉协助。";
        var root = Path.Combine(AppContext.BaseDirectory, $"first-run-notice-{Guid.NewGuid():N}");
        var store = new PortableStore(root);
        try
        {
            using (var firstRun = new WorkingSession(store))
            {
                Check(!firstRun.HasSeenOpenSourceNotice, "new settings show the first-run notice");
                firstRun.MarkOpenSourceNoticeSeen();
                Check(firstRun.HasSeenOpenSourceNotice, "acknowledging the notice updates session state");
            }

            var persisted = store.Read<JsonElement>("config/settings.json");
            Check(persisted.GetProperty("OpenSourceNoticeSeen").GetBoolean(),
                "notice acknowledgement is persisted in settings");

            using (var restarted = new WorkingSession(store))
                Check(restarted.HasSeenOpenSourceNotice, "restarted session does not show the notice again");

            var app = new App();
            app.InitializeComponent();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var dialog = new FirstRunNoticeDialog();
            Check(dialog.Title == "XXB 使用须知" && dialog.NoticeMessage == expectedMessage,
                "notice displays the title and complete use notice");
            Check(dialog.Width == 520 && dialog.SizeToContent == SizeToContent.Height &&
                dialog.ResizeMode == ResizeMode.NoResize,
                "notice sizes to its wrapped content without a maximize control");
            Check(Equals(((Button)dialog.FindName("AcknowledgeButton")!).Content, "我已知悉，继续") &&
                Equals(((Button)dialog.FindName("DeclineButton")!).Content, "退出软件"),
                "notice exposes explicit continue and decline choices");
            var acknowledgeButton = (Button)dialog.FindName("AcknowledgeButton")!;
            var declineButton = (Button)dialog.FindName("DeclineButton")!;
            Check(acknowledgeButton.IsDefault && declineButton.IsCancel,
                "notice supports Enter to continue and Escape to decline");
            Check(FirstRunNoticeDialog.IsAcknowledged(true) &&
                !FirstRunNoticeDialog.IsAcknowledged(false) &&
                !FirstRunNoticeDialog.IsAcknowledged(null),
                "only an explicit acknowledgement continues startup");

            dialog.Show();
            dialog.UpdateLayout();
            var message = (TextBlock)dialog.FindName("MessageText")!;
            var messageContentHeight = message.DesiredSize.Height - message.Margin.Top - message.Margin.Bottom;
            Check(message.ActualHeight > 0 &&
                message.ActualHeight + 1 >= messageContentHeight,
                $"notice text fits its measured layout (actual={message.ActualHeight}, required={messageContentHeight})");
            dialog.Close();
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }

        Console.WriteLine("PASS first-run open-source notice and persistence");
    }

    private static void TestRecognition()
    {
        var history = new RecognitionHistory(new Dictionary<string, string> { ["鲑鱼"] = "河流" },
            new Dictionary<string, int> { ["鲑鱼"] = 8 });
        Check(history.Observe("桂鱼") is null && history.Observe("桂鱼") is null, "wait for third OCR vote");
        Check(history.Observe("桂鱼") == "鲑鱼", "apply legacy correction");
        Check(history.Observe("桂鱼") is null, "deduplicate same popup");
        for (var index = 0; index < 3; index++)
            history.Observe("");
        Check(history.Observe("鲑 鱼") == "鲑鱼" && history.Total["鲑鱼"] == 10,
            "count an exact catalog match on the next popup");
        Console.WriteLine("PASS OCR voting, correction, rearm, cumulative counts");
    }

    private static void TestFishing()
    {
        var fishingLog = new WorkingSession.FishingRunLog();
        Check(fishingLog.Summary("正常结束") == "正常结束",
            "fishing run summaries omit total runtime");

        Check(!fishingLog.ObserveRedLine(FishingStage.Reel, false),
            "red-line absence does not produce a log event");
        Check(fishingLog.ObserveRedLine(FishingStage.Reel, true) &&
            !fishingLog.ObserveRedLine(FishingStage.Reel, true),
            "continuous red-line detections request only one log event");
        Check(!fishingLog.ObserveRedLine(FishingStage.Reel, false) &&
            fishingLog.ObserveRedLine(FishingStage.Reel, true),
            "a red-line detection is logged again after the signal disappears");
        Check(!fishingLog.ObserveRedLine(FishingStage.Bite, true) &&
            fishingLog.ObserveRedLine(FishingStage.Reel, true),
            "leaving the reel stage resets red-line log deduplication");

        Check(new ReelVisionOptions().RedLineClickCount == 1,
            "red-line click count defaults to one");
        var redLineCycle = new FishingCycle(new()
        {
            AutoFind = false,
            ReelVision = new() { RedLineClickCount = 2 }
        });
        redLineCycle.Tick(new(default, default, true, false, false), TimeSpan.Zero);
        var redLineActions = redLineCycle.Tick(new(default, default, false, false, true),
            TimeSpan.FromMilliseconds(100));
        Check(redLineActions.SequenceEqual([
                new FishingAction(ActionKind.ReleaseLeft, ReelOnly: true),
                new FishingAction(ActionKind.ClickLeft, X: 2, ReelOnly: true)
            ]),
            "red-line logging keeps the configured release-and-double-click action");

        var dialogue = new NewCatchDialogueTracker();
        foreach (var cue in new[] { "第一次", "上", "了", "钓", "钩", "到" })
        {
            var singleCueDialogue = new NewCatchDialogueTracker();
            Check(singleCueDialogue.Observe($"提示{cue}开始", FishingStage.Reel) &&
                singleCueDialogue.MatchedCue == cue,
                $"the single first-dialog cue '{cue}' immediately arms catch detection");
        }
        Check(dialogue.Observe("你上了钓钩，这是你第一次钓鱼", FishingStage.Reel),
            "the first-dialog markers immediately arm repeated clicking");
        Check(dialogue.MatchedCue == "第一次", "prefer the specific first-dialog phrase in the success evidence");
        Check(dialogue.Observe(null, FishingStage.Reel),
            "the first-dialog cue stays latched through a blank OCR frame");
        Check(dialogue.Observe("新鱼名字：鲑鱼", FishingStage.Reel),
            "the latched cue stays active when the second dialog changes the OCR text");
        Check(dialogue.Observe("第一次获得：金枪鱼", FishingStage.Reel),
            "the second dialog remains unrestricted even if it contains first-dialog keywords");
        Check(!dialogue.Observe("新鱼名字：鲑鱼", FishingStage.Search) &&
            !dialogue.Observe("新鱼名字：鲑鱼", FishingStage.Reel),
            "leaving the reel stage resets the dialogue tracker");

        var options = JsonSerializer.Deserialize<FishingOptions>(
            """{"CastMotion":{"InitialDownMin":100,"InitialDownMax":200,"LostFishMilliseconds":0,"LostFloatMilliseconds":0},"StaminaVision":{"HueMin":110,"HoleMax":0,"Region":{"X":1,"Y":2,"Width":30,"Height":40}}}""")!;
        Check(options.StaminaVision.Region == new WindowRegion(1, 2, 30, 40) &&
            options.StaminaVision.MonitoringSeconds == 3 &&
            JsonSerializer.SerializeToElement(options.StaminaVision).EnumerateObject()
                .Select(property => property.Name)
                .SequenceEqual(["Region", "MonitoringSeconds"]),
            "legacy stamina thresholds are ignored while the region and current 3-second interval load");
        Check(new FishingOptions().Sprint &&
            JsonSerializer.Deserialize<FishingOptions>("""{"Sprint":true}""")!.Sprint &&
            JsonSerializer.Deserialize<FishingOptions>("""{"AutoPatrol":false}""")!.Sprint,
            "the sprint switch defaults on and round-trips through settings json");
        // 抛竿后画面位移会让连续匹配失败；旧逻辑会死守旧坐标把鱼判成「消失」，这里验证重新捕获。
        var targetTracker = new FishingTargetTracker();
        var anchor = new FishCandidate(new FishingPoint(100, 100, 0), .9, 60, 40);
        Check(targetTracker.Select([anchor], TimeSpan.Zero)?.X == 100 &&
            targetTracker.Select([anchor], TimeSpan.FromMilliseconds(33))?.X == 100,
            "tracker keeps a steadily detected target");
        var jumped = new FishCandidate(new FishingPoint(260, 100, 0), .8, 60, 40);
        Check(targetTracker.Select([jumped], TimeSpan.FromMilliseconds(50)) is null,
            "a jump inside a single frame is not accepted as the same fish");
        Check(targetTracker.Select([jumped], TimeSpan.FromMilliseconds(400))?.X == 260,
            "a target unmatched for 250ms is reacquired instead of reported as vanished");
        targetTracker = new FishingTargetTracker();
        targetTracker.Select([anchor], TimeSpan.Zero);
        Check(targetTracker.Select([jumped with { Score = .3 }], TimeSpan.FromMilliseconds(400)) is null,
            "reacquiring still rejects a low-confidence fish");
        var cycle = new FishingCycle(options);
        var fish = new FishingPoint(960, 400, 0);
        var frame = new FishingFrame(fish, null, false, false, false);
        FishingAction[] At(double time, FishingFrame input) => cycle.Tick(input, TimeSpan.FromSeconds(time));
        // 确认跨度 200ms：t=0 首帧、t=0.2 凑满跨度且至少 3 帧命中；确认鱼只切到对齐阶段。
        At(0, frame);
        At(.1, frame);
        Check(At(.2, frame).Length == 0,
            "confirming a fish changes stage without an extra view movement");
        Check(cycle.LastTransition?.Reason == FishingTransitionReason.FishLocated, "record why alignment began");
        Check(cycle.Stage == FishingStage.Align && At(0.3, frame).Single().Kind == ActionKind.Forward, "align and step forward");
        Check(cycle.LastTransition is null, "a tick in the same stage does not repeat the transition");
        fish = new FishingPoint(650, 400, 0);
        frame = frame with { Fish = fish };
        At(0.6, frame);
        Check(At(1.2, frame).Select(action => action.Kind)
                .SequenceEqual([ActionKind.PressLeft]),
            "cast after range dwell presses once without releasing first");
        frame = frame with { Float = new FishingPoint(668, 382, 2) };
        At(1.8, frame);
        At(1.9, frame);
        Check(cycle.Stage == FishingStage.Drag, "untrusted bobber cannot release");
        frame = frame with { Float = new FishingPoint(668, 382, 1) };
        var arrival = At(2.0, frame);
        Check(arrival.Length == 2 && arrival[0].Kind == ActionKind.Move && arrival[1].Kind == ActionKind.ReleaseLeft &&
            cycle.Stage == FishingStage.Bite,
            "arrival nudges the bobber to the fish box centre and releases in the same tick");
        At(2.5, frame with { Bite = true });
        Check(cycle.LastTransition?.Reason == FishingTransitionReason.BiteDetected, "record why reeling began");
        Check(At(2.6, frame).Single() == new FishingAction(ActionKind.PressLeft, ReelOnly: true), "gate reel action");
        Check(At(2.7, frame with { LowStamina = true }).Single().Kind == ActionKind.ReleaseLeft, "release on low stamina");
        var firstCatchClick = At(4, frame with { NewCatch = true, NewCatchCue = "钓" });
        Check(firstCatchClick.Select(action => action.Kind)
                .SequenceEqual([ActionKind.ReleaseLeft, ActionKind.ClickNewCatchRegion]) &&
            cycle.Stage == FishingStage.Reel,
            "the first OCR cue immediately starts clicking the new-catch region");
        var repeatedCatchClick = At(4.1, frame with { NewCatch = true, NewCatchCue = "钓" });
        Check(repeatedCatchClick.Select(action => action.Kind)
                .SequenceEqual([ActionKind.ReleaseLeft, ActionKind.ClickNewCatchRegion]) &&
            cycle.Stage == FishingStage.Reel,
            "region clicking repeats while the tool indicator is absent");
        var catchActions = At(4.2, frame with { Tool = true, NewCatch = true, NewCatchCue = "钓" });
        Check(catchActions.Single().Kind == ActionKind.ReleaseLeft &&
            cycle.LastTransition == new FishingTransition(FishingTransitionReason.NewCatch, TimeSpan.FromSeconds(1.7), "钓"),
            "the tool indicator stops clicking and confirms the catch with its matched cue");
        At(4.3, frame with { NewCatch = true });
        Check(cycle.LastTransition is null, "the same catch signal in search does not create another catch event");

        // 拖漂中鱼消失：最后位置仍在 1.5n 内 → 立即松手进等待咬钩
        cycle = new FishingCycle(options with { RangeDwell = 0 });
        for (var index = 0; index <= 5; index++)
            At(index / 10d, frame with { Fish = new(960, 400, 0) });
        At(.6, frame);
        At(1.2, frame);
        var nearDrag = frame with { Fish = new(650, 400, 0), Float = new(680, 370, 1) };
        At(2.0, nearDrag);
        Check(cycle.Stage == FishingStage.Drag, "the near drag setup reaches the drag stage");
        var nearMissing = nearDrag with { Fish = null };
        var nearLost = At(2.033, nearMissing);
        Check(nearLost.Length == 2 && nearLost[0].Kind == ActionKind.Move && nearLost[1].Kind == ActionKind.ReleaseLeft &&
            cycle.Stage == FishingStage.Bite,
            "a target lost inside 1.5n nudges the bobber to its last box centre, then releases to the bite");
        Check(cycle.LastTransition?.Reason == FishingTransitionReason.DragFishLost,
            "record the release caused by a lost target inside the reach");
        At(2.1, nearMissing with { Bite = true });
        Check(cycle.Stage == FishingStage.Reel && cycle.LastTransition?.Reason == FishingTransitionReason.BiteDetected,
            "the bite after a near loss still starts reeling");

        // 到位阈值 n 与 1.5n 之间的余量：鱼还在时不算到位，消失后才据此松手
        cycle = new FishingCycle(options with { RangeDwell = 0 });
        for (var index = 0; index <= 5; index++)
            At(index / 10d, frame with { Fish = new(960, 400, 0) });
        At(.6, frame);
        At(1.2, frame);
        var arrivalThreshold = options.CastMotion.Arrival;
        var slackDrag = frame with
        {
            Fish = new FishingPoint(680 + (int)Math.Round(arrivalThreshold * 1.1), 370, 0),
            Float = new FishingPoint(680, 370, 1)
        };
        At(2.0, slackDrag);
        var slackTick = At(2.1, slackDrag);
        Check(slackTick.Length == 1 && slackTick[0].Kind == ActionKind.Move,
            "a target at 1.1n is still out of the arrival threshold and keeps dragging");
        var slackLost = At(2.2, slackDrag with { Fish = null });
        Check(slackLost.Length == 2 && slackLost[0].Kind == ActionKind.Move && slackLost[1].Kind == ActionKind.ReleaseLeft &&
            cycle.Stage == FishingStage.Bite,
            "the same target lost at 1.1n is inside the slack band and is nudged to its box centre before releasing");

        // 未启用收线时没有咬钩阶段，凑近也继续监测到 1.5 秒
        cycle = new FishingCycle(options with { RangeDwell = 0, Reel = false });
        for (var index = 0; index <= 5; index++)
            At(index / 10d, frame with { Fish = new(960, 400, 0) });
        At(.6, frame);
        At(1.2, frame);
        At(2.0, nearDrag);
        Check(At(2.1, nearMissing).Length == 0 && At(3.5, nearMissing).Length == 0,
            "without reeling a near loss keeps monitoring instead of releasing right away");
        Check(At(3.6, nearMissing).Single().Kind == ActionKind.ReleaseLeft &&
            cycle.Stage == FishingStage.Search &&
            cycle.LastTransition?.Reason == FishingTransitionReason.DragFishLostTimeout,
            "without reeling the monitor expiring rolls back to searching");

        // 失败水漂 id2 不允许走「凑近就等咬钩」，必须等监测超时
        cycle = new FishingCycle(options with { RangeDwell = 0 });
        for (var index = 0; index <= 5; index++)
            At(index / 10d, frame with { Fish = new(960, 400, 0) });
        At(.6, frame);
        At(1.2, frame);
        At(2.0, nearDrag with { Float = new(680, 370, 2) });
        Check(At(2.1, nearMissing with { Float = new(680, 370, 2) }).Length == 0 &&
            At(3.5, nearMissing with { Float = new(680, 370, 2) }).Length == 0,
            "a failed bobber inside the reach is not released on a lost target");
        Check(At(3.6, nearMissing with { Float = new(680, 370, 2) }).Single().Kind == ActionKind.ReleaseLeft &&
            cycle.Stage == FishingStage.Search,
            "a failed bobber keeps the lost target on the monitor timeout path");

        // 拖漂中鱼消失但距离过远 → 继续朝最后位置拖并监测 1.5 秒；期间鱼回来就继续拖，超时才回找鱼
        cycle = new FishingCycle(options with { RangeDwell = 0 });
        for (var index = 0; index <= 5; index++)
            At(index / 10d, frame with { Fish = new(960, 400, 0) });
        At(.6, frame);
        At(1.2, frame);
        var farDrag = frame with { Fish = new(900, 400, 0), Float = new(680, 370, 1) };
        At(2.0, farDrag);
        var farMissing = farDrag with { Fish = null };
        var carried = At(2.1, farMissing);
        Check(carried.Length == 1 && carried[0].Kind == ActionKind.Move &&
            At(3.5, farMissing).Length == 1 && cycle.Stage == FishingStage.Drag,
            "a far lost target keeps dragging toward the last seen position inside the monitor window");
        var resumed = At(3.6, farDrag);
        Check(resumed.Length == 1 && resumed[0].Kind == ActionKind.Move && cycle.Stage == FishingStage.Drag,
            "the target returning inside the monitor window continues the drag");
        Check(At(3.7, farMissing).Length == 1,
            "a fresh loss restarts the monitor window instead of resuming the old one");
        Check(At(5.1, farMissing).Length == 1, "the restarted monitor window still has not expired");
        Check(At(5.3, farMissing).Single().Kind == ActionKind.ReleaseLeft &&
            cycle.Stage == FishingStage.Search &&
            cycle.LastTransition?.Reason == FishingTransitionReason.DragFishLostTimeout,
            "the monitor expiring releases the drag and rolls back to searching");

        // 水漂丢失宽限缩短到 450ms，第 1 次丢失保留对齐状态松手重抛（不再退回找鱼）
        cycle = new FishingCycle(options with { RangeDwell = 0 });
        for (var index = 0; index <= 5; index++)
            At(index / 10d, frame with { Fish = new(960, 400, 0) });
        At(.6, frame);
        At(1.2, frame);
        At(2.0, farDrag);
        var lostBobber = farDrag with { Float = null };
        Check(At(2.1, lostBobber).Length == 0 && At(2.5, lostBobber).Length == 0,
            "a lost bobber waits out the shortened grace instead of the old full second");
        var bobberLoss = At(2.55, lostBobber);
        Check(bobberLoss.Single().Kind == ActionKind.ReleaseLeft &&
            cycle.Stage == FishingStage.Align && cycle.LastTransition?.Reason == FishingTransitionReason.FloatLost &&
            !cycle.IsCentered,
            "a lost bobber releases and rolls back to a full alignment instead of recasting in place");
        // 完整重新对齐：鱼在屏心先按 W 重新面向鱼，再走到位带后重新按左键
        var refaceAfterLoss = At(2.6, frame with { Fish = new FishingPoint(960, 400, 0) });
        Check(refaceAfterLoss.Single().Kind == ActionKind.Forward && cycle.IsCentered,
            "re-aligning after a bobber loss recentres the fish and presses W to face it again");
        var recastAfterLoss = At(2.7, frame);
        Check(recastAfterLoss.Select(action => action.Kind).SequenceEqual([ActionKind.PressLeft]) &&
            cycle.Stage == FishingStage.Cast && cycle.LastTransition?.Reason == FishingTransitionReason.CastAligned,
            "recasting after a bobber loss happens only after recentering and facing the fish again");

        // 鱼与水漂一起消失：水漂先按宽限丢失 → 回到对齐；对齐阶段鱼再丢 1 秒 → 回找鱼
        cycle = new FishingCycle(options with { RangeDwell = 0 });
        for (var index = 0; index <= 5; index++)
            At(index / 10d, frame with { Fish = new(960, 400, 0) });
        At(.6, frame);
        At(1.2, frame);
        At(2.0, farDrag);
        var bothMissing = farDrag with { Fish = null, Float = null };
        At(2.1, bothMissing);
        var bothRelease = At(2.55, bothMissing);
        Check(bothRelease.Single().Kind == ActionKind.ReleaseLeft &&
            cycle.Stage == FishingStage.Align && cycle.LastTransition?.Reason == FishingTransitionReason.FloatLost,
            "losing both targets releases through the bobber grace period first");
        Check(At(3.5, bothMissing).Length == 0 && cycle.Stage == FishingStage.Align &&
            cycle.LastTransition is null,
            "the alignment keeps waiting for the fish inside the lost grace");
        Check(At(4.4, bothMissing).Length == 0 && cycle.Stage == FishingStage.Align,
            "the alignment still waits before the one-second fish grace expires");
        At(4.5, bothMissing);
        Check(cycle.Stage == FishingStage.Search && cycle.LastTransition?.Reason == FishingTransitionReason.FishLost,
            "the fish staying missing for one second in alignment rolls back to searching");

        // 低帧率下的确认改用时间制：原先「≥5 帧」在 3Hz 下永远凑不齐；仍需至少 3 帧命中
        cycle = new FishingCycle(options with { RangeDwell = 0 });
        Check(At(0, frame with { Fish = new(900, 400, 0) }).Length == 0 &&
            !cycle.IsFishConfirmed(TimeSpan.Zero),
            "a single hit does not confirm the target");
        Check(At(.33, frame with { Fish = new(900, 400, 0) }).Length == 0 &&
            !cycle.IsFishConfirmed(TimeSpan.FromSeconds(.33)) && cycle.Stage == FishingStage.Search,
            "two hits are not enough to confirm the target");
        Check(At(.66, frame with { Fish = new(900, 400, 0) }).Length == 0 &&
            cycle.IsFishConfirmed(TimeSpan.FromSeconds(.66)) &&
            cycle.Stage == FishingStage.Align,
            "three hits at 3Hz confirm the target and enter alignment without extra view movement");

        cycle = new FishingCycle(options with { RangeDwell = 0 });
        At(0, frame with { Fish = new(200, 400, 0) });
        At(.1, frame with { Fish = new(1500, 400, 0) });
        Check(At(.2, frame with { Fish = new(200, 400, 0) }).Length == 0 &&
            cycle.Stage == FishingStage.Align,
            "jumping hits confirm once the rate and span bars are met without extra view movement");
        Check(At(.4, frame with { Fish = new(200, 400, 0) }).Single().Kind == ActionKind.Move,
            "alignment movement starts on the tick after confirmation");
        Check(cycle.SearchHitSpread > 150, "diagnostics expose the hit spread");

        cycle = new FishingCycle(options with { RangeDwell = 0 });
        for (var index = 0; index <= 5; index++)
            At(index / 10d, frame with { Fish = new(960, 400, 0) });
        At(.6, frame);
        Check(At(1.7, frame with { Float = null }).Single().Kind == ActionKind.ReleaseLeft &&
            cycle.Stage == FishingStage.Align && cycle.LastTransition?.Reason == FishingTransitionReason.FloatTimeout,
            "missing bobber is a timeout with the original rollback action");
        Check(!cycle.IsCentered &&
            At(1.8, frame with { Fish = new FishingPoint(960, 400, 0) }).Single().Kind == ActionKind.Forward,
            "a cast timeout recentres the fish and presses W to re-face it instead of recasting in place");
        Check(At(1.9, frame).Select(action => action.Kind).SequenceEqual([ActionKind.PressLeft]) &&
            cycle.LastTransition?.Reason == FishingTransitionReason.CastAligned,
            "the cast is pressed again only after re-centering and re-facing the fish");

        // 水漂反复丢失：第 1 次完整重新对齐（重新居中+按 W），第 2 次凑近重抛，第 3 次放弃回找鱼
        cycle = new FishingCycle(options with { RangeDwell = 0 });
        for (var index = 0; index <= 5; index++)
            At(index / 10d, frame with { Fish = new(960, 400, 0) });
        At(.6, frame);
        var onBobber = frame with { Fish = new(650, 400, 0), Float = new FishingPoint(668, 382, 1) };
        At(1.0, onBobber);
        var noBobber = onBobber with { Float = null };
        At(1.1, noBobber);
        var strike1 = At(1.55, noBobber);
        Check(strike1.Single().Kind == ActionKind.ReleaseLeft && cycle.Stage == FishingStage.Align &&
            cycle.LastTransition?.Reason == FishingTransitionReason.FloatLost && !cycle.IsCentered,
            "the first bobber loss rolls back to a full alignment instead of recasting in place");
        var refaceOnLoss = At(1.6, onBobber with { Fish = new FishingPoint(960, 400, 0) });
        Check(refaceOnLoss.Single().Kind == ActionKind.Forward && cycle.IsCentered,
            "the first loss recentres the fish and presses W to face it again");
        Check(At(1.7, onBobber).Select(action => action.Kind).SequenceEqual([ActionKind.PressLeft]),
            "after re-facing the fish the cast is pressed again");
        At(1.8, onBobber);
        At(1.9, noBobber);
        var strike2 = At(2.35, noBobber);
        Check(strike2.Single().Kind == ActionKind.ReleaseLeft && cycle.Stage == FishingStage.Align &&
            cycle.LastTransition?.Reason == FishingTransitionReason.FloatLost && !cycle.IsCentered,
            "the second bobber loss drops the alignment so the next cast approaches first");
        var approachAfterLoss = At(2.4, onBobber with { Fish = new FishingPoint(960, 400, 0), Float = null });
        Check(approachAfterLoss.Single() == new FishingAction(ActionKind.Forward, 500),
            "the second loss centres the view and presses the longer approach W");
        Check(At(2.5, frame).Select(action => action.Kind).SequenceEqual([ActionKind.PressLeft]),
            "after approaching the next cast is pressed again");
        At(2.6, onBobber);
        At(2.7, noBobber);
        var strike3 = At(3.15, noBobber);
        Check(strike3.Single().Kind == ActionKind.ReleaseLeft && cycle.Stage == FishingStage.Search &&
            cycle.LastTransition?.Reason == FishingTransitionReason.FloatLost,
            "the third bobber loss gives up this attempt and returns to searching");

        // 对齐转向：单调瞄向左带中心（不按鱼在屏心哪一侧翻边）；转向后等新画面再决定下一次转向
        cycle = new FishingCycle(new() { RangeDwell = 0 });
        var timedFrame = new FishingFrame(new FishingPoint(960, 400, 0), null, false, false, false)
        {
            CapturedAt = TimeSpan.Zero
        };
        At(0, timedFrame);
        At(.1, timedFrame);
        At(.2, timedFrame);
        Check(At(.3, timedFrame).Single().Kind == ActionKind.Forward, "aligned fish at screen center steps forward");
        var offBand = timedFrame with
        {
            Fish = new FishingPoint(820, 400, 0),
            CapturedAt = TimeSpan.FromMilliseconds(380)
        };
        var bandTurn = At(.4, offBand);
        Check(bandTurn.Length == 1 && bandTurn[0].Kind == ActionKind.Move && bandTurn[0].X == 21,
            "an off-band fish turns toward the left band centre with the overshoot-capped step (244px offset -> 21)");
        Check(At(.5, offBand with { CapturedAt = TimeSpan.FromMilliseconds(450) }).Length == 0,
            "a frame captured before the camera can respond (180ms) does not trigger another turn");
        Check(At(.6, offBand with { CapturedAt = TimeSpan.FromMilliseconds(590) }).Length == 1,
            "once a fresh frame arrives the correction resumes");

        // 屏心两侧的鱼朝同一方向转（目标不翻边），不会在 50% 处来回振荡
        cycle = new FishingCycle(new() { RangeDwell = 0 });
        At(0, timedFrame);
        At(.1, timedFrame);
        At(.2, timedFrame);
        At(.3, timedFrame);
        var justLeft = timedFrame with
        {
            Fish = new FishingPoint(959, 400, 0),
            CapturedAt = TimeSpan.FromMilliseconds(380)
        };
        var justRight = timedFrame with
        {
            Fish = new FishingPoint(961, 400, 0),
            CapturedAt = TimeSpan.FromMilliseconds(380)
        };
        var leftTurn = At(.4, justLeft).Single();
        cycle = new FishingCycle(new() { RangeDwell = 0 });
        At(0, timedFrame);
        At(.1, timedFrame);
        At(.2, timedFrame);
        At(.3, timedFrame);
        var rightTurn = At(.4, justRight).Single();
        Check(leftTurn is { Kind: ActionKind.Move, X: > 0 } && rightTurn is { Kind: ActionKind.Move, X: > 0 } &&
            Math.Abs(leftTurn.X - rightTurn.X) <= 2,
            "fish just left and just right of the centre line turn the same way (no side flip at 50%)");

        // 过冲上限：鱼很远（1600，偏屏心 640px）时一步也最多消除偏移的 45%（按最坏 1.6 像素/鼠标计数反推 = 55）；
        // 速度预算 TurnSpeed × 0.2s 仍作为上限（把 TurnSpeed 调小到 100 时预算 20 先起作用）
        cycle = new FishingCycle(new() { RangeDwell = 0 });
        At(0, timedFrame);
        At(.1, timedFrame);
        At(.2, timedFrame);
        At(.3, timedFrame);
        var farLeft = timedFrame with
        {
            Fish = new FishingPoint(1600, 400, 0),
            CapturedAt = TimeSpan.FromMilliseconds(380)
        };
        var bigTurn = At(.4, farLeft);
        Check(bigTurn.Single() is { Kind: ActionKind.Move, X: 89 },
            $"a far fish is turned one bounded step (1024px from the band centre -> 89, never swung past the centre) (got {bigTurn.SingleOrDefault()})");
        cycle = new FishingCycle(new() { RangeDwell = 0, Find = new(TurnSpeed: 100) });
        At(0, timedFrame);
        At(.1, timedFrame);
        At(.2, timedFrame);
        At(.3, timedFrame);
        var slowTurn = At(.4, farLeft);
        Check(slowTurn.Single() is { Kind: ActionKind.Move, X: 20 },
            $"a low TurnSpeed still caps the step (100 x 0.2s = 20) (got {slowTurn.SingleOrDefault()})");

        cycle = new FishingCycle(new() { AutoFind = false });
        for (var index = 0; index < 8; index++)
            Check(At(index / 10d, frame).Length == 0 && cycle.Stage == FishingStage.Search,
                "find off leaves even a supplied fish target alone");
        At(.8, frame with { Fish = null, Bite = true });
        Check(cycle.Stage == FishingStage.Reel, "reel is independent of finding fish");
        Check(At(2, frame with { Tool = true }).Single().Kind == ActionKind.ReleaseLeft &&
            cycle.LastTransition?.Reason == FishingTransitionReason.ToolVisible, "tool icon alone does not confirm a catch");
        At(3, frame with { Bite = true });
        Check(At(64, frame).Single().Kind == ActionKind.ReleaseLeft &&
            cycle.LastTransition == new FishingTransition(FishingTransitionReason.ReelTimeout, TimeSpan.FromSeconds(61)),
            "reel timeout does not confirm a catch");
        cycle.Reset(TimeSpan.FromSeconds(65));
        Check(cycle.LastTransition is null, "external resets do not report a completed stage");

        cycle = new FishingCycle(new() { RangeDwell = 0, BiteTimeout = 2, CastMotion = new(ClosedLoop: false) });
        for (var index = 0; index <= 5; index++)
            At(index / 10d, frame with { Fish = new(960, 400, 0) });
        At(.6, frame);
        At(1.2, frame);
        At(1.3, frame);
        Check(At(3.4, frame).Single() == new FishingAction(ActionKind.ClickLeft, ReelOnly: true) &&
            cycle.LastTransition?.Reason == FishingTransitionReason.BiteTimeout, "no bite keeps the existing retrial action");

        cycle = new FishingCycle(new() { Reel = false, RangeDwell = 0, CastMotion = new(ClosedLoop: false) });
        frame = frame with { Fish = new FishingPoint(960, 400, 0), Bite = true, Float = null };
        for (var index = 0; index <= 5; index++)
            At(index / 10d, frame);
        frame = frame with { Fish = fish };
        Check(At(.6, frame).Select(action => action.Kind)
                .SequenceEqual([ActionKind.PressLeft]),
            "reel off does not suppress casting");
        Check(At(1.2, frame).Length == 0 && cycle.Stage == FishingStage.Cast,
            "the cast keeps watching for the bobber inside the first second");
        Check(At(1.7, frame).Single().Kind == ActionKind.ReleaseLeft &&
            cycle.Stage == FishingStage.Align &&
            cycle.LastTransition?.Reason == FishingTransitionReason.FloatTimeout,
            "reel off skips waiting for a bite after casting");
        // 抛不到又走不近（鱼在出钩距离外）：凑近次数用完就放弃这条鱼，不再原地反复抛；回找鱼后重试计数清零
        cycle = new FishingCycle(options with { RangeDwell = 0 });
        var plain = new FishingFrame(new FishingPoint(650, 400, 0), null, false, false, false);
        var centeredFrame = plain with { Fish = new FishingPoint(960, 400, 0) };
        At(0, plain);
        At(.1, plain);
        At(.2, plain);
        Check(cycle.Stage == FishingStage.Align, "approach-limit setup confirms the fish");
        Check(At(.3, centeredFrame).Single().Kind == ActionKind.Forward, "approach-limit setup steps forward once");
        Check(At(.4, plain).Select(action => action.Kind).SequenceEqual([ActionKind.PressLeft]),
            "approach-limit setup presses the cast");
        var firstTimeout = At(1.5, plain);
        Check(firstTimeout.Single().Kind == ActionKind.ReleaseLeft &&
            cycle.LastTransition?.Reason == FishingTransitionReason.FloatTimeout && cycle.Stage == FishingStage.Align &&
            !cycle.IsCentered,
            "first cast timeout rolls back to a full re-alignment instead of an in-place retry");
        Check(At(1.6, centeredFrame).Single().Kind == ActionKind.Forward,
            "the first timeout recentres the fish and presses W to face it again");
        Check(At(1.7, plain).Select(action => action.Kind).SequenceEqual([ActionKind.PressLeft]),
            "the first timeout retries the cast after re-facing the fish");
        Check(At(2.8, plain).Single().Kind == ActionKind.ReleaseLeft &&
            cycle.LastTransition?.Reason == FishingTransitionReason.ApproachNeeded && !cycle.IsCentered,
            "two timeouts start the first approach");
        Check(At(2.9, centeredFrame).Single() == new FishingAction(ActionKind.Forward, 500),
            "the first approach centres and presses the longer W");
        Check(At(3.0, plain).Select(action => action.Kind).SequenceEqual([ActionKind.PressLeft]),
            "the cast is pressed again after the first approach");
        At(4.1, plain);
        At(4.2, centeredFrame);
        At(4.3, plain);
        Check(At(5.4, plain).Single().Kind == ActionKind.ReleaseLeft &&
            cycle.LastTransition?.Reason == FishingTransitionReason.ApproachNeeded,
            "two more timeouts start the second approach");
        Check(At(5.5, centeredFrame).Single() == new FishingAction(ActionKind.Forward, 500),
            "the second approach presses W again");
        At(5.6, plain);
        At(6.7, plain);
        At(6.8, centeredFrame);
        At(6.9, plain);
        var giveUp = At(8.0, plain);
        Check(giveUp.Single().Kind == ActionKind.ReleaseLeft && cycle.Stage == FishingStage.Search &&
            cycle.LastTransition?.Reason == FishingTransitionReason.CastUnreachable,
            "a third approach is refused and the unreachable fish is abandoned to searching");
        At(8.1, centeredFrame);
        At(8.2, centeredFrame);
        At(8.3, centeredFrame);
        Check(cycle.Stage == FishingStage.Align && cycle.LastTransition?.Reason == FishingTransitionReason.FishLocated,
            "the next fish is confirmed after giving up");
        Check(At(8.4, centeredFrame).Single().Kind == ActionKind.Forward, "the next fish steps forward once");
        Check(At(8.5, plain).Select(action => action.Kind).SequenceEqual([ActionKind.PressLeft]),
            "the next fish is cast");
        Check(At(9.6, plain).Single().Kind == ActionKind.ReleaseLeft &&
            cycle.LastTransition?.Reason == FishingTransitionReason.FloatTimeout && cycle.Stage == FishingStage.Align,
            "cast retry counters reset after giving up so the next fish starts with a plain retry");

        // 拖漂卡住（落点圈到了距离上限，边缘距离不再缩小）：不必等满 50 次移动，20 次无进展就按超限处理
        cycle = new FishingCycle(options with { RangeDwell = 0 });
        var onBobberFrame = plain with { Float = new FishingPoint(668, 382, 1) };
        At(0, plain);
        At(.1, plain);
        At(.2, plain);
        At(.3, centeredFrame);
        At(.4, plain);
        Check(At(.5, onBobberFrame).Length == 0 && cycle.Stage == FishingStage.Drag,
            "drag-stall setup reaches the drag stage");
        var farFrame = plain with
        {
            Fish = new FishingPoint(900, 400, 0),
            Float = new FishingPoint(680, 370, 1)
        };
        var stalledMoves = 0;
        for (var tick = 1; tick <= 20; tick++)
            if (At(.5 + tick * .01, farFrame).Single().Kind == ActionKind.Move)
                stalledMoves++;
        Check(stalledMoves == 20, "the stalled drag keeps issuing moves while the edge distance makes no progress");
        var stalled = At(.5 + 21 * .01, farFrame);
        Check(stalled.Single().Kind == ActionKind.ReleaseLeft && cycle.Stage == FishingStage.Align &&
            cycle.LastTransition?.Reason == FishingTransitionReason.DragLimit,
            "twenty moves without progress end the drag as a limit instead of dragging all fifty");

        Console.WriteLine("PASS fishing cycle replay");
    }

    private static void TestSharedCapture()
    {
        var source = new FakeCapture();
        using var capture = new SharedCapture(source);
        var callerThread = Environment.CurrentManagedThreadId;
        capture.Start(new WindowIdentity("first", "test.exe", ""));
        Check(WaitUntil(() => capture.Latest.Frame?.Width == 1, 1000), "background worker publishes the first frame");
        Check(capture.Latest.Frame?.CapturedAtTimestamp > 0, "published frames carry a monotonic capture timestamp");
        Check(source.LastThreadId != callerThread, "capture runs off the caller thread");
        capture.Stop();
        Check(capture.Latest.Frame is null, "stop clears old frame");
        capture.Start(new WindowIdentity("second", "test.exe", ""));
        Check(WaitUntil(() => capture.Latest.Frame?.Width == 2, 1000), "restart publishes the new target frame");

        var blocked = new BlockingCapture();
        using var switching = new SharedCapture(blocked);
        switching.Start(new WindowIdentity("first", "test.exe", ""));
        Check(blocked.FirstCaptureStarted.Wait(1000), "first capture enters the blocking source");
        var stopWatch = Stopwatch.StartNew();
        switching.Stop();
        Check(stopWatch.ElapsedMilliseconds < 100, "stop does not wait for an in-flight capture");
        switching.Start(new WindowIdentity("second", "test.exe", ""));
        blocked.ReleaseFirstCapture.Set();
        Check(blocked.SecondCaptureStarted.Wait(1000), "worker starts capture for the new target");
        Check(switching.Latest.Frame is null, "late old-target frame is not published during target switch");
        blocked.ReleaseSecondCapture.Set();
        Check(WaitUntil(() => switching.Latest.Frame?.Width == 2, 1000), "new target publishes after stale capture returns");
        Check(switching.Latest.Frame?.Width == 2, "late old-target frame is discarded");

        var disposingSource = new BlockingCapture();
        var disposing = new SharedCapture(disposingSource);
        disposing.Start(new WindowIdentity("first", "test.exe", ""));
        Check(disposingSource.FirstCaptureStarted.Wait(1000), "disposal test enters the blocking source");
        var disposeTask = disposing.DisposeAsync().AsTask();
        Check(!disposeTask.IsCompleted, "async disposal waits for the in-flight capture");
        disposingSource.ReleaseFirstCapture.Set();
        Check(disposeTask.Wait(1000), "async disposal completes after the capture returns");
        Check(disposing.Latest.Frame is null, "disposal discards the in-flight frame");
        Console.WriteLine("PASS capture lifecycle");
    }

    private static void TestStaleCapture()
    {
        var source = new StallingCapture();
        using var capture = new SharedCapture(source, TimeSpan.FromMilliseconds(50));
        capture.Start(new WindowIdentity("target", "test.exe", ""));
        Check(WaitUntil(() => capture.Latest.Frame is not null, 1000), "publish initial frame");
        Check(source.SecondCaptureStarted.Wait(1000), "next capture blocks after the first frame");
        Thread.Sleep(80);
        Check(capture.Latest is { Frame: null, Reason: "截图没有更新" }, "expire the old frame when capture stalls");
        capture.Stop();
        source.ReleaseSecondCapture.Set();
        Check(capture.Latest is { Frame: null, Reason: null }, "stopping clears the stale frame");
        Console.WriteLine("PASS stale capture invalidates its last frame");
    }

    private static void TestFishingDetectionLoop()
    {
        var lineOptions = new WhiteLineOptions();
        var coastOptions = new CoastlineOptions();
        var source = new FakeCapture();
        using var capture = new SharedCapture(source);
        using var cancellation = new CancellationTokenSource();
        capture.Start(new WindowIdentity("first", "test.exe", ""));

        var detector = new FishingDetectionLoop(capture, null, null, null,
            lineOptions, coastOptions, useCoast: false, cancellation.Token);
        try
        {
            Check(detector.Latest is null, "no snapshot is published before the first request");

            detector.Submit(new FishingDetectionRequest
            {
                Stage = FishingStage.Search,
                DetectFish = false,
                DetectLine = false,
                DetectCoast = false,
                ShowPreview = false,
            });

            Check(WaitUntil(() => detector.Latest is not null, 2000),
                "the detection thread publishes a snapshot for a new frame");
            var first = detector.Latest!;
            Check(first.FrameSequence > 0 && first.Frame.Width == 1, "snapshot carries the frame it was computed from");
            Check(first.Detections.Fish is null && first.Detections.Float is null,
                "idle request yields empty detections without touching any model");

            Check(WaitUntil(() => detector.Latest!.FrameSequence > first.FrameSequence, 2000),
                "a later capture frame produces a newer snapshot");

            // 停止采集后不应再有新快照，等待应超时返回而不是空转。
            capture.Stop();
            var idleWatch = Stopwatch.StartNew();
            var waited = detector.WaitAsync(detector.Latest!.FrameSequence, TimeSpan.FromMilliseconds(150),
                cancellation.Token).GetAwaiter().GetResult();
            Check(waited is null, "waiting with no new frame times out instead of spinning");
            Check(idleWatch.ElapsedMilliseconds is >= 100 and < 2000, "timeout returns near the requested deadline");

            var stopWatch = Stopwatch.StartNew();
            detector.Dispose();
            Check(stopWatch.ElapsedMilliseconds < 3000, "disposal joins the worker without hanging");
            Check(detector.Latest is not null, "snapshot remains readable after disposal");
        }
        finally
        {
            detector.Dispose();
            capture.Stop();
        }

        Console.WriteLine("PASS fishing detection thread publishes snapshots and stops cleanly");
    }

    private static bool WaitUntil(Func<bool> predicate, int milliseconds)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < milliseconds)
        {
            if (predicate())
                return true;
            Thread.Sleep(10);
        }
        return predicate();
    }

    private static void TestWhiteLinePatrol()
    {
        // 显式固定旧扇区（45→180），避免默认扇区后续调整改变本用例的取点范围。
        var options = new WhiteLineOptions(FeetX: 100, FeetY: 0, InnerRadius: 10, OuterRadius: 60,
            RadiusGrowth: 60, FeetGap: 0, MaximumHalfWidth: 8, TopComponents: 1, Arc: 135, ArcStart: 45);
        var mask = new byte[200 * 120];
        for (var y = 12; y < 85; y++)
        for (var x = y + 89; x < y + 94; x++)
            mask[y * 200 + x] = 1;
        for (var y = 8; y < 70; y++)
        for (var x = 25; x < 70; x++)
            mask[y * 200 + x] = 1;
        var sample = WhiteLineMask.Sample(mask, 200, 0, 0, options, 60);
        Check(sample is { Angle: > 45 and < 90, WithinInitialRadius: true }, "reject thick region and detect line beneath feet");
        var patrol = new WhiteLinePatrol(options);
        Check(patrol.Update(sample, TimeSpan.Zero, false, 40).Keys == MovementKeys.Back, "use legacy S key for forward sector");
        Check(patrol.Update(null, TimeSpan.FromMilliseconds(250), false, 40).Keys == MovementKeys.None && patrol.Radius == 120,
            "stop and grow search radius");
        Check(patrol.Update(null, TimeSpan.FromSeconds(2), false, 40).Turn, "turn when expanded search loses line");
        Check(patrol.Update(new(135, true), TimeSpan.FromSeconds(3), false, 40).Keys == (MovementKeys.Back | MovementKeys.Left) &&
            patrol.Radius == 60, "resume A and S and restore radius");
        patrol.Update(null, TimeSpan.FromSeconds(4), false, 40);
        Check(patrol.Update(null, TimeSpan.FromSeconds(12), false, 40).Stop &&
            !patrol.Update(null, TimeSpan.FromSeconds(12), true, 40).Stop, "respect patrol timeout and safe debug mode");
        // 内圈寻路只在「找不到线」时换向：外圈向右（TurnLeft=false），内圈向左。
        var outerLost = new WhiteLinePatrol(options with { InnerRing = false });
        outerLost.Update(null, TimeSpan.FromSeconds(1), false, 40);
        var outerTurn = outerLost.Update(null, TimeSpan.FromSeconds(2), false, 40);
        var innerLost = new WhiteLinePatrol(options with { InnerRing = true });
        innerLost.Update(null, TimeSpan.FromSeconds(1), false, 40);
        var innerTurn = innerLost.Update(null, TimeSpan.FromSeconds(2), false, 40);
        Check(outerTurn.Turn && !outerTurn.TurnLeft && innerTurn.Turn && innerTurn.TurnLeft,
            "inner ring turns the opposite way from the outer ring when the line is lost");
        Console.WriteLine("PASS white-line filtering, steering and search replay");
    }

    private static void TestPrintWindow()
    {
        var title = "XXB capture check " + Guid.NewGuid().ToString("N");
        using var target = StartWindowTarget(title);
        try
        {
            var capture = new PrintWindowCapture();
            var identity = WaitForTarget(capture, target, title);
            Check(SpinWait.SpinUntil(() =>
            {
                var frame = capture.Capture(identity).Frame;
                Thread.Sleep(40);
                return frame is not null && ContainsBluePixel(frame);
            }, 5000), "PrintWindow returns expected pixels");
            Console.WriteLine("PASS PrintWindow client pixels");
        }
        finally
        {
            CloseWindowTarget(target);
        }
    }

    private static Process StartWindowTarget(string title, bool showRecognitionLabel = false)
    {
        var assembly = typeof(Program).Assembly.Location;
        var executable = Path.ChangeExtension(assembly, ".exe");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        start.ArgumentList.Add("--capture-target");
        start.ArgumentList.Add(title);
        if (showRecognitionLabel)
            start.ArgumentList.Add("--recognition-label");
        return Process.Start(start)!;
    }

    private static WindowIdentity WaitForTarget(PrintWindowCapture capture, Process target, string title)
    {
        WindowIdentity? identity = null;
        var wait = Stopwatch.StartNew();
        while (!target.HasExited && wait.Elapsed < TimeSpan.FromSeconds(15))
        {
            identity = capture.ListWindows().FirstOrDefault(window => window.Title == title);
            if (identity is not null)
                return identity;
            Thread.Sleep(50);
        }
        throw new InvalidOperationException(target.HasExited ? $"capture target exited ({target.ExitCode})" : "find actual test window");
    }

    private static void CloseWindowTarget(Process target)
    {
        if (!target.HasExited && !target.CloseMainWindow())
            target.Kill();
        if (!target.WaitForExit(3000))
        {
            target.Kill();
            target.WaitForExit();
        }
    }

    private static void TestBackgroundInput()
    {
        using var window = new HwndSource(new HwndSourceParameters("XXB input check")
        {
            Width = 1, Height = 1, WindowStyle = unchecked((int)0x80000000)
        });
        var messages = new List<int>();
        var clickCoordinates = new List<(int X, int Y)>();
        var buttonCoordinates = new List<(int Message, int X, int Y)>();
        window.AddHook(ObserveMessage);
        var input = new FishingInput();
        var frame = new CapturedFrame(1, 1920, 1080, new byte[4], window.Handle, (uint)Environment.ProcessId);
        var newCatchRegion = new WindowRegion(422, 734, 1075, 335);
        var press = new FishingAction(ActionKind.PressLeft, ReelOnly: true);
        try
        {
            input.Apply(frame, press, safeMode: true, backgroundReel: true);
            input.Apply(frame with { ProcessId = frame.ProcessId + 1 }, press, safeMode: false, backgroundReel: true);
            input.Apply(frame, press, safeMode: false, backgroundReel: false);
            input.Apply(frame, press with { ReelOnly = false }, safeMode: false, backgroundReel: true);
            Check(!input.ClickRegion(frame with { Width = 1920, Height = 1080 }, newCatchRegion,
                    safeMode: true, backgroundClick: true) &&
                !input.ClickRegion(frame with { ProcessId = frame.ProcessId + 1 }, newCatchRegion,
                    safeMode: false, backgroundClick: true),
                "safe mode and a mismatched process block new-catch background clicks");
            PumpUntil(() => messages.Count > 0, 100);
            Check(messages.Count == 0, "safety, window identity and reel-only gates block native input");
            Check(!FishingInput.IsForeground(frame), "the reel target window is not foreground");
            input.Apply(frame, press, safeMode: false, backgroundReel: true);
            input.Apply(frame, press, safeMode: false, backgroundReel: true);
            input.ReleaseAll();
            Check(PumpUntil(() => messages.Count >= 2, 2000) && messages.SequenceEqual([0x0201, 0x0202]),
                "background reel posts one left button down and releases it");
            Check(buttonCoordinates.SequenceEqual([(0x0201, 960, 540), (0x0202, 960, 540)]),
                "background reel posts down and up at the same target-client center while unfocused");
            clickCoordinates.Clear();
            buttonCoordinates.Clear();
            Check(input.ClickRegion(frame with { Width = 1920, Height = 1080 }, newCatchRegion,
                    safeMode: false, backgroundClick: true) &&
                PumpUntil(() => messages.Count >= 4, 2000) &&
                messages.TakeLast(2).SequenceEqual([0x0201, 0x0202]) &&
                clickCoordinates.SequenceEqual([(959, 901)]) &&
                buttonCoordinates.SequenceEqual([(0x0201, 959, 901), (0x0202, 959, 901)]),
                "new-catch background click posts a down/up pair at the OCR region center");
        }
        finally
        {
            input.ReleaseAll();
        }
        Console.WriteLine("PASS background input target and safety gates, press and release");

        nint ObserveMessage(nint handle, int message, nint wParam, nint lParam, ref bool handled)
        {
            if (message is 0x0201 or 0x0202)
            {
                messages.Add(message);
                if (message == 0x0201)
                {
                    var packed = unchecked((uint)(long)lParam);
                    var point = ((int)(packed & 0xFFFF), (int)((packed >> 16) & 0xFFFF));
                    clickCoordinates.Add(point);
                    buttonCoordinates.Add((message, point.Item1, point.Item2));
                }
                else if (message == 0x0202)
                {
                    var packed = unchecked((uint)(long)lParam);
                    buttonCoordinates.Add((message, (int)(packed & 0xFFFF), (int)((packed >> 16) & 0xFFFF)));
                }
            }
            return 0;
        }
    }

    private static void TestCoastlinePatrol()
    {
        const int width = 480, height = 270;
        var mask = new byte[width * height];
        for (var y = 0; y < height; y++)
            Array.Fill(mask, y < 140 ? (byte)1 : (byte)2, y * width, width);
        var options = new CoastlineOptions();
        var sample = CoastlineObservation.FromMasks(mask, width, height, 240, 170);
        Check(sample is
            {
                Heading: .5, Gap: > 115 and < 125, Footing: true, RightClear: true, LeftClear: true,
                BackLeftClear: true, ForwardLeftClear: true, DockInLane: false
            },
            "coastline geometry and walkable beach on both sides");
        var dockLeftMask = (byte[])mask.Clone();
        for (var y = 145; y < 195; y++)
            Array.Fill(dockLeftMask, (byte)4, y * width + 165, 68);
        var dockLeftGeometry = CoastlineObservation.FromMasks(dockLeftMask, width, height, 240, 170);
        Check(dockLeftGeometry is { LeftDockInLane: true, DockInLane: false },
            "detect a dock in the left patrol lane");
        var oldCoastlineOptions = System.Text.Json.JsonSerializer.Deserialize<CoastlineOptions>("{}");
        Check(new CoastlineOptions().Direction == CoastlineDirection.Right &&
            oldCoastlineOptions is { Direction: CoastlineDirection.Right },
            "default and older coastline settings patrol right");
        Check(System.Text.Json.JsonSerializer.Deserialize<CoastlineOptions>(
                System.Text.Json.JsonSerializer.Serialize(new CoastlineOptions
                    { Direction = CoastlineDirection.Left })) is
            { Direction: CoastlineDirection.Left },
            "persist the selected left patrol direction");

        var patrol = new CoastlinePatrol(options);
        Check(patrol.Update(sample, TimeSpan.Zero, false).Keys == MovementKeys.Right,
            "start moving on the first frame after the shore direction is known");
        patrol.Update(sample, TimeSpan.FromSeconds(.1), false);
        Check(patrol.Update(sample, TimeSpan.FromSeconds(.2), false) is
            { Keys: MovementKeys.Right, DockDetour: false }, "follow confirmed shore");
        Check(patrol.Update(sample with { Gap = 70 }, TimeSpan.FromSeconds(.8), false).Keys ==
            (MovementKeys.Back | MovementKeys.Right), "follow a clear diagonal while increasing distance");
        Check(patrol.Update(sample with { Gap = 250 }, TimeSpan.FromSeconds(1.4), false) is
            { Keys: MovementKeys.Forward, Phase: "岸距过远：只按前进" },
            "press W only when the shore gap exceeds twice the target");
        // 一步 WASD 没走完之前，中途出现的判断（这里用丢失海岸线）要等这一步结束再生效。
        // 步长常量 MovementStep 现为 100ms，所以 200ms 起步的这一步在 300ms 前都保持原键。
        var stepping = new CoastlinePatrol(options);
        stepping.Update(sample, TimeSpan.Zero, false);
        stepping.Update(sample, TimeSpan.FromMilliseconds(100), false);
        Check(stepping.Update(sample, TimeSpan.FromMilliseconds(200), false).Keys == MovementKeys.Right &&
            stepping.Update(sample with { Heading = null }, TimeSpan.FromMilliseconds(250), false).Keys ==
            MovementKeys.Right,
            "a started movement step keeps its keys even when the coast disappears mid-step");
        Check(stepping.Update(sample with { Heading = null }, TimeSpan.FromMilliseconds(400), false) is
            { Keys: MovementKeys.None, Phase: "寻找海岸" },
            "the next judgement only runs after the held step finishes");
        var leftPatrol = new CoastlinePatrol(options with { Direction = CoastlineDirection.Left });
        leftPatrol.Update(sample, TimeSpan.Zero, false);
        leftPatrol.Update(sample, TimeSpan.FromSeconds(.1), false);
        Check(leftPatrol.Update(sample, TimeSpan.FromSeconds(.2), false).Keys == MovementKeys.Left &&
            leftPatrol.Update(sample with { Gap = 70 }, TimeSpan.FromSeconds(.8), false).Keys ==
            (MovementKeys.Back | MovementKeys.Left), "follow a clear left route and its diagonal");
        var blockedLeft = sample with
        {
            LeftClear = false,
            BackLeftClear = false,
            ForwardLeftClear = false,
            BackClear = false,
            ForwardClear = false
        };
        leftPatrol = new CoastlinePatrol(options with { Direction = CoastlineDirection.Left });
        leftPatrol.Update(blockedLeft, TimeSpan.Zero, false);
        leftPatrol.Update(blockedLeft, TimeSpan.FromSeconds(.1), false);
        Check(leftPatrol.Update(blockedLeft, TimeSpan.FromSeconds(.2), false) is
            { Keys: MovementKeys.None, Stop: false },
            "do not substitute the right-side route when the selected left route is blocked");
        var dock = sample with { DockInLane = true };
        patrol = new CoastlinePatrol(options);
        patrol.Update(dock, TimeSpan.FromSeconds(1), false);
        patrol.Update(dock, TimeSpan.FromSeconds(1.1), false);
        Check(patrol.Update(dock, TimeSpan.FromSeconds(1.2), false).Keys ==
                (MovementKeys.Back | MovementKeys.Right) &&
            patrol.Update(dock, TimeSpan.FromSeconds(1.8), false).Keys == MovementKeys.Right &&
            patrol.Update(dock, TimeSpan.FromSeconds(2.8), false).Keys == MovementKeys.Forward &&
            patrol.Update(dock, TimeSpan.FromSeconds(5), false).Keys == MovementKeys.None,
            "replay dock bypass and cooldown, backing diagonally then advancing straight");
        var dockReplay = new CoastlinePatrol(options);
        dockReplay.Update(dock, TimeSpan.FromSeconds(1), false);
        dockReplay.Update(dock, TimeSpan.FromSeconds(1.1), false);
        var dockBack = dockReplay.Update(dock, TimeSpan.FromSeconds(1.2), false);
        var dockSide = dockReplay.Update(dock, TimeSpan.FromSeconds(1.8), false);
        var dockForward = dockReplay.Update(dock, TimeSpan.FromSeconds(2.8), false);
        var dockWait = dockReplay.Update(dock, TimeSpan.FromSeconds(5), false);
        Check(dockBack.DockDetour && dockSide.DockDetour && dockForward.DockDetour && dockWait.DockDetour,
            "dock bypass legs opt out of sprinting");
        Check(new CoastlineDecision(MovementKeys.Forward, 0, "沿海岸巡逻").SprintAllowed == false &&
            new CoastlineDecision(MovementKeys.Forward | MovementKeys.Right, 0, "沿海岸巡逻").SprintAllowed &&
            new CoastlineDecision(MovementKeys.None, 0, "调整面海方向").SprintAllowed == false &&
            new CoastlineDecision(MovementKeys.Forward | MovementKeys.Right, 0, "沿海岸巡逻", Stop: true).SprintAllowed == false &&
            new CoastlineDecision(MovementKeys.Forward | MovementKeys.Right, 0, "绕行码头：前进")
            {
                DockDetour = true
            }.SprintAllowed == false,
            "only lateral shoreline patrol legs may sprint (pure W/S distance fixes and dock bypass may not)");
        var dockOnLeft = sample with { LeftDockInLane = true };
        leftPatrol = new CoastlinePatrol(options with { Direction = CoastlineDirection.Left });
        leftPatrol.Update(dockOnLeft, TimeSpan.FromSeconds(1), false);
        leftPatrol.Update(dockOnLeft, TimeSpan.FromSeconds(1.1), false);
        Check(leftPatrol.Update(dockOnLeft, TimeSpan.FromSeconds(1.2), false).Keys ==
                (MovementKeys.Back | MovementKeys.Left) &&
            leftPatrol.Update(dockOnLeft, TimeSpan.FromSeconds(1.8), false).Keys == MovementKeys.Left &&
            leftPatrol.Update(dockOnLeft, TimeSpan.FromSeconds(2.8), false).Keys == MovementKeys.Forward &&
            leftPatrol.Update(dockOnLeft, TimeSpan.FromSeconds(5), false).Keys == MovementKeys.None,
            "replay dock bypass with the selected left side, backing diagonally then advancing straight");
        // 前进方向半屏内石头持续 2 秒就掉头；对侧石头不触发。
        var rockPatrol = new CoastlinePatrol(options with { Direction = CoastlineDirection.Right });
        var rightRock = sample with { RockOnRight = true };
        rockPatrol.Update(rightRock, TimeSpan.Zero, false);
        rockPatrol.Update(rightRock, TimeSpan.FromSeconds(1), false);
        var rockTurned = rockPatrol.Update(rightRock, TimeSpan.FromSeconds(2.1), false);
        Check(rockTurned.DirectionChanged && rockTurned.Phase.Contains("换向"),
            "rocks on the travel side for two seconds flip the patrol direction");
        var leftRockPatrol = new CoastlinePatrol(options with { Direction = CoastlineDirection.Right });
        var leftRock = sample with { RockOnLeft = true };
        leftRockPatrol.Update(leftRock, TimeSpan.Zero, false);
        leftRockPatrol.Update(leftRock, TimeSpan.FromSeconds(3), false);
        Check(!leftRockPatrol.Update(leftRock, TimeSpan.FromSeconds(3.1), false).DirectionChanged,
            "rocks on the opposite side never flip the direction");
        // 绕码头必须先确认 Shift 已松开：按住时原地等待，松开后才开始第一段后退。
        var sprintDock = new CoastlinePatrol(options with { Direction = CoastlineDirection.Left });
        sprintDock.Update(dockOnLeft, TimeSpan.FromSeconds(1), false);
        sprintDock.Update(dockOnLeft, TimeSpan.FromSeconds(1.1), false);
        var sprintDockStart = sprintDock.Update(dockOnLeft, TimeSpan.FromSeconds(1.2), false);
        Check(sprintDockStart.Phase == "绕行码头：后退+左移" &&
            sprintDockStart.Keys == (MovementKeys.Back | MovementKeys.Left) &&
            sprintDockStart.DockDetour,
            "dock detour starts immediately on confirmation, without a sprint-release gate");
        // 自动换向模式绕码头走固定节奏：S 1.0s → A/D 2.0s → W 3.0s，三段结束立刻回到巡线，不再等冷却。
        // 自动模式从「向左」起步，因此码头要落在左带才会被确认。
        var autoPatrol = new CoastlinePatrol(options with { Direction = CoastlineDirection.Auto });
        autoPatrol.Update(dockOnLeft, TimeSpan.FromSeconds(1), false);
        autoPatrol.Update(dockOnLeft, TimeSpan.FromSeconds(1.1), false);
        var autoBack = autoPatrol.Update(dockOnLeft, TimeSpan.FromSeconds(1.2), false);
        var autoSide = autoPatrol.Update(dockOnLeft, TimeSpan.FromSeconds(2.9), false);
        var autoForward = autoPatrol.Update(dockOnLeft, TimeSpan.FromSeconds(5), false);
        var autoDone = autoPatrol.Update(dockOnLeft, TimeSpan.FromSeconds(7.4), false);
        Check(autoBack.Keys == (MovementKeys.Back | MovementKeys.Left) &&
            autoSide.Keys == MovementKeys.Left &&
            autoForward.Keys == MovementKeys.Forward &&
            !autoDone.Phase.StartsWith("绕行码头"),
            $"auto dock bypass runs 1000/2000/3000 ms then returns to patrol without cooldown " +
            $"(back={autoBack.Keys}, side={autoSide.Keys}, forward={autoForward.Keys}, done={autoDone.Phase})");

        var search = new CoastlinePatrol(options with { TurnSpeed = 1000, MinimumTurnSpeed = 400 });
        var lost = sample with { Heading = null };
        var held = search.Update(lost, TimeSpan.Zero, false);
        Check(held.Turn == -20 && held.Phase == "寻找海岸" && !held.Stop,
            "use configured turn floor while still hunting for the coastline");
        var lateHold = search.Update(lost, TimeSpan.FromSeconds(3.9), false);
        Check(lateHold.Phase == "寻找海岸" && !lateHold.Stop,
            "a lost coastline keeps turning gently through the first four seconds");
        var sweepStart = search.Update(lost, TimeSpan.FromSeconds(4.2), false);
        Check(sweepStart.Phase == "扫描海岸" && !sweepStart.Stop && Math.Abs(sweepStart.Turn) > 20,
            "four seconds without a coastline switches to sweeping the view");
        var sweepFlip = search.Update(lost, TimeSpan.FromSeconds(4.8), false);
        Check(sweepFlip.Phase == "扫描海岸" && Math.Sign(sweepFlip.Turn) != Math.Sign(sweepStart.Turn),
            "the sweep alternates direction");
        var sweepWide = search.Update(lost, TimeSpan.FromSeconds(5.9), false);
        Check(sweepWide.Phase == "扫描海岸" && !sweepWide.Stop &&
            Math.Abs(sweepWide.Turn) > Math.Abs(sweepStart.Turn),
            "the sweep widens as it approaches the end of its window");
        Check(search.Update(lost, TimeSpan.FromSeconds(6.2), false).Stop,
            "stop patrolling only after both the hold and the sweep fail");
        Console.WriteLine("PASS coastline geometry, directional movement, dock bypass and recovery replay");
    }


    private static void TestLegacyFishingTemplateCompatibility()
    {
        var root = Path.Combine(AppContext.BaseDirectory, $"legacy-template-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var store = new PortableStore(root);
        try
        {
            using (var initial = new WorkingSession(store)) { }
            var fields = store.Read<JsonElement>("config/settings.json").EnumerateObject()
                .ToDictionary(property => property.Name, property => property.Value.Clone());
            using var savedTemplates = JsonDocument.Parse(
                """{"templates":[{"name":"legacy","params":{"conf_fish":62,"sw_bg_input":true,"sl:到位停留":750,"coast_turn_speed":4500,"coast_turn_speed_min":900,"sl:人物坐标 X":800,"sl:人物坐标 Y":500,"roi_left":352,"roi_up":210,"roi_right":-20,"roi_down":95,"det_ignore_top":15,"sl:初始下移 最小":1200,"sl:鱼丢失宽限":5,"sl:橙色 H 下限":130,"sl:孔洞占比 下限 %":65,"sl:ROI 起 x":1550}}]}""");
            fields["Templates"] = savedTemplates.RootElement.Clone();
            store.Write("config/settings.json", fields);
            using var restored = new WorkingSession(store);
            Check(restored.FishingTemplates.Contains("legacy") &&
                restored.FishingTemplates.Contains("海钓") && restored.FishingTemplates.Contains("湖钓") &&
                restored.FishingTemplates.Contains("仅识别拉线（后台）"),
                "restore saved legacy and built-in templates");
            var oldLine = restored.GetInference(InferenceTask.LineSegmentation);
            restored.ApplyFishingTemplate("legacy");
            Check(restored.BackgroundReel && restored.GetInference(InferenceTask.Detection).Threshold == 62 &&
                restored.GetInference(InferenceTask.LineSegmentation) == oldLine, "apply template without changing the other route");
            Check(restored.FishingOptions.Find.PatrolRegion == new WindowRegion(448, 290, 332, 305) &&
                restored.FishingOptions.Find.GeneralRegion == new WindowRegion(0, 162, 1920, 918),
                "Python template uses its own feet, signed offsets and upper exclusion");
            var saved = store.Read<JsonElement>("config/settings.json");
            var fishing = saved.GetProperty("Fishing");
            Check(restored.FishingOptions.StaminaVision.Region.X == 1550 &&
                !fishing.GetProperty("StaminaVision").TryGetProperty("HueMin", out _) &&
                !fishing.GetProperty("CastMotion").TryGetProperty("InitialDownMin", out _),
                "legacy template can change the stamina region but cannot restore fixed settings");
            Check(fishing.GetProperty("RangeDwell").GetDouble() == 0.75 &&
                fishing.GetProperty("Coastline").GetProperty("TurnSpeed").GetInt32() == 4500 &&
                fishing.GetProperty("Coastline").GetProperty("MinimumTurnSpeed").GetInt32() == 900,
                "convert legacy template timing");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
        Console.WriteLine("PASS legacy fishing template compatibility");
    }

    private static void TestCatalogEdits()
    {
        var root = Path.Combine(AppContext.BaseDirectory, $"catalog-test-{Guid.NewGuid():N}");
        var store = new PortableStore(root);
        try
        {
            store.Write("stats/creatures.json", new Dictionary<string, int> { ["鲑鱼"] = 4 });
            using (var setup = new WorkingSession(store))
                setup.SaveCatalog([new("catalog-id", "鲑鱼", "河流")]);
            using var catalogSession = new WorkingSession(store);
            var entry = catalogSession.GetCatalog().Single();
            catalogSession.SaveCatalog([entry with { Name = "大鲑鱼", Habitat = "海岸" }]);
            using var final = new WorkingSession(store);
            Check(final.GetCatalog().Single() == new CatalogEntry("catalog-id", "大鲑鱼", "海岸") &&
                final.RecognitionGroups.Count == 0 &&
                store.Read<JsonElement>("config/settings.json").GetProperty("CreatureTotals").GetProperty("大鲑鱼").GetInt32() == 4,
                "catalog edits retain stable ID and historical counts without adding them to the new session");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
        Console.WriteLine("PASS catalog edits preserve IDs and historical counts");
    }

    private static void TestRegionMigration()
    {
        var root = Path.Combine(AppContext.BaseDirectory, $"regions-test-{Guid.NewGuid():N}");
        var store = new PortableStore(root);
        const string path = "config/settings.json";
        using var old = JsonDocument.Parse("""
            {
              "Region": {"X": 10, "Y": 20, "Width": 30, "Height": 40},
              "Fishing": {
                "WhiteLine": {"FeetX": 600, "FeetY": 200},
                "Find": {"Left": 900, "Up": 400, "Right": -50, "Down": 20, "IgnoreTop": 30},
                "StaminaVision": {"Left": 100, "Top": 200, "Right": 140, "Bottom": 230},
                "ReelVision": {"BiteLeft": 20, "BiteTop": 30, "BiteRight": 120, "BiteBottom": 230,
                               "LineLeft": 400, "LineTop": 300, "LineRight": 1531, "LineBottom": 650}
              },
              "Templates": {
                "builtinPresetVersion": 1,
                "templates": [{"name": "自定义", "params": {"custom_legacy_key": 42, "csharpPreset": {
                  "Options": {"WhiteLine": {"FeetX": 1000, "FeetY": 700},
                              "Find": {"Left": 300, "Up": 300, "Right": 200, "Down": 50, "IgnoreTop": 25}},
                  "Detection": {"Backend": 0, "Threshold": 60}, "Line": {"Backend": 0, "Threshold": 50}
                }}}]
              }
            }
            """);
        try
        {
            store.Write(path, old.RootElement);
            var clipped = new WindowRegion(0, 324, 550, 1);
            var general = new WindowRegion(0, 324, 1920, 756);
            var templateRegion = new WindowRegion(700, 400, 500, 350);
            using (var session = new WorkingSession(store))
            {
                var options = session.FishingOptions;
                Check(options.Find.Region(true) == clipped && options.Find.Region(false) == general,
                    "C# migration preserves both runtime branches and clips empty legacy edges");
                Check(options.StaminaVision.Region == new WindowRegion(100, 200, 40, 30) &&
                    options.ReelVision.BiteRegion == new WindowRegion(20, 30, 100, 200) &&
                    options.ReelVision.TensionRegion == new WindowRegion(400, 300, 1131, 350) &&
                    session.Region == new WindowRegion(10, 20, 30, 40), "all old crops keep the same pixels");
                Check(session.ReadFishingTemplate("自定义")?.Options.Find.PatrolRegion == templateRegion &&
                    session.FishingTemplates.SequenceEqual(["自定义", "仅识别拉线（后台）"]),
                    "upgrade adds the new built-in without restoring deleted templates from the previous version");
                var saved = store.Read<JsonElement>(path);
                var find = saved.GetProperty("Fishing").GetProperty("Find");
                var template = saved.GetProperty("Templates").GetProperty("templates")[0].GetProperty("params");
                Check(find.GetProperty("PatrolRegion").GetProperty("Width").GetInt32() == 550 &&
                    !find.TryGetProperty("Left", out _) && template.GetProperty("custom_legacy_key").GetInt32() == 42 &&
                    !template.GetProperty("csharpPreset").GetProperty("Options").GetProperty("Find").TryGetProperty("IgnoreTop", out _),
                    "upgrade persists the new rectangles and preserves unrelated template metadata");
                session.SetFishingOptions(options with { WhiteLine = options.WhiteLine with { FeetX = 1200, FeetY = 500 } });
                Check(session.FishingOptions.Find.Region(true) == clipped && session.FishingOptions.Find.Region(false) == general,
                    "changing feet no longer moves either fish region");
            }
            using var reopened = new WorkingSession(store);
            Check(reopened.FishingOptions.Find.PatrolRegion == clipped, "reloading the new format does not reapply the old offsets");
            reopened.ApplyFishingTemplate("自定义");
            Check(reopened.FishingOptions.Find.PatrolRegion == templateRegion, "applying migrated template restores its rectangle");
            Check(new WindowRegion(2000, 1079, 0, 100).Normalize() == new WindowRegion(1919, 1079, 1, 1) &&
                clipped.Contains(549, 324) && !clipped.Contains(550, 324) && !clipped.Contains(549, 325),
                "coordinate validation keeps nonempty regions and excludes their right and bottom edges");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
        Console.WriteLine("PASS window region migration, template round-trip and bounds");
    }

    private static void TestRegionPreview()
    {
        var frame = new CapturedFrame(1, 640, 360, new byte[640 * 360 * 4]);
        var options = new FishingOptions();
        var canvas = new PreviewCanvas();
        canvas.UpdateFrame(frame, null, options, new(115, 606, 114, 36),
            new WindowRegion(200, 100, 1200, 300), PreviewMarker.FindRegion);
        canvas.Measure(new Size(960, 600));
        canvas.Arrange(new Rect(0, 0, 960, 600));
        var bitmap = new RenderTargetBitmap(960, 600, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(canvas);
        var pixels = new byte[4];
        bitmap.CopyPixels(new Int32Rect(320, 80, 1, 1), pixels, 4, 0);
        Check(pixels[1] > 90, "preview draws supplied range inside the scaled image, below the top gap");
        bitmap.CopyPixels(new Int32Rect(320, 136, 1, 1), pixels, 4, 0);
        Check(pixels[1] == 0, "preview does not draw its configured patrol rectangle over the supplied range");

        canvas.UpdateFrame(frame, null, options, new(400, 200, 300, 200), null, 0);
        canvas.SetRegionEditing(new(600, 400, 300, 100));
        Check(canvas.BeginDrag(new Point(400, 300)), "start a draft before switching frozen markers");
        canvas.EndDrag(new Point(500, 400));
        var draft = canvas.SelectedRegion;
        var labelArea = new Int32Rect(200, 110, 36, 18);
        Check(!HasMarkerText(labelArea), "the frozen canvas starts without marker labels");
        canvas.SetMarkers(PreviewMarker.OcrRegion);
        Check(HasMarkerText(labelArea), "the OCR label renders outside the upper-left corner of its box");
        canvas.SetMarkers(0);
        Check(!HasMarkerText(labelArea) && ReferenceEquals(canvas.DisplayedFrame, frame) &&
            draft is not null && canvas.SelectedRegion == draft,
            "temporary marker changes preserve the frame and the draft");

        canvas.SetRegionEditing(null);
        canvas.UpdateFrame(frame, null, options, new(0, 0, 300, 40), null, PreviewMarker.OcrRegion);
        canvas.Measure(new Size(960, 540));
        canvas.Arrange(new Rect(0, 0, 960, 540));
        Check(HasMarkerText(new Int32Rect(0, 23, 36, 18)),
            "an OCR label at the viewport top shifts below the box");

        var tallFrame = new CapturedFrame(2, 360, 480, new byte[360 * 480 * 4]);
        canvas.UpdateFrame(tallFrame, null, options, new(115, 606, 114, 36), null, 0);
        foreach (var size in new[] { new Size(600, 360), new Size(420, 540) })
        {
            canvas.Measure(size);
            canvas.Arrange(new Rect(new Point(), size));
            var bounds = PreviewCanvas.GetImageBounds(size, tallFrame.Width, tallFrame.Height);
            canvas.SetRegionEditing(WindowRegion.Full);
            Check(!canvas.BeginDrag(new Point(0, 0)), "picker rejects starting in preview margins");
            var start = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
            Check(canvas.BeginDrag(start), "picker starts inside visible pixels");
            canvas.EndDrag(start);
            Check(canvas.SelectedRegion is null, "picker rejects zero-area drags");
            Check(canvas.BeginDrag(start), "picker can redraw after a zero-area drag");
            canvas.EndDrag(new Point(bounds.Left - 3, bounds.Top - 3));
            Check(canvas.SelectedRegion == new WindowRegion(0, 0, 960, 540),
                "reverse drag clamps to the image and stays stable on resize");
        }
        Console.WriteLine("PASS scaled preview drawing and region selection geometry");

        bool HasMarkerText(Int32Rect area)
        {
            canvas.UpdateLayout();
            var rendered = new RenderTargetBitmap((int)canvas.ActualWidth, (int)canvas.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            rendered.Render(canvas);
            var samples = new byte[area.Width * area.Height * 4];
            rendered.CopyPixels(area, samples, area.Width * 4, 0);
            for (var i = 0; i < samples.Length; i += 4)
                if (samples[i] > 100 && samples[i + 1] > 100 && samples[i + 2] < 100)
                    return true;
            return false;
        }
    }

    private static void TestPreviewOverlay()
    {
        var app = new App();
        app.InitializeComponent();
        var preferences = new PreviewPreferences(Markers: PreviewMarker.OcrRegion, PanelOpen: true, Topmost: false);
        var session = new PreviewSession();
        session.SavePreviewPreferences(preferences);
        var preview = new PreviewWindow(session) { Width = 700, Height = 450 };
        app.MainWindow = preview;
        preview.Show();
        try
        {
            preview.UpdateLayout();
            var caption = (FrameworkElement)preview.Template.FindName("Caption", preview);
            var maximize = (Button)preview.Template.FindName("MaximizeButton", preview);
            var title = FindVisual<TextBlock>(preview, item => item.Text == "实时检测预览");
            var captionGrid = (Grid)VisualTreeHelper.GetParent(caption);
            var captionRow = captionGrid.RowDefinitions[Grid.GetRow(caption)];
            Check(Math.Abs(preview.CaptionHeight - 42) <= 1,
                $"preview requests the compact caption height (configured={preview.CaptionHeight})");
            Check(Math.Abs(captionRow.ActualHeight - 42) <= 1,
                $"preview caption row uses the compact height (row={captionRow.ActualHeight}, definition={captionRow.Height}, index={Grid.GetRow(caption)}, element={caption.ActualHeight}, window={preview.ActualWidth}x{preview.ActualHeight})");
            Check(title is { FontSize: 16 },
                $"preview title uses the smaller font (actual={title?.FontSize.ToString() ?? "not found"})");
            Check(maximize.Visibility == Visibility.Hidden && maximize.ActualWidth > 0,
                $"preview hides the maximize button while preserving its slot (visibility={maximize.Visibility}, width={maximize.ActualWidth})");
            var canvas = (PreviewCanvas)preview.FindName("Canvas");
            var surface = (Grid)preview.FindName("PreviewSurface");
            var panel = (Border)preview.FindName("RegionPanel");
            var grip = (Thumb)preview.FindName("RegionPanelGrip");
            var mode = (ToggleButton)preview.FindName("RegionMode");
            var markerToggle = (ToggleButton)preview.FindName("Markers");
            var markerPanel = (Border)preview.FindName("MarkerPanel");
            preview.UpdateLayout();
            var ocr = FindVisual<CheckBox>(markerPanel, item => Equals(item.Content, "OCR 识别范围"))!;
            var pitBoxes = FindVisual<CheckBox>(markerPanel, item => Equals(item.Content, "土坑框"))!;
            var pitLine = FindVisual<CheckBox>(markerPanel, item => Equals(item.Content, "砍树校准线"))!;
            var pitRegion = FindVisual<CheckBox>(markerPanel, item => Equals(item.Content, "土坑中间区域"))!;
            Check(FindVisual<CheckBox>(markerPanel, item => Equals(item.Content, "人物基准点")) is not null,
                "the marker panel names the feet marker as the character reference point");
            Check(pitBoxes.IsChecked == true && pitLine.IsChecked == true && pitRegion.IsChecked == true &&
                FindVisual<Button>(markerPanel, item => Equals(item.Content, "砍树 3/3")) is not null,
                "the independent preview exposes enabled wood overlay switches");
            Toggle(pitRegion);
            Check(pitRegion.IsChecked == false &&
                FindVisual<Button>(markerPanel, item => Equals(item.Content, "砍树 2/3")) is not null &&
                session.PreviewPreferences.PitMiddleRegion == false,
                "the middle pit region marker can be hidden and persisted");
            Toggle(pitRegion);
            Check(pitRegion.IsChecked == true && session.PreviewPreferences.PitMiddleRegion,
                "the middle pit region marker can be shown again");
            preferences = session.PreviewPreferences;
            var group = FindVisual<Button>(markerPanel, item =>
                item.Content is string text && text.StartsWith("基准 ", StringComparison.Ordinal))!;
            var groupTotal = group?.Content?.ToString()?.Split('/').LastOrDefault() ?? "0";
            var box = (Border)ocr.Template.FindName("Box", ocr);
            var label = FindVisual<ContentPresenter>(ocr)!;
            if (group is null || box is null || label is null)
                throw new InvalidOperationException(
                    $"preview marker visual tree resolved (group={group is not null}, box={box is not null}, label={label is not null})");
            var gap = label.TranslatePoint(new Point(), ocr).X - box.TranslatePoint(new Point(box.ActualWidth, 0), ocr).X;
            Check(ocr.ActualHeight < 32 && group.ActualHeight < 32 && Math.Abs(gap - 4) < 1,
                $"preview marker rows and checkbox labels use compact spacing (gap={gap})");
            var normalSize = canvas.RenderSize;

            Toggle(mode);
            preview.UpdateLayout();
            Check(panel.IsVisible && canvas.RenderSize == normalSize && !markerPanel.IsVisible && ocr.IsChecked == false,
                "the picker floats above an unchanged canvas and starts with markers hidden");
            var position = panel.TranslatePoint(new Point(), surface);
            grip.RaiseEvent(new DragDeltaEventArgs(90, -60) { RoutedEvent = Thumb.DragDeltaEvent });
            var moved = panel.TranslatePoint(new Point(), surface);
            var delta = moved - position;
            Check(Math.Abs(delta.X - 90) < 0.5 && Math.Abs(delta.Y + 60) < 0.5 && canvas.SelectedRegion is null,
                $"dragging the overlay moves its controls without drawing a region (delta={delta}, surface={surface.RenderSize})");

            Toggle(markerToggle);
            Check(markerPanel.IsVisible, "the marker menu opens during region selection");
            Toggle(ocr);
            Check(ocr.IsChecked == true && Equals(group.Content, $"基准 1/{groupTotal}"), "a single marker can be shown temporarily");
            group.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(Equals(group.Content, $"基准 {groupTotal}/{groupTotal}") && session.PreviewPreferences == preferences,
                "selecting a group during region selection does not persist its markers");
            Toggle(markerToggle);
            Toggle(mode);
            Check(!panel.IsVisible && markerPanel.IsVisible && Equals(group.Content, $"基准 1/{groupTotal}"),
                "leaving the picker restores normal markers and the menu preference");

            preview.Width = preview.MinWidth;
            preview.Height = preview.MinHeight;
            preview.UpdateLayout();
            Toggle(mode);
            preview.UpdateLayout();
            CheckPanelInBounds();
            grip.RaiseEvent(new DragDeltaEventArgs(1000, -1000) { RoutedEvent = Thumb.DragDeltaEvent });
            CheckPanelInBounds();
            Check(ocr.IsChecked == false && Equals(group.Content, $"基准 0/{groupTotal}"),
                "each entry starts with no other markers");

            void CheckPanelInBounds()
            {
                var bounds = new Rect(panel.TranslatePoint(new Point(), surface), panel.RenderSize);
                Check(new Rect(new Point(), surface.RenderSize).Contains(bounds),
                    $"the overlay remains within the minimum-size preview (panel={bounds}, surface={surface.RenderSize})");
            }
        }
        finally
        {
            preview.Close();
        }
        Console.WriteLine("PASS draggable preview overlay and temporary marker controls");
    }

    private static bool ContainsBluePixel(CapturedFrame frame)
    {
        var index = (frame.Width * (frame.Height / 2) + frame.Width / 2) * 4;
        var pixels = frame.Bgra.Span;
        return pixels[index] > 200 && pixels[index + 1] > 130 && pixels[index + 2] < 25;
    }

    private static void TestModels(string assets, bool useDirectMl)
    {
        var catalog = CreatureCatalog.ReadWorkbook(Path.Combine(assets, "creature_catalog.xlsx"));
        Check(catalog.Count > 50 && catalog.ContainsKey("鲑鱼"), "legacy xlsx catalog");
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
        {
            context.DrawRectangle(Brushes.White, null, new Rect(0, 0, 1920, 1080));
            context.DrawText(new FormattedText("鲑鱼", CultureInfo.GetCultureInfo("zh-CN"), FlowDirection.LeftToRight,
                new Typeface("Microsoft YaHei UI"), 22, Brushes.Black, 1), new Point(125, 611));
        }
        var bitmap = new RenderTargetBitmap(1920, 1080, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(drawing);
        var pixels = new byte[1920 * 1080 * 4];
        bitmap.CopyPixels(pixels, 1920 * 4, 0);
        var frame = new CapturedFrame(1, 1920, 1080, pixels);
        using var recognizer = new PaddleTextRecognizer(Path.Combine(assets, "ocr"));
        var text = recognizer.Recognize(frame, new(115, 606, 114, 36));
        Check(text.Replace(" ", "") == "鲑鱼", $"OCR recognizes rendered label, received '{text}'");
        Console.WriteLine("PASS native Paddle OCR and catalog");

        var models = new YoloModelCatalog(assets);
        using var fish = new YoloModel(models.RequirePath(YoloModelKind.Fish, "fish-cpu.onnx"), useDirectMl);
        using var line = new YoloModel(models.RequirePath(YoloModelKind.WhiteLine, null), false);
        var options = new WhiteLineOptions();
        Parallel.Invoke(() => fish.Detect(frame, 0.5f), () => line.FindWhiteLine(frame, 0.5f, options, options.OuterRadius));
        using var replacement = new YoloModel(models.RequirePath(YoloModelKind.Fish, "fish-cpu.onnx"), false);
        Parallel.Invoke(() => replacement.Detect(frame, 0.5f), () => line.FindWhiteLine(frame, 0.5f, options, options.OuterRadius));
        Console.WriteLine($"PASS simultaneous {(useDirectMl ? "DirectML" : "CPU")}/CPU inference and independent CPU replacement");
        var coastOptions = new CoastlineOptions();
        using var coast = new YoloModel(models.RequirePath(YoloModelKind.Coastline, null), false);
        _ = coast.ObserveCoastline(frame, options, coastOptions);
        Console.WriteLine("PASS native coastline model");
    }

    private static void TestCoastlineSemModel(OnnxBackend backend)
    {
        var assets = Path.Combine(AppContext.BaseDirectory, "assets");
        var catalog = new YoloModelCatalog(assets);
        using var model = new YoloModel(catalog.RequirePath(YoloModelKind.Coastline, null), backend);
        var frame = new CapturedFrame(1, 1920, 1080, new byte[1920 * 1080 * 4]);
        _ = model.ObserveCoastline(frame, new WhiteLineOptions(), new CoastlineOptions());
        Console.WriteLine($"PASS semantic coastline class-index output decoding ({backend})");
    }

    private static void TestWorkbench(bool useDirectMl)
    {
        var title = $"XXB workbench check {Guid.NewGuid():N}";
        var root = Path.Combine(AppContext.BaseDirectory, $"workbench-test-{Guid.NewGuid():N}");
        using var target = StartWindowTarget(title, showRecognitionLabel: true);
        var app = new App();
        app.InitializeComponent();
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
        var bindings = new StringWriter();
        using var listener = new TextWriterTraceListener(bindings);
        PresentationTraceSources.DataBindingSource.Listeners.Add(listener);
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
        try
        {
            WaitForTarget(new PrintWindowCapture(), target, title);
            var store = new PortableStore(root);
            store.Write("stats/creatures.json", new Dictionary<string, int> { ["鲑鱼"] = 9 });
            using var session = new WorkingSession(store);
            var viewModel = new WorkbenchViewModel(session);
            var window = new MainWindow { DataContext = viewModel };
            app.MainWindow = window;
            window.Show();
            window.UpdateLayout();
            Check(FindVisual<Button>(window, button =>
                    AutomationProperties.GetAutomationId(button) == "StopAll") is null,
                "main window title bar omits the stop-all action");
            TestSharedControls(window, viewModel);
            var caption = (FrameworkElement)window.Template.FindName("Caption", window);
            var pageScroll = (ScrollViewer)window.FindName("PageScroll");
            var initialPageWidth = pageScroll.ViewportWidth;
            var initialWindowWidth = window.Width;
            Check(window.Template.FindName("Surface", window) is Border, "main window uses shared frame");
            Check(viewModel.Recognition.Name == "获取统计", "recognition module uses the Get Statistics label");
            var detailPane = FindVisual<Border>(window, border =>
                AutomationProperties.GetAutomationId(border) == "ModuleDetailPane")
                ?? throw new Exception("Module detail pane missing.");
            Check(FindVisual<ComboBox>(detailPane, item => AutomationProperties.GetName(item) == "钓鱼模板") is { SelectedItem: "仅识别拉线（后台）" } &&
                FindVisual<TextBlock>(detailPane, item => item.Text == "运行模块") is null &&
                FindVisual<CheckBox>(detailPane, item =>
                    AutomationProperties.GetAutomationId(item) is { } id && id.StartsWith("RunFishing", StringComparison.Ordinal)) is null &&
                FindVisual<TextBlock>(detailPane, item =>
                    item.Text is "找鱼推理设备和模型" or "寻路推理设备和模型") is null,
                "fishing detail keeps its template without inference summaries or step switches");
            Check(!session.FishingOptions.AutoPatrol && !session.FishingOptions.AutoFind &&
                !session.FishingOptions.Cast && session.FishingOptions.Reel && session.FishingOptions.Stamina,
                "hiding fishing detail switches preserves the only-reel default steps");
            viewModel.SelectedModule = viewModel.Recognition;
            window.UpdateLayout();
            viewModel.Navigate.Execute("Recognition");
            window.UpdateLayout();
            Check(FindVisual<Button>(window, button =>
                    AutomationProperties.GetName(button) is "启动获取统计" or "停止获取统计") is null,
                "Get Statistics page does not expose a start or stop control");
            Check(viewModel.RecognitionRuntime == "尚未运行" &&
                viewModel.RecognitionTotalCount == 0 &&
                FindVisual<TextBlock>(window, text => text.Text == "运行时间") is not null &&
                FindVisual<TextBlock>(window, text => text.Text == "统计总数") is not null,
                "Get Statistics detail starts at zero despite saved history");
            Check(viewModel.RunningCount == 0, "selecting a module does not start it");
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            window.UpdateLayout();
            Check(Math.Abs(caption.ActualHeight - 50) <= 1, "caption keeps a fixed height while resizing");
            Check(pageScroll.ViewportWidth < initialPageWidth, "page viewport follows resize");
            viewModel.Navigate.Execute("Settings");
            window.UpdateLayout();
            Check(FindVisual<CheckBox>(window, item => Equals(item.Content, "后台收线左键")) is null &&
                FindVisual<Button>(window, item => Equals(item.Content, "导入旧版数据")) is null &&
                FindVisual<Button>(window, item => Equals(item.CommandParameter, "Controls")) is null &&
                FindVisual<TextBlock>(window, item => item.Text == "控件展示") is null,
                "settings removes legacy import without the controls showcase or duplicate reel input switch");
            var settingsContent = FindVisual<Grid>(window,
                grid => AutomationProperties.GetAutomationId(grid) == "SettingsContent")
                ?? throw new Exception("Settings content missing.");
            Check(settingsContent.MaxWidth == 760 && settingsContent.ActualWidth > 0 &&
                settingsContent.ActualWidth <= settingsContent.MaxWidth,
                "settings content stays within its 760px reading width");
            var settingsData = FindVisual<Grid>(window,
                grid => AutomationProperties.GetAutomationId(grid) == "SettingsData")
                ?? throw new Exception("Settings data section missing.");
            var importButton = FindVisual<Button>(settingsData, item => Equals(item.Content, "导入旧版数据"));
            Check(FindVisual<TextBlock>(settingsData, item => item.Text == viewModel.DataDirectory) is not null &&
                importButton is null && settingsData.ColumnDefinitions.Count == 2 &&
                settingsData.ColumnDefinitions[0].Width.Value == 100,
                "settings keeps the data path in the aligned 100px label layout without import");
            viewModel.Navigate.Execute("Fishing");
            viewModel.FishingTab = 0;
            window.UpdateLayout();
            Check(FindVisual<Button>(window, button =>
                    AutomationProperties.GetName(button) is "启动钓鱼" or "停止钓鱼") is null &&
                FindVisual<TextBlock>(window, text => text.Text is "待启动" or "运行中") is null,
                "fishing page header does not expose module controls or running status");
            var tabs = FindVisual<TabControl>(window) ?? throw new Exception("Fishing stage tabs were not rendered.");
            var compactPageWidth = pageScroll.ViewportWidth;
            ScrollViewer Pane(string suffix) =>
                FindVisual<ScrollViewer>(tabs, item => AutomationProperties.GetAutomationId(item) == $"Fishing{suffix}Pane")
                ?? throw new Exception($"Fishing {suffix} pane missing.");
            Check(tabs.Items.Count == 7, "fishing has seven stage tabs");
            Check(Equals(((TabItem)tabs.Items[5]).Header, "体力"), "stamina parameters have their own page");
            Check(Equals(((TabItem)tabs.Items[6]).Header, "足迹领取"), "footprint claim has its own page");
            Check(FindVisual<Button>(tabs, button => AutomationProperties.GetName(button) is "启动钓鱼" or "停止钓鱼") is null,
                "fishing parameters do not show a module start button");
            Check(FindVisual<ScrollViewer>(Pane("Combined"), item => AutomationProperties.GetAutomationId(item) == "FishingLeftPane") is null,
                "compact fishing uses a single scroll pane");
            var columns = FindVisual<FishingColumns>(tabs) ?? throw new Exception("Fishing columns missing.");
            Check(columns.Template.FindName("ColumnDivider", columns) is null, "compact fishing omits the vertical divider");
            window.Width = initialWindowWidth;
            window.UpdateLayout();
            Check(columns.Template.FindName("ColumnDivider", columns) is Border
                { IsVisible: true, BorderThickness.Left: 1, BorderBrush: not null, ActualHeight: > 0 } divider &&
                ReferenceEquals(divider.Child, Pane("Right")),
                "wide fishing draws a fixed vertical divider outside the right scroll pane");
            Check(FindVisual<StackPanel>(Pane("Right"), panel =>
                    AutomationProperties.GetAutomationId(panel) == "FishingTemplateSwitches") is not null,
                "fishing step switches occupy the template page right pane");
            Check(new[] { "另存为", "保存" }.All(label =>
                    FindVisual<Button>(tabs, button => Equals(button.Content, label)) is not null) &&
                FindVisual<Button>(tabs, button => Equals(button.Content, "重新应用")) is null,
                "template actions show save-as and save without reapply");
            var menu = FindVisual<MenuItem>(tabs, item => AutomationProperties.GetName(item) == "更多模板操作")
                ?? throw new Exception("Template actions menu missing.");
            var menuActions = menu.Items.Cast<MenuItem>().ToArray();
            Check(menuActions.Select(item => item.Header).SequenceEqual(new[] { "改名", "删除" }) &&
                ReferenceEquals(menuActions[0].Command, viewModel.RenameFishingTemplate) &&
                ReferenceEquals(menuActions[1].Command, viewModel.DeleteFishingTemplate),
                "template menu binds rename and delete");
            var nameDialog = new FishingTemplateNameDialog("重命名模板", "湖钓") { Owner = window };
            nameDialog.Show();
            nameDialog.UpdateLayout();
            Check(nameDialog.Template.FindName("Surface", nameDialog) is Border &&
                Equals(((TextBox)nameDialog.FindName("NameInput")).Text, "湖钓"),
                "template name dialog shares the window style and preloads the current name");
            nameDialog.Close();
            var templates = FindVisual<ComboBox>(tabs, box => AutomationProperties.GetName(box) == "钓鱼模板")
                ?? throw new Exception("Fishing template selector missing.");
            var saveAs = FindVisual<Button>(tabs, button => Equals(button.Content, "另存为"))!;
            Check(menu.ActualHeight == saveAs.ActualHeight && menu.ActualHeight == templates.ActualHeight,
                "template picker, standard button and overflow control share the gallery control height");
            var templatePopup = menu.Template.FindName("PART_Popup", menu) as Popup
                ?? throw new Exception("Template actions popup missing.");
            menu.SetCurrentValue(MenuItem.IsSubmenuOpenProperty, true);
            Check(PumpUntil(() => templatePopup is { IsOpen: true, Child: Border { IsVisible: true } }, 1000),
                "template overflow opens a styled WPF submenu");
            var menuSurface = menu.Template.FindName("Surface", menu) as Border
                ?? throw new Exception("Template actions button surface missing.");
            var popupSurface = templatePopup.Child as Border
                ?? throw new Exception("Template actions popup surface missing.");
            menuSurface.UpdateLayout();
            popupSurface.UpdateLayout();
            var menuRight = menuSurface.PointToScreen(new Point(menuSurface.ActualWidth, 0)).X;
            var popupRight = popupSurface.PointToScreen(new Point(popupSurface.ActualWidth, 0)).X;
            Check(Math.Abs(menuRight - popupRight) <= 1,
                "template overflow right-aligns the submenu with its button");
            menu.SetCurrentValue(MenuItem.IsSubmenuOpenProperty, false);
            Check(Equals(templates.SelectedItem, "仅识别拉线（后台）") && session.PatrolMethod == PatrolMethod.Coastline &&
                viewModel.TemplateDifferences.Count == 0 &&
                viewModel.TemplateComparisonTitle == "参数差异（与仅识别拉线（后台）模板对比）" &&
                FindVisual<TextBlock>(Pane("Left"), text => text.Text == "参数差异（与仅识别拉线（后台）模板对比）") is not null,
                "the fishing page shows the same applied default template and comparison heading");
            tabs.SetCurrentValue(Selector.SelectedIndexProperty, 1);
            window.UpdateLayout();
            var dock = FindVisual<ItemsControl>(Pane("Right"), list => AutomationProperties.GetAutomationId(list) == "FishingDockSequence")
                ?? throw new Exception("Dock actions missing.");
            Check(dock.Items.Cast<FishingField>().Select(field => field.AccessibleName).SequenceEqual(["S 后退", "A/D 侧移", "W 前进"]) &&
                FindVisual<IntegerBox>(Pane("Right"), item => AutomationProperties.GetName(item) == "动作结束后等待") is not null,
                "dock directions are presented in execution order with a separate final wait");
            tabs.SetCurrentValue(Selector.SelectedIndexProperty, 0);
            window.UpdateLayout();
            templates = FindVisual<ComboBox>(Pane("Left"), box => AutomationProperties.GetName(box) == "钓鱼模板")
                ?? throw new Exception("Fishing template selector missing after patrol.");
            templates.SetCurrentValue(Selector.SelectedItemProperty, "湖钓");
            Check(Equals(templates.SelectedItem, "湖钓") && session.PatrolMethod == PatrolMethod.WhiteLine &&
                viewModel.TemplateDifferences.Count == 0, "choosing lake in the workbench applies it immediately");
            using (File.Open(Path.Combine(session.DataDirectory, "config", "settings.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                templates.SetCurrentValue(Selector.SelectedItemProperty, "海钓");
                Check(Equals(templates.SelectedItem, "湖钓") && session.PatrolMethod == PatrolMethod.WhiteLine &&
                    viewModel.TemplateError is not null, "failed save restores the visible template selection");
            }
            window.Width = window.MinWidth;
            for (var index = 0; index < tabs.Items.Count; index++)
            {
                tabs.SetCurrentValue(Selector.SelectedIndexProperty, index);
                window.UpdateLayout();
                Check(pageScroll.ViewportWidth == compactPageWidth && Pane("Combined").ViewportHeight > 0,
                    "scroll slot remains fixed across compact tabs with different heights");
            }
            tabs.SetCurrentValue(Selector.SelectedIndexProperty, 2);
            window.Width = initialWindowWidth;
            window.UpdateLayout();
            var left = Pane("Left");
            var right = Pane("Right");
            Check(left.ScrollableHeight > 0 && right.ScrollableHeight > 0, "both fishing columns can overflow independently");
            left.ScrollToVerticalOffset(32);
            window.UpdateLayout();
            Check(left.VerticalOffset > 0 && right.VerticalOffset == 0, "scrolling the left pane does not move the right pane");
            right.ScrollToVerticalOffset(24);
            window.UpdateLayout();
            Check(left.VerticalOffset == 32 && right.VerticalOffset > 0, "scrolling the right pane does not move the left pane");
            left.ScrollToTop();
            right.ScrollToTop();
            window.UpdateLayout();
            var number = FindVisual<IntegerBox>(left, item => AutomationProperties.GetAutomationId(item) == "DetectionValue")
                ?? throw new Exception("Detection confidence input missing.");
            var floatNumber = FindVisual<IntegerBox>(left, item => AutomationProperties.GetName(item) == "正常鱼漂（id1）")
                ?? throw new Exception("Normal float confidence input missing.");
            FishingSliderPopup PopupFor(IntegerBox input) =>
                FindVisual<FishingSliderPopup>(tabs, popup => ReferenceEquals(popup.PlacementTarget, input))
                ?? throw new Exception("Fishing slider popup missing.");
            void CheckSliderFrame(IntegerBox input, FishingSliderPopup popup)
            {
                var frame = FindVisual<Border>(popup.Child, border => border.Name == "SliderFrame")
                    ?? throw new Exception("Slider frame missing.");
                var anchorBottom = input.PointToScreen(new Point(0, input.ActualHeight));
                var frameTop = frame.PointToScreen(new Point());
                var gap = (frameTop.Y - anchorBottom.Y) / VisualTreeHelper.GetDpi(input).DpiScaleY;
                Check(Math.Abs(frame.ActualHeight - 24) <= 1 && gap >= 0 && gap <= 4 &&
                    PresentationSource.FromVisual(frame) != PresentationSource.FromVisual(input),
                    $"slider frame is compact and directly below the input (height {frame.ActualHeight}, gap {gap})");
            }
            var confidencePopup = PopupFor(number);
            Check(AutomationProperties.GetName(number) == "鱼（id0）" &&
                FindVisual<IntegerBox>(left, item => AutomationProperties.GetName(item) == "失败鱼漂（id2）") is not null &&
                FindVisual<Label>(left, label => Equals(label.Content, "YOLO 模型")) is not null,
                "find tab shows the YOLO model and three specific class labels");
            Check(!confidencePopup.IsOpen, "a percentage slider stays hidden until focus");
            var inputPosition = number.TranslatePoint(new Point(), left);
            window.Activate();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var focused = number.Focus();
            Check(focused && PumpUntil(() => confidencePopup.IsOpen && confidencePopup.Child.IsVisible, 1000),
                $"focusing a number reveals its slider (focused {focused}, open {confidencePopup.IsOpen}, child visible {confidencePopup.Child.IsVisible})");
            window.UpdateLayout();
            var confidence = FindVisual<CommitSlider>(confidencePopup.Child, slider => AutomationProperties.GetAutomationId(slider) == "DetectionThreshold")
                ?? throw new Exception("Detection confidence slider missing.");
            Check(inputPosition == number.TranslatePoint(new Point(), left), "showing a slider keeps the input in place");
            CheckSliderFrame(number, confidencePopup);
            var thumb = FindVisual<Thumb>(confidence) ?? throw new Exception("Detection confidence thumb missing.");
            Check(confidence.IsMoveToPointEnabled && confidence.IsVisible, "detection confidence supports track clicks");
            thumb.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
            confidence.SetCurrentValue(RangeBase.ValueProperty, 80d);
            Check(number.Text == "80" && number.Value == 50 && session.GetInference(InferenceTask.Detection).Threshold == 50,
                "drag updates the visible number without saving intermediate settings");
            thumb.RaiseEvent(new DragCompletedEventArgs(0, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
            Check(session.GetInference(InferenceTask.Detection).Threshold == 80, "drag release commits confidence");
            confidence.SetCurrentValue(RangeBase.ValueProperty, 72d);
            Check(PumpUntil(() => session.GetInference(InferenceTask.Detection).Threshold == 72, 1000),
                "non-drag slider changes commit confidence");
            var floatPopup = PopupFor(floatNumber);
            Check(floatNumber.Focus() && PumpUntil(() => !confidencePopup.IsOpen && floatPopup.IsOpen, 1000) &&
                FindVisual<CommitSlider>(floatPopup.Child, slider => ReferenceEquals(slider.PreviewBox, floatNumber)) is not null,
                "moving focus hides the old slider and reveals only the new slider");
            floatNumber.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(floatNumber), 0, Key.Escape)
            {
                RoutedEvent = UIElement.PreviewKeyDownEvent
            });
            Check(!floatPopup.IsOpen && floatNumber.IsKeyboardFocused, "escape closes the slider and leaves focus on the input");
            floatNumber.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent
            });
            Check(PumpUntil(() => floatPopup.IsOpen, 1000), "clicking the focused input reopens its slider");
            left.ScrollToVerticalOffset(32);
            window.UpdateLayout();
            Check(PumpUntil(() => !floatPopup.IsOpen, 1000), "scrolling the anchor pane closes a stale popup");
            left.ScrollToTop();
            window.UpdateLayout();
            Check(number.Focus() && PumpUntil(() => confidencePopup.IsOpen, 1000),
                "focus reopens the confidence slider before clicking outside");
            var section = FindVisual<TextBlock>(left, item => item.Text == "识别置信度")
                ?? throw new Exception("Confidence heading missing.");
            section.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.PreviewMouseDownEvent
            });
            Check(!confidencePopup.IsOpen && number.IsKeyboardFocused,
                "clicking outside closes the slider without requiring a change of focus");
            var timing = FindVisual<IntegerBox>(right, item => AutomationProperties.GetName(item) == "无鱼等待")
                ?? throw new Exception("Wait input missing.");
            Check(timing.Focus() && !PopupFor(timing).IsOpen,
                "a timing field does not gain a slider");
            var scale = FindVisual<Viewbox>(right, item => AutomationProperties.GetAutomationId(item) == "FishingAlignmentScale")
                ?? throw new Exception("Alignment scale missing.");
            var leftBand = ((Canvas)scale.Child).Children[0] as Border ?? throw new Exception("Left alignment band missing.");
            Check(((Canvas)scale.Child).Children[1] is Border rightBand && Equals(leftBand.Background, rightBand.Background),
                "both alignment bands use the same accent color");
            var endpoint = FindVisual<IntegerBox>(right, item => AutomationProperties.GetName(item) == "左侧到位区起点")
                ?? throw new Exception("Left alignment start missing.");
            var formerStart = session.FishingOptions.LeftStart;
            endpoint.SetCurrentValue(TextBox.TextProperty, "30");
            Check(PumpUntil(() => Canvas.GetLeft(leftBand) == 30 && leftBand.Width == session.FishingOptions.LeftEnd - 30, 1000),
                "changing an alignment endpoint updates the scale");
            endpoint.SetCurrentValue(TextBox.TextProperty, formerStart.ToString(CultureInfo.CurrentCulture));
            Check(number.Focus() && PumpUntil(() => confidencePopup.IsOpen, 1000),
                "focus reopens the confidence slider before switching tabs");
            tabs.SetCurrentValue(Selector.SelectedIndexProperty, 3);
            window.UpdateLayout();
            Check(!confidencePopup.IsOpen, "switching tabs closes the slider");
            var castPane = Pane("Right");
            var dragX = FindVisual<IntegerBox>(castPane, item => AutomationProperties.GetName(item) == "拖动修正系数 X")
                ?? throw new Exception("Horizontal drag correction missing.");
            var dragY = FindVisual<IntegerBox>(castPane, item => AutomationProperties.GetName(item) == "拖动修正系数 Y")
                ?? throw new Exception("Vertical drag correction missing.");
            var dragCorrection = FindVisual<Button>(castPane,
                item => AutomationProperties.GetAutomationId(item) == "DragCorrectionAction");
            Check(dragCorrection is not null && Equals(dragCorrection.Content, "拖动修正") &&
                ReferenceEquals(dragCorrection.Command, viewModel.ToggleCalibration) &&
                FindVisual<Button>(castPane, item => AutomationProperties.GetAutomationId(item) == "ApplyDragCorrection") is not null,
                "drag correction and apply controls are in the Cast page");
            var oldDragX = dragX.Text;
            var oldDragY = session.FishingOptions.MouseScaleY;
            dragX.SetCurrentValue(TextBox.TextProperty, "350");
            Check(dragX.TranslatePoint(new Point(), castPane).Y < dragY.TranslatePoint(new Point(), castPane).Y &&
                session.FishingOptions.MouseScaleX == 3.5 && session.FishingOptions.MouseScaleY == oldDragY &&
                FindVisual<IntegerBox>(castPane, item => AutomationProperties.GetName(item).Contains("宽限")) is null,
                "drag correction is shown on two independent rows and fixed settings are hidden");
            dragX.SetCurrentValue(TextBox.TextProperty, oldDragX);
            var tabsPeer = new TabControlAutomationPeer(tabs);
            foreach (var (index, label, set) in new (int, string, Action<bool>)[]
            {
                (1, "寻路", x => viewModel.AutoPatrol = x),
                (2, "找鱼", x => viewModel.AutoFind = x),
                (3, "抛竿", x => viewModel.AutoCast = x),
                (4, "拉线", x => viewModel.AutoReel = x),
                (5, "体力", x => viewModel.RefillStamina = x)
            })
            {
                tabs.SetCurrentValue(Selector.SelectedIndexProperty, 0);
                window.UpdateLayout();
                var toggle = FindVisual<CheckBox>(tabs, item => Equals(item.Content, label))
                    ?? throw new Exception($"{label} missing from the template tab.");
                var stage = (TabItem)tabs.Items[index];
                Check(toggle.IsChecked == true && stage.IsEnabled, $"{label} defaults on");
                Toggle(toggle);
                Check(toggle.IsChecked == false && !stage.IsEnabled && !stage.Focus(),
                    $"{label} disables its tab and removes it from keyboard focus");
                ISelectionItemProvider selection = new TabItemAutomationPeer(stage, tabsPeer);
                try
                {
                    selection.Select();
                    throw new Exception($"{label} tab accepted selection while disabled.");
                }
                catch (ElementNotEnabledException) { }
                Check(tabs.SelectedIndex == 0, $"{label} leaves the template tab selected");
                Toggle(toggle);
                Check(toggle.IsChecked == true && stage.IsEnabled, $"{label} re-enables its tab");
                selection.Select();
                window.UpdateLayout();
                Check(tabs.SelectedIndex == index && FindVisual<CheckBox>(tabs, item => Equals(item.Content, label)) is null,
                    $"{label} only appears on the template tab");
                set(false);
                Check(tabs.SelectedIndex == 0, $"{label} returns to the template when the current tab is disabled");
                set(true);
            }
            window.UpdateLayout();
            var staminaToggle = FindVisual<CheckBox>(tabs, item => Equals(item.Content, "体力"))
                ?? throw new Exception("Stamina switch missing from the template tab.");
            Check(staminaToggle.IsChecked == true, "stamina defaults on");
            Toggle(staminaToggle);
            window.UpdateLayout();
            var staminaPage = (TabItem)tabs.Items[5];
            ISelectionItemProvider staminaSelection = new TabItemAutomationPeer(staminaPage, tabsPeer);
            try
            {
                staminaSelection.Select();
                throw new Exception("Stamina tab accepted selection while disabled.");
            }
            catch (ElementNotEnabledException) { }
            Check(tabs.SelectedIndex == 0 && !staminaPage.IsEnabled,
                "stamina off disables its page and returns to the template");
            viewModel.RefillStamina = true;
            tabs.SetCurrentValue(Selector.SelectedIndexProperty, 5);
            window.UpdateLayout();
            Check(FindVisual<IntegerBox>(Pane("Left")) is null &&
                FindVisual<TextBlock>(Pane("Left"), item => AutomationProperties.GetAutomationId(item) == "FishingRegionSummary")
                    is { IsVisible: true } &&
                FindVisual<TextBlock>(Pane("Right"), item => AutomationProperties.GetAutomationId(item) == "FishingRegionSummary") is null,
                "stamina shows only the editable detection region on the left");
            tabs.SetCurrentValue(Selector.SelectedIndexProperty, 1);
            window.UpdateLayout();
            Check(FindVisual<TextBlock>(Pane("Left"), text => text.Text == "人物基准点") is { IsVisible: true } &&
                FindVisual<IntegerBox>(Pane("Right"), item => AutomationProperties.GetName(item) == "最小径向跨度") is { IsVisible: true },
                "patrol shows the character reference point and the white-line filters");
            var anchorRow = FindVisual<UniformGrid>(Pane("Left"),
                grid => AutomationProperties.GetAutomationId(grid) == "FishingCharacterAnchorRow")
                ?? throw new Exception("Character coordinate row missing.");
            var xField = anchorRow.Children.OfType<ContentControl>()
                .First(control => control.Content is FishingField field && field.Name == "X");
            var yField = anchorRow.Children.OfType<ContentControl>()
                .First(control => control.Content is FishingField field && field.Name == "Y");
            var xLabel = FindVisual<TextBlock>(xField, text => text.Text == "X")!;
            var yLabel = FindVisual<TextBlock>(yField, text => text.Text == "Y")!;
            var xColon = FindVisual<TextBlock>(xField, text => text.Text == "：")!;
            var yColon = FindVisual<TextBlock>(yField, text => text.Text == "：")!;
            var xInput = FindVisual<IntegerBox>(xField, box => AutomationProperties.GetName(box) == "X")!;
            var yInput = FindVisual<IntegerBox>(yField, box => AutomationProperties.GetName(box) == "Y")!;
            Rect AnchorBounds(FrameworkElement element) =>
                new(element.TranslatePoint(new Point(), anchorRow), element.RenderSize);
            var xLabelBounds = AnchorBounds(xLabel);
            var yLabelBounds = AnchorBounds(yLabel);
            var xColonBounds = AnchorBounds(xColon);
            var yColonBounds = AnchorBounds(yColon);
            var xInputBounds = AnchorBounds(xInput);
            var yInputBounds = AnchorBounds(yInput);
            double AnchorCenterY(Rect bounds) => bounds.Top + bounds.Height / 2;
            Check(Math.Abs(AnchorCenterY(xLabelBounds) - AnchorCenterY(xInputBounds)) <= 1 &&
                Math.Abs(AnchorCenterY(yLabelBounds) - AnchorCenterY(yInputBounds)) <= 1 &&
                Math.Abs(AnchorCenterY(xInputBounds) - AnchorCenterY(yInputBounds)) <= 1 &&
                xLabelBounds.Right <= xColonBounds.Left + 1 && xColonBounds.Right <= xInputBounds.Left + 1 &&
                yLabelBounds.Right <= yColonBounds.Left + 1 && yColonBounds.Right <= yInputBounds.Left + 1 &&
                xInputBounds.Right <= yLabelBounds.Left + 1,
                "character coordinates show X：input and Y：input side by side on one line");
            foreach (var (rangeTitle, start, end, unit) in new[]
            {
                ("检测环（内径-外径）", "检测环内径", "检测环外径", "px"),
                ("恢复行走角度", "恢复行走角度 起", "恢复行走角度 止", "°")
            })
            {
                var row = FindVisual<DockPanel>(Pane("Right"), panel => panel.Children.OfType<TextBlock>().Any(text => text.Text == rangeTitle))
                    ?? throw new Exception($"Range row missing: {rangeTitle}");
                Check(FindVisual<IntegerBox>(row, item => AutomationProperties.GetName(item) == start) is not null &&
                    FindVisual<IntegerBox>(row, item => AutomationProperties.GetName(item) == end) is not null &&
                    FindVisual<TextBlock>(row, text => text.Text == unit) is not null,
                    "patrol endpoints share one row and one unit");
            }
            var angleInput = FindVisual<IntegerBox>(Pane("Right"), item => AutomationProperties.GetName(item) == "恢复行走角度 起")
                ?? throw new Exception("Angle input missing.");
            var anglePopup = PopupFor(angleInput);
            Check(angleInput.Focus() && PumpUntil(() => anglePopup.IsOpen && anglePopup.Child.IsVisible, 1000),
                "focusing the angle input reveals its slider");
            CheckSliderFrame(angleInput, anglePopup);
            Check(session.GetInference(InferenceTask.Detection).Threshold == 72, "disabling the find tab retains confidence");

            session.SetFishingOptions(session.FishingOptions with
            {
                AutoPatrol = false, AutoFind = false, Cast = false, Reel = false, Stamina = false
            });
            session.SaveFishingTemplate("全部关闭", false);
            tabs.SetCurrentValue(Selector.SelectedIndexProperty, 0);
            window.UpdateLayout();
            templates = FindVisual<ComboBox>(tabs, box => AutomationProperties.GetName(box) == "钓鱼模板")
                ?? throw new Exception("Fishing template selector missing after returning from the general tab.");
            templates.SetCurrentValue(Selector.SelectedItemProperty, "海钓");
            Check(tabs.Items.Cast<TabItem>().All(tab => tab.IsEnabled) && viewModel.RefillStamina,
                "changing to the sea preset restores all tabs and stamina");
            templates.SetCurrentValue(Selector.SelectedItemProperty, "全部关闭");
            window.UpdateLayout();
            Check(tabs.Items.Cast<TabItem>().Skip(1).All(tab => !tab.IsEnabled) && !viewModel.RefillStamina,
                "a preset with steps disabled disables all parameter tabs");
            var disabledTabSurface = ((TabItem)tabs.Items[1]).Template.FindName("Surface", (TabItem)tabs.Items[1]) as Border
                ?? throw new Exception("Disabled fishing tab surface missing.");
            var disabledTabColor = ((SolidColorBrush)disabledTabSurface.Background).Color;
            var tabRailColor = ((SolidColorBrush)window.FindResource("Rail")).Color;
            var tabColorDistance = Math.Abs(disabledTabColor.R - tabRailColor.R)
                + Math.Abs(disabledTabColor.G - tabRailColor.G)
                + Math.Abs(disabledTabColor.B - tabRailColor.B);
            Check(tabColorDistance >= 48, "disabled fishing tabs have a clearly distinct background");
            templates.SetCurrentValue(Selector.SelectedItemProperty, "湖钓");
            Check(tabs.Items.Cast<TabItem>().All(tab => tab.IsEnabled) && viewModel.RefillStamina,
                "changing to the lake preset restores all tabs and stamina");
            viewModel.Navigate.Execute("Run");
            viewModel.SelectedModule = viewModel.Fishing;
            window.UpdateLayout();
            var runTemplates = FindVisual<ComboBox>(window, box => AutomationProperties.GetName(box) == "钓鱼模板")
                ?? throw new Exception("Run-page fishing template selector missing.");
            Check(Equals(runTemplates.SelectedItem, "湖钓") && runTemplates.IsEnabled,
                "run-page template selector shares the fishing-page selection");
            runTemplates.SetCurrentValue(Selector.SelectedItemProperty, "海钓");
            Check(viewModel.SelectedFishingTemplate == "海钓" && session.PatrolMethod == PatrolMethod.Coastline,
                "choosing a run-page template immediately applies its settings");
            runTemplates.SetCurrentValue(Selector.SelectedItemProperty, "湖钓");
            Check(viewModel.SelectedFishingTemplate == "湖钓" && session.PatrolMethod == PatrolMethod.WhiteLine,
                "run-page template selection stays synchronized with the fishing page");
            viewModel.Navigate.Execute("Fishing");
            window.UpdateLayout();
            var catalog = new CatalogEditor(session) { Owner = window };
            catalog.Show();
            var catalogEntries = (DataGrid)catalog.FindName("Entries");
            var catalogCategories = (ListBox)catalog.FindName("Categories");
            var catalogSearch = (TextBox)catalog.FindName("SearchInput");
            var catalogCount = (TextBlock)catalog.FindName("CountText");
            Check(catalog.Template.FindName("Surface", catalog) is Border && catalog.Title == "目录" &&
                catalog.Width == 860 && catalog.Height == 500 &&
                catalogCategories.Items.Cast<object>().First().GetType().GetProperty("Name")?.GetValue(
                    catalogCategories.Items.Cast<object>().First())?.ToString() == "全部",
                "catalog uses the preview-sized shared frame with a category rail");
            var addCatalogEntry = FindVisual<Button>(catalog, button =>
                AutomationProperties.GetName(button) == "新增生物")
                ?? throw new Exception("Add catalog entry button missing.");
            const string newName = "测试生物";
            var existingCategory = session.GetCatalog().First().Habitat;
            var addHandled = false;
            var categorySuggestionsShown = false;
            var addTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
            addTimer.Tick += (_, _) =>
            {
                var dialog = app.Windows.OfType<CatalogEntryDialog>().SingleOrDefault();
                if (dialog is null)
                    return;
                var categoryInput = (ComboBox)dialog.FindName("CategoryInput");
                dialog.UpdateLayout();
                var categoryEditor = (TextBox)categoryInput.Template.FindName("PART_EditableTextBox", categoryInput);
                categorySuggestionsShown = categoryInput.IsEditable &&
                    categoryInput.Items.Cast<object>().Any(item => Equals(item, existingCategory));
                categoryEditor.Text = "测试类别";
                ((TextBox)dialog.FindName("NameInput")).Text = newName;
                ((Button)dialog.FindName("ConfirmButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                addHandled = true;
                addTimer.Stop();
            };
            addTimer.Start();
            try
            {
                addCatalogEntry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            finally
            {
                addTimer.Stop();
            }
            Check(addHandled && categorySuggestionsShown && catalogEntries.Items.Count > 0,
                "add opens a modal category and name form with existing category suggestions");
            var addedRow = catalogEntries.Items.Cast<object>().Single(item =>
                Equals(item.GetType().GetProperty("Name")?.GetValue(item), newName));
            Check(Equals(addedRow.GetType().GetProperty("Habitat")?.GetValue(addedRow), "测试类别"),
                "catalog add stores the entered category and name");
            var testCategoryIndex = Enumerable.Range(0, catalogCategories.Items.Count)
                .First(index => Equals(catalogCategories.Items[index].GetType().GetProperty("Name")
                    ?.GetValue(catalogCategories.Items[index]), "测试类别"));
            Check(catalogCategories.SelectedIndex == testCategoryIndex && catalogEntries.Items.Count == 1,
                "adding a row selects its category and filters out other entries");
            catalogCategories.SelectedIndex = 0;
            Check(catalogEntries.Items.Count == session.GetCatalog().Count + 1,
                "switching to all categories keeps every entry in the draft");
            catalogSearch.Text = "测试类别";
            Check(catalogEntries.Items.Count == 1, "catalog search matches category names");
            catalogCategories.SelectedIndex = testCategoryIndex;
            catalogSearch.Text = newName;
            Check(catalogEntries.Items.Count == 1 && catalogCount.Text.StartsWith("匹配 1 条", StringComparison.Ordinal),
                "catalog search matches creature names within the selected category");
            catalogSearch.Text = "no match";
            Check(catalogEntries.Items.Count == 0 && catalogCount.Text.StartsWith("匹配 0 条", StringComparison.Ordinal) &&
                ((TextBlock)catalog.FindName("EmptyText")).Visibility == Visibility.Visible &&
                !((Button)catalog.FindName("DeleteButton")).IsEnabled,
                "catalog search shows an empty state when nothing matches");
            catalogSearch.Clear();
            Check(catalogEntries.Items.Count == 1, "clearing search restores the selected category results");
            catalogEntries.SelectedItem = addedRow;
            var deleteCatalogEntry = FindVisual<Button>(catalog, button =>
                AutomationProperties.GetName(button) == "删除所选")
                ?? throw new Exception("Delete catalog entry button missing.");
            Check(deleteCatalogEntry.IsEnabled, "selecting a result enables deletion");
            int countWithAddedRow = catalogEntries.Items.Count;
            RespondToCatalogConfirmation(
                () => deleteCatalogEntry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)), confirm: false, newName);
            Check(catalogEntries.Items.Count == countWithAddedRow,
                $"declining catalog deletion keeps the selected row (before={countWithAddedRow}, after={catalogEntries.Items.Count}, category={catalogCategories.SelectedIndex}, query={catalogSearch.Text})");
            RespondToCatalogConfirmation(
                () => deleteCatalogEntry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)), confirm: true, newName);
            Check(!catalogEntries.Items.Cast<object>().Any(item =>
                    Equals(item.GetType().GetProperty("Name")?.GetValue(item), newName)) &&
                catalogCategories.Items.Cast<object>().All(item =>
                    !Equals(item.GetType().GetProperty("Name")?.GetValue(item), "测试类别")),
                "confirming catalog deletion removes the entry and drops its now-empty category");
            Check(((Border)catalog.Template.FindName("Backdrop", catalog)).Visibility == Visibility.Collapsed,
                "catalog removes the backdrop when the confirmation dialog closes");
            catalog.Close();
            session.SelectTarget(session.Targets.Single(item => item.Name.StartsWith(title, StringComparison.Ordinal)));
            viewModel.Navigate.Execute("Debug");
            viewModel.TogglePreview.Execute(null);
            Check(PumpUntil(() => session.PreviewFrame is not null, 6000), "workbench preview receives frame from bound window");
            var preview = app.Windows.OfType<PreviewWindow>().Single();
            Check(preview.Owner is null && preview.Template.FindName("Surface", preview) is Border,
                "preview is an independent window with the shared frame");
            var pin = (ToggleButton)preview.FindName("Pin");
            var markers = (ToggleButton)preview.FindName("Markers");
            var previewHandle = new WindowInteropHelper(preview).Handle;
            var mainHandle = new WindowInteropHelper(window).Handle;
            void VerifyPin(bool pinned)
            {
                const uint keepGeometryAndActivation = 0x0001 | 0x0002 | 0x0010;
                Check(SetWindowPos(mainHandle, 0, 0, 0, 0, 0, keepGeometryAndActivation), "raise the main window");
                var above = false;
                for (var handle = GetWindow(mainHandle, 3); handle != 0; handle = GetWindow(handle, 3))
                    if (handle == previewHandle)
                    {
                        above = true;
                        break;
                    }
                Check(preview.Topmost == pinned && above == pinned, "pin changes actual preview z-order");
            }
            VerifyPin(true);
            Toggle(pin);
            VerifyPin(false);
            Toggle(pin);
            VerifyPin(true);
            Toggle(pin);
            Toggle(markers);
            Check(((FrameworkElement)preview.FindName("MarkerPanel")).IsVisible, "marker icon opens the existing panel");
            preview.Close();
            viewModel.TogglePreview.Execute(null);
            preview = app.Windows.OfType<PreviewWindow>().Single();
            Check(!preview.Topmost && ((ToggleButton)preview.FindName("Markers")).IsChecked == true,
                "preview reopens with pin off and the marker panel open");
            TestRegionPicker(window, preview, viewModel, session);
            Check(!viewModel.ToggleCalibration.CanExecute(null), "calibration remains locked in safe mode");
            viewModel.AutoFind = false;
            session.SetInference(InferenceTask.Detection, new(Backend.CPU, 52, "missing.onnx"));
            session.SetModuleRunning(ModuleId.Fishing, true);
            Check(PumpUntil(() => session.GetModule(ModuleId.Fishing).Phase == "寻找白线", 20000),
                "find off patrols without loading the configured fish model");
            session.SetModuleRunning(ModuleId.Fishing, false);
            Check(PumpUntil(() => !viewModel.Fishing.IsRunning, 6000), "stop the find-off session");
            viewModel.AutoFind = true;
            session.SetInference(InferenceTask.Detection, new(Backend.CPU, 52, "fish-cpu.onnx"));
            session.SaveCatalog([new("test-salmon", "鲑鱼", "河流")]);
            session.SetRegion(new(485, 315, 330, 210));
            session.SetModuleRunning(ModuleId.Fishing, true);
            session.SetModuleRunning(ModuleId.Recognition, true);
            viewModel.SelectedModule = viewModel.Recognition;
            Check(viewModel.RecognitionRuntime != "尚未运行",
                "starting Get Statistics begins its elapsed runtime display");
            Check(PumpUntil(() => viewModel.RunningCount == 2 && session.GetModule(ModuleId.Fishing).Phase == "寻找白线" &&
                session.GetModule(ModuleId.Recognition).Phase == "正在识别", 20000),
                $"both modules reach work on the shared window ({string.Join(" | ", session.Logs.Take(8).Select(log => log.Message))})");
            Check(PumpUntil(() => viewModel.RecognitionTotalCount == 1, 15000), "the first run counts its OCR popup");
            Check(!viewModel.CanSelectTarget, "window selection locks while a module is active");
            viewModel.Navigate.Execute("Fishing");
            viewModel.FishingTab = 0;
            window.UpdateLayout();
            templates = FindVisual<ComboBox>(window, box => AutomationProperties.GetName(box) == "钓鱼模板")
                ?? throw new Exception("Fishing template selector missing while the module is active.");
            Check(!templates.IsEnabled, "fishing locks the template selector");
            viewModel.SelectedFishingTemplate = "海钓";
            Check(viewModel.SelectedFishingTemplate == "湖钓" && session.PatrolMethod == PatrolMethod.WhiteLine,
                "changing the template is guarded while fishing");
            viewModel.Navigate.Execute("Run");
            viewModel.SelectedModule = viewModel.Fishing;
            window.UpdateLayout();
            runTemplates = FindVisual<ComboBox>(window, box => AutomationProperties.GetName(box) == "钓鱼模板")
                ?? throw new Exception("Run-page fishing template selector missing while running.");
            Check(!runTemplates.IsEnabled && Equals(runTemplates.SelectedItem, "湖钓"),
                "run-page template selector locks while fishing runs");
            viewModel.Navigate.Execute("Debug");
            var line = session.GetInference(InferenceTask.LineSegmentation);
            var replacement = useDirectMl ? new InferenceOptions(Backend.DirectML, 56, "fish-cpu.onnx")
                : new InferenceOptions(Backend.CPU, 56, "best_640.onnx");
            var oldSwitchCount = session.Logs.Count(item => item.Message == $"找鱼检测已切换至 {replacement.Backend}");
            session.SetInference(InferenceTask.Detection, replacement);
            var switchMessage = $"找鱼检测已切换至 {replacement.Backend}";
            Check(PumpUntil(() => session.Logs.Count(item => item.Level == LogLevel.Normal &&
                item.Message == switchMessage) > oldSwitchCount, 25000), "workbench replaces a running detection route");
            Check(!viewModel.Logs.Any(item => item.Message == switchMessage) &&
                session.Logs.Any(item => item.Message == switchMessage) &&
                session.GetInference(InferenceTask.Detection) == replacement &&
                session.GetInference(InferenceTask.LineSegmentation) == line && viewModel.RunningCount == 2,
                "successful replacement preserves the other route and running modules without updating the hidden log tab");
            session.SetInference(InferenceTask.Detection, replacement with { Backend = Backend.CPU, Model = "missing.onnx" });
            Check(PumpUntil(() => session.Logs.Any(item => item.Level == LogLevel.Error && item.Message.Contains("保留原会话")), 12000),
                "failed provider replacement is visible");
            Check(session.GetInference(InferenceTask.Detection) == replacement &&
                session.GetInference(InferenceTask.LineSegmentation) == line && viewModel.RunningCount == 2,
                "failed replacement preserves both routes and running modules");
            viewModel.DebugTab = 0;
            Check(viewModel.Logs.Any(item => item.IsError) && viewModel.Logs.Any(item => !item.IsError && !item.IsWarning),
                "the combined log includes errors and normal events");
            preview.Close();
            Check(!session.PreviewVisible && viewModel.RunningCount == 2 && !session.PreviewPreferences.Topmost,
                "closing preview persists preferences without stopping modules");
            session.SetModuleRunning(ModuleId.Fishing, false);
            Check(PumpUntil(() => viewModel.RunningCount == 1 && viewModel.Recognition.IsRunning, 6000),
                "stopping fishing leaves recognition running");
            foreach (var page in new[] { "Fishing", "Recognition", "Settings", "Run" })
            {
                viewModel.Navigate.Execute(page);
                window.UpdateLayout();
            }
            viewModel.StopAll.Execute(null);
            Check(PumpUntil(() => viewModel.RunningCount == 0 && session.PreviewFrame is null, 6000), "stop all releases active modules");
            Check(viewModel.RecognitionRuntime != "尚未运行",
                "stopping Get Statistics retains its accumulated elapsed runtime");
            TimeSpan Runtime() => TimeSpan.ParseExact(viewModel.RecognitionRuntime, @"hh\:mm\:ss", CultureInfo.InvariantCulture);
            var pausedRuntime = Runtime();
            Check(!PumpUntil(() => Runtime() != pausedRuntime || viewModel.RecognitionTotalCount != 1, 1150),
                "runtime and counts remain unchanged during a pause");
            for (var run = 2; run <= 3; run++)
            {
                session.SetModuleRunning(ModuleId.Recognition, true);
                Check(PumpUntil(() => viewModel.RecognitionTotalCount == run &&
                    Runtime() >= pausedRuntime + TimeSpan.FromSeconds(1), 15000),
                    $"run {run} adds its OCR popup and runtime to the session");
                session.SetModuleRunning(ModuleId.Recognition, false);
                Check(PumpUntil(() => !viewModel.Recognition.IsRunning, 6000), $"stop recognition run {run}");
                pausedRuntime = Runtime();
            }
            var group = session.RecognitionGroups.Single();
            Check(group.Habitat == "河流" && group.Counts.Single() == new RecognitionCount("鲑鱼", 3),
                "all three runs contribute to the creature in its catalog habitat");
            void CheckSummary(DependencyObject root)
            {
                TextBlock? Metric(string binding) => FindVisual<TextBlock>(root, text =>
                    text.GetBindingExpression(TextBlock.TextProperty)?.ParentBinding.Path.Path == binding);
                Check(Metric(nameof(ModuleRow.RecognitionRuntime))?.Text == viewModel.RecognitionRuntime &&
                    Metric(nameof(ModuleRow.RecognitionTotalCount))?.Text == "3",
                    $"the {viewModel.Page} page shows the shared time and count");
            }
            viewModel.SelectedModule = viewModel.Recognition;
            window.UpdateLayout();
            CheckSummary(window);
            viewModel.Navigate.Execute("Recognition");
            window.UpdateLayout();
            CheckSummary(window);
            var groups = FindVisual<ItemsControl>(window, items => AutomationProperties.GetAutomationId(items) == "RecognitionCounts");
            Check(groups is not null && FindVisual<TextBlock>(groups, text => text.Text == "河流") is not null &&
                FindVisual<TextBlock>(groups, text => text.Text == "鲑鱼") is not null &&
                FindVisual<TextBlock>(groups, text => text.Text == "3") is not null,
                "Get Statistics renders the habitat and its creature count on separate levels");
            using var restarted = new WorkingSession(store);
            var restartedViewModel = new WorkbenchViewModel(restarted);
            Check(restartedViewModel.RecognitionRuntime == "尚未运行" && restartedViewModel.RecognitionTotalCount == 0 &&
                restarted.RecognitionGroups.Count == 0 &&
                store.Read<JsonElement>("config/settings.json").GetProperty("CreatureTotals").GetProperty("鲑鱼").GetInt32() == 12,
                "a fresh app session resets the UI statistics while retaining recorded history");
            Check(string.IsNullOrWhiteSpace(bindings.ToString()), bindings.ToString());
            window.Close();
            Console.WriteLine("PASS WPF workbench, shared frames, separate preview, fixed layout, combined logs and hot switch");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
            PresentationTraceSources.DataBindingSource.Listeners.Remove(listener);
            app.Shutdown();
            CloseWindowTarget(target);
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static void TestNativeModuleIsolation()
    {
        var title = $"XXB module isolation check {Guid.NewGuid():N}";
        var root = Path.Combine(AppContext.BaseDirectory, $"module-isolation-test-{Guid.NewGuid():N}");
        using var target = StartWindowTarget(title, showRecognitionLabel: true);
        var app = new App();
        app.InitializeComponent();
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
        WorkingSession? session = null;
        PreviewWindow? preview = null;
        try
        {
            WaitForTarget(new PrintWindowCapture(), target, title);
            session = new WorkingSession(new PortableStore(root));
            session.SelectTarget(session.Targets.Single(item => item.Name.StartsWith(title, StringComparison.Ordinal)));
            session.SetInference(InferenceTask.Detection, new(Backend.CPU, 52, "fish-cpu.onnx"));
            session.SetRegion(new(485, 315, 330, 210));
            session.SetPreview(true);
            preview = new PreviewWindow(session);
            preview.Show();
            var canvas = (PreviewCanvas)preview.FindName("Canvas");
            Check(PumpUntil(() => canvas.DisplayedFrame is not null, 10000),
                "the shared dispatcher publishes captured frames to the preview");

            session.SetModuleRunning(ModuleId.Fishing, true);
            session.SetModuleRunning(ModuleId.Recognition, true);
            Check(PumpUntil(() =>
                session.GetModule(ModuleId.Fishing) is { IsRunning: true, Phase: not "正在初始化" } &&
                session.GetModule(ModuleId.Recognition) is { IsRunning: true, Phase: "正在识别" }, 25000),
                "Fishing and Get Statistics run concurrently from shared frames");
            var previousSequence = canvas.DisplayedFrame!.Sequence;
            Check(PumpUntil(() => canvas.DisplayedFrame?.Sequence > previousSequence, 5000),
                "preview continues receiving frames while both modules run");

            session.SetModuleRunning(ModuleId.Fishing, false);
            Check(PumpUntil(() => !session.GetModule(ModuleId.Fishing).IsRunning &&
                session.GetModule(ModuleId.Recognition) is { IsRunning: true, Phase: "正在识别" }, 6000),
                "stopping Fishing leaves Get Statistics running");
            session.SetModuleRunning(ModuleId.Recognition, false);
            Check(PumpUntil(() => !session.GetModule(ModuleId.Recognition).IsRunning, 6000),
                "Get Statistics can be stopped independently");
            Console.WriteLine("PASS shared capture preview and independent Fishing/Get Statistics lifecycle");
        }
        finally
        {
            if (session is not null)
            {
                session.StopAll();
                PumpUntil(() => !session.GetModule(ModuleId.Fishing).IsRunning &&
                    !session.GetModule(ModuleId.Recognition).IsRunning, 6000);
                session.SetPreview(false);
            }
            preview?.Close();
            session?.Dispose();
            SynchronizationContext.SetSynchronizationContext(previousContext);
            app.Shutdown();
            CloseWindowTarget(target);
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static void TestRegionPicker(MainWindow window, PreviewWindow preview, WorkbenchViewModel viewModel,
        WorkingSession session)
    {
        var mode = (ToggleButton)preview.FindName("RegionMode");
        var target = (ComboBox)preview.FindName("RegionTarget");
        var apply = (Button)preview.FindName("ApplyRegionButton");
        var cancel = (Button)preview.FindName("CancelRegionButton");
        var canvas = (PreviewCanvas)preview.FindName("Canvas");
        var original = session.Region;
        var set = new WindowRegion(480, 270, 480, 270);
        Toggle(mode);
        Check(mode.IsChecked == true && target.Items.Count == 7, "preview toolbar selects any of the seven regions");
        preview.Width = preview.MinWidth;
        preview.Height = preview.MinHeight;
        preview.UpdateLayout();
        Check(apply.IsVisible && target.IsVisible && cancel.IsVisible, "picker controls fit the minimum preview window");
        Check(Equals(apply.Content, "\uE73E") && Equals(cancel.Content, "\uE8BB") &&
            AutomationProperties.GetName(apply) == "应用" && AutomationProperties.GetName(cancel) == "取消",
            "the picker actions use check and close glyphs with accessible names");
        cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        viewModel.Navigate.Execute("Recognition");
        window.UpdateLayout();
        (Button Capture, TextBlock? Summary) CheckRegionRow(RecognitionRegion kind)
        {
            var row = FindVisual<Grid>(window, grid => AutomationProperties.GetAutomationId(grid) == "RegionSummaryRow" &&
                grid.DataContext is RecognitionRegionEditor editor && editor.Kind == kind)
                ?? throw new Exception($"Region row missing for {kind}.");
            var editor = (RecognitionRegionEditor)row.DataContext;
            var labelText = kind switch
            {
                RecognitionRegion.PatrolFind or RecognitionRegion.GeneralFind => "识别范围",
                RecognitionRegion.Bite => "咬钩检测区域",
                RecognitionRegion.Tension => "张力检测区域",
                RecognitionRegion.Stamina => "检测区域",
                RecognitionRegion.Ocr => "识别区域",
                _ => throw new Exception($"Unexpected region: {kind}.")
            };
            var label = FindVisual<TextBlock>(row, text => text.Text == labelText)
                ?? throw new Exception($"Region label missing for {kind}.");
            // 统计页的紧凑行只有文字和两个按钮，不显示坐标摘要。
            var summary = FindVisual<TextBlock>(row, text => AutomationProperties.GetAutomationId(text) == "FishingRegionSummary");
            var summaryBox = summary is null ? null : FindVisual<Viewbox>(row, box => ReferenceEquals(box.Child, summary));
            var capture = FindVisual<Button>(row, button => Equals(button.CommandParameter, kind))!;
            var edit = FindVisual<Button>(row, button => AutomationProperties.GetName(button) == "微调")!;
            Rect Bounds(FrameworkElement element) =>
                new(element.TranslatePoint(new Point(), row), element.RenderSize);
            var labelBounds = Bounds(label);
            var captureBounds = Bounds(capture);
            var editBounds = Bounds(edit);
            double CenterY(Rect bounds) => bounds.Top + bounds.Height / 2;
            var valueRowCenter = CenterY(labelBounds);
            var buttonsAligned = Math.Abs(CenterY(captureBounds) - valueRowCenter) <= 1 &&
                Math.Abs(CenterY(editBounds) - valueRowCenter) <= 1 &&
                captureBounds.Right <= editBounds.Left + 1 && editBounds.Right <= row.ActualWidth + 1;
            if (summaryBox is { } box)
            {
                var summaryBounds = Bounds(box);
                Check(label.FontWeight == FontWeights.Normal && buttonsAligned &&
                    Math.Abs(CenterY(summaryBounds) - valueRowCenter) <= 1 &&
                    summaryBounds.Width > 0 && labelBounds.Right <= summaryBounds.Left + 1 &&
                    summaryBounds.Right <= captureBounds.Left + 1 && summary!.TextWrapping == TextWrapping.NoWrap,
                    $"region label, coordinates and icon buttons share a single row for {kind}");
            }
            else
            {
                Check(label.FontWeight == FontWeights.Normal && buttonsAligned &&
                    labelBounds.Right <= captureBounds.Left + 1,
                    $"region label and icon buttons share a single row for {kind}");
            }
            Check(Equals(capture.Content, mode.Content) && Equals(capture.FontFamily, mode.FontFamily) &&
                capture.ToolTip is "在预览中框选" && capture.IsEnabled &&
                edit is { IsEnabled: true, Content: string { Length: 1 }, ToolTip: "微调" },
                $"region row uses the preview capture glyph and a fine-tuning icon for {kind}");
            if (kind is RecognitionRegion.PatrolFind or RecognitionRegion.GeneralFind or RecognitionRegion.Bite or RecognitionRegion.Tension)
            {
                var host = FindVisual<ContentControl>(window, control => ReferenceEquals(control.Content, editor));
                var group = host?.Parent as StackPanel ?? throw new Exception($"Region group missing for {kind}.");
                var index = group.Children.IndexOf(host);
                if (kind is RecognitionRegion.PatrolFind or RecognitionRegion.GeneralFind)
                {
                    Check(index > 0 && group.Children[index - 1] is TextBlock title && title.Text == editor.Title &&
                        title.FontWeight > FontWeights.Normal, $"the find group heading precedes its region row for {kind}");
                }
                else
                {
                    var heading = kind == RecognitionRegion.Bite ? "咬钩检测" : "张力检测";
                    Check(index == 2 && group.Children[0] is TextBlock title && title.Text == heading &&
                        group.Children[1] is ItemsControl { HasItems: true },
                        $"the region follows its detection parameters without a divider for {kind}");
                }
            }
            return (capture, summary);
        }

        var (shortcut, ocrSummary) = CheckRegionRow(RecognitionRegion.Ocr);
        Check(FindVisual<IntegerBox>(window) is null && ocrSummary is null,
            "statistics shows the OCR region as a label with two icon buttons and no coordinates");
        ((IInvokeProvider)new ButtonAutomationPeer(shortcut).GetPattern(PatternInterface.Invoke)!).Invoke();
        Check(PumpUntil(() => mode.IsChecked == true && target.SelectedIndex == 0 && canvas.DisplayedFrame is not null, 6000),
            "parameter shortcut activates the existing preview in OCR mode");

        void DrawDraft()
        {
            preview.UpdateLayout();
            var frame = canvas.DisplayedFrame!;
            var bounds = PreviewCanvas.GetImageBounds(canvas.RenderSize, frame.Width, frame.Height);
            Check(canvas.BeginDrag(new Point(bounds.Left + bounds.Width / 4, bounds.Top + bounds.Height / 4)),
                "picker starts in the frozen frame");
            canvas.EndDrag(bounds.TopLeft + new Vector(bounds.Width / 2, bounds.Height / 2));
            Check(canvas.SelectedRegion == set && apply.IsEnabled, "drag produces the expected draft");
        }

        var frozen = canvas.DisplayedFrame!;
        DrawDraft();
        Check(PumpUntil(() => session.PreviewFrame is { } live && live.Sequence != frozen.Sequence, 6000) &&
            ReferenceEquals(canvas.DisplayedFrame, frozen) && session.Region == original, "picker freezes display without editing");
        using (File.Open(Path.Combine(session.DataDirectory, "config", "settings.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(canvas.SelectedRegion == set && session.Region == original && mode.IsChecked == true,
                "save failure keeps the draft and original values");
        }
        apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(mode.IsChecked == false && session.Region == set && viewModel.RoiX == set.X && viewModel.RoiHeight == set.Height,
            "applying a region updates all coordinates and resumes live preview");
        var saved = new PortableStore(Path.GetDirectoryName(session.DataDirectory)!).Read<JsonElement>("config/settings.json");
        Check(saved.GetProperty("Region").Deserialize<WindowRegion>() == set, "confirmed coordinates are persisted");
        var ocrEdit = viewModel.OcrRegion;
        ocrEdit.Edit.Execute(null);
        window.UpdateLayout();
        Check(FindVisual<IntegerBox>(window, box => AutomationProperties.GetAutomationId(box) == "FishingRegionX") is { IsVisible: true },
            "OCR fine-tuning reveals numeric fields only while editing");
        (ocrEdit.X, ocrEdit.Y, ocrEdit.Width, ocrEdit.Height) = original;
        ocrEdit.Apply.Execute(null);
        Check(!ocrEdit.IsEditing && session.Region == original,
            "OCR fine-tuning applies coordinates together closes the editor");

        viewModel.Navigate.Execute("Fishing");
        window.UpdateLayout();
        var tabs = FindVisual<TabControl>(window) ?? throw new Exception("Missing fishing tabs.");
        foreach (var (tabIndex, kinds) in new (int, RecognitionRegion[])[]
        {
            (2, [RecognitionRegion.PatrolFind, RecognitionRegion.GeneralFind]),
            (4, [RecognitionRegion.Bite, RecognitionRegion.Tension]),
            (5, [RecognitionRegion.Stamina])
        })
        {
            viewModel.FishingTab = tabIndex;
            tabs.SetCurrentValue(Selector.SelectedIndexProperty, tabIndex);
            window.UpdateLayout();
            foreach (var kind in kinds)
                CheckRegionRow(kind);
        }
        var wideWindowWidth = window.Width;
        tabs.SetCurrentValue(Selector.SelectedIndexProperty, 4);
        window.UpdateLayout();
        Check(FindVisual<CheckBox>(tabs, item => Equals(item.Content, "后台左键")) is not null,
            "the reel tab still offers the background left click switch");
        var columns = FindVisual<FishingColumns>(tabs)!;
        var originalTension = session.ReadRegion(RecognitionRegion.Tension);
        Check(session.ApplyRegion(RecognitionRegion.Tension, new WindowRegion(1010, 190, 901, 880)) is null,
            "set a long coordinate summary for narrow-layout verification");
        window.Width -= columns.ActualWidth - 601;
        window.UpdateLayout();
        Check(!columns.IsCompact, "region rows fit just above the two-column breakpoint");
        CheckRegionRow(RecognitionRegion.Tension);
        window.Width = window.MinWidth;
        window.UpdateLayout();
        Check(columns.IsCompact, "region rows also fit the minimum window width");
        CheckRegionRow(RecognitionRegion.Tension);
        session.ApplyRegion(RecognitionRegion.Tension, originalTension);
        window.Width = wideWindowWidth;
        tabs.SetCurrentValue(Selector.SelectedIndexProperty, 5);
        window.UpdateLayout();
        var staminaEditor = viewModel.StaminaRegion;
        var stamina = session.FishingOptions.StaminaVision.Region;
        var summary = FindVisual<TextBlock>(window, text => AutomationProperties.GetAutomationId(text) == "FishingRegionSummary")!;
        IntegerBox? FindDraftX() => FindVisual<IntegerBox>(window, box => AutomationProperties.GetAutomationId(box) == "FishingRegionX");
        Check(FindDraftX() is null && summary.Text == staminaEditor.Summary,
            "stamina region starts collapsed and shows the configured coordinates");
        var edit = FindVisual<Button>(window, button => button.Command == staminaEditor.Edit)!;
        ((IInvokeProvider)new ButtonAutomationPeer(edit).GetPattern(PatternInterface.Invoke)!).Invoke();
        Check(PumpUntil(() => FindDraftX() is { IsVisible: true }, 2000), "the edit icon reveals numeric inputs");
        var x = FindDraftX()!;
        var commit = FindVisual<Button>(window, button => button.Command == staminaEditor.Apply)!;
        var draft = FindVisual<Border>(window, border => AutomationProperties.GetAutomationId(border) == "FishingRegionDraft")
            ?? throw new Exception("Region draft card missing.");
        var staminaRow = FindVisual<Grid>(window, grid => AutomationProperties.GetAutomationId(grid) == "RegionSummaryRow")!;
        Check(draft.Background is not null && draft.BorderBrush is not null && draft.BorderThickness == new Thickness(1) &&
            draft.TranslatePoint(new Point(), staminaRow).Y is var draftTop &&
            draftTop >= staminaRow.ActualHeight && draftTop <= staminaRow.ActualHeight + 8 &&
            draft.IsAncestorOf(x) && draft.IsAncestorOf(commit),
            "fine-tuning opens a bordered card immediately below its region row");
        x.Text = "";
        Check(!commit.IsEnabled, "invalid numeric text cannot apply an earlier draft value");
        staminaEditor.CancelEdit.Execute(null);
        window.UpdateLayout();
        Check(FindDraftX() is null && session.ReadRegion(RecognitionRegion.Stamina) == stamina,
            "cancel hides and discards the draft");
        staminaEditor.Edit.Execute(null);
        window.UpdateLayout();
        x = FindDraftX()!;
        Check(x.Value == stamina.X && !x.HasInputError, "reopening restores the saved coordinates and clears invalid text");
        x.Text = "1919";
        staminaEditor.Width = 2;
        staminaEditor.Apply.Execute(null);
        Check(staminaEditor.IsEditing && staminaEditor.Error is not null &&
            session.ReadRegion(RecognitionRegion.Stamina) == stamina, "out-of-bounds draft does not change the region");
        (staminaEditor.X, staminaEditor.Y, staminaEditor.Width, staminaEditor.Height) = set;
        staminaEditor.Apply.Execute(null);
        Check(!staminaEditor.IsEditing && session.ReadRegion(RecognitionRegion.Stamina) == set &&
            summary.Text.Contains("（480，270）") && summary.Text.Contains("480 × 270"),
            "valid draft atomically updates the region and its summary");
        staminaEditor.Edit.Execute(null);
        session.ApplyRegion(RecognitionRegion.Stamina, stamina);
        Check(!staminaEditor.IsEditing && summary.Text == staminaEditor.Summary,
            "a region change elsewhere closes the stale editor and refreshes its summary");
        preview.OpenRegionPicker(RecognitionRegion.Stamina);
        DrawDraft();
        cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(mode.IsChecked == false && session.FishingOptions.StaminaVision.Region == stamina,
            "cancel discards a fishing draft");
        var template = viewModel.SelectedFishingTemplate!;
        var savedStamina = session.ReadFishingTemplate(template)!.Options.StaminaVision.Region;
        preview.OpenRegionPicker(RecognitionRegion.Stamina);
        DrawDraft();
        apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(session.FishingOptions.StaminaVision.Region == set &&
            session.ReadFishingTemplate(template)!.Options.StaminaVision.Region == savedStamina &&
            summary.Text.Contains("（480，270）"),
            "fishing region applies only to current parameters");
        session.ApplyRegion(RecognitionRegion.Stamina, stamina);
        viewModel.Navigate.Execute("Debug");
        Console.WriteLine("PASS preview region toolbar, parameter shortcuts, draft, cancel and transactional apply");
    }

    private static void Toggle(ToggleButton button) =>
        ((IToggleProvider)new ToggleButtonAutomationPeer(button).GetPattern(PatternInterface.Toggle)!).Toggle();

    private static void RespondToCatalogConfirmation(Action open, bool confirm, string expectedName)
    {
        var responded = false;
        var dialogMatchedPreview = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        timer.Tick += (_, _) =>
        {
            var dialog = Application.Current.Windows.OfType<CatalogDeleteDialog>().SingleOrDefault();
            if (dialog is null)
                return;
            dialogMatchedPreview = dialog.Title == "确认删除" &&
                ((TextBlock)dialog.FindName("ConfirmMessage")).Text == $"确认删除“{expectedName}”吗？";
            if (confirm)
                ((Button)dialog.FindName("ConfirmButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            else
                FindVisual<Button>(dialog, button => Equals(button.Content, "取消"))!
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            responded = true;
            timer.Stop();
        };
        timer.Start();
        try
        {
            open();
        }
        finally
        {
            timer.Stop();
        }
        Check(responded && dialogMatchedPreview, "catalog deletion shows the styled confirmation dialog with the selected name");
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetWindow(nint window, uint command);

    private static T? FindVisual<T>(DependencyObject root, Predicate<T>? predicate = null) where T : DependencyObject
    {
        if (root is T match && (predicate is null || predicate(match)))
            return match;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            if (FindVisual<T>(VisualTreeHelper.GetChild(root, index), predicate) is { } child)
                return child;
        return null;
    }

    private static void TestFishingTemplates()
    {
        var root = Path.Combine(AppContext.BaseDirectory, $"template-test-{Guid.NewGuid():N}");
        try
        {
            var freshStore = new PortableStore(Path.Combine(root, "fresh"));
            using (var firstRun = new WorkingSession(freshStore))
            {
                var vm = new WorkbenchViewModel(firstRun);
                Check(firstRun.FishingTemplates.SequenceEqual(["海钓", "湖钓", "仅识别拉线（后台）"]) &&
                    vm.SelectedFishingTemplate == "仅识别拉线（后台）" &&
                    vm.Fishing.SelectedFishingTemplate == "仅识别拉线（后台）" &&
                    !firstRun.FishingOptions.AutoPatrol && !firstRun.FishingOptions.AutoFind &&
                    !firstRun.FishingOptions.Cast && firstRun.FishingOptions.Reel && firstRun.FishingOptions.Stamina &&
                    firstRun.ReadFishingTemplate("海钓")!.Options.StaminaVision.Region == new WindowRegion(1528, 833, 27, 46) &&
                    firstRun.ReadFishingTemplate("湖钓")!.Options.StaminaVision.Region == new WindowRegion(1528, 833, 27, 46) &&
                    firstRun.ReadFishingTemplate("仅识别拉线（后台）")!.Options.StaminaVision.Region == new WindowRegion(1528, 833, 27, 46) &&
                    firstRun.ReadFishingTemplate("湖钓")!.Options.CastMotion.DragSpeed == 1200 &&
                    firstRun.BackgroundReel && firstRun.PatrolMethod == PatrolMethod.Coastline &&
                    firstRun.FishingOptions.Coastline.DockRight == 2.3 &&
                    firstRun.FishingOptions.ReelVision.SegmentPixels == 20 &&
                    // 内置预设不再绑定模型文件，留空由目录自动选择
                    string.IsNullOrEmpty(firstRun.GetInference(InferenceTask.Detection).Model) &&
                    vm.TemplateDifferences.Count == 0, "first launch applies the only-reel preset on both pages");
                firstRun.SetRegion(new(10, 20, 120, 40));
                firstRun.SetInference(InferenceTask.Detection, new(Backend.CPU, 53));
                firstRun.SetInference(InferenceTask.LineSegmentation, new(Backend.DirectML, 57));
                vm.SelectedFishingTemplate = "湖钓";
                Check(firstRun.PatrolMethod == PatrolMethod.WhiteLine && firstRun.FishingOptions.WhiteLine.OuterRadius == 531 &&
                    firstRun.GetInference(InferenceTask.Detection) == new InferenceOptions(Backend.CPU, 50) &&
                    firstRun.GetInference(InferenceTask.LineSegmentation) == new InferenceOptions(Backend.DirectML, 50) &&
                    firstRun.Region == new WindowRegion(10, 20, 120, 40), "lake preset preserves independent devices and OCR region");
                vm.DetectionThreshold = 58;
            }
            var priorSettings = freshStore.Read<JsonElement>("config/settings.json");
            var staleTemplates = JsonNode.Parse(priorSettings.GetRawText())!.AsObject();
            var staleTemplateData = staleTemplates["Templates"]!.AsObject();
            foreach (var name in new[] { "海钓", "湖钓", "仅识别拉线（后台）" })
            {
                var template = staleTemplateData["templates"]!.AsArray()
                    .Single(item => item!["name"]!.GetValue<string>() == name)!;
                var region = template["params"]!["csharpPreset"]!["Options"]!["StaminaVision"]!["Region"]!.AsObject();
                region["X"] = 1561;
                region["Y"] = 886;
                region["Width"] = 41;
                region["Height"] = 31;
                template["params"]!["csharpPreset"]!["Options"]!["CastMotion"]!["DragSpeed"] = 800;
            }
            var currentStamina = staleTemplates["Fishing"]!["StaminaVision"]!["Region"]!.AsObject();
            currentStamina["X"] = 1500;
            currentStamina["Y"] = 820;
            currentStamina["Width"] = 30;
            currentStamina["Height"] = 40;
            staleTemplateData["builtinPresetVersion"] = 2;
            freshStore.Write("config/settings.json", staleTemplates);
            using (var restarted = new WorkingSession(freshStore))
            {
                var vm = new WorkbenchViewModel(restarted);
                Check(vm.SelectedFishingTemplate == "湖钓" && vm.Fishing.SelectedFishingTemplate == "湖钓" &&
                    vm.DetectionThreshold == 58 && vm.TemplateDifferences.Count > 0 &&
                    restarted.FishingOptions.StaminaVision.Region == new WindowRegion(1500, 820, 30, 40) &&
                    restarted.ReadFishingTemplate("海钓")!.Options.StaminaVision.Region == new WindowRegion(1528, 833, 27, 46) &&
                    restarted.ReadFishingTemplate("湖钓")!.Options.StaminaVision.Region == new WindowRegion(1528, 833, 27, 46) &&
                    restarted.ReadFishingTemplate("仅识别拉线（后台）")!.Options.StaminaVision.Region == new WindowRegion(1528, 833, 27, 46) &&
                    restarted.ReadFishingTemplate("湖钓")!.Options.CastMotion.DragSpeed == 1200 &&
                    restarted.ReadFishingTemplate("湖钓")!.Options.WhiteLine.OuterRadius == 531 &&
                    freshStore.Read<JsonElement>("config/settings.json").GetProperty("Templates")
                        .GetProperty("builtinPresetVersion").GetInt32() == WorkingSession.BuiltinPresetVersion,
                    "restart migrates only stale built-in stamina regions and preserves selected template and current edits");
            }

            var upgradeStore = new PortableStore(Path.Combine(root, "version-one"));
            using var versionOne = JsonDocument.Parse("""
                {"Fish":{"Backend":0,"Threshold":53,"Model":"user-fish.onnx"},
                 "Fishing":{"AutoFind":false,"Cast":false},
                 "SelectedFishingTemplate":"湖钓",
                 "Templates":{"builtinPresetVersion":1,
                   "templates":[{"name":"海钓","params":{}},{"name":"湖钓","params":{}}]}}
                """);
            upgradeStore.Write("config/settings.json", versionOne.RootElement);
            using (var upgraded = new WorkingSession(upgradeStore))
            {
                var saved = upgradeStore.Read<JsonElement>("config/settings.json");
                Check(upgraded.FishingTemplates.SequenceEqual(["海钓", "湖钓", "仅识别拉线（后台）"]) &&
                    upgraded.SelectedFishingTemplate == "湖钓" &&
                    upgraded.GetInference(InferenceTask.Detection) ==
                        new InferenceOptions(Backend.CPU, 53, "user-fish.onnx") &&
                    !upgraded.FishingOptions.AutoFind && !upgraded.FishingOptions.Cast &&
                    saved.GetProperty("Templates").GetProperty("builtinPresetVersion").GetInt32() == WorkingSession.BuiltinPresetVersion,
                    "version-one upgrade adds the new preset without restoring settings or changing selection");
            }

            var store = new PortableStore(root);
            store.Write("config/settings.json", new
            {
                Fish = new InferenceOptions(Backend.CPU, 53),
                Fishing = new FishingOptions { Cast = false }
            });
            using var legacy = JsonDocument.Parse("""
                {"templates":[{"name":"旧模板","params":{"conf_fish":68,"fish_wait":12,"custom_legacy_key":42}},
                {"name":"海钓","params":{"conf_fish":91}}]}
                """);
            store.Write("config/legacy-templates.json", legacy.RootElement);
            using (var session = new WorkingSession(store))
            {
                var vm = new WorkbenchViewModel(session);
                Check(session.FishingTemplates.SequenceEqual(["旧模板", "海钓", "湖钓", "仅识别拉线（后台）"]) &&
                    session.ReadFishingTemplate("海钓")?.Detection.Threshold == 91, "upgrade preserves a same-name user preset");
                Check(vm.SelectedFishingTemplate == "仅识别拉线（后台）" && vm.DetectionThreshold == 53 && !vm.AutoCast,
                    "upgrade selects a default comparison without applying it to existing settings");
                vm.SelectedFishingTemplate = "旧模板";
                Check(session.FishingOptions.Find.WaitSeconds == 12 && session.GetInference(InferenceTask.Detection).Threshold == 68 &&
                    vm.TemplateDifferences.Count == 0, "selecting a legacy template applies it and clears differences");
                vm.DetectionThreshold = 75;
                Check(vm.TemplateDifferences.Any(item =>
                        item.Page == "找鱼" && item.Name == "鱼（id0）" &&
                        item.Current == "75 %" && item.Template == "68 %"),
                    "manual edits are compared with the selected template and show their page");
                vm.DetectionThreshold = 68;
                string? promptInitial = null;
                vm.TemplateNamePrompt = initial =>
                {
                    promptInitial = initial;
                    return "新模板";
                };
                vm.SaveAsFishingTemplate.Execute(null);
                Check(promptInitial == "" && vm.SelectedFishingTemplate == "新模板" &&
                    vm.TemplateDifferences.Count == 0, "save as prompts for a name and snapshots current settings");
                session.SetInference(InferenceTask.LineSegmentation, new(Backend.DirectML, 73, "baixian_n_960.onnx"));
                Check(vm.TemplateDifferences.Any(item => item.Name == "寻路 · 推理设备"), "line route is compared independently");
                vm.SaveFishingTemplate.Execute(null);
                Check(vm.TemplateSaveStatus == "模板已保存" && vm.TemplateDifferences.Count == 0,
                    "saving current settings directly updates the selected template and shows a success status");
                vm.TemplateNamePrompt = initial =>
                {
                    promptInitial = initial;
                    return "改名后";
                };
                vm.RenameFishingTemplate.Execute(null);
                Check(promptInitial == "新模板" && vm.SelectedFishingTemplate == "改名后",
                    "rename prompts with the existing name and keeps the renamed template selected");
                vm.TemplateNamePrompt = initial =>
                {
                    promptInitial = initial;
                    return "旧模板";
                };
                vm.SaveAsFishingTemplate.Execute(null);
                Check(promptInitial == "" && vm.TemplateError == "已有同名模板。",
                    "duplicate save-as name is reported");
            }
            using var reopened = new WorkingSession(store);
            Check(reopened.ReadFishingTemplate("改名后")?.Line == new InferenceOptions(Backend.DirectML, 73, "baixian_n_960.onnx"),
                "overwritten template round-trips across restarts");
            var restoredVm = new WorkbenchViewModel(reopened);
            Check(restoredVm.SelectedFishingTemplate == "改名后", "the renamed selection persists");
            string? deletePromptTemplate = null;
            restoredVm.TemplateDeleteConfirmationPrompt = name =>
            {
                deletePromptTemplate = name;
                return false;
            };
            restoredVm.DeleteFishingTemplate.Execute(null);
            Check(deletePromptTemplate == "改名后" && reopened.FishingTemplates.Contains("改名后"),
                "canceling the delete dialog preserves the selected template");
            restoredVm.TemplateDeleteConfirmationPrompt = name =>
            {
                deletePromptTemplate = name;
                return true;
            };
            restoredVm.DeleteFishingTemplate.Execute(null);
            Check(deletePromptTemplate == "改名后" &&
                reopened.FishingTemplates.SequenceEqual(["旧模板", "海钓", "湖钓", "仅识别拉线（后台）"]),
                "confirmed delete removes only the selected template");
            Check(restoredVm.SelectedFishingTemplate == "仅识别拉线（后台）" &&
                reopened.GetInference(InferenceTask.LineSegmentation).Threshold == 73,
                "deleting the selected template selects a fallback and leaves current settings in place");
            reopened.DeleteFishingTemplate("湖钓");
            reopened.SetFishingOptions(reopened.FishingOptions with { AutoFind = false });
            using var afterDelete = new WorkingSession(store);
            Check(afterDelete.FishingTemplates.SequenceEqual(["旧模板", "海钓", "仅识别拉线（后台）"]) &&
                !afterDelete.FishingOptions.AutoFind,
                "deleted built-in template stays deleted and the find switch persists");
            var document = store.Read<JsonElement>("config/settings.json");
            Check(document.GetProperty("Templates").GetProperty("templates")[0].GetProperty("params")
                .GetProperty("custom_legacy_key").GetInt32() == 42, "unknown legacy values are retained");
            Console.WriteLine("PASS fishing template compare, create, overwrite, rename, delete and persistence");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static void TestRecordedFrames(string assets, string[] paths)
    {
        Check(paths.Length == 8, "recorded check expects three white-line frames followed by five red-line frames");
        using var line = new YoloModel(new YoloModelCatalog(assets).RequirePath(YoloModelKind.WhiteLine, null), false);
        // 录制帧按旧版扇区标定（45→180），显式固定，避免默认扇区变化导致回归失准。
        var options = new WhiteLineOptions(Arc: 135, ArcStart: 45);
        MovementKeys[] expected = [MovementKeys.Back | MovementKeys.Left, MovementKeys.Left, MovementKeys.Back | MovementKeys.Left];
        for (var index = 0; index < expected.Length; index++)
        {
            var sample = line.FindWhiteLine(ReadImage(paths[index]), 0.5f, options, options.OuterRadius);
            var result = new WhiteLinePatrol(options).Update(sample, TimeSpan.Zero, true, 40);
            Console.WriteLine($"White line {index + 1}: {result.Keys} ({sample?.Angle:F1})");
            Check(result.Keys == expected[index], $"legacy white-line movement in frame {index + 1}");
        }
        using var vision = new FishingVision(Path.Combine(assets, "templates"));
        for (var index = 0; index < 5; index++)
        {
            var result = vision.Observe(ReadImage(paths[index + 3]), FishingStage.Reel, null, null);
            Console.WriteLine($"Red line {index + 1}: {result.RedLine}");
            Check(result.RedLine == (index < 4), $"legacy red-line result in frame {index + 1}");
        }
        Console.WriteLine("PASS 8 recorded game frames agree with the legacy implementation");
    }

    private static CapturedFrame ReadImage(string path)
    {
        using var input = File.OpenRead(path);
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var image = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
        var stride = image.PixelWidth * 4;
        var pixels = new byte[stride * image.PixelHeight];
        image.CopyPixels(pixels, stride, 0);
        return new(1, image.PixelWidth, image.PixelHeight, pixels);
    }

    private static void TestSharedControls(MainWindow window, WorkbenchViewModel viewModel)
    {
        Button FindNav(string page) => FindVisual<Button>(window, button => Equals(button.CommandParameter, page))!;
        Border Marker(Button button) => (Border)button.Template.FindName("SelectionMark", button);
        var run = FindNav("Run");
        var settings = FindNav("Settings");
        var navButtons = new[] { run, FindNav("Debug"), FindNav("Fishing"), FindNav("Recognition"), settings };
        var navY = navButtons.Select(button => button.TranslatePoint(new Point(), window).Y).ToArray();
        var settingsBottom = navY[^1] + settings.ActualHeight;
        Check(navButtons.Select(button => button.Content?.ToString()).SequenceEqual(
                new[] { "运行", "日志", "钓鱼", "获取统计", "设置" }) &&
            Enumerable.Range(0, 3).All(index => navY[index] < navY[index + 1]) &&
            navY[4] > navY[3] && window.ActualHeight - settingsBottom < 70,
            "sidebar orders the main pages and anchors settings at the bottom");
        var moduleHeading = FindVisual<TextBlock>(window, text => text.Text == "模块")
            ?? throw new Exception("Sidebar module heading missing.");
        var headingY = moduleHeading.TranslatePoint(new Point(), window).Y;
        var gapAboveHeading = headingY - (navY[1] + navButtons[1].ActualHeight);
        var gapBetweenModules = navY[3] - (navY[2] + navButtons[2].ActualHeight);
        Check(gapAboveHeading > gapBetweenModules && headingY + moduleHeading.ActualHeight < navY[2],
            "sidebar separates Fishing and Get Statistics from the upper links with a module heading");
        Check(Marker(run).Visibility == Visibility.Visible && Marker(settings).Visibility == Visibility.Collapsed,
            "shared navigation template marks the current page");

        var pressSurface = (FrameworkElement)settings.Template.FindName("PressSurface", settings);
        double PressScale() => pressSurface.RenderTransform.Value.M11;
        var source = PresentationSource.FromVisual(settings)!;
        settings.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Space)
        {
            RoutedEvent = Keyboard.KeyDownEvent
        });
        if (SystemParameters.ClientAreaAnimation)
            Check(PumpUntil(() => Math.Abs(PressScale() - .96) < .001, 500), "sidebar presses to 96 percent");
        settings.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Space)
        {
            RoutedEvent = Keyboard.KeyUpEvent
        });
        if (SystemParameters.ClientAreaAnimation)
            Check(PumpUntil(() => PressScale() > 1.005, 500), "sidebar release briefly overshoots");
        Check(PumpUntil(() => Marker(settings).Visibility == Visibility.Visible &&
            Marker(run).Visibility == Visibility.Collapsed && PressScale() == 1, 1000),
            "keyboard activation navigates, transfers the current-page marker and settles the press visual");
        window.UpdateLayout();
        Check(viewModel.Page == "Settings" &&
            Marker(settings).Visibility == Visibility.Visible &&
            FindVisual<Button>(window, button => Equals(button.CommandParameter, "Controls")) is null &&
            FindVisual<TextBlock>(window, text => text.Text == "控件展示") is null,
            "settings remains in the sidebar while the controls showcase is absent");
        CheckBox FindCheck(string id) => FindVisual<CheckBox>(window, item => AutomationProperties.GetAutomationId(item) == id)!;
        TestSwitchInteraction(window, viewModel);
        TestTabTransitions(window, viewModel);
        viewModel.Navigate.Execute("Debug");
        viewModel.DebugTab = 1;
        window.UpdateLayout();
        var safeModeSwitch = FindCheck("SafeMode");
        Check(Equals(safeModeSwitch.Content, "安全模式") && safeModeSwitch.IsChecked == viewModel.SafeMode,
            "safe mode is a switch in log cleanup settings");
        var originalSafeMode = viewModel.SafeMode;
        safeModeSwitch.SetCurrentValue(ToggleButton.IsCheckedProperty, !originalSafeMode);
        Check(viewModel.SafeMode != originalSafeMode, "the log-settings switch updates safe mode");
        safeModeSwitch.SetCurrentValue(ToggleButton.IsCheckedProperty, originalSafeMode);
        viewModel.Navigate.Execute("Fishing");
        viewModel.FishingTab = 0;
        window.UpdateLayout();
        Check(FindVisual<ToggleSwitch>(window,
                item => AutomationProperties.GetAutomationId(item) == "PatrolTestSwitch") is null &&
            FindVisual<ToggleSwitch>(window, item => Equals(item.Content, "寻路")) is not null,
            "the standalone patrol test is removed while the pathfinding step remains");
        viewModel.Navigate.Execute("Run");
        window.UpdateLayout();
        Console.WriteLine("PASS shared navigation, live-page switch and tab feedback");
    }

    private static void TestSwitchInteraction(MainWindow window, WorkbenchViewModel viewModel)
    {
        (double X, double Scale) Knob(CheckBox toggle)
        {
            var knob = (Border)toggle.Template.FindName("PART_Knob", toggle);
            var transform = (TransformGroup)knob.RenderTransform;
            return (transform.Children[1].Value.OffsetX, transform.Children[0].Value.M11);
        }
        CheckBox[] FindSwitches()
        {
            window.UpdateLayout();
            var stepSwitches = FindVisual<StackPanel>(window,
                panel => AutomationProperties.GetAutomationId(panel) == "FishingTemplateSwitches")!;
            var switches = stepSwitches.Children.OfType<CheckBox>().ToArray();
            Check(switches.Length == 4, "fishing template has four step switches");
            return switches;
        }
        void CheckSteady(CheckBox[] switches, string context)
        {
            bool Moving() => switches.Any(toggle => Knob(toggle) != (toggle.IsChecked == true ? 20d : 0d, 1d));
            Check(!Moving() && !PumpUntil(Moving, 240), context);
        }
        void Activate(CheckBox toggle)
        {
            toggle.Focus();
            var source = PresentationSource.FromVisual(toggle)!;
            toggle.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Space)
                { RoutedEvent = Keyboard.KeyDownEvent });
            toggle.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Space)
                { RoutedEvent = Keyboard.KeyUpEvent });
        }

        var autoFind = viewModel.AutoFind;
        viewModel.Navigate.Execute("Run");
        window.UpdateLayout();
        viewModel.FishingTab = 0;
        viewModel.Navigate.Execute("Fishing");
        var switches = FindSwitches();
        CheckSteady(switches, "entering fishing from the sidebar shows existing step states without motion");

        var tabs = FindVisual<SlidingTabControl>(window)!;
        var otherTab = tabs.Items.OfType<TabItem>().Skip(1).First(tab => tab.IsEnabled);
        tabs.SetCurrentValue(Selector.SelectedItemProperty, otherTab);
        window.UpdateLayout();
        tabs.SetCurrentValue(Selector.SelectedIndexProperty, 0);
        switches = FindSwitches();
        CheckSteady(switches, "returning to the template tab shows existing step states without motion");

        viewModel.AutoFind = !autoFind;
        CheckSteady(switches, "a bound step state change positions the switch without motion");
        var findSwitch = switches.Single(toggle => Equals(toggle.Content, "找鱼"));
        Activate(findSwitch);
        Check(viewModel.AutoFind == autoFind, "keyboard activation updates only the selected switch's bound value");
        if (SystemParameters.ClientAreaAnimation)
            Check(PumpUntil(() => Knob(findSwitch).Scale > 1.03, 350),
                "direct keyboard activation still stretches the switch knob");
        CheckSteady(switches.Where(toggle => toggle != findSwitch).ToArray(),
            "other switches do not react to a direct switch activation");

        var toggleProvider = (IToggleProvider)new CheckBoxAutomationPeer(findSwitch).GetPattern(PatternInterface.Toggle);
        toggleProvider.Toggle();
        Check(viewModel.AutoFind == !autoFind, "accessible activation updates the switch");
        if (SystemParameters.ClientAreaAnimation)
            Check(PumpUntil(() => Knob(findSwitch).Scale > 1.03, 350),
                "accessible activation still stretches the switch knob");
        viewModel.AutoFind = autoFind;
        CheckSteady(switches, "a bound state change interrupts any in-progress switch motion");
        viewModel.Navigate.Execute("Run");
        window.UpdateLayout();
        Console.WriteLine("PASS switch motion only on direct activation");
    }

    private static void TestTabTransitions(MainWindow window, WorkbenchViewModel viewModel)
    {
        var animate = SystemParameters.ClientAreaAnimation;
        var accent = (SolidColorBrush)window.FindResource("Accent");
        var ink = (SolidColorBrush)window.FindResource("Ink");
        var soft = (SolidColorBrush)window.FindResource("Soft");
        T Part<T>(SlidingTabControl control, string name) where T : FrameworkElement =>
            (T)control.Template.FindName(name, control);
        SlidingTabControl FindTabs()
        {
            window.UpdateLayout();
            var tabs = FindVisual<SlidingTabControl>(window)!;
            Check(PumpUntil(() => tabs.IsLoaded && AtSelectedHeader(tabs), 500),
                "tab indicator starts at the selected header");
            return tabs;
        }
        Rect HeaderBounds(SlidingTabControl tabs, int index)
        {
            var header = (TabItem)tabs.Items[index];
            return header.TransformToAncestor(Part<Grid>(tabs, "PART_Rail")).TransformBounds(new Rect(header.RenderSize));
        }
        double IndicatorX(SlidingTabControl tabs) => Part<Border>(tabs, "PART_Indicator").RenderTransform.Value.OffsetX;
        bool AtSelectedHeader(SlidingTabControl tabs)
        {
            var indicator = Part<Border>(tabs, "PART_Indicator");
            var target = HeaderBounds(tabs, tabs.SelectedIndex);
            return indicator.IsVisible && Math.Abs(indicator.Width - target.Width) < .1 &&
                Math.Abs(indicator.Height - target.Height) < .1 && Math.Abs(IndicatorX(tabs) - target.X) < .1 &&
                Math.Abs(indicator.RenderTransform.Value.OffsetY - target.Y) < .1;
        }
        void Press(SlidingTabControl tabs, Key key)
        {
            var header = (TabItem)tabs.SelectedItem;
            header.Focus();
            header.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(header)!,
                Environment.TickCount, key) { RoutedEvent = Keyboard.KeyDownEvent });
            window.UpdateLayout();
        }
        void Select(SlidingTabControl tabs, int index)
        {
            var header = (TabItem)tabs.Items[index];
            header.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonDownEvent
            });
            window.UpdateLayout();
        }
        void CheckReady(SlidingTabControl tabs, int index)
        {
            var viewport = Part<Border>(tabs, "PART_Incoming");
            var outgoing = Part<Image>(tabs, "PART_Outgoing");
            var content = Part<ContentPresenter>(tabs, "PART_SelectedContentHost");
            Check(tabs.SelectedIndex == index && Equals(content.Content, ((TabItem)tabs.Items[index]).Content) &&
                outgoing.IsHitTestVisible == false && viewport.IsHitTestVisible,
                "the new tab and its live interactive content are selected immediately");
            var header = (TabItem)tabs.SelectedItem;
            var title = FindVisual<TextBlock>((Border)header.Template.FindName("Surface", header),
                text => Equals(text.Text, header.Header))!;
            Check(((SolidColorBrush)title.Foreground).Color == accent.Color && title.FontWeight == FontWeights.SemiBold &&
                ((SolidColorBrush)Part<Border>(tabs, "PART_Indicator").Background).Color == soft.Color,
                "the selected header text and sliding block use the theme colors");
        }
        void CheckMotion(SlidingTabControl tabs, int from, int to)
        {
            var incoming = Part<Border>(tabs, "PART_Incoming");
            var outgoing = Part<Image>(tabs, "PART_Outgoing");
            var sourceHasContent = ((TabItem)tabs.Items[from]).Content is not null;
            var left = HeaderBounds(tabs, Math.Min(from, to)).Left;
            var right = HeaderBounds(tabs, Math.Max(from, to)).Left;
            var direction = Math.Sign(to - from);
            if (animate)
            {
                Check(PumpUntil(() => IndicatorX(tabs) > left + .1 && IndicatorX(tabs) < right - .1 &&
                    (!sourceHasContent || direction * incoming.RenderTransform.Value.OffsetX > 0) &&
                    (!sourceHasContent || direction * outgoing.RenderTransform.Value.OffsetX < 0), 350),
                    "the indicator glides while the selected and departing content move in opposite directions");
                if (sourceHasContent)
                {
                    var snapshot = (BitmapSource)outgoing.Source;
                    var stride = snapshot.PixelWidth * 4;
                    var pixels = new byte[stride * snapshot.PixelHeight];
                    snapshot.CopyPixels(pixels, stride, 0);
                    Check(Enumerable.Range(0, pixels.Length / 4).Any(pixel => pixels[pixel * 4 + 3] != 0),
                        "the departing page remains visible during the transition");
                }
            }
            else
                Check(AtSelectedHeader(tabs) && incoming.RenderTransform.Value.IsIdentity && outgoing.Source is null,
                    "system reduced motion immediately places the highlight and new content");
        }
        void CheckSettled(SlidingTabControl tabs, int index)
        {
            Check(PumpUntil(() => AtSelectedHeader(tabs) && Part<Image>(tabs, "PART_Outgoing").Source is null &&
                Part<Border>(tabs, "PART_Incoming").RenderTransform.Value.IsIdentity &&
                Part<Border>(tabs, "PART_Incoming").Opacity == 1, 700),
                "the indicator and content settle on the final selection");
            CheckReady(tabs, index);
        }

        Check(viewModel.DebugTab == 0, "the log tab is selected by default");
        viewModel.Navigate.Execute("Debug");
        var debug = FindTabs();
        Check(debug.Items.OfType<TabItem>().Select(item => item.Header).SequenceEqual(new[] { "日志记录", "清理设置" }),
            "logs precede log settings in the page tabs");
        CheckSettled(debug, 0);
        Select(debug, 1);
        CheckReady(debug, 1);
        var logSettings = Part<ContentPresenter>(debug, "PART_SelectedContentHost");
        Check(FindVisual<ToggleSwitch>(logSettings,
                item => AutomationProperties.GetAutomationId(item) == "LogCleanupEnabled") is not null &&
            FindVisual<IntegerBox>(logSettings,
                item => AutomationProperties.GetName(item) == "日志保留天数") is not null &&
            FindVisual<Button>(logSettings,
                item => AutomationProperties.GetAutomationId(item) == "OpenLogDirectory") is { Command: var command } &&
            ReferenceEquals(command, viewModel.OpenLogDirectory) &&
            FindVisual<TextBlock>(logSettings, item => item.Text == viewModel.LogDirectory) is not null &&
            FindVisual<TextBlock>(logSettings, item => item.Text == viewModel.LogCleanupStatus) is not null,
            "log settings exposes retention days, cleanup policy and the log-folder command");
        CheckMotion(debug, 0, 1);
        CheckSettled(debug, 1);
        Check(viewModel.DebugTab == 1, "selecting the debug tab updates the page selection");
        Press(debug, Key.Home);
        CheckMotion(debug, 1, 0);
        Press(debug, Key.End);
        Press(debug, Key.Home);
        CheckSettled(debug, 0);

        var refillStamina = viewModel.RefillStamina;
        var width = window.Width;
        viewModel.RefillStamina = false;
        viewModel.FishingTab = 0;
        viewModel.Navigate.Execute("Fishing");
        var fishing = FindTabs();
        Check(fishing.Items.Count == 7 && !((TabItem)fishing.Items[5]).IsEnabled &&
            Equals(((TabItem)fishing.Items[6]).Header, "足迹领取"),
            "fishing retains all headers, disables stamina when turned off, and keeps footprint claim available");
        Press(fishing, Key.End);
        CheckReady(fishing, 6);
        CheckMotion(fishing, 0, 6);
        CheckSettled(fishing, 6);
        var fishingContent = Part<ContentPresenter>(fishing, "PART_SelectedContentHost");
        var fieldLabel = FindVisual<TextBlock>(fishingContent, text => text.Text == "每日时间");
        Check(fieldLabel is not null && ((SolidColorBrush)fieldLabel.Foreground).Color == ink.Color &&
            fieldLabel.FontWeight == FontWeights.Normal && fieldLabel.FontSize == window.FontSize &&
            Equals(fieldLabel.FontFamily, window.FontFamily),
            "selected tab header styling does not leak into fishing field labels");
        Check(viewModel.FishingTab == 6, "keyboard skips disabled stamina and reaches footprint claim");
        Press(fishing, Key.Home);
        CheckMotion(fishing, 6, 0);
        Select(fishing, 2);
        Select(fishing, 0);
        CheckSettled(fishing, 0);
        window.Width = window.MinWidth;
        window.UpdateLayout();
        CheckSettled(fishing, 0);
        Check(HeaderBounds(fishing, 6).Right <= Part<Grid>(fishing, "PART_Rail").ActualWidth + .1 &&
            HeaderBounds(fishing, 6).Top == HeaderBounds(fishing, 0).Top, "fishing tabs fit on one row at minimum width");
        Select(fishing, 4);
        CheckSettled(fishing, 4);
        window.Width = width;
        viewModel.RefillStamina = refillStamina;
        Select(fishing, 0);
        window.UpdateLayout();
        Console.WriteLine("PASS shared directional content and selection indicator on debug and fishing tabs");
    }

    private static bool PumpUntil(Func<bool> predicate, int milliseconds)
    {
        var watch = Stopwatch.StartNew();
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += (_, _) => frame.Continue = !predicate() && watch.ElapsedMilliseconds < milliseconds;
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
        return predicate();
    }

    private static void Check(bool condition, string test)
    {
        if (!condition)
            throw new InvalidOperationException(test);
    }

    private sealed class FakeCapture : IWindowCapture
    {
        private long sequence;
        public int CaptureCount { get; private set; }
        public int LastThreadId { get; private set; }
        public IReadOnlyList<WindowIdentity> ListWindows() => [];
        public CaptureResult Capture(WindowIdentity target)
        {
            CaptureCount++;
            LastThreadId = Environment.CurrentManagedThreadId;
            var width = target.Title == "first" ? 1 : 2;
            return new(new CapturedFrame(++sequence, width, 1, new byte[width * 4]), null);
        }
    }

    private sealed class BlockingCapture : IWindowCapture
    {
        private int first = 1;
        private long sequence;
        public ManualResetEventSlim FirstCaptureStarted { get; } = new();
        public ManualResetEventSlim ReleaseFirstCapture { get; } = new();
        public ManualResetEventSlim SecondCaptureStarted { get; } = new();
        public ManualResetEventSlim ReleaseSecondCapture { get; } = new();
        public IReadOnlyList<WindowIdentity> ListWindows() => [];
        public CaptureResult Capture(WindowIdentity target)
        {
            if (target.Title == "first" && Interlocked.Exchange(ref first, 0) == 1)
            {
                FirstCaptureStarted.Set();
                ReleaseFirstCapture.Wait();
            }
            else if (target.Title == "second")
            {
                SecondCaptureStarted.Set();
                ReleaseSecondCapture.Wait();
            }
            var width = target.Title == "first" ? 1 : 2;
            return new(new CapturedFrame(Interlocked.Increment(ref sequence), width, 1, new byte[width * 4]), null);
        }
    }

    private sealed class StallingCapture : IWindowCapture
    {
        private int count;
        public ManualResetEventSlim SecondCaptureStarted { get; } = new();
        public ManualResetEventSlim ReleaseSecondCapture { get; } = new();
        public IReadOnlyList<WindowIdentity> ListWindows() => [];
        public CaptureResult Capture(WindowIdentity target)
        {
            if (Interlocked.Increment(ref count) > 1)
            {
                SecondCaptureStarted.Set();
                ReleaseSecondCapture.Wait();
            }
            return new(new CapturedFrame(count, 1, 1, new byte[4]), null);
        }
    }
}
