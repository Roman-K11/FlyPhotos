#nullable enable
using System;
using System.Threading.Tasks;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.State;

namespace FlyPhotos.Display.Controllers;

internal interface ICanvasController : IDisposable
{
    Task SetSource(Photo photo, DisplayLevel displayLevel, bool useCrossfade = false);
    Task WaitForPanZoomAnimationAsync(int timeoutMs);
    /// <summary>
    /// Returns the time remaining until the end of the current animation loop, or <c>null</c>
    /// when the current renderer is not animated (or a crossfade is in flight). Used by the
    /// slideshow to honour "wait for animation end".
    /// </summary>
    Task<TimeSpan?> GetCurrentAnimationTimeToCycleEnd();

    /// <summary>Pauses any active animation on the current renderer.</summary>
    void PauseAnimations();

    /// <summary>Resumes any paused animation on the current renderer.</summary>
    void ResumeAnimations();
}

internal interface IThumbnailController : IDisposable
{
    void RequestThumbnailRedraw();
    void RedrawThumbNailsIfNeeded(int key);
    void SetPhotoProvider(IPhotoProvider provider);
    void SetPreviewLoadedProbe(Func<int, bool> isPreviewLoaded);
}