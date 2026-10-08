using System;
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
    private bool _isDisposed;

    /// <summary>
    /// True while the crossfade is still in progress (elapsed < duration).
    /// </summary>
    public bool IsActive => !_isDisposed && _elapsed < _duration;

    /// <summary>
    /// Linear progress from 0.0 (start) to 1.0 (complete).
    /// </summary>
    public float Progress => _duration.TotalMilliseconds > 0
        ? Math.Clamp((float)(_elapsed.TotalMilliseconds / _duration.TotalMilliseconds), 0f, 1f)
        : 1.0f;

    /// <summary>
    /// The renderer that will become the current renderer after the crossfade completes.
    /// </summary>
    public IRenderer IncomingRenderer => _incomingRenderer;

    /// <summary>
    /// Creates a new crossfade animator.
    /// </summary>
    /// <param name="outgoing">The renderer currently on screen (will fade out).</param>
    /// <param name="incoming">The new renderer (will fade in).</param>
    /// <param name="duration">Total duration of the crossfade transition.</param>
    public CrossfadeAnimator(IRenderer outgoing, IRenderer incoming, TimeSpan duration)
    {
        _outgoingRenderer = outgoing ?? throw new ArgumentNullException(nameof(outgoing));
        _incomingRenderer = incoming ?? throw new ArgumentNullException(nameof(incoming));
        _duration = duration;
        _elapsed = TimeSpan.Zero;
    }

    /// <summary>
    /// Advances the animation by the specified delta time.
    /// </summary>
    /// <param name="delta">Time elapsed since the last update.</param>
    public void Update(TimeSpan delta)
    {
        if (_isDisposed) return;
        _elapsed += delta;
        if (_elapsed > _duration) _elapsed = _duration;
    }

    /// <summary>
    /// Draws both renderers with appropriate opacity.
    /// Outgoing fades from 1.0 to 0.0, incoming fades from 0.0 to 1.0.
    /// </summary>
    public void Draw(CanvasDrawingSession session, CanvasViewState viewState,
                     CanvasImageInterpolation quality, bool isAnimating)
    {
        if (_isDisposed) return;

        var progress = Progress;
        var outgoingOpacity = 1.0f - progress;
        var incomingOpacity = progress;

        // Draw outgoing (fading out)
        if (outgoingOpacity > 0.01f)
        {
            _outgoingRenderer.Draw(session, viewState, quality, isAnimating, outgoingOpacity);
        }

        // Draw incoming (fading in)
        if (incomingOpacity > 0.01f)
        {
            _incomingRenderer.Draw(session, viewState, quality, isAnimating, incomingOpacity);
        }
    }

    /// <summary>
    /// Replaces the incoming renderer (e.g., when HQ version loads during crossfade).
    /// The crossfade continues with the new incoming renderer.
    /// The old incoming renderer is NOT disposed here — the caller must handle it.
    /// </summary>
    /// <param name="newIncoming">The new renderer to fade in.</param>
    public void ReplaceIncoming(IRenderer newIncoming)
    {
        if (_isDisposed || newIncoming == null) return;
        _incomingRenderer = newIncoming;
    }

    /// <summary>
    /// Completes the crossfade immediately and returns the incoming renderer.
    /// The outgoing renderer is disposed.
    /// </summary>
    /// <returns>The incoming renderer, which should become the current renderer.</returns>
    public IRenderer Complete()
    {
        if (_isDisposed) return _incomingRenderer;
        _isDisposed = true;
        _outgoingRenderer.Dispose();
        _outgoingRenderer = null!;
        return _incomingRenderer;
    }

    /// <summary>
    /// Interrupts the crossfade (e.g., on manual navigation).
    /// Disposes both renderers.
    /// </summary>
    public void Interrupt()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _outgoingRenderer.Dispose();
        _incomingRenderer.Dispose();
        _outgoingRenderer = null!;
        _incomingRenderer = null!;
    }

    /// <summary>
    /// Disposes the animator and the outgoing renderer.
    /// The incoming renderer is NOT disposed — it becomes the current renderer.
    /// </summary>
    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _outgoingRenderer?.Dispose();
        _outgoingRenderer = null!;
        // Don't dispose incoming — it becomes the current renderer
        _incomingRenderer = null!;
    }
}