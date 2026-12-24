using System.IO;
using System.Text.Json;
using NUnit.Framework;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Desktop.Session;
using XXB.Windows.Inference;

[TestFixture]
[Category("Unit")]
public sealed class FishingFailureFramesTests
{
    private static CapturedFrame Frame(long sequence, int width = 320, int height = 180)
    {
        var pixels = new byte[width * height * 4];
        for (var index = 0; index < pixels.Length; index++)
            pixels[index] = (byte)((index * 7 + sequence * 13) & 0xff);
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        return new CapturedFrame(sequence, width, height, pixels) { CapturedAtTimestamp = now };
    }

    private static Dictionary<string, object?> Transition() => new()
    {
        ["att"] = 3,
        ["from"] = "Bite",
        ["to"] = "Search",
        ["reason"] = "BiteTimeout",
        ["elapsedMs"] = 12000,
        ["cur"] = "910,503"
    };

    [Test]
    public void SaveFailure_writes_reference_images_labels_and_meta()
    {
        var data = Path.Combine(Path.GetTempPath(), "xxb-frames-" + Guid.NewGuid().ToString("N"));
        try
        {
            var startedAt = new DateTime(2026, 12, 24, 1, 2, 3);
            using (var frames = new FishingFailureFrames(data, startedAt))
            {
                var confirm = Frame(1);
                var cast = Frame(2);
                var release = Frame(3);
                var recent = Frame(4);
                var failure = Frame(5);
                frames.BeginAttempt();
                frames.Mark("confirm", confirm, TimeSpan.FromSeconds(1), "Align");
                frames.Mark("cast", cast, TimeSpan.FromSeconds(2), "Cast");
                frames.Mark("release", release, TimeSpan.FromSeconds(3), "Drag");
                frames.Add(release, TimeSpan.FromSeconds(3), "Drag");
                frames.Add(recent, TimeSpan.FromSeconds(4.2), "Bite");
                var queued = frames.SaveFailure(3, "BiteTimeout", "Bite", "Search", Transition(), failure,
                    TimeSpan.FromSeconds(5), "Bite", source => source.Sequence == 5
                        ? [
                            new DetectionBox(0, 480, 270, 1440, 810, .42f),
                            new DetectionBox(3, 0, 0, 10, 10, .9f),
                            new DetectionBox(2, 100, 100, 100.5, 100.5, .8f)
                        ]
                        : null);
                Assert.That(queued, Is.EqualTo(5));
            }

            var root = Path.Combine(data, "failure-frames");
            var images = Directory.GetFiles(Path.Combine(root, "images"), "*.png").Select(Path.GetFileName).Order().ToArray();
            Assert.That(images, Is.EqualTo(new[]
            {
                "fishing-20261224-010203-att03-BiteTimeout-f01.png",
                "fishing-20261224-010203-att03-BiteTimeout-f02.png",
                "fishing-20261224-010203-att03-BiteTimeout-f03.png",
                "fishing-20261224-010203-att03-BiteTimeout-f04.png",
                "fishing-20261224-010203-att03-BiteTimeout-f05.png"
            }));
            var labels = Directory.GetFiles(Path.Combine(root, "labels"), "*.txt").Select(Path.GetFileName).Order().ToArray();
            Assert.That(labels, Has.Length.EqualTo(5));
            Assert.That(File.Exists(Path.Combine(root, "classes.txt")), Is.True);
            Assert.That(File.Exists(Path.Combine(root, "data.yaml")), Is.True);
            Assert.That(File.Exists(Path.Combine(root, "README.txt")), Is.True);

            // 保存的是客户区缩放后的 1920×1080 参考画面，与标注坐标一致
            using (var image = Cv2.ImRead(Path.Combine(root, "images", images[0])))
            {
                Assert.That(image.Width, Is.EqualTo(WindowRegion.ReferenceWidth));
                Assert.That(image.Height, Is.EqualTo(WindowRegion.ReferenceHeight));
            }

            // 只有预标注有框的那一帧写了标签；越界类别与 1px 框被丢弃
            Assert.That(File.ReadAllText(Path.Combine(root, "labels", "fishing-20261224-010203-att03-BiteTimeout-f01.txt")), Is.Empty);
            var failureLabel = File.ReadAllText(Path.Combine(root, "labels", "fishing-20261224-010203-att03-BiteTimeout-f05.txt"));
            Assert.That(failureLabel, Is.EqualTo("0 0.5 0.5 0.5 0.5\n"));

            var lines = File.ReadAllLines(Path.Combine(root, "meta.jsonl"));
            Assert.That(lines, Has.Length.EqualTo(1));
            using var meta = JsonDocument.Parse(lines[0]);
            var rootElement = meta.RootElement;
            Assert.That(rootElement.GetProperty("ev").GetString(), Is.EqualTo("failure_frames"));
            Assert.That(rootElement.GetProperty("run").GetString(), Is.EqualTo("fishing-20261224-010203"));
            Assert.That(rootElement.GetProperty("att").GetInt32(), Is.EqualTo(3));
            Assert.That(rootElement.GetProperty("cause").GetString(), Is.EqualTo("BiteTimeout"));
            Assert.That(rootElement.GetProperty("reason").GetString(), Is.EqualTo("BiteTimeout"));
            Assert.That(rootElement.GetProperty("elapsedMs").GetInt32(), Is.EqualTo(12000));
            var savedFrames = rootElement.GetProperty("frames").EnumerateArray().ToArray();
            Assert.That(savedFrames.Select(item => item.GetProperty("tag").GetString()).ToArray(),
                Is.EqualTo(new[] { "confirm", "cast", "release", "recent", "failure" }));
            Assert.That(savedFrames.Select(item => item.GetProperty("tMs").GetDouble()).ToArray(),
                Is.EqualTo(new[] { -4000, -3000, -2000, -800, 0 }));
            var boxes = savedFrames[4].GetProperty("boxes").EnumerateArray().ToArray();
            Assert.That(boxes, Has.Length.EqualTo(1));
            Assert.That(boxes[0].EnumerateArray().Select(value => value.GetDouble()).ToArray(),
                Is.EqualTo(new[] { 0, .42, 480, 270, 1440, 810 }));
        }
        finally
        {
            if (Directory.Exists(data))
                Directory.Delete(data, recursive: true);
        }
    }

    [Test]
    public void SaveFailure_skips_frames_already_saved_and_stops_at_the_run_cap()
    {
        var data = Path.Combine(Path.GetTempPath(), "xxb-frames-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var frames = new FishingFailureFrames(data, new DateTime(2026, 12, 24, 1, 2, 3),
                maximumFramesPerRun: 2);
            var first = Frame(1);
            var second = Frame(2);
            Assert.That(frames.SaveFailure(1, "FishLost", "Align", "Search", Transition(), first,
                TimeSpan.FromSeconds(1), "Align", _ => null), Is.EqualTo(1));
            // 同一帧（sequence 相同）不会在下一个失败里重复保存
            Assert.That(frames.SaveFailure(2, "FishLost", "Align", "Search", Transition(), first,
                TimeSpan.FromSeconds(2), "Align", _ => null), Is.EqualTo(0));
            Assert.That(frames.SaveFailure(3, "FishLost", "Align", "Search", Transition(), second,
                TimeSpan.FromSeconds(3), "Align", _ => null), Is.EqualTo(1));
            // 达到单次运行上限后返回 -1
            Assert.That(frames.SaveFailure(4, "FishLost", "Align", "Search", Transition(), Frame(3),
                TimeSpan.FromSeconds(4), "Align", _ => null), Is.EqualTo(-1));
            Assert.That(frames.SavedFailures, Is.EqualTo(2));
            Assert.That(frames.SavedFrames, Is.EqualTo(2));
        }
        finally
        {
            if (Directory.Exists(data))
                Directory.Delete(data, recursive: true);
        }
    }

    [Test]
    public void SaveSample_writes_sample_frame_label_and_meta()
    {
        var data = Path.Combine(Path.GetTempPath(), "xxb-frames-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var frames = new FishingFailureFrames(data, new DateTime(2026, 12, 24, 1, 2, 3),
                maximumFramesPerRun: 10, maximumSamplesPerRun: 1))
            {
                var sample = Frame(7);
                Assert.That(frames.SaveSample(5, sample, "Align",
                    _ => [new DetectionBox(0, 480, 270, 1440, 810, .5f)]), Is.EqualTo(1));
                Assert.That(frames.SaveSample(5, sample, "Align", _ => null), Is.EqualTo(0), "same frame is not saved twice");
                Assert.That(frames.SaveSample(5, Frame(8), "Align", _ => null), Is.EqualTo(-1), "sample cap reached");
                Assert.That(frames.SavedSamples, Is.EqualTo(1));
            }

            var root = Path.Combine(data, "failure-frames");
            Assert.That(File.Exists(Path.Combine(root, "images", "fishing-20261224-010203-sample-001-f01.png")), Is.True);
            Assert.That(File.ReadAllText(Path.Combine(root, "labels", "fishing-20261224-010203-sample-001-f01.txt")),
                Is.EqualTo("0 0.5 0.5 0.5 0.5\n"));
            var lines = File.ReadAllLines(Path.Combine(root, "meta.jsonl"));
            Assert.That(lines, Has.Length.EqualTo(1));
            using var meta = JsonDocument.Parse(lines[0]);
            var rootElement = meta.RootElement;
            Assert.That(rootElement.GetProperty("ev").GetString(), Is.EqualTo("sample_frame"));
            Assert.That(rootElement.GetProperty("att").GetInt32(), Is.EqualTo(5));
            Assert.That(rootElement.GetProperty("stage").GetString(), Is.EqualTo("Align"));
            var saved = rootElement.GetProperty("frames").EnumerateArray().Single();
            Assert.That(saved.GetProperty("tag").GetString(), Is.EqualTo("sample"));
            Assert.That(saved.GetProperty("file").GetString(), Is.EqualTo("images/fishing-20261224-010203-sample-001-f01.png"));
            Assert.That(saved.GetProperty("boxes").EnumerateArray().Single().EnumerateArray().Select(v => v.GetDouble()).ToArray(),
                Is.EqualTo(new[] { 0, .5, 480, 270, 1440, 810 }));
        }
        finally
        {
            if (Directory.Exists(data))
                Directory.Delete(data, recursive: true);
        }
    }

    [Test]
    public void SaveCastProbe_writes_probe_frame_label_and_meta()
    {
        var data = Path.Combine(Path.GetTempPath(), "xxb-frames-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var frames = new FishingFailureFrames(data, new DateTime(2026, 12, 24, 1, 2, 3),
                maximumCastProbesPerRun: 1))
            {
                var probe = Frame(11);
                Assert.That(frames.SaveCastProbe(7, probe, "Cast", TimeSpan.FromMilliseconds(312),
                    _ => [new DetectionBox(0, 480, 270, 1440, 810, .5f)]), Is.EqualTo(1));
                Assert.That(frames.SaveCastProbe(7, probe, "Cast", TimeSpan.FromMilliseconds(320), _ => null),
                    Is.EqualTo(0), "same frame is not saved twice");
                Assert.That(frames.SaveCastProbe(7, Frame(12), "Cast", TimeSpan.FromMilliseconds(305), _ => null),
                    Is.EqualTo(-1), "cast probe cap reached");
                Assert.That(frames.SavedProbes, Is.EqualTo(1));
            }

            var root = Path.Combine(data, "failure-frames");
            Assert.That(File.Exists(Path.Combine(root, "images", "fishing-20261224-010203-cast-001-att07-f01.png")), Is.True);
            Assert.That(File.ReadAllText(Path.Combine(root, "labels", "fishing-20261224-010203-cast-001-att07-f01.txt")),
                Is.EqualTo("0 0.5 0.5 0.5 0.5\n"));
            var lines = File.ReadAllLines(Path.Combine(root, "meta.jsonl"));
            Assert.That(lines, Has.Length.EqualTo(1));
            using var meta = JsonDocument.Parse(lines[0]);
            var rootElement = meta.RootElement;
            Assert.That(rootElement.GetProperty("ev").GetString(), Is.EqualTo("cast_probe"));
            Assert.That(rootElement.GetProperty("att").GetInt32(), Is.EqualTo(7));
            Assert.That(rootElement.GetProperty("stage").GetString(), Is.EqualTo("Cast"));
            Assert.That(rootElement.GetProperty("sincePressMs").GetDouble(), Is.EqualTo(312));
            var saved = rootElement.GetProperty("frames").EnumerateArray().Single();
            Assert.That(saved.GetProperty("tag").GetString(), Is.EqualTo("cast_probe"));
            Assert.That(saved.GetProperty("file").GetString(),
                Is.EqualTo("images/fishing-20261224-010203-cast-001-att07-f01.png"));
        }
        finally
        {
            if (Directory.Exists(data))
                Directory.Delete(data, recursive: true);
        }
    }

    [Test]
    public void Failure_frame_is_tagged_failure_even_when_the_ring_sampled_it_first()
    {
        var data = Path.Combine(Path.GetTempPath(), "xxb-frames-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var frames = new FishingFailureFrames(data, new DateTime(2026, 12, 24, 1, 2, 3)))
            {
                var current = Frame(9);
                frames.Add(current, TimeSpan.FromSeconds(1), "Bite");
                Assert.That(frames.SaveFailure(1, "FloatLost", "Drag", "Search", Transition(), current,
                    TimeSpan.FromSeconds(1), "Drag", _ => null), Is.EqualTo(1));
            }
            var root = Path.Combine(data, "failure-frames");
            using var meta = JsonDocument.Parse(File.ReadAllLines(Path.Combine(root, "meta.jsonl")).Single());
            var saved = meta.RootElement.GetProperty("frames").EnumerateArray().Single();
            Assert.That(saved.GetProperty("tag").GetString(), Is.EqualTo("failure"));
            Assert.That(Directory.GetFiles(Path.Combine(root, "images")).Length, Is.EqualTo(1));
        }
        finally
        {
            if (Directory.Exists(data))
                Directory.Delete(data, recursive: true);
        }
    }

    [Test]
    public void Ring_buffer_samples_sparse_frames_and_drops_old_ones()
    {
        var data = Path.Combine(Path.GetTempPath(), "xxb-frames-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var frames = new FishingFailureFrames(data, new DateTime(2026, 12, 24, 1, 2, 3));
            // 500ms 内只有 0ms、600ms 两张进缓冲，6000ms 时距它们都超过 4.5s 被淘汰，只剩 6000ms 的 recent 与失败当拍
            frames.Add(Frame(1), TimeSpan.FromMilliseconds(0), "Bite");
            frames.Add(Frame(2), TimeSpan.FromMilliseconds(100), "Bite");
            frames.Add(Frame(3), TimeSpan.FromMilliseconds(600), "Bite");
            frames.Add(Frame(4), TimeSpan.FromMilliseconds(6000), "Bite");
            var queued = frames.SaveFailure(1, "BiteTimeout", "Bite", "Search", Transition(), Frame(5),
                TimeSpan.FromMilliseconds(6000), "Bite", _ => null);
            Assert.That(queued, Is.EqualTo(2));
        }
        finally
        {
            if (Directory.Exists(data))
                Directory.Delete(data, recursive: true);
        }
    }
}
