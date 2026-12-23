using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace XXB.Desktop.Session;

/// <summary>
/// 湖钓诊断日志（JSONL）：每次运行一个文件，写入 data/logs/fishing-yyyy-MM-dd-HHmmss.jsonl
/// （按运行开始时刻命名，运行跨过零点也不换文件）。每行一个带时间戳的事件，记录一次抛竿尝试各阶段的测量值与成败原因。
/// 写入失败只记录原因并停止写入，不向调用方抛异常，避免影响钓鱼主循环。
/// </summary>
internal sealed class FishingTelemetry : IDisposable
{
    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly object gate = new();
    private readonly string filePath;
    private StreamWriter? writer;
    private bool disposed;
    private string? failure;

    public FishingTelemetry(string logDirectory, DateTime? startedAt = null)
    {
        filePath = Path.Combine(logDirectory, FileName(startedAt ?? DateTime.Now));
    }

    /// <summary>本次运行的日志文件完整路径（运行期间不变）。</summary>
    public string FilePath => filePath;

    /// <summary>写入失败的原因；正常时为 null。</summary>
    public string? Failure
    {
        get { lock (gate) return failure; }
    }

    /// <summary>数值统一保留小数位，非有限值归零，避免 JSON 里出现 NaN。</summary>
    public static double Round(double value, int digits = 1) =>
        double.IsFinite(value) ? Math.Round(value, digits) : 0;

    public static string FileName(DateTime startedAt) => $"fishing-{startedAt:yyyy-MM-dd-HHmmss}.jsonl";

    public void Emit(string ev, Dictionary<string, object?> fields)
    {
        lock (gate)
        {
            if (disposed || failure is not null)
                return;
            try
            {
                var target = EnsureWriter();
                var line = new Dictionary<string, object?>(fields.Count + 2)
                {
                    ["ts"] = DateTime.Now.ToString("HH:mm:ss.fff"),
                    ["ev"] = ev
                };
                foreach (var pair in fields)
                    line[pair.Key] = pair.Value;
                target.WriteLine(JsonSerializer.Serialize(line, Json));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                or NotSupportedException or ObjectDisposedException or JsonException)
            {
                failure = error.Message;
                try { writer?.Dispose(); } catch { /* 已失败，丢弃即可 */ }
                writer = null;
            }
        }
    }

    private StreamWriter EnsureWriter()
    {
        if (writer is not null)
            return writer;
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        var stream = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        writer = new StreamWriter(stream, Utf8) { AutoFlush = true };
        return writer;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            try { writer?.Dispose(); } catch { /* 关闭失败不影响退出 */ }
            writer = null;
        }
    }
}
