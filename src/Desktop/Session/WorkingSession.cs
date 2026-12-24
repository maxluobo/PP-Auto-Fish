using System.IO;
using System.Diagnostics;
using System.Text.Json;
using System.Windows.Threading;
using XXB.Core.Abstractions;
using XXB.Core.CreatureOcr;
using XXB.Core.Cooking;
using XXB.Core.Fishing;
using XXB.Core.Runtime;
using XXB.Core.Woodcutting;
using XXB.Windows.Capture;
using XXB.Windows.Ocr;
using XXB.Windows.Inference;
using XXB.Windows.Storage;
using XXB.Desktop;
using XXB.Desktop.Themes;

namespace XXB.Desktop.Session;

internal sealed partial class WorkingSession : IWorkbenchSession, IDisposable
{
    private static readonly WindowTarget Default = new("default", "默认游戏窗口");
    private static readonly WindowRegion DefaultOcrRegion = new(115, 606, 114, 36);
    private const string SettingsFile = "config/settings.json";
    private const string CountsFile = "stats/creatures.json";
    private const string CatalogFile = "config/creature-catalog.json";
    private const string RecognitionRunHistoryFile = "stats/recognition-runs.json";
    private readonly PrintWindowCapture windows = new();
    private readonly SharedCapture capture;
    private readonly PortableStore store;
    private readonly Dispatcher uiDispatcher;
    private readonly DispatcherTimer timer;
    private StaminaScanWorker? staminaWorker;
    private HouseFamilyAutomationWorker? houseFamilyAutomationWorker;
    private TaskCompletionSource? houseFamilyAutomationCompletion;
    private string houseFamilyAutomationStatus = "待启动";
    /// <summary>体力线程当前使用的轮询间隔（秒）；参数变化时据此重建线程。</summary>
    private int staminaIntervalSeconds;
    /// <summary>最近一次检测到体力耗尽的时间戳（Stopwatch）。寻路时据此短暂停掉右下角 Tab 采样。</summary>
    private long staminaEmptyAt;
    private readonly object logsLock = new();
    private readonly object logWriteLock = new();
    private readonly List<LogEntry> logs = [];
    private readonly Dictionary<WindowTarget, WindowIdentity> identities = [];
    private readonly Dictionary<ModuleId, SessionRun> running = [];
    private readonly Dictionary<ModuleId, string> phases = [];
    private Settings settings = Settings.Default;
    private Dictionary<string, int> totals = [];
    private IReadOnlyList<FishingTemplateEntry> templates = [];
    private Dictionary<string, int> sessionCounts = [];
    private IReadOnlyDictionary<string, string> shimmerScreenshotPaths =
        new Dictionary<string, string>(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, string> recognitionRunShimmerScreenshotPaths =
        new Dictionary<string, string>(StringComparer.Ordinal);
    private string? latestRecognizedFish;
    /// <summary>本次运行（识别统计模块一次启停）的计数，模块启动时清零。</summary>
    private Dictionary<string, int> runCounts = [];
    private int recognitionRunShimmerCount;
    /// <summary>本次钓鱼运行已钓获数量（收线正常结束计 1 条），启动时清零。</summary>
    private int fishingCaughtCount;
    /// <summary>按运行次数保存的获取识别统计历史，启动时从本地载入。</summary>
    private readonly List<RecognitionRunRecord> recognitionRunHistory = [];
    /// <summary>当前获取识别运行的开始时间；结束时据此生成运行记录。</summary>
    private DateTime recognitionRunStartedAt = DateTime.Now;
    private int currentWoodRow;
    private int currentWoodTree;
    private int completedWoodTreeCount;
    private long plannedWoodTreeCount;
    private int cookingBatchCount;
    private IReadOnlyList<CatalogEntry>? verifiedCatalog;
    private string? captureIssue;
    private bool logWriteFailed;
    private bool logDiskWritesStopped;
    private bool disposed;
    private long logSequence;

    public WorkingSession(PortableStore? storage = null, YoloModelCatalog? modelCatalog = null)
    {
        uiDispatcher = Dispatcher.CurrentDispatcher;
        store = storage ?? PortableStore.ForApplication();
        recognitionRunHistory.AddRange(store.Read<List<RecognitionRunRecord>>(RecognitionRunHistoryFile) ?? []);
        ModelCatalog = modelCatalog ?? new YoloModelCatalog(Path.Combine(AppContext.BaseDirectory, "assets"),
            Path.Combine(store.DataDirectory, "models"));
        timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        timer.Tick += (_, _) =>
        {
            MonitorCapture();
        };
        try
        {
            var document = store.Read<JsonElement>(SettingsFile);
            settings = document.ValueKind == JsonValueKind.Object ? document.Deserialize<Settings>() ?? Settings.Default : Settings.Default;
            RestoreWoodSettings(document);
            var migrateSettings = false;
            var fishing = document.ValueKind == JsonValueKind.Object && document.TryGetProperty("Fishing", out var values) &&
                values.ValueKind == JsonValueKind.Object
                ? FishingRegionMigration.Restore(settings.Fishing ?? new(), values, out migrateSettings)
                : settings.Fishing;
            if (fishing is { BiteCaptureIntervalMilliseconds: PreviousDefaultBiteCaptureIntervalMilliseconds } oldDefault)
            {
                fishing = oldDefault with
                {
                    BiteCaptureIntervalMilliseconds = FishingOptions.DefaultBiteCaptureIntervalMilliseconds
                };
                migrateSettings = true;
            }
            if (fishing?.ReelVision is { } oldReel &&
                oldReel.MonthCardRegion.Normalize() == PreviousDefaultMonthCardRegion)
            {
                fishing = fishing with
                {
                    ReelVision = oldReel with { MonthCardRegion = new ReelVisionOptions().MonthCardRegion }
                };
                migrateSettings = true;
            }
            if (fishing?.WhiteLine is { RadiusGrowth: PreviousDefaultWhiteLineRadiusGrowth } oldGrowth)
            {
                fishing = fishing with
                {
                    WhiteLine = oldGrowth with { RadiusGrowth = new WhiteLineOptions().RadiusGrowth }
                };
                migrateSettings = true;
            }
            if (fishing?.Coastline is { DockBack: 0.5, DockRight: 0.7, DockForward: 1.3 } oldDock)
            {
                var dock = new CoastlineOptions();
                fishing = fishing with
                {
                    Coastline = oldDock with
                    {
                        DockBack = dock.DockBack,
                        DockRight = dock.DockRight,
                        DockForward = dock.DockForward
                    }
                };
                migrateSettings = true;
            }
            if (fishing?.CastMotion is { Arrival: PreviousDefaultCastArrival } oldCast)
            {
                fishing = fishing with
                {
                    CastMotion = oldCast with { Arrival = FishingOptions.DefaultCastArrival }
                };
                migrateSettings = true;
            }
            if (fishing is { ForwardMilliseconds: PreviousDefaultForwardMilliseconds } oldForward)
            {
                fishing = oldForward with { ForwardMilliseconds = FishingOptions.DefaultForwardMilliseconds };
                migrateSettings = true;
            }
            // 抛竿等圈超时从 1.0s 缩到 0.7s：只替换仍是旧默认值的配置，用户手动调过的不动。
            if (fishing is { FloatTimeout: PreviousDefaultFloatTimeout } oldFloatTimeout)
            {
                fishing = oldFloatTimeout with { FloatTimeout = FishingOptions.DefaultFloatTimeout };
                migrateSettings = true;
            }
            if (fishing is { LineTurn: 120 } oldTurn)
            {
                fishing = oldTurn with { LineTurn = 150 };
                migrateSettings = true;
            }
            if (fishing?.WhiteLine is { TurnDecayPercent: 60 } oldDecay)
            {
                fishing = fishing with { WhiteLine = fishing.WhiteLine with { TurnDecayPercent = 4 } };
                migrateSettings = true;
            }
            // 居中区间回到 40~60：之前按 45~55 迁移过的再改回来，用户手动调过的不动。
            if (fishing is { LeftEnd: 45, RightStart: 55 } oldCenter)
            {
                fishing = oldCenter with { LeftEnd = 40, RightStart = 60 };
                migrateSettings = true;
            }
            // 两个新默认值只替换“仍等于旧默认值”的项，用户手动调过的不动。
            if (fishing?.Find is { SightingHitPercent: PreviousDefaultSightingHitPercent } oldSighting)
            {
                fishing = fishing with
                {
                    Find = oldSighting with { SightingHitPercent = FindFishOptions.DefaultSightingHitPercent }
                };
                migrateSettings = true;
            }
            if (fishing?.Find is { } oldFind && oldFind.PatrolRegion.Normalize() == PreviousDefaultPatrolFindRegion)
            {
                fishing = fishing with { Find = oldFind with { PatrolRegion = new FindFishOptions().PatrolRegion } };
                migrateSettings = true;
            }
            if (fishing?.Coastline is { MouseStepMilliseconds: PreviousDefaultMouseStepMilliseconds } oldCoast)
            {
                fishing = fishing with
                {
                    Coastline = oldCoast with { MouseStepMilliseconds = new CoastlineOptions().MouseStepMilliseconds }
                };
                migrateSettings = true;
            }
            var houseFamilyEntries = new List<HouseFamilyTransferEntry>();
            var houseFamilyEntryIds = new HashSet<Guid>();
            if (settings.HouseFamilyEntries is { Count: > 0 } savedHouseFamilyEntries)
            {
                foreach (var savedEntry in savedHouseFamilyEntries)
                {
                    if (savedEntry is null)
                    {
                        migrateSettings = true;
                        continue;
                    }

                    var entryId = savedEntry.Id;
                    if (entryId == Guid.Empty || !houseFamilyEntryIds.Add(entryId))
                    {
                        entryId = Guid.NewGuid();
                        houseFamilyEntryIds.Add(entryId);
                        migrateSettings = true;
                    }

                    var normalizedEntry = new HouseFamilyTransferEntry(
                        entryId,
                        HouseFamilyAutomationCatalog.NormalizeTarget(savedEntry.Family),
                        savedEntry.Note ?? string.Empty,
                        savedEntry.Hotkey);
                    if (normalizedEntry != savedEntry)
                        migrateSettings = true;
                    houseFamilyEntries.Add(normalizedEntry);
                }
            }
            else
            {
                migrateSettings = true;
            }

            if (houseFamilyEntries.Count == 0)
                houseFamilyEntries.Add(new(
                    HouseFamilyTransferEntry.LegacyDefaultId,
                    settings.SelectedHouseFamily is null && settings.HouseFamilyHotkey is null
                        ? HouseFamilyAutomationCatalog.PierDestination
                        : HouseFamilyAutomationCatalog.NormalizeTarget(settings.SelectedHouseFamily),
                    string.Empty));

            var selectedHouseFamilyEntryId = houseFamilyEntries.Any(entry =>
                    entry.Id == settings.SelectedHouseFamilyEntryId)
                ? settings.SelectedHouseFamilyEntryId!.Value
                : houseFamilyEntries[0].Id;
            migrateSettings |= settings.SelectedHouseFamilyEntryId != selectedHouseFamilyEntryId;
            var selectedHouseFamilyEntryIndex = houseFamilyEntries.FindIndex(entry =>
                entry.Id == selectedHouseFamilyEntryId);
            var selectedHouseFamilyEntry = houseFamilyEntries[selectedHouseFamilyEntryIndex];
            if (settings.HouseFamilyHotkey is { } legacyHouseFamilyHotkey)
            {
                if (selectedHouseFamilyEntry.Hotkey is null)
                {
                    selectedHouseFamilyEntry = selectedHouseFamilyEntry with
                    {
                        Hotkey = legacyHouseFamilyHotkey
                    };
                    houseFamilyEntries[selectedHouseFamilyEntryIndex] = selectedHouseFamilyEntry;
                }
                migrateSettings = true;
            }
            migrateSettings |= settings.SelectedHouseFamily != selectedHouseFamilyEntry.Family;
            settings = settings with
            {
                Region = (settings.Region ?? DefaultOcrRegion).Normalize(),
                Fish = settings.Fish ?? Settings.Default.Fish,
                Line = settings.Line ?? Settings.Default.Line,
                Fishing = fishing,
                LogRetentionDays = Math.Clamp(settings.LogRetentionDays, 0, 3650),
                CaptureMethod = Enum.IsDefined(settings.CaptureMethod)
                    ? settings.CaptureMethod
                    : ScreenshotMethod.PrintWindow,
                HouseFamilyEntries = houseFamilyEntries,
                SelectedHouseFamilyEntryId = selectedHouseFamilyEntryId,
                SelectedHouseFamily = selectedHouseFamilyEntry.Family,
                HouseFamilyHotkey = null
            };
            totals = settings.CreatureTotals ?? store.Read<Dictionary<string, int>>(CountsFile) ?? [];
            var migratedModels = MigrateModelNames(settings);
            migrateSettings |= migratedModels != settings;
            settings = migratedModels;
            InitializeFishingTemplates(migrateSettings, firstRun: document.ValueKind == JsonValueKind.Undefined);
        }
        catch (Exception error) when (IsConfigurationError(error))
        {
            Log(LogLevel.Error, "数据", error.Message);
        }
        capture = new SharedCapture(CreateCapture(settings.CaptureMethod));
        CleanupLogsIfNeeded();
        RefreshTargets();
        LoadPreviewPreferences();
        SyncStaminaWorker();
        UpdateCapture();
        Log(LogLevel.Normal, "运行", "工作台已就绪");
    }

    public event EventHandler? Changed;
    public event Action<LogEntry>? LogAdded;
    public IReadOnlyList<WindowTarget> Targets { get; private set; } = [];
    public WindowTarget Target { get; private set; } = Default;
    public bool SafeMode => settings.SafeMode;
    public bool RunAsAdministrator => settings.RunAsAdministrator;
    public MainWindowCloseBehavior CloseBehavior =>
        Enum.IsDefined(settings.CloseBehavior) ? settings.CloseBehavior : MainWindowCloseBehavior.Ask;
    public ScreenshotMethod CaptureMethod => settings.CaptureMethod;
    public string CaptureMethodStatus
    {
        get
        {
            var latest = capture.Latest;
            if (settings.CaptureMethod == ScreenshotMethod.WindowsGraphicsCapture)
            {
                if (!WgcCapture.IsSupported)
                    return WgcCapture.UnsupportedReason;

                var status = latest.Reason ?? "当前选择：Windows Graphics Capture (WGC)";
                return $"{status}；{WgcCapture.BorderSuppressionStatus}";
            }

            return latest.Reason ?? "当前选择：PrintWindow";
        }
    }
    public string ThemeModeKey => ThemeManager.GetKey(settings.ThemeModeKey);
    public string AccentThemeKey => AccentThemeManager.Get(settings.AccentThemeKey).Key;
    public bool HasCatalogEditor => true;
    public bool RecognitionGroupByQuality => settings.RecognitionGroupByQuality;
    public string? LatestRecognizedFish => Volatile.Read(ref latestRecognizedFish);
    public IReadOnlyDictionary<string, string> RecognitionShimmerScreenshots =>
        Volatile.Read(ref shimmerScreenshotPaths);
    public IReadOnlyDictionary<string, string> RecognitionRunShimmerScreenshots =>
        Volatile.Read(ref recognitionRunShimmerScreenshotPaths);
    public bool SupportsCalibration => true;
    public YoloModelCatalog ModelCatalog { get; }
    public bool BackgroundReel => settings.BackgroundReel;
    public PatrolMethod PatrolMethod => (settings.Fishing ?? new()).PatrolMethod;
    public FishingOptions FishingOptions => settings.Fishing ?? new();
    public CookingOptions CookingOptions => settings.Cooking ?? new();
    public IReadOnlyList<string> FishingTemplates { get; private set; } = [];
    public string? SelectedFishingTemplate => settings.SelectedFishingTemplate;
    public bool PreviewVisible { get; private set; }
    public IReadOnlyList<LogEntry> Logs
    {
        get
        {
            lock (logsLock)
                return logs.ToArray();
        }
    }
    public IReadOnlyList<RecognitionCountGroup> RecognitionGroups { get; private set; } = [];
    /// <summary>本次运行的识别统计（分组后）。模块停止后保留最后一次的结果。</summary>
    public IReadOnlyList<RecognitionCountGroup> RecognitionRunGroups { get; private set; } = [];
    public int RecognitionRunShimmerCount => Volatile.Read(ref recognitionRunShimmerCount);
    public int FishingCaughtCount => Volatile.Read(ref fishingCaughtCount);
    public IReadOnlyList<RecognitionRunRecord> RecognitionRunHistory => recognitionRunHistory;
    /// <summary>明细表数据：本次运行与累计并列（沿用累计的分组与排序）。</summary>
    public IReadOnlyList<RecognitionDetailGroup> RecognitionDetailGroups { get; private set; } = [];
    public CapturedFrame? PreviewFrame => PreviewVisible || PitCalibrationRunning ? capture.PreviewFrame : null;
    public CapturedFrame? LatestCapturedFrame => capture.Latest.Frame;
    public FishingPreviewFrame? FishingPreview { get; private set; }
    public PreviewPreferences PreviewPreferences { get; private set; } = new();
    public string PreviewStatus => PreviewVisible ? capture.Latest.Reason ?? "等待截图" : "预览已关闭";
    public string DataDirectory => store.DataDirectory;
    public string LogDirectory => store.LogDirectory;
    public bool LogCleanupEnabled => settings.LogCleanupEnabled;
    public int LogRetentionDays => settings.LogRetentionDays;
    #if PPAF_LITE
    /// <summary>精简版不提供钓鱼诊断日志与失败帧采集。</summary>
    public bool FishingDiagnosticsAvailable => false;
    public bool FishingDiagnosticLogEnabled => false;
    public void SetFishingDiagnosticLogEnabled(bool enabled) { }
#else
    /// <summary>钓鱼诊断日志开关（设置页），默认开启；每次运行钓鱼开始时读取。</summary>
    public bool FishingDiagnosticsAvailable => true;
    public bool FishingDiagnosticLogEnabled => settings.FishingDiagnosticLog;

    public void SetFishingDiagnosticLogEnabled(bool enabled)
    {
        if (FishingDiagnosticLogEnabled == enabled)
            return;

        settings = settings with { FishingDiagnosticLog = enabled };
        SaveSettings();
        Log(LogLevel.Normal, "设置", enabled ? "已开启钓鱼诊断日志" : "已关闭钓鱼诊断日志");
    }
#endif
    public bool RunningStatusOverlayEnabled => settings.RunningStatusOverlayEnabled;
    public bool DanceOverlayEnabled => settings.DanceOverlayEnabled;
    public bool DanceAutoKeyEnabled => settings.DanceAutoKeyEnabled;
    public int DancePlaybackOffsetMilliseconds =>
        Math.Clamp(settings.DancePlaybackOffsetMilliseconds, -500, 500);
    public int DanceKeyPressMilliseconds =>
        Math.Clamp(settings.DanceKeyPressMilliseconds, 10, 200);
    public int DanceKeyReleaseMilliseconds =>
        Math.Clamp(settings.DanceKeyReleaseMilliseconds, 5, 100);
    public RunningOverlayOptions RunningOverlayAppearance =>
        (settings.RunningOverlayAppearance ?? RunningOverlayOptions.Default).Normalize();
    public DanceOverlayOptions DanceOverlayAppearance =>
        (settings.DanceOverlayAppearance ?? DanceOverlayOptions.Default).Normalize();
    public string SelectedHouseFamily => SelectedHouseFamilyEntry?.Family ??
        HouseFamilyAutomationCatalog.NormalizeTarget(settings.SelectedHouseFamily);
    public IReadOnlyList<HouseFamilyTransferEntry> HouseFamilyEntries =>
        settings.HouseFamilyEntries ?? [];
    public HouseFamilyTransferEntry? SelectedHouseFamilyEntry =>
        HouseFamilyEntries.FirstOrDefault(entry => entry.Id == settings.SelectedHouseFamilyEntryId);
    public bool HouseFamilyOverlayEnabled => settings.HouseFamilyOverlayEnabled;
    public ModuleHotkey? HouseFamilyHotkey => SelectedHouseFamilyEntry?.Hotkey;
    public bool HouseFamilyAutomationRunning =>
        houseFamilyAutomationCompletion is { Task.IsCompleted: false };
    public bool CanSelectHouseFamily => !HouseFamilyAutomationRunning;
    public bool CanDeleteHouseFamilyEntry => CanSelectHouseFamily && HouseFamilyEntries.Count > 1;
    public bool CanStartHouseFamilyAutomation => !disposed && !SafeMode &&
        !HouseFamilyAutomationRunning && running.Count == 0 &&
        !CalibrationRunning && !PitCalibrationRunning && SelectedHouseFamilyEntry is not null;
    public string HouseFamilyAutomationStatus => HouseFamilyAutomationRunning
        ? houseFamilyAutomationStatus
        : SafeMode
            ? "请先关闭安全模式"
            : running.Count > 0 || CalibrationRunning || PitCalibrationRunning
                ? "请先停止其他操作"
                : houseFamilyAutomationStatus;
    public bool HasSeenOpenSourceNotice => settings.OpenSourceNoticeSeen;
    public WindowRegion Region => settings.Region ?? DefaultOcrRegion;
    private WindowIdentity TargetIdentity => settings.Target ?? PrintWindowCapture.DefaultTarget;
    public WindowIdentity? FloatingOverlayTarget => TargetIdentity;

    public void MarkOpenSourceNoticeSeen()
    {
        if (settings.OpenSourceNoticeSeen)
            return;
        settings = settings with { OpenSourceNoticeSeen = true };
        SaveSettings();
    }

    public ModuleState GetModule(ModuleId module) => new(
        module,
        running.ContainsKey(module),
        phases.GetValueOrDefault(module, "待启动"),
        module == ModuleId.Wood ? currentWoodRow : 0,
        module == ModuleId.Wood ? currentWoodTree : 0,
        module == ModuleId.Wood ? completedWoodTreeCount : 0,
        module == ModuleId.Wood ? plannedWoodTreeCount : 0,
        module == ModuleId.Cooking ? cookingBatchCount : 0);

    public InferenceOptions GetInference(InferenceTask task) => task switch
    {
        InferenceTask.Detection => settings.Fish,
        InferenceTask.LineSegmentation => settings.Line,
        InferenceTask.Keng => settings.Keng ?? new(Backend.DirectML, 50),
        _ => throw new ArgumentOutOfRangeException(nameof(task))
    };

    public void SetInference(InferenceTask task, InferenceOptions options)
    {
        var current = GetInference(task);
        if (CalibrationRunning || (PitCalibrationRunning && task == InferenceTask.Keng) ||
            options == current ||
            (options.Backend != current.Backend && running.ContainsKey(ModuleId.Fishing)))
            return;
        settings = task switch
        {
            InferenceTask.Detection => settings with { Fish = options },
            InferenceTask.LineSegmentation => settings with { Line = options },
            InferenceTask.Keng => settings with { Keng = options },
            _ => throw new ArgumentOutOfRangeException(nameof(task))
        };
        SaveSettings();
    }

    public void SetRegion(WindowRegion region)
    {
        var normalized = region.Normalize();
        if (!this.CanEditRegion(RecognitionRegion.Ocr) || Region == normalized)
            return;
        settings = settings with { Region = normalized };
        SaveSettings();
    }

    public bool IsRegionFrameCurrent(CapturedFrame frame) =>
        settings.CaptureMethod == ScreenshotMethod.WindowsGraphicsCapture
            ? WgcCapture.MatchesWindow(frame)
            : PrintWindowCapture.MatchesClient(frame);

    public string? ApplyRegion(RecognitionRegion kind, WindowRegion region)
    {
        if (!this.CanEditRegion(kind))
            return "请先停止相关模块";
        if (region != region.Normalize())
            return "识别区域超出窗口范围";
        if (this.ReadRegion(kind) == region)
            return null;

        var candidate = kind == RecognitionRegion.Ocr
            ? settings with { Region = region }
            : settings with { Fishing = FishingOptions.WithRegion(kind, region) };
        try
        {
            store.Write(SettingsFile, candidate);
        }
        catch (Exception error) when (IsConfigurationError(error))
        {
            Log(LogLevel.Error, "预览", error.Message);
            return "保存识别区域失败，请重试";
        }

        settings = candidate;
        Notify();
        return null;
    }

    public void SetSafeMode(bool enabled)
    {
        if (SafeMode == enabled)
            return;
        settings = settings with { SafeMode = enabled };
        if (enabled)
        {
            StopHouseFamilyAutomation();
            SetCalibration(false);
            SetPitCalibration(false);
            SetModuleRunning(ModuleId.Wood, false);
            SetModuleRunning(ModuleId.Cooking, false);
            SetModuleRunning(ModuleId.Dance, false);
            ReleaseFishingInput();
        }
        SaveSettings();
        Log(LogLevel.Normal, "调试", enabled ? "已开启安全模式" : "已关闭安全模式");
    }

    public void SetRunAsAdministrator(bool enabled)
    {
        if (RunAsAdministrator == enabled)
            return;
        settings = settings with { RunAsAdministrator = enabled };
        SaveSettings();
        Log(LogLevel.Normal, "设置", enabled ? "已开启管理员启动" : "已关闭管理员启动");
    }

    public void SetCloseBehavior(MainWindowCloseBehavior behavior)
    {
        if (!Enum.IsDefined(behavior) || CloseBehavior == behavior)
            return;
        settings = settings with { CloseBehavior = behavior };
        SaveSettings();
    }

    public void SetCaptureMethod(ScreenshotMethod method)
    {
        if (disposed || !Enum.IsDefined(method) || CaptureMethod == method)
            return;

        settings = settings with { CaptureMethod = method };
        captureIssue = null;
        capture.ReplaceCapture(CreateCapture(method));
        SaveSettings();
        if (method == ScreenshotMethod.WindowsGraphicsCapture && !WgcCapture.IsSupported)
            Log(LogLevel.Error, "截图", WgcCapture.UnsupportedReason);
        else
            Log(LogLevel.Normal, "截图", $"已切换到{(method == ScreenshotMethod.WindowsGraphicsCapture ? "Windows Graphics Capture (WGC)" : "PrintWindow")}");
    }

    public void SetLogCleanupEnabled(bool enabled)
    {
        if (LogCleanupEnabled == enabled)
            return;

        settings = settings with { LogCleanupEnabled = enabled };
        SaveSettings();
        Log(LogLevel.Normal, "日志", enabled ? "已开启定期清理" : "已关闭定期清理");
    }

    public void SetLogRetentionDays(int days)
    {
        days = Math.Clamp(days, 0, 3650);
        if (LogRetentionDays == days)
            return;

        settings = settings with { LogRetentionDays = days };
        SaveSettings();
    }

    public void SetRunningStatusOverlayEnabled(bool enabled)
    {
        if (RunningStatusOverlayEnabled == enabled)
            return;

        settings = settings with { RunningStatusOverlayEnabled = enabled };
        SaveSettings();
        UpdateCapture();
        Notify();
    }

    public void SetDanceOverlayEnabled(bool enabled)
    {
        if (DanceOverlayEnabled == enabled)
            return;

        settings = settings with { DanceOverlayEnabled = enabled };
        SaveSettings();
    }

    public void SetDanceAutoKeyEnabled(bool enabled)
    {
        if (DanceAutoKeyEnabled == enabled)
            return;

        settings = settings with { DanceAutoKeyEnabled = enabled };
        SaveSettings();
    }

    public void SetDancePlaybackOffsetMilliseconds(int milliseconds)
    {
        milliseconds = Math.Clamp(milliseconds, -500, 500);
        if (DancePlaybackOffsetMilliseconds == milliseconds)
            return;

        settings = settings with { DancePlaybackOffsetMilliseconds = milliseconds };
        SaveSettings();
    }

    public void SetDanceKeyPressMilliseconds(int milliseconds)
    {
        milliseconds = Math.Clamp(milliseconds, 10, 200);
        if (DanceKeyPressMilliseconds == milliseconds)
            return;

        settings = settings with { DanceKeyPressMilliseconds = milliseconds };
        SaveSettings();
    }

    public void SetDanceKeyReleaseMilliseconds(int milliseconds)
    {
        milliseconds = Math.Clamp(milliseconds, 5, 100);
        if (DanceKeyReleaseMilliseconds == milliseconds)
            return;

        settings = settings with { DanceKeyReleaseMilliseconds = milliseconds };
        SaveSettings();
    }

    public void SetRunningOverlayAppearance(RunningOverlayOptions options)
    {
        options = options.Normalize();
        if (RunningOverlayAppearance == options)
            return;

        settings = settings with { RunningOverlayAppearance = options };
        SaveSettings();
    }

    public void SetDanceOverlayAppearance(DanceOverlayOptions options)
    {
        options = options.Normalize();
        if (DanceOverlayAppearance == options)
            return;

        settings = settings with { DanceOverlayAppearance = options };
        SaveSettings();
    }

    public void OpenLogDirectory()
    {
        try
        {
            var path = store.EnsureLogDirectory();
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log(LogLevel.Error, "日志", $"无法打开日志文件夹：{error.Message}");
        }
    }

    public void SetAccentThemeKey(string key)
    {
        if (!AccentThemeManager.IsKnownKey(key) || AccentThemeKey == key)
            return;

        settings = settings with { AccentThemeKey = key };
        SaveSettings();
    }

    public void SetThemeModeKey(string key)
    {
        if (!ThemeManager.IsKnownKey(key) || ThemeModeKey == key)
            return;

        settings = settings with { ThemeModeKey = key };
        SaveSettings();
    }

    public void SetBackgroundReel(bool enabled)
    {
        if (enabled == BackgroundReel || CalibrationRunning)
            return;
        ReleaseFishingInput();
        settings = settings with { BackgroundReel = enabled };
        SaveSettings();
    }

    public void SetPatrolMethod(PatrolMethod method) => SetFishingOptions(FishingOptions with { PatrolMethod = method });

    public void SetFishingOptions(FishingOptions options)
    {
        if (options == FishingOptions || CalibrationRunning || running.ContainsKey(ModuleId.Fishing))
            return;
        settings = settings with { Fishing = options };
        // 先让截图跟上（砍树时开体力检测要靠它取帧），再决定体力线程的启停。
        UpdateCapture();
        SyncStaminaWorker();
        SaveSettings();
    }

    private static Settings ApplyLegacyParameters(Settings current, LegacyFishingTemplate parameters) => current with
    {
        Fishing = parameters.Apply(current.Fishing ?? new()),
        BackgroundReel = parameters.Boolean("sw_bg_input", current.BackgroundReel),
        Fish = current.Fish with
        {
            Model = parameters.ModelName("model_path", current.Fish.Model),
            Threshold = parameters.Int("conf_fish", current.Fish.Threshold, 5, 95)
        },
        Line = current.Line with
        {
            Model = parameters.ModelName("segment_model_path", current.Line.Model),
            Threshold = parameters.Int("cat_e_threshold", current.Line.Threshold, 5, 95)
        },
        Region = ReadLegacyOcrRegion(current.Region ?? DefaultOcrRegion, parameters)
    };

    private static WindowRegion ReadLegacyOcrRegion(WindowRegion current, LegacyFishingTemplate parameters) =>
        new WindowRegion(
            parameters.Int("creature_ocr:region_x", current.X, 0, WindowRegion.ReferenceWidth - 1),
            parameters.Int("creature_ocr:region_y", current.Y, 0, WindowRegion.ReferenceHeight - 1),
            parameters.Int("creature_ocr:region_width", current.Width, 1, WindowRegion.ReferenceWidth),
            parameters.Int("creature_ocr:region_height", current.Height, 1, WindowRegion.ReferenceHeight)).Normalize();

    public void SetPreview(bool enabled)
    {
        if (PreviewVisible == enabled)
            return;
        PreviewVisible = enabled;
        if (!enabled)
            FishingPreview = null;
        UpdateCapture();
        Notify();
    }

    public void RefreshTargets()
    {
        if (running.Count > 0 || CalibrationRunning || HouseFamilyAutomationRunning)
            return;
        identities.Clear();
        foreach (var identity in windows.ListWindows())
            identities[new WindowTarget(Guid.NewGuid().ToString(), $"{identity.Title} · {identity.Process}")] = identity;
        if (settings.Target is { } saved)
        {
            Target = identities.FirstOrDefault(entry => entry.Value == saved).Key ??
                new WindowTarget("saved", $"{saved.Title} · {saved.Process}");
            identities[Target] = saved;
        }
        else
        {
            Target = Default;
        }
        Targets = [Default, .. identities.Keys];
        Notify();
    }

    public void SelectTarget(WindowTarget? target)
    {
        if (target is null || target == Target || !Targets.Contains(target) ||
            running.Count > 0 || CalibrationRunning || HouseFamilyAutomationRunning)
            return;
        capture.Stop();
        FishingPreview = null;
        Target = target;
        settings = settings with { Target = identities.GetValueOrDefault(target) };
        SaveSettings();
        UpdateCapture();
        Log(LogLevel.Normal, "窗口", $"已选择{target.Name}");
    }

    public ModuleHotkey? GetModuleHotkey(ModuleId module) => module switch
    {
        ModuleId.Fishing => settings.FishingHotkey,
        ModuleId.Recognition => settings.RecognitionHotkey,
        ModuleId.Wood => settings.WoodHotkey,
        ModuleId.Cooking => settings.CookingHotkey,
        ModuleId.Dance => settings.DanceHotkey,
        _ => throw new ArgumentOutOfRangeException(nameof(module))
    };

    public void SetModuleHotkey(ModuleId module, ModuleHotkey? hotkey)
    {
        if (GetModuleHotkey(module) == hotkey)
            return;

        var candidate = module switch
        {
            ModuleId.Fishing => settings with { FishingHotkey = hotkey },
            ModuleId.Recognition => settings with { RecognitionHotkey = hotkey },
            ModuleId.Wood => settings with { WoodHotkey = hotkey },
            ModuleId.Cooking => settings with { CookingHotkey = hotkey },
            ModuleId.Dance => settings with { DanceHotkey = hotkey },
            _ => throw new ArgumentOutOfRangeException(nameof(module))
        };
        store.Write(SettingsFile, candidate);
        settings = candidate;
    }

    public void SetModuleRunning(ModuleId module, bool enabled) =>
        SetModuleRunning(module, enabled, fishingLifecycle: false);

    private void SetModuleRunning(ModuleId module, bool enabled, bool fishingLifecycle)
    {
        if (module == ModuleId.Fishing && !enabled &&
            running.ContainsKey(ModuleId.Fishing) && FishingOptions.Recognition)
            SetModuleRunning(ModuleId.Recognition, false, fishingLifecycle: true);

        if (!enabled)
        {
            if (module == ModuleId.Recognition && !fishingLifecycle &&
                running.ContainsKey(ModuleId.Fishing) && FishingOptions.Recognition)
                return;

            if (module == ModuleId.Wood)
                SetPitCalibration(false);
            if (running.TryGetValue(module, out var current))
            {
                phases[module] = "正在停止";
                if (module == ModuleId.Wood)
                    current.ShowWoodSummaryOnStop = !disposed && !SafeMode;
                current.Source.Cancel();
                if (module == ModuleId.Dance)
                    ReleaseDanceInput();
                if (module is ModuleId.Fishing or ModuleId.Wood or ModuleId.Cooking)
                {
                    SyncStaminaWorker();
                    if (module is ModuleId.Fishing or ModuleId.Cooking)
                        ReleaseFishingInput();
                }
                Notify();
            }
            return;
        }
        if (disposed || running.ContainsKey(module))
            return;
        if (HouseFamilyAutomationRunning)
        {
            SetPhase(module, "请先停止家庭自动化");
            return;
        }
        if (module == ModuleId.Dance && SafeMode)
        {
            SetPhase(module, "请先关闭安全模式");
            return;
        }
        if (module == ModuleId.Dance &&
            (CalibrationRunning || running.ContainsKey(ModuleId.Fishing) ||
             running.ContainsKey(ModuleId.Wood) || running.ContainsKey(ModuleId.Cooking)))
        {
            SetPhase(module, "请先停止其他操作模块");
            return;
        }
        if (module is ModuleId.Fishing or ModuleId.Wood or ModuleId.Cooking &&
            running.ContainsKey(ModuleId.Dance))
        {
            SetPhase(module, "跳舞正在运行，请先停止它");
            return;
        }
        if (module == ModuleId.Fishing && FishingOptions.Recognition &&
            running.ContainsKey(ModuleId.Recognition))
        {
            SetPhase(module, "获取统计正在运行，请先停止它或关闭钓鱼识别统计");
            return;
        }
        if (module == ModuleId.Fishing &&
            (CalibrationRunning || running.ContainsKey(ModuleId.Wood) || running.ContainsKey(ModuleId.Cooking)))
            return;
        if (module == ModuleId.Cooking &&
            (SafeMode || CalibrationRunning || running.ContainsKey(ModuleId.Fishing) ||
             running.ContainsKey(ModuleId.Wood)))
        {
            SetPhase(module, SafeMode ? "请先关闭安全模式" : "请先停止其他操作模块");
            return;
        }
        if (module == ModuleId.Cooking && CookingOptions.CookingCount == 0)
        {
            SetPhase(module, "请先填写烹饪次数");
            return;
        }
        if (module == ModuleId.Recognition && !fishingLifecycle &&
            running.ContainsKey(ModuleId.Fishing) && FishingOptions.Recognition)
        {
            SetPhase(module, "钓鱼已启用识别统计，当前由钓鱼占用");
            return;
        }
        if (module == ModuleId.Wood)
        {
            if (WoodStartError() is { } error)
            {
                SetPhase(module, error);
                return;
            }
            WoodPaused = false;
        }

        var run = new SessionRun();
        var fishingLog = module == ModuleId.Fishing ? new FishingRunLog() : null;
        if (module == ModuleId.Fishing)
        {
            Interlocked.Exchange(ref recognitionRunShimmerCount, 0);
            Interlocked.Exchange(ref fishingCaughtCount, 0);
            Volatile.Write(ref recognitionRunShimmerScreenshotPaths,
                new Dictionary<string, string>(StringComparer.Ordinal));
        }
        else if (module == ModuleId.Wood)
        {
            currentWoodRow = 0;
            currentWoodTree = 0;
            completedWoodTreeCount = 0;
            plannedWoodTreeCount = (long)WoodOptions.Rows * WoodOptions.Columns;
        }
        else if (module == ModuleId.Cooking)
        {
            cookingBatchCount = 0;
        }
        running.Add(module, run);
        phases[module] = "正在初始化";
        UpdateCapture();
        if (module is ModuleId.Fishing or ModuleId.Wood or ModuleId.Cooking)
            SyncStaminaWorker();
        if (module == ModuleId.Wood)
        {
            SetPitCorrectionPaused(true);
            SetPitCalibration(true);
        }
        Log(LogLevel.Normal, ModuleName(module), fishingLog is null ? "已启动" : FishingStartMessage());
        Notify();
        _ = RunModuleAsync(module, run, fishingLog);
        // Preserve the existing automatic statistics path when Fishing enables OCR.
        if (module == ModuleId.Fishing && running.ContainsKey(ModuleId.Fishing) &&
            FishingOptions.Recognition)
            SetModuleRunning(ModuleId.Recognition, true, fishingLifecycle: true);
    }

    private async Task RunModuleAsync(ModuleId module, SessionRun run, FishingRunLog? fishingLog)
    {
        var source = run.Source;
        var woodSummary = module == ModuleId.Wood ? new WoodRunSummaryState(WoodOptions) : null;
        var cookingSummary = (string?)null;
        try
        {
            if (module == ModuleId.Recognition)
                await RunRecognitionAsync(source.Token);
            else if (module == ModuleId.Wood)
                await RunWoodAsync(source.Token, woodSummary!);
            else if (module == ModuleId.Cooking)
                cookingSummary = await RunCookingAsync(source.Token);
            else if (module == ModuleId.Dance)
                await RunDanceAsync(source.Token);
            else
                await RunFishingAsync(source.Token, fishingLog);
            var summary = cookingSummary ??
                (module == ModuleId.Wood ? $"已砍完 {WoodOptions.Rows} 行" : "已停止");
            phases[module] = summary;
            Log(LogLevel.Normal, ModuleName(module), fishingLog?.Summary("正常结束") ?? summary);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            phases[module] = "已停止";
            if (module == ModuleId.Wood && run.ShowWoodSummaryOnStop && !disposed && woodSummary is not null)
                ShowWoodSummary(woodSummary.Result, woodSummary.Elapsed, stoppedManually: true);
            var summary = fishingLog?.Summary(disposed ? "应用退出" : "用户停止") ?? "已停止";
            Log(LogLevel.Normal, ModuleName(module), summary);
        }
        catch (Exception error)
        {
            var administratorHint = module == ModuleId.Dance ? "" : AdministratorTroubleshootingHint;
            phases[module] = module == ModuleId.Dance
                ? $"运行失败：{error.Message}"
                : $"运行失败{administratorHint}";
            var detail = fishingLog?.Summary($"运行失败：{error.Message}") ?? error.Message;
            Log(LogLevel.Error, ModuleName(module), $"{detail}{administratorHint}");
        }
        finally
        {
            running.Remove(module);
            source.Dispose();
            if (module == ModuleId.Recognition)
                SaveRecognitionRunRecord();
            if (module is ModuleId.Fishing or ModuleId.Wood or ModuleId.Cooking)
                SyncStaminaWorker();
            if (module == ModuleId.Fishing)
            {
                if (FishingOptions.Recognition)
                    SetModuleRunning(ModuleId.Recognition, false, fishingLifecycle: true);
            }
            if (module == ModuleId.Wood)
            {
                SetPitCalibration(false);
                WoodPaused = false;
            }
            if (module == ModuleId.Cooking)
                ReleaseFishingInput();
            run.Completion.SetResult();
            UpdateCapture();
            Notify();
        }
    }

    private async Task RunRecognitionAsync(CancellationToken ct)
    {
        var modelDirectory = Path.Combine(AppContext.BaseDirectory, "assets", "ocr");
        var catalog = CreatureCatalog.Locations(GetCatalog());
        // 本次运行从零开始计数；本进程累计（sessionCounts）与历史总量（totals）继续累加。
        runCounts = [];
        recognitionRunStartedAt = DateTime.Now;
        var history = new RecognitionHistory(catalog, totals, sessionCounts, runCounts);
        if (totals.Count != history.Total.Count ||
            totals.Any(pair => !history.Total.TryGetValue(pair.Key, out var count) || count != pair.Value))
        {
            totals = new(history.Total);
            settings = settings with { CreatureTotals = totals };
            SaveSettings();
        }
        UpdateCounts();
        using var recognizer = await LoadOcrRecognizerAsync(modelDirectory, ct);
        phases[ModuleId.Recognition] = "等待画面";
        Notify();
        long sequence = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var latest = capture.Latest;
            if (latest.Frame is { } frame && sequence != frame.Sequence)
            {
                sequence = frame.Sequence;
                var roi = Region;
                var text = await Task.Run(() => recognizer.Recognize(frame, roi), ct);
                ct.ThrowIfCancellationRequested();
                if (history.Observe(text) is { } name)
                {
                    Volatile.Write(ref latestRecognizedFish, name);
                    totals = new(history.Total);
                    UpdateCounts();
                    settings = settings with { CreatureTotals = totals };
                    SaveSettings();
                    Log(LogLevel.Normal, "获取统计", $"已识别 {name}");
                }
                SetPhase(ModuleId.Recognition, "正在识别");
            }
            else if (latest.Frame is null)
            {
                SetPhase(ModuleId.Recognition, latest.Reason ?? "等待画面");
            }
            await Task.Delay(100, ct);
        }
    }

    private async Task<PaddleTextRecognizer> LoadOcrRecognizerAsync(
        string modelDirectory, CancellationToken cancellationToken)
    {
        Log(LogLevel.Normal, "模型",
            "开始加载 OCR 模型：ch_PP-OCRv6_det.onnx + ch_PP-OCRv6_rec.onnx");
        var startedAt = Stopwatch.GetTimestamp();
        try
        {
            var recognizer = await Task.Run(() => new PaddleTextRecognizer(modelDirectory), cancellationToken);
            Log(LogLevel.Normal, "模型",
                $"OCR 模型加载完成，耗时 {Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:F0} ms");
            return recognizer;
        }
        catch (OperationCanceledException)
        {
            Log(LogLevel.Warning, "模型", "OCR 模型加载已取消");
            throw;
        }
        catch (Exception error)
        {
            Log(LogLevel.Error, "模型",
                $"OCR 模型加载失败，耗时 {Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:F0} ms：" +
                error.GetBaseException().Message);
            throw;
        }
    }

    private void UpdateCounts(IReadOnlyList<CatalogEntry>? entries = null)
    {
        var catalog = entries ?? GetCatalog();
        var groups = settings.RecognitionGroupByQuality
            ? CreatureCatalog.Qualities(catalog)
            : CreatureCatalog.Locations(catalog);
        RecognitionGroups = GroupCounts(sessionCounts, groups, settings.RecognitionGroupByQuality);
        RecognitionRunGroups = GroupCounts(runCounts, groups, settings.RecognitionGroupByQuality);
        RecognitionDetailGroups = MergeDetailGroups(RecognitionGroups, RecognitionRunGroups);
    }

    /// <summary>把本次运行的识别统计按运行次数存档到本地；空运行不记录。</summary>
    private void SaveRecognitionRunRecord()
    {
        if (runCounts.Count == 0 && Volatile.Read(ref recognitionRunShimmerCount) == 0)
            return;
        var record = new RecognitionRunRecord(
            recognitionRunHistory.Count == 0 ? 1 : recognitionRunHistory[^1].RunNumber + 1,
            recognitionRunStartedAt, DateTime.Now,
            new Dictionary<string, int>(runCounts, StringComparer.Ordinal),
            Volatile.Read(ref recognitionRunShimmerCount));
        recognitionRunHistory.Add(record);
        store.Write(RecognitionRunHistoryFile, recognitionRunHistory);
    }

    /// <summary>清空统计页的「本次」与「累计」；历史总量（settings.CreatureTotals）保留不动。</summary>
    public void ClearRecognitionCounts()    {
        // 原地清空字典：识别线程里的 RecognitionHistory 持有同一引用，清完继续从 0 累加。
        runCounts.Clear();
        sessionCounts.Clear();
        UpdateCounts();
        Notify();
    }

    public void SetRecognitionGroupByQuality(bool enabled)
    {
        if (settings.RecognitionGroupByQuality == enabled)
            return;
        settings = settings with { RecognitionGroupByQuality = enabled };
        UpdateCounts();
        SaveSettings();
        Notify();
    }

    /// <summary>按累计的分组与顺序生成明细，本次计数按名字对上；本次是累计的子集，不会漏行。</summary>
    private static IReadOnlyList<RecognitionDetailGroup> MergeDetailGroups(
        IReadOnlyList<RecognitionCountGroup> total, IReadOnlyList<RecognitionCountGroup> run) =>
        total.Select(group =>
        {
            var runs = run.FirstOrDefault(item => item.Habitat == group.Habitat)?.Counts
                .ToDictionary(item => item.Name, item => item.Count);
            return new RecognitionDetailGroup(group.Habitat, group.Counts
                .Select(item => new RecognitionDetailRow(item.Name,
                    runs?.GetValueOrDefault(item.Name) ?? 0, item.Count)).ToArray());
        }).ToArray();

    private static IReadOnlyList<RecognitionCountGroup> GroupCounts(Dictionary<string, int> counts,
        IReadOnlyDictionary<string, string> catalog, bool byQuality) => counts
        .GroupBy(item => catalog.GetValueOrDefault(item.Key, "未收录"))
        .OrderBy(group => GroupOrder(group.Key, byQuality))
        .ThenBy(group => group.Key, StringComparer.Ordinal)
        .Select(group => new RecognitionCountGroup(byQuality ? ShortQuality(group.Key) : group.Key, group
            .OrderByDescending(item => item.Value).ThenBy(item => item.Key)
            .Select(item => new RecognitionCount(item.Key, item.Value)).ToArray())).ToArray();

    /// <summary>品质分组显示去掉末尾的「色」：白色 → 白、紫色 → 紫。</summary>
    private static string ShortQuality(string quality) =>
        quality.Length > 1 && quality.EndsWith('色') ? quality[..^1] : quality;

    private static int GroupOrder(string group, bool byQuality)
    {
        if (group == "未收录")
            return 100;
        if (!byQuality)
            return 0;
        return group switch
        {
            "金色" => 0,
            "紫色" => 1,
            "蓝色" => 2,
            "白色" => 3,
            "未标注" => 99,
            _ => 4
        };
    }

    public IReadOnlyList<CatalogEntry> GetCatalog()
    {
        if (settings.Catalog is { } imported)
        {
            var entries = RefineInsectHabitats(CreatureCatalog.ReadLegacyEntries(imported));
            return imported.GetProperty("version").GetInt32() == 1
                ? CreatureCatalog.ApplyVerifiedQualities(entries, VerifiedCatalog())
                : entries;
        }
        if (store.Read<Dictionary<string, string>>(CatalogFile) is { } earlier)
        {
            var legacyEntries = earlier.Select(entry =>
                new CatalogEntry(CreatureCatalog.StableId(entry.Value, entry.Key), entry.Key, entry.Value)).ToArray();
            return CreatureCatalog.ApplyVerifiedQualities(RefineInsectHabitats(legacyEntries), VerifiedCatalog());
        }
        return VerifiedCatalog();
    }

    private IReadOnlyList<CatalogEntry> VerifiedCatalog() =>
        verifiedCatalog ??= CreatureCatalog.ReadWorkbookEntries(
            Path.Combine(AppContext.BaseDirectory, "assets", "creature_catalog.xlsx"));

    private IReadOnlyList<CatalogEntry> RefineInsectHabitats(IReadOnlyList<CatalogEntry> entries) =>
        entries.Any(entry => entry.Habitat == "昆虫")
            ? CreatureCatalog.ApplyVerifiedInsectHabitats(entries, VerifiedCatalog())
            : entries;

    public void SaveCatalog(IReadOnlyList<CatalogEntry> entries)
    {
        if (running.ContainsKey(ModuleId.Recognition))
            throw new InvalidOperationException("请先停止获取统计。");
        var document = CreatureCatalog.ToDocument(RefineInsectHabitats(entries));
        ReplaceCatalog(settings with { Catalog = document }, CreatureCatalog.ReadLegacyEntries(document));
        Log(LogLevel.Normal, "获取统计", "已保存生物目录");
        Notify();
    }

    private void ReplaceCatalog(Settings candidate, IReadOnlyList<CatalogEntry> entries)
    {
        var byId = entries.ToDictionary(entry => entry.Id);
        var renames = GetCatalog().GroupBy(entry => entry.Name)
            .Where(group => group.Count() == 1 && byId.ContainsKey(group.First().Id))
            .ToDictionary(group => group.Key, group => byId[group.First().Id].Name);
        var renamedTotals = RenameCounts(totals, renames);
        var renamedSession = RenameCounts(sessionCounts, renames);
        var renamedRun = RenameCounts(runCounts, renames);
        candidate = candidate with { CreatureTotals = renamedTotals };
        store.Write(SettingsFile, candidate);
        settings = candidate;
        totals = renamedTotals;
        sessionCounts = renamedSession;
        runCounts = renamedRun;
        UpdateCounts(entries);
        RenameShimmerScreenshotPaths(renames);
    }

    private void RenameShimmerScreenshotPaths(IReadOnlyDictionary<string, string> renames)
    {
        Volatile.Write(ref shimmerScreenshotPaths,
            RenameShimmerScreenshotPaths(Volatile.Read(ref shimmerScreenshotPaths), renames));
        Volatile.Write(ref recognitionRunShimmerScreenshotPaths,
            RenameShimmerScreenshotPaths(Volatile.Read(ref recognitionRunShimmerScreenshotPaths), renames));
    }

    private static IReadOnlyDictionary<string, string> RenameShimmerScreenshotPaths(
        IReadOnlyDictionary<string, string> current,
        IReadOnlyDictionary<string, string> renames)
    {
        if (!current.Keys.Any(renames.ContainsKey))
            return current;

        return current
            .GroupBy(entry => renames.GetValueOrDefault(entry.Key, entry.Key), StringComparer.Ordinal)
            .ToDictionary(group => group.Key,
                group => group.OrderByDescending(entry => File.Exists(entry.Value)
                    ? File.GetLastWriteTimeUtc(entry.Value) : DateTime.MinValue).First().Value,
                StringComparer.Ordinal);
    }

    private void RecordShimmerScreenshot(string fishName, CapturedFrame frame)
    {
        Interlocked.Increment(ref recognitionRunShimmerCount);
        try
        {
            var relativePath = Path.Combine("shimmer-catches",
                $"{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.png");
            var fullPath = Path.GetFullPath(relativePath, store.DataDirectory);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllBytes(fullPath, FishingVision.EncodeScreenshot(frame));

            var updated = new Dictionary<string, string>(
                Volatile.Read(ref shimmerScreenshotPaths), StringComparer.Ordinal)
            {
                [fishName] = fullPath
            };
            Volatile.Write(ref shimmerScreenshotPaths, updated);
            var updatedRun = new Dictionary<string, string>(
                Volatile.Read(ref recognitionRunShimmerScreenshotPaths), StringComparer.Ordinal)
            {
                [fishName] = fullPath
            };
            Volatile.Write(ref recognitionRunShimmerScreenshotPaths, updatedRun);
            Log(LogLevel.Normal, "获取统计", $"{fishName} 焕彩截图已保存");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidOperationException or OpenCvSharp.OpenCvSharpException)
        {
            Log(LogLevel.Error, "数据", $"保存焕彩截图失败：{error.Message}");
        }
        finally
        {
            PostToUi(Notify);
        }
    }

    private static Dictionary<string, int> RenameCounts(Dictionary<string, int> counts, Dictionary<string, string> renames) =>
        counts.GroupBy(entry => renames.GetValueOrDefault(entry.Key, entry.Key))
            .ToDictionary(group => group.Key, group => group.Sum(entry => entry.Value));

    private static bool IsConfigurationError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or KeyNotFoundException
            or InvalidOperationException or FormatException or ArgumentException;

    public void StopAll()
    {
        StopHouseFamilyAutomation();
        foreach (var module in running.Keys.ToArray())
            SetModuleRunning(module, false);
        SetCalibration(false);
        SetPitCalibration(false);
    }

    private void UpdateCapture()
    {
        if (!disposed && ShouldCapture(PreviewVisible,
                running.Count + (HouseFamilyAutomationRunning ? 1 : 0),
                CalibrationRunning || PitCalibrationRunning))
        {
            capture.Start(TargetIdentity);
            timer.Start();
        }
        else
        {
            timer.Stop();
            capture.Stop();
            captureIssue = null;
        }
    }

    internal static bool ShouldCapture(bool previewVisible, int runningModules, bool calibrationRunning) =>
        previewVisible || runningModules > 0 || calibrationRunning;

    /// <summary>补充体力 worker 只供钓鱼使用；砍树在路线任务中检查体力。</summary>
    internal static bool ShouldRunStaminaWorker(bool staminaModuleRunning, bool staminaEnabled) =>
        staminaModuleRunning && staminaEnabled;

    private bool IsModuleActive(ModuleId module) =>
        running.TryGetValue(module, out var run) && !run.Source.IsCancellationRequested;

    private void SyncStaminaWorker()
    {
        var staminaModuleActive = IsModuleActive(ModuleId.Fishing);
        if (disposed || !ShouldRunStaminaWorker(staminaModuleActive, FishingOptions.Stamina))
        {
            staminaWorker?.Dispose();
            staminaWorker = null;
            return;
        }

        // 轮询间隔改了要重建线程：Timing 在线程构造时固定。
        var intervalSeconds = Math.Clamp(FishingOptions.StaminaVision.MonitoringSeconds, 1, 60);
        if (staminaWorker is not null && staminaIntervalSeconds != intervalSeconds)
        {
            staminaWorker.Dispose();
            staminaWorker = null;
        }

        if (staminaWorker is null)
        {
            staminaIntervalSeconds = intervalSeconds;
            staminaWorker = new StaminaScanWorker(
                () => capture.Latest.Frame,
                () => FishingOptions.StaminaVision,
                () => SafeMode || CalibrationRunning,
                onDetected: inputSent =>
                {
                    Volatile.Write(ref staminaEmptyAt, Stopwatch.GetTimestamp());
                    PostToUi(() =>
                    {
                        if (disposed)
                            return;
                        if (IsModuleActive(ModuleId.Wood))
                            SetPhase(ModuleId.Wood, "体力耗尽，正在补充");
                        Log(LogLevel.Normal, "体力", inputSent
                            ? "检测到体力不足，已发送补充按键"
                            : "检测到体力不足，当前安全条件下未发送补充按键");
                    });
                },
                onError: error => Log(LogLevel.Error, "体力", $"独立检测失败：{error.Message}"),
                timing: StaminaScanTiming.Default with
                {
                    MonitoringInterval = TimeSpan.FromSeconds(intervalSeconds)
                },
                inputGate: fishingInputGate);
        }
    }

    private void PostToUi(Action action)
    {
        if (uiDispatcher.CheckAccess())
        {
            action();
            return;
        }

        if (!uiDispatcher.HasShutdownStarted && !uiDispatcher.HasShutdownFinished)
            _ = uiDispatcher.BeginInvoke(DispatcherPriority.DataBind, action);
    }

    private void MonitorCapture()
    {
        var latest = capture.Latest;
        CheckFishingInput(latest.Frame);
        MonitorPitCalibration(latest.Frame);
        if (captureIssue != latest.Reason)
        {
            captureIssue = latest.Reason;
            if (captureIssue is not null)
                Log(LogLevel.Warning, "截图", captureIssue);
            else if (latest.Frame is not null)
                Log(LogLevel.Normal, "截图", "目标窗口已连接");
            Notify();
        }
    }

    private static IWindowCapture CreateCapture(ScreenshotMethod method) => method switch
    {
        ScreenshotMethod.WindowsGraphicsCapture => new WgcCapture(),
        _ => new PrintWindowCapture()
    };

    private const string PreviewFile = "config/preview.json";

    private void LoadPreviewPreferences()
    {
        try { PreviewPreferences = store.Read<PreviewPreferences>(PreviewFile) ?? new(); }
        catch (Exception error) when (IsConfigurationError(error)) { Log(LogLevel.Warning, "预览", error.Message); }
    }

    public void SavePreviewPreferences(PreviewPreferences preferences)
    {
        if (preferences == PreviewPreferences)
            return;
        PreviewPreferences = preferences;
        try { store.Write(PreviewFile, preferences); }
        catch (Exception error) when (IsConfigurationError(error)) { Log(LogLevel.Warning, "预览", error.Message); }
    }

    private void SetPhase(ModuleId module, string phase)
    {
        if (phase.Contains("截图", StringComparison.OrdinalIgnoreCase) ||
            phase.Contains("PrintWindow", StringComparison.OrdinalIgnoreCase))
            phase += AdministratorTroubleshootingHint;

        if (phases.GetValueOrDefault(module) == phase)
            return;
        phases[module] = phase;
        Notify();
    }

    private string AdministratorTroubleshootingHint => StartupElevation.IsAdministrator()
        ? ""
        : settings.RunAsAdministrator
            ? "；管理员启动已开启，请重启软件后重试"
            : "；可在设置页开启管理员启动，重启后再试";

    private void SaveSettings()
    {
        try { store.Write(SettingsFile, settings); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Log(LogLevel.Error, "数据", error.Message); }
        Notify();
    }

    private void CleanupLogsIfNeeded()
    {
        if (!settings.LogCleanupEnabled || settings.LogRetentionDays == 0)
            return;

        var failure = CleanupLogs(settings.LogRetentionDays);
        if (failure is not null)
            Log(LogLevel.Warning, "日志", $"定期清理失败：{failure}");
    }

    private string? CleanupLogs(int retentionDays)
    {
        try
        {
            var (removed, failures) = store.CleanupLogs(retentionDays);
            if (retentionDays > 0 && removed > 0)
                Log(LogLevel.Normal, "日志", $"已清理 {removed} 个过期日志文件");
            if (failures.Count == 0)
                return null;

            var names = string.Join("、", failures.Take(5));
            return $"有 {failures.Count} 个日志文件无法删除：{names}{(failures.Count > 5 ? " 等" : "")}";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return error.Message;
        }
    }

    private void Log(LogLevel level, string source, string message)
    {
        List<LogEntry> added = [];
        lock (logWriteLock)
        {
            var entry = AddLogEntry(level, source, message);
            added.Add(entry);
            if (!logDiskWritesStopped)
            {
                try
                {
                    store.AppendLog($"{entry.Time:HH:mm:ss} [{entry.Level}] {source} {message}");
                    logWriteFailed = false;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    if (!logWriteFailed)
                        added.Add(AddLogEntry(LogLevel.Error, "日志", $"日志写入失败：{error.Message}"));
                    logWriteFailed = true;
                }
            }
        }
        foreach (var entry in added)
            LogAdded?.Invoke(entry);
    }

    private LogEntry AddLogEntry(LogLevel level, string source, string message)
    {
        lock (logsLock)
        {
            var entry = new LogEntry(DateTime.Now, level, source, message, ++logSequence);
            logs.Insert(0, entry);
            if (logs.Count > 200)
                logs.RemoveRange(200, logs.Count - 200);
            return entry;
        }
    }

    private void Notify()
    {
        if (!disposed)
            Changed?.Invoke(this, EventArgs.Empty);
    }

    private static string ModuleName(ModuleId module) => module switch
    {
        ModuleId.Fishing => "钓鱼",
        ModuleId.Wood => "砍树",
        ModuleId.Cooking => "批量烹饪",
        ModuleId.Dance => "跳舞",
        _ => "获取统计"
    };

    internal async Task<string?> ShutdownAsync()
    {
        var pending = running.Values.Select(run => run.Completion.Task).ToList();
        if (calibrationRun is { } calibration)
            pending.Add(calibration.Completion.Task);
        if (houseFamilyAutomationCompletion is { Task.IsCompleted: false } houseFamilyRun)
            pending.Add(houseFamilyRun.Task);
        StopForShutdown();
        try
        {
            await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (TimeoutException)
        {
            Log(LogLevel.Warning, "运行", "应用退出，部分任务尚未完成收尾");
        }
        return FinishShutdown();
    }

    public void Dispose()
    {
        StopForShutdown();
        FinishShutdown();
    }

    private void StopForShutdown()
    {
        if (disposed)
            return;

        disposed = true;
        staminaWorker?.Dispose();
        staminaWorker = null;
        StopAll();
        timer.Stop();
        capture.Dispose();
        ReleaseFishingInput();
    }

    private string? FinishShutdown()
    {
        lock (logWriteLock)
        {
            if (logDiskWritesStopped)
                return null;
            logDiskWritesStopped = true;
        }

        if (!settings.LogCleanupEnabled || settings.LogRetentionDays != 0 || CleanupLogs(0) is not { } failure)
            return null;

        var message = $"退出时清理日志失败：{failure}";
        Log(LogLevel.Warning, "日志", message);
        return message;
    }

    private sealed class SessionRun
    {
        public CancellationTokenSource Source { get; } = new();
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int showWoodSummaryOnStop;
        public bool ShowWoodSummaryOnStop
        {
            get => Volatile.Read(ref showWoodSummaryOnStop) != 0;
            set => Volatile.Write(ref showWoodSummaryOnStop, value ? 1 : 0);
        }
    }

    private sealed record Settings(WindowIdentity? Target, bool SafeMode, WindowRegion? Region, InferenceOptions Fish, InferenceOptions Line,
        bool BackgroundReel = false, FishingOptions? Fishing = null, JsonElement? Catalog = null, JsonElement? Templates = null,
        Dictionary<string, int>? CreatureTotals = null, bool RunAsAdministrator = false, string? SelectedFishingTemplate = null,
        ModuleHotkey? FishingHotkey = null, ModuleHotkey? RecognitionHotkey = null, string? AccentThemeKey = null,
        string? ThemeModeKey = null, bool LogCleanupEnabled = true, int LogRetentionDays = 0,
        bool OpenSourceNoticeSeen = false, ScreenshotMethod CaptureMethod = ScreenshotMethod.WindowsGraphicsCapture,
        WoodOptions? Wood = null, ModuleHotkey? WoodHotkey = null,
        CookingOptions? Cooking = null, ModuleHotkey? CookingHotkey = null,
        MainWindowCloseBehavior CloseBehavior = MainWindowCloseBehavior.Ask,
        InferenceOptions? Keng = null, PitCalibrationOptions? PitCalibration = null,
        bool PitCalibrationEnabled = false, bool RecognitionGroupByQuality = false,
        bool RunningStatusOverlayEnabled = false,
        RunningOverlayOptions? RunningOverlayAppearance = null,
        bool DanceOverlayEnabled = true,
        DanceOverlayOptions? DanceOverlayAppearance = null,
        string? SelectedHouseFamily = null,
        List<HouseFamilyTransferEntry>? HouseFamilyEntries = null,
        Guid? SelectedHouseFamilyEntryId = null,
        bool HouseFamilyOverlayEnabled = false,
        ModuleHotkey? HouseFamilyHotkey = null,
        ModuleHotkey? DanceHotkey = null,
        int DancePlaybackOffsetMilliseconds = 0,
        int DanceKeyPressMilliseconds = 40,
        int DanceKeyReleaseMilliseconds = 20,
        bool DanceAutoKeyEnabled = false,
#if PPAF_LITE
        bool FishingDiagnosticLog = false)
#else
        bool FishingDiagnosticLog = true)
#endif
    {
        public static Settings Default { get; } = new(null, false, DefaultOcrRegion,
            new(Backend.DirectML, 50), new(Backend.DirectML, 50));
    }
}
