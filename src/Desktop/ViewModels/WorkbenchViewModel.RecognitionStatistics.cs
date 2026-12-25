using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using XXB.Core.CreatureOcr;
using XXB.Desktop.Session;

namespace XXB.Desktop.ViewModels;

internal sealed partial class WorkbenchViewModel
{
    internal const string AllFishFilterKey = "all";
    internal const double HabitatBarMaximumWidth = 36;
    internal static readonly string[] KnownQualities = ["金色", "紫色", "蓝色", "白色"];
    private static readonly Brush GoldQualityBrush = CreateFrozenBrush(217, 154, 30);
    private static readonly Brush PurpleQualityBrush = CreateFrozenBrush(139, 92, 246);
    private static readonly Brush BlueQualityBrush = CreateFrozenBrush(59, 130, 246);
    private static readonly Brush WhiteQualityBrush = CreateFrozenBrush(154, 163, 178);
    internal static readonly Brush UnknownQualityBrush = CreateFrozenBrush(145, 150, 160);
    private static readonly Brush GoldQualityTintBrush = CreateFrozenBrush(255, 249, 232);
    private static readonly Brush PurpleQualityTintBrush = CreateFrozenBrush(247, 243, 255);
    private static readonly Brush BlueQualityTintBrush = CreateFrozenBrush(241, 247, 255);
    private static readonly Brush WhiteQualityTintBrush = CreateFrozenBrush(248, 249, 251);
    private static readonly Brush UnknownQualityTintBrush = CreateFrozenBrush(247, 248, 250);
    private static readonly Brush GoldQualityOutlineBrush = CreateFrozenBrush(231, 197, 106);
    private static readonly Brush PurpleQualityOutlineBrush = CreateFrozenBrush(196, 176, 238);
    private static readonly Brush BlueQualityOutlineBrush = CreateFrozenBrush(169, 201, 245);
    internal static readonly Brush WhiteQualityOutlineBrush = CreateFrozenBrush(216, 221, 230);
    private static readonly Brush GoldQualityTagBackgroundBrush = CreateFrozenBrush(253, 240, 204);
    private static readonly Brush PurpleQualityTagBackgroundBrush = CreateFrozenBrush(237, 229, 255);
    private static readonly Brush BlueQualityTagBackgroundBrush = CreateFrozenBrush(225, 237, 255);
    private static readonly Brush WhiteQualityTagBackgroundBrush = CreateFrozenBrush(238, 241, 245);
    private static readonly Brush GoldQualityTagTextBrush = CreateFrozenBrush(154, 107, 0);
    private static readonly Brush PurpleQualityTagTextBrush = CreateFrozenBrush(109, 79, 196);
    private static readonly Brush BlueQualityTagTextBrush = CreateFrozenBrush(47, 103, 199);
    private static readonly Brush WhiteQualityTagTextBrush = CreateFrozenBrush(92, 102, 117);
    private static readonly Brush GoldQualityTitleBrush = CreateFrozenBrush(59, 46, 18);
    private static readonly Brush PurpleQualityTitleBrush = CreateFrozenBrush(46, 36, 64);
    private static readonly Brush BlueQualityTitleBrush = CreateFrozenBrush(30, 45, 69);
    private static readonly Brush WhiteQualityTitleBrush = CreateFrozenBrush(43, 48, 56);
    private bool recognitionCumulativeScope;
    private bool recognitionHistoryScope;
    private string recognitionCardFilterKey = AllFishFilterKey;
    private bool hasLoadedRecognitionCardData;
    private IReadOnlyList<RecognitionDetailGroup>? lastRecognitionCardDetails;
    private IReadOnlyDictionary<string, string>? lastRecognitionRunShimmerScreenshots;
    private IReadOnlyDictionary<string, string>? lastRecognitionTotalShimmerScreenshots;
    private IReadOnlyList<RecognitionFishData> recognitionFishData = [];
    private IReadOnlyList<RecognitionCardFilter> recognitionAllFilters = [];
    private IReadOnlyList<RecognitionCardFilter> recognitionQualityFilters = [];
    private IReadOnlyList<RecognitionCardFilter> recognitionHabitatFilters = [];
    private IReadOnlyList<RecognitionFishCard> recognitionFishCards = [];

    public UiCommand SelectRecognitionCardFilter { get; private set; } = null!;
    public UiCommand OpenShimmerScreenshot { get; private set; } = null!;

    public bool RecognitionRunScopeSelected
    {
        get => !recognitionCumulativeScope && !recognitionHistoryScope;
        set
        {
            if (value)
                SetRecognitionCardScope(cumulative: false, history: false);
        }
    }

    public bool RecognitionCumulativeScopeSelected
    {
        get => recognitionCumulativeScope;
        set
        {
            if (value)
                SetRecognitionCardScope(cumulative: true, history: false);
        }
    }

    /// <summary>按运行记录筛选鱼获：位于本次运行与累计汇总中间的一段。</summary>
    public bool RecognitionHistoryScopeSelected
    {
        get => recognitionHistoryScope;
        set
        {
            if (value)
                SetRecognitionCardScope(cumulative: false, history: true);
        }
    }

    private RecognitionRunRecord? selectedRecognitionRun;
    private IReadOnlyList<RecognitionRunChoice> recognitionRunChoices = [];
    public IReadOnlyList<RecognitionRunRecord> RecognitionRunHistory => session.RecognitionRunHistory;
    public UiCommand SelectRecognitionRun { get; private set; } = null!;
    public IReadOnlyList<RecognitionRunChoice> RecognitionRunChoices => recognitionRunChoices;

    /// <summary>运行记录选中的某一次运行；未选择时默认最近一次。</summary>
    public RecognitionRunRecord? SelectedRecognitionRun
    {
        get
        {
            if (selectedRecognitionRun is null && session.RecognitionRunHistory.Count > 0)
                selectedRecognitionRun = session.RecognitionRunHistory[^1];
            return selectedRecognitionRun;
        }
        set
        {
            if (ReferenceEquals(selectedRecognitionRun, value))
                return;
            selectedRecognitionRun = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedRecognitionRun)));
            if (recognitionHistoryScope)
            {
                RefreshRecognitionCardLists();
                Recognition.Refresh();
            }
        }
    }

    public string RecognitionRunEfficiency =>
        FormatRecognitionEfficiency(RecognitionRunTotalCount, CurrentRecognitionRunDuration());

    public string RecognitionEfficiency =>
        FormatRecognitionEfficiency(RecognitionTotalCount, CurrentRecognitionDuration());

    /// <summary>汇总区标题：跟随当前范围——本次运行 / 选中的那一次运行记录 / 累计汇总。</summary>
    public string RecognitionSummaryTitle =>
        recognitionHistoryScope
            ? SelectedRecognitionRun is { } run ? $"第 {run.RunNumber} 次运行" : "运行记录"
            : recognitionCumulativeScope ? "累计汇总" : "本次运行";

    /// <summary>汇总区时长：运行记录范围下显示被选中那次运行的时长。</summary>
    public string RecognitionSummaryRuntime =>
        recognitionHistoryScope
            ? SelectedRecognitionRun is { } run ? FormatRuntime(run.EndedAt - run.StartedAt) : FormatRuntime(null)
            : recognitionCumulativeScope ? RecognitionRuntime : RecognitionRunRuntime;

    /// <summary>汇总区鱼获数：运行记录范围下显示被选中那次运行的鱼获数。</summary>
    public int RecognitionSummaryTotalCount =>
        recognitionHistoryScope
            ? SelectedRecognitionRun?.TotalCount ?? 0
            : recognitionCumulativeScope ? RecognitionTotalCount : RecognitionRunTotalCount;

    /// <summary>汇总区效率：运行记录范围下显示被选中那次运行的每小时鱼获数。</summary>
    public string RecognitionSummaryEfficiency =>
        recognitionHistoryScope
            ? SelectedRecognitionRun is { } run
                ? FormatRecognitionEfficiency(run.TotalCount, run.EndedAt - run.StartedAt)
                : FormatRecognitionEfficiency(0, null)
            : recognitionCumulativeScope ? RecognitionEfficiency : RecognitionRunEfficiency;

    public IReadOnlyList<RecognitionCardFilter> RecognitionAllFilters => recognitionAllFilters;
    public IReadOnlyList<RecognitionCardFilter> RecognitionQualityFilters => recognitionQualityFilters;
    public IReadOnlyList<RecognitionCardFilter> RecognitionHabitatFilters => recognitionHabitatFilters;
    public IReadOnlyList<RecognitionFishCard> RecognitionFishCards => recognitionFishCards;

    private void InitializeRecognitionStatistics()
    {
        SelectRecognitionCardFilter = new UiCommand(parameter =>
        {
            if (parameter is RecognitionCardFilter filter &&
                recognitionCardFilterKey != filter.Key)
            {
                recognitionCardFilterKey = filter.Key;
                RefreshRecognitionCardLists();
                Recognition.Refresh();
            }
        });
        OpenShimmerScreenshot = new UiCommand(OpenRecognitionShimmerScreenshot);
        SelectRecognitionRun = new UiCommand(parameter =>
        {
            if (parameter is RecognitionRunChoice choice)
                SelectedRecognitionRun = choice.Run;
        });
        RefreshRecognitionCardData();
    }

    private void OpenRecognitionShimmerScreenshot(object? parameter)
    {
        if (parameter is not string fishName ||
            recognitionFishData.FirstOrDefault(fish => fish.Name == fishName) is not { } fish ||
            CurrentShimmerScreenshotPath(fish) is not { } path)
            return;

        try
        {
            var dataDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(session.DataDirectory));
            var dataPrefix = dataDirectory + Path.DirectorySeparatorChar;
            var fullPath = Path.GetFullPath(path);
            if (!fullPath.StartsWith(dataPrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("截图路径不在用户数据目录中。");
            if (!File.Exists(fullPath))
                throw new FileNotFoundException("焕彩截图不存在。", fullPath);

            Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error)
        {
            var message = $"无法打开焕彩截图：{error.Message}";
            if (Application.Current?.MainWindow is { } owner)
                MessageBox.Show(owner, message, "焕彩截图", MessageBoxButton.OK, MessageBoxImage.Error);
            else
                MessageBox.Show(message, "焕彩截图", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SetRecognitionCardScope(bool cumulative, bool history)
    {
        if (recognitionCumulativeScope == cumulative && recognitionHistoryScope == history)
            return;
        recognitionCumulativeScope = cumulative;
        recognitionHistoryScope = history;
        RefreshRecognitionCardLists();
        Recognition.Refresh();
    }

    private void RefreshRecognitionCardData()
    {
        var details = session.RecognitionDetailGroups;
        var runShimmerScreenshots = session.RecognitionRunShimmerScreenshots;
        var totalShimmerScreenshots = session.RecognitionShimmerScreenshots;
        if (hasLoadedRecognitionCardData && ReferenceEquals(details, lastRecognitionCardDetails) &&
            ScreenshotPathsEqual(runShimmerScreenshots, lastRecognitionRunShimmerScreenshots) &&
            ScreenshotPathsEqual(totalShimmerScreenshots, lastRecognitionTotalShimmerScreenshots))
            return;

        var catalog = session.GetCatalog().GroupBy(entry => entry.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var counts = details.SelectMany(group => group.Rows)
            .GroupBy(row => row.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var runHistoryNames = session.RecognitionRunHistory
            .SelectMany(run => run.Counts.Keys)
            .ToHashSet(StringComparer.Ordinal);
        var fishNames = counts.Keys.Concat(runShimmerScreenshots.Keys)
            .Concat(totalShimmerScreenshots.Keys)
            .Concat(runHistoryNames)
            .Distinct(StringComparer.Ordinal);
        recognitionFishData = fishNames.Select(name =>
            {
                var rows = counts.GetValueOrDefault(name, []);
                var entries = catalog.GetValueOrDefault(name, []);
                var habitats = entries.Select(entry => entry.Habitat.Trim())
                    .Where(habitat => habitat.Length > 0 && habitat != "未收录")
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(habitat => habitat, StringComparer.CurrentCulture)
                    .ToArray();
                var qualities = entries.Select(entry => NormalizeQuality(entry.Quality))
                    .Where(quality => quality.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                var quality = qualities.Length == 1 ? qualities[0] : "未标注";
                return new RecognitionFishData(
                    name,
                    rows.Sum(row => row.RunCount),
                    rows.Sum(row => row.TotalCount),
                    habitats.Length == 0 ? ["未收录"] : habitats,
                    quality)
                {
                    RunShimmerScreenshotPath = runShimmerScreenshots.GetValueOrDefault(name),
                    TotalShimmerScreenshotPath = totalShimmerScreenshots.GetValueOrDefault(name)
                };
            })
            .Where(fish => fish.RunCount > 0 || fish.TotalCount > 0 ||
                fish.RunShimmerScreenshotPath is not null || fish.TotalShimmerScreenshotPath is not null ||
                runHistoryNames.Contains(fish.Name))
            .ToArray();

        lastRecognitionCardDetails = details;
        lastRecognitionRunShimmerScreenshots =
            new Dictionary<string, string>(runShimmerScreenshots, StringComparer.Ordinal);
        lastRecognitionTotalShimmerScreenshots =
            new Dictionary<string, string>(totalShimmerScreenshots, StringComparer.Ordinal);
        hasLoadedRecognitionCardData = true;
        if (!FilterExists(recognitionCardFilterKey))
            recognitionCardFilterKey = AllFishFilterKey;
        RefreshRecognitionCardLists();
    }

    private void RefreshRecognitionCardLists()
    {
        var fish = recognitionFishData
            .Where(item => CurrentCount(item) > 0 || CurrentShimmerScreenshotPath(item) is not null)
            .ToArray();
        var total = fish.Sum(CurrentCount);
        recognitionAllFilters =
        [
            new RecognitionCardFilter(AllFishFilterKey, "全部生物", total, false, false,
                recognitionCardFilterKey == AllFishFilterKey, UnknownQualityBrush,
                UnknownQualityBrush, 0, false)
        ];

        var qualities = KnownQualities.Concat(fish.Select(item => item.Quality)
                .Where(quality => !KnownQualities.Contains(quality, StringComparer.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(quality => quality, StringComparer.CurrentCulture))
            .Distinct(StringComparer.Ordinal);
        recognitionQualityFilters = qualities.Select(quality =>
        {
            var count = fish.Where(item => item.Quality == quality).Sum(CurrentCount);
            var brush = QualityBrush(quality);
            return new RecognitionCardFilter(QualityFilterKey(quality), ShortQuality(quality), count,
                true, false, recognitionCardFilterKey == QualityFilterKey(quality), brush,
                quality == "白色" ? WhiteQualityOutlineBrush : brush, 0,
                fish.Any(item => item.Quality == quality && CurrentShimmerScreenshotPath(item) is not null));
        }).ToArray();

        var habitatCounts = fish.SelectMany(item => item.Habitats
                .Select(habitat => (Habitat: habitat, Count: CurrentCount(item),
                    HasShimmer: CurrentShimmerScreenshotPath(item) is not null)))
            .GroupBy(item => item.Habitat, StringComparer.Ordinal)
            .Select(group => new
            {
                Habitat = group.Key,
                Count = group.Sum(item => item.Count),
                HasShimmer = group.Any(item => item.HasShimmer)
            })
            .ToArray();
        var maxHabitatCount = habitatCounts.Select(item => item.Count).DefaultIfEmpty().Max();
        recognitionHabitatFilters = habitatCounts
            .Select(item => new RecognitionCardFilter(HabitatFilterKey(item.Habitat), item.Habitat,
                item.Count, false, true, recognitionCardFilterKey == HabitatFilterKey(item.Habitat),
                UnknownQualityBrush, UnknownQualityBrush,
                maxHabitatCount == 0 ? 0 : Math.Max(3, HabitatBarMaximumWidth * item.Count / maxHabitatCount),
                item.HasShimmer))
            .OrderBy(item => item.Label == "未收录")
            .ThenByDescending(item => item.Count)
            .ThenBy(item => item.Label, StringComparer.CurrentCulture)
            .ToArray();

        var filteredFish = fish.Where(MatchesSelectedRecognitionFilter);
        var orderedFish = recognitionCardFilterKey == AllFishFilterKey
            ? filteredFish.OrderBy(item => QualitySortOrder(item.Quality))
                .ThenByDescending(CurrentCount)
                .ThenBy(item => item.Name, StringComparer.CurrentCulture)
            : filteredFish.OrderByDescending(CurrentCount)
                .ThenBy(item => item.Name, StringComparer.CurrentCulture);

        recognitionFishCards = orderedFish
            .Select(item =>
            {
                var brush = QualityBrush(item.Quality);
                return new RecognitionFishCard(item.Name, CurrentCount(item), item.Habitats,
                    item.Quality, brush, QualityTintBrush(item.Quality),
                    QualityOutlineBrush(item.Quality), QualityTitleBrush(item.Quality),
                    QualityTagBackgroundBrush(item.Quality), QualityTagTextBrush(item.Quality),
                    CurrentShimmerScreenshotPath(item) is not null, CurrentShimmerScreenshotPath(item));
            })
            .ToArray();
        RefreshRecognitionRunChoices();
    }

    /// <summary>运行记录平铺选项：最新的在最前，选中项高亮。</summary>
    private void RefreshRecognitionRunChoices()
    {
        var selected = SelectedRecognitionRun;
        recognitionRunChoices = session.RecognitionRunHistory
            .Reverse()
            .Select(run => new RecognitionRunChoice(
                $"第 {run.RunNumber} 次", run.TotalCount, run == selected, run))
            .ToArray();
    }

    internal static int QualitySortOrder(string quality)
    {
        var index = Array.IndexOf(KnownQualities, quality);
        return index < 0 ? KnownQualities.Length : index;
    }

    private bool FilterExists(string filterKey) =>
        filterKey == AllFishFilterKey ||
        recognitionFishData.Any(item =>
            filterKey == QualityFilterKey(item.Quality) ||
            item.Habitats.Any(habitat => filterKey == HabitatFilterKey(habitat)));

    private static bool ScreenshotPathsEqual(IReadOnlyDictionary<string, string> current,
        IReadOnlyDictionary<string, string>? previous) =>
        previous is not null && current.Count == previous.Count &&
        current.All(entry => previous.TryGetValue(entry.Key, out var path) &&
            string.Equals(path, entry.Value, StringComparison.OrdinalIgnoreCase));

    private bool MatchesSelectedRecognitionFilter(RecognitionFishData fish) =>
        recognitionCardFilterKey == AllFishFilterKey ||
        recognitionCardFilterKey == QualityFilterKey(fish.Quality) ||
        fish.Habitats.Any(habitat => recognitionCardFilterKey == HabitatFilterKey(habitat));

    private int CurrentCount(RecognitionFishData fish) =>
        recognitionCumulativeScope ? fish.TotalCount
        : recognitionHistoryScope ? SelectedRecognitionRun?.Counts.GetValueOrDefault(fish.Name) ?? 0
        : fish.RunCount;

    private string? CurrentShimmerScreenshotPath(RecognitionFishData fish) =>
        recognitionCumulativeScope ? fish.TotalShimmerScreenshotPath
        : recognitionHistoryScope ? null
        : fish.RunShimmerScreenshotPath;

    private static string QualityFilterKey(string quality) => $"quality:{quality}";
    private static string HabitatFilterKey(string habitat) => $"habitat:{habitat}";

    private static string NormalizeQuality(string? quality)
    {
        var normalized = quality?.Trim() ?? "";
        if (normalized.Length == 1 && normalized is "金" or "紫" or "蓝" or "白")
            normalized += "色";
        return normalized;
    }

    internal static string ShortQuality(string quality) =>
        quality.EndsWith('色') ? quality[..^1] : quality;

    internal static Brush QualityBrush(string quality) => quality switch
    {
        "金色" => GoldQualityBrush,
        "紫色" => PurpleQualityBrush,
        "蓝色" => BlueQualityBrush,
        "白色" => WhiteQualityBrush,
        _ => UnknownQualityBrush
    };

    internal static Brush QualityTintBrush(string quality) => quality switch
    {
        "金色" => GoldQualityTintBrush,
        "紫色" => PurpleQualityTintBrush,
        "蓝色" => BlueQualityTintBrush,
        "白色" => WhiteQualityTintBrush,
        _ => UnknownQualityTintBrush
    };

    internal static Brush QualityOutlineBrush(string quality) => quality switch
    {
        "金色" => GoldQualityOutlineBrush,
        "紫色" => PurpleQualityOutlineBrush,
        "蓝色" => BlueQualityOutlineBrush,
        "白色" => WhiteQualityOutlineBrush,
        _ => UnknownQualityBrush
    };

    internal static Brush QualityTagBackgroundBrush(string quality) => quality switch
    {
        "金色" => GoldQualityTagBackgroundBrush,
        "紫色" => PurpleQualityTagBackgroundBrush,
        "蓝色" => BlueQualityTagBackgroundBrush,
        "白色" => WhiteQualityTagBackgroundBrush,
        _ => UnknownQualityTintBrush
    };

    internal static Brush QualityTagTextBrush(string quality) => quality switch
    {
        "金色" => GoldQualityTagTextBrush,
        "紫色" => PurpleQualityTagTextBrush,
        "蓝色" => BlueQualityTagTextBrush,
        "白色" => WhiteQualityTagTextBrush,
        _ => UnknownQualityBrush
    };

    internal static Brush QualityTitleBrush(string quality) => quality switch
    {
        "金色" => GoldQualityTitleBrush,
        "紫色" => PurpleQualityTitleBrush,
        "蓝色" => BlueQualityTitleBrush,
        "白色" => WhiteQualityTitleBrush,
        _ => UnknownQualityBrush
    };

    private static Brush CreateFrozenBrush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }

    private TimeSpan? CurrentRecognitionRunDuration() =>
        recognitionRunStartedTimestamp is { } started
            ? Stopwatch.GetElapsedTime(started)
            : recognitionRunDuration;

    private TimeSpan? CurrentRecognitionDuration() =>
        recognitionStartedTimestamp is { } started
            ? (recognitionAccumulatedDuration ?? TimeSpan.Zero) + Stopwatch.GetElapsedTime(started)
            : recognitionAccumulatedDuration;

    private static string FormatRecognitionEfficiency(int count, TimeSpan? duration)
    {
        var hours = duration?.TotalHours ?? 0;
        var hourlyCount = hours <= 0 ? 0 : count / hours;
        return $"{hourlyCount.ToString("0.0", CultureInfo.CurrentCulture)} /小时";
    }

    private sealed record RecognitionFishData(string Name, int RunCount, int TotalCount,
        IReadOnlyList<string> Habitats, string Quality)
    {
        public string? RunShimmerScreenshotPath { get; init; }
        public string? TotalShimmerScreenshotPath { get; init; }
    }
}

internal sealed record RecognitionFishCard(
    string Name,
    int Count,
    IReadOnlyList<string> Habitats,
    string Quality,
    Brush QualityBrush,
    Brush QualityTintBrush,
    Brush QualityOutlineBrush,
    Brush QualityTitleBrush,
    Brush HabitatTagBackgroundBrush,
    Brush HabitatTagTextBrush,
    bool HasShimmer,
    string? ShimmerScreenshotPath)
{
    public string HabitatSummary => string.Join(" · ", Habitats);
}

internal sealed record RecognitionCardFilter(
    string Key,
    string Label,
    int Count,
    bool IsQuality,
    bool IsHabitat,
    bool IsSelected,
    Brush MarkerBrush,
    Brush MarkerOutlineBrush,
    double BarWidth,
    bool HasShimmer);

internal sealed record RecognitionRunChoice(
    string Title,
    int Count,
    bool IsSelected,
    RecognitionRunRecord Run)
{
    public string ToolTip => Run.Label + (Run.ShimmerCount > 0 ? $" · 焕彩 {Run.ShimmerCount} 次" : "");
}
