using System;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation;
using FlyPhotos.Display.Animators;
using FlyPhotos.Display.State;
using FlyPhotos.Infra.Configuration;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.UI.Xaml;
using NLog;

namespace FlyPhotos.Display.ImageRendering;

internal partial class AnimatedImageRenderer : IRenderer
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private readonly CanvasAnimatedControl _canvas;
    private readonly IAnimator _animator;
    private readonly Action _requestInvalidate;
    private readonly Stopwatch _stopwatch = new();
    private readonly SemaphoreSlim _animatorLock = new(1, 1);
    private readonly bool _supportsTransparency;
    private CanvasImageBrush _checkeredBrush;
    public CanvasImageBrush CheckeredBrush { set => _checkeredBrush = value; }
    // Read on the W2D thread (OnUpdate) and the ThreadPool decode continuation; written in Dispose.
    private volatile bool _isDisposed;
    // True until OnBecameVisible is called. Keeps the animation parked while a crossfade
    // is in flight (so the viewer sees the first frame, not a mid-loop frame) and while
    // the slideshow is paused.
    private bool _paused = true;
    private bool _hasStarted;

    public Rect SourceBounds => _animator.Surface.GetBounds(_canvas);
    /// <summary>True once the animation has started playing (via OnBecameVisible).</summary>
    public bool HasStarted => _hasStarted;
    /// <summary>True while the animation is paused (by slideshow pause or crossfade parking).</summary>
    public bool IsPaused => _paused;

    /// <inheritdoc />
    public void OnBecameVisible()
    {
        if (_isDisposed) return;
        _paused = false;
        _hasStarted = true;
        _stopwatch.Restart();
        _requestInvalidate();
    }

    /// <summary>Pauses the animation; no-op if already paused.</summary>
    public void PauseAnimation()
    {
        if (_isDisposed || _paused) return;
        _paused = true;
        _stopwatch.Stop();
        _requestInvalidate();
    }

    /// <summary>Resumes a paused animation; no-op if not started or already running.</summary>
    public void ResumeAnimation()
    {
        if (_isDisposed || !_paused || !_hasStarted) return;
        _paused = false;
        _stopwatch.Start();
        _requestInvalidate();
    }

    /// <summary>
    /// Resets the animation to its first frame and stops the stopwatch.
    /// Used when entering slideshow mode so the first cycle plays from the beginning.
    /// </summary>
    public void ResetToStart()
    {
        Logger.Info($"[Anim] ResetToStart: {_animator.GetType().Name}, prevElapsed={_stopwatch.Elapsed}, TotalDuration={_animator.TotalDuration}");
        if (_isDisposed) return;
        _paused = true;
        _hasStarted = false;
        _stopwatch.Reset();
        // Do not call UpdateAsync here. The next OnUpdate will decode frame 0 safely.
        _requestInvalidate();
    }

    public AnimatedImageRenderer(CanvasAnimatedControl canvas, IAnimator animator, bool supportsTransparency,
        Action requestInvalidate)
    {
        _canvas = canvas;
        _animator = animator;
        Logger.Info($"[Anim] Created {_animator.GetType().Name}, TotalDuration={_animator.TotalDuration}");
        _supportsTransparency = supportsTransparency;
        _requestInvalidate = requestInvalidate;
        _stopwatch.Start();
        // No CompositionTarget.Rendering subscription — the Update loop in CanvasController drives us.
        // Park until the renderer becomes visible. Without this the stopwatch runs during
        // the crossfade and the first visible frame is mid-loop.
        _stopwatch.Stop();
    }

    /// <summary>
    /// Duration of one animation loop, or <c>null</c> when the underlying animator does not
    /// expose timing.
    /// </summary>
    public TimeSpan? AnimationDuration => _animator.TotalDuration;
    
    /// <summary>
    /// Wall-clock time since the animation started. <see cref="System.Diagnostics.Stopwatch.Elapsed"/>
    /// is safe to read from any thread. Callers use it to compute the time remaining in the
    /// current loop.
    /// </summary>
    public TimeSpan ElapsedTime => _stopwatch.Elapsed;
    public void Draw(CanvasDrawingSession session, CanvasViewState viewState, CanvasImageInterpolation quality, bool isAnimating, float opacity = 1.0f)
    {
        session.Units = CanvasUnits.Pixels;
        if (_animator?.Surface == null) return;

        var drawCheckeredBackground = AppConfig.Settings.CheckeredBackground && _supportsTransparency;
        session.Antialiasing = drawCheckeredBackground ? CanvasAntialiasing.Aliased : CanvasAntialiasing.Antialiased;
        if (drawCheckeredBackground)
        {
            var brushScale = 1f / viewState.Scale;
            _checkeredBrush.Transform = Matrix3x2.CreateScale(brushScale);
            session.FillRectangle(viewState.ImageRect, _checkeredBrush);
        }

        session.DrawImage(_animator.Surface, viewState.ImageRect, _animator.Surface.GetBounds(_canvas), opacity, quality);
    }

    /// <summary>
    /// Called by CanvasController on the Win2D background thread each Update tick.
    /// Fires an async frame-advance if the previous one has completed (non-blocking).
    /// Always returns true — animated images keep the canvas running continuously.
    /// </summary>
    public bool OnUpdate()
    {
        if (_isDisposed) 
            return false;
        if (_paused) return false;
        if (_animatorLock.Wait(0))
            _ = UpdateFrameAsync();
        return true;
    }

    private async Task UpdateFrameAsync()
    {
        try
        {
            if (_isDisposed) { _animatorLock.Release(); return; }

            await _animator.UpdateAsync(_stopwatch.Elapsed);

            if (!_isDisposed)
                _requestInvalidate(); // defensive: wakes the canvas if something externally paused it
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Animation update failed: {ex.Message}");
            _stopwatch.Stop();
        }
        finally
        {
            _animatorLock.Release();
        }
    }

    public void HandleScalingMethodChange() { }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        // Drain any in-flight UpdateFrameAsync before disposing the animator.
        _animatorLock.Wait();
        _animatorLock.Release();
        _stopwatch.Stop();
        _animator?.Dispose();
    }
}