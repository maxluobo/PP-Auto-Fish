using System.IO;
using System.Text.Json;
using NUnit.Framework;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Desktop.Session;
using XXB.Windows.Inference;

[TestFixture]
[Category("Unit")]
public sealed class FishingTelemetryTests
{
    [Test]
    public void Emit_appends_jsonl_events_to_the_run_file()
    {
        var directory = Path.Combine(Path.GetTempPath(), "xxb-telemetry-" + Guid.NewGuid().ToString("N"));
        var startedAt = new DateTime(2026, 12, 23, 23, 59, 58);
        try
        {
            using (var telemetry = new FishingTelemetry(directory, startedAt))
            {
                telemetry.Emit("run_start", new Dictionary<string, object?>
                {
                    ["template"] = "湖钓",
                    ["mouseScaleX"] = 3.2,
                    ["optional"] = null,
                    ["whiteLine"] = new Dictionary<string, object?> { ["feet"] = "1000,740" }
                });
                telemetry.Emit("attempt_end", new Dictionary<string, object?> { ["att"] = 1, ["outcome"] = "caught" });
                Assert.That(telemetry.Failure, Is.Null);
                Assert.That(telemetry.FilePath, Is.EqualTo(Path.Combine(directory, "fishing-2026-12-23-235958.jsonl")));
            }

            // 按运行开始时刻命名：跨过零点的那次运行整份都留在开始那天的文件里，不拆成两个文件
            var path = Path.Combine(directory, FishingTelemetry.FileName(startedAt));
            Assert.That(Path.GetFileName(path), Is.EqualTo("fishing-2026-12-23-235958.jsonl"));
            Assert.That(File.Exists(path), Is.True);
            Assert.That(Directory.GetFiles(directory), Has.Length.EqualTo(1));
            var lines = File.ReadAllLines(path);
            Assert.That(lines, Has.Length.EqualTo(2));
            using var first = JsonDocument.Parse(lines[0]);
            Assert.That(first.RootElement.GetProperty("ev").GetString(), Is.EqualTo("run_start"));
            Assert.That(first.RootElement.GetProperty("ts").GetString(), Is.Not.Empty);
            Assert.That(first.RootElement.GetProperty("template").GetString(), Is.EqualTo("湖钓"));
            Assert.That(first.RootElement.GetProperty("mouseScaleX").GetDouble(), Is.EqualTo(3.2));
            Assert.That(first.RootElement.GetProperty("optional").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(first.RootElement.GetProperty("whiteLine").GetProperty("feet").GetString(), Is.EqualTo("1000,740"));
            using var second = JsonDocument.Parse(lines[1]);
            Assert.That(second.RootElement.GetProperty("ev").GetString(), Is.EqualTo("attempt_end"));
            Assert.That(second.RootElement.GetProperty("outcome").GetString(), Is.EqualTo("caught"));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void Separate_runs_write_separate_files_even_on_the_same_day()
    {
        var directory = Path.Combine(Path.GetTempPath(), "xxb-telemetry-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var firstRun = new FishingTelemetry(directory, new DateTime(2026, 12, 23, 22, 45, 0)))
                firstRun.Emit("run_start", new Dictionary<string, object?>());
            using (var secondRun = new FishingTelemetry(directory, new DateTime(2026, 12, 23, 23, 20, 17)))
                secondRun.Emit("run_start", new Dictionary<string, object?>());

            var files = Directory.GetFiles(directory).Select(Path.GetFileName).Order().ToArray();
            Assert.That(files, Is.EqualTo(new[]
            {
                "fishing-2026-12-23-224500.jsonl",
                "fishing-2026-12-23-232017.jsonl"
            }));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void Emit_after_dispose_is_ignored()
    {
        var directory = Path.Combine(Path.GetTempPath(), "xxb-telemetry-" + Guid.NewGuid().ToString("N"));
        try
        {
            var telemetry = new FishingTelemetry(directory);
            telemetry.Dispose();
            telemetry.Emit("run_end", new Dictionary<string, object?>());
            Assert.That(Directory.Exists(directory) && Directory.GetFiles(directory).Length > 0, Is.False);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void Round_keeps_finite_values_and_zeroes_non_finite_values()
    {
        Assert.That(FishingTelemetry.Round(double.NaN), Is.EqualTo(0));
        Assert.That(FishingTelemetry.Round(double.PositiveInfinity), Is.EqualTo(0));
        Assert.That(FishingTelemetry.Round(12.346, 2), Is.EqualTo(12.35));
        Assert.That(FishingTelemetry.Round(12.36, 1), Is.EqualTo(12.4));
    }

    [Test]
    public void Find_reports_below_threshold_hits_only_when_requested()
    {
        using var template = CreateTemplate();
        Assert.That(Cv2.ImEncode(".png", template, out var encoded), Is.True);
        using var search = new FishingImageSearch(encoded, new(Similarity: 99), useAlpha: false);
        var region = new WindowRegion(270, 190, 300, 220);

        using var exact = CreateFrame(template, degraded: false);
        var hit = search.Find(exact, region);
        Assert.That(hit, Is.Not.Null);
        Assert.That(hit!.Value.Score, Is.GreaterThanOrEqualTo(.99));

        using var degraded = CreateFrame(template, degraded: true);
        Assert.That(search.Find(degraded, region), Is.Null, "default search still rejects below-threshold matches");
        var weak = search.Find(degraded, region, reportBelowThreshold: true);
        Assert.That(weak, Is.Not.Null, "diagnostic search reports the best score below the threshold");
        Assert.That(weak!.Value.Score, Is.LessThan(.99));
    }

    [Test]
    public void DecodeFish_reports_raw_and_thresholded_float_scores()
    {
        // YOLO 输出行格式（内嵌 NMS）：x1, y1, x2, y2, score, class
        static Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<float> Rows(params (float X, float Y, float Score, int Class)[] rows)
        {
            var tensor = new Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<float>(new[] { 1, rows.Length, 6 });
            for (var index = 0; index < rows.Length; index++)
            {
                var row = rows[index];
                tensor[0, index, 0] = row.X - 10;
                tensor[0, index, 1] = row.Y - 10;
                tensor[0, index, 2] = row.X + 10;
                tensor[0, index, 3] = row.Y + 10;
                tensor[0, index, 4] = row.Score;
                tensor[0, index, 5] = row.Class;
            }
            return tensor;
        }

        var frame = new CapturedFrame(1, 960, 540, new byte[960 * 540 * 4]);
        var weak = YoloModel.DecodeFish(frame, Rows((480, 270, .9f, 0), (300, 200, .42f, 1), (310, 210, .35f, 2)),
            1, 0, 0, .5f, .5f, .5f, includeBoxes: false, searchRegion: null, overlapThreshold: 50,
            includeFishCandidates: false);
        Assert.That(weak.Float, Is.Null, "a bobber below the threshold is not reported as detected");
        Assert.That(weak.FloatScore, Is.Null);
        Assert.That(weak.BestFloatScore, Is.EqualTo(.42).Within(1e-4));

        var strong = YoloModel.DecodeFish(frame, Rows((480, 270, .9f, 0), (300, 200, .61f, 1), (310, 210, .35f, 2)),
            1, 0, 0, .5f, .5f, .5f, includeBoxes: false, searchRegion: null, overlapThreshold: 50,
            includeFishCandidates: false);
        Assert.That(strong.Float, Is.Not.Null);
        Assert.That(strong.Float!.Value.ClassId, Is.EqualTo(1));
        Assert.That(strong.FloatScore, Is.EqualTo(.61).Within(1e-4));
        Assert.That(strong.BestFloatScore, Is.EqualTo(.61).Within(1e-4));
    }

    private static Mat CreateTemplate()
    {
        var template = new Mat(16, 32, MatType.CV_8UC3);
        var rows = template.Rows;
        var cols = template.Cols;
        for (var y = 0; y < rows; y++)
        for (var x = 0; x < cols; x++)
            template.Set(y, x, new Vec3b((byte)(x * 7 + y), (byte)(y * 13 + x * 2), (byte)(x * 3 + y * 5)));
        return template;
    }

    private static Mat CreateFrame(Mat template, bool degraded)
    {
        var frame = new Mat(1000, 1600, MatType.CV_8UC3, new Scalar(17, 31, 49));
        using var target = new Mat(frame, new Rect(240, 200, template.Width, template.Height));
        if (!degraded)
        {
            template.CopyTo(target);
            return frame;
        }
        var rows = template.Height;
        var cols = template.Width;
        for (var y = 0; y < rows; y++)
        for (var x = 0; x < cols; x++)
        {
            var pixel = template.At<Vec3b>(y, x);
            // 叠加确定性噪声，让局部相关性明显低于 0.99 阈值但仍留有可辨识的形状。
            var noise = (byte)(((x * 53 + y * 97) % 251) ^ (pixel.Item0 * 3));
            target.Set(y, x, new Vec3b(
                (byte)((pixel.Item0 + noise) / 2),
                (byte)((pixel.Item1 + noise) / 2),
                (byte)((pixel.Item2 + noise) / 2)));
        }
        return frame;
    }
}
