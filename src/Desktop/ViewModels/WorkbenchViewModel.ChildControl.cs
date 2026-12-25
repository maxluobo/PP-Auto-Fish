using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using XXB.Desktop.ChildSession;
using XXB.Desktop.Session;

namespace XXB.Desktop.ViewModels;

internal sealed partial class WorkbenchViewModel
{
    private readonly ObservableCollection<ChildModuleControl> childControlModules = [];
    private readonly ObservableCollection<string> childControlLogs = [];
    private readonly ChildSessionControlClient childControlClient = new();
    private CancellationTokenSource childControlRequestCancellation = new();
    private IReadOnlyList<string> childFishingTemplates = [];
    private DispatcherTimer? childControlTimer;
    private uint? childControlSessionId;
    private long childControlLastLogSequence;
    private string childControlStatus = "尚未连接到分身会话";
    private string? childSelectedFishingTemplate;
    private string? pendingChildFishingTemplate;
    private bool childCanSelectFishingTemplate;
    private ChildRecognitionSnapshot? childRecognition;
    private bool childTemplateRequestInProgress;
    private bool childControlXxbRunning;
    private bool childControlRequestInProgress;
    private bool childXxbLaunchInProgress;
    private bool childSessionGameLaunchInProgress;
    private bool childXxbActivationInProgress;
    private bool childControlCommunicationEnabled = true;
    private uint? automaticChildGameLaunchAttemptedSessionId;
    private uint? pendingAutomaticChildGameLaunchSessionId;

    private void InitializeChildControl()
    {
        childControlCommunicationEnabled = !isChildSession &&
            (childSessionData?.ChildControlCommunicationEnabled ?? true);
        if (!childControlCommunicationEnabled)
            childControlStatus = "分身通信已关闭";
        childControlModules.Add(new ChildModuleControl(this, ModuleId.Fishing, "钓鱼"));
        ToggleChildModule = new UiCommand(parameter =>
        {
            if (parameter is ChildModuleControl module)
                _ = ToggleChildModuleAsync(module);
        });
        LaunchChildXxb = new UiCommand(_ => RequestChildXxbLaunch(),
            () => CanLaunchChildXxb);
        LaunchChildSessionGame = new UiCommand(_ => RequestChildSessionGameLaunch(),
            () => CanLaunchChildSessionGame);
        ActivateChildSessionXxb = new UiCommand(_ => RequestChildSessionXxbActivation(),
            () => CanActivateChildSessionXxb);
        childControlTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        childControlTimer.Tick += (_, _) => _ = PollChildControlAsync();
    }

    public ObservableCollection<ChildModuleControl> ChildControlModules => childControlModules;
    public ObservableCollection<string> ChildControlLogs => childControlLogs;
    public UiCommand ToggleChildModule { get; private set; } = null!;
    public UiCommand LaunchChildXxb { get; private set; } = null!;
    public UiCommand LaunchChildSessionGame { get; private set; } = null!;
    public UiCommand ActivateChildSessionXxb { get; private set; } = null!;
    public string ChildControlStatus => childControlStatus;
    public bool ChildControlXxbRunning => childControlXxbRunning;
    public bool ChildControlHasSession => childControlSessionId is not null;
    public bool ChildControlCommunicationEnabled
    {
        get => childControlCommunicationEnabled;
        set => SetChildControlCommunicationEnabled(value);
    }
    public bool CanLaunchChildXxb =>
        !isChildSession && childControlCommunicationEnabled && childControlSessionId is not null &&
        !childControlXxbRunning && !childXxbLaunchInProgress;
    public bool CanLaunchChildSessionGame =>
        !isChildSession && childControlCommunicationEnabled && childSessionWindowSessionId is not null &&
        childControlXxbRunning && File.Exists(childSessionGamePath) &&
        !childControlRequestInProgress && !childSessionGameLaunchInProgress;
    public bool CanActivateChildSessionXxb =>
        !isChildSession && childControlCommunicationEnabled && childSessionWindowSessionId is not null &&
        childControlXxbRunning && !childControlRequestInProgress && !childXxbActivationInProgress;
    public bool IsChildSession => isChildSession;
    public IReadOnlyList<string> ChildFishingTemplates => childFishingTemplates;
    /// <summary>分身里的获取统计快照；未连接时为 null。</summary>
    public ChildRecognitionSnapshot? ChildRecognition => childRecognition;
    public string ChildRecognitionEmptyMessage => childControlCommunicationEnabled
        ? "尚未连接到分身，暂无统计数据"
        : "分身通信已关闭，暂无统计数据";
    public string? ChildSelectedFishingTemplate
    {
        get => childSelectedFishingTemplate;
        set
        {
            if (value is null || value == childSelectedFishingTemplate)
                return;
            if (!CanSelectChildFishingTemplate || !childFishingTemplates.Contains(value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildSelectedFishingTemplate)));
                return;
            }

            childSelectedFishingTemplate = value;
            pendingChildFishingTemplate = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildSelectedFishingTemplate)));
            SendPendingChildFishingTemplate();
        }
    }
    public bool CanSelectChildFishingTemplate =>
        !isChildSession && childControlCommunicationEnabled &&
        childControlXxbRunning && childCanSelectFishingTemplate &&
        !childTemplateRequestInProgress;
    internal event EventHandler? ChildXxbLaunchRequested;
    internal event EventHandler? ChildSessionGameLaunchRequested;
    internal event EventHandler? ChildSessionXxbActivationRequested;

    internal void CompleteChildSessionGameLaunch()
    {
        childSessionGameLaunchInProgress = false;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanLaunchChildSessionGame)));
        LaunchChildSessionGame.Requery();
    }

    internal void CompleteChildSessionXxbActivation()
    {
        childXxbActivationInProgress = false;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanActivateChildSessionXxb)));
        ActivateChildSessionXxb.Requery();
    }

    private void SetChildControlCommunicationEnabled(bool enabled)
    {
        if (isChildSession || childControlCommunicationEnabled == enabled)
            return;

        try
        {
            childSessionData!.SaveChildControlCommunicationEnabled(enabled);
        }
        catch (Exception error)
        {
            AddChildSessionLog($"保存分身通信设置失败：{error.GetBaseException().Message}");
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildControlCommunicationEnabled)));
            return;
        }

        childControlCommunicationEnabled = enabled;
        if (enabled)
        {
            if (childControlRequestCancellation.IsCancellationRequested)
            {
                childControlRequestCancellation.Dispose();
                childControlRequestCancellation = new CancellationTokenSource();
            }

            if (childControlSessionId is not null)
            {
                childControlStatus = "正在检查分身中的 PP Auto Fish";
                childControlTimer?.Start();
            }
            else
            {
                childControlStatus = "尚未连接到分身会话";
            }
        }
        else
        {
            childControlRequestCancellation.Cancel();
            childControlTimer?.Stop();
            pendingChildFishingTemplate = null;
            childTemplateRequestInProgress = false;
            pendingAutomaticChildGameLaunchSessionId = null;
            childControlXxbRunning = false;
            childCanSelectFishingTemplate = false;
            childFishingTemplates = [];
            childSelectedFishingTemplate = null;
            childRecognition = null;
            childControlLastLogSequence = 0;
            childControlLogs.Clear();
            childControlStatus = "分身通信已关闭";
            foreach (var module in childControlModules)
                module.UpdateRemoteState(false, "通信已关闭");
        }

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildControlCommunicationEnabled)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildRecognitionEmptyMessage)));
        NotifyChildSnapshot();
        NotifyChildControlState();

        if (enabled && childControlSessionId is not null)
            _ = PollChildControlAsync();
    }

    private void RequestChildSessionGameLaunch()
    {
        if (!CanLaunchChildSessionGame)
            return;

        childSessionGameLaunchInProgress = true;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanLaunchChildSessionGame)));
        LaunchChildSessionGame.Requery();
        ChildSessionGameLaunchRequested?.Invoke(this, EventArgs.Empty);
    }

    private void RequestChildSessionXxbActivation()
    {
        if (!CanActivateChildSessionXxb)
            return;

        childXxbActivationInProgress = true;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanActivateChildSessionXxb)));
        ActivateChildSessionXxb.Requery();
        ChildSessionXxbActivationRequested?.Invoke(this, EventArgs.Empty);
    }

    internal Task<string?> LaunchChildSessionGameFromControlPageAsync()
    {
        return childControlSessionId is { } sessionId
            ? LaunchChildSessionGameAsync(sessionId, automatic: false)
            : Task.FromResult<string?>("请先连接桌面分身。");
    }

    internal Task<string?> ActivateChildSessionXxbFromControlPageAsync()
    {
        return childControlSessionId is { } sessionId
            ? ActivateChildSessionXxbAsync(sessionId)
            : Task.FromResult<string?>("请先连接桌面分身。");
    }

    internal void SetChildControlSession(uint? sessionId)
    {
        if (childControlSessionId == sessionId)
            return;

        childControlSessionId = sessionId;
        childControlXxbRunning = false;
        childXxbActivationInProgress = false;
        automaticChildGameLaunchAttemptedSessionId = null;
        pendingAutomaticChildGameLaunchSessionId = null;
        childSessionGameLaunchInProgress = false;
        pendingChildFishingTemplate = null;
        childControlLastLogSequence = 0;
        childControlLogs.Clear();
        childFishingTemplates = [];
        childSelectedFishingTemplate = null;
        childCanSelectFishingTemplate = false;
        childRecognition = null;
        foreach (var module in childControlModules)
            module.UpdateRemoteState(false, childControlCommunicationEnabled ? "未连接" : "通信已关闭");
        NotifyChildSnapshot();
        if (sessionId is not null)
        {
            if (childControlCommunicationEnabled)
            {
                childControlStatus = "正在检查分身中的 PP Auto Fish";
                childControlTimer?.Start();
                _ = PollChildControlAsync();
            }
            else
            {
                childControlStatus = "分身通信已关闭";
            }
        }
        else
        {
            childControlStatus = childControlCommunicationEnabled
                ? "尚未连接到分身会话"
                : "分身通信已关闭";
            childControlTimer?.Stop();
        }

        NotifyChildControlState();
    }

    internal void CompleteChildXxbLaunch(string? error)
    {
        childXxbLaunchInProgress = false;
        if (!childControlCommunicationEnabled)
        {
            childControlStatus = "分身通信已关闭";
        }
        else if (error is null)
        {
            childControlStatus = "已发送启动请求，正在等待分身 PP Auto Fish 响应";
            AddChildControlLog("已发送分身 PP Auto Fish 启动请求。");
        }
        else
        {
            childControlStatus = error;
            AddChildControlLog(error);
        }
        NotifyChildControlState();
        LaunchChildXxb.Requery();
        _ = PollChildControlAsync();
    }

    internal bool CanToggleChildModule(ChildModuleControl module) =>
        !isChildSession && childControlCommunicationEnabled &&
        childControlSessionId is not null && childControlXxbRunning &&
        !childControlRequestInProgress && module.IsAvailable;

    private async Task ToggleChildModuleAsync(ChildModuleControl module)
    {
        if (!CanToggleChildModule(module))
            return;
        await SendModuleStateAsync(module, !module.IsRunning);
    }

    private async Task SendModuleStateAsync(ChildModuleControl module, bool isRunning)
    {
        if (!CanToggleChildModule(module))
        {
            AddChildControlLog($"分身中的 PP Auto Fish 当前不可控制，未发送{module.Name}操作。");
            return;
        }

        var sessionId = childControlSessionId;
        if (sessionId is null)
            return;

        childControlRequestInProgress = true;
        RefreshChildModuleControls();
        var requestToken = childControlRequestCancellation.Token;
        try
        {
            var response = await childControlClient.SendAsync(sessionId.Value,
                new ChildControlRequest("set-module", module.Id.ToString(), isRunning), requestToken);
            ApplyChildControlResponse(sessionId.Value, response);
        }
        catch (Exception) when (requestToken.IsCancellationRequested)
        {
        }
        catch (ChildControlRequestRejectedException error)
        {
            ApplyChildControlResponse(sessionId.Value, error.Response);
            AddChildControlLog($"分身控制请求被拒绝：{error.Message}");
        }
        catch (Exception error) when (IsChildControlTransportError(error))
        {
            MarkChildXxbUnavailable(sessionId.Value);
            AddChildControlLog($"分身控制请求失败：{error.GetBaseException().Message}");
        }
        finally
        {
            childControlRequestInProgress = false;
            NotifyChildControlState();
            SendPendingChildFishingTemplate();
            SendPendingAutomaticChildGameLaunch();
        }
    }

    private void SendPendingChildFishingTemplate()
    {
        if (!childControlCommunicationEnabled ||
            pendingChildFishingTemplate is not { } templateName || childControlRequestInProgress)
            return;

        if (!CanSelectChildFishingTemplate || !childFishingTemplates.Contains(templateName))
        {
            pendingChildFishingTemplate = null;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildSelectedFishingTemplate)));
            AddChildControlLog("分身当前无法切换钓鱼模板。");
            return;
        }

        pendingChildFishingTemplate = null;
        _ = SetChildFishingTemplateAsync(templateName);
    }

    private async Task SetChildFishingTemplateAsync(string templateName)
    {
        if (childControlRequestInProgress || !CanSelectChildFishingTemplate ||
            childControlSessionId is not { } sessionId)
            return;

        childControlRequestInProgress = true;
        childTemplateRequestInProgress = true;
        NotifyChildControlState();
        var requestToken = childControlRequestCancellation.Token;
        try
        {
            var response = await childControlClient.SendAsync(sessionId,
                new ChildControlRequest("set-fishing-template", TemplateName: templateName), requestToken);
            ApplyChildControlResponse(sessionId, response);
        }
        catch (Exception) when (requestToken.IsCancellationRequested)
        {
        }
        catch (ChildControlRequestRejectedException error)
        {
            ApplyChildControlResponse(sessionId, error.Response);
            AddChildControlLog($"无法切换分身钓鱼模板：{error.Message}");
        }
        catch (Exception error) when (IsChildControlTransportError(error))
        {
            MarkChildXxbUnavailable(sessionId);
            AddChildControlLog($"分身模板切换失败：{error.GetBaseException().Message}");
        }
        finally
        {
            childTemplateRequestInProgress = false;
            childControlRequestInProgress = false;
            NotifyChildControlState();
            SendPendingChildFishingTemplate();
            SendPendingAutomaticChildGameLaunch();
        }
    }

    private async Task PollChildControlAsync()
    {
        if (!childControlCommunicationEnabled ||
            childControlRequestInProgress || childControlSessionId is not { } sessionId || isChildSession)
            return;

        childControlRequestInProgress = true;
        var requestToken = childControlRequestCancellation.Token;
        try
        {
            var response = await childControlClient.SendAsync(
                sessionId, new ChildControlRequest("snapshot"), requestToken);
            ApplyChildControlResponse(sessionId, response);
        }
        catch (Exception) when (requestToken.IsCancellationRequested)
        {
        }
        catch (Exception error) when (IsChildControlTransportError(error))
        {
            MarkChildXxbUnavailable(sessionId);
        }
        finally
        {
            childControlRequestInProgress = false;
            NotifyChildControlState();
            SendPendingChildFishingTemplate();
            SendPendingAutomaticChildGameLaunch();
        }
    }

    private void ApplyChildControlResponse(uint sessionId, ChildControlResponse response)
    {
        if (!childControlCommunicationEnabled || childControlSessionId != sessionId)
            return;

        var wasRunning = childControlXxbRunning;
        childControlXxbRunning = true;
        if (!wasRunning)
            QueueAutomaticChildGameLaunch(sessionId);
        childControlStatus = "已连接到分身中的 PP Auto Fish";
        foreach (var remoteModule in response.Modules)
        {
            if (Enum.TryParse<ModuleId>(remoteModule.Id, out var moduleId))
                childControlModules.FirstOrDefault(module => module.Id == moduleId)?
                    .UpdateRemoteState(remoteModule.IsRunning, remoteModule.Phase);
        }

        if (!childFishingTemplates.SequenceEqual(response.FishingTemplates))
        {
            childFishingTemplates = response.FishingTemplates;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildFishingTemplates)));
        }
        if (childSelectedFishingTemplate != response.SelectedFishingTemplate)
        {
            childSelectedFishingTemplate = response.SelectedFishingTemplate;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildSelectedFishingTemplate)));
        }
        childCanSelectFishingTemplate = response.CanSelectFishingTemplate;
        if (childRecognition is null)
        {
            childRecognition = new ChildRecognitionSnapshot(session.DataDirectory);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildRecognition)));
        }
        childRecognition.Update(response.RecognitionRunRuntime ?? "", response.RecognitionRunTotalCount,
            response.RecognitionRuntime ?? "", response.RecognitionTotalCount,
            response.RecognitionRunEfficiency ?? "0.0 /小时",
            response.RecognitionEfficiency ?? "0.0 /小时",
            response.RecognitionFish ?? []);

        foreach (var entry in response.Logs.OrderBy(entry => entry.Sequence))
        {
            if (entry.Sequence <= childControlLastLogSequence)
                continue;
            childControlLastLogSequence = entry.Sequence;
            var level = entry.Level switch
            {
                nameof(LogLevel.Warning) => "警告",
                nameof(LogLevel.Error) => "错误",
                _ => "信息"
            };
            AddChildControlLog($"{entry.Time:HH:mm:ss} [{level}] {entry.Source} {entry.Message}");
        }

        NotifyChildControlState();
        LaunchChildXxb.Requery();
        LaunchChildSessionGame.Requery();
        ActivateChildSessionXxb.Requery();
    }

    private void QueueAutomaticChildGameLaunch(uint sessionId)
    {
        if (isChildSession
            || childSessionWindowSessionId != sessionId
            || automaticChildGameLaunchAttemptedSessionId == sessionId)
            return;

        automaticChildGameLaunchAttemptedSessionId = sessionId;
        if (!File.Exists(childSessionGamePath))
        {
            const string message = "分身中的 PP Auto Fish 已就绪，但游戏路径无效，未能自动启动游戏。";
            AddChildControlLog(message);
            AddChildSessionLog(message);
            return;
        }

        pendingAutomaticChildGameLaunchSessionId = sessionId;
    }

    private void SendPendingAutomaticChildGameLaunch()
    {
        if (!childControlCommunicationEnabled
            || childControlRequestInProgress
            || childSessionGameLaunchInProgress
            || pendingAutomaticChildGameLaunchSessionId is not { } sessionId)
            return;

        pendingAutomaticChildGameLaunchSessionId = null;
        if (childControlSessionId != sessionId
            || childSessionWindowSessionId != sessionId
            || !childControlXxbRunning
            || !File.Exists(childSessionGamePath))
            return;

        _ = LaunchChildSessionGameAsync(sessionId, automatic: true);
    }

    private async Task<string?> LaunchChildSessionGameAsync(uint sessionId, bool automatic)
    {
        if (!childControlCommunicationEnabled)
            return "分身通信已关闭，无法通过主端启动游戏。";
        if (childControlSessionId != sessionId || !childControlXxbRunning)
            return "分身中的 PP Auto Fish 尚未就绪，无法启动游戏。";

        var executablePath = childSessionGamePath;
        if (!File.Exists(executablePath))
            return "游戏路径无效，请重新选择游戏程序。";

        if (childControlRequestInProgress)
        {
            if (automatic)
                pendingAutomaticChildGameLaunchSessionId = sessionId;
            return "分身控制请求正在处理中，请稍后重试。";
        }

        childControlRequestInProgress = true;
        childSessionGameLaunchInProgress = true;
        NotifyChildControlState();
        var requestToken = childControlRequestCancellation.Token;
        try
        {
            var response = await childControlClient.SendAsync(sessionId,
                new ChildControlRequest("launch-game", ExecutablePath: executablePath), requestToken);
            if (childControlSessionId != sessionId)
                return "分身会话已变化，无法确认游戏启动结果。";

            ApplyChildControlResponse(sessionId, response);
            const string message = "已通过分身中的 PP Auto Fish 请求启动游戏。";
            AddChildControlLog(message);
            if (automatic)
                AddChildSessionLog(message);
            return null;
        }
        catch (Exception) when (requestToken.IsCancellationRequested)
        {
            return "分身通信已关闭，未确认游戏启动结果。";
        }
        catch (ChildControlRequestRejectedException error)
        {
            if (childControlSessionId == sessionId)
                ApplyChildControlResponse(sessionId, error.Response);
            var message = automatic
                ? $"分身自动启动游戏失败：{error.Message}"
                : $"分身启动游戏失败：{error.Message}";
            AddChildControlLog(message);
            if (automatic)
                AddChildSessionLog(message);
            return message;
        }
        catch (Exception error) when (IsChildControlTransportError(error))
        {
            if (childControlSessionId == sessionId)
                MarkChildXxbUnavailable(sessionId);
            var message = $"分身游戏启动请求失败：{error.GetBaseException().Message}";
            AddChildControlLog(message);
            if (automatic)
                AddChildSessionLog(message);
            return message;
        }
        finally
        {
            childControlRequestInProgress = false;
            if (childControlSessionId == sessionId)
            {
                childSessionGameLaunchInProgress = false;
                NotifyChildControlState();
                LaunchChildSessionGame.Requery();
            }
            SendPendingChildFishingTemplate();
            SendPendingAutomaticChildGameLaunch();
        }
    }

    private async Task<string?> ActivateChildSessionXxbAsync(uint sessionId)
    {
        if (!childControlCommunicationEnabled)
            return "分身通信已关闭，无法通过主端切换前台。";
        if (childControlSessionId != sessionId || !childControlXxbRunning)
            return "分身中的 PP Auto Fish 尚未就绪，无法切到前台。";

        if (childControlRequestInProgress)
            return "分身控制请求正在处理中，请稍后重试。";

        childControlRequestInProgress = true;
        NotifyChildControlState();
        var requestToken = childControlRequestCancellation.Token;
        try
        {
            var response = await childControlClient.SendAsync(sessionId,
                new ChildControlRequest("activate-window"), requestToken);
            if (childControlSessionId != sessionId)
                return "分身会话已变化，无法确认前台切换结果。";

            ApplyChildControlResponse(sessionId, response);
            return null;
        }
        catch (Exception) when (requestToken.IsCancellationRequested)
        {
            return "分身通信已关闭，未确认前台切换结果。";
        }
        catch (ChildControlRequestRejectedException error)
        {
            if (childControlSessionId == sessionId)
                ApplyChildControlResponse(sessionId, error.Response);
            return $"分身切到前台失败：{error.Message}";
        }
        catch (Exception error) when (IsChildControlTransportError(error))
        {
            if (childControlSessionId == sessionId)
                MarkChildXxbUnavailable(sessionId);
            return $"分身前台切换请求失败：{error.GetBaseException().Message}";
        }
        finally
        {
            childControlRequestInProgress = false;
            NotifyChildControlState();
            SendPendingChildFishingTemplate();
            SendPendingAutomaticChildGameLaunch();
        }
    }

    private void MarkChildXxbUnavailable(uint sessionId)
    {
        if (!childControlCommunicationEnabled || childControlSessionId != sessionId)
            return;

        childControlXxbRunning = false;
        childControlStatus = "分身中的 PP Auto Fish 未运行";
        pendingChildFishingTemplate = null;
        childTemplateRequestInProgress = false;
        childCanSelectFishingTemplate = false;
        childFishingTemplates = [];
        childSelectedFishingTemplate = null;
        childRecognition = null;
        foreach (var module in childControlModules)
            module.UpdateRemoteState(false, "未连接");
        NotifyChildSnapshot();
        NotifyChildControlState();
        LaunchChildXxb.Requery();
    }

    private void RequestChildXxbLaunch()
    {
        if (!CanLaunchChildXxb)
            return;

        childXxbLaunchInProgress = true;
        childControlStatus = "正在向分身发送 PP Auto Fish 启动请求";
        NotifyChildControlState();
        LaunchChildXxb.Requery();
        ChildXxbLaunchRequested?.Invoke(this, EventArgs.Empty);
    }

    private void AddChildControlLog(string message)
    {
        childControlLogs.Insert(0, $"{DateTime.Now:HH:mm:ss} {message}");
        if (childControlLogs.Count > 200)
            childControlLogs.RemoveAt(childControlLogs.Count - 1);
    }

    private void RefreshChildModuleControls()
    {
        foreach (var module in childControlModules)
            module.Refresh();
    }

    private void NotifyChildControlState()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildControlStatus)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildControlXxbRunning)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildControlHasSession)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanLaunchChildXxb)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanSelectChildFishingTemplate)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanLaunchChildSessionGame)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanActivateChildSessionXxb)));
        LaunchChildXxb.Requery();
        LaunchChildSessionGame.Requery();
        ActivateChildSessionXxb.Requery();
        RefreshChildModuleControls();
    }

    private void NotifyChildSnapshot()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildFishingTemplates)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildSelectedFishingTemplate)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChildRecognition)));
    }

    private static bool IsChildControlTransportError(Exception error) =>
        error is IOException or UnauthorizedAccessException or TimeoutException or OperationCanceledException or
            JsonException or InvalidDataException;
}

internal sealed class ChildModuleControl : INotifyPropertyChanged
{
    private readonly WorkbenchViewModel owner;
    private bool isRunning;
    private bool isAvailable;
    private string phase = "未连接";
    private readonly UiCommand toggle;

    public ChildModuleControl(WorkbenchViewModel owner, ModuleId id, string name)
    {
        this.owner = owner;
        Id = id;
        Name = name;
        toggle = new UiCommand(_ => owner.ToggleChildModule.Execute(this),
            () => owner.CanToggleChildModule(this));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public ModuleId Id { get; }
    public string Name { get; }
    public bool IsRunning => isRunning;
    public bool IsFishing => Id == ModuleId.Fishing;
    public bool IsBlocked => false;
    public string Phase => phase;
    public string Status => !IsAvailable ? "未连接" : IsRunning ? "运行中" : "待启动";
    public bool ShowPhase => IsAvailable && (IsRunning || Phase != "待启动");
    public string ToggleLabel => isRunning ? "停止" : "启动";
    public string ToggleAutomationName => ToggleLabel + Name;
    public string ToggleGlyph => isRunning ? "\uE71A" : "\uE768";
    public bool IsAvailable => isAvailable;
    public IReadOnlyList<string> FishingTemplates => owner.ChildFishingTemplates;
    public string? SelectedFishingTemplate
    {
        get => owner.ChildSelectedFishingTemplate;
        set
        {
            owner.ChildSelectedFishingTemplate = value;
            Refresh();
        }
    }
    public bool CanSelectFishingTemplate => owner.CanSelectChildFishingTemplate;
    public UiCommand Toggle => toggle;

    public void UpdateRemoteState(bool running, string newPhase)
    {
        isAvailable = owner.ChildControlXxbRunning;
        isRunning = running;
        phase = newPhase;
        Refresh();
    }

    public void Refresh()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        toggle.Requery();
    }
}

/// <summary>分身统计数据适配器：保持筛选状态，并只在远端鱼获变化时重建卡片。</summary>
internal sealed class ChildRecognitionSnapshot : INotifyPropertyChanged
{
    private readonly string childDataDirectory;
    private string runRuntime = "00:00:00";
    private int runTotalCount;
    private string runtime = "00:00:00";
    private int totalCount;
    private string runEfficiency = "0.0 /小时";
    private string efficiency = "0.0 /小时";
    private IReadOnlyList<ChildControlRecognitionFish> fish = [];
    private IReadOnlyList<RecognitionCardFilter> allFilters = [];
    private IReadOnlyList<RecognitionCardFilter> qualityFilters = [];
    private IReadOnlyList<RecognitionCardFilter> habitatFilters = [];
    private IReadOnlyList<RecognitionFishCard> fishCards = [];
    private string selectedFilterKey = WorkbenchViewModel.AllFishFilterKey;
    private bool cumulativeScope;
    private bool hasReceivedFishSnapshot;

    public ChildRecognitionSnapshot(string parentDataDirectory)
    {
        childDataDirectory = Path.GetFullPath(Path.Combine(parentDataDirectory, "child-session", "data"));
        SelectRecognitionCardFilter = new UiCommand(parameter =>
        {
            if (parameter is RecognitionCardFilter filter && selectedFilterKey != filter.Key)
            {
                selectedFilterKey = filter.Key;
                RefreshRecognitionCardLists();
            }
        });
        OpenShimmerScreenshot = new UiCommand(OpenRecognitionShimmerScreenshot);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string RecognitionRunRuntime
    {
        get => runRuntime;
        private set => Set(ref runRuntime, value, nameof(RecognitionRunRuntime));
    }

    public int RecognitionRunTotalCount
    {
        get => runTotalCount;
        private set => Set(ref runTotalCount, value, nameof(RecognitionRunTotalCount));
    }

    public string RecognitionRuntime
    {
        get => runtime;
        private set => Set(ref runtime, value, nameof(RecognitionRuntime));
    }

    public int RecognitionTotalCount
    {
        get => totalCount;
        private set => Set(ref totalCount, value, nameof(RecognitionTotalCount));
    }

    public string RecognitionRunEfficiency
    {
        get => runEfficiency;
        private set => Set(ref runEfficiency, value, nameof(RecognitionRunEfficiency));
    }

    public string RecognitionEfficiency
    {
        get => efficiency;
        private set => Set(ref efficiency, value, nameof(RecognitionEfficiency));
    }

    /// <summary>汇总区标题/时长/数量/效率：分身没有运行记录浏览，只在本次运行与累计汇总间切换。</summary>
    public string RecognitionSummaryTitle => cumulativeScope ? "累计汇总" : "本次运行";
    public string RecognitionSummaryRuntime => cumulativeScope ? runtime : runRuntime;
    public int RecognitionSummaryTotalCount => cumulativeScope ? totalCount : runTotalCount;
    public string RecognitionSummaryEfficiency => cumulativeScope ? efficiency : runEfficiency;

    public bool RecognitionRunScopeSelected
    {
        get => !cumulativeScope;
        set
        {
            if (value)
                SetScope(cumulative: false);
        }
    }

    public bool RecognitionCumulativeScopeSelected
    {
        get => cumulativeScope;
        set
        {
            if (value)
                SetScope(cumulative: true);
        }
    }

    /// <summary>分身远程统计不含运行记录浏览：隐藏第三段切换与运行选择框。</summary>
    public bool CanBrowseRecognitionRuns => false;

    public IReadOnlyList<RecognitionCardFilter> RecognitionAllFilters => allFilters;
    public IReadOnlyList<RecognitionCardFilter> RecognitionQualityFilters => qualityFilters;
    public IReadOnlyList<RecognitionCardFilter> RecognitionHabitatFilters => habitatFilters;
    public IReadOnlyList<RecognitionFishCard> RecognitionFishCards => fishCards;
    public UiCommand SelectRecognitionCardFilter { get; }
    public UiCommand OpenShimmerScreenshot { get; }

    public void Update(string newRunRuntime, int newRunTotalCount, string newRuntime, int newTotalCount,
        string newRunEfficiency, string newEfficiency, IReadOnlyList<ChildControlRecognitionFish> newFish)
    {
        RecognitionRunRuntime = newRunRuntime;
        RecognitionRunTotalCount = newRunTotalCount;
        RecognitionRuntime = newRuntime;
        RecognitionTotalCount = newTotalCount;
        RecognitionRunEfficiency = newRunEfficiency;
        RecognitionEfficiency = newEfficiency;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RecognitionSummaryRuntime)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RecognitionSummaryTotalCount)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RecognitionSummaryEfficiency)));
        if (hasReceivedFishSnapshot && FishEqual(fish, newFish))
            return;

        fish = newFish;
        hasReceivedFishSnapshot = true;
        if (!FilterExists(selectedFilterKey))
            selectedFilterKey = WorkbenchViewModel.AllFishFilterKey;
        RefreshRecognitionCardLists();
    }

    private void SetScope(bool cumulative)
    {
        if (cumulativeScope == cumulative)
            return;
        cumulativeScope = cumulative;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RecognitionSummaryTitle)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RecognitionSummaryRuntime)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RecognitionSummaryTotalCount)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RecognitionSummaryEfficiency)));
        RefreshRecognitionCardLists();
    }

    private void RefreshRecognitionCardLists()
    {
        var visibleFish = fish.Where(item =>
                CurrentCount(item) > 0 || CurrentShimmerScreenshotPath(item) is not null)
            .ToArray();
        var total = visibleFish.Sum(CurrentCount);
        allFilters =
        [
            new RecognitionCardFilter(WorkbenchViewModel.AllFishFilterKey, "全部生物", total, false, false,
                selectedFilterKey == WorkbenchViewModel.AllFishFilterKey,
                WorkbenchViewModel.UnknownQualityBrush, WorkbenchViewModel.UnknownQualityBrush, 0, false)
        ];

        var qualities = WorkbenchViewModel.KnownQualities.Concat(visibleFish.Select(item => item.Quality)
                .Where(quality => !WorkbenchViewModel.KnownQualities.Contains(quality, StringComparer.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(quality => quality, StringComparer.CurrentCulture))
            .Distinct(StringComparer.Ordinal);
        qualityFilters = qualities.Select(quality =>
        {
            var count = visibleFish.Where(item => item.Quality == quality).Sum(CurrentCount);
            var brush = WorkbenchViewModel.QualityBrush(quality);
            return new RecognitionCardFilter(QualityFilterKey(quality), WorkbenchViewModel.ShortQuality(quality),
                count, true, false, selectedFilterKey == QualityFilterKey(quality), brush,
                quality == "白色" ? WorkbenchViewModel.WhiteQualityOutlineBrush : brush, 0,
                visibleFish.Any(item => item.Quality == quality && CurrentShimmerScreenshotPath(item) is not null));
        }).ToArray();

        var habitatCounts = visibleFish.SelectMany(item => item.Habitats
                .Select(habitat => (Habitat: habitat, Count: CurrentCount(item),
                    HasShimmer: CurrentShimmerScreenshotPath(item) is not null)))
            .GroupBy(item => item.Habitat, StringComparer.Ordinal)
            .Select(group => new
            {
                Habitat = group.Key,
                Count = group.Sum(item => item.Count),
                HasShimmer = group.Any(item => item.HasShimmer)
            })
            .ToArray();
        var maxHabitatCount = habitatCounts.Select(item => item.Count).DefaultIfEmpty().Max();
        habitatFilters = habitatCounts
            .Select(item => new RecognitionCardFilter(HabitatFilterKey(item.Habitat), item.Habitat,
                item.Count, false, true, selectedFilterKey == HabitatFilterKey(item.Habitat),
                WorkbenchViewModel.UnknownQualityBrush, WorkbenchViewModel.UnknownQualityBrush,
                maxHabitatCount == 0 ? 0 :
                    Math.Max(3, WorkbenchViewModel.HabitatBarMaximumWidth * item.Count / maxHabitatCount),
                item.HasShimmer))
            .OrderBy(item => item.Label == "未收录")
            .ThenByDescending(item => item.Count)
            .ThenBy(item => item.Label, StringComparer.CurrentCulture)
            .ToArray();

        var selectedFish = visibleFish.Where(MatchesSelectedFilter);
        var orderedFish = selectedFilterKey == WorkbenchViewModel.AllFishFilterKey
            ? selectedFish.OrderBy(item => WorkbenchViewModel.QualitySortOrder(item.Quality))
                .ThenByDescending(CurrentCount)
                .ThenBy(item => item.Name, StringComparer.CurrentCulture)
            : selectedFish.OrderByDescending(CurrentCount)
                .ThenBy(item => item.Name, StringComparer.CurrentCulture);
        fishCards = orderedFish.Select(item =>
        {
            var brush = WorkbenchViewModel.QualityBrush(item.Quality);
            return new RecognitionFishCard(item.Name, CurrentCount(item), item.Habitats, item.Quality,
                brush, WorkbenchViewModel.QualityTintBrush(item.Quality),
                WorkbenchViewModel.QualityOutlineBrush(item.Quality),
                WorkbenchViewModel.QualityTitleBrush(item.Quality),
                WorkbenchViewModel.QualityTagBackgroundBrush(item.Quality),
                WorkbenchViewModel.QualityTagTextBrush(item.Quality),
                CurrentShimmerScreenshotPath(item) is not null, CurrentShimmerScreenshotPath(item));
        }).ToArray();

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RecognitionAllFilters)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RecognitionQualityFilters)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RecognitionHabitatFilters)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RecognitionFishCards)));
    }

    private bool FilterExists(string filterKey) =>
        filterKey == WorkbenchViewModel.AllFishFilterKey ||
        fish.Any(item => filterKey == QualityFilterKey(item.Quality) ||
            item.Habitats.Any(habitat => filterKey == HabitatFilterKey(habitat)));

    private bool MatchesSelectedFilter(ChildControlRecognitionFish item) =>
        selectedFilterKey == WorkbenchViewModel.AllFishFilterKey ||
        selectedFilterKey == QualityFilterKey(item.Quality) ||
        item.Habitats.Any(habitat => selectedFilterKey == HabitatFilterKey(habitat));

    private int CurrentCount(ChildControlRecognitionFish item) =>
        cumulativeScope ? item.TotalCount : item.RunCount;

    private string? CurrentShimmerScreenshotPath(ChildControlRecognitionFish item) =>
        cumulativeScope ? item.TotalShimmerScreenshotPath : item.RunShimmerScreenshotPath;

    private static string QualityFilterKey(string quality) => $"quality:{quality}";
    private static string HabitatFilterKey(string habitat) => $"habitat:{habitat}";

    private void OpenRecognitionShimmerScreenshot(object? parameter)
    {
        if (parameter is not string fishName ||
            fish.FirstOrDefault(item => item.Name == fishName) is not { } fishItem ||
            CurrentShimmerScreenshotPath(fishItem) is not { } relativePath)
            return;

        try
        {
            var root = Path.TrimEndingDirectorySeparator(childDataDirectory);
            var prefix = root + Path.DirectorySeparatorChar;
            var fullPath = Path.GetFullPath(relativePath, root);
            if (!fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("分身焕彩截图路径不在分身数据目录中。");
            if (!File.Exists(fullPath))
                throw new FileNotFoundException("分身焕彩截图不存在。", fullPath);

            Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error)
        {
            var message = $"无法打开分身焕彩截图：{error.Message}";
            if (Application.Current?.MainWindow is { } owner)
                MessageBox.Show(owner, message, "焕彩截图", MessageBoxButton.OK, MessageBoxImage.Error);
            else
                MessageBox.Show(message, "焕彩截图", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static bool FishEqual(
        IReadOnlyList<ChildControlRecognitionFish> current,
        IReadOnlyList<ChildControlRecognitionFish> updated) =>
        current.Count == updated.Count && current.Zip(updated).All(pair =>
            pair.First.Name == pair.Second.Name &&
            pair.First.RunCount == pair.Second.RunCount &&
            pair.First.TotalCount == pair.Second.TotalCount &&
            pair.First.Quality == pair.Second.Quality &&
            pair.First.RunShimmerScreenshotPath == pair.Second.RunShimmerScreenshotPath &&
            pair.First.TotalShimmerScreenshotPath == pair.Second.TotalShimmerScreenshotPath &&
            pair.First.Habitats.SequenceEqual(pair.Second.Habitats, StringComparer.Ordinal));

    private void Set<T>(ref T field, T value, string name)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
