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
    private readonly Action<SlideshowState>? _stateChangedCallback;

    private ExecutionStateBlock? _executionStateBlock;
    private SlideshowState _state = SlideshowState.Stopped;
    private bool _disposed;

    public SlideshowState State => _state;
    public bool IsActive => _state != SlideshowState.Stopped;
    public bool IsPlaying => _state == SlideshowState.Playing;

    public SlideshowEngine(
        DispatcherQueue uiQueue,
        PhotoDisplayController photoController,
        Action<SlideshowState>? stateChangedCallback = null)
    {
        _uiQueue = uiQueue ?? throw new ArgumentNullException(nameof(uiQueue));
        _photoController = photoController ?? throw new ArgumentNullException(nameof(photoController));
        _stateChangedCallback = stateChangedCallback;

        _slideTimer = _uiQueue.CreateTimer();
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
        _slideTimer.Stop();
        SetState(SlideshowState.Paused);
    }

    public void Resume()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SlideshowEngine));
        if (_state != SlideshowState.Paused)
            throw new InvalidOperationException("Slideshow is not paused.");

        Logger.Info("Resuming slideshow");
        _slideTimer.Start();
        SetState(SlideshowState.Playing);
    }

    public void Stop()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SlideshowEngine));
        if (!IsActive) return;

        Logger.Info("Stopping slideshow");
        _slideTimer.Stop();

        _executionStateBlock?.Dispose();
        _executionStateBlock = null;

        SetState(SlideshowState.Stopped);
    }

    public void ResetTimer()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SlideshowEngine));
        if (_state != SlideshowState.Playing) return;

        _slideTimer.Stop();
        _slideTimer.Start();
    }

    private async void OnSlideTimerTick(DispatcherQueueTimer sender, object args)
    {
        if (_disposed || _state != SlideshowState.Playing) return;

        try
        {
            // Switch to the next photo with looping.
            // The HQ version will load and display automatically via the existing OnHqReady mechanism.
            await _photoController.Fly(NavDirection.Next, wrapAround: true);

            // Restart the timer for the next slide.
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

        _slideTimer.Stop();
        _slideTimer.Tick -= OnSlideTimerTick;
        _executionStateBlock?.Dispose();
    }
}