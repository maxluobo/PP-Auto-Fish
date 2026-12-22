using System.Windows;
using System.Windows.Threading;
using XXB.Desktop.Session;
using XXB.Desktop.Views;

namespace XXB.Desktop.ViewModels;

internal sealed partial class WorkbenchViewModel
{
    private const string RunningStatusOverlayLayerKey = "running-status";
    private readonly DispatcherTimer runningStatusOverlayTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(250)
    };
    private readonly RunningStatusOverlayView runningStatusOverlayView = new();
    private readonly RunningStatusOverlayView runningStatusOverlayInteractiveView = new(isInteractiveLayer: true);
    private readonly DispatcherTimer danceTimelineOverlayTimer = new(DispatcherPriority.Render)
    {
        Interval = TimeSpan.FromMilliseconds(1000d / 60)
    };
    private RunningStatusOverlayIdleState? idleRunningStatusOverlay;
    private HouseFamilyRunningOverlayState? houseFamilyRunningOverlay;
    private long? lastRunningStatusOverlaySequence;
    private DanceTimelineOverlayWindow? danceTimelineOverlayWindow;
    private object? currentRunningStatusOverlayState;
    private bool floatingOverlayDisposed;
    private UiCommand? resetRunningOverlayAppearance;
    private UiCommand? resetDanceOverlayAppearance;

    public IReadOnlyList<OverlayColorChoice> RunningOverlayBackgroundColors { get; } =
    [
        new("warm", "暖白", "#E6FFFAF0"),
        new("charcoal", "炭灰", "#E6282926"),
        new("moss", "苔绿", "#E62F3C34"),
        new("blue", "雾蓝", "#E633414A"),
        new("light", "浅灰", "#E6F2F2EE")
    ];

    public IReadOnlyList<OverlayColorChoice> RunningOverlayTextColors { get; } =
    [
        new("warm", "暖棕", "#FF4A3F35"),
        new("white", "柔白", "#FFFFF8EC"),
        new("soft", "浅灰", "#FFE7E5DE"),
        new("green", "浅绿", "#FFDCE8DC")
    ];

    public IReadOnlyList<OverlayColorChoice> RunningOverlayBorderColors { get; } =
    [
        new("white", "柔白", "#FFFFFFFF"),
        new("referenceDark", "参考深灰", "#FF42403D"),
        new("warm", "暖灰", "#FFD6CBB9"),
        new("moss", "灰绿", "#FF829184")
    ];

    public IReadOnlyList<OverlayColorChoice> DanceOverlayProgressColors { get; } =
    [
        new("green", "浅绿", "#FF479B70"),
        new("blue", "雾蓝", "#FF668FC7"),
        new("pink", "粉红", "#FFD487A8"),
        new("orange", "暖橙", "#FFD89A55")
    ];

    public IReadOnlyList<string> RunningOverlayAnchorChoices { get; } =
        ["左下", "底部居中", "右下", "左上", "顶部居中", "右上"];

    public RunningOverlayOptions RunningOverlayAppearance => session.RunningOverlayAppearance;
    public double RunningOverlayOpacityRatio => RunningOverlayAppearance.OpacityPercent / 100d;
    public double RunningOverlayScaleRatio => RunningOverlayAppearance.ScalePercent / 100d;
    public Thickness RunningOverlayBorderThickness => new(RunningOverlayAppearance.BorderWidth);
    public string RunningOverlayBackgroundColor => RunningOverlayAppearance.BackgroundColorKey switch
    {
        "charcoal" => "#FF282926",
        "moss" => "#FF2F3C34",
        "blue" => "#FF33414A",
        "light" => "#FFF2F2EE",
        _ => "#FFFFFAF0"
    };
    public string RunningOverlayTextColor => RunningOverlayAppearance.TextColorKey switch
    {
        "white" => "#FFFFF8EC",
        "soft" => "#FFE7E5DE",
        "green" => "#FFDCE8DC",
        _ => "#FF4A3F35"
    };
    public string RunningOverlayBorderColor
    {
        get
        {
            var alpha = Math.Min(255, RunningOverlayAppearance.OpacityPercent * 255 / 100 + 25);
            var rgb = RunningOverlayAppearance.BorderColorKey switch
            {
                "referenceDark" => "42403D",
                "warm" => "D6CBB9",
                "moss" => "829184",
                _ => "FFFFFF"
            };
            return $"#{alpha:X2}{rgb}";
        }
    }

    public int RunningOverlayOpacity
    {
        get => RunningOverlayAppearance.OpacityPercent;
        set => UpdateRunningOverlayAppearance(options => options with { OpacityPercent = value });
    }

    public int RunningOverlayHoverOpacity
    {
        get => RunningOverlayAppearance.HoverOpacityPercent;
        set => UpdateRunningOverlayAppearance(options => options with { HoverOpacityPercent = value });
    }

    public int RunningOverlayFontSize
    {
        get => RunningOverlayAppearance.FontSize;
        set => UpdateRunningOverlayAppearance(options => options with { FontSize = value });
    }

    public int RunningOverlayBorderWidth
    {
        get => RunningOverlayAppearance.BorderWidth;
        set => UpdateRunningOverlayAppearance(options => options with { BorderWidth = value });
    }

    public string RunningOverlayBorderColorKey
    {
        get => RunningOverlayAppearance.BorderColorKey;
        set => UpdateRunningOverlayAppearance(options => options with { BorderColorKey = value });
    }

    public string RunningOverlayBackgroundColorKey
    {
        get => RunningOverlayAppearance.BackgroundColorKey;
        set => UpdateRunningOverlayAppearance(options => options with { BackgroundColorKey = value });
    }

    public string RunningOverlayTextColorKey
    {
        get => RunningOverlayAppearance.TextColorKey;
        set => UpdateRunningOverlayAppearance(options => options with { TextColorKey = value });
    }

    public int RunningOverlayScale
    {
        get => RunningOverlayAppearance.ScalePercent;
        set => UpdateRunningOverlayAppearance(options => options with { ScalePercent = value });
    }

    public int RunningOverlayAnchorIndex
    {
        get => (int)RunningOverlayAppearance.Anchor;
        set
        {
            if (Enum.IsDefined(typeof(RunningOverlayAnchor), value))
                UpdateRunningOverlayAppearance(options => options with { Anchor = (RunningOverlayAnchor)value });
        }
    }

    public int RunningOverlayOffsetX
    {
        get => RunningOverlayAppearance.OffsetX;
        set => UpdateRunningOverlayAppearance(options => options with { OffsetX = value });
    }

    public int RunningOverlayOffsetY
    {
        get => RunningOverlayAppearance.OffsetY;
        set => UpdateRunningOverlayAppearance(options => options with { OffsetY = value });
    }

    public bool RunningOverlayShowWhenIdle
    {
        get => RunningOverlayAppearance.ShowWhenIdle;
        set => UpdateRunningOverlayAppearance(options => options with { ShowWhenIdle = value });
    }

    public bool RunningOverlayAnimateTransitions
    {
        get => RunningOverlayAppearance.AnimateTransitions;
        set => UpdateRunningOverlayAppearance(options => options with { AnimateTransitions = value });
    }

    public UiCommand ResetRunningOverlayAppearance =>
        resetRunningOverlayAppearance ??= new UiCommand(_ =>
            UpdateRunningOverlayAppearance(_ => RunningOverlayOptions.Default));

    public bool DanceOverlayEnabled
    {
        get => session.DanceOverlayEnabled;
        set
        {
            session.SetDanceOverlayEnabled(value);
            UpdateDanceTimelineOverlay();
            PropertyChanged?.Invoke(this,
                new System.ComponentModel.PropertyChangedEventArgs(nameof(DanceOverlayEnabled)));
        }
    }

    public bool DanceAutoKeyEnabled
    {
        get => session.DanceAutoKeyEnabled;
        set
        {
            session.SetDanceAutoKeyEnabled(value);
            PropertyChanged?.Invoke(this,
                new System.ComponentModel.PropertyChangedEventArgs(nameof(DanceAutoKeyEnabled)));
        }
    }

    public int DancePlaybackOffsetMilliseconds
    {
        get => session.DancePlaybackOffsetMilliseconds;
        set
        {
            session.SetDancePlaybackOffsetMilliseconds(value);
            PropertyChanged?.Invoke(this,
                new System.ComponentModel.PropertyChangedEventArgs(nameof(DancePlaybackOffsetMilliseconds)));
        }
    }

    public int DanceKeyPressMilliseconds
    {
        get => session.DanceKeyPressMilliseconds;
        set => session.SetDanceKeyPressMilliseconds(value);
    }

    public int DanceKeyReleaseMilliseconds
    {
        get => session.DanceKeyReleaseMilliseconds;
        set => session.SetDanceKeyReleaseMilliseconds(value);
    }

    public DanceOverlayOptions DanceOverlayAppearance => session.DanceOverlayAppearance;
    public int DanceOverlayOpacity
    {
        get => DanceOverlayAppearance.OpacityPercent;
        set => UpdateDanceOverlayAppearance(options => options with { OpacityPercent = value });
    }

    public int DanceOverlayBorderWidth
    {
        get => DanceOverlayAppearance.BorderWidth;
        set => UpdateDanceOverlayAppearance(options => options with { BorderWidth = value });
    }

    public int DanceOverlayScale
    {
        get => DanceOverlayAppearance.ScalePercent;
        set => UpdateDanceOverlayAppearance(options => options with { ScalePercent = value });
    }

    public string DanceOverlayBackgroundColorKey
    {
        get => DanceOverlayAppearance.BackgroundColorKey;
        set => UpdateDanceOverlayAppearance(options => options with { BackgroundColorKey = value });
    }

    public string DanceOverlayArrowColorKey
    {
        get => DanceOverlayAppearance.ArrowColorKey;
        set => UpdateDanceOverlayAppearance(options => options with { ArrowColorKey = value });
    }

    public string DanceOverlayProgressColorKey
    {
        get => DanceOverlayAppearance.ProgressColorKey;
        set => UpdateDanceOverlayAppearance(options => options with { ProgressColorKey = value });
    }

    public string DanceOverlayBorderColorKey
    {
        get => DanceOverlayAppearance.BorderColorKey;
        set => UpdateDanceOverlayAppearance(options => options with { BorderColorKey = value });
    }

    public UiCommand ResetDanceOverlayAppearance =>
        resetDanceOverlayAppearance ??= new UiCommand(_ =>
            UpdateDanceOverlayAppearance(_ => DanceOverlayOptions.Default));

    private void UpdateDanceOverlayAppearance(Func<DanceOverlayOptions, DanceOverlayOptions> update)
    {
        session.SetDanceOverlayAppearance(update(DanceOverlayAppearance));
        foreach (var propertyName in new[]
                 {
                     nameof(DanceOverlayAppearance),
                     nameof(DanceOverlayOpacity),
                     nameof(DanceOverlayBorderWidth),
                     nameof(DanceOverlayScale),
                     nameof(DanceOverlayBackgroundColorKey),
                     nameof(DanceOverlayArrowColorKey),
                     nameof(DanceOverlayProgressColorKey),
                     nameof(DanceOverlayBorderColorKey)
                 })
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(propertyName));

        UpdateDanceTimelineOverlay();
    }

    private void UpdateRunningOverlayAppearance(Func<RunningOverlayOptions, RunningOverlayOptions> update)
    {
        session.SetRunningOverlayAppearance(update(RunningOverlayAppearance));
        foreach (var propertyName in new[]
                 {
                     nameof(RunningOverlayAppearance),
                     nameof(RunningOverlayOpacityRatio),
                     nameof(RunningOverlayScaleRatio),
                     nameof(RunningOverlayBorderThickness),
                     nameof(RunningOverlayBackgroundColor),
                     nameof(RunningOverlayTextColor),
                     nameof(RunningOverlayBorderColor),
                     nameof(RunningOverlayOpacity),
                     nameof(RunningOverlayHoverOpacity),
                     nameof(RunningOverlayFontSize),
                     nameof(RunningOverlayBorderWidth),
                     nameof(RunningOverlayBorderColorKey),
                     nameof(RunningOverlayBackgroundColorKey),
                     nameof(RunningOverlayTextColorKey),
                     nameof(RunningOverlayScale),
                     nameof(RunningOverlayAnchorIndex),
                     nameof(RunningOverlayOffsetX),
                     nameof(RunningOverlayOffsetY),
                     nameof(RunningOverlayShowWhenIdle),
                     nameof(RunningOverlayAnimateTransitions)
                 })
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(propertyName));

        UpdateRunningStatusOverlay();
    }

    private void InitializeRunningStatusOverlay()
    {
        runningStatusOverlayView.HouseFamilyTransferCommand = StartHouseFamilyAutomationForEntry;
        runningStatusOverlayInteractiveView.HouseFamilyTransferCommand = StartHouseFamilyAutomationForEntry;
        runningStatusOverlayInteractiveView.HoverStateChanged = runningStatusOverlayView.SetHoverState;
        idleRunningStatusOverlay = new RunningStatusOverlayIdleState(VisibleModules, session.HouseFamilyEntries);
        houseFamilyRunningOverlay = new HouseFamilyRunningOverlayState();
        runningStatusOverlayTimer.Tick += OnRunningStatusOverlayTick;
        danceTimelineOverlayTimer.Tick += OnDanceTimelineOverlayTick;
        UpdateRunningStatusOverlay();
    }

    private void UpdateRunningStatusOverlay()
    {
        if (floatingOverlayDisposed)
            return;

        UpdateDanceTimelineOverlay();
        var activeModule = Fishing.IsRunning ? Fishing
            : Wood.IsRunning ? Wood
            : Cooking.IsRunning ? Cooking
            : null;
        var familyAutomationRunning = session.HouseFamilyAutomationRunning;
        houseFamilyRunningOverlay?.Refresh(familyAutomationRunning, HouseFamilyAutomationStatus);
        idleRunningStatusOverlay?.Refresh(
            session.RunningOverlayAppearance.ShowWhenIdle,
            session.HouseFamilyEntries);
        runningStatusOverlayView.SetCapsuleStatus(familyAutomationRunning ? houseFamilyRunningOverlay : null);
        runningStatusOverlayInteractiveView.SetCapsuleStatus(familyAutomationRunning ? houseFamilyRunningOverlay : null);
        var showRunningOverlay = session.RunningStatusOverlayEnabled &&
                                 (activeModule is not null ||
                                  familyAutomationRunning ||
                                  session.RunningOverlayAppearance.ShowWhenIdle);
        if (showRunningOverlay)
        {
            runningStatusOverlayView.Appearance = session.RunningOverlayAppearance;
            runningStatusOverlayInteractiveView.Appearance = session.RunningOverlayAppearance;
            object overlayState = (object?)activeModule ?? idleRunningStatusOverlay!;
            if (!ReferenceEquals(currentRunningStatusOverlayState, overlayState))
            {
                currentRunningStatusOverlayState = overlayState;
                runningStatusOverlayView.TransitionToState(overlayState);
                runningStatusOverlayInteractiveView.TransitionToState(overlayState);
            }
        }
        else
        {
            lastRunningStatusOverlaySequence = null;
            FloatingOverlay.RemoveLayer(RunningStatusOverlayLayerKey);
        }

        if (showRunningOverlay)
        {
            if (!runningStatusOverlayTimer.IsEnabled)
                runningStatusOverlayTimer.Start();
            RefreshRunningStatusOverlayFrame();
        }
        else
        {
            runningStatusOverlayTimer.Stop();
        }
    }

    private void OnRunningStatusOverlayTick(object? sender, EventArgs e)
    {
        RefreshRunningStatusOverlayFrame();
    }

    private void OnDanceTimelineOverlayTick(object? sender, EventArgs e) =>
        UpdateDanceTimelineOverlay();

    private void UpdateDanceTimelineOverlay()
    {
        if (floatingOverlayDisposed)
            return;

        if (Dance.IsRunning && session.DanceOverlayEnabled)
            danceTimelineOverlayTimer.Start();
        else
            danceTimelineOverlayTimer.Stop();

        if (!Dance.IsRunning || !session.DanceOverlayEnabled || session.DanceTimeline is not { } timeline ||
            session.LatestCapturedFrame is not { } frame)
        {
            danceTimelineOverlayWindow?.HideTimeline();
            return;
        }

        danceTimelineOverlayWindow ??= new DanceTimelineOverlayWindow();
        danceTimelineOverlayWindow.ShowFor(frame, timeline, session.DanceOverlayAppearance);
    }

    private void RefreshRunningStatusOverlayFrame()
    {
        var hasActiveModule = Fishing.IsRunning || Wood.IsRunning || Cooking.IsRunning;
        var familyAutomationRunning = session.HouseFamilyAutomationRunning;
        if (!session.RunningStatusOverlayEnabled ||
            !session.RunningOverlayAppearance.ShowWhenIdle &&
            !hasActiveModule && !familyAutomationRunning)
        {
            FloatingOverlay.RemoveLayer(RunningStatusOverlayLayerKey);
            return;
        }

        if (!hasActiveModule && !familyAutomationRunning)
        {
            lastRunningStatusOverlaySequence = null;
            if (session.FloatingOverlayTarget is { } target)
            {
                FloatingOverlay.SetLayer(
                    RunningStatusOverlayLayerKey,
                    target,
                    runningStatusOverlayView,
                    runningStatusOverlayInteractiveView);
            }
            else
            {
                FloatingOverlay.RemoveLayer(RunningStatusOverlayLayerKey);
            }
            return;
        }

        if (session.LatestCapturedFrame is not { } frame ||
            lastRunningStatusOverlaySequence == frame.Sequence)
            return;

        lastRunningStatusOverlaySequence = frame.Sequence;
        FloatingOverlay.SetLayer(
            RunningStatusOverlayLayerKey,
            frame,
            runningStatusOverlayView,
            runningStatusOverlayInteractiveView);
    }

    internal void DisposeFloatingOverlay()
    {
        if (floatingOverlayDisposed)
            return;

        floatingOverlayDisposed = true;
        runningStatusOverlayTimer.Stop();
        runningStatusOverlayTimer.Tick -= OnRunningStatusOverlayTick;
        danceTimelineOverlayTimer.Stop();
        danceTimelineOverlayTimer.Tick -= OnDanceTimelineOverlayTick;
        danceTimelineOverlayWindow?.Close();
        danceTimelineOverlayWindow = null;
        FloatingOverlay.RemoveLayer(RunningStatusOverlayLayerKey);
        FloatingOverlay.Dispose();
    }

    private sealed class RunningStatusOverlayIdleState(
        IReadOnlyList<ModuleRow> modules,
        IReadOnlyList<HouseFamilyTransferEntry> houseFamilyEntries) :
        System.ComponentModel.INotifyPropertyChanged
    {
        private bool showDetails = true;
        private IReadOnlyList<HouseFamilyTransferEntry> currentHouseFamilyEntries = houseFamilyEntries;

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        public bool IsRunning => false;
        public bool HasOverlayDetails => showDetails;
        public bool ShowIdleHotkeyList => true;
        public IReadOnlyList<ModuleRow> IdleOverlayModules => modules;
        public IReadOnlyList<HouseFamilyTransferEntry> IdleOverlayHouseFamilyEntries => currentHouseFamilyEntries;
        public string OverlayTitle => "无运行模块";
        public string OverlayHotkeyLabel => string.Empty;
        public string FishingEnabledSteps => string.Empty;
        public string FishingOverlaySummary => string.Empty;
        public bool ShowFishingOverlayDetails => false;
        public bool ShowRecognitionOverlayDetails => false;
        public bool RecognitionEnabled => false;
        public string RecognitionRunRuntime => string.Empty;
        public int RecognitionRunTotalCount => 0;
        public bool ShowWoodOverlayDetails => false;
        public string CurrentWoodPosition => string.Empty;
        public string WoodCompletionSummary => string.Empty;
        public bool ShowCookingOverlayDetails => false;
        public string CookingBatchSummary => string.Empty;
        public bool ShowOverlayPhase => false;
        public string OverlayPhase => string.Empty;
        public string OverlayFishCount => string.Empty;

        public void Refresh(
            bool detailsVisible,
            IReadOnlyList<HouseFamilyTransferEntry> entries)
        {
            if (showDetails == detailsVisible && ReferenceEquals(currentHouseFamilyEntries, entries))
                return;

            showDetails = detailsVisible;
            currentHouseFamilyEntries = entries;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(null));
        }
    }

    private sealed class HouseFamilyRunningOverlayState
        : System.ComponentModel.INotifyPropertyChanged
    {
        private bool isRunning;
        private string overlayPhase = string.Empty;

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        public bool IsRunning => isRunning;
        public string OverlayTitle => "传送点";
        public bool ShowOverlayPhase => isRunning && !string.IsNullOrWhiteSpace(overlayPhase);
        public string OverlayPhase => overlayPhase;

        public void Refresh(bool running, string phase)
        {
            if (isRunning == running && overlayPhase == phase)
                return;

            isRunning = running;
            overlayPhase = phase;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(null));
        }
    }

}

internal sealed record OverlayColorChoice(string Key, string Name, string Swatch);
