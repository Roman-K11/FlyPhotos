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
        _executionStateBlock = new ExecutionStateBlock();

        _currentInterval = TimeSpan.FromSeconds(AppConfig.Settings.SlideshowDelaySeconds);
        _tickStartUtc = DateTime.UtcNow;
        _slideTimer.Interval = _currentInterval;
        _slideTimer.Start();

        SetState(SlideshowState.Playing);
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
            // nothing to restart — but Resume() reuses _currentInterval, which Pause() froze
            // to the remaining time at the moment of pause. Without this, the newly navigated
            // photo would only show that leftover remnant. Give it a full delay on resume.
            //
            // We deliberately do not run the WaitForAnimationEnd formula here: the animation
            // on the new photo has not started (PauseAnimations left HasStarted = false), the
            // crossfade may still be in flight, and Resume() may race with GetCurrentAnimationState().
            // A full delay is predictable and matches the user's expectation that resume begins
            // the new slide from scratch.
            _currentInterval = TimeSpan.FromSeconds(AppConfig.Settings.SlideshowDelaySeconds);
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
        var interval = delay;

        if (AppConfig.Settings.WaitForAnimationEnd)
        {
            var state = await _canvasController.GetCurrentAnimationState();
            if (_disposed || _state != SlideshowState.Playing) return;
            if (state.HasValue)
                interval = ComputeIntervalFromState(state.Value, delay);
        }

        if (_disposed || _state != SlideshowState.Playing) return;

        _currentInterval = interval;
        _tickStartUtc = DateTime.UtcNow;
        _slideTimer.Interval = _currentInterval;
        _slideTimer.Start();
    }

    private async void OnSlideTimerTick(DispatcherQueueTimer sender, object args)
    {
        _slideTimer.Stop();

        if (_disposed || _state != SlideshowState.Playing) return;

        try
        {
            var delay = TimeSpan.FromSeconds(AppConfig.Settings.SlideshowDelaySeconds);
            TimeSpan nextInterval = delay;

            if (AppConfig.Settings.WaitForAnimationEnd)
            {
                var state = await _canvasController.GetCurrentAnimationState();

                if (_disposed || _state != SlideshowState.Playing) return;

                if (state.HasValue)
                    nextInterval = ComputeIntervalFromState(state.Value, delay);
            }

            if (_disposed || _state != SlideshowState.Playing) return;

            await _photoController.Fly(NavDirection.Next, wrapAround: true);

            if (_state == SlideshowState.Playing)
            {
                _currentInterval = nextInterval;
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
    private static TimeSpan ComputeIntervalFromState(CurrentAnimationState state, TimeSpan delay)
    {
        var duration = state.Duration;
        if (duration <= TimeSpan.Zero || duration > Constants.SlideshowAnimationHardCap)
            return delay;

        long totalTicks = delay.Ticks;
        long durationTicks = duration.Ticks;

        long baseCycles = totalTicks / durationTicks;
        long delayRemainTicks = totalTicks - baseCycles * durationTicks;
        long thresholdTicks = (long)(durationTicks * Constants.SlideshowAnimationCycleThresholdRatio);

        long finalCycles = delayRemainTicks >= thresholdTicks
            ? baseCycles + 1
            : Math.Max(1, baseCycles);

        var tActual = TimeSpan.FromTicks(finalCycles * durationTicks);
        return tActual + TimeSpan.FromMilliseconds(Constants.SlideshowCrossfadeDurationMs);
    }
}