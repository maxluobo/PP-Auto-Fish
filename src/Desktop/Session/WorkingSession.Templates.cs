using System.IO;
using System.Text.Json;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Windows.Storage;

namespace XXB.Desktop.Session;

internal sealed partial class WorkingSession
{
    private sealed record FishingTemplateEntry(string Name, JsonElement? Legacy, FishingPreset? Preset);
    private static readonly WindowRegion BuiltinStaminaRegion = new(1528, 833, 27, 46);
    private static readonly WindowRegion PreviousBuiltinStaminaRegion = new(1561, 886, 41, 31);
    private const int PreviousDefaultBiteCaptureIntervalMilliseconds = 5;
    private const int PreviousDefaultCastArrival = 50;
    /// <summary>拖漂移动速度的上一个内置默认值，仅用于把内置模板迁到新的 1200。</summary>
    private const int PreviousDefaultCastDragSpeed = 800;
    /// <summary>旧的「寻路时找鱼」纵向起点与旧的鼠标发送周期，仅用于把内置模板迁到新默认值。</summary>
    private static readonly WindowRegion PreviousDefaultPatrolFindRegion =
        new(0, 211, WindowRegion.ReferenceWidth, 469);
    private static readonly WindowRegion PreviousDefaultLakePatrolFindRegion =
        new(0, 150, WindowRegion.ReferenceWidth, 469);
    private static readonly WindowRegion BuiltinLakePatrolFindRegion = new(200, 150, 1720, 470);
    private const int PreviousDefaultMouseStepMilliseconds = 8;
    /// <summary>停巡线命中率的上一个默认值（70%），仅用于把内置模板迁到新的 50%。</summary>
    private const int PreviousDefaultSightingHitPercent = 70;
    /// <summary>短按 W 时长的上一个默认值（150ms），仅用于把内置模板迁到新的 600。</summary>
    private const int PreviousDefaultForwardMilliseconds = 150;
    /// <summary>抛竿等圈超时的上一个默认值（1.0s），仅用于把内置模板迁到新的 0.7。</summary>
    private const double PreviousDefaultFloatTimeout = 1.0;
    /// <summary>检测环内径的上一个默认值（60），仅用于把内置模板迁到新的 150。</summary>
    private const int PreviousDefaultWhiteLineInnerRadius = 60;
    /// <summary>范围扩张的上一个默认值（182），仅用于把配置与内置模板迁到新的 50。</summary>
    private const int PreviousDefaultWhiteLineRadiusGrowth = 182;
    /// <summary>月卡搜索区域的旧默认值，仅用于把配置与内置模板迁到整幅宽度。</summary>
    private static readonly WindowRegion PreviousDefaultMonthCardRegion = new(1100, 580, 130, 120);
    internal const int BuiltinPresetVersion = 24;
    private const string ReelOnlyTemplateName = "仅识别拉线（后台）";
    private const string DefaultFishingTemplateName = ReelOnlyTemplateName;

    private void InitializeFishingTemplates(bool migrateSettings, bool firstRun)
    {
        var migrateTemplates = false;
        var savedTemplates = settings.Templates ?? store.Read<JsonElement?>("config/legacy-templates.json");
        if (savedTemplates is { } document)
            SetFishingTemplates(ReadFishingTemplates(document, out migrateTemplates));
        var version = ReadBuiltinVersion(settings.Templates);
        if (version < BuiltinPresetVersion)
        {
            templates = MigrateBuiltinStaminaRegions(templates);
            templates = MigrateBuiltinBiteCaptureIntervals(templates);
            templates = MigrateBuiltinCastArrivals(templates);
            templates = MigrateBuiltinFindRegionAndMouseStep(templates);
            templates = MigrateBuiltinSightingHitPercent(templates);
            templates = MigrateBuiltinCastDragSpeeds(templates);
            templates = MigrateBuiltinForwardMilliseconds(templates);
            templates = MigrateBuiltinFloatTimeout(templates);
            templates = MigrateBuiltinDockTimings(templates);
            templates = MigrateBuiltinWhiteLineInnerRadius(templates);
            templates = MigrateBuiltinWhiteLineRadiusGrowth(templates);
            templates = MigrateBuiltinMonthCardRegion(templates);
            templates = MigrateBuiltinWhiteLineSector(templates);
            templates = MigrateBuiltinWhiteLineRing(templates);
            templates = MigrateBuiltinCenterRange(templates);
            templates = MigrateBuiltinWhiteLineTurn(templates);
            templates = MigrateBuiltinLakeDefaults(templates);
            migrateTemplates = true;
        }
        var builtins = CreateBuiltinPresets(version);
        var addBuiltins = builtins.Length > 0;
        if (addBuiltins)
            SetFishingTemplates(templates.Concat(builtins)
                .DistinctBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray());

        var selected = ResolveFishingTemplate(templates, SelectedFishingTemplate);
        if (!addBuiltins && !migrateSettings && !migrateTemplates && selected == SelectedFishingTemplate)
            return;

        var candidate = settings with
        {
            Templates = WriteFishingTemplates(templates, Math.Max(version, BuiltinPresetVersion)),
            SelectedFishingTemplate = selected
        };
        if (firstRun && savedTemplates is null && selected is not null && ReadFishingTemplate(selected) is { } preset)
            candidate = WithFishingPreset(candidate, preset);
        settings = candidate;
        store.Write(SettingsFile, candidate);
    }

    private static string? ResolveFishingTemplate(IReadOnlyList<FishingTemplateEntry> entries, string? selected) =>
        entries.FirstOrDefault(item => string.Equals(item.Name, selected, StringComparison.OrdinalIgnoreCase))?.Name ??
        entries.FirstOrDefault(item => string.Equals(item.Name, DefaultFishingTemplateName, StringComparison.OrdinalIgnoreCase))?.Name ??
        entries.FirstOrDefault()?.Name;

    private static FishingTemplateEntry[] CreateBuiltinPresets(int version)
    {
        // Use the shipped legacy presets, independent of the user's current settings.
        var lake = new FishingOptions
        {
            RightEnd = 70,
            MouseScaleX = 3.2,
            Find = new(TurnSpeed: 1500)
            {
                GeneralRegion = new(0, 108, 1920, 972),
                PatrolRegion = BuiltinLakePatrolFindRegion,
                SightingWindowMilliseconds = 500,
                SightingHitPercent = 30
            },
            StaminaVision = new() { Region = BuiltinStaminaRegion },
            LineTurn = 150,
            WhiteLine = new(FeetX: 1000, FeetY: 740, InnerRadius: 150, OuterRadius: 531, RadiusGrowth: 50, FeetGap: 58, MinimumPoints: 86,
                MaximumHalfWidth: 35, TopComponents: 2, Arc: 110, ArcStart: 105, ResumeFrom: 133, ResumeTo: 165,
                InnerRing: true),
            ReelVision = new() { BiteRegion = new(206, 123, 1531, 724) },
            CastMotion = new(DragSpeed: 1200),
            Coastline = new(TurnSpeed: 4500)
        };
        var sea = lake with
        {
            PatrolMethod = PatrolMethod.Coastline,
            Find = lake.Find with
            {
                PatrolRegion = new(0, 150, WindowRegion.ReferenceWidth, 469),
                SightingWindowMilliseconds = FindFishOptions.DefaultSightingWindowMilliseconds,
                SightingHitPercent = FindFishOptions.DefaultSightingHitPercent
            },
            WhiteLine = lake.WhiteLine with { FeetX = 960, FeetY = 680 },
            ReelVision = lake.ReelVision with { TensionRegion = new(400, 300, 1131, 350) },
            Coastline = new(TargetX: 43, DockCooldown: 0, TurnSpeed: 1400, MinimumTurnSpeed: 900)
        };
        // 内置预设不绑定具体模型文件：留空由目录内容自动选择，换模型无需改代码。
        var line = Settings.Default.Line;
        var presets = new List<FishingTemplateEntry>();
        if (version < 1)
        {
            presets.Add(new("海钓", null,
                new(sea, Settings.Default.Fish, line, false, KeepInferenceDevices: true)));
            presets.Add(new("湖钓", null,
                new(lake with { WhiteLine = lake.WhiteLine with { FeetY = 740 } },
                    Settings.Default.Fish, line, false, KeepInferenceDevices: true)));
        }
        if (version < 2)
        {
            var reelOnly = sea with { AutoPatrol = false, AutoFind = false, Cast = false };
            presets.Add(new(ReelOnlyTemplateName, null,
                new(reelOnly, Settings.Default.Fish, line, true, KeepInferenceDevices: true)));
        }
        return presets.ToArray();
    }

    private static FishingTemplateEntry[] MigrateBuiltinStaminaRegions(IReadOnlyList<FishingTemplateEntry> entries) =>
        entries.Select(item =>
        {
            if (item.Name is not ("海钓" or "湖钓" or ReelOnlyTemplateName) ||
                item.Preset is not { } preset)
                return item;

            var stamina = preset.Options.StaminaVision ?? new();
            if (stamina.Region.Normalize() != PreviousBuiltinStaminaRegion)
                return item;

            return item with
            {
                Preset = preset with
                {
                    Options = preset.Options with
                    {
                        StaminaVision = stamina with { Region = BuiltinStaminaRegion }
                    }
                }
            };
        }).ToArray();

    private static FishingTemplateEntry[] MigrateBuiltinBiteCaptureIntervals(IReadOnlyList<FishingTemplateEntry> entries) =>
        entries.Select(item =>
        {
            if (item.Name is not ("海钓" or "湖钓" or ReelOnlyTemplateName) ||
                item.Preset is not { } preset ||
                preset.Options.BiteCaptureIntervalMilliseconds != PreviousDefaultBiteCaptureIntervalMilliseconds)
                return item;

            return item with
            {
                Preset = preset with
                {
                    Options = preset.Options with
                    {
                        BiteCaptureIntervalMilliseconds = FishingOptions.DefaultBiteCaptureIntervalMilliseconds
                    }
                }
            };
        }).ToArray();

    private static FishingTemplateEntry[] MigrateBuiltinCastArrivals(IReadOnlyList<FishingTemplateEntry> entries) =>
        entries.Select(item =>
        {
            if (item.Name is not ("海钓" or "湖钓" or ReelOnlyTemplateName) ||
                item.Preset is not { Options.CastMotion: { Arrival: PreviousDefaultCastArrival } cast } preset)
                return item;

            return item with
            {
                Preset = preset with
                {
                    Options = preset.Options with
                    {
                        CastMotion = cast with { Arrival = FishingOptions.DefaultCastArrival }
                    }
                }
            };
        }).ToArray();

    /// <summary>
    /// 内置模板的「寻路时找鱼」纵向起点与鼠标发送周期改用新默认值：
    /// 只迁移仍然等于旧默认值的项，用户自己调过的值保持不动。
    /// </summary>
    private static FishingTemplateEntry[] MigrateBuiltinFindRegionAndMouseStep(
        IReadOnlyList<FishingTemplateEntry> entries) =>
        entries.Select(item =>
        {
            if (item.Name is not ("海钓" or "湖钓" or ReelOnlyTemplateName) ||
                item.Preset is not { } preset)
                return item;

            var options = preset.Options;
            if (options.Find?.PatrolRegion.Normalize() == PreviousDefaultPatrolFindRegion)
                options = options with
                {
                    Find = options.Find with { PatrolRegion = new FindFishOptions().PatrolRegion }
                };

            var coast = options.Coastline;
            if (coast is { MouseStepMilliseconds: PreviousDefaultMouseStepMilliseconds })
                options = options with
                {
                    Coastline = coast with { MouseStepMilliseconds = new CoastlineOptions().MouseStepMilliseconds }
                };

            return ReferenceEquals(options, preset.Options) ? item : item with { Preset = preset with { Options = options } };
        }).ToArray();

    /// <summary>内置模板的停巡线命中率默认值从 70% 调成 50%；只迁移仍是旧默认值的项。</summary>
    private static FishingTemplateEntry[] MigrateBuiltinSightingHitPercent(
        IReadOnlyList<FishingTemplateEntry> entries) =>
        entries.Select(item =>
        {
            if (item.Name is not ("海钓" or "湖钓" or ReelOnlyTemplateName) ||
                item.Preset is not { Options.Find: { SightingHitPercent: PreviousDefaultSightingHitPercent } find } preset)
                return item;

            return item with
            {
                Preset = preset with
                {
                    Options = preset.Options with
                    {
                        Find = find with { SightingHitPercent = FindFishOptions.DefaultSightingHitPercent }
                    }
                }
            };
        }).ToArray();

    /// <summary>内置模板的拖漂移动速度从 800 调到 1200；只迁移仍是旧内置值的项。</summary>
    private static FishingTemplateEntry[] MigrateBuiltinCastDragSpeeds(
        IReadOnlyList<FishingTemplateEntry> entries) =>
        entries.Select(item =>
        {
            if (item.Name is not ("海钓" or "湖钓" or ReelOnlyTemplateName) ||
                item.Preset is not { Options.CastMotion: { DragSpeed: PreviousDefaultCastDragSpeed } cast } preset)
                return item;

            return item with
            {
                Preset = preset with
                {
                    Options = preset.Options with
                    {
                        CastMotion = cast with { DragSpeed = new CastMotionOptions().DragSpeed }
                    }
                }
            };
        }).ToArray();

    private static FishingTemplateEntry[] MigrateBuiltinForwardMilliseconds(
        IReadOnlyList<FishingTemplateEntry> entries) =>
        entries.Select(item =>
        {
            if (item.Name is not ("海钓" or "湖钓" or ReelOnlyTemplateName) ||
                item.Preset is not { Options.ForwardMilliseconds: PreviousDefaultForwardMilliseconds } preset)
                return item;

            return item with
            {
                Preset = preset with
                {
                    Options = preset.Options with
                    {
                        ForwardMilliseconds = FishingOptions.DefaultForwardMilliseconds
                    }
                }
            };
        }).ToArray();

    private static FishingTemplateEntry[] MigrateBuiltinFloatTimeout(
        IReadOnlyList<FishingTemplateEntry> entries) =>
        entries.Select(item =>
        {
            if (item.Name is not ("海钓" or "湖钓" or ReelOnlyTemplateName) ||
                item.Preset is not { Options.FloatTimeout: PreviousDefaultFloatTimeout } preset)
                return item;

            return item with
            {
                Preset = preset with
                {
                    Options = preset.Options with { FloatTimeout = FishingOptions.DefaultFloatTimeout }
                }
            };
        }).ToArray();

    private static FishingTemplateEntry[] MigrateBuiltinDockTimings(
        IReadOnlyList<FishingTemplateEntry> entries) =>
        entries.Select(item =>
        {
            if (item.Name is not ("海钓" or "湖钓" or ReelOnlyTemplateName) ||
                item.Preset is not { } preset)
                return item;

            var defaults = new CoastlineOptions();
            return item with
            {
                Preset = preset with
                {
                    Options = preset.Options with
                    {
                        Coastline = preset.Options.Coastline with
                        {
                            DockBack = defaults.DockBack,
                            DockRight = defaults.DockRight,
                            DockForward = defaults.DockForward
                        }
                    }
                }
            };
        }).ToArray();

    private static FishingTemplateEntry[] MigrateBuiltinWhiteLineInnerRadius(
        IReadOnlyList<FishingTemplateEntry> entries) =>
        entries.Select(item =>
        {
            if (item.Name is not ("海钓" or "湖钓" or ReelOnlyTemplateName) ||
                item.Preset is not { } preset ||
                preset.Options.WhiteLine is not { InnerRadius: PreviousDefaultWhiteLineInnerRadius } whiteLine)
                return item;

            return item with
            {
                Preset = preset with
                {
                    Options = preset.Options with { WhiteLine = whiteLine with { InnerRadius = 150 } }
                }
            };
        }).ToArray();

    private static FishingTemplateEntry[] MigrateBuiltinWhiteLineRadiusGrowth(
        IReadOnlyList<FishingTemplateEntry> entries) =>
        entries.Select(item =>
        {
            if (item.Name is not ("海钓" or "湖钓" or ReelOnlyTemplateName) ||
                item.Preset is not { } preset ||
                preset.Options.WhiteLine is not { RadiusGrowth: PreviousDefaultWhiteLineRadiusGrowth } whiteLine)
                return item;

            return item with
            {
                Preset = preset with
                {
                    Options = preset.Options with { WhiteLine = whiteLine with { RadiusGrowth = 50 } }
                }
            };
        }).ToArray();

    private static FishingTemplateEntry[] MigrateBuiltinCenterRange(
        IReadOnlyList<FishingTemplateEntry> entries) =>
        entries.Select(item =>
        {
            // 居中区间回到 40~60：内置条目若还是上一轮的 45~55 就改回来；用户自建模板不动。
            if (item.Name is not ("海钓" or "湖钓" or ReelOnlyTemplateName) ||
                item.Preset is not { } preset ||
                preset.Options is not { LeftEnd: 45, RightStart: 55 })
                return item;

            return item with
            {
                Preset = preset with
                {
                    Options = preset.Options with { LeftEnd = 40, RightStart = 60 }
                }
            };
        }).ToArray();

    private static FishingTemplateEntry[] MigrateBuiltinWhiteLineTurn(
        IReadOnlyList<FishingTemplateEntry> entries) =>
        entries.Select(item =>
        {
            // 内置条目仍是旧默认（每帧转动量 120 / 转向衰减 60%）时改成新默认 150 / 4%；用户自建模板不动。
            if (item.Name is not ("海钓" or "湖钓" or ReelOnlyTemplateName) ||
                item.Preset is not { } preset)
                return item;

            var options = preset.Options;
            var changed = false;
            if (options.LineTurn == 120)
            {
                options = options with { LineTurn = 150 };
                changed = true;
            }
            if (options.WhiteLine.TurnDecayPercent == 60)
            {
                options = options with { WhiteLine = options.WhiteLine with { TurnDecayPercent = 4 } };
                changed = true;
            }
            return changed ? item with { Preset = preset with { Options = options } } : item;
        }).ToArray();

    private static FishingTemplateEntry[] MigrateBuiltinLakeDefaults(
        IReadOnlyList<FishingTemplateEntry> entries) =>
        entries.Select(item =>
        {
            if (item.Name != "湖钓" ||
                item.Preset is not { } preset)
                return item;

            var options = preset.Options;
            var changed = false;
            var whiteLine = options.WhiteLine;
            if (whiteLine.FeetX == 960)
            {
                whiteLine = whiteLine with { FeetX = 1000 };
                changed = true;
            }
            if (whiteLine.FeetY == 680)
            {
                whiteLine = whiteLine with { FeetY = 740 };
                changed = true;
            }
            if (changed)
                options = options with { WhiteLine = whiteLine };

            var find = options.Find;
            if (find is not null)
            {
                if (find.PatrolRegion.Normalize() == PreviousDefaultLakePatrolFindRegion)
                {
                    find = find with { PatrolRegion = BuiltinLakePatrolFindRegion };
                    changed = true;
                }
                if (find.SightingWindowMilliseconds == FindFishOptions.DefaultSightingWindowMilliseconds)
                {
                    find = find with { SightingWindowMilliseconds = 500 };
                    changed = true;
                }
                if (find.SightingHitPercent == FindFishOptions.DefaultSightingHitPercent)
                {
                    find = find with { SightingHitPercent = 30 };
                    changed = true;
                }
                if (!ReferenceEquals(find, options.Find))
                    options = options with { Find = find };
            }

            return changed ? item with { Preset = preset with { Options = options } } : item;
        }).ToArray();

    private static FishingTemplateEntry[] MigrateBuiltinWhiteLineRing(
        IReadOnlyList<FishingTemplateEntry> entries) =>
        entries.Select(item =>
        {
            // 内置条目仍是旧默认「外圈」时改成「内圈」；用户自建模板不动。
            if (item.Name is not ("海钓" or "湖钓" or ReelOnlyTemplateName) ||
                item.Preset is not { } preset ||
                preset.Options.WhiteLine is not { InnerRing: false })
                return item;

            return item with
            {
                Preset = preset with
                {
                    Options = preset.Options with { WhiteLine = preset.Options.WhiteLine with { InnerRing = true } }
                }
            };
        }).ToArray();

    private static FishingTemplateEntry[] MigrateBuiltinWhiteLineSector(
        IReadOnlyList<FishingTemplateEntry> entries) =>
        entries.Select(item =>
        {
            // 只改仍是旧默认（45→135 扇区 / 90–170 恢复窗口 / 每帧转动量 80）的内置条目。
            if (item.Name is not ("海钓" or "湖钓" or ReelOnlyTemplateName) ||
                item.Preset is not { } preset ||
                preset.Options.WhiteLine is not { ArcStart: 45, Arc: 135 })
                return item;

            return item with
            {
                Preset = preset with
                {
                    Options = preset.Options with
                    {
                        LineTurn = preset.Options.LineTurn == 80 ? 120 : preset.Options.LineTurn,
                        WhiteLine = preset.Options.WhiteLine with
                        {
                            ArcStart = 105,
                            Arc = 110,
                            ResumeFrom = 133,
                            ResumeTo = 165
                        }
                    }
                }
            };
        }).ToArray();

    private static FishingTemplateEntry[] MigrateBuiltinMonthCardRegion(
        IReadOnlyList<FishingTemplateEntry> entries) =>
        entries.Select(item =>
        {
            if (item.Name is not ("海钓" or "湖钓" or ReelOnlyTemplateName) ||
                item.Preset is not { } preset ||
                preset.Options.ReelVision is not { } reel ||
                reel.MonthCardRegion.Normalize() != PreviousDefaultMonthCardRegion)
                return item;

            return item with
            {
                Preset = preset with
                {
                    Options = preset.Options with
                    {
                        ReelVision = reel with { MonthCardRegion = new ReelVisionOptions().MonthCardRegion }
                    }
                }
            };
        }).ToArray();

    private static int ReadBuiltinVersion(JsonElement? document) =>
        document is { ValueKind: JsonValueKind.Object } value &&
        value.TryGetProperty("builtinPresetVersion", out var version) &&
        version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out var number) ? number : 0;

    public FishingPreset CurrentFishingPreset => new(FishingOptions, settings.Fish, settings.Line, BackgroundReel, Region);

    private InferenceOptions MigrateModel(YoloModelKind kind, InferenceOptions options) =>
        options with { Model = ModelCatalog.Migrate(kind, options.Model) };

    private FishingOptions MigrateCoastlineModel(FishingOptions options)
    {
        var coast = options.Coastline ?? new();
        return options with { Coastline = coast with { Model = ModelCatalog.Migrate(YoloModelKind.Coastline, coast.Model) } };
    }

    private Settings MigrateModelNames(Settings current) => current with
    {
        Fish = MigrateModel(YoloModelKind.Fish, current.Fish),
        Line = MigrateModel(YoloModelKind.WhiteLine, current.Line),
        Keng = MigrateModel(YoloModelKind.Keng, current.Keng ?? new(Backend.DirectML, 50)),
        Fishing = current.Fishing is { } fishing ? MigrateCoastlineModel(fishing) : null
    };

    private FishingPreset MigrateModelNames(FishingPreset preset) => preset with
    {
        Detection = MigrateModel(YoloModelKind.Fish, preset.Detection),
        Line = MigrateModel(YoloModelKind.WhiteLine, preset.Line),
        Options = MigrateCoastlineModel(preset.Options)
    };

    public FishingPreset? ReadFishingTemplate(string name)
    {
        var template = templates.FirstOrDefault(item => item.Name == name);
        if (template?.Preset is { } preset)
        {
            preset = MigrateModelNames(preset);
            return preset.KeepInferenceDevices
                ? preset with
                {
                    Detection = preset.Detection with { Backend = settings.Fish.Backend },
                    Line = preset.Line with { Backend = settings.Line.Backend }
                }
                : preset;
        }
        if (template?.Legacy is not { } legacy)
            return null;
        var imported = MigrateModelNames(ApplyLegacyParameters(settings, new LegacyFishingTemplate(name, legacy)));
        return new(imported.Fishing!, imported.Fish, imported.Line, imported.BackgroundReel, imported.Region);
    }

    public void ApplyFishingTemplate(string name)
    {
        CheckFishingTemplateEditable();
        var preset = ReadFishingTemplate(name) ?? throw new InvalidOperationException("找不到所选模板。");
        var candidate = WithFishingPreset(settings with { SelectedFishingTemplate = name }, preset);
        store.Write(SettingsFile, candidate);
        settings = candidate;
        UpdateCapture();
        SyncStaminaWorker();
        Log(LogLevel.Normal, "钓鱼", $"已应用模板「{name}」");
        Notify();
    }

    private static Settings WithFishingPreset(Settings settings, FishingPreset preset) =>
        settings with
        {
            Fishing = preset.Options,
            Fish = preset.Detection,
            Line = preset.Line,
            BackgroundReel = preset.BackgroundReel,
            Region = preset.Recognition ?? settings.Region
        };

    public void SaveFishingTemplate(string name, bool overwrite)
    {
        CheckFishingTemplateEditable();
        name = ValidateTemplateName(name);
        var existing = templates.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        var preset = CurrentFishingPreset with { Recognition = null };
        if (overwrite)
        {
            if (existing is null)
                throw new InvalidOperationException("找不到要覆盖的模板。");
            CommitFishingTemplates(templates.Select(item => item == existing ? item with { Preset = preset } : item).ToArray(),
                SelectedFishingTemplate);
        }
        else
        {
            if (existing is not null)
                throw new InvalidOperationException("已有同名模板。");
            CommitFishingTemplates([.. templates, new(name, null, preset)], name);
        }
    }

    public void RenameFishingTemplate(string name, string newName)
    {
        CheckFishingTemplateEditable();
        newName = ValidateTemplateName(newName);
        var preset = ReadFishingTemplate(name) ?? throw new InvalidOperationException("找不到要改名的模板。");
        if (FishingTemplates.Any(item => item != name && string.Equals(item, newName, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("已有同名模板。");
        CommitFishingTemplates(templates.Select(item => item.Name == name ? item with { Name = newName } : item).ToArray(),
            newName, preset);
    }

    public void DeleteFishingTemplate(string name)
    {
        CheckFishingTemplateEditable();
        if (!FishingTemplates.Contains(name))
            throw new InvalidOperationException("找不到要删除的模板。");
        CommitFishingTemplates(templates.Where(item => item.Name != name).ToArray(), SelectedFishingTemplate);
    }

    private void CheckFishingTemplateEditable()
    {
        if (running.ContainsKey(ModuleId.Fishing) || CalibrationRunning)
            throw new InvalidOperationException("请先停止钓鱼或校准。");
    }

    private static string ValidateTemplateName(string name)
    {
        name = name.Trim();
        if (name.Length is 0 or > 60 || name.Any(char.IsControl))
            throw new InvalidOperationException("模板名称须为 1 至 60 个字符。");
        return name;
    }

    private void CommitFishingTemplates(IReadOnlyList<FishingTemplateEntry> updated, string? selected, FishingPreset? preset = null)
    {
        var candidate = settings with
        {
            Templates = WriteFishingTemplates(updated, ReadBuiltinVersion(settings.Templates)),
            SelectedFishingTemplate = ResolveFishingTemplate(updated, selected)
        };
        if (preset is not null)
            candidate = WithFishingPreset(candidate, preset);
        store.Write(SettingsFile, candidate);
        settings = candidate;
        if (preset is not null)
        {
            UpdateCapture();
            SyncStaminaWorker();
        }
        SetFishingTemplates(updated);
        if (preset is not null)
            Log(LogLevel.Normal, "钓鱼", $"已应用模板「{candidate.SelectedFishingTemplate}」");
        Notify();
    }

    private void SetFishingTemplates(IReadOnlyList<FishingTemplateEntry> updated)
    {
        templates = updated;
        FishingTemplates = updated.Select(item => item.Name).ToArray();
    }

    private IReadOnlyList<FishingTemplateEntry> ReadFishingTemplates(JsonElement document, out bool migrated)
    {
        migrated = false;
        var entries = new List<FishingTemplateEntry>();
        foreach (var item in LegacyFishingTemplate.Read(document))
        {
            FishingPreset? preset = null;
            if (item.Values.TryGetProperty("csharpPreset", out var value) && value.Deserialize<FishingPreset>() is { } restored)
            {
                if (restored.Options is null || restored.Detection is null || restored.Line is null)
                    throw new InvalidDataException("钓鱼模板缺少参数。");
                var options = FishingRegionMigration.Restore(restored.Options, value.GetProperty("Options"), out var migratedPreset);
                var recognition = restored.Recognition?.Normalize();
                var normalized = restored with { Options = options, Recognition = recognition };
                preset = MigrateModelNames(normalized);
                migrated |= migratedPreset || recognition != restored.Recognition || preset != normalized;
            }
            entries.Add(new(item.Name, item.Values, preset));
        }
        return entries;
    }

    private static JsonElement WriteFishingTemplates(IReadOnlyList<FishingTemplateEntry> values, int builtinPresetVersion)
    {
        var entries = values.Select(item =>
        {
            var parameters = item.Legacy is { } legacy
                ? legacy.EnumerateObject().Where(property => property.Name != "csharpPreset")
                    .ToDictionary(property => property.Name, property => property.Value)
                : new Dictionary<string, JsonElement>();
            if (item.Preset is { } preset)
                parameters["csharpPreset"] = JsonSerializer.SerializeToElement(preset);
            return new { name = item.Name, @params = parameters };
        });
        return JsonSerializer.SerializeToElement(new { templates = entries, builtinPresetVersion });
    }
}
