using System.IO;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;

namespace XXB.Windows.Inference;

internal readonly record struct ImageSearchHit(int X, int Y, int Width, int Height, double Score, double Scale);

internal sealed class FishingImageSearch : IDisposable
{
    private const int ScaleStepPercent = 5;
    private const int CoarseStepPercent = 25;
    private const double CoarseScale = .25;
    private const int RefinementCandidateLimit = 8;
    private const double FastPathScoreMargin = .1;
    private const double FastPathPeakSeparation = .08;
    private const int MaximumTemplateDimension = 8192;
    private const long MaximumTemplatePixels = 16 * 1024 * 1024;
    private const long MaximumVariantPixels = 32 * 1024 * 1024;

    private sealed record TemplateVariant(Mat Image, Mat? Mask, int OpaquePixels, bool UsesSquaredDifference, double Scale);
    private readonly record struct MatchResult(int X, int Y, double Score, double PeakSeparation);
    private readonly record struct Candidate(int X, int Y, double Score, double Scale);

    private readonly TemplateVariant[] variants;
    private readonly TemplateVariant[] boundaryVariants;
    private readonly TemplateVariant[] coarseVariants;
    private readonly int similarity;
    private readonly int minimumScalePercent;
    private readonly int maximumScalePercent;

    public FishingImageSearch(byte[] encoded, ImageSearchOptions options, bool useAlpha = true)
    {
        similarity = Math.Clamp(options.Similarity, 0, 100);
        minimumScalePercent = Math.Clamp(options.MinimumScalePercent,
            ImageSearchOptions.MinimumScalePercentLimit, ImageSearchOptions.MaximumScalePercentLimit);
        maximumScalePercent = Math.Clamp(options.MaximumScalePercent,
            minimumScalePercent, ImageSearchOptions.MaximumScalePercentLimit);
        using var decoded = Cv2.ImDecode(encoded, ImreadModes.Unchanged);
        if (decoded.Empty() || decoded.Depth() != MatType.CV_8U ||
            decoded.Channels() is not (1 or 3 or 4))
            throw new InvalidDataException("模板图片无法读取或格式不受支持。");
        ValidateTemplateSize(decoded.Width, decoded.Height);

        var matchAlpha = useAlpha && decoded.Channels() == 4;
        var created = new List<TemplateVariant>();
        var createdBoundary = new List<TemplateVariant>();
        var coarse = new List<TemplateVariant>();
        try
        {
            var lowerBoundaryPercent = Math.Max(ScaleStepPercent,
                (minimumScalePercent - 1) / ScaleStepPercent * ScaleStepPercent);
            var upperBoundaryPercent = (maximumScalePercent / ScaleStepPercent + 1) * ScaleStepPercent;
            var scalePercents = Enumerable.Range(minimumScalePercent,
                    maximumScalePercent - minimumScalePercent + 1)
                .Where(percent => percent % ScaleStepPercent == 0)
                .Append(minimumScalePercent)
                .Append(maximumScalePercent)
                // Keep the original-size fast probe even when the configured range excludes 100%.
                .Append(100)
                .Append(lowerBoundaryPercent)
                .Append(upperBoundaryPercent)
                .Distinct()
                .OrderBy(percent => GetScalePriority(percent / 100d))
                .Select(percent =>
                {
                    var scale = percent / 100d;
                    return (Scale: scale,
                        Width: Math.Max(1, (int)Math.Round(decoded.Width * scale)),
                        Height: Math.Max(1, (int)Math.Round(decoded.Height * scale)));
                })
                .DistinctBy(item => (item.Width, item.Height))
                .ToArray();
            var totalVariantPixels = scalePercents.Sum(item => (long)item.Width * item.Height);
            if (totalVariantPixels > MaximumVariantPixels)
                throw new InvalidDataException("模板缩放版本总尺寸超出限制。");

            foreach (var variantSize in scalePercents)
            {
                var scale = variantSize.Scale;
                var width = variantSize.Width;
                var height = variantSize.Height;

                using var resized = new Mat();
                if (width == decoded.Width && height == decoded.Height)
                    decoded.CopyTo(resized);
                else
                    Cv2.Resize(decoded, resized, new Size(width, height), 0, 0,
                        scale < 1 ? InterpolationFlags.Area : InterpolationFlags.Cubic);

                using var image = new Mat();
                switch (resized.Channels())
                {
                    case 1:
                        resized.CopyTo(image);
                        break;
                    case 3:
                        Cv2.CvtColor(resized, image, ColorConversionCodes.BGR2GRAY);
                        break;
                    case 4:
                        Cv2.CvtColor(resized, image, ColorConversionCodes.BGRA2GRAY);
                        break;
                }

                Mat? mask = null;
                var opaquePixels = width * height;
                if (matchAlpha)
                {
                    using var channel = new Mat();
                    using var binary = new Mat();
                    Cv2.ExtractChannel(resized, channel, 3);
                    Cv2.Threshold(channel, binary, 127, 255, ThresholdTypes.Binary);
                    opaquePixels = Cv2.CountNonZero(binary);
                    if (opaquePixels == 0)
                        continue;
                    if (opaquePixels != width * height)
                        mask = binary.Clone();
                }

                Cv2.MeanStdDev(image, out _, out var deviation);
                var usesSquaredDifference = mask is not null ||
                    deviation.Val0 + deviation.Val1 + deviation.Val2 < 1e-6;
                var percent = (int)Math.Round(scale * 100);
                var target = percent == 100 || IsScaleInRange(scale) ? created : createdBoundary;
                target.Add(new(image.Clone(), mask, opaquePixels, usesSquaredDifference, scale));
            }

            if (created.Count == 0)
                throw new InvalidDataException("模板没有可匹配的像素。");

            var coarseSources = created.Where(item =>
                    IsScaleInRange(item.Scale) &&
                    (Math.Round(item.Scale * 100) % CoarseStepPercent == 0 ||
                     Math.Abs(item.Scale * 100 - minimumScalePercent) < 1e-7 ||
                     Math.Abs(item.Scale * 100 - maximumScalePercent) < 1e-7))
                .ToList();
            if (coarseSources.Count == 0)
            {
                // Narrow custom ranges may not contain one of the usual 25% coarse scales.
                var closest = created.Where(item => IsScaleInRange(item.Scale))
                    .MinBy(item => Math.Abs(item.Scale - 1));
                if (closest is not null)
                    coarseSources.Add(closest);
            }
            var native = created.First(item => Math.Abs(item.Scale - 1) < 1e-7);
            if (!coarseSources.Contains(native))
                coarseSources.Insert(0, native);

            foreach (var variant in coarseSources)
                if (Downsample(variant, CoarseScale) is { } coarseVariant)
                    coarse.Add(coarseVariant);

            variants = [.. created];
            boundaryVariants = [.. createdBoundary];
            coarseVariants = [.. coarse];
        }
        catch
        {
            DisposeVariants(created);
            DisposeVariants(createdBoundary);
            DisposeVariants(coarse);
            throw;
        }
    }

    private static void ValidateTemplateSize(int width, int height)
    {
        if (width > MaximumTemplateDimension || height > MaximumTemplateDimension ||
            (long)width * height > MaximumTemplatePixels)
            throw new InvalidDataException("模板图片尺寸超出限制。");
    }

    private static TemplateVariant? Downsample(TemplateVariant variant, double scale)
    {
        var width = Math.Max(1, (int)Math.Round(variant.Image.Width * scale));
        var height = Math.Max(1, (int)Math.Round(variant.Image.Height * scale));
        var image = new Mat();
        Cv2.Resize(variant.Image, image, new Size(width, height), 0, 0, InterpolationFlags.Area);

        Mat? mask = null;
        var opaquePixels = width * height;
        if (variant.Mask is not null)
        {
            using var resizedMask = new Mat();
            using var binaryMask = new Mat();
            Cv2.Resize(variant.Mask, resizedMask, new Size(width, height), 0, 0, InterpolationFlags.Area);
            Cv2.Threshold(resizedMask, binaryMask, 0, 255, ThresholdTypes.Binary);
            opaquePixels = Cv2.CountNonZero(binaryMask);
            if (opaquePixels == 0)
            {
                image.Dispose();
                return null;
            }
            if (opaquePixels > 0 && opaquePixels != width * height)
                mask = binaryMask.Clone();
        }

        Cv2.MeanStdDev(image, out _, out var deviation);
        var usesSquaredDifference = mask is not null ||
            deviation.Val0 + deviation.Val1 + deviation.Val2 < 1e-6;
        return new(image, mask, opaquePixels, usesSquaredDifference, variant.Scale);
    }

    internal static Rect SearchBounds(WindowRegion region, int frameWidth, int frameHeight)
    {
        if (!CaptureCoordinateMapper.TryMapReferenceRegionToFrame(
                new FrameBounds(0, 0, frameWidth, frameHeight), frameWidth, frameHeight,
                region, frameWidth, frameHeight, out var bounds))
            return new(0, 0, 0, 0);
        return new(bounds.X, bounds.Y, bounds.Width, bounds.Height);
    }

    internal static Rect SearchBounds(WindowRegion region, int targetWidth, int targetHeight,
        CapturedFrame coordinateFrame)
    {
        if (!CaptureCoordinateMapper.TryMapReferenceRegionToFrame(coordinateFrame, region,
                targetWidth, targetHeight, out var bounds))
            return new(0, 0, 0, 0);
        return new(bounds.X, bounds.Y, bounds.Width, bounds.Height);
    }

    public ImageSearchHit? Find(Mat frame, WindowRegion referenceRegion,
        CapturedFrame? coordinateFrame = null, CancellationToken cancellationToken = default,
        bool reportBelowThreshold = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Rect bounds;
        if (coordinateFrame is null)
            bounds = SearchBounds(referenceRegion, frame.Width, frame.Height);
        else if (CaptureCoordinateMapper.TryMapReferenceRegionToFrame(coordinateFrame, referenceRegion,
                     frame.Width, frame.Height, out var mapped))
            bounds = new(mapped.X, mapped.Y, mapped.Width, mapped.Height);
        else
            return null;
        if (frame.Empty() || bounds.Width <= 0 || bounds.Height <= 0)
            return null;

        using var cropped = new Mat(frame, bounds);
        cancellationToken.ThrowIfCancellationRequested();
        using var imageBuffer = new Mat();
        var image = cropped;
        switch (cropped.Channels())
        {
            case 1:
                break;
            case 3:
                Cv2.CvtColor(cropped, imageBuffer, ColorConversionCodes.BGR2GRAY);
                cancellationToken.ThrowIfCancellationRequested();
                image = imageBuffer;
                break;
            case 4:
                Cv2.CvtColor(cropped, imageBuffer, ColorConversionCodes.BGRA2GRAY);
                cancellationToken.ThrowIfCancellationRequested();
                image = imageBuffer;
                break;
            default:
                return null;
        }

        var coarseWidth = Math.Max(1, (int)Math.Round(image.Width * CoarseScale));
        var coarseHeight = Math.Max(1, (int)Math.Round(image.Height * CoarseScale));
        using var coarseImage = new Mat();
        Cv2.Resize(image, coarseImage, new Size(coarseWidth, coarseHeight), 0, 0, InterpolationFlags.Area);
        cancellationToken.ThrowIfCancellationRequested();

        var candidates = new List<Candidate>(coarseVariants.Length);
        var coarseScaleX = coarseWidth / (double)image.Width;
        var coarseScaleY = coarseHeight / (double)image.Height;
        var exactScaleVariant = coarseVariants.FirstOrDefault(item => Math.Abs(item.Scale - 1) < 1e-7);
        Candidate? exactScaleCandidate = null;
        ImageSearchHit? best = null;
        if (exactScaleVariant is not null &&
            Match(coarseImage, exactScaleVariant, measurePeakSeparation: IsScaleInRange(1),
                cancellationToken: cancellationToken) is { } exactMatch)
        {
            exactScaleCandidate = new(exactMatch.X, exactMatch.Y, exactMatch.Score, exactScaleVariant.Scale);
            var exactVariant = variants.First(item => Math.Abs(item.Scale - 1) < 1e-7);
            var exactHit = Refine(image, bounds, coarseScaleX, coarseScaleY,
                exactScaleCandidate.Value, [exactVariant], cancellationToken);
            if (IsScaleInRange(1))
            {
                best = exactHit;
                var fastPathThreshold = Math.Min(1, similarity / 100d + FastPathScoreMargin);
                if (best is { } hit && hit.Score >= fastPathThreshold &&
                    exactMatch.PeakSeparation >= FastPathPeakSeparation)
                    return hit;
                candidates.Add(exactScaleCandidate.Value);
            }
        }

        foreach (var variant in coarseVariants)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Math.Abs(variant.Scale - 1) < 1e-7)
                continue;
            var match = Match(coarseImage, variant, cancellationToken: cancellationToken);
            if (match is { } hit)
                candidates.Add(new(hit.X, hit.Y, hit.Score, variant.Scale));
        }
        if (candidates.Count == 0)
            return null;

        var refinementCandidates = candidates
            .OrderByDescending(item => item.Score)
            .Take(RefinementCandidateLimit)
            .OrderBy(item => GetScalePriority(item.Scale))
            .ThenByDescending(item => item.Score);
        foreach (var candidate in refinementCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidateVariants = variants.Where(item =>
                IsScaleInRange(item.Scale) && Math.Abs(item.Scale - candidate.Scale) <= .12501);
            if (exactScaleCandidate == candidate)
                candidateVariants = candidateVariants.Where(item => Math.Abs(item.Scale - 1) >= 1e-7);
            var refined = Refine(image, bounds, coarseScaleX, coarseScaleY,
                candidate, candidateVariants, cancellationToken);
            if (refined is { } hit && (best is null || hit.Score > best.Value.Score))
                best = hit;

            if (best is { Score: >= 0.9999999 })
                break;
        }

        if (best is not { } result)
            return null;
        // 诊断用途：阈值以下也返回最高分，供日志记录「离命中还差多少」；命中判定不变。
        if (result.Score < similarity / 100d)
            return reportBelowThreshold ? result : null;

        // Check the nearest out-of-range candidate when the winning scale touches a configured edge.
        var resultPercent = (int)Math.Round(result.Scale * 100);
        var lowerEdgePercent = (minimumScalePercent + ScaleStepPercent - 1) / ScaleStepPercent * ScaleStepPercent;
        var upperEdgePercent = maximumScalePercent / ScaleStepPercent * ScaleStepPercent;
        var boundaryPercents = new List<int>(2);
        if (resultPercent == minimumScalePercent || resultPercent == lowerEdgePercent)
            boundaryPercents.Add(Math.Max(ScaleStepPercent,
                (minimumScalePercent - 1) / ScaleStepPercent * ScaleStepPercent));
        if (resultPercent == maximumScalePercent || resultPercent == upperEdgePercent)
            boundaryPercents.Add((maximumScalePercent / ScaleStepPercent + 1) * ScaleStepPercent);

        if (boundaryPercents.Count == 0)
            return result;

        var boundaryCandidate = new Candidate(
            (int)Math.Round((result.X - bounds.X) * coarseScaleX),
            (int)Math.Round((result.Y - bounds.Y) * coarseScaleY),
            result.Score, result.Scale);
        foreach (var percent in boundaryPercents.Distinct())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var scale = percent / 100d;
            var boundaryVariant = boundaryVariants.FirstOrDefault(item => Math.Abs(item.Scale - scale) < 1e-7) ??
                variants.FirstOrDefault(item => Math.Abs(item.Scale - scale) < 1e-7);
            if (boundaryVariant is null)
                continue;

            var outsideHit = Refine(image, bounds, coarseScaleX, coarseScaleY,
                boundaryCandidate, [boundaryVariant], cancellationToken);
            if (outsideHit is { } outside && outside.Score > result.Score + 1e-5)
                return null;
        }

        return result;
    }

    private bool IsScaleInRange(double scale) =>
        scale * 100 >= minimumScalePercent - 1e-7 &&
        scale * 100 <= maximumScalePercent + 1e-7;

    private int GetScalePriority(double scale)
    {
        var percent = (int)Math.Round(scale * 100);
        if (!IsScaleInRange(scale))
            return 2000 + percent;

        return percent switch
        {
            100 => 0,
            150 => 1,
            200 => 2,
            _ => 1000 + percent
        };
    }

    private ImageSearchHit? Refine(Mat image, Rect bounds, double coarseScaleX, double coarseScaleY,
        Candidate candidate, IEnumerable<TemplateVariant> candidateVariants,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var nativeVariant = variants.First(item => Math.Abs(item.Scale - 1) < 1e-7);
        var centerX = (int)Math.Round(candidate.X / coarseScaleX);
        var centerY = (int)Math.Round(candidate.Y / coarseScaleY);
        var expectedWidth = (int)Math.Round(nativeVariant.Image.Width * candidate.Scale);
        var expectedHeight = (int)Math.Round(nativeVariant.Image.Height * candidate.Scale);
        var margin = Math.Max(12, (int)Math.Ceiling(Math.Max(expectedWidth, expectedHeight) * .15));
        var left = Math.Max(0, centerX - margin);
        var top = Math.Max(0, centerY - margin);
        var right = Math.Min(image.Width, centerX + expectedWidth + margin + 1);
        var bottom = Math.Min(image.Height, centerY + expectedHeight + margin + 1);
        if (right <= left || bottom <= top)
            return null;

        using var local = new Mat(image, new Rect(left, top, right - left, bottom - top));
        ImageSearchHit? best = null;
        foreach (var variant in candidateVariants)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var match = Match(local, variant, cancellationToken: cancellationToken);
            if (match is not { } hit)
                continue;

            if (best is null || hit.Score > best.Value.Score)
                best = new(bounds.X + left + hit.X, bounds.Y + top + hit.Y,
                    variant.Image.Width, variant.Image.Height, hit.Score, variant.Scale);
            if (hit.Score >= 1 - 1e-7)
                break;
        }
        return best;
    }

    private static MatchResult? Match(Mat image, TemplateVariant variant, bool measurePeakSeparation = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (variant.Image.Width > image.Width || variant.Image.Height > image.Height)
            return null;

        using var result = new Mat();
        var mode = variant.UsesSquaredDifference
            ? TemplateMatchModes.SqDiff
            : TemplateMatchModes.CCoeffNormed;
        if (variant.Mask is null)
            Cv2.MatchTemplate(image, variant.Image, result, mode);
        else
            Cv2.MatchTemplate(image, variant.Image, result, mode, variant.Mask);

        cancellationToken.ThrowIfCancellationRequested();
        Cv2.MinMaxLoc(result, out var minimum, out var maximum, out var min, out var max);
        var location = variant.UsesSquaredDifference ? min : max;
        var score = ToScore(variant.UsesSquaredDifference ? minimum : maximum, variant);
        var peakSeparation = 0d;
        if (measurePeakSeparation)
        {
            var radiusX = Math.Max(1, variant.Image.Width / 2);
            var radiusY = Math.Max(1, variant.Image.Height / 2);
            var left = Math.Max(0, location.X - radiusX);
            var top = Math.Max(0, location.Y - radiusY);
            var right = Math.Min(result.Width, location.X + radiusX + 1);
            var bottom = Math.Min(result.Height, location.Y + radiusY + 1);
            var suppressedPixels = (long)(right - left) * (bottom - top);
            if ((long)result.Width * result.Height > suppressedPixels)
            {
                // Ignore overlapping placements of the winning match when measuring a distinct peak.
                using (var suppressed = new Mat(result, new Rect(left, top, right - left, bottom - top)))
                    suppressed.SetTo(variant.UsesSquaredDifference
                        ? new Scalar(double.PositiveInfinity)
                        : new Scalar(-2));

                Cv2.MinMaxLoc(result, out var secondMinimum, out var secondMaximum, out _, out _);
                var secondScore = ToScore(
                    variant.UsesSquaredDifference ? secondMinimum : secondMaximum, variant);
                peakSeparation = Math.Max(0, score - secondScore);
            }
        }

        return new(location.X, location.Y, score, peakSeparation);
    }

    private static double ToScore(double value, TemplateVariant variant) =>
        Math.Clamp(variant.UsesSquaredDifference
            ? 1 - Math.Sqrt(Math.Max(value, 0) /
                ((double)variant.Image.Channels() * variant.OpaquePixels)) / 255
            : value, 0, 1);

    private static void DisposeVariants(IEnumerable<TemplateVariant> values)
    {
        foreach (var variant in values)
        {
            variant.Mask?.Dispose();
            variant.Image.Dispose();
        }
    }

    public void Dispose()
    {
        DisposeVariants(variants);
        DisposeVariants(boundaryVariants);
        DisposeVariants(coarseVariants);
    }
}
