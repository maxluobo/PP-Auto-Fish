using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace XXB.Windows.Inference;

public enum OnnxBackend { CPU, DirectML, CUDA, TensorRT }

public sealed class OnnxModel : IDisposable
{
    private readonly InferenceSession? session;
    private readonly NvidiaOnnxSession? worker;
    private readonly string input = "";
    // DirectML 的会话不支持同一模型并发 Run（会抛 DmlFusedNode/E_FAIL）；失败帧预标注与检测线程会同时用到同一个模型，这里统一串行。
    private readonly object runGate = new();

    public OnnxModel(string path, bool directMl = false)
        : this(path, directMl ? OnnxBackend.DirectML : OnnxBackend.CPU) { }

    public OnnxModel(string path, OnnxBackend backend, string? cacheDirectory = null, CancellationToken cancellationToken = default)
        : this(path, backend, cacheDirectory, inWorker: false, cancellationToken) { }

    internal OnnxModel(string path, OnnxBackend backend, string? cacheDirectory, bool inWorker,
        CancellationToken cancellationToken = default)
    {
        if (backend is (OnnxBackend.CUDA or OnnxBackend.TensorRT) && !inWorker)
        {
            worker = new NvidiaOnnxSession(path, backend, cacheDirectory, cancellationToken);
            return;
        }
        session = OpenSession(path, backend, cacheDirectory: cacheDirectory);
        input = session.InputNames[0];
    }

    private static InferenceSession OpenSession(string path, OnnxBackend backend, string? profilePrefix = null,
        string? cacheDirectory = null)
    {
        using var options = CreateOptions(backend, profilePrefix);
        ConfigureProvider(options, backend, path, cacheDirectory);
        return new InferenceSession(path, options);
    }

    private static SessionOptions CreateOptions(OnnxBackend backend, string? profilePrefix = null)
    {
        var options = new SessionOptions
        {
            IntraOpNumThreads = 1,
            InterOpNumThreads = 1,
            EnableMemoryPattern = backend != OnnxBackend.DirectML,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL
        };
        if (profilePrefix is not null)
        {
            options.ProfileOutputPathPrefix = profilePrefix;
            options.EnableProfiling = true;
        }
        return options;
    }

    private static void ConfigureProvider(SessionOptions options, OnnxBackend backend, string path,
        string? cacheDirectory, bool allowFallback = true)
    {
        switch (backend)
        {
            case OnnxBackend.DirectML:
                AppendDirectMl(options);
                break;
            case OnnxBackend.TensorRT:
                AppendTensorRt(options, path, cacheDirectory);
                if (allowFallback)
                    options.AppendExecutionProvider_CUDA();
                break;
            case OnnxBackend.CUDA:
                options.AppendExecutionProvider_CUDA();
                break;
            case OnnxBackend.CPU:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(backend));
        }
    }

    internal static void ProbeBackend(OnnxBackend backend)
    {
        // ONNX opset 13: a [1,1,2,2] float MatMul with a 2-scaled identity matrix.
        var model = Convert.FromBase64String(
            "CAg6hQEKEQoBeAoBdxIBeSIGTWF0TXVsEhVYWEIgZW52aXJvbm1lbnQgcHJvYmUqHwgBCAEIAggCEAEiEAAAAEAAAAAAAAAAAAAAAEBCAXdaGwoBeBIWChQIARIQCgIIAQoCCAEKAggCCgIIAmIbCgF5EhYKFAgBEhAKAggBCgIIAQoCCAIKAggCQgQKABAN");
        using var options = CreateOptions(backend);
        options.GraphOptimizationLevel = GraphOptimizationLevel.ORT_DISABLE_ALL;
        if (backend != OnnxBackend.CPU)
            options.AddSessionConfigEntry("session.disable_cpu_ep_fallback", "1");
        ConfigureProvider(options, backend, "", null, allowFallback: false);
        using var session = new InferenceSession(model, options);
        float[] values = [1f, 2f, 3f, 4f];
        var input = NamedOnnxValue.CreateFromTensor("x", new DenseTensor<float>(values, [1, 1, 2, 2]));
        using var result = session.Run([input]);
        if (!result.Single().AsTensor<float>().SequenceEqual([2f, 4f, 6f, 8f]))
            throw new InvalidOperationException("测试推理的输出不符合预期。");
    }

    public int[] InputDimensions => worker?.InputDimensions ?? session!.InputMetadata[input].Dimensions;
    public IReadOnlyDictionary<string, string> Metadata => worker?.Metadata ?? session!.ModelMetadata.CustomMetadataMap;

    private static void AppendTensorRt(SessionOptions options, string path, string? cacheDirectory)
    {
        using var provider = new OrtTensorRTProviderOptions();
        if (!string.IsNullOrEmpty(cacheDirectory))
        {
            using var model = File.OpenRead(path);
            var modelHash = Convert.ToHexString(SHA256.HashData(model));
            var cachePath = Path.Combine(cacheDirectory, OrtEnv.Instance().GetVersionString(), modelHash);
            Directory.CreateDirectory(cachePath);
            provider.UpdateOptions(new Dictionary<string, string>
            {
                ["trt_engine_cache_enable"] = "1",
                ["trt_engine_cache_path"] = cachePath
            });
        }
        options.AppendExecutionProvider_Tensorrt(provider);
    }

    private static void AppendDirectMl(SessionOptions options)
    {
        OnnxRuntimeException? firstError = null;
        // A virtual display adapter can occupy index zero on a remote desktop.
        for (var device = 0; device < 8; device++)
        {
            try
            {
                options.AppendExecutionProvider_DML(device);
                return;
            }
            catch (OnnxRuntimeException error)
            {
                firstError ??= error;
            }
        }
        throw new InvalidOperationException("未找到可用的 DirectML 适配器。", firstError);
    }

    public static double Benchmark(string path, OnnxBackend backend, string? cacheDirectory = null)
    {
        double median;
        using (var model = new OnnxModel(path, backend, cacheDirectory))
            median = model.MeasureInference();
        if (backend == OnnxBackend.DirectML)
            VerifyDirectMl(path);
        return median;
    }

    internal double MeasureInference()
    {
        if (worker is not null)
            return worker.MeasureInference();

        const int warmupCount = 5, sampleCount = 20;
        var benchmark = session!;
        lock (runGate)
        {
            var sample = CreateBenchmarkInput(benchmark);
            for (var i = 0; i < warmupCount; i++)
            {
                using var output = benchmark.Run(sample);
            }

            var samples = new double[sampleCount];
            for (var i = 0; i < samples.Length; i++)
            {
                var start = Stopwatch.GetTimestamp();
                using var output = benchmark.Run(sample);
                samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }

            Array.Sort(samples);
            var middle = samples.Length / 2;
            return (samples[middle - 1] + samples[middle]) / 2;
        }
    }

    private static NamedOnnxValue[] CreateBenchmarkInput(InferenceSession benchmark)
    {
        var name = benchmark.InputNames[0];
        var input = benchmark.InputMetadata[name];
        var shape = input.Dimensions;
        if (input.ElementType != typeof(float) || shape.Length != 4 ||
            shape[1] != 3 || shape[2] <= 0 || shape[3] <= 0 || shape[0] is not (1 or < 0))
            throw new InvalidOperationException("测速需要输入为单张图像且尺寸固定的 YOLO 模型。");

        return [NamedOnnxValue.CreateFromTensor(name, new DenseTensor<float>([1, 3, shape[2], shape[3]]))];
    }

    private static void VerifyDirectMl(string path)
    {
        var directory = Directory.CreateTempSubdirectory("xxb-yolo-");
        try
        {
            using var validation = OpenSession(path, OnnxBackend.DirectML, Path.Combine(directory.FullName, "ort"));
            using (validation.Run(CreateBenchmarkInput(validation))) { }
            using var profile = JsonDocument.Parse(File.ReadAllText(validation.EndProfiling()));
            foreach (var entry in profile.RootElement.EnumerateArray())
            {
                if (entry.TryGetProperty("cat", out var category) && category.GetString() == "Node" &&
                    entry.TryGetProperty("args", out var args) && args.TryGetProperty("provider", out var provider) &&
                    provider.GetString() == "DmlExecutionProvider")
                    return;
            }
            throw new InvalidOperationException("模型没有节点在 DirectML 上运行。");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    public Tensor<float> Run(float[] data, int height, int width) => RunOutputs(data, height, width, firstOnly: true)[0];

    public Tensor<float>[] RunOutputs(float[] data, int height, int width, bool firstOnly = false)
    {
        lock (runGate)
        {
            if (worker is not null)
                return worker.Run(data, height, width, firstOnly);
            using var result = session!.Run([NamedOnnxValue.CreateFromTensor(input, new DenseTensor<float>(data, [1, 3, height, width]))]);
            return (firstOnly ? result.Take(1) : result).Select(Copy).ToArray();
        }
    }

    private static Tensor<float> Copy(DisposableNamedOnnxValue output)
    {
        if (output.AsTensor<float>() is { } scores)
            return new DenseTensor<float>(scores.ToArray(), scores.Dimensions);
        if (output.AsTensor<byte>() is { } mask)
            return new DenseTensor<float>(mask.Select(value => (float)value).ToArray(), mask.Dimensions);
        throw new InvalidOperationException($"模型输出 {output.Name} 的张量类型不受支持。");
    }

    public void Dispose()
    {
        lock (runGate)
        {
            worker?.Dispose();
            session?.Dispose();
        }
    }
}
