using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using XXB.Desktop.Session;
using XXB.Desktop.ViewModels;

namespace XXB.Desktop.ChildSession;

internal sealed record ChildControlRequest(
    string Command,
    string? ModuleId = null,
    bool? IsRunning = null,
    string? TemplateName = null,
    string? ExecutablePath = null);
internal sealed record ChildControlModuleState(string Id, string Name, bool IsRunning, string Phase);
internal sealed record ChildControlLog(DateTime Time, string Level, string Source, string Message, long Sequence);
internal sealed record ChildControlRecognitionFish(string Name, int RunCount, int TotalCount,
    string[] Habitats, string Quality, string? RunShimmerScreenshotPath = null,
    [property: JsonPropertyName("ShimmerScreenshotPath")] string? TotalShimmerScreenshotPath = null);
internal sealed record ChildControlResponse(
    bool Succeeded,
    string? Error,
    uint SessionId,
    ChildControlModuleState[] Modules,
    ChildControlLog[] Logs,
    string[] FishingTemplates,
    string? SelectedFishingTemplate,
    bool CanSelectFishingTemplate,
    string? RecognitionRunRuntime = null,
    int RecognitionRunTotalCount = 0,
    string? RecognitionRuntime = null,
    int RecognitionTotalCount = 0,
    string? RecognitionRunEfficiency = null,
    string? RecognitionEfficiency = null,
    ChildControlRecognitionFish[]? RecognitionFish = null);

internal static class ChildSessionControlPipe
{
    private const string PipePrefix = "XXB.ChildControl.";

    public static string GetPipeName(uint sessionId) => $"{PipePrefix}{sessionId}";
}

internal sealed class ChildSessionControlServer : IDisposable
{
    private readonly WorkingSession session;
    private readonly WorkbenchViewModel viewModel;
    private readonly Dispatcher dispatcher;
    private readonly uint sessionId;
    private readonly CancellationTokenSource cancellation = new();
    private readonly Task serverTask;

    public ChildSessionControlServer(
        WorkingSession session,
        WorkbenchViewModel viewModel,
        uint sessionId,
        Dispatcher dispatcher)
    {
        this.session = session;
        this.viewModel = viewModel;
        this.sessionId = sessionId;
        this.dispatcher = dispatcher;
        serverTask = Task.Run(() => ServeAsync(cancellation.Token));
    }

    private async Task ServeAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(
                    ChildSessionControlPipe.GetPipeName(sessionId),
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(cancellationToken);
                using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 1024, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true)
                {
                    AutoFlush = true
                };

                var message = await reader.ReadLineAsync(cancellationToken);
                if (message is null)
                    continue;

                ChildControlResponse response;
                try
                {
                    var request = JsonSerializer.Deserialize<ChildControlRequest>(message);
                    response = await dispatcher.InvokeAsync(() => request is null
                        ? CreateResponse(false, "无效的控制请求。")
                        : HandleRequest(request)).Task.WaitAsync(cancellationToken);
                }
                catch (JsonException)
                {
                    response = await dispatcher.InvokeAsync(
                        () => CreateResponse(false, "无法读取控制请求。")).Task.WaitAsync(cancellationToken);
                }

                await writer.WriteLineAsync(JsonSerializer.Serialize(response).AsMemory(), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    private ChildControlResponse HandleRequest(ChildControlRequest request)
    {
        switch (request.Command)
        {
            case "snapshot":
                return CreateResponse(true, null);
            case "set-module":
                if (request.ModuleId is not { } moduleName ||
                    !Enum.TryParse<ModuleId>(moduleName, ignoreCase: false, out var module) ||
                    !Enum.IsDefined(module) || module != ModuleId.Fishing ||
                    request.IsRunning is not { } isRunning)
                    return CreateResponse(false, "模块控制请求无效。");

                session.SetModuleRunning(module, isRunning);
                return CreateResponse(true, null);
            case "set-fishing-template":
                if (request.TemplateName is not { } templateName ||
                    !session.FishingTemplates.Contains(templateName))
                    return CreateResponse(false, "分身中不存在这个钓鱼模板。");
                if (!viewModel.CanEditPatrolMethod)
                    return CreateResponse(false, "钓鱼运行期间无法切换模板。");

                viewModel.SelectedFishingTemplate = templateName;
                return viewModel.SelectedFishingTemplate == templateName
                    ? CreateResponse(true, null)
                    : CreateResponse(false, "分身未能应用所选钓鱼模板。");
            case "launch-game":
                return LaunchGame(request.ExecutablePath);
            case "activate-window":
                return ActivateWindow();
            default:
                return CreateResponse(false, "不支持此控制请求。");
        }
    }

    private ChildControlResponse ActivateWindow()
    {
        var window = Application.Current?.MainWindow;
        if (window is null)
            return CreateResponse(false, "分身中的 PP Auto Fish 主窗口尚未准备好。");

        try
        {
            if (!window.IsVisible)
                window.Show();
            if (window.WindowState == WindowState.Minimized)
                window.WindowState = WindowState.Normal;

            var handle = new WindowInteropHelper(window).Handle;
            if (handle == nint.Zero)
                return CreateResponse(false, "无法获取分身中的 PP Auto Fish 窗口句柄。");

            var currentThreadId = GetCurrentThreadId();
            var foregroundWindow = GetForegroundWindow();
            var foregroundThreadId = foregroundWindow == nint.Zero
                ? 0
                : GetWindowThreadProcessId(foregroundWindow, out _);
            var attached = foregroundThreadId != 0 &&
                foregroundThreadId != currentThreadId &&
                AttachThreadInput(currentThreadId, foregroundThreadId, true);
            try
            {
                var activated = window.Activate();
                _ = ShowWindow(handle, SwRestore);
                _ = BringWindowToTop(handle);
                var foreground = SetForegroundWindow(handle);
                _ = SetFocus(handle);
                window.Focus();
                return activated || foreground || GetForegroundWindow() == handle
                    ? CreateResponse(true, null)
                    : CreateResponse(false, "Windows 未能将分身中的 PP Auto Fish 切到前台。");
            }
            finally
            {
                if (attached)
                    _ = AttachThreadInput(currentThreadId, foregroundThreadId, false);
            }
        }
        catch (InvalidOperationException error)
        {
            return CreateResponse(false, $"无法激活分身中的 PP Auto Fish：{error.GetBaseException().Message}");
        }
    }

    private ChildControlResponse LaunchGame(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return CreateResponse(false, "游戏路径无效，请重新选择游戏程序。");

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(executablePath);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return CreateResponse(false, $"游戏路径无效：{error.GetBaseException().Message}");
        }

        if (!File.Exists(fullPath))
            return CreateResponse(false, "游戏程序不存在，请重新选择游戏路径。");

        try
        {
            var startInfo = new ProcessStartInfo(fullPath)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(fullPath) ?? AppContext.BaseDirectory
            };
            using var process = Process.Start(startInfo);
            return process is null
                ? CreateResponse(false, "Windows 未能在分身桌面启动游戏。")
                : CreateResponse(true, null);
        }
        catch (Exception error) when (
            error is Win32Exception or IOException or UnauthorizedAccessException or
                InvalidOperationException or ArgumentException or SecurityException)
        {
            return CreateResponse(false, $"无法在分身桌面启动游戏：{error.GetBaseException().Message}");
        }
    }

    private const int SwRestore = 9;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint window, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

    [DllImport("user32.dll")]
    private static extern nint SetFocus(nint window);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    private ChildControlResponse CreateResponse(bool succeeded, string? error)
    {
        // 分身只保留钓鱼：识别统计已改版，旧的「获取统计」模块不再对外暴露。
        var state = session.GetModule(ModuleId.Fishing);
        ChildControlModuleState[] modules =
            [new ChildControlModuleState(ModuleId.Fishing.ToString(), "钓鱼", state.IsRunning, state.Phase)];
        var logs = session.Logs
            .OrderByDescending(entry => entry.Sequence)
            .Take(80)
            .OrderBy(entry => entry.Sequence)
            .Select(entry => new ChildControlLog(entry.Time, entry.Level.ToString(), entry.Source,
                entry.Message, entry.Sequence))
            .ToArray();
        // 获取统计：分身自己的识别数据，父端只读展示。
        var counts = viewModel.RecognitionDetailGroups.SelectMany(group => group.Rows)
            .GroupBy(row => row.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key,
                group => (RunCount: group.Sum(row => row.RunCount), TotalCount: group.Sum(row => row.TotalCount)),
                StringComparer.Ordinal);
        var catalog = session.GetCatalog().GroupBy(entry => entry.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var runShimmerScreenshots = session.RecognitionRunShimmerScreenshots;
        var totalShimmerScreenshots = session.RecognitionShimmerScreenshots;
        var recognition = counts.Keys.Concat(runShimmerScreenshots.Keys)
            .Concat(totalShimmerScreenshots.Keys)
            .Distinct(StringComparer.Ordinal)
            .Select(name =>
            {
                var entries = catalog.GetValueOrDefault(name, []);
                var habitats = entries.Select(entry => entry.Habitat.Trim())
                    .Where(habitat => habitat.Length > 0 && habitat != "未收录")
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(habitat => habitat, StringComparer.CurrentCulture)
                    .ToArray();
                var qualities = entries.Select(entry =>
                    {
                        var quality = entry.Quality?.Trim() ?? "";
                        return quality.Length == 1 && quality is "金" or "紫" or "蓝" or "白"
                            ? quality + "色"
                            : quality;
                    })
                    .Where(quality => quality.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                var runShimmerPath = runShimmerScreenshots.GetValueOrDefault(name);
                var totalShimmerPath = totalShimmerScreenshots.GetValueOrDefault(name);
                var count = counts.GetValueOrDefault(name);
                return new ChildControlRecognitionFish(name, count.RunCount, count.TotalCount,
                    habitats.Length == 0 ? ["未收录"] : habitats,
                    qualities.Length == 1 ? qualities[0] : "未标注",
                    runShimmerPath is null ? null : Path.GetRelativePath(session.DataDirectory, runShimmerPath),
                    totalShimmerPath is null ? null : Path.GetRelativePath(session.DataDirectory, totalShimmerPath));
            })
            .Where(fish => fish.RunCount > 0 || fish.TotalCount > 0 ||
                fish.RunShimmerScreenshotPath is not null || fish.TotalShimmerScreenshotPath is not null)
            .ToArray();
        return new ChildControlResponse(succeeded, error, sessionId, modules, logs,
            viewModel.FishingTemplates.ToArray(), viewModel.SelectedFishingTemplate,
            viewModel.CanEditPatrolMethod,
            viewModel.RecognitionRunRuntime, viewModel.RecognitionRunTotalCount,
            viewModel.RecognitionRuntime, viewModel.RecognitionTotalCount,
            viewModel.RecognitionRunEfficiency, viewModel.RecognitionEfficiency, recognition);
    }

    public void Dispose()
    {
        cancellation.Cancel();
        try
        {
            serverTask.Wait(TimeSpan.FromSeconds(1));
        }
        catch (AggregateException)
        {
        }
        cancellation.Dispose();
    }
}

internal sealed class ChildControlRequestRejectedException(ChildControlResponse response)
    : Exception(response.Error ?? "分身控制请求失败。")
{
    public ChildControlResponse Response { get; } = response;
}

internal sealed class ChildSessionControlClient
{
    public async Task<ChildControlResponse> SendAsync(
        uint sessionId,
        ChildControlRequest request,
        CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        using var pipe = new NamedPipeClientStream(
            ".",
            ChildSessionControlPipe.GetPipeName(sessionId),
            PipeDirection.InOut,
            PipeOptions.Asynchronous);

        await pipe.ConnectAsync(1200, timeout.Token);
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 1024, leaveOpen: true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true)
        {
            AutoFlush = true
        };

        await writer.WriteLineAsync(JsonSerializer.Serialize(request).AsMemory(), timeout.Token);
        var message = await reader.ReadLineAsync(timeout.Token)
            ?? throw new IOException("分身控制通道已关闭。");
        var response = JsonSerializer.Deserialize<ChildControlResponse>(message)
            ?? throw new InvalidDataException("分身控制通道返回了无效状态。");
        if (response.SessionId != sessionId)
            throw new InvalidDataException("分身控制通道与当前会话不匹配。");
        if (!response.Succeeded)
            throw new ChildControlRequestRejectedException(response);
        return response;
    }
}
