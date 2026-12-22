using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using XXB.Desktop.ChildSession;
using XXB.Desktop.Session;
using XXB.Desktop.Themes;
using XXB.Desktop.Updates;
using XXB.Desktop.ViewModels;
using XXB.Desktop.Views;
using XXB.Windows.Inference;
using XXB.Windows.Storage;

namespace XXB.Desktop;

public partial class App : Application
{
    private const string MainInstanceMutexName = @"Local\XXB.Main";
    private WorkingSession? workingSession;
    private TrayIconService? trayIcon;
    private ChildSessionControlServer? childSessionControlServer;
    private ChildSessionMouseInputServer? childSessionMouseInputServer;
    private Mutex? mainInstanceMutex;
    private Mutex? childSessionMutex;
    private bool closingSession;
    private bool sessionClosed;
    private bool exitRequestedFromTray;

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args is [RuntimeEnvironmentCheck.WorkerArgument, var component])
        {
            Shutdown(RuntimeEnvironmentCheck.RunWorker(component));
            return;
        }
        if (e.Args is [NvidiaOnnxSession.WorkerArgument, var channel, var backend, var model, var cacheDirectory])
        {
            Shutdown(NvidiaOnnxSession.RunWorker(channel, backend, model, cacheDirectory));
            return;
        }
        base.OnStartup(e);

        var isChildSession = e.Args.Contains("--child-session");
        var dataRoot = ReadOption(e.Args, "--data-root");
        if (e.Args.Contains("--data-root") && dataRoot is null)
        {
            MessageBox.Show("桌面分身数据目录参数缺少路径。", "PP Auto Fish", MessageBoxButton.OK, MessageBoxImage.Error);
            UpdateService.SignalUpdatedStartup(e.Args, succeeded: false);
            Shutdown(1);
            return;
        }

        var store = dataRoot is null
            ? PortableStore.ForApplication(e.Args.Contains("--development"))
            : new PortableStore(dataRoot);
        if (!StartupElevation.TryEnsure(e.Args, store, out var relaunchStarted))
        {
            if (!relaunchStarted)
                UpdateService.SignalUpdatedStartup(e.Args, succeeded: false);
            Shutdown();
            return;
        }

        if (!isChildSession && !e.Args.Contains("--ui-preview"))
        {
            mainInstanceMutex = new Mutex(true, MainInstanceMutexName, out var createdNew);
            if (!createdNew)
            {
                var acquiredAfterWait = false;
                try
                {
                    acquiredAfterWait = mainInstanceMutex.WaitOne(TimeSpan.FromSeconds(5));
                }
                catch (AbandonedMutexException)
                {
                    acquiredAfterWait = true;
                }

                if (!acquiredAfterWait)
                {
                    TrayIconService.RequestMainInstanceActivation();
                    mainInstanceMutex.Dispose();
                    mainInstanceMutex = null;
                    UpdateService.SignalUpdatedStartup(e.Args, succeeded: false);
                    Shutdown();
                    return;
                }
            }
        }

        if (isChildSession)
        {
            childSessionMutex = new Mutex(true, @"Local\XXB.ChildSession", out var createdNew);
            if (!createdNew)
            {
                childSessionMutex.Dispose();
                childSessionMutex = null;
                Shutdown();
                return;
            }
        }

        IWorkbenchSession session = e.Args.Contains("--ui-preview")
            ? new PreviewSession()
            : new WorkingSession(store);
        ThemeManager.ApplyStartupDefault();
        AccentThemeManager.Apply(session.AccentThemeKey);
        workingSession = session as WorkingSession;

        var restoreShutdownMode = false;
        var originalShutdownMode = ShutdownMode;
        if (workingSession is { HasSeenOpenSourceNotice: false } firstRunSession)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var notice = new FirstRunNoticeDialog();
            if (!FirstRunNoticeDialog.IsAcknowledged(
                    ForegroundDialogPresenter.ShowModal(notice, MainWindow)))
            {
                UpdateService.SignalUpdatedStartup(e.Args, succeeded: false);
                Shutdown();
                return;
            }

            firstRunSession.MarkOpenSourceNoticeSeen();
            restoreShutdownMode = true;
        }

        var viewModel = new WorkbenchViewModel(session, isChildSession);
        if (isChildSession && workingSession is { } childWorkingSession)
        {
            var sessionId = checked((uint)Process.GetCurrentProcess().SessionId);
            childSessionMouseInputServer = new ChildSessionMouseInputServer(sessionId);
            childSessionControlServer = new ChildSessionControlServer(
                childWorkingSession, viewModel, sessionId, Dispatcher);
        }
        MainWindow = new MainWindow { DataContext = viewModel };
        if (workingSession is not null)
        {
            MainWindow.Closing += OnMainWindowClosing;
            if (!isChildSession)
                trayIcon = new TrayIconService(
                    MainWindow,
                    RestoreMainWindow,
                    ExitFromTray,
                    message =>
                    {
                        try
                        {
                            store.AppendLog($"{DateTime.Now:HH:mm:ss} [Warning] 托盘 {message}");
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                        {
                            Debug.WriteLine($"Could not persist tray diagnostic: {error.Message}");
                        }
                    });
            // 自用版不检查更新：防止误连上游发布源覆盖本地修改。
            viewModel.InitializeUpdates(enabled: false);
        }
        else
        {
            viewModel.InitializeUpdates(enabled: false);
        }
        MainWindow.Show();
        UpdateService.SignalUpdatedStartup(e.Args, succeeded: true);
        viewModel.StartUpdateChecks();
        if (restoreShutdownMode)
            ShutdownMode = originalShutdownMode;
    }

    private async void OnMainWindowClosing(object? sender, CancelEventArgs e)
    {
        if (sessionClosed || workingSession is not { } session || sender is not MainWindow window)
            return;

        e.Cancel = true;
        if (closingSession)
            return;

        var viewModel = window.DataContext as WorkbenchViewModel;
        var skipClosePrompt = exitRequestedFromTray || viewModel?.IsUpdateRestartPending == true;
        exitRequestedFromTray = false;
        if (!skipClosePrompt && trayIcon is not null)
        {
            var trayAvailable = trayIcon.IsAvailable;
            var behavior = session.CloseBehavior;
            if (behavior == MainWindowCloseBehavior.HideToTray && trayAvailable)
            {
                window.Hide();
                return;
            }

            if (behavior != MainWindowCloseBehavior.Exit)
            {
                var dialog = new MainWindowCloseDialog(window, trayAvailable,
                    behavior != MainWindowCloseBehavior.Ask);
                dialog.ShowDialog();
                if (dialog.SelectedChoice is not { } choice)
                    return;

                session.SetCloseBehavior(dialog.RememberChoice ? choice : MainWindowCloseBehavior.Ask);
                if (choice == MainWindowCloseBehavior.HideToTray && trayAvailable)
                {
                    window.Hide();
                    return;
                }

                if (choice != MainWindowCloseBehavior.Exit)
                    return;
            }
        }

        closingSession = true;
        await System.Windows.Threading.Dispatcher.Yield();

        string? childSessionFailure;
        try
        {
            childSessionFailure = await window.ShutdownChildSessionAsync();
        }
        catch (Exception error)
        {
            childSessionFailure = $"清理桌面分身子会话时出错：{error.GetBaseException().Message}";
        }

        if (childSessionFailure is not null)
        {
            closingSession = false;
            MessageBox.Show(window,
                $"无法确认桌面分身已经退出，PP Auto Fish 将保持打开以避免遗留分身进程。{Environment.NewLine}{childSessionFailure}",
                "停止桌面分身", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var updateRestartPending = viewModel?.PrepareForApplicationClosing() == true;
        var cleanupFailure = await session.ShutdownAsync();
        if (cleanupFailure is not null && !updateRestartPending)
            MessageBox.Show(window, cleanupFailure, "日志清理", MessageBoxButton.OK, MessageBoxImage.Warning);

        trayIcon?.Dispose();
        trayIcon = null;
        sessionClosed = true;
        window.Close();
    }

    private void RestoreMainWindow()
    {
        if (MainWindow is not { } window)
            return;

        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        if (!window.IsVisible)
            window.Show();
        window.Activate();
    }

    private void ExitFromTray()
    {
        if (MainWindow is not { } window)
            return;

        exitRequestedFromTray = true;
        window.Close();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        trayIcon?.Dispose();
        trayIcon = null;
        ThemeManager.StopWatchingSystemTheme();
        childSessionMouseInputServer?.Dispose();
        childSessionMouseInputServer = null;
        childSessionControlServer?.Dispose();
        childSessionControlServer = null;
        workingSession?.Dispose();
        if (mainInstanceMutex is { } mainMutex)
        {
            mainMutex.ReleaseMutex();
            mainMutex.Dispose();
            mainInstanceMutex = null;
        }
        if (childSessionMutex is { } mutex)
        {
            mutex.ReleaseMutex();
            mutex.Dispose();
            childSessionMutex = null;
        }
        base.OnExit(e);
    }

    private static string? ReadOption(IReadOnlyList<string> args, string name)
    {
        for (var index = 0; index < args.Count; index++)
        {
            if (!string.Equals(args[index], name, StringComparison.Ordinal))
                continue;
            return index + 1 < args.Count && !string.IsNullOrWhiteSpace(args[index + 1])
                ? args[index + 1]
                : null;
        }
        return null;
    }
}
