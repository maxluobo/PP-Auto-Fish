using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using XXB.Desktop.Controls;
using XXB.Desktop.ChildSession;

namespace XXB.Desktop.Views;

public partial class ChildSessionWindow : WorkbenchWindow
{
    private const double RemoteDesktopAspectRatio = 16.0 / 9.0;
    private const int LowLevelMouseHook = 14;
    private const int HookAction = 0;
    private const uint RootAncestor = 2;
    private const int WmLeftButtonDown = 0x0201;
    private const int WmRightButtonDown = 0x0204;
    private const int WmMiddleButtonDown = 0x0207;
    private const int WmXButtonDown = 0x020B;

    private readonly DispatcherTimer statusTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer mouseCaptureStateTimer =
        new() { Interval = TimeSpan.FromMilliseconds(10) };
    private readonly MouseCursorCapture mouseCursorCapture = new();
    private readonly RdpActiveXHost? rdpHost;
    private readonly ChildSessionDataStore sessionData;
    private readonly MouseHookCallback mouseHookCallback;
    private ChildSessionMouseInputClient? mouseInputClient;
    private nint windowHandle;
    private nint mouseHookHandle;
    private bool mouseHookRegistrationAttempted;
    private bool mouseCaptureRequested;
    private string? mouseInputFailure;
    private string? mouseCaptureGateState;
    private long mouseCaptureWarningLastReportedAt;
    private int mouseCaptureWarningCountSinceReport;
    private long mouseCaptureDriftLastReportedAt;
    private long mouseCaptureDriftLastSeenAt;
    private int mouseCaptureDriftCountSinceReport;
    private DateTime? connectionStartedAt;
    private uint? connectedSessionId;
    private uint? xxbLaunchRequestedSessionId;
    private uint? automaticLaunchAttemptedSessionId;
    private RdpActiveXEventArgs? lastRdpEvent;
    private RdpActiveXEventArgs? lastStatusInfo;
    private (string Status, bool CanConnect, bool CanStop, uint? SessionId)? publishedState;
    private uint? reportedConnectedSessionId;
    private uint? pendingLogoffSessionId;
    private int sessionGeneration;
    private bool closeAfterShutdown;
    private bool connectRequested;
    private bool launchInProgress;
    private bool rdpConnected;
    private bool rdpLoginComplete;
    private bool userStopRequested;
    private string? connectionFailure;
    private string? connectionNotice;
    private string? statusOverride;

    private const int DwmwaNcRenderingPolicy = 2;
    private const int DwmncrpEnabled = 2;

    internal event Action<string>? ActivityReported;
    internal event Action<string, bool, bool, uint?>? SessionStateChanged;

    public ChildSessionWindow(string parentDataDirectory)
    {
        InitializeComponent();
        mouseHookCallback = OnLowLevelMouseInput;
        sessionData = new ChildSessionDataStore(parentDataDirectory);
        try
        {
            rdpHost = new RdpActiveXHost();
            rdpHost.DiagnosticEvent += OnRdpDiagnosticEvent;
            RemoteDesktopSurface.Child = rdpHost;
        }
        catch (Exception error)
        {
            connectionFailure = $"桌面分身不可用：{error.GetBaseException().Message}";
        }

        statusTimer.Tick += (_, _) => RefreshConnectionStatus();
        mouseCaptureStateTimer.Tick += (_, _) => RefreshMouseCursorCapture();
        Loaded += (_, _) =>
        {
            statusTimer.Start();
            UpdateMouseInteraction();
        };
        Activated += (_, _) => UpdateMouseInteraction();
        StateChanged += (_, _) => RefreshMouseCursorCapture();
        IsVisibleChanged += (_, _) => UpdateMouseInteraction();
        LocationChanged += (_, _) => RefreshMouseCursorCapture();
        RemoteDesktopSurface.SizeChanged += (_, _) => RefreshMouseCursorCapture();
        Closed += (_, _) =>
        {
            statusTimer.Stop();
            StopMouseCapture();
            StopMouseInput();
            mouseCursorCapture.Dispose();
            if (rdpHost is not null)
                rdpHost.DiagnosticEvent -= OnRdpDiagnosticEvent;
            RemoteDesktopSurface.Child = null;
            rdpHost?.Dispose();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        windowHandle = new WindowInteropHelper(this).Handle;
        var renderingPolicy = DwmncrpEnabled;
        _ = DwmSetWindowAttribute(windowHandle, DwmwaNcRenderingPolicy,
            ref renderingPolicy, sizeof(int));
    }

    private void OnRemoteDesktopViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var availableWidth = e.NewSize.Width;
        var availableHeight = e.NewSize.Height;
        if (availableWidth <= 0 || availableHeight <= 0)
            return;

        var width = Math.Min(availableWidth, availableHeight * RemoteDesktopAspectRatio);
        RemoteDesktopSurface.Width = width;
        RemoteDesktopSurface.Height = width / RemoteDesktopAspectRatio;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(RefreshMouseCursorCapture));
    }

    private void OnPinButtonClick(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        if (sender is FrameworkElement button)
            button.ToolTip = Topmost ? "取消置顶分身窗口" : "置顶分身窗口";
    }

    private void UpdateMouseInteraction()
    {
        UpdateMouseInput();
        RefreshMouseCursorCapture();
    }

    private void UpdateMouseInput()
    {
        var gamePath = sessionData.SelectedExecutablePath;
        if (!IsVisible
            || connectedSessionId is not { } sessionId
            || string.IsNullOrWhiteSpace(gamePath)
            || !File.Exists(gamePath))
        {
            StopMouseInput();
            return;
        }

        if (mouseInputClient?.IsTarget(sessionId, gamePath) == true)
            return;

        StopMouseInput();
        try
        {
            var client = new ChildSessionMouseInputClient(sessionId, gamePath);
            client.HandlingChanged += handled => OnMouseInputHandlingChanged(client, handled);
            client.FailureReported += message => OnMouseInputFailureReported(client, message);
            client.DiagnosticReported += message => OnMouseInputDiagnosticReported(client, message);
            client.SetPaused(true);
            mouseInputClient = client;
            if (statusOverride == mouseInputFailure)
                statusOverride = null;
            mouseInputFailure = null;
            client.Start();
        }
        catch (Exception error) when (
            error is ArgumentException or IOException or UnauthorizedAccessException)
        {
            ReportActivity($"无法启动分身相对鼠标输入：{error.GetBaseException().Message}");
        }
    }

    private void StopMouseInput()
    {
        var client = mouseInputClient;
        mouseInputClient = null;
        client?.Dispose();
    }

    private void StopMouseCapture()
    {
        mouseCaptureRequested = false;
        mouseCaptureStateTimer.Stop();
        StopRemoteDesktopClickDetection();
        mouseCursorCapture.Release();
        mouseCaptureWarningLastReportedAt = 0;
        mouseCaptureWarningCountSinceReport = 0;
    }

    private void OnMouseInputHandlingChanged(ChildSessionMouseInputClient client, bool isHandling)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
        {
            if (!ReferenceEquals(mouseInputClient, client))
                return;
            if (isHandling && statusOverride == mouseInputFailure)
            {
                statusOverride = null;
                mouseInputFailure = null;
            }
            RefreshMouseCursorCapture();
        }));
    }

    private void OnMouseInputFailureReported(ChildSessionMouseInputClient client, string message)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (ReferenceEquals(mouseInputClient, client))
            {
                mouseInputFailure = message;
                statusOverride = message;
                ReportActivity(message);
                RefreshConnectionStatus();
            }
        }));
    }

    private void OnMouseInputDiagnosticReported(ChildSessionMouseInputClient client, string message)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (ReferenceEquals(mouseInputClient, client))
                ReportActivity(message);
        }));
    }

    private bool CanCaptureMouse =>
        rdpConnected && IsVisible && WindowState != WindowState.Minimized;

    private void RefreshMouseCursorCapture()
    {
        var client = mouseInputClient;
        if (!CanCaptureMouse)
        {
            client?.SetPaused(true);
            StopMouseCapture();
            var reason = !rdpConnected
                ? "分身画面尚未连接"
                : !IsVisible
                    ? "分身窗口不可见"
                    : "分身窗口已最小化";
            SetMouseCaptureGateState($"未启用：{reason}");
            return;
        }

        mouseCaptureStateTimer.Start();
        if (mouseCaptureRequested && IsAltPressed())
        {
            mouseCaptureRequested = false;
            ReportActivity("Alt 已按下，鼠标限制已释放。");
        }

        if (!mouseCaptureRequested)
        {
            client?.SetPaused(true);
            mouseCursorCapture.Release();
            StartRemoteDesktopClickDetection();
            SetMouseCaptureGateState("鼠标已释放，等待点击分身画面");
            return;
        }

        StopRemoteDesktopClickDetection();
        if (!TryGetMouseCaptureBounds(out var bounds, out var boundsFailure))
        {
            client?.SetPaused(true);
            SetMouseCaptureGateState($"未启用：分身画面捕获区域不可用（{boundsFailure}）");
            mouseCursorCapture.Release();
            return;
        }

        try
        {
            if (mouseCursorCapture.Capture(bounds, client?.IsHandling == true) is { UnexpectedlyChanged: true } update)
                ReportMouseCaptureDrift(update);
            client?.SetPaused(false);
            SetMouseCaptureGateState("已启用");
        }
        catch (Exception error) when (
            error is Win32Exception or ArgumentOutOfRangeException or InvalidOperationException)
        {
            client?.SetPaused(true);
            mouseCursorCapture.Release();
            SetMouseCaptureGateState("未启用：Windows 无法设置鼠标限制");
            ReportMouseCaptureFailure(error);
        }
    }

    private void StartRemoteDesktopClickDetection()
    {
        if (mouseHookRegistrationAttempted)
            return;

        mouseHookRegistrationAttempted = true;
        mouseHookHandle = SetWindowsHookEx(LowLevelMouseHook, mouseHookCallback, GetModuleHandle(null), 0);
        if (mouseHookHandle == nint.Zero)
            ReportActivity($"无法监听分身画面点击：Win32={Marshal.GetLastWin32Error()}");
    }

    private void StopRemoteDesktopClickDetection()
    {
        if (mouseHookHandle != nint.Zero)
        {
            _ = UnhookWindowsHookEx(mouseHookHandle);
            mouseHookHandle = nint.Zero;
        }
        mouseHookRegistrationAttempted = false;
    }

    private nint OnLowLevelMouseInput(int code, nint message, nint data)
    {
        if (code == HookAction
            && (int)message is WmLeftButtonDown or WmRightButtonDown or WmMiddleButtonDown or WmXButtonDown)
        {
            // MSLLHOOKSTRUCT starts with the screen position at the time of the click.
            TryResumeMouseCapture(Marshal.PtrToStructure<System.Drawing.Point>(data));
        }

        return CallNextHookEx(nint.Zero, code, message, data);
    }

    private void TryResumeMouseCapture(System.Drawing.Point click)
    {
        if (mouseCaptureRequested
            || !CanCaptureMouse
            || windowHandle == nint.Zero
            || IsAltPressed()
            || !TryGetMouseCaptureBounds(out var bounds, out _)
            || !IsPointInMouseCaptureBounds(bounds, click.X, click.Y)
            || GetAncestor(WindowFromPoint(click), RootAncestor) != windowHandle)
        {
            return;
        }

        mouseCaptureRequested = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(RefreshMouseCursorCapture));
    }

    private void ReportMouseCaptureFailure(Exception error)
    {
        mouseCaptureWarningCountSinceReport++;
        var now = Stopwatch.GetTimestamp();
        if (mouseCaptureWarningLastReportedAt != 0
            && Stopwatch.GetElapsedTime(mouseCaptureWarningLastReportedAt, now) < TimeSpan.FromSeconds(5))
        {
            return;
        }

        var repeatedCount = mouseCaptureWarningCountSinceReport;
        var repeatDetail = repeatedCount > 1 ? $"（期间失败 {repeatedCount} 次）" : string.Empty;
        ReportActivity($"限制本地鼠标失败{repeatDetail}：{error.GetBaseException().Message}");
        mouseCaptureWarningLastReportedAt = now;
        mouseCaptureWarningCountSinceReport = 0;
    }

    private void ReportMouseCaptureDrift(MouseCaptureUpdate update)
    {
        var now = Stopwatch.GetTimestamp();
        if (mouseCaptureDriftLastSeenAt == 0
            || Stopwatch.GetElapsedTime(mouseCaptureDriftLastSeenAt, now) > TimeSpan.FromSeconds(2))
        {
            mouseCaptureDriftLastReportedAt = 0;
            mouseCaptureDriftCountSinceReport = 0;
        }

        mouseCaptureDriftLastSeenAt = now;
        mouseCaptureDriftCountSinceReport++;
        if (mouseCaptureDriftLastReportedAt != 0
            && Stopwatch.GetElapsedTime(mouseCaptureDriftLastReportedAt, now) < TimeSpan.FromSeconds(5))
        {
            return;
        }

        var actualBounds = update.GetClipCursorSucceeded && update.PreviousBounds is { } actual
            ? $"[{actual.Left},{actual.Top},{actual.Right},{actual.Bottom}]"
            : $"读取失败（Win32={update.GetClipCursorErrorCode}）";
        var repeatedCount = mouseCaptureDriftCountSinceReport;
        var repeatDetail = repeatedCount > 1 ? $"，本次记录到 {repeatedCount} 次重设" : string.Empty;
        ReportActivity(
            $"检测到鼠标限制区域偏离并已重新限制{repeatDetail}；"
            + $"目标=[{update.ExpectedBounds.Left},{update.ExpectedBounds.Top},"
            + $"{update.ExpectedBounds.Right},{update.ExpectedBounds.Bottom}]；"
            + $"重设前实际={actualBounds}");
        mouseCaptureDriftLastReportedAt = now;
        mouseCaptureDriftCountSinceReport = 0;
    }

    private void SetMouseCaptureGateState(string state)
    {
        if (mouseCaptureGateState == state)
            return;

        mouseCaptureGateState = state;
        ReportActivity($"分身鼠标限制状态：{state}");
    }

    private bool TryGetMouseCaptureBounds(out MouseCaptureBounds bounds, out string failure)
    {
        bounds = default;
        if (!RemoteDesktopSurface.IsLoaded
            || RemoteDesktopSurface.ActualWidth <= 0
            || RemoteDesktopSurface.ActualHeight <= 0)
        {
            failure = "窗口未加载或画面尺寸无效";
            return false;
        }

        try
        {
            var topLeft = RemoteDesktopSurface.PointToScreen(new Point(0, 0));
            var bottomRight = RemoteDesktopSurface.PointToScreen(
                new Point(RemoteDesktopSurface.ActualWidth, RemoteDesktopSurface.ActualHeight));
            bounds = new MouseCaptureBounds(
                (int)Math.Floor(topLeft.X),
                (int)Math.Floor(topLeft.Y),
                (int)Math.Ceiling(bottomRight.X),
                (int)Math.Ceiling(bottomRight.Y));
            if (bounds.IsValid)
            {
                failure = string.Empty;
                return true;
            }

            failure = $"屏幕坐标矩形无效 [{bounds.Left},{bounds.Top},{bounds.Right},{bounds.Bottom}]";
            return false;
        }
        catch (InvalidOperationException error)
        {
            failure = $"屏幕坐标转换失败：{error.Message}";
            return false;
        }
    }

    private static bool IsAltPressed() =>
        (GetAsyncKeyState(0xA4) & 0x8000) != 0
        || (GetAsyncKeyState(0xA5) & 0x8000) != 0;

    private static bool IsPointInMouseCaptureBounds(MouseCaptureBounds bounds, int x, int y) =>
        x >= bounds.Left && x < bounds.Right && y >= bounds.Top && y < bounds.Bottom;

    private delegate nint MouseHookCallback(int code, nint message, nint data);

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
    private static extern nint SetWindowsHookEx(int hookId, MouseHookCallback callback, nint module, uint threadId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(System.Drawing.Point point);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? moduleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(
        nint windowHandle, int attribute, ref int attributeValue, int attributeSize);

    internal async Task<string?> ShutdownAsync()
    {
        closeAfterShutdown = true;
        userStopRequested = true;
        var error = await StopSessionAsync(waitForLogoff: true);
        var remainingSessionId = ChildSessionRuntime.GetChildSessionId(out var queryError);
        if (remainingSessionId is null && queryError is null)
        {
            Close();
            return null;
        }

        closeAfterShutdown = false;
        return error ?? (queryError is { } errorCode
            ? $"无法确认桌面分身子会话是否已结束：{new Win32Exception(errorCode).Message}"
            : "Windows 尚未结束桌面分身子会话。");
    }

    internal void StopFromToolPage()
    {
        userStopRequested = true;
        var error = StopSession();
        connectionFailure = null;
        connectionNotice = null;
        statusOverride = error ?? "分身已停止。";
        ReportActivity(statusOverride);
        if (error is not null)
            MessageBox.Show(this, error, "停止桌面分身", MessageBoxButton.OK, MessageBoxImage.Error);
        RefreshConnectionStatus();
    }

    internal async Task<string?> LaunchXxbFromControlPageAsync()
    {
        if (rdpHost is null || connectedSessionId is not { } sessionId)
            return "请先连接桌面分身。";
        if (launchInProgress)
            return "当前正在启动程序，请稍后重试。";

        launchInProgress = true;
        try
        {
            var dataRoot = sessionData.PrepareChildStore();
            var command = CreateXxbLaunchCommand(dataRoot);
            await Task.Run(() => ChildSessionProcessLauncher.Launch(
                command.ExecutablePath, sessionId, command.Arguments));
            const string message = "已向分身发送 PP Auto Fish 启动请求。";
            ReportActivity(message);
            statusOverride = message;
            return null;
        }
        catch (Exception error)
        {
            var message = $"启动分身 PP Auto Fish 失败：{error.Message}";
            ReportActivity(message);
            statusOverride = message;
            return message;
        }
        finally
        {
            launchInProgress = false;
            RefreshConnectionStatus();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || closeAfterShutdown)
            return;

        e.Cancel = true;
        Hide();
    }

    internal void Connect(int desktopWidth, int desktopHeight)
    {
        if (GetPendingLogoffSessionId() is not null)
        {
            var status = "正在等待 Windows 结束上一轮分身会话。";
            ReportActivity(status);
            PublishSessionState(status, canConnect: false, canStop: true);
            return;
        }

        if (rdpHost is null)
        {
            var failure = connectionFailure ?? "桌面分身远程桌面控件不可用。";
            ReportActivity(failure);
            PublishSessionState(failure, canConnect: true, canStop: false);
            return;
        }

        if (rdpConnected)
        {
            ReportActivity("桌面分身已经连接。");
            if (connectedSessionId is { } activeSessionId)
                LaunchConnectedPrograms(activeSessionId, retry: true);
            RefreshConnectionStatus();
            return;
        }

        if (connectRequested)
        {
            ReportActivity("桌面分身正在连接。");
            return;
        }

        try
        {
            sessionGeneration++;
            connectionFailure = null;
            connectionNotice = null;
            statusOverride = null;
            lastRdpEvent = null;
            lastStatusInfo = null;
            rdpConnected = false;
            rdpLoginComplete = false;
            userStopRequested = false;
            ChildSessionRuntime.EnsureRemoteDesktopConnectionsEnabled();
            ChildSessionRuntime.EnsureEnabled();
            connectionStartedAt = DateTime.UtcNow;
            connectRequested = true;
            ReportActivity("正在连接 Windows 子会话。");
            PublishSessionState("正在连接桌面分身…", canConnect: false, canStop: true);
            rdpHost.ConnectToChildSession(desktopWidth, desktopHeight);
            RefreshConnectionStatus();
        }
        catch (Exception error)
        {
            connectionStartedAt = null;
            connectRequested = false;
            rdpConnected = false;
            var detail = error.GetBaseException();
            var message = error is InvalidOperationException { InnerException: System.Runtime.InteropServices.COMException }
                ? error.Message
                : detail is System.Runtime.InteropServices.COMException comError
                    ? $"{comError.Message} (HRESULT=0x{unchecked((uint)comError.ErrorCode):X8})"
                    : detail.Message;
            connectionFailure = detail is Win32Exception { NativeErrorCode: 5 }
                ? "启用 Windows 子会话需要管理员权限，请开启管理员启动并重启 PP Auto Fish。"
                : $"连接失败：{message}";
            ReportActivity(connectionFailure);
            PublishSessionState(connectionFailure, canConnect: true, canStop: false);
            RefreshConnectionStatus();
        }
    }

    private static (string ExecutablePath, string[] Arguments) CreateXxbLaunchCommand(string dataRoot)
    {
        var arguments = new List<string>();
        var appHostPath = Path.Combine(AppContext.BaseDirectory, "PP Auto Fish.exe");
        string executablePath;
        if (File.Exists(appHostPath))
        {
            executablePath = appHostPath;
        }
        else
        {
            executablePath = Environment.ProcessPath
                ?? throw new InvalidOperationException("无法确定 PP Auto Fish 程序路径。");
            if (string.Equals(Path.GetFileNameWithoutExtension(executablePath), "dotnet",
                    StringComparison.OrdinalIgnoreCase))
            {
                var assemblyPath = Path.Combine(AppContext.BaseDirectory, "PP Auto Fish.dll");
                if (!File.Exists(assemblyPath))
                    throw new FileNotFoundException("未找到 PP Auto Fish 程序文件。", assemblyPath);
                arguments.Add(assemblyPath);
            }
        }

        arguments.Add("--child-session");
        arguments.Add("--data-root");
        arguments.Add(dataRoot);
        return (executablePath, arguments.ToArray());
    }

    private async void LaunchConnectedPrograms(uint sessionId, bool retry = false)
    {
        if (launchInProgress || xxbLaunchRequestedSessionId == sessionId)
            return;

        if (!retry && automaticLaunchAttemptedSessionId == sessionId)
            return;

        automaticLaunchAttemptedSessionId = sessionId;
        launchInProgress = true;
        var generation = sessionGeneration;
        try
        {
            statusOverride = "正在向分身发送 PP Auto Fish 启动请求。";
            ReportActivity(statusOverride);
            RefreshConnectionStatus();
            var dataRoot = sessionData.PrepareChildStore();
            var command = CreateXxbLaunchCommand(dataRoot);
            await Task.Run(() => ChildSessionProcessLauncher.Launch(
                command.ExecutablePath, sessionId, command.Arguments));
            if (generation != sessionGeneration || userStopRequested)
                return;

            xxbLaunchRequestedSessionId = sessionId;
            statusOverride = null;
            ReportActivity("已向分身发送 PP Auto Fish 启动请求；分身中的 PP Auto Fish 就绪后将接续启动游戏。");
        }
        catch (Exception error)
        {
            if (generation != sessionGeneration || userStopRequested)
                return;

            statusOverride = $"启动分身 PP Auto Fish 失败：{error.Message}";
            ReportActivity(statusOverride);
        }
        finally
        {
            launchInProgress = false;
            if (generation == sessionGeneration)
                RefreshConnectionStatus();
        }
    }

    private void OnRdpDiagnosticEvent(object? sender, RdpActiveXEventArgs eventArgs)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        Dispatcher.BeginInvoke(new Action(() => HandleRdpDiagnosticEvent(eventArgs)));
    }

    private void HandleRdpDiagnosticEvent(RdpActiveXEventArgs eventArgs)
    {
        if (userStopRequested)
            return;

        if (!connectRequested && !rdpConnected)
            return;

        lastRdpEvent = eventArgs;
        if (eventArgs.Name == "OnStatusInfo")
            lastStatusInfo = eventArgs;

        if (eventArgs.IsTerminalFailure)
        {
            connectionStartedAt = null;
            connectRequested = false;
            rdpConnected = false;
            connectedSessionId = null;
            connectionNotice = null;
            statusOverride = null;
            var failure = eventArgs.Name == "OnDisconnected"
                ? $"RDP 连接已断开：{eventArgs.ToDiagnosticText()}"
                : $"连接失败：{eventArgs.ToDiagnosticText()}";
            if (lastStatusInfo is not null)
                failure += $"；断开前状态：{lastStatusInfo.ToDiagnosticText()}";
            var keyboardFilters = ChildSessionRuntime.GetKeyboardClassFilters()
                .Where(filter => !string.Equals(filter, "kbdclass", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (keyboardFilters.Length > 0)
                failure += $"；本机键盘类筛选器：{string.Join(", ", keyboardFilters)}";
            if (keyboardFilters.Contains("keyboard", StringComparer.OrdinalIgnoreCase))
                failure += "；系统日志显示 RDP 虚拟键盘启动失败，Interception 键盘过滤器可能冲突；请暂时停用该过滤器并重启 Windows 后重试";
            var cleanupError = StopSession();
            connectionFailure = cleanupError is null
                ? failure
                : $"{failure}；清理子会话时出错：{cleanupError}";
            ReportActivity(connectionFailure);
        }
        else if (eventArgs.Name == "OnLoginComplete")
        {
            rdpLoginComplete = true;
            connectionNotice = null;
            ReportActivity("Windows 子会话登录完成。");
        }
        else
        {
            connectionNotice = eventArgs.ToDiagnosticText();
            ReportActivity(connectionNotice);
        }

        RefreshConnectionStatus();
    }

    private string? StopSession()
        => StopSessionAsync(waitForLogoff: false).GetAwaiter().GetResult();

    private async Task<string?> StopSessionAsync(bool waitForLogoff)
    {
        StopMouseCapture();
        StopMouseInput();
        sessionGeneration++;
        var sessionId = ChildSessionRuntime.GetChildSessionId(out var queryError);
        if (sessionId is { } pendingSession)
            pendingLogoffSessionId = pendingSession;
        connectionStartedAt = null;
        connectRequested = false;
        rdpConnected = false;
        rdpLoginComplete = false;
        connectedSessionId = null;
        reportedConnectedSessionId = null;
        xxbLaunchRequestedSessionId = null;
        automaticLaunchAttemptedSessionId = null;

        var errors = new List<string>();
        if (sessionId is null && queryError is { } sessionQueryError)
            errors.Add($"无法检查分身会话状态：{new Win32Exception(sessionQueryError).Message}");

        try
        {
            rdpHost?.Disconnect();
        }
        catch (Exception error)
        {
            errors.Add($"断开远程桌面控件失败：{error.GetBaseException().Message}");
        }

        if (sessionId is { } id)
        {
            try
            {
                if (waitForLogoff)
                    await ChildSessionRuntime.LogoffAndWaitAsync(id);
                else
                    ChildSessionRuntime.Logoff(id);
            }
            catch (Exception error)
            {
                var detail = error.GetBaseException();
                var remainingSessionId = ChildSessionRuntime.GetChildSessionId(out var remainingQueryError);
                var sessionAlreadyEnded = remainingQueryError is null && remainingSessionId != id;
                if (!sessionAlreadyEnded)
                {
                    var reason = detail is Win32Exception win32Error
                        ? $"Win32={win32Error.NativeErrorCode}, 0x{unchecked((uint)win32Error.NativeErrorCode):X8}: " +
                          new Win32Exception(win32Error.NativeErrorCode).Message
                        : detail.Message;
                    errors.Add($"无法注销分身会话：{reason}");
                }
            }
        }
        return errors.Count == 0 ? null : string.Join(Environment.NewLine, errors);
    }

    private uint? GetPendingLogoffSessionId()
    {
        if (pendingLogoffSessionId is null)
            return null;

        var activeChildSessionId = ChildSessionRuntime.GetChildSessionId();
        if (activeChildSessionId is null)
            pendingLogoffSessionId = null;
        return activeChildSessionId;
    }

    internal static bool IsChildSessionReadyForLaunch(int connectedState, bool loginComplete, uint? sessionId) =>
        connectedState == 1 && loginComplete && sessionId is not null;

    private void RefreshConnectionStatus()
    {
        var state = rdpHost?.ConnectedState ?? 0;
        if (GetPendingLogoffSessionId() is not null)
        {
            PublishSessionState("正在等待 Windows 结束上一轮分身会话。",
                canConnect: false, canStop: true);
            return;
        }

        if (userStopRequested)
        {
            var stoppedStatus = statusOverride ?? "分身已停止。";
            PublishSessionState(stoppedStatus, canConnect: true, canStop: false);
            return;
        }

        var availableSessionId = state == 1 && connectionFailure is null && rdpLoginComplete
            ? ChildSessionRuntime.GetChildSessionId()
            : null;
        connectedSessionId = IsChildSessionReadyForLaunch(state, rdpLoginComplete, availableSessionId)
            ? availableSessionId
            : null;
        var remoteDesktopConnected = state == 1 && connectionFailure is null;
        rdpConnected = remoteDesktopConnected;
        UpdateMouseInteraction();

        if (connectedSessionId is { } sessionId)
        {
            connectionStartedAt = null;
            connectRequested = false;
            connectionNotice = null;
            var status = statusOverride ?? "已连接到桌面分身";
            if (reportedConnectedSessionId != sessionId)
            {
                reportedConnectedSessionId = sessionId;
                ReportActivity("已连接到 Windows 子会话。");
            }
            PublishSessionState(status, canConnect: false, canStop: true);
            LaunchConnectedPrograms(sessionId);
            return;
        }

        if (connectRequested && connectionStartedAt is { } startedAt)
        {
            if (DateTime.UtcNow - startedAt > TimeSpan.FromMinutes(2))
            {
                var childSessionId = ChildSessionRuntime.GetChildSessionId(out var errorCode);
                var sessionDetail = childSessionId is not null
                    ? "Windows 已返回分身会话信息"
                    : errorCode is { } code
                        ? $"WTSGetChildSessionId={code}（{new Win32Exception(code).Message}）"
                        : "Windows 尚未返回分身会话信息";
                var eventDetail = lastRdpEvent is null
                    ? "未收到 RDP ActiveX 事件。"
                    : $"最后事件：{lastRdpEvent.ToDiagnosticText()}。";
                var stateReadDetail = rdpHost?.StateReadError is { } stateReadError
                    ? $"读取 Connected 失败：{stateReadError}。"
                    : "";
                var cleanupError = StopSession();
                connectionFailure = $"连接超时（RDP Connected={state}；{sessionDetail}）。{eventDetail}";
                if (stateReadDetail.Length > 0)
                    connectionFailure += stateReadDetail;
                if (cleanupError is not null)
                    connectionFailure += $" 清理子会话时出错：{cleanupError}";
                statusOverride = null;
                ReportActivity(connectionFailure);
                PublishSessionState(connectionFailure, canConnect: true, canStop: false);
            }
            else
                PublishSessionState(statusOverride ?? connectionNotice ?? "正在连接 Windows 子会话…",
                    canConnect: false, canStop: true);
            return;
        }

        if (remoteDesktopConnected)
        {
            var status = statusOverride ?? (rdpLoginComplete
                ? "桌面已登录，正在准备分身会话。"
                : "远程桌面已连接，正在等待 Windows 完成登录。");
            PublishSessionState(status, canConnect: false, canStop: true);
            return;
        }

        var disconnectedStatus = state != 0
            ? connectionFailure ?? connectionNotice ?? statusOverride ?? $"远程桌面状态：{state}"
            : connectionFailure ?? connectionNotice ?? statusOverride ?? "尚未连接";
        PublishSessionState(disconnectedStatus, canConnect: true,
            canStop: ChildSessionRuntime.GetChildSessionId() is not null);
    }

    private void PublishSessionState(string status, bool canConnect, bool canStop)
    {
        var state = (status, canConnect, canStop, connectedSessionId);
        if (publishedState == state)
            return;

        publishedState = state;
        SessionStateChanged?.Invoke(status, canConnect, canStop, connectedSessionId);
    }

    private void ReportActivity(string message) => ActivityReported?.Invoke(message);
}
