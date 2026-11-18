#nullable enable annotations
using System;
using System.Numerics;
using Windows.Foundation;
using FlyPhotos.Display.State;
using Microsoft.Graphics.Canvas;

namespace FlyPhotos.Display.ImageRendering;

/// <summary>
/// Manages a crossfade transition between two renderers.
/// Draws the outgoing renderer with fading opacity and the incoming renderer
/// with increasing opacity over the specified duration.
/// </summary>
internal sealed class CrossfadeAnimator : IDisposable
{
    private IRenderer _outgoingRenderer;
    private IRenderer _incomingRenderer;
    private readonly TimeSpan _duration;
    private TimeSpan _elapsed;
    private bool _paused;
    private readonly bool _allowMidpointSwitch;
    private bool _oldPausedMidFade;
    private bool _incomingStartedMidFade;
    private readonly bool _freezeMode;
    private bool _oldFrozen;
    private bool _isDisposed;

    // Snapshot of the outgoing renderer's view state to prevent stretching/shrinking 
    // when the new photo has different dimensions.
    private readonly Rect _outgoingImageRect;
    private readonly Matrix3x2 _outgoingMat;
    private readonly Matrix3x2 _outgoingMatInv;
    private readonly float _outgoingScale;
    private readonly Point _outgoingImagePos;
    private readonly int _outgoingRotation;

    public bool IsActive => !_isDisposed && _elapsed < _duration;
    /// <summary>True when the animator was created in freeze mode: outgoing is paused
    /// on the first tick and incoming starts only when the crossfade completes.</summary>
    public bool IsFreezeMode => _freezeMode;
    public float Progress => _duration.TotalMilliseconds > 0 
        ? Math.Clamp((float)(_elapsed.TotalMilliseconds / _duration.TotalMilliseconds), 0f, 1f) 
        : 1.0f;
    public IRenderer IncomingRenderer => _incomingRenderer;

    public CrossfadeAnimator(
        IRenderer outgoing, 
        IRenderer incoming, 
        TimeSpan duration,
        CanvasViewState outgoingViewState,
        bool allowMidpointSwitch = false,
        bool freezeMode = false)
    {
        _outgoingRenderer = outgoing ?? throw new ArgumentNullException(nameof(outgoing));
        _incomingRenderer = incoming ?? throw new ArgumentNullException(nameof(incoming));
        _duration = duration;
        _elapsed = TimeSpan.Zero;

        // Capture the exact transform state of the outgoing photo
        _outgoingImageRect = outgoingViewState.ImageRect;
        _outgoingMat = outgoingViewState.Mat;
        _outgoingMatInv = outgoingViewState.MatInv;
        _outgoingScale = outgoingViewState.Scale;
        _outgoingImagePos = outgoingViewState.ImagePos;
        _outgoingRotation = outgoingViewState.Rotation;
        _allowMidpointSwitch = allowMidpointSwitch;
        _freezeMode = freezeMode;
    }

    public void Update(TimeSpan delta)
    {
        if (_isDisposed || _paused) return;
        _elapsed += delta;
        if (_elapsed > _duration) _elapsed = _duration;

        if (_freezeMode)
        {
            // Freeze mode: pause the outgoing on the first tick. The incoming stays
            // parked (never started here); D2dCanvas_Update starts it on Complete(),
            // once the crossfade has fully finished.
            if (!_oldFrozen)
            {
                _oldFrozen = true;
                if (_outgoingRenderer is AnimatedImageRenderer oldAnim)
                    oldAnim.PauseAnimation();
            }
        }
        else if (_allowMidpointSwitch && !_oldPausedMidFade && Progress >= 0.5f)
        {
            _oldPausedMidFade = true;
            if (_outgoingRenderer is AnimatedImageRenderer oldAnim)
                oldAnim.PauseAnimation();

            if (!_incomingStartedMidFade)
            {
                _incomingStartedMidFade = true;
                if (_incomingRenderer is AnimatedImageRenderer newAnim)
                    newAnim.OnBecameVisible();
            }
        }
    }
    /// <summary>
    /// Freezes crossfade progress. Update() becomes a no-op until Resume() is called.
    /// Used when the slideshow is paused mid-transition.
    /// </summary>
    public void Pause() => _paused = true;

    /// <summary>
    /// Unfreezes crossfade progress and restarts it from the beginning (Q19: crossfade
    /// restarts on resume; the incoming animation resumes separately from its own paused
    /// frame via AnimatedImageRenderer.ResumeAnimation).
    /// </summary>
    public void Resume()
    {
        _paused = false;
        _elapsed = TimeSpan.Zero;
        // Let Update re-evaluate the midpoint on the restarted timeline. Incoming
        // stays started (it is already running) — do not un-start it.
        _oldPausedMidFade = false;
        // _oldFrozen is intentionally NOT reset: in freeze mode the outgoing was
        // already paused before the pause and must stay frozen across the resumed
        // crossfade. The incoming is still parked and will be started by
        // D2dCanvas_Update on Complete().
    }

    public void Draw(CanvasDrawingSession session, CanvasViewState currentViewState, 
                    CanvasImageInterpolation quality, bool isAnimating)
    {
        if (_isDisposed) return;

        var progress = Progress;
        var outgoingOpacity = 1.0f - progress;
        var incomingOpacity = progress;

        // Save the current transformation matrix (it belongs to the incoming/new frame)
        var savedTransform = session.Transform;

        // 1. Draw the outgoing frame using its ORIGINAL captured matrix
        if (outgoingOpacity > 0.01f)
        {
            session.Transform = _outgoingMat;
            
            var outgoingViewState = new CanvasViewState
            {
                ImageRect = _outgoingImageRect,
                Mat = _outgoingMat,
                MatInv = _outgoingMatInv,
                Scale = _outgoingScale,
                ImagePos = _outgoingImagePos,
                Rotation = _outgoingRotation,
                SnapTranslation = false // Disable pixel grid snapping for smooth animation
            };
            _outgoingRenderer.Draw(session, outgoingViewState, quality, isAnimating, outgoingOpacity);
        }

        // 2. Draw the incoming frame using the current (new) matrix
        if (incomingOpacity > 0.01f)
        {
            session.Transform = savedTransform; // Restore the incoming frame matrix
            _incomingRenderer.Draw(session, currentViewState, quality, isAnimating, incomingOpacity);
        }
        else
        {
            // Ensure matrix restoration even if incoming frame alpha is 0
            session.Transform = savedTransform;
        }
    }

    /// <summary>
    /// Replaces the incoming renderer (e.g., when HQ version loads during crossfade).
    /// Returns the old incoming renderer so the caller can dispose it.
    /// </summary>
    public IRenderer? ReplaceIncoming(IRenderer newIncoming)
    {
        if (_isDisposed || newIncoming == null) return null;

        var old = _incomingRenderer;
        _incomingRenderer = newIncoming;

        // If midpoint has already passed (typical when animator construction is slow:
        // AVIF / complex GIF), OnBecameVisible was consumed by the previous static
        // incoming and will never be re-issued. Start the new animated renderer now
        // so it does not pop in at whatever partial alpha is left.
        if (_incomingStartedMidFade
            && newIncoming is AnimatedImageRenderer newAnim
            && !newAnim.HasStarted)
        {
            newAnim.OnBecameVisible();
        }

        return old;
    }

    /// <summary>
    /// Interrupts the crossfade (e.g., on rapid manual navigation).
    /// Disposes ONLY the outgoing renderer. The incoming renderer is returned 
    /// so it can become the outgoing renderer for the next transition, preventing double-dispose crashes.
    /// </summary>
    public IRenderer InterruptAndGetIncoming()
    {
        if (_isDisposed) return _incomingRenderer;
        _isDisposed = true;
        _outgoingRenderer.Dispose();
        _outgoingRenderer = null!;
        
        var savedIncoming = _incomingRenderer;
        _incomingRenderer = null!;
        return savedIncoming;
    }

    public IRenderer Complete()
    {
        if (_isDisposed) return _incomingRenderer;
        _isDisposed = true;
        _outgoingRenderer.Dispose();
        _outgoingRenderer = null!;
        return _incomingRenderer;
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _outgoingRenderer?.Dispose();
        _outgoingRenderer = null!;
        _incomingRenderer = null!;
    }
}