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
/// State machine for slideshow mode. Manages the timer, pause/resume logic,
/// and coordinates with the photo controller for navigation.
///
/// Timing model (WaitForAnimationEnd = true):
///   - On each tick, the engine asks the canvas for the time remaining in the current
///     animation's cycle. If the animation is short enough to fit under the hard cap,
///     that time becomes the wait before the next slide; otherwise the standard delay
///     is used. Static photos and crossfades return null -> standard delay.
///   - The wait is cancellable: Pause/Stop/ResetTimer cancel the current tick so a
///     pending wait does not advance the slideshow afterwards.
///   - The timer is one-shot (IsRepeating = false); OnSlideTimerTick re-arms it after
///     each navigation. Relying on IsRepeating together with Start() in the tick did
///     not reliably reschedule on WinRT, so the explicit re-arm is intentional.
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

        var delaySeconds = AppConfig.Settings.SlideshowDelaySeconds;
        _slideTimer.Interval = TimeSpan.FromSeconds(delaySeconds);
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
        if (_disposed) throw new ObjectDisposedException(nameof(SlideshowEngine));
        if (_state != SlideshowState.Playing) return;

        _tickCts?.Cancel();
        _slideTimer.Stop();
        _slideTimer.Start();
    }

    private async void OnSlideTimerTick(DispatcherQueueTimer sender, object args)
    {
        _slideTimer.Stop();

        if (_disposed || _state != SlideshowState.Playing) return;

        try
        {
            TimeSpan effectiveWait = TimeSpan.Zero;

            if (AppConfig.Settings.WaitForAnimationEnd)
            {
                var toEnd = await _canvasController.GetCurrentAnimationTimeToCycleEnd();

                if (_disposed || _state != SlideshowState.Playing) return;

                if (toEnd.HasValue && toEnd.Value > TimeSpan.Zero &&
                    toEnd.Value <= Constants.SlideshowAnimationHardCap)
                {
                    effectiveWait = toEnd.Value;
                }
            }

            if (effectiveWait > TimeSpan.Zero)
            {
                _tickCts?.Dispose();
                _tickCts = new CancellationTokenSource();
                try
                {
                    await Task.Delay(effectiveWait, _tickCts.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            if (_disposed || _state != SlideshowState.Playing) return;

            await _photoController.Fly(NavDirection.Next, wrapAround: true);

            if (_state == SlideshowState.Playing)
                _slideTimer.Start();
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
}