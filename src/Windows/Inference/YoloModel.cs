using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Windows.Capture;

namespace XXB.Windows.Inference;

public sealed partial class YoloModel(string path, OnnxBackend backend, string? cacheDirectory = null,
    CancellationToken cancellationToken = default) : IDisposable
{
    private readonly OnnxModel model = new(path, backend, cacheDirectory, cancellationToken);

    public YoloModel(string path, bool directMl)
        : this(path, directMl ? OnnxBackend.DirectML : OnnxBackend.CPU) { }

    public (FishingPoint? Fish, FishingPoint? Float) Detect(CapturedFrame frame, float threshold,
        float? floatThreshold = null, float? alternateThreshold = null)
    {
        var result = DetectDetailed(frame, threshold, floatThreshold, alternateThreshold);
        return (result.Fish, result.Float);
    }

    public KengDetections DetectKeng(CapturedFrame frame, float threshold, bool includeBoxes = true)
    {
        var (tensor, scale, padX, padY) = Predict(frame);
        return new KengDetections(DecodeKeng(frame, tensor, scale, padX, padY, threshold, includeBoxes));
    }

    internal static IReadOnlyList<DetectionBox>? DecodeKeng(CapturedFrame frame, Tensor<float> tensor,
        double scale, int padX, int padY, float threshold, bool includeBoxes)
    {
        if (tensor.Rank != 3 || tensor.Dimensions[2] != 6 && tensor.Dimensions[1] < 5)
            throw new InvalidOperationException("砖位模型输出格式不受支持。");
        if (!CaptureCoordinateMapper.TryGetClientArea(frame, out var clientArea))
            return includeBoxes ? [] : null;

        var nms = tensor.Dimensions[2] == 6;
        var count = tensor.Dimensions[nms ? 1 : 2];
        List<DetectionBox>? boxes = includeBoxes ? [] : null;
        for (var index = 0; index < count; index++)
        {
            var score = nms
                ? tensor[0, index, 4]
                : tensor[0, 4, index] * (tensor.Dimensions[1] > 5 ? tensor[0, 5, index] : 1);
            if (nms && (int)tensor[0, index, 5] != 0)
                continue;
            if (!float.IsFinite(score) || score < threshold)
                continue;

            var x = nms ? (tensor[0, index, 0] + tensor[0, index, 2]) / 2 : tensor[0, 0, index];
            var y = nms ? (tensor[0, index, 1] + tensor[0, index, 3]) / 2 : tensor[0, 1, index];
            var nx = (x - padX) / scale;
            var ny = (y - padY) / scale;
            if (!double.IsFinite(nx) || !double.IsFinite(ny) ||
                nx < 0 || nx >= frame.Width || ny < 0 || ny >= frame.Height ||
                !CaptureCoordinateMapper.TryMapFramePointToReference(frame, nx, ny, out var referenceX, out var referenceY))
                continue;

            var halfWidth = nms ? (tensor[0, index, 2] - tensor[0, index, 0]) / 2 : tensor[0, 2, index] / 2;
            var halfHeight = nms ? (tensor[0, index, 3] - tensor[0, index, 1]) / 2 : tensor[0, 3, index] / 2;
            if (!(halfWidth > 0 && halfHeight > 0) || !float.IsFinite(halfWidth) || !float.IsFinite(halfHeight))
                continue;

            var dx = halfWidth * WindowRegion.ReferenceWidth / (scale * clientArea.Width);
            var dy = halfHeight * WindowRegion.ReferenceHeight / (scale * clientArea.Height);
            boxes?.Add(new DetectionBox(0,
                Math.Max(0, referenceX - dx), Math.Max(0, referenceY - dy),
                Math.Min(WindowRegion.ReferenceWidth, referenceX + dx),
                Math.Min(WindowRegion.ReferenceHeight, referenceY + dy), score));
        }

        return boxes is null ? null : SuppressOverlaps(boxes, .45);
    }

    public FishingDetections DetectDetailed(CapturedFrame frame, float threshold,
        float? floatThreshold = null, float? alternateThreshold = null, bool includeBoxes = false,
        WindowRegion? searchRegion = null, int overlapThreshold = 45) =>
        DetectDetailed(frame, threshold, floatThreshold, alternateThreshold, includeBoxes, searchRegion,
            overlapThreshold, includeFishCandidates: false);

    internal FishingDetections DetectDetailed(CapturedFrame frame, float threshold, float? floatThreshold,
        float? alternateThreshold, bool includeBoxes, WindowRegion? searchRegion, int overlapThreshold,
        bool includeFishCandidates)
    {
        var (tensor, scale, padX, padY) = Predict(frame);
        return DecodeFish(frame, tensor, scale, padX, padY, threshold, floatThreshold, alternateThreshold,
            includeBoxes, searchRegion, overlapThreshold, includeFishCandidates);
    }

    internal static FishingDetections DecodeFish(CapturedFrame frame, Tensor<float> tensor, double scale,
        int padX, int padY, float threshold, float? floatThreshold, float? alternateThreshold,
        bool includeBoxes, WindowRegion? searchRegion, int overlapThreshold, bool includeFishCandidates)
    {
        if (tensor.Rank != 3 || tensor.Dimensions[2] != 6 && tensor.Dimensions[1] != 7)
            throw new InvalidOperationException("找鱼模型输出格式不受支持。");
        var nms = tensor.Dimensions[2] == 6;
        var count = tensor.Dimensions[nms ? 1 : 2];
        var results = new (FishingPoint? Point, float Score)[3];
        var rawFloatScore = double.NaN;
        var floatScore = double.NaN;
        List<DetectionBox>? boxes = includeBoxes ? [] : null;
        List<DetectionBox>? fishBoxes = includeFishCandidates ? [] : null;
        if (!CaptureCoordinateMapper.TryGetClientArea(frame, out var clientArea))
            return new(null, null, boxes);

        for (var index = 0; index < count; index++)
        {
            var label = nms ? (int)tensor[0, index, 5] : 0;
            var score = nms ? tensor[0, index, 4] : tensor[0, 4, index];
            if (!nms)
                for (var candidate = 1; candidate < 3; candidate++)
                    if (tensor[0, candidate + 4, index] > score)
                    {
                        label = candidate;
                        score = tensor[0, candidate + 4, index];
                    }
            var required = label switch { 1 => floatThreshold ?? threshold, 2 => alternateThreshold ?? threshold, _ => threshold };
            if (label is 1 or 2 && float.IsFinite(score))
            {
                // 阈值筛选前的水漂原始最高分：诊断日志用它分辨「模型没看到水漂」还是「看到了但低于阈值」。
                if (double.IsNaN(rawFloatScore) || score > rawFloatScore)
                    rawFloatScore = score;
                if (!(score < required) && (double.IsNaN(floatScore) || score > floatScore))
                    floatScore = score;
            }
            if (label is < 0 or > 2 || !float.IsFinite(score) || score < required)
                continue;
            var x = nms ? (tensor[0, index, 0] + tensor[0, index, 2]) / 2 : tensor[0, 0, index];
            var y = nms ? (tensor[0, index, 1] + tensor[0, index, 3]) / 2 : tensor[0, 1, index];
            var nx = (x - padX) / scale;
            var ny = (y - padY) / scale;
            if (!double.IsFinite(nx) || !double.IsFinite(ny) ||
                nx < 0 || nx >= frame.Width || ny < 0 || ny >= frame.Height ||
                !CaptureCoordinateMapper.TryMapFramePointToReference(frame, nx, ny, out var referenceX, out var referenceY))
                continue;
            var point = new FishingPoint(referenceX, referenceY, label);
            if (label == 0 && searchRegion is { } area && !area.Contains(point.X, point.Y))
                continue;
            if (score > results[label].Score)
                results[label] = (point, score);
            if (boxes is null && (fishBoxes is null || label != 0))
                continue;
            var halfWidth = nms ? (tensor[0, index, 2] - tensor[0, index, 0]) / 2 : tensor[0, 2, index] / 2;
            var halfHeight = nms ? (tensor[0, index, 3] - tensor[0, index, 1]) / 2 : tensor[0, 3, index] / 2;
            if (!(halfWidth > 0 && halfHeight > 0) || !float.IsFinite(halfWidth) || !float.IsFinite(halfHeight))
                continue;
            var dx = halfWidth * WindowRegion.ReferenceWidth / (scale * clientArea.Width);
            var dy = halfHeight * WindowRegion.ReferenceHeight / (scale * clientArea.Height);
            var box = new DetectionBox(label,
                Math.Max(0, point.X - dx), Math.Max(0, point.Y - dy),
                Math.Min(WindowRegion.ReferenceWidth, point.X + dx),
                Math.Min(WindowRegion.ReferenceHeight, point.Y + dy), score);
            boxes?.Add(box);
            if (label == 0)
                fishBoxes?.Add(box);
        }
        if (!nms && boxes is not null)
            boxes = SuppressOverlaps(boxes, overlapThreshold / 100d);
        if (!nms && fishBoxes is not null)
            fishBoxes = SuppressOverlaps(fishBoxes, overlapThreshold / 100d);
        return new(results[0].Point, results[1].Point ?? results[2].Point, boxes)
        {
            FishCandidates = fishBoxes?.ConvertAll(box => new FishCandidate(new(box.X, box.Y, 0), box.Score,
                box.Right - box.Left, box.Bottom - box.Top)),
            FloatScore = double.IsNaN(floatScore) ? null : floatScore,
            BestFloatScore = double.IsNaN(rawFloatScore) ? null : rawFloatScore
        };
    }

    private static List<DetectionBox> SuppressOverlaps(List<DetectionBox> boxes, double threshold)
    {
        var kept = new List<DetectionBox>();
        foreach (var box in boxes.OrderByDescending(box => box.Score))
        {
            if (kept.Any(other => other.ClassId == box.ClassId && Overlap(box, other) > threshold))
                continue;
            kept.Add(box);
            if (kept.Count == 100)
                break;
        }
        return kept;
    }

    private static double Overlap(DetectionBox a, DetectionBox b)
    {
        var intersection = Math.Max(0, Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left)) *
            Math.Max(0, Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top));
        return intersection / ((a.Right - a.Left) * (a.Bottom - a.Top) +
            (b.Right - b.Left) * (b.Bottom - b.Top) - intersection);
    }

    public WhiteLineSample? FindWhiteLine(CapturedFrame frame, float threshold, WhiteLineOptions options, int radius,
        PatrolPreview? preview = null)
    {
        if (!CaptureCoordinateMapper.TryGetClientArea(frame, out var clientArea))
            return null;

        var (tensor, scale, padX, padY) = Predict(frame);
        if (tensor.Rank != 3)
            throw new InvalidOperationException("白线模型输出格式不受支持。");
        var height = tensor.Dimensions[1];
        var width = tensor.Dimensions[2];
        var inputWidth = model.InputDimensions[3];
        var inputHeight = model.InputDimensions[2];
        var left = Math.Max(0, options.FeetX - options.OuterRadius - options.RadiusGrowth - 60);
        var right = Math.Min(1920, options.FeetX + options.OuterRadius + options.RadiusGrowth + 60);
        // 扇区只覆盖脚下（旧行为，省一半采样）；扇区跨到 180° 以上（含前方）才把脚点上方也采进来，
        // 否则前方白线根本进不了掩码，前进键永远触发不了。
        var top = options.CoversFront
            ? Math.Max(0, options.FeetY - options.OuterRadius - options.RadiusGrowth - 60)
            : options.FeetY;
        var bottom = Math.Min(1036, options.FeetY + options.OuterRadius + options.RadiusGrowth + 60);
        if (bottom <= top)
            return null;
        var maskWidth = right - left;
        var pixels = new byte[maskWidth * (bottom - top)];
        for (var y = top; y < bottom; y++)
        for (var x = left; x < right; x++)
        {
            if (x < 280 && y >= 975)
                continue;
            var frameX = clientArea.X + x * (double)clientArea.Width / WindowRegion.ReferenceWidth;
            var frameY = clientArea.Y + y * (double)clientArea.Height / WindowRegion.ReferenceHeight;
            var column = Math.Clamp((int)((frameX * scale + padX) * width / inputWidth), 0, width - 1);
            var row = Math.Clamp((int)((frameY * scale + padY) * height / inputHeight), 0, height - 1);
            if (tensor[0, row, column] >= threshold)
                pixels[(y - top) * maskWidth + x - left] = 1;
        }
        if (preview is not null)
            preview.Mask = new(pixels, maskWidth, left, top);
        return WhiteLineMask.Sample(pixels, maskWidth, left, top, options, radius, preview?.Points);
    }

    private (Tensor<float> Tensor, double Scale, int PadX, int PadY) Predict(CapturedFrame frame)
    {
        var (data, width, height, scale, x, y) = Prepare(frame);
        return (model.Run(data, height, width), scale, x, y);
    }

    private (float[] Data, int Width, int Height, double Scale, int PadX, int PadY) Prepare(CapturedFrame frame)
    {
        var dimensions = model.InputDimensions;
        var width = dimensions[3];
        var height = dimensions[2];
        var scale = Math.Min((double)width / frame.Width, (double)height / frame.Height);
        var resizedWidth = Math.Clamp((int)Math.Round(frame.Width * scale), 1, width);
        var resizedHeight = Math.Clamp((int)Math.Round(frame.Height * scale), 1, height);
        var padX = (width - resizedWidth) / 2;
        var padY = (height - resizedHeight) / 2;
        using var input = CapturedFrameMat.Create(frame);
        using var resized = new Mat();
        Cv2.Resize(input, resized, new Size(resizedWidth, resizedHeight));
        var plane = width * height;
        var data = new float[3 * plane];
        Array.Fill(data, 114f / 255);
        for (var row = 0; row < resizedHeight; row++)
        for (var column = 0; column < resizedWidth; column++)
        {
            var pixel = resized.At<Vec4b>(row, column);
            var index = (row + padY) * width + column + padX;
            data[index] = pixel.Item2 / 255f;
            data[index + plane] = pixel.Item1 / 255f;
            data[index + 2 * plane] = pixel.Item0 / 255f;
        }
        return (data, width, height, scale, padX, padY);
    }

    public void Dispose() => model.Dispose();
}
