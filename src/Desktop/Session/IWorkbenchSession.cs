using System.IO;
using XXB.Core.Abstractions;
using XXB.Core.CreatureOcr;
using XXB.Core.Cooking;
using XXB.Core.Fishing;
using XXB.Core.Woodcutting;
using XXB.Desktop.Themes;
using XXB.Windows.Inference;

namespace XXB.Desktop.Session;

internal enum ModuleId { Fishing, Recognition, Wood, Cooking, Dance }
internal enum InferenceTask { Detection, LineSegmentation, Keng }
internal enum Backend { CPU = 0, DirectML = 1, CUDA = 2, TensorRT = 3 }
internal enum ScreenshotMethod { PrintWindow, WindowsGraphicsCapture }
internal enum MainWindowCloseBehavior { Ask, Exit, HideToTray }
internal enum LogLevel { Normal, Warning, Error }

internal sealed record WindowTarget(string Id, string Name);
internal sealed record ModuleState(ModuleId Id, bool IsRunning, string Phase,
    int CurrentRow = 0, int CurrentTree = 0, int CompletedTreeCount = 0,
    long PlannedTreeCount = 0, int CookingBatchCount = 0);
internal sealed record InferenceOptions(Backend Backend, int Threshold, string Model = "");
internal sealed record LogEntry(DateTime Time, LogLevel Level, string Source, string Message, long Sequence);
internal sealed record RecognitionCount(string Name, int Count);
internal sealed record RecognitionCountGroup(string Habitat, IReadOnlyList<RecognitionCount> Counts)
{
    public int TotalCount => Counts.Sum(count => count.Count);
}
/// <summary>统计明细的一行：本次运行计数与累计计数并列。</summary>
internal sealed record RecognitionDetailRow(string Name, int RunCount, int TotalCount);
/// <summary>统计明细的一类（按栖息地分组），带本次与累计的合计。</summary>
internal sealed record RecognitionDetailGroup(string Habitat, IReadOnlyList<RecognitionDetailRow> Rows)
{
    public int RunTotal => Rows.Sum(row => row.RunCount);
    public int TotalCount => Rows.Sum(row => row.TotalCount);
}
internal sealed record FishingPreset(FishingOptions Options, InferenceOptions Detection, InferenceOptions Line,
    bool BackgroundReel, WindowRegion? Recognition = null, bool KeepInferenceDevices = false);

internal interface IWorkbenchSession
{
    event EventHandler? Changed;
    event Action<LogEntry>? LogAdded;
    IReadOnlyList<WindowTarget> Targets { get; }
    WindowTarget Target { get; }
    bool SafeMode { get; }
    bool RunAsAdministrator => false;
    ScreenshotMethod CaptureMethod => ScreenshotMethod.PrintWindow;
    string CaptureMethodStatus => "";
    void SetCaptureMethod(ScreenshotMethod method) { }
    string ThemeModeKey => ThemeManager.DefaultKey;
    void SetThemeModeKey(string key) { }
    string AccentThemeKey => AccentThemeManager.DefaultKey;
    void SetAccentThemeKey(string key) { }
    bool PreviewVisible { get; }
    WindowIdentity? FloatingOverlayTarget => null;
    bool CalibrationRunning => false;
    bool SupportsCalibration => false;
    YoloModelCatalog ModelCatalog => YoloModelCatalog.Application;
    bool CanApplyCalibration => false;
    string CalibrationStatus => "";
    void SetCalibration(bool enabled) { }
    void ApplyCalibration() { }
    bool PitCalibrationRunning => false;
    bool PitCalibrationEnabled => false;
    string PitCalibrationStatus => "";
    PitCalibrationFrame? PitCalibrationPreview => null;
    PitCalibrationOptions PitCalibrationOptions => new();
    bool CanEditPitCalibration => true;
    void SetPitCalibration(bool enabled) { }
    void SetPitCalibrationEnabled(bool enabled) { }
    void SetPitCalibrationOptions(PitCalibrationOptions options) { }
    CapturedFrame? PreviewFrame => null;
    CapturedFrame? LatestCapturedFrame => null;
    FishingPreviewFrame? FishingPreview => null;
    string PreviewStatus => "";
    PreviewPreferences PreviewPreferences => new();
    void SavePreviewPreferences(PreviewPreferences preferences) { }
    string DataDirectory => "data";
    string LogDirectory => "data/logs";
    bool LogCleanupEnabled => true;
    int LogRetentionDays => 0;
#if PPAF_LITE
    bool FishingDiagnosticsAvailable => false;
    bool FishingDiagnosticLogEnabled => false;
#else
    bool FishingDiagnosticsAvailable => true;
    bool FishingDiagnosticLogEnabled => true;
#endif
    void SetFishingDiagnosticLogEnabled(bool enabled) { }
    void SetLogCleanupEnabled(bool enabled) { }
    void SetLogRetentionDays(int days) { }
    bool RunningStatusOverlayEnabled => false;
    void SetRunningStatusOverlayEnabled(bool enabled) { }
    bool DanceOverlayEnabled => true;
    void SetDanceOverlayEnabled(bool enabled) { }
    bool DanceAutoKeyEnabled => false;
    void SetDanceAutoKeyEnabled(bool enabled) { }
    DanceTimelineSnapshot? DanceTimeline => null;
    int DancePlaybackOffsetMilliseconds => 0;
    void SetDancePlaybackOffsetMilliseconds(int milliseconds) { }
    int DanceKeyPressMilliseconds => 40;
    void SetDanceKeyPressMilliseconds(int milliseconds) { }
    int DanceKeyReleaseMilliseconds => 20;
    void SetDanceKeyReleaseMilliseconds(int milliseconds) { }
    RunningOverlayOptions RunningOverlayAppearance => RunningOverlayOptions.Default;
    void SetRunningOverlayAppearance(RunningOverlayOptions options) { }
    DanceOverlayOptions DanceOverlayAppearance => DanceOverlayOptions.Default;
    void SetDanceOverlayAppearance(DanceOverlayOptions options) { }
    string SelectedHouseFamily => HouseFamilyAutomationCatalog.DefaultFamily;
    IReadOnlyList<HouseFamilyTransferEntry> HouseFamilyEntries => [];
    HouseFamilyTransferEntry? SelectedHouseFamilyEntry => null;
    bool HouseFamilyOverlayEnabled => false;
    ModuleHotkey? HouseFamilyHotkey => SelectedHouseFamilyEntry?.Hotkey;
    bool HouseFamilyAutomationRunning => false;
    bool CanSelectHouseFamily => !HouseFamilyAutomationRunning;
    bool CanDeleteHouseFamilyEntry => false;
    bool CanStartHouseFamilyAutomation => false;
    string HouseFamilyAutomationStatus => "当前会话不支持家庭自动化";
    void SetSelectedHouseFamily(string family) { }
    void SelectHouseFamilyEntry(Guid? id) { }
    void AddHouseFamilyEntry() { }
    void DeleteSelectedHouseFamilyEntry() { }
    void DeleteHouseFamilyEntry(Guid entryId) { }
    void SetHouseFamilyEntryFamily(Guid entryId, string family) { }
    void SetSelectedHouseFamilyNote(string note) { }
    void SetHouseFamilyEntryNote(Guid entryId, string note) { }
    void SetHouseFamilyOverlayEnabled(bool enabled) { }
    void SetHouseFamilyHotkey(ModuleHotkey? hotkey) { }
    void SetHouseFamilyEntryHotkey(Guid entryId, ModuleHotkey? hotkey) { }
    void StartHouseFamilyAutomation(Guid? entryId = null) { }
    void StopHouseFamilyAutomation() { }
    void OpenLogDirectory() { }
    WindowRegion Region => new(115, 606, 114, 36);
    bool BackgroundReel => false;
    void SetBackgroundReel(bool enabled) { }
    IReadOnlyList<string> FishingTemplates => [];
    string? SelectedFishingTemplate => null;
    void ApplyFishingTemplate(string name) { }
    FishingPreset CurrentFishingPreset => new(FishingOptions, GetInference(InferenceTask.Detection),
        GetInference(InferenceTask.LineSegmentation), BackgroundReel, Region);
    FishingPreset? ReadFishingTemplate(string name) => null;
    void SaveFishingTemplate(string name, bool overwrite) { }
    void RenameFishingTemplate(string name, string newName) { }
    void DeleteFishingTemplate(string name) { }
    void SetRegion(WindowRegion region) { }
    string? ApplyRegion(RecognitionRegion kind, WindowRegion region);
    bool IsRegionFrameCurrent(CapturedFrame frame) => true;
    void RefreshTargets() { }
    bool HasCatalogEditor => false;
    IReadOnlyList<CatalogEntry> GetCatalog() => [];
    void SaveCatalog(IReadOnlyList<CatalogEntry> entries) { }
    bool RecognitionGroupByQuality => false;
    string? LatestRecognizedFish => null;
    IReadOnlyDictionary<string, string> RecognitionShimmerScreenshots => new Dictionary<string, string>();
    IReadOnlyDictionary<string, string> RecognitionRunShimmerScreenshots => new Dictionary<string, string>();
    void SetRecognitionGroupByQuality(bool enabled) { }
    PatrolMethod PatrolMethod => PatrolMethod.WhiteLine;
    void SetPatrolMethod(PatrolMethod method) { }
    FishingOptions FishingOptions => new();
    void SetFishingOptions(FishingOptions options) { }
    /// <summary>本次钓鱼运行已钓获数量；不支持时为 0。</summary>
    int FishingCaughtCount => 0;
    /// <summary>按运行次数保存的获取识别统计历史；不支持时为空。</summary>
    IReadOnlyList<RecognitionRunRecord> RecognitionRunHistory => [];
    WoodOptions WoodOptions => new();
    void SetWoodOptions(WoodOptions options) { }
    CookingOptions CookingOptions => new();
    void SetCookingOptions(CookingOptions options) { }
    bool WoodPaused => false;
    void ToggleWoodPause() { }
    IReadOnlyList<LogEntry> Logs { get; }
    IReadOnlyList<RecognitionCountGroup> RecognitionGroups { get; }
    /// <summary>本次运行（一次启停）的识别统计；不支持时为空。</summary>
    IReadOnlyList<RecognitionCountGroup> RecognitionRunGroups => [];
    /// <summary>本次钓鱼运行中检测到的焕彩鱼数量。</summary>
    int RecognitionRunShimmerCount => 0;
    /// <summary>明细：本次运行与累计并列，供统计页表格使用。</summary>
    IReadOnlyList<RecognitionDetailGroup> RecognitionDetailGroups => [];
    /// <summary>清空「本次运行」与「本进程累计」计数；历史总量不受影响。</summary>
    void ClearRecognitionCounts() { }
    ModuleState GetModule(ModuleId module);
    ModuleHotkey? GetModuleHotkey(ModuleId module);
    void SetModuleHotkey(ModuleId module, ModuleHotkey? hotkey);
    InferenceOptions GetInference(InferenceTask task);
    void SetModuleRunning(ModuleId module, bool running);
    void SelectTarget(WindowTarget target);
    void SetInference(InferenceTask task, InferenceOptions options);
    void SetSafeMode(bool enabled);
    void SetRunAsAdministrator(bool enabled) { }
    void SetPreview(bool enabled);
    void StopAll();
}

internal static class WorkbenchInference
{
    internal static (string Path, OnnxBackend Backend, string CacheDirectory) ResolveYolo(
        this IWorkbenchSession session, YoloModelKind kind, string model, Backend backend) =>
        (session.ModelCatalog.RequirePath(kind, model), backend switch
        {
            Backend.CPU => OnnxBackend.CPU,
            Backend.DirectML => OnnxBackend.DirectML,
            Backend.CUDA => OnnxBackend.CUDA,
            Backend.TensorRT => OnnxBackend.TensorRT,
            _ => throw new ArgumentOutOfRangeException(nameof(backend))
        }, Path.Combine(session.DataDirectory, "cache", "tensorrt"));
}
