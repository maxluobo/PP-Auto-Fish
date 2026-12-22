using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace XXB.Windows.Inference;

internal sealed class NvidiaOnnxSession : IDisposable
{
    private const int Capacity = 32 * 1024 * 1024;
    private const int BenchmarkRequest = 0;
    internal const string WorkerArgument = "--nvidia-inference-worker";
    private readonly NamedPipeServerStream pipe;
    private readonly MemoryMappedFile map;
    private readonly CancellationToken cancellationToken;
    private MemoryMappedViewAccessor? view;
    private Process? process;
    private BinaryReader? reader;
    private BinaryWriter? writer;
    private bool disposed;

    public NvidiaOnnxSession(string model, OnnxBackend backend, string? cacheDirectory, CancellationToken cancellationToken)
    {
        this.cancellationToken = cancellationToken;
        cancellationToken.ThrowIfCancellationRequested();
        var channel = $"XXB-Onnx-{Guid.NewGuid():N}";
        pipe = new NamedPipeServerStream(channel, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            map = MemoryMappedFile.CreateNew(MapName(channel), Capacity);
            view = map.CreateViewAccessor();
            process = StartWorker(channel, model, backend, cacheDirectory);
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                pipe.WaitForConnectionAsync(timeout.Token).GetAwaiter().GetResult();
            }
            reader = new BinaryReader(pipe);
            writer = new BinaryWriter(pipe);
            ReadStatus(TimeSpan.FromMinutes(5), cancellationToken);
            InputDimensions = ReadShape(reader);
            var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
            var count = reader.ReadInt32();
            for (var i = 0; i < count; i++)
                metadata.Add(reader.ReadString(), reader.ReadString());
            Metadata = metadata;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Dispose();
            throw;
        }
        catch (Exception error)
        {
            Dispose();
            var dependencies = backend == OnnxBackend.TensorRT ? "CUDA 12、cuDNN 9 和 TensorRT 10" : "CUDA 12 和 cuDNN 9";
            throw new InvalidOperationException($"{backend} 初始化失败。请检查 {dependencies} 运行库。{error.Message}", error);
        }
    }

    public int[] InputDimensions { get; }
    public IReadOnlyDictionary<string, string> Metadata { get; }

    public Tensor<float>[] Run(float[] data, int height, int width, bool firstOnly)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (height <= 0 || width <= 0 || data.Length > Capacity / sizeof(float) || data.Length != checked(3 * height * width))
            throw new ArgumentException("NVIDIA 推理输入张量尺寸无效。", nameof(data));

        view!.WriteArray(0, data, 0, data.Length);
        writer!.Write(width);
        writer.Write(height);
        writer.Write(firstOnly);
        writer.Flush();
        ReadStatus(TimeSpan.FromSeconds(30), cancellationToken);
        var outputs = new Tensor<float>[reader!.ReadInt32()];
        long offset = 0;
        for (var i = 0; i < outputs.Length; i++)
        {
            var shape = ReadShape(reader);
            var count = shape.Aggregate(1, (size, dimension) => checked(size * dimension));
            offset = CheckRange(offset, count);
            var values = new float[count];
            view.ReadArray(offset - (long)count * sizeof(float), values, 0, count);
            outputs[i] = new DenseTensor<float>(values, shape);
        }
        return outputs;
    }

    internal double MeasureInference()
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Zero in the width field requests a benchmark in the worker, without transferring tensors.
        writer!.Write(BenchmarkRequest);
        writer.Flush();
        ReadStatus(TimeSpan.FromMinutes(2), cancellationToken);
        return reader!.ReadDouble();
    }

    private static Process StartWorker(string channel, string model, OnnxBackend backend, string? cacheDirectory)
    {
        var directory = NvidiaRuntimePackages.NvidiaDirectory;
        if (!File.Exists(Path.Combine(directory, "onnxruntime.dll")))
            throw new FileNotFoundException("未找到 XXB NVIDIA 推理组件。");
        var start = CreateWorkerStartInfo();
        foreach (var argument in new[] { WorkerArgument, channel, backend.ToString(), Path.GetFullPath(model), cacheDirectory ?? "" })
            start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new InvalidOperationException("无法启动 NVIDIA 推理进程。");
    }

    internal static ProcessStartInfo CreateWorkerStartInfo()
    {
var application = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(application) || !File.Exists(application))
            throw new FileNotFoundException("无法确定当前应用程序路径。");
        var start = new ProcessStartInfo(application)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        var directory = NvidiaRuntimePackages.NvidiaDirectory;
        var runtimePaths = new List<string> { directory, NvidiaRuntimePackages.InstallDirectory };
        runtimePaths.AddRange(NvidiaRuntimePackages.All.Select(package =>
            Path.Combine(NvidiaRuntimePackages.InstallDirectory, package.Id)));
        if (Environment.GetEnvironmentVariable("XXB_NVIDIA_RUNTIME_DIR") is { Length: > 0 } configured)
            runtimePaths.AddRange(configured.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(Path.IsPathFullyQualified));
        if (Environment.GetEnvironmentVariable("CUDA_PATH") is { Length: > 0 } cuda)
            runtimePaths.Add(Path.Combine(cuda, "bin"));
        start.Environment["PATH"] = string.Join(Path.PathSeparator, runtimePaths.Where(Directory.Exists))
            + Path.PathSeparator + start.Environment["PATH"];
        return start;
    }

    internal static void ConfigureWorkerRuntime()
    {
        var library = Path.Combine(NvidiaRuntimePackages.NvidiaDirectory, "onnxruntime.dll");
        NativeLibrary.SetDllImportResolver(typeof(OrtEnv).Assembly, (name, _, _) =>
            name == "onnxruntime" ? NativeLibrary.Load(library) : IntPtr.Zero);
    }

    private void ReadStatus(TimeSpan limit, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);
        var status = new byte[1];
        try
        {
            pipe.ReadExactlyAsync(status, timeout.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Dispose();
            throw new TimeoutException("NVIDIA 推理进程响应超时。");
        }
        if (status[0] != 0)
            throw new InvalidOperationException(reader!.ReadString());
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        pipe.Dispose();
        if (process is not null)
        {
            try
            {
                if (!process.WaitForExit(300))
                    process.Kill();
            }
            catch (InvalidOperationException) { }
            finally
            {
                process.Dispose();
            }
        }
        view?.Dispose();
        map?.Dispose();
    }

    internal static int RunWorker(string channel, string mode, string modelPath, string cacheDirectory)
    {
        using var pipe = new NamedPipeClientStream(".", channel, PipeDirection.InOut);
        try
        {
            pipe.Connect(10000);
        }
        catch (TimeoutException)
        {
            return 1;
        }

        using var reader = new BinaryReader(pipe);
        using var writer = new BinaryWriter(pipe);
        try
        {
            if (!Enum.TryParse<OnnxBackend>(mode, out var backend) || backend is not (OnnxBackend.CUDA or OnnxBackend.TensorRT))
                throw new ArgumentException("未知的 NVIDIA 推理设备。");
            ConfigureWorkerRuntime();
            using var map = MemoryMappedFile.OpenExisting(MapName(channel), MemoryMappedFileRights.ReadWrite);
            using var view = map.CreateViewAccessor();
            using var model = new OnnxModel(modelPath, backend, cacheDirectory, inWorker: true);
            writer.Write((byte)0);
            WriteShape(writer, model.InputDimensions);
            writer.Write(model.Metadata.Count);
            foreach (var (key, value) in model.Metadata)
            {
                writer.Write(key);
                writer.Write(value);
            }
            writer.Flush();

            var input = Array.Empty<float>();
            while (true)
            {
                var width = reader.ReadInt32();
                if (width == BenchmarkRequest)
                {
                    var median = model.MeasureInference();
                    writer.Write((byte)0);
                    writer.Write(median);
                    writer.Flush();
                    continue;
                }

                var height = reader.ReadInt32();
                var firstOnly = reader.ReadBoolean();
                var elements = checked(3 * height * width);
                CheckRange(0, elements);
                if (input.Length != elements)
                    input = new float[elements];
                view.ReadArray(0, input, 0, input.Length);
                var outputs = model.RunOutputs(input, height, width, firstOnly);
                long offset = 0;
                foreach (var tensor in outputs)
                {
                    var values = ((DenseTensor<float>)tensor).Buffer;
                    if (!MemoryMarshal.TryGetArray<float>(values, out var array))
                        throw new InvalidOperationException("无法访问 NVIDIA 推理输出。");
                    var end = CheckRange(offset, array.Count);
                    view.WriteArray(offset, array.Array!, array.Offset, array.Count);
                    offset = end;
                }
                writer.Write((byte)0);
                writer.Write(outputs.Length);
                foreach (var output in outputs)
                    WriteShape(writer, output.Dimensions);
                writer.Flush();
            }
        }
        catch (EndOfStreamException)
        {
            return 0;
        }
        catch (Exception error)
        {
            try
            {
                writer.Write((byte)1);
                writer.Write(error.GetBaseException().Message);
                writer.Flush();
            }
            catch (IOException) { }
            return 1;
        }
    }

    private static string MapName(string channel) => @"Local\" + channel;

    private static long CheckRange(long offset, int elements)
    {
        var end = offset + (long)elements * sizeof(float);
        if (elements < 0 || end > Capacity)
            throw new InvalidDataException("NVIDIA 推理张量超过共享缓冲区。");
        return end;
    }

    private static void WriteShape(BinaryWriter writer, ReadOnlySpan<int> shape)
    {
        writer.Write(shape.Length);
        foreach (var dimension in shape)
            writer.Write(dimension);
    }

    private static int[] ReadShape(BinaryReader reader)
    {
        var rank = reader.ReadInt32();
        if (rank is < 0 or > 16)
            throw new InvalidDataException("NVIDIA 推理张量维度无效。");
        var dimensions = new int[rank];
        for (var i = 0; i < dimensions.Length; i++)
            dimensions[i] = reader.ReadInt32();
        return dimensions;
    }
}
