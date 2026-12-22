using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace XXB.Desktop;

internal sealed class TrayIconService : IDisposable
{
    private const uint NimAdd = 0x00000000;
    private const uint NimDelete = 0x00000002;
    private const uint NimSetFocus = 0x00000003;
    private const uint NimSetVersion = 0x00000004;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifGuid = 0x00000020;
    private const uint NifShowTip = 0x00000080;
    private const uint NotifyIconVersion4 = 4;
    private const uint TrayCallbackMessage = 0x8001;
    private const uint WmNull = 0x0000;
    private const uint WmContextMenu = 0x007B;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmLButtonDoubleClick = 0x0203;
    private const uint WmRButtonUp = 0x0205;
    private const uint NinSelect = 0x0400;
    private const uint NinKeySelect = 0x0401;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;

    private static readonly Guid IconGuid = new("e95a6073-65dd-4fc6-93ad-5a7c7af4c837");
    private static readonly uint MainInstanceActivationMessage =
        RegisterWindowMessage("XXB.MainInstance.Activate");
    private static readonly uint TaskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");
    private static readonly IntPtr HwndBroadcast = new(0xFFFF);
    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr HwndNotTopmost = new(-2);

    private readonly Window window;
    private readonly Action restoreWindow;
    private readonly Action exitApplication;
    private readonly Action<string>? writeDiagnostic;
    private readonly ContextMenu contextMenu;
    private HwndSource? source;
    private IntPtr windowHandle;
    private IntPtr iconHandle;
    private IntPtr menuHandle;
    private Action? pendingMenuAction;
    private DispatcherTimer? addIconRetryTimer;
    private bool ownsIconHandle;
    private bool iconAdded;
    private bool usesGuid = true;
    private bool usesVersion4;
    private bool disposed;

    public TrayIconService(
        Window window,
        Action restoreWindow,
        Action exitApplication,
        Action<string>? writeDiagnostic = null)
    {
        this.window = window;
        this.restoreWindow = restoreWindow;
        this.exitApplication = exitApplication;
        this.writeDiagnostic = writeDiagnostic;

        contextMenu = new ContextMenu
        {
            Style = (Style)Application.Current.FindResource("TrayContextMenuStyle"),
            Placement = PlacementMode.MousePoint
        };
        var showWindowItem = CreateMenuItem("显示主窗口", "\uE80F");
        showWindowItem.Click += (_, _) => QueueMenuAction(restoreWindow);
        var exitItem = CreateMenuItem("退出", "\uE8BB");
        exitItem.Click += (_, _) => QueueMenuAction(exitApplication);
        contextMenu.Items.Add(showWindowItem);
        contextMenu.Items.Add(new Separator
        {
            Style = (Style)Application.Current.FindResource("TrayMenuSeparatorStyle")
        });
        contextMenu.Items.Add(exitItem);
        contextMenu.Opened += OnContextMenuOpened;
        contextMenu.Closed += OnContextMenuClosed;

        window.SourceInitialized += OnSourceInitialized;
    }

    public bool IsAvailable
    {
        get
        {
            if (!iconAdded)
                AddIcon();
            return iconAdded;
        }
    }

    internal static void RequestMainInstanceActivation()
    {
        if (MainInstanceActivationMessage != 0)
            PostMessage(HwndBroadcast, MainInstanceActivationMessage, IntPtr.Zero, IntPtr.Zero);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        window.SourceInitialized -= OnSourceInitialized;
        windowHandle = new WindowInteropHelper(window).Handle;
        if (windowHandle == IntPtr.Zero)
            return;

        source = HwndSource.FromHwnd(windowHandle);
        if (source is null)
            return;

        source.AddHook(OnWindowMessage);
        iconHandle = LoadApplicationIcon(out ownsIconHandle);
        AddIcon();
    }

    private IntPtr OnWindowMessage(
        IntPtr hwnd,
        int message,
        IntPtr wParam,
        IntPtr lParam,
        ref bool handled)
    {
        if (MainInstanceActivationMessage != 0 &&
            unchecked((uint)message) == MainInstanceActivationMessage)
        {
            restoreWindow();
            handled = true;
        }
        else if (TaskbarCreatedMessage != 0 && unchecked((uint)message) == TaskbarCreatedMessage)
        {
            iconAdded = false;
            AddIcon();
            handled = true;
        }
        else if (unchecked((uint)message) == TrayCallbackMessage)
        {
            HandleTrayCallback(lParam);
            handled = true;
        }

        return IntPtr.Zero;
    }

    private void AddIcon()
    {
        if (disposed || iconAdded || windowHandle == IntPtr.Zero || iconHandle == IntPtr.Zero)
            return;

        var data = CreateNotifyIconData(includeGuid: true);
        iconAdded = ShellNotifyIcon(NimAdd, ref data);
        usesVersion4 = false;
        if (!iconAdded)
        {
            var error = Marshal.GetLastWin32Error();
            LogDiagnostic(
                $"托盘图标注册失败：NIM_ADD 返回 false，Win32 错误 {error} (0x{error:X8})；" +
                $"HWND=0x{windowHandle.ToInt64():X}，HICON=0x{iconHandle.ToInt64():X}，" +
                $"GUID={IconGuid}，进程={Environment.ProcessPath ?? "<unknown>"}");

            // Explorer can retain a previous GUID-based entry after an unclean exit.
            // Fall back to the legacy HWND/uID identity, which is scoped to this window.
            data = CreateNotifyIconData(includeGuid: false);
            iconAdded = ShellNotifyIcon(NimAdd, ref data);
            if (!iconAdded)
            {
                error = Marshal.GetLastWin32Error();
                LogDiagnostic(
                    $"托盘图标传统标识回退也失败：NIM_ADD 返回 false，Win32 错误 {error} (0x{error:X8})；" +
                    $"HWND=0x{windowHandle.ToInt64():X}，HICON=0x{iconHandle.ToInt64():X}");
                StartAddIconRetry();
                return;
            }

            usesGuid = false;
            LogDiagnostic("托盘图标已使用传统 HWND/uID 标识注册，跳过冲突的固定 GUID。");
        }

        StopAddIconRetry();
        data.Version = NotifyIconVersion4;
        usesVersion4 = ShellNotifyIcon(NimSetVersion, ref data);
        if (!usesVersion4)
        {
            var error = Marshal.GetLastWin32Error();
            LogDiagnostic($"托盘图标版本设置失败：NIM_SETVERSION 返回 false，Win32 错误 {error} (0x{error:X8})。");
        }
    }

    private void LogDiagnostic(string message)
    {
        Debug.WriteLine(message);
        try
        {
            writeDiagnostic?.Invoke(message);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Could not persist tray diagnostic: {error.Message}");
        }
    }

    private void StartAddIconRetry()
    {
        if (disposed || addIconRetryTimer is not null)
            return;

        addIconRetryTimer = new DispatcherTimer(
            TimeSpan.FromSeconds(1),
            DispatcherPriority.Background,
            (_, _) => AddIcon(),
            window.Dispatcher);
        addIconRetryTimer.Start();
    }

    private void StopAddIconRetry()
    {
        if (addIconRetryTimer is null)
            return;

        addIconRetryTimer.Stop();
        addIconRetryTimer = null;
    }

    private void HandleTrayCallback(IntPtr lParam)
    {
        var callbackEvent = usesVersion4
            ? unchecked((uint)lParam.ToInt64() & 0xFFFF)
            : unchecked((uint)lParam.ToInt64());

        switch (callbackEvent)
        {
            case WmLButtonUp:
            case WmLButtonDoubleClick:
            case NinSelect:
            case NinKeySelect:
                restoreWindow();
                break;
            case WmContextMenu:
            case WmRButtonUp:
                ShowContextMenu();
                break;
        }
    }

    private void ShowContextMenu()
    {
        if (!GetCursorPos(out var position))
            return;

        if (!SetForegroundWindow(windowHandle))
            Debug.WriteLine("Windows declined foreground activation for the tray menu; its popup will be raised separately.");

        contextMenu.IsOpen = true;
    }

    private static MenuItem CreateMenuItem(string header, string glyph) => new()
    {
        Header = header,
        Icon = new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 15,
            VerticalAlignment = VerticalAlignment.Center
        },
        Style = (Style)Application.Current.FindResource("TrayMenuItemStyle")
    };

    private void QueueMenuAction(Action action)
    {
        pendingMenuAction = action;
        contextMenu.IsOpen = false;
    }

    private void OnContextMenuOpened(object? sender, RoutedEventArgs e)
    {
        if (PresentationSource.FromVisual(contextMenu) is not HwndSource menuSource ||
            menuSource.Handle == IntPtr.Zero)
        {
            Debug.WriteLine("Could not resolve the tray menu popup window.");
            return;
        }

        menuHandle = menuSource.Handle;
        if (!SetWindowPos(
                menuHandle,
                HwndTopmost,
                0,
                0,
                0,
                0,
                SwpNoMove | SwpNoSize | SwpNoActivate))
        {
            Debug.WriteLine($"Could not raise the tray menu popup. Win32 error: {Marshal.GetLastWin32Error()}.");
        }
    }

    private void OnContextMenuClosed(object? sender, RoutedEventArgs e)
    {
        if (menuHandle != IntPtr.Zero)
        {
            if (!SetWindowPos(
                    menuHandle,
                    HwndNotTopmost,
                    0,
                    0,
                    0,
                    0,
                    SwpNoMove | SwpNoSize | SwpNoActivate))
            {
                Debug.WriteLine($"Could not restore the tray menu popup z-order. Win32 error: {Marshal.GetLastWin32Error()}.");
            }

            menuHandle = IntPtr.Zero;
        }

        PostMessage(windowHandle, WmNull, IntPtr.Zero, IntPtr.Zero);
        var data = CreateNotifyIconData();
        ShellNotifyIcon(NimSetFocus, ref data);

        var action = pendingMenuAction;
        pendingMenuAction = null;
        action?.Invoke();
    }

    private NotifyIconData CreateNotifyIconData(bool? includeGuid = null)
    {
        var useGuid = includeGuid ?? usesGuid;
        return new NotifyIconData
        {
            Size = (uint)Marshal.SizeOf<NotifyIconData>(),
            WindowHandle = windowHandle,
            Id = 1,
            Flags = NifMessage | NifIcon | NifTip | NifShowTip | (useGuid ? NifGuid : 0),
            CallbackMessage = TrayCallbackMessage,
            Icon = iconHandle,
            Tip = "PP Auto Fish",
            ItemGuid = useGuid ? IconGuid : Guid.Empty
        };
    }

    private static IntPtr LoadApplicationIcon(out bool ownsHandle)
    {
        ownsHandle = false;
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) &&
            ExtractIconEx(processPath, 0, out var largeIcon, out var smallIcon, 1) > 0)
        {
            if (smallIcon != IntPtr.Zero)
            {
                if (largeIcon != IntPtr.Zero)
                    DestroyIcon(largeIcon);
                ownsHandle = true;
                return smallIcon;
            }

            if (largeIcon != IntPtr.Zero)
            {
                ownsHandle = true;
                return largeIcon;
            }
        }

        return LoadIcon(IntPtr.Zero, new IntPtr(32512));
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        window.SourceInitialized -= OnSourceInitialized;
        source?.RemoveHook(OnWindowMessage);
        source = null;
        StopAddIconRetry();
        pendingMenuAction = null;
        contextMenu.IsOpen = false;
        contextMenu.Opened -= OnContextMenuOpened;
        contextMenu.Closed -= OnContextMenuClosed;

        if (windowHandle != IntPtr.Zero)
        {
            var data = CreateNotifyIconData();
            ShellNotifyIcon(NimDelete, ref data);
        }
        iconAdded = false;

        if (ownsIconHandle && iconHandle != IntPtr.Zero)
            DestroyIcon(iconHandle);
        iconHandle = IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public IntPtr WindowHandle;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public IntPtr Icon;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string? Tip;

        public uint State;
        public uint StateMask;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string? Info;

        public uint Version;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string? InfoTitle;

        public uint InfoFlags;
        public Guid ItemGuid;
        public IntPtr BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellNotifyIcon(uint message, ref NotifyIconData data);

    [DllImport("shell32.dll", EntryPoint = "ExtractIconExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint ExtractIconEx(
        string fileName,
        int iconIndex,
        out IntPtr largeIcon,
        out IntPtr smallIcon,
        uint iconCount);

    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string message);

    [DllImport("user32.dll", EntryPoint = "LoadIconW", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIcon(IntPtr instance, IntPtr iconName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr window,
        IntPtr insertAfter,
        int x,
        int y,
        int width,
        int height,
        uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
