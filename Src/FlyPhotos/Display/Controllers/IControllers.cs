#nullable enable
using System;
using System.Threading.Tasks;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.State;

namespace FlyPhotos.Display.Controllers;

internal readonly record struct CurrentAnimationState(
    TimeSpan Duration, TimeSpan Elapsed, bool IsPlaying);
internal interface ICanvasController : IDisposable
{
    Task SetSource(Photo photo, DisplayLevel displayLevel, bool useCrossfade = false);
    Task WaitForPanZoomAnimationAsync(int timeoutMs);
    /// <summary>
    /// Advances the current multi-page renderer by one page in <paramref name="navDirection"/>.
    /// No-op when the current renderer is not multi-page, or when there is no page left in
    /// that direction (no wraparound). The page load runs on the W2D thread via the pump.
    /// </summary>
    Task ChangePageAsync(NavDirection navDirection);
    /// <summary>
    /// Snapshot of the current animation state, or <c>null</c> when the renderer is not
    /// animated or a crossfade is in flight. Duration = total loop length; Elapsed = time
    /// since the animation started; IsPlaying = false while paused (slideshow pause).
    /// </summary>
    Task<CurrentAnimationState?> GetCurrentAnimationState();
    /// <summary>
    /// Duration of the incoming animation, or <c>null</c> for a static photo or unknown
    /// format. While a crossfade is in flight, returns the incoming renderer's duration;
    /// otherwise the current renderer's. Used by the slideshow to compute the interval
    /// for a photo that has just become the visible one.
    /// </summary>
    Task<TimeSpan?> GetIncomingAnimationDuration();

    /// <summary>Pauses any active animation on the current renderer.</summary>
    void PauseAnimations();

    /// <summary>Resumes any paused animation on the current renderer.</summary>
    void ResumeAnimations();

    /// <summary>
    /// Resets the animation on the current renderer to its first frame and stops the
    /// stopwatch. Used when entering slideshow mode so the first cycle plays from the
    /// beginning; also pins the moment the animation restarts, which SlideshowEngine
    /// uses as the tick origin for freeze-mode cycle alignment.
    /// </summary>
    void ResetAnimationOnCurrentRenderer();

    void RunAfterQueuedRenderWork(Action action);
}

internal interface IThumbnailController : IDisposable
{
    void RequestThumbnailRedraw();
    void RedrawThumbNailsIfNeeded(int key);
    void SetPhotoProvider(IPhotoProvider provider);
    void SetPreviewLoadedProbe(Func<int, bool> isPreviewLoaded);
    void BounceAtEdge(NavDirection direction);
}