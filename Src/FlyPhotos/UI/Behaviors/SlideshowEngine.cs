#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using FlyPhotos.Core;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.Controllers;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Infra.Interop;
using Microsoft.UI.Dispatching;
using NLog;

namespace FlyPhotos.UI.Behaviors;

/// <summary>
/// State machine for slideshow mode. Manages the timer, pause/resume, and coordinates
/// with the photo controller for navigation.
///
/// Timing model:
///   - WaitForAnimationEnd = false: one-shot timer at <c>delay</c> per slide.
///   - WaitForAnimationEnd = true: full animation cycles that fit into <c>delay</c> are
///     played before advancing (formula below). HardCap = 60s; animations longer than the
///     cap are treated as static. Crossfades and static photos also behave like static.
///
/// Pause: freezes the countdown. Resume continues from the saved remaining time, clamped
/// to SlideshowMinResumeIntervalSeconds. Animations freeze with the slideshow.
///
/// Formula for WaitForAnimationEnd = true (CrossfadeAnimator restarts on resume, so the
/// interval to the next slide = T_actual + crossfade):
///   baseCycles     = floor(delay / duration)
///   delayRemain    = delay − baseCycles × duration
///   threshold      = P × duration  (P = SlideshowAnimationCycleThresholdRatio)
///   finalCycles    = delayRemain >= threshold ? baseCycles + 1 : max(1, baseCycles)
///   T_actual       = finalCycles × duration
///   nextInterval   = T_actual + crossfade
/// </summary>
internal sealed class SlideshowEngine : IDisposable
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    public enum SlideshowState
    {
        Stopped,
        Playing,
        Paused
    }

    private readonly DispatcherQueue _uiQueue;
    private readonly DispatcherQueueTimer _slideTimer;
    private readonly PhotoDisplayController _photoController;
    private readonly ICanvasController _canvasController;
    private readonly Action<SlideshowState>? _stateChangedCallback;

    private ExecutionStateBlock? _executionStateBlock;
    private SlideshowState _state = SlideshowState.Stopped;
    private CancellationTokenSource? _tickCts;
    private DateTime _tickStartUtc;
    private TimeSpan _currentInterval = TimeSpan.Zero;
    private bool _disposed;

    public SlideshowState State => _state;
    public bool IsActive => _state != SlideshowState.Stopped;
    public bool IsPlaying => _state == SlideshowState.Playing;

    public SlideshowEngine(
        DispatcherQueue uiQueue,
        PhotoDisplayController photoController,
        ICanvasController canvasController,
        Action<SlideshowState>? stateChangedCallback = null)
    {
        _uiQueue = uiQueue ?? throw new ArgumentNullException(nameof(uiQueue));
        _photoController = photoController ?? throw new ArgumentNullException(nameof(photoController));
        _canvasController = canvasController ?? throw new ArgumentNullException(nameof(canvasController));
        _stateChangedCallback = stateChangedCallback;

        _slideTimer = _uiQueue.CreateTimer();
        _slideTimer.IsRepeating = false;
        _slideTimer.Tick += OnSlideTimerTick;
    }

    public void Start()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SlideshowEngine));
        if (IsActive) throw new InvalidOperationException("Slideshow is already active.");

        Logger.Info("Starting slideshow");
        Logger.Info($"[Slideshow] Start: delay={AppConfig.Settings.SlideshowDelaySeconds}s, WaitForAnimationEnd={AppConfig.Settings.WaitForAnimationEnd}");
        _executionStateBlock = new ExecutionStateBlock();

        // Defer the first timer until the incoming renderer is known: static photos get
        // delay + crossfade (their clean show time equals delay), animations follow the
        // existing WaitForAnimationEnd / SubtractCrossfade paths. This unifies the initial
        // interval with the one used after every subsequent Fly (OnSlideTimerTick).
        SetState(SlideshowState.Playing);
        _ = RecomputeStartIntervalAsync();
    }

    private async Task RecomputeStartIntervalAsync()
    {
        await Task.Delay(100);
        if (_disposed || _state != SlideshowState.Playing) return;

        var delay = TimeSpan.FromSeconds(AppConfig.Settings.SlideshowDelaySeconds);
        var interval = await ComputeCurrentIntervalAsync(delay);
        if (_disposed || _state != SlideshowState.Playing) return;

        _currentInterval = interval;
        _tickStartUtc = DateTime.UtcNow;
        _slideTimer.Interval = _currentInterval;
        _slideTimer.Start();
    }

    public void Pause()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SlideshowEngine));
        if (_state != SlideshowState.Playing)
            throw new InvalidOperationException("Slideshow is not playing.");

        Logger.Info("Pausing slideshow");
        _tickCts?.Cancel();

        // Freeze the countdown at the moment of pause so Resume() continues from here
        // instead of restarting delay from zero. Minimum prevents an instant slide if
        // the user paused right before the tick.
        var elapsedSinceTick = DateTime.UtcNow - _tickStartUtc;
        var remaining = _currentInterval - elapsedSinceTick;
        var min = TimeSpan.FromSeconds(Constants.SlideshowMinResumeIntervalSeconds);
        _currentInterval = remaining < min ? min : remaining;

        _slideTimer.Stop();
        _canvasController.PauseAnimations();
        SetState(SlideshowState.Paused);
    }

    public void Resume()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SlideshowEngine));
        if (_state != SlideshowState.Paused)
            throw new InvalidOperationException("Slideshow is not paused.");

        Logger.Info("Resuming slideshow");
        _tickCts?.Cancel();
        _canvasController.ResumeAnimations();
        _tickStartUtc = DateTime.UtcNow;
        _slideTimer.Interval = _currentInterval;
        _slideTimer.Start();
        SetState(SlideshowState.Playing);
    }

    public void Stop()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SlideshowEngine));
        if (!IsActive) return;

        Logger.Info("Stopping slideshow");
        _tickCts?.Cancel();
        _tickCts?.Dispose();
        _tickCts = null;
        _slideTimer.Stop();
        _canvasController.ResumeAnimations();

        _executionStateBlock?.Dispose();
        _executionStateBlock = null;

        SetState(SlideshowState.Stopped);
    }

    public void ResetTimer()
    {
        if (_disposed) return;

        if (_state == SlideshowState.Playing)
        {
            _ = ResetTimerAsync();
        }
        else if (_state == SlideshowState.Paused)
        {
            // Manual navigation during pause. The slide timer is not running, so there is
            // nothing to restart — but Resume() reads _currentInterval, which Pause() froze
            // to the remaining time at the moment of pause. Without updating it, the newly
            // navigated photo would only show that leftover remnant.
            var delay = TimeSpan.FromSeconds(AppConfig.Settings.SlideshowDelaySeconds);
            _currentInterval = delay; // safe default while the state query is in flight

            if (AppConfig.Settings.WaitForAnimationEnd)
                _ = ResetPausedIntervalAsync();
        }
    }

    private async Task ResetTimerAsync()
    {
        _tickCts?.Cancel();
        _slideTimer.Stop();

        var cts = new CancellationTokenSource();
        _tickCts = cts;

        // After manual navigation, the crossfade is still in flight and the incoming
        // animation has not started yet. Wait for it to settle so the state we query
        // below describes the photo that is actually on screen, not the outgoing one.
        var waitMs = AppConfig.Settings.EnableCrossfadeTransitions
            ? Constants.SlideshowCrossfadeDurationMs + 100
            : 150;
        try
        {
            await Task.Delay(waitMs, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (_disposed || _state != SlideshowState.Playing) return;

        var delay = TimeSpan.FromSeconds(AppConfig.Settings.SlideshowDelaySeconds);
        var interval = await ComputeCurrentIntervalAsync(delay);

        if (_disposed || _state != SlideshowState.Playing) return;

        _currentInterval = interval;
        _tickStartUtc = DateTime.UtcNow;
        _slideTimer.Interval = _currentInterval;
        _slideTimer.Start();
    }

    private async Task ResetPausedIntervalAsync()
    {
        _tickCts?.Cancel();
        _tickCts?.Dispose();
        var cts = new CancellationTokenSource();
        _tickCts = cts;

        // Wait for the crossfade to settle: GetCurrentAnimationState() returns null while
        // a crossfade is in flight, and the incoming renderer isn't visible until it finishes.
        var waitMs = AppConfig.Settings.EnableCrossfadeTransitions
            ? Constants.SlideshowCrossfadeDurationMs + 100
            : 150;
        try { await Task.Delay(waitMs, cts.Token); }
        catch (OperationCanceledException) { return; }

        if (_disposed || _state != SlideshowState.Paused) return;

        var delay = TimeSpan.FromSeconds(AppConfig.Settings.SlideshowDelaySeconds);
        var state = await _canvasController.GetCurrentAnimationState();

        if (_disposed || _state != SlideshowState.Paused) return;

        // No crossfade suffix: the crossfade already completed during the pause, so on
        // Resume() the incoming animation starts from frame 0 at the same instant as the
        // timer. The timer interval must therefore be tActual, not tActual + crossfade.
        _currentInterval = state.HasValue
            ? ComputeIntervalFromState(state.Value, delay, includeCrossfade: false)
            : delay;
    }

    private async void OnSlideTimerTick(DispatcherQueueTimer sender, object args)
    {
        _slideTimer.Stop();
        if (_disposed || _state != SlideshowState.Playing) return;

        try
        {
            var delay = TimeSpan.FromSeconds(AppConfig.Settings.SlideshowDelaySeconds);

            // Advance FIRST so the next photo becomes the incoming renderer.
            await _photoController.Fly(NavDirection.Next, wrapAround: true);
            if (_disposed || _state != SlideshowState.Playing) return;

            // Compute interval for the INCOMING photo, using its own duration and elapsed = 0
            // (the incoming animation starts fresh after crossfade). Static photos get
            // delay + crossfade so their clean show time — excluding the fade — equals delay.
            var interval = await ComputeCurrentIntervalAsync(delay);
            if (_disposed || _state != SlideshowState.Playing) return;

            if (_state == SlideshowState.Playing)
            {
                _currentInterval = interval;
                _tickStartUtc = DateTime.UtcNow;
                _slideTimer.Interval = _currentInterval;
                _slideTimer.Start();
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Error advancing slideshow");
            Stop();
        }
    }

    /// <summary>
    /// Adds the crossfade duration to <paramref name="interval"/>. Used for static slides:
    /// their clean show time must equal the configured delay regardless of the fade, so
    /// the wall-clock interval becomes delay + crossfade. When crossfade is disabled the
    /// delay is used verbatim.
    /// </summary>
    private static TimeSpan AddCrossfade(TimeSpan interval)
    {
        if (!AppConfig.Settings.EnableCrossfadeTransitions) return interval;
        return interval + TimeSpan.FromMilliseconds(Constants.SlideshowCrossfadeDurationMs);
    }

    /// <summary>
    /// Computes the interval to the next slide for the incoming renderer. Static photos
    /// (no animation duration exposed by the animator) get delay + crossfade; animations
    /// follow WaitForAnimationEnd when it is enabled, or SubtractCrossfade otherwise.
    /// </summary>
    private async Task<TimeSpan> ComputeCurrentIntervalAsync(TimeSpan delay)
    {
        var duration = await _canvasController.GetIncomingAnimationDuration();
        if (!duration.HasValue)
            return AddCrossfade(delay);

        if (!AppConfig.Settings.WaitForAnimationEnd)
        {
            // Freeze mode + WFAE=false: extend by crossfade so the incoming gets the
            // full `delay` of pure playtime, matching static behavior. Without freeze,
            // the incoming plays throughout the fade, so subtract crossfade instead.
            return AppConfig.Settings.FreezeAnimationsDuringCrossfade
                ? AddCrossfade(delay)
                : SubtractCrossfade(delay);
        }

        var freshState = new CurrentAnimationState(duration.Value, TimeSpan.Zero, true);
        return ComputeIntervalFromState(freshState, delay);
    }
    private void SetState(SlideshowState newState)
    {
        _state = newState;
        _stateChangedCallback?.Invoke(newState);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _tickCts?.Cancel();
        _tickCts?.Dispose();
        _tickCts = null;
        _slideTimer.Stop();
        _slideTimer.Tick -= OnSlideTimerTick;
        _executionStateBlock?.Dispose();
    }
        /// <summary>
    /// Subtracts the crossfade duration from <paramref name="interval"/> so the
    /// outgoing animation ends exactly when the crossfade completes. Used when
    /// WaitForAnimationEnd is disabled: the slide should switch every
    /// (delay - crossfade) seconds, because the incoming renderer is fully
    /// visible only after the fade ends.
    /// </summary>
    private static TimeSpan SubtractCrossfade(TimeSpan interval)
    {
        if (!AppConfig.Settings.EnableCrossfadeTransitions) return interval;
        var result = interval - TimeSpan.FromMilliseconds(Constants.SlideshowCrossfadeDurationMs);
        return result < TimeSpan.Zero ? TimeSpan.Zero : result;
    }
    private static TimeSpan ComputeIntervalFromState(CurrentAnimationState state, TimeSpan delay, bool includeCrossfade = true)
    {
        var duration = state.Duration;
        if (duration <= TimeSpan.Zero || duration > Constants.SlideshowAnimationHardCap)
            return delay;

        // How much time is left until the end of the CURRENT cycle.
        var elapsedInCycle = TimeSpan.FromTicks(state.Elapsed.Ticks % duration.Ticks);
        var untilNextCycleEnd = duration - elapsedInCycle;

        // Subtract the current cycle time from the delay.
        var remainingDelay = delay - untilNextCycleEnd;
        if (remainingDelay < TimeSpan.Zero) remainingDelay = TimeSpan.Zero;

        long remainingDelayTicks = remainingDelay.Ticks;
        long durationTicks = duration.Ticks;
        long baseCycles = remainingDelayTicks / durationTicks;
        long remainTicks = remainingDelayTicks - baseCycles * durationTicks;
        long thresholdTicks = (long)(durationTicks * Constants.SlideshowAnimationCycleThresholdRatio);

        long extraCycles = remainTicks >= thresholdTicks ? baseCycles + 1 : baseCycles;

        var tActual = untilNextCycleEnd + TimeSpan.FromTicks(extraCycles * durationTicks);

        var finalInterval = tActual;
        if (includeCrossfade && AppConfig.Settings.EnableCrossfadeTransitions)
        {
            if (AppConfig.Settings.FreezeAnimationsDuringCrossfade)
            {
                // Freeze mode: crossfade starts at the cycle boundary, so it is added
                // on top; the incoming animation starts playing when the fade ends and
                // gets the full tActual of pure playtime before the next transition.
                finalInterval = tActual + TimeSpan.FromMilliseconds(Constants.SlideshowCrossfadeDurationMs);
            }
            else
            {
                // Midpoint switch: crossfade starts half a duration before the cycle
                // boundary, so the outgoing pauses exactly on its last frame at the
                // fade midpoint.
                finalInterval = tActual - TimeSpan.FromMilliseconds(Constants.SlideshowCrossfadeDurationMs / 2);
            }
            if (finalInterval < TimeSpan.Zero) finalInterval = TimeSpan.Zero;
        }
        Logger.Info($"[Slideshow] Compute: duration={duration.TotalSeconds:F3}s, elapsed={state.Elapsed.TotalSeconds:F3}s, untilEnd={untilNextCycleEnd.TotalSeconds:F3}s, extraCycles={extraCycles}, tActual={tActual.TotalSeconds:F3}s, finalInterval={finalInterval.TotalSeconds:F3}s");
        return finalInterval;
    }
}