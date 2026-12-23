using System.Runtime.InteropServices;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;

namespace XXB.Windows.Input;

public sealed class FishingInput
{
    private const uint MouseWheelFlag = 0x0800;
    private const int MouseWheelDelta = 120;
    private const ushort LeftShiftScanCode = 0x2A;
    private const ushort DScanCode = 0x20;
    private const int LeftShiftVirtualKey = 0xA0;
    private const int AVirtualKey = 0x41;
    private const int SVirtualKey = 0x53;
    private nint backgroundWindow;
    private uint backgroundProcess;
    private nint backgroundMouseCoordinates;
    private bool mouseDown;
    private bool staminaDown;
    private bool sprintDown;
    private bool dPulseDown;
    private MovementKeys movement;
    public bool IsLeftHeld => mouseDown;
    public bool IsSprintHeld => sprintDown;

    public static bool IsForeground(CapturedFrame frame) =>
        IsTarget(frame.Window, frame.ProcessId) && GetForegroundWindow() == frame.Window;

    public void Apply(CapturedFrame frame, FishingAction action, bool safeMode, bool backgroundReel)
    {
        if (action.Kind == ActionKind.ReleaseLeft)
        {
            ReleaseMouse();
            return;
        }
        if (safeMode || !IsTarget(frame.Window, frame.ProcessId))
        {
            ReleaseAll();
            return;
        }
        if (action.ReelOnly && backgroundReel)
        {
            if (mouseDown)
                ReleaseMouse();
            if (backgroundWindow != 0 &&
                (backgroundWindow != frame.Window || backgroundProcess != frame.ProcessId))
                ReleaseMouse();
            if (action.Kind == ActionKind.PressLeft && backgroundWindow == 0 &&
                TryGetClientSize(frame.Window, out var clientWidth, out var clientHeight))
            {
                var (x, y) = RegionCenterClientPoint(
                    new WindowRegion(0, 0, WindowRegion.ReferenceWidth, WindowRegion.ReferenceHeight),
                    clientWidth, clientHeight);
                var coordinates = PackClientCoordinates(x, y);
                if (PostMessage(frame.Window, 0x0200, 0, coordinates) &&
                    PostMessage(frame.Window, 0x0201, 1, coordinates))
                {
                    backgroundWindow = frame.Window;
                    backgroundProcess = frame.ProcessId;
                    backgroundMouseCoordinates = coordinates;
                }
            }
            return;
        }
        if (!IsForeground(frame))
        {
            ReleaseAll();
            return;
        }
        switch (action.Kind)
        {
            case ActionKind.Move:
                SendMouse(1, action.X, action.Y);
                break;
            case ActionKind.Forward:
                SetForward(frame, true, false);
                break;
            case ActionKind.PressLeft when !mouseDown:
                // 只清残留的后台收线状态，不发抬起：抛竿这一拍必须只产生一个 down 事件。
                // 走 ReleaseMouse() 会 PostMessage 一个孤立的 WM_LBUTTONUP，和下面 SendInput 的按下
                // 挤在同一帧，两条通道顺序不保证，游戏可能卡在抛竿动画里。
                backgroundWindow = 0;
                backgroundProcess = 0;
                backgroundMouseCoordinates = 0;
                mouseDown = SendMouse(2);
                break;
        }
    }

    public bool ClickBackground(CapturedFrame frame, WindowRegion region, bool safeMode)
    {
        if (safeMode || !IsTarget(frame.Window, frame.ProcessId))
            return false;

        if (!TryGetClientSize(frame.Window, out var clientWidth, out var clientHeight))
            return false;
        var (x, y) = RegionCenterClientPoint(region, clientWidth, clientHeight);
        var coordinates = (nint)((y << 16) | (x & 0xFFFF));
        if (!PostMessage(frame.Window, 0x0201, (nint)1, coordinates))
            return false;

        return PostMessage(frame.Window, 0x0202, 0, coordinates);
    }

    public bool ClickRegion(CapturedFrame frame, WindowRegion region, bool safeMode, bool backgroundClick)
    {
        if (backgroundClick)
            return ClickBackground(frame, region, safeMode);
        if (safeMode || !IsTarget(frame.Window, frame.ProcessId) || !IsForeground(frame))
            return false;

        if (!TryGetClientSize(frame.Window, out var clientWidth, out var clientHeight))
            return false;
        var (x, y) = RegionCenterClientPoint(region, clientWidth, clientHeight);
        var point = new NativePoint { X = x, Y = y };
        if (!ClientToScreen(frame.Window, ref point) || !SetCursorPos(point.X, point.Y) ||
            !IsForeground(frame))
            return false;

        if (!SendMouse(2))
            return false;
        try { return true; }
        finally { SendMouse(4); }
    }

    public bool ClickReferencePoint(CapturedFrame frame, double referenceX, double referenceY,
        bool safeMode)
    {
        if (safeMode || !IsTarget(frame.Window, frame.ProcessId) || !IsForeground(frame) ||
            !CaptureCoordinateMapper.TryMapReferencePointToClient(
                frame, referenceX, referenceY, out var clientX, out var clientY))
            return false;

        var point = new NativePoint
        {
            X = (int)Math.Round(clientX),
            Y = (int)Math.Round(clientY)
        };
        if (!ClientToScreen(frame.Window, ref point) || !SetCursorPos(point.X, point.Y) ||
            !IsForeground(frame))
            return false;

        if (!SendMouse(2))
            return false;
        try { return true; }
        finally { SendMouse(4); }
    }

    public bool ScrollWheelDownReferencePoint(
        CapturedFrame frame,
        double referenceX,
        double referenceY,
        int notchCount,
        bool safeMode)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(notchCount);
        if (safeMode || !IsTarget(frame.Window, frame.ProcessId) || !IsForeground(frame) ||
            !CaptureCoordinateMapper.TryMapReferencePointToClient(
                frame, referenceX, referenceY, out var clientX, out var clientY))
            return false;

        var point = new NativePoint
        {
            X = (int)Math.Round(clientX),
            Y = (int)Math.Round(clientY)
        };
        if (!ClientToScreen(frame.Window, ref point) || !SetCursorPos(point.X, point.Y) ||
            !IsForeground(frame))
            return false;

        return SendMouseWheel(-MouseWheelDelta * notchCount);
    }

    internal static (int X, int Y) RegionCenterClientPoint(WindowRegion region, int clientWidth, int clientHeight)
    {
        if (clientWidth <= 0)
            throw new ArgumentOutOfRangeException(nameof(clientWidth));
        if (clientHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(clientHeight));

        region = region.Normalize();
        var referenceX = region.X + region.Width / 2;
        var referenceY = region.Y + region.Height / 2;
        var x = (int)((long)referenceX * clientWidth / WindowRegion.ReferenceWidth);
        var y = (int)((long)referenceY * clientHeight / WindowRegion.ReferenceHeight);
        return (Math.Clamp(x, 0, clientWidth - 1), Math.Clamp(y, 0, clientHeight - 1));
    }

    public void SetForward(CapturedFrame frame, bool enabled, bool safeMode) =>
        SetMovement(frame, enabled ? MovementKeys.Forward : MovementKeys.None, safeMode);

    public void SetMovement(CapturedFrame frame, MovementKeys keys, bool safeMode) =>
        UpdateMovement(!safeMode && IsForeground(frame) ? keys : MovementKeys.None);

    public void ReleaseForward() => UpdateMovement(MovementKeys.None);

    private void UpdateMovement(MovementKeys requested)
    {
        UpdateKey(MovementKeys.Forward, 0x11, requested);
        UpdateKey(MovementKeys.Left, 0x1E, requested);
        UpdateKey(MovementKeys.Back, 0x1F, requested);
        UpdateKey(MovementKeys.Right, 0x20, requested);
    }

    private void UpdateKey(MovementKeys key, ushort scan, MovementKeys requested)
    {
        var down = (requested & key) != 0;
        if (down == ((movement & key) != 0))
            return;
        if (SendKey(scan, up: !down))
            movement = down ? movement | key : movement & ~key;
    }

    public void ReleaseMouse()
    {
        if (mouseDown)
        {
            SendMouse(4);
            mouseDown = false;
        }
        if (backgroundWindow != 0)
        {
            if (IsTarget(backgroundWindow, backgroundProcess))
                PostMessage(backgroundWindow, 0x0202, 0, backgroundMouseCoordinates);
            backgroundWindow = 0;
            backgroundProcess = 0;
            backgroundMouseCoordinates = 0;
        }
    }

    public void ReleaseAll()
    {
        ReleaseForward();
        ReleaseMouse();
        ReleaseStamina();
        ReleaseSprint();
        ReleaseDPulse();
    }

    /// <summary>当前光标的屏幕坐标（px）；诊断日志用来核对光标漂移/出窗假设。</summary>
    public static (int X, int Y)? CursorPosition() =>
        GetCursorPos(out var point) ? (point.X, point.Y) : null;

    /// <summary>左 Shift 是否真的处于按下状态（物理键状态，含本程序注入的按键）。</summary>
    public static bool IsLeftShiftHeld() => (GetAsyncKeyState(LeftShiftVirtualKey) & 0x8000) != 0;

    /// <summary>A 和 S 是否都处于按下状态（物理键状态，含本程序注入的按键）。</summary>
    public static bool IsAAndSHeld() =>
        (GetAsyncKeyState(AVirtualKey) & 0x8000) != 0 &&
        (GetAsyncKeyState(SVirtualKey) & 0x8000) != 0;

    /// <summary>白线寻路时周期性点按 D：按下由主循环计时，到时再释放。</summary>
    public bool PressDPulse()
    {
        if (dPulseDown)
            return true;
        return dPulseDown = SendKey(DScanCode, up: false);
    }

    public void ReleaseDPulse()
    {
        if (dPulseDown && SendKey(DScanCode, up: true))
            dPulseDown = false;
    }

    public void PressSprint()
    {
        // 以物理状态为准：已经按着（自己注入的，或用户自己按的）就不重复注入。
        // 只看 sprintDown 标志会漏掉"被外部抬起"的情况——标志还是 true，却永远补不回来。
        if (IsLeftShiftHeld())
            return;
        sprintDown = SendKey(LeftShiftScanCode, up: false);
    }

    public void ReleaseSprint()
    {
        if (sprintDown && SendKey(LeftShiftScanCode, up: true))
            sprintDown = false;
    }

    /// <summary>
    /// 强制松开左 Shift：不管是谁按下的（含用户自己按住），都补一次 keyup。
    /// 绕码头要求全程不奔跑，所以这里不看 sprintDown 标志。
    /// </summary>
    public void ForceReleaseSprint()
    {
        if (!IsLeftShiftHeld() && !sprintDown)
            return;
        SendKey(LeftShiftScanCode, up: true);
        sprintDown = false;
    }

    public bool PressStamina(CapturedFrame frame, bool safeMode)
    {
        if (!safeMode && IsForeground(frame) && !staminaDown)
            staminaDown = SendKey(0x2C, up: false);
        return staminaDown;
    }

    public void ReleaseStamina()
    {
        if (staminaDown && SendKey(0x2C, up: true))
            staminaDown = false;
    }

    private static bool IsTarget(nint handle, uint processId) =>
        handle != 0 && processId != 0 && IsWindow(handle) &&
        GetWindowThreadProcessId(handle, out var actual) != 0 && actual == processId;

    private static bool TryGetClientSize(nint window, out int width, out int height)
    {
        width = height = 0;
        if (!GetClientRect(window, out var rect))
            return false;
        width = rect.Right - rect.Left;
        height = rect.Bottom - rect.Top;
        return width > 0 && height > 0;
    }

    internal static bool SendMouse(uint flags, int x = 0, int y = 0) =>
        Send(new NativeInput { Payload = new InputUnion { Mouse = new MouseInput { X = x, Y = y, Flags = flags } } });

    private static bool SendMouseWheel(int delta) =>
        Send(new NativeInput
        {
            Payload = new InputUnion
            {
                Mouse = new MouseInput
                {
                    Data = unchecked((uint)delta),
                    Flags = MouseWheelFlag
                }
            }
        });

    public static int MoveRelativeMouse(int deltaX, int deltaY)
    {
        var input = new NativeInput
        {
            Payload = new InputUnion { Mouse = new MouseInput { X = deltaX, Y = deltaY, Flags = 1 } }
        };
        return SendInput(1, [input], Marshal.SizeOf<NativeInput>()) == 1
            ? 0
            : Marshal.GetLastWin32Error();
    }

    internal static bool SendKey(ushort scan, bool up) => Send(new NativeInput
    {
        Type = 1,
        Payload = new InputUnion { Keyboard = new KeyboardInput { Scan = scan, Flags = up ? 10u : 8u } }
    });

    private static bool Send(NativeInput input) => SendInput(1, [input], Marshal.SizeOf<NativeInput>()) == 1;

    private static nint PackClientCoordinates(int x, int y) => (nint)((y << 16) | (x & 0xFFFF));

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInput { public uint Type; public InputUnion Payload; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput { public int X, Y; public uint Data, Flags, Time; public nint Extra; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput { public ushort Key, Scan; public uint Flags, Time; public nint Extra; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, NativeInput[] input, int size);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, ref NativePoint point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint handle);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint handle, out NativeRect rect);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint handle, out uint id);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")] private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);
}
