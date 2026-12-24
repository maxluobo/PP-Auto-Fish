using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Windows.Inference;
using XXB.Windows.Input;
using XXB.Windows.Ocr;

namespace XXB.Desktop.Session;

internal sealed record StaminaScanTiming(
    TimeSpan MonitoringInterval,
    TimeSpan ScanWindow,
    TimeSpan ScanInterval,
    TimeSpan RefillKeyDuration)
{
    internal TimeSpan RefillPostKeyDelay { get; init; } = TimeSpan.FromMilliseconds(1000);

    internal static StaminaScanTiming Default { get; } = new(
        TimeSpan.FromSeconds(3),
        TimeSpan.FromSeconds(1),
        TimeSpan.FromMilliseconds(100),
        TimeSpan.FromMilliseconds(80));
}

internal sealed class StaminaScanWorker : IDisposable
{
    private const int DetectionHitThreshold = 2;
    private const int DetectionHitPercent = 50;
    private static readonly TimeSpan RecoveryFrameInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan CancelEatingSearchInterval = TimeSpan.FromSeconds(10);
    private static readonly WindowRegion CancelEatingSearchRegion = new(1360, 535, 90, 70);

    private readonly record struct RecoveryRequest(
        long AfterSequence,
        TaskCompletionSource<bool> Completion);

    private readonly CancellationTokenSource shutdown = new();
    private readonly Func<CapturedFrame?> latestFrame;
    private readonly Func<StaminaVisionOptions> getOptions;
    private readonly Func<bool> isSafeMode;
    private readonly InputActionGate? inputGate;
    private readonly Func<CapturedFrame, bool, bool> refill;
    private readonly Func<CapturedFrame, StaminaVisionOptions, bool> detectStamina;
    private readonly Action<bool>? onDetected;
    private readonly Action<Exception>? onError;
    private readonly StaminaScanTiming timing;
    private readonly bool onDemand;
    private readonly FishingInput input = new();
    private readonly FishingImageSearch? cancelEatingSearch;
    private readonly object requestGate = new();
    private readonly ConcurrentQueue<RecoveryRequest> requests = new();
    private readonly AutoResetEvent requestAvailable = new(false);
    private readonly Thread thread;
    private HsvOcr? staminaOcr;
    private long lastCancelEatingSearchAt;
    private int depleted;
    private int disposed;

    /// <summary>最近一次周期扫描是否判定体力耗尽（供钓鱼循环在耗尽期间停手，不要反复按左键空抛）。</summary>
    public bool Depleted => Volatile.Read(ref depleted) != 0;

    internal StaminaScanWorker(
        Func<CapturedFrame?> latestFrame,
        Func<StaminaVisionOptions> getOptions,
        Func<bool> isSafeMode,
        Func<CapturedFrame, bool, bool>? refill = null,
        Func<CapturedFrame, StaminaVisionOptions, bool>? detectStamina = null,
        Action<bool>? onDetected = null,
        Action<Exception>? onError = null,
        StaminaScanTiming? timing = null,
        bool onDemand = false,
        InputActionGate? inputGate = null)
    {
        this.latestFrame = latestFrame ?? throw new ArgumentNullException(nameof(latestFrame));
        this.getOptions = getOptions ?? throw new ArgumentNullException(nameof(getOptions));
        this.isSafeMode = isSafeMode ?? throw new ArgumentNullException(nameof(isSafeMode));
        this.inputGate = inputGate;
        this.detectStamina = detectStamina ?? DetectStamina;
        this.onDetected = onDetected;
        this.onError = onError;
        this.timing = timing ?? StaminaScanTiming.Default;
        this.onDemand = onDemand;
        ValidateTiming(this.timing);
        this.refill = refill ?? RefillStamina;
        if (!onDemand)
        {
            try
            {
                var templatePath = Path.Combine(AppContext.BaseDirectory,
                    "assets", "templates", "cancel_eating.png");
                cancelEatingSearch = new FishingImageSearch(
                    File.ReadAllBytes(templatePath), new ImageSearchOptions());
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                OpenCvSharp.OpenCvSharpException)
            {
                ReportError(error);
            }
        }

        thread = new Thread(WorkLoop)
        {
            IsBackground = true,
            Name = "XXB stamina monitoring"
        };
        thread.Start();
    }

    internal bool IsThreadAlive => thread.IsAlive;

    public void Dispose()
    {
        var stopWorker = false;
        lock (requestGate)
        {
            if (disposed == 0)
            {
                disposed = 1;
                shutdown.Cancel();
                requestAvailable.Set();
                stopWorker = true;
            }
        }

        thread.Join();
        if (stopWorker)
        {
            cancelEatingSearch?.Dispose();
            shutdown.Dispose();
            requestAvailable.Dispose();
        }
    }

    internal Task WaitForRecoveryAsync(CancellationToken cancellationToken)
    {
        if (!onDemand)
            return Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var afterSequence = latestFrame()?.Sequence ?? -1;
        lock (requestGate)
        {
            if (disposed != 0 || shutdown.IsCancellationRequested)
                return Task.FromCanceled(new CancellationToken(true));
            requests.Enqueue(new RecoveryRequest(afterSequence, completion));
            requestAvailable.Set();
        }

        return completion.Task.WaitAsync(cancellationToken);
    }

    private static void ValidateTiming(StaminaScanTiming value)
    {
        if (value.MonitoringInterval <= TimeSpan.Zero ||
            value.ScanWindow <= TimeSpan.Zero ||
            value.ScanInterval <= TimeSpan.Zero ||
            value.RefillKeyDuration < TimeSpan.Zero ||
            value.RefillPostKeyDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(value));
    }

    private void WorkLoop()
    {
        try
        {
            if (onDemand)
            {
                WorkOnDemandLoop();
                return;
            }

            WorkPeriodicLoop();
        }
        finally
        {
            staminaOcr?.Dispose();
            input.ReleaseStamina();
            while (requests.TryDequeue(out var request))
                request.Completion.TrySetCanceled();
        }
    }

    private bool DetectStamina(CapturedFrame frame, StaminaVisionOptions options)
    {
        staminaOcr ??= new HsvOcr(Path.Combine(AppContext.BaseDirectory, "assets", "ocr"));
        var results = staminaOcr.Recognize(frame, options.Region, StaminaDepletionRules.FishingHsvOptions);
        return StaminaDepletionRules.IsFishingDepleted(results);
    }

    private void WorkPeriodicLoop()
    {
        while (!shutdown.IsCancellationRequested)
        {
            var cycleStarted = Stopwatch.GetTimestamp();
            try
            {
                CheckCancelEatingPrompt();
                var scanHit = Scan(getOptions());
                Volatile.Write(ref depleted, scanHit is not null ? 1 : 0);
                if (scanHit is not null && !shutdown.IsCancellationRequested &&
                    RefillFor(scanHit))
                {
                    cycleStarted = Stopwatch.GetTimestamp();
                }
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error)
            {
                ReportError(error);
            }

            if (WaitForNextPeriodicCycle(cycleStarted))
                break;
        }
    }

    private bool WaitForNextPeriodicCycle(long cycleStarted)
    {
        while (!shutdown.IsCancellationRequested)
        {
            var remaining = timing.MonitoringInterval - Stopwatch.GetElapsedTime(cycleStarted);
            if (remaining <= TimeSpan.Zero)
                return false;

            var untilCancelEatingSearch = cancelEatingSearch is null || lastCancelEatingSearchAt == 0
                ? remaining
                : CancelEatingSearchInterval -
                  Stopwatch.GetElapsedTime(lastCancelEatingSearchAt, Stopwatch.GetTimestamp());
            if (untilCancelEatingSearch <= TimeSpan.Zero)
            {
                CheckCancelEatingPrompt();
                continue;
            }

            var wait = untilCancelEatingSearch < remaining ? untilCancelEatingSearch : remaining;
            if (shutdown.Token.WaitHandle.WaitOne(wait))
                return true;
            if (wait < remaining)
                CheckCancelEatingPrompt();
        }

        return true;
    }

    private void CheckCancelEatingPrompt()
    {
        if (cancelEatingSearch is null)
            return;

        var now = Stopwatch.GetTimestamp();
        if (lastCancelEatingSearchAt != 0 &&
            Stopwatch.GetElapsedTime(lastCancelEatingSearchAt, now) < CancelEatingSearchInterval)
            return;

        lastCancelEatingSearchAt = now;
        if (latestFrame() is not { } frame)
            return;

        using var image = FishingVision.NativeImage(frame);
        if (cancelEatingSearch.Find(image, CancelEatingSearchRegion, frame, shutdown.Token) is not null)
        {
            if (inputGate is null)
                input.ClickReferencePoint(frame, 1367, 650, isSafeMode());
            else
                inputGate.TryRun(() => input.ClickReferencePoint(frame, 1367, 650, isSafeMode()));
        }
    }

    private void WorkOnDemandLoop()
    {
        WaitHandle[] waitHandles = [shutdown.Token.WaitHandle, requestAvailable];
        while (WaitHandle.WaitAny(waitHandles) == 1)
        {
            while (!shutdown.IsCancellationRequested && requests.TryDequeue(out var request))
            {
                try
                {
                    MonitorAfterChop(request.AfterSequence);
                    request.Completion.TrySetResult(true);
                }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
                {
                    request.Completion.TrySetCanceled();
                    return;
                }
                catch (Exception error)
                {
                    request.Completion.TrySetException(error);
                    ReportError(error);
                }
            }
        }
    }

    private void MonitorAfterChop(long afterSequence)
    {
        var options = getOptions();
        if (ScanAfterChop(options, afterSequence) is not { } exhausted)
            return;

        RefillFor(exhausted);
        var lastRefillAt = Stopwatch.GetTimestamp();
        var lastSequence = exhausted.Sequence;
        var healthyFrames = 0;

        while (!shutdown.IsCancellationRequested)
        {
            if (latestFrame() is { } frame && frame.Sequence != lastSequence)
            {
                lastSequence = frame.Sequence;
                if (frame.Window == exhausted.Window && frame.ProcessId == exhausted.ProcessId)
                {
                    if (detectStamina(frame, options))
                    {
                        healthyFrames = 0;
                        if (Stopwatch.GetElapsedTime(lastRefillAt) >= timing.MonitoringInterval)
                        {
                            RefillFor(frame);
                            lastRefillAt = Stopwatch.GetTimestamp();
                        }
                    }
                    else if (++healthyFrames >= DetectionHitThreshold)
                    {
                        return;
                    }
                }
                else
                {
                    healthyFrames = 0;
                }
            }

            if (shutdown.Token.WaitHandle.WaitOne(RecoveryFrameInterval))
                shutdown.Token.ThrowIfCancellationRequested();
        }

        shutdown.Token.ThrowIfCancellationRequested();
    }

    private bool RefillFor(CapturedFrame hit)
    {
        var current = latestFrame();
        if (current is not { } frame || frame.Window != hit.Window || frame.ProcessId != hit.ProcessId)
            return false;

        var sent = refill(frame, isSafeMode());
        onDetected?.Invoke(sent);
        return sent;
    }

    private CapturedFrame? ScanAfterChop(StaminaVisionOptions options, long afterSequence)
    {
        var lastSequence = afterSequence;
        var window = nint.Zero;
        uint processId = 0;
        var exhaustedFrames = 0;
        var healthyFrames = 0;

        while (!shutdown.IsCancellationRequested)
        {
            shutdown.Token.ThrowIfCancellationRequested();
            if (latestFrame() is { } frame && frame.Window != nint.Zero && frame.ProcessId != 0)
            {
                if (frame.Window != window || frame.ProcessId != processId)
                {
                    window = frame.Window;
                    processId = frame.ProcessId;
                    lastSequence = afterSequence;
                    exhaustedFrames = 0;
                    healthyFrames = 0;
                }

                if (frame.Sequence > lastSequence)
                {
                    lastSequence = frame.Sequence;
                    if (detectStamina(frame, options))
                    {
                        healthyFrames = 0;
                        if (++exhaustedFrames >= DetectionHitThreshold)
                            return frame;
                    }
                    else
                    {
                        exhaustedFrames = 0;
                        if (++healthyFrames >= DetectionHitThreshold)
                            return null;
                    }
                }
            }

            if (shutdown.Token.WaitHandle.WaitOne(RecoveryFrameInterval))
                shutdown.Token.ThrowIfCancellationRequested();
        }

        shutdown.Token.ThrowIfCancellationRequested();
        return null;
    }

    private CapturedFrame? Scan(StaminaVisionOptions options)
    {
        var started = Stopwatch.GetTimestamp();
        var lastSequence = -1L;
        var window = nint.Zero;
        uint processId = 0;
        var hits = 0;
        var samples = 0;
        CapturedFrame? lastHit = null;

        while (Stopwatch.GetElapsedTime(started) < timing.ScanWindow)
        {
            shutdown.Token.ThrowIfCancellationRequested();
            if (latestFrame() is { } frame && frame.Window != nint.Zero && frame.ProcessId != 0)
            {
                if (frame.Window != window || frame.ProcessId != processId)
                {
                    window = frame.Window;
                    processId = frame.ProcessId;
                    lastSequence = -1;
                    hits = 0;
                    samples = 0;
                    lastHit = null;
                }

                if (frame.Sequence != lastSequence)
                {
                    lastSequence = frame.Sequence;
                    samples++;
                    if (detectStamina(frame, options))
                    {
                        hits++;
                        lastHit = frame;
                    }
                }
            }

            if (shutdown.Token.WaitHandle.WaitOne(timing.ScanInterval))
                shutdown.Token.ThrowIfCancellationRequested();
        }

        return samples > 0 && hits * 100 >= samples * DetectionHitPercent ? lastHit : null;
    }

    private bool RefillStamina(CapturedFrame frame, bool safeMode)
    {
        bool completed;

        bool PressAndRelease()
        {
            if (!input.PressStamina(frame, safeMode))
                return false;
            try
            {
                return !shutdown.Token.WaitHandle.WaitOne(timing.RefillKeyDuration);
            }
            finally
            {
                input.ReleaseStamina();
            }
        }

        if (inputGate is null)
            completed = PressAndRelease();
        else if (!inputGate.TryRun(PressAndRelease, out completed))
            return false;
        if (!completed)
            return false;

        return !shutdown.Token.WaitHandle.WaitOne(timing.RefillPostKeyDelay);
    }

    private void ReportError(Exception error)
    {
        try { onError?.Invoke(error); }
        catch { }
    }
}
