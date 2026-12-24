using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Windows.Capture;
using XXB.Windows.Inference;

namespace XXB.Desktop.Session;

/// <summary>
/// 失败帧与训练样本采集：每次抛竿尝试以失败告终时，把这次尝试的关键帧与失败前最近几帧整帧画面
/// （客户区缩放到 1920×1080 参考画面），连同找鱼模型在低阈值下的候选框预标注，写入 data/failure-frames/；
/// 另外按 SampleInterval 定期抽存正常画面（Search/Align/Cast/Drag/Bite 阶段），补齐非失败场景的背景与正样本：
///   images/*.png   待审核/训练的画面
///   labels/*.txt   YOLO 预标注（0 fishA 鱼 / 1 yupiao 正常水漂 / 2 yupiao2 失败水漂）
///   meta.jsonl     每个失败尝试一行（ev=failure_frames）、每个抽样帧一行（ev=sample_frame）
///   classes.txt / data.yaml / README.txt
/// 采集是「帧引用收集在主线程、编码与预标注写盘在后台任务」，失败只记录原因不抛异常，不影响钓鱼主循环。
/// </summary>
internal sealed class FishingFailureFrames : IDisposable
{
    /// <summary>预标注用的低阈值：比正常找鱼阈值低很多，尽量把模型「看到但不够分」的候选也框出来供人工审核。</summary>
    public const float PreLabelThreshold = .15f;
    /// <summary>单次运行最多保存的失败帧数，防止长时间挂机把磁盘写满（每帧 PNG 约 2–3MB）。</summary>
    public const int DefaultMaximumFramesPerRun = 600;
    /// <summary>正常画面抽样间隔：每段时间存一帧，供训练数据覆盖不同视角/光线/背景。</summary>
    public static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(15);
    /// <summary>单次运行最多保存的抽样帧数。</summary>
    public const int DefaultMaximumSamplesPerRun = 500;
    /// <summary>单次运行最多保存的「抛竿按下后探针帧」数（每次按左键成功进入 Cast 最多一帧）。</summary>
    public const int DefaultMaximumCastProbesPerRun = 200;
    private static readonly TimeSpan RingWindow = TimeSpan.FromSeconds(4.5);
    private static readonly TimeSpan RingSpacing = TimeSpan.FromMilliseconds(500);
    private const int RingCapacity = 7;
    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly record struct BufferedFrame(long Sequence, CapturedFrame Frame, TimeSpan At, string Stage, string Tag);

    private sealed record FailureJob(
        int Attempt,
        string Cause,
        string FromStage,
        string ToStage,
        Dictionary<string, object?> Transition,
        List<BufferedFrame> Frames,
        TimeSpan FailureAt);

    private sealed record SampleJob(string BaseName, int Attempt, string Stage, CapturedFrame Frame);

    private sealed record CastProbeJob(string BaseName, int Attempt, string Stage, CapturedFrame Frame, TimeSpan SincePress);

    private readonly object gate = new();
    private readonly object writeGate = new();
    private readonly string root;
    private readonly string imagesDirectory;
    private readonly string labelsDirectory;
    private readonly string metaPath;
    private readonly string runStamp;
    private readonly int maximumFramesPerRun;
    private readonly int maximumSamplesPerRun;
    private readonly int maximumCastProbesPerRun;
    private readonly List<BufferedFrame> ring = [];
    private readonly List<BufferedFrame> milestones = [];
    private readonly HashSet<long> savedSequences = [];
    private readonly List<Task> pending = [];
    private TimeSpan lastRingAt = TimeSpan.MinValue;
    private int savedFrameCount;
    private int savedFailures;
    private int savedSamples;
    private int savedProbes;
    private bool assetsWritten;
    private string? failure;
    private bool disposed;

    public FishingFailureFrames(string dataDirectory, DateTime? startedAt = null,
        int maximumFramesPerRun = DefaultMaximumFramesPerRun,
        int maximumSamplesPerRun = DefaultMaximumSamplesPerRun,
        int maximumCastProbesPerRun = DefaultMaximumCastProbesPerRun)
    {
        root = Path.Combine(Path.GetFullPath(dataDirectory), "failure-frames");
        imagesDirectory = Path.Combine(root, "images");
        labelsDirectory = Path.Combine(root, "labels");
        metaPath = Path.Combine(root, "meta.jsonl");
        runStamp = $"fishing-{(startedAt ?? DateTime.Now):yyyyMMdd-HHmmss}";
        this.maximumFramesPerRun = maximumFramesPerRun;
        this.maximumSamplesPerRun = maximumSamplesPerRun;
        this.maximumCastProbesPerRun = maximumCastProbesPerRun;
    }

    /// <summary>采集根目录（data/failure-frames）。</summary>
    public string RootDirectory => root;

    /// <summary>已排入保存的失败尝试次数。</summary>
    public int SavedFailures
    {
        get { lock (gate) return savedFailures; }
    }

    /// <summary>已排入保存的失败帧数。</summary>
    public int SavedFrames
    {
        get { lock (gate) return savedFrameCount; }
    }

    /// <summary>已排入保存的正常画面抽样帧数。</summary>
    public int SavedSamples
    {
        get { lock (gate) return savedSamples; }
    }

    /// <summary>已排入保存的「抛竿按下后探针帧」数。</summary>
    public int SavedProbes
    {
        get { lock (gate) return savedProbes; }
    }

    /// <summary>写盘或预标注失败的原因；正常时为 null。</summary>
    public string? Failure
    {
        get { lock (gate) return failure; }
    }

    /// <summary>滚动缓冲：每个节拍调用，按 RingSpacing 抽帧，只保留最近 RingWindow 内的画面引用（不复制像素）。</summary>
    public void Add(CapturedFrame frame, TimeSpan at, string stage)
    {
        lock (gate)
        {
            if (disposed)
                return;
            if (lastRingAt != TimeSpan.MinValue && at - lastRingAt < RingSpacing)
                return;
            lastRingAt = at;
            ring.Add(new BufferedFrame(frame.Sequence, frame, at, stage, "recent"));
            ring.RemoveAll(item => at - item.At > RingWindow);
            if (ring.Count > RingCapacity)
                ring.RemoveRange(0, ring.Count - RingCapacity);
        }
    }

    /// <summary>新的一次尝试确认到目标：清掉上一次尝试留下的里程碑帧。</summary>
    public void BeginAttempt()
    {
        lock (gate)
        {
            if (!disposed)
                milestones.Clear();
        }
    }

    /// <summary>记下本次尝试的关键帧：confirm=确认到鱼、cast=抛竿、float=水漂出现、release=出钩入水。</summary>
    public void Mark(string tag, CapturedFrame frame, TimeSpan at, string stage)
    {
        lock (gate)
        {
            if (disposed)
                return;
            milestones.Add(new BufferedFrame(frame.Sequence, frame, at, stage, tag));
        }
    }

    /// <summary>
    /// 一次尝试失败回到找鱼时调用：把本次尝试的里程碑帧 + 最近几帧 + 失败当拍排入后台保存。
    /// 返回排入的帧数；达到单次运行上限返回 -1；未排入返回 0。
    /// </summary>
    public int SaveFailure(int attempt, string cause, string fromStage, string toStage,
        Dictionary<string, object?> transition, CapturedFrame current, TimeSpan at, string stage,
        Func<CapturedFrame, IReadOnlyList<DetectionBox>?> prelabel)
    {
        FailureJob job;
        lock (gate)
        {
            if (disposed || failure is not null)
                return 0;
            if (savedFrameCount >= maximumFramesPerRun)
                return -1;
            var selected = new List<BufferedFrame>();
            var sequences = new HashSet<long>();
            void TryAdd(BufferedFrame item)
            {
                if (!savedSequences.Contains(item.Sequence) && sequences.Add(item.Sequence))
                    selected.Add(item);
            }
            foreach (var item in milestones)
                TryAdd(item);
            // 失败当拍先于滚动缓冲登记，同一帧才不会被打成 recent 而丢掉 failure 标签。
            TryAdd(new BufferedFrame(current.Sequence, current, at, stage, "failure"));
            foreach (var item in ring)
                TryAdd(item);
            if (selected.Count == 0)
                return 0;
            selected.Sort((left, right) =>
            {
                var byTime = left.At.CompareTo(right.At);
                return byTime != 0 ? byTime : left.Sequence.CompareTo(right.Sequence);
            });
            foreach (var item in selected)
                savedSequences.Add(item.Sequence);
            savedFrameCount += selected.Count;
            savedFailures++;
            job = new FailureJob(attempt, cause, fromStage, toStage,
                new Dictionary<string, object?>(transition), selected, at);
            pending.RemoveAll(task => task.IsCompleted);
            pending.Add(Task.Run(() => Write(job, prelabel)));
            return selected.Count;
        }
    }

    /// <summary>
    /// 正常画面抽样：按 SampleInterval 由主循环定期调用，存一帧当前画面 + 预标注，补齐非失败场景。
    /// 返回排入的帧数（1）；达到单次运行抽样上限返回 -1；该帧已存过返回 0。
    /// </summary>
    public int SaveSample(int attempt, CapturedFrame frame, string stage,
        Func<CapturedFrame, IReadOnlyList<DetectionBox>?> prelabel)
    {
        SampleJob job;
        lock (gate)
        {
            if (disposed || failure is not null)
                return 0;
            if (savedSequences.Contains(frame.Sequence))
                return 0;
            if (savedSamples >= maximumSamplesPerRun)
                return -1;
            savedSequences.Add(frame.Sequence);
            savedSamples++;
            job = new SampleJob($"{runStamp}-sample-{savedSamples:000}", attempt, stage, frame);
            pending.RemoveAll(task => task.IsCompleted);
            pending.Add(Task.Run(() => WriteSample(job, prelabel)));
            return 1;
        }
    }

    /// <summary>
    /// 抛竿探针帧：按左键进入 Cast 后 ~0.3 秒存一帧，用来确认「按了左键却没出落点圈」时游戏画面到底是什么
    /// （例如举杆收杆动画 / 红圈 / 真的没圈）。返回排入帧数（1）；达上限返回 -1；该帧已存过返回 0。
    /// </summary>
    public int SaveCastProbe(int attempt, CapturedFrame frame, string stage, TimeSpan sincePress,
        Func<CapturedFrame, IReadOnlyList<DetectionBox>?> prelabel)
    {
        CastProbeJob job;
        lock (gate)
        {
            if (disposed || failure is not null)
                return 0;
            if (savedSequences.Contains(frame.Sequence))
                return 0;
            if (savedProbes >= maximumCastProbesPerRun)
                return -1;
            savedSequences.Add(frame.Sequence);
            savedProbes++;
            job = new CastProbeJob($"{runStamp}-cast-{savedProbes:000}-att{attempt:00}", attempt, stage, frame,
                sincePress);
            pending.RemoveAll(task => task.IsCompleted);
            pending.Add(Task.Run(() => WriteCastProbe(job, prelabel)));
            return 1;
        }
    }

    /// <summary>等待后台保存任务全部完成（运行结束或测试时调用）。</summary>
    public void WaitForIdle()
    {
        Task[] tasks;
        lock (gate)
            tasks = [.. pending];
        try { Task.WhenAll(tasks).GetAwaiter().GetResult(); }
        catch { /* 单个任务的异常已在 Write 内记录到 Failure */ }
        lock (gate)
            pending.RemoveAll(task => task.IsCompleted);
    }

    private void Write(FailureJob job, Func<CapturedFrame, IReadOnlyList<DetectionBox>?> prelabel)
    {
        string? error = null;
        try
        {
            lock (writeGate)
            {
                Directory.CreateDirectory(imagesDirectory);
                Directory.CreateDirectory(labelsDirectory);
                if (!assetsWritten)
                {
                    WriteStaticFiles();
                    assetsWritten = true;
                }
                var frameRecords = new List<Dictionary<string, object?>>(job.Frames.Count);
                for (var index = 0; index < job.Frames.Count; index++)
                {
                    var item = job.Frames[index];
                    var png = EncodeReferencePng(item.Frame);
                    if (png is null)
                        continue;
                    var name = $"{runStamp}-att{job.Attempt:00}-{job.Cause}-f{index + 1:00}";
                    File.WriteAllBytes(Path.Combine(imagesDirectory, name + ".png"), png);
                    IReadOnlyList<DetectionBox>? boxes = null;
                    try { boxes = prelabel(item.Frame); }
                    catch { /* 模型切换/释放中：这一帧留空标注，人工补框 */ }
                    File.WriteAllText(Path.Combine(labelsDirectory, name + ".txt"), BuildLabelText(boxes), Utf8);
                    frameRecords.Add(new Dictionary<string, object?>
                    {
                        ["file"] = "images/" + name + ".png",
                        ["tag"] = item.Tag,
                        ["tMs"] = FishingTelemetry.Round((item.At - job.FailureAt).TotalMilliseconds, 0),
                        ["stage"] = item.Stage,
                        ["seq"] = item.Sequence,
                        ["boxes"] = boxes is null ? null : FormatBoxes(boxes)
                    });
                }
                var line = new Dictionary<string, object?>(job.Transition)
                {
                    ["ev"] = "failure_frames",
                    ["run"] = runStamp,
                    ["att"] = job.Attempt,
                    ["cause"] = job.Cause,
                    ["from"] = job.FromStage,
                    ["to"] = job.ToStage,
                    ["prelabelThreshold"] = PreLabelThreshold,
                    ["frames"] = frameRecords
                };
                File.AppendAllText(metaPath, JsonSerializer.Serialize(line, Json) + Environment.NewLine, Utf8);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or NotSupportedException or ObjectDisposedException or OpenCvSharpException or ArgumentException)
        {
            error = exception.Message;
        }
        if (error is not null)
        {
            lock (gate)
                failure ??= error;
        }
    }

    private void WriteSample(SampleJob job, Func<CapturedFrame, IReadOnlyList<DetectionBox>?> prelabel)
    {
        string? error = null;
        try
        {
            lock (writeGate)
            {
                Directory.CreateDirectory(imagesDirectory);
                Directory.CreateDirectory(labelsDirectory);
                if (!assetsWritten)
                {
                    WriteStaticFiles();
                    assetsWritten = true;
                }
                var png = EncodeReferencePng(job.Frame);
                if (png is null)
                    return;
                var name = job.BaseName + "-f01";
                File.WriteAllBytes(Path.Combine(imagesDirectory, name + ".png"), png);
                IReadOnlyList<DetectionBox>? boxes = null;
                try { boxes = prelabel(job.Frame); }
                catch { /* 模型切换/释放中：这一帧留空标注，人工补框 */ }
                File.WriteAllText(Path.Combine(labelsDirectory, name + ".txt"), BuildLabelText(boxes), Utf8);
                var line = new Dictionary<string, object?>
                {
                    ["ev"] = "sample_frame",
                    ["run"] = runStamp,
                    ["att"] = job.Attempt,
                    ["stage"] = job.Stage,
                    ["prelabelThreshold"] = PreLabelThreshold,
                    ["frames"] = new List<Dictionary<string, object?>>
                    {
                        new()
                        {
                            ["file"] = "images/" + name + ".png",
                            ["tag"] = "sample",
                            ["tMs"] = 0,
                            ["stage"] = job.Stage,
                            ["seq"] = job.Frame.Sequence,
                            ["boxes"] = boxes is null ? null : FormatBoxes(boxes)
                        }
                    }
                };
                File.AppendAllText(metaPath, JsonSerializer.Serialize(line, Json) + Environment.NewLine, Utf8);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or NotSupportedException or ObjectDisposedException or OpenCvSharpException or ArgumentException)
        {
            error = exception.Message;
        }
        if (error is not null)
        {
            lock (gate)
                failure ??= error;
        }
    }

    private void WriteCastProbe(CastProbeJob job, Func<CapturedFrame, IReadOnlyList<DetectionBox>?> prelabel)
    {
        string? error = null;
        try
        {
            lock (writeGate)
            {
                Directory.CreateDirectory(imagesDirectory);
                Directory.CreateDirectory(labelsDirectory);
                if (!assetsWritten)
                {
                    WriteStaticFiles();
                    assetsWritten = true;
                }
                var png = EncodeReferencePng(job.Frame);
                if (png is null)
                    return;
                var name = job.BaseName + "-f01";
                File.WriteAllBytes(Path.Combine(imagesDirectory, name + ".png"), png);
                IReadOnlyList<DetectionBox>? boxes = null;
                try { boxes = prelabel(job.Frame); }
                catch { /* 模型切换/释放中：这一帧留空标注，人工补框 */ }
                File.WriteAllText(Path.Combine(labelsDirectory, name + ".txt"), BuildLabelText(boxes), Utf8);
                var line = new Dictionary<string, object?>
                {
                    ["ev"] = "cast_probe",
                    ["run"] = runStamp,
                    ["att"] = job.Attempt,
                    ["stage"] = job.Stage,
                    ["sincePressMs"] = FishingTelemetry.Round(job.SincePress.TotalMilliseconds, 0),
                    ["prelabelThreshold"] = PreLabelThreshold,
                    ["frames"] = new List<Dictionary<string, object?>>
                    {
                        new()
                        {
                            ["file"] = "images/" + name + ".png",
                            ["tag"] = "cast_probe",
                            ["tMs"] = 0,
                            ["stage"] = job.Stage,
                            ["seq"] = job.Frame.Sequence,
                            ["boxes"] = boxes is null ? null : FormatBoxes(boxes)
                        }
                    }
                };
                File.AppendAllText(metaPath, JsonSerializer.Serialize(line, Json) + Environment.NewLine, Utf8);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or NotSupportedException or ObjectDisposedException or OpenCvSharpException or ArgumentException)
        {
            error = exception.Message;
        }
        if (error is not null)
        {
            lock (gate)
                failure ??= error;
        }
    }

    private void WriteStaticFiles()
    {
        File.WriteAllText(Path.Combine(root, "classes.txt"), "fishA\nyupiao\nyupiao2\n", Utf8);
        var yamlPath = root.Replace('\\', '/').Replace("\"", "\\\"");
        File.WriteAllText(Path.Combine(root, "data.yaml"),
            "# PP Auto Fish 失败帧预标注数据集（YOLO 格式）。审核后的 labels 可直接用于训练。\n" +
            $"path: \"{yamlPath}\"\n" +
            "train: images\n" +
            "val: images\n" +
            "names:\n" +
            "  0: fishA\n" +
            "  1: yupiao\n" +
            "  2: yupiao2\n", Utf8);
        File.WriteAllText(Path.Combine(root, "README.txt"),
            $$"""
            PP Auto Fish 失败帧（找鱼模型训练数据采集）

            「钓鱼诊断日志」开启时，程序在每次抛竿尝试失败（未等到咬钩、鱼丢失、水漂丢失、拖漂超限、
            够不到、收线超时等）时自动写入本文件夹；同时每 {{SampleInterval.TotalSeconds:0}} 秒抽存一帧正常画面（找鱼/对齐/抛竿/拖漂/咬钩阶段）。
            不需要时直接删除整个 failure-frames 文件夹即可。

            images/  整帧画面（客户区缩放到 1920×1080）。
                     失败帧文件名：fishing-运行开始时间-attNN-失败原因-fNN.png
                     抽样帧文件名：fishing-运行开始时间-sample-NNN-f01.png
                     抛竿探针帧文件名：fishing-运行开始时间-cast-NNN-attNN-f01.png
                       （每次按左键进入抛竿阶段后约 0.3 秒存一帧，用来确认「按了左键没出落点圈」时画面是什么）
            labels/  与图片同名的 YOLO 预标注：每行 “类别 cx cy w h”（归一化到 1920×1080）。
                     类别：0=fishA 鱼，1=yupiao 正常水漂，2=yupiao2 失败水漂。
                     预标注是当前找鱼模型在低阈值 0.15 下给出的候选框，只是“草稿”，可能有错漏：
                       - 框在波纹/反光/倒影上 → 删除该行
                       - 真鱼/水漂没框到 → 补框
                       - 框偏了/太大了 → 调整（可用 X-AnyLabeling 打开 images，导入 labels 的 YOLO 标注审核）
            meta.jsonl  每次失败一行（ev=failure_frames）：失败原因 cause、当拍遥测（reason/elapsedMs/biteAnchor 等），
                       以及本次保存的每帧：tag（confirm=确认到鱼、cast=抛竿、float=水漂出现、
                       release=出钩入水、recent=失败前最近几帧、failure=失败当拍）、tMs（相对失败时刻的毫秒数，
                       负数为失败之前）、boxes（[类别, 分数, x1, y1, x2, y2]，参考坐标 1920×1080，来自预标注）。
                       正常画面抽样每帧一行（ev=sample_frame）；抛竿探针帧每帧一行（ev=cast_probe，带 sincePressMs）。
                       每个抽样帧一行（ev=sample_frame）：stage（所在阶段）与 frames（tag=sample）。
            classes.txt / data.yaml  类别名称与训练配置，审核后用本文件夹即可训练。

            单次运行最多保存 {{maximumFramesPerRun}} 帧失败画面 + {{maximumSamplesPerRun}} 帧抽样画面（每帧约 2–3MB）；同一帧不会重复保存。
            """, Utf8);
    }

    private static byte[]? EncodeReferencePng(CapturedFrame frame)
    {
        if (!CaptureCoordinateMapper.TryGetClientArea(frame, out var clientArea))
            return null;
        using var native = CapturedFrameMat.Create(frame);
        using var client = new Mat(native, new Rect(clientArea.X, clientArea.Y, clientArea.Width, clientArea.Height));
        using var scaled = new Mat();
        if (clientArea.Width == WindowRegion.ReferenceWidth && clientArea.Height == WindowRegion.ReferenceHeight)
            client.CopyTo(scaled);
        else
            Cv2.Resize(client, scaled, new Size(WindowRegion.ReferenceWidth, WindowRegion.ReferenceHeight));
        return Cv2.ImEncode(".png", scaled, out var encoded) ? encoded : null;
    }

    private static List<(int ClassId, float Score, double Left, double Top, double Right, double Bottom)> LabelBoxes(
        IReadOnlyList<DetectionBox>? boxes)
    {
        var result = new List<(int, float, double, double, double, double)>();
        if (boxes is null)
            return result;
        foreach (var box in boxes)
        {
            if (box.ClassId is < 0 or > 2)
                continue;
            var left = Math.Clamp(box.Left, 0, WindowRegion.ReferenceWidth);
            var right = Math.Clamp(box.Right, 0, WindowRegion.ReferenceWidth);
            var top = Math.Clamp(box.Top, 0, WindowRegion.ReferenceHeight);
            var bottom = Math.Clamp(box.Bottom, 0, WindowRegion.ReferenceHeight);
            if (right - left < 1 || bottom - top < 1)
                continue;
            result.Add((box.ClassId, box.Score, left, top, right, bottom));
        }
        return result;
    }

    private static string BuildLabelText(IReadOnlyList<DetectionBox>? boxes)
    {
        var builder = new StringBuilder();
        foreach (var box in LabelBoxes(boxes))
        {
            builder.Append(box.ClassId.ToString(CultureInfo.InvariantCulture)).Append(' ')
                .Append(Format((box.Left + box.Right) / 2 / WindowRegion.ReferenceWidth)).Append(' ')
                .Append(Format((box.Top + box.Bottom) / 2 / WindowRegion.ReferenceHeight)).Append(' ')
                .Append(Format((box.Right - box.Left) / WindowRegion.ReferenceWidth)).Append(' ')
                .Append(Format((box.Bottom - box.Top) / WindowRegion.ReferenceHeight)).Append('\n');
        }
        return builder.ToString();
    }

    private static string Format(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    private static List<double[]> FormatBoxes(IReadOnlyList<DetectionBox>? boxes) =>
    [.. LabelBoxes(boxes).Select(box =>
        new[]
        {
            (double)box.ClassId,
            FishingTelemetry.Round(box.Score, 3),
            FishingTelemetry.Round(box.Left),
            FishingTelemetry.Round(box.Top),
            FishingTelemetry.Round(box.Right),
            FishingTelemetry.Round(box.Bottom)
        })];

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
        }
        WaitForIdle();
    }
}
