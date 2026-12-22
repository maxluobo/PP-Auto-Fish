using System.ComponentModel;
using System.Reflection;
using System.Windows;
using XXB.Desktop.ChildSession;
using XXB.Desktop.Controls;
using XXB.Desktop.Session;
using XXB.Desktop.ViewModels;
using XXB.Desktop.Views;

namespace XXB.Desktop;

public partial class MainWindow : WorkbenchWindow
{
    private string? previousPage;
    private PreviewWindow? previewWindow;
    private FlowerHybridizationBoard? flowerHybridizationBoard;
    private ChildSessionWindow? childSessionWindow;

    public MainWindow()
    {
        InitializeComponent();
        // 版本号来自 Desktop.csproj 的 <Version>，与更新检查里显示的三段格式保持一致。
        var version = Assembly.GetEntryAssembly()?.GetName().Version;
        Title = version is null
            ? "PP Auto Fish"
            : $"PP Auto Fish {version.Major}.{version.Minor}.{Math.Max(version.Build, 0)}";
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        UnregisterModuleHotkeys();
        if (e.OldValue is WorkbenchViewModel oldViewModel)
        {
            oldViewModel.DisposeFloatingOverlay();
            oldViewModel.PropertyChanged -= OnViewModelChanged;
            oldViewModel.PreviewRegionRequested -= OnPreviewRegionRequested;
            oldViewModel.ChildSessionConnectRequested -= OnChildSessionConnectRequested;
            oldViewModel.ChildSessionWindowShowRequested -= OnChildSessionWindowShowRequested;
            oldViewModel.ChildSessionStopRequested -= OnChildSessionStopRequested;
            oldViewModel.ChildXxbLaunchRequested -= OnChildXxbLaunchRequested;
            oldViewModel.ChildSessionGameLaunchRequested -= OnChildSessionGameLaunchRequested;
            oldViewModel.ChildSessionXxbActivationRequested -= OnChildSessionXxbActivationRequested;
            oldViewModel.HouseFamilyHotkeyEditRequested -= OnHouseFamilyHotkeyEditRequested;
        }
        if (e.NewValue is WorkbenchViewModel viewModel)
        {
            previousPage = viewModel.Page;
            viewModel.PropertyChanged += OnViewModelChanged;
            viewModel.PreviewRegionRequested += OnPreviewRegionRequested;
            viewModel.ChildSessionConnectRequested += OnChildSessionConnectRequested;
            viewModel.ChildSessionWindowShowRequested += OnChildSessionWindowShowRequested;
            viewModel.ChildSessionStopRequested += OnChildSessionStopRequested;
            viewModel.ChildXxbLaunchRequested += OnChildXxbLaunchRequested;
            viewModel.ChildSessionGameLaunchRequested += OnChildSessionGameLaunchRequested;
            viewModel.ChildSessionXxbActivationRequested += OnChildSessionXxbActivationRequested;
            viewModel.HouseFamilyHotkeyEditRequested += OnHouseFamilyHotkeyEditRequested;
            UpdatePageContent(viewModel);
            UpdatePreviewWindow(viewModel);
            RestoreModuleHotkeys(viewModel);
        }
    }

    private void OnPreviewRegionRequested(RecognitionRegion kind)
    {
        if (DataContext is WorkbenchViewModel viewModel)
        {
            viewModel.Session.SetPreview(true);
            previewWindow?.OpenRegionPicker(kind);
        }
    }

    private void OnChildSessionConnectRequested(object? sender, EventArgs e)
    {
        if (DataContext is not WorkbenchViewModel viewModel)
            return;

        viewModel.AddChildSessionLog("正在打开桌面分身窗口并连接。");
        var window = childSessionWindow;
        if (window is null)
        {
            window = new ChildSessionWindow(viewModel.DataDirectory);
            childSessionWindow = window;
            window.ActivityReported += viewModel.AddChildSessionLog;
            window.SessionStateChanged += viewModel.SetChildSessionState;
            window.Closed += (_, _) => childSessionWindow = null;
        }

        ShowChildSessionWindow();
        window.Connect(
            viewModel.SelectedChildSessionResolution.Width,
            viewModel.SelectedChildSessionResolution.Height);
    }

    private void OnChildSessionWindowShowRequested(object? sender, EventArgs e)
    {
        if (DataContext is not WorkbenchViewModel viewModel)
            return;
        if (childSessionWindow is null)
        {
            viewModel.AddChildSessionLog("当前没有可显示的桌面分身窗口。");
            return;
        }

        ShowChildSessionWindow();
        viewModel.AddChildSessionLog("已显示桌面分身窗口。");
    }

    private void ShowChildSessionWindow()
    {
        if (childSessionWindow is null)
            return;

        if (!childSessionWindow.IsVisible)
            childSessionWindow.Show();
        if (childSessionWindow.WindowState == WindowState.Minimized)
            childSessionWindow.WindowState = WindowState.Normal;
        childSessionWindow.Activate();
    }

    private void OnChildSessionStopRequested(object? sender, EventArgs e)
    {
        if (DataContext is not WorkbenchViewModel viewModel)
            return;
        if (childSessionWindow is null)
        {
            viewModel.AddChildSessionLog("当前没有可停止的分身会话。");
            viewModel.SetChildSessionState("尚未连接", canConnect: true, canStop: false, sessionId: null);
            return;
        }

        childSessionWindow.StopFromToolPage();
    }

    private async void OnChildXxbLaunchRequested(object? sender, EventArgs e)
    {
        if (sender is not WorkbenchViewModel viewModel)
            return;
        if (childSessionWindow is null)
        {
            viewModel.CompleteChildXxbLaunch("桌面分身未连接，无法启动 PP Auto Fish。");
            return;
        }

        var error = await childSessionWindow.LaunchXxbFromControlPageAsync();
        viewModel.CompleteChildXxbLaunch(error);
    }

    private async void OnChildSessionGameLaunchRequested(object? sender, EventArgs e)
    {
        if (sender is not WorkbenchViewModel viewModel)
            return;

        try
        {
            var error = await viewModel.LaunchChildSessionGameFromControlPageAsync();
            viewModel.AddChildSessionLog(error ?? "已通过分身中的 PP Auto Fish 请求启动游戏。");
        }
        catch (Exception error)
        {
            viewModel.AddChildSessionLog($"启动游戏失败：{error.GetBaseException().Message}");
        }
        finally
        {
            viewModel.CompleteChildSessionGameLaunch();
        }
    }

    private async void OnChildSessionXxbActivationRequested(object? sender, EventArgs e)
    {
        if (sender is not WorkbenchViewModel viewModel)
            return;

        try
        {
            if (childSessionWindow is null)
            {
                viewModel.AddChildSessionLog("桌面分身窗口不可用，无法切到前台。");
                return;
            }

            ShowChildSessionWindow();
            var error = await viewModel.ActivateChildSessionXxbFromControlPageAsync();
            viewModel.AddChildSessionLog(error ?? "已将分身中的 PP Auto Fish 切到前台。");
        }
        catch (Exception error)
        {
            viewModel.AddChildSessionLog($"切换分身 PP Auto Fish 前台失败：{error.GetBaseException().Message}");
        }
        finally
        {
            viewModel.CompleteChildSessionXxbActivation();
        }
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not WorkbenchViewModel viewModel)
            return;
        if (previousPage != viewModel.Page)
        {
            previousPage = viewModel.Page;
            PageScroll.ScrollToTop();
        }
        RefreshHouseFamilyHotkeys(viewModel);
        UpdatePageContent(viewModel);
        UpdatePreviewWindow(viewModel);
    }

    private void UpdatePageContent(WorkbenchViewModel viewModel)
    {
        if (viewModel.Page == "FlowerHybridization")
        {
            if (flowerHybridizationBoard is null)
            {
                flowerHybridizationBoard = new FlowerHybridizationBoard();
                FlowerHybridizationHost.Content = flowerHybridizationBoard;
            }

            StandardPageContent.Visibility = Visibility.Collapsed;
            FlowerHybridizationHost.Visibility = Visibility.Visible;
            return;
        }

        StandardPageContent.Visibility = Visibility.Visible;
        FlowerHybridizationHost.Visibility = Visibility.Collapsed;
    }

    private void UpdatePreviewWindow(WorkbenchViewModel viewModel)
    {
        if (viewModel.PreviewVisible && previewWindow is null)
        {
            var window = new PreviewWindow(viewModel.Session, () => viewModel.SelectedFishingTemplate);
            previewWindow = window;
            window.Closed += (_, _) =>
            {
                previewWindow = null;
                viewModel.Session.SetPreview(false);
            };
            window.Show();
        }
        else if (!viewModel.PreviewVisible)
        {
            previewWindow?.Close();
        }
    }

    internal async Task<string?> ShutdownChildSessionAsync()
    {
        if (DataContext is not WorkbenchViewModel { IsChildSession: false })
            return null;

        if (childSessionWindow is { } childWindow)
            return await childWindow.ShutdownAsync();

        var childSessionId = ChildSessionRuntime.GetChildSessionId(out var queryError);
        if (childSessionId is null)
            return queryError is { } errorCode
                ? $"无法检查桌面分身子会话状态：{new Win32Exception(errorCode).Message}"
                : null;

        try
        {
            await ChildSessionRuntime.LogoffAndWaitAsync(childSessionId.Value);
            return null;
        }
        catch (Exception error)
        {
            var remainingSessionId = ChildSessionRuntime.GetChildSessionId(out var remainingQueryError);
            if (remainingQueryError is null && remainingSessionId != childSessionId)
                return null;

            return $"退出时注销桌面分身子会话失败：{error.GetBaseException().Message}";
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel)
        {
            ReleaseModuleHotkeys();
            previewWindow?.Close();
            if (DataContext is WorkbenchViewModel viewModel)
                viewModel.DisposeFloatingOverlay();
        }
    }
}
