#nullable enable annotations
using System;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation;
using FlyPhotos.Core;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.Animators;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Display.ImageRendering;
using FlyPhotos.Display.State;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Infra.Utils;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Size = FlyPhotos.Core.Model.Size;

namespace FlyPhotos.Display.Controllers;

/// <summary>
/// Win2D rendering controller for the main canvas.
///
/// Threading model — "everything that touches rendering state runs on the W2D thread; the queue
/// is the only door in". The CanvasAnimatedControl runs an Update/Draw worker thread (the "W2D
/// thread"). <see cref="_currentRenderer"/>, <see cref="_checkeredBrush"/>, <see cref="_canvasViewState"/>
/// and <see cref="_canvasViewManager"/> are W2D-owned: they are only ever touched inside actions
/// drained from <see cref="_pump"/> at the top of <see cref="D2dCanvas_Update"/>,
/// or inside Update/Draw itself. The UI thread never touches them directly — it posts work via
/// <see cref="_pump"/>. There is therefore no lock on the render hot path.
///
/// All public methods must be called on the UI (DispatcherQueue) thread.
/// </summary>
internal partial class CanvasController : ICanvasController
{
    public event Action<int> OnZoomChanged;
    public event Action<bool> OnFitToScreenStateChanged;
    public event Action<bool> OnOneToOneStateChanged;
    public event Action<bool> OnMutliPagePhotoLoaded;

    /// <summary>Raised on the UI thread after a multi-page navigation settled on a new page.</summary>
    public event Action OnPageChanged;

    private readonly IThumbnailController _thumbNailController;
    private readonly PhotoSessionState _photoSessionState;
    private readonly CanvasAnimatedControl _d2dCanvas;

    // The single UI -> W2D handoff. Drained at the top of every Update on the W2D thread.
    private readonly W2dActionPump _pump;

    // W2D-owned: swapped/read only on the W2D thread (install action + Draw).
    private IRenderer _currentRenderer;

    // W2D-owned: created lazily in the install action, disposed on device loss in CreateResources.
    private CanvasImageBrush _checkeredBrush;

    // W2D-owned view state and view logic.
    private readonly CanvasViewState _canvasViewState;
    private readonly CanvasViewManager _canvasViewManager;

    // W2D-owned: set inside the ZoomOutOnExit action, read in WaitForPanZoomAnimationAsync.

    // W2D-owned: true while ZoomAtPointByFactor ticks are arriving (touchpad/right-click/pinch continuous zoom).
    // Treated as animating so Draw uses mip-based quality. Cleared 700 ms after the last tick.
    private bool _continuousZoomActive;
    private CancellationTokenSource _continuousZoomCts;
    // Slideshow mode: when true, the canvas clears to black and disables the checkered background
    // for transparent images, matching Picasa/Windows Photos slideshow behavior.
    private bool _isSlideshowMode;
    private CanvasImageBrush? _savedCheckeredBrush;
    // Crossfade animator for slideshow transitions. W2D-owned: created and updated on the W2D thread.
    private CrossfadeAnimator? _crossfadeAnimator;
    // UI-owned: set by PauseAnimations/ResumeAnimations, read inside pump actions to decide
    // whether OnBecameVisible should start an incoming animation. Slideshow pause uses this
    // to keep incoming AnimatedImageRenderers parked until the user resumes.
    private bool _animationsPaused;
    private int _latestSetSourceOperationId;

    // UI-owned orchestration fields — touched inside SetSource / InstallRenderer, and _imageSize also in
    // the closing UI hop of LoadAndFitPageAsync (a page can resize the image). All on the UI thread.
    private Size _imageSize;
    private string _currentPhotoPath = string.Empty;
    private bool _realImageDisplayedForCurrentPhoto;
    private bool _isMultiPageActive;

    // Published W2D -> UI for synchronous pointer hit-testing (IsPressedOnImage).
    // Written every Update on the W2D thread; read on the UI thread during pointer events.
    // A Lock is used because Matrix3x2 (6 floats) and Rect (4 doubles) are not atomically writable,
    // making volatile inadequate. Contention is negligible: pointer events are rare vs. 144 Hz Update.
    private Matrix3x2 _hitTestMatInv = Matrix3x2.Identity;
    private Rect _hitTestImageRect;
    private readonly Lock _hitTestLock = new();

    /// <summary>The pending image-sized window resize: canvas origin shift and the canvas size it expects.</summary>
    private (Point Shift, Size CanvasSize)? _pendingImageSizedResize;

    private int _zoomPercentUiUpdatePending;
    private int _pendingZoomPercent;
    private int _lastDispatchedZoomPercent = -1;

    // --- Initialization ---

    public CanvasController(CanvasAnimatedControl d2dCanvas, IThumbnailController thumbNailController,
        PhotoSessionState photoSessionState)
    {
        _d2dCanvas = d2dCanvas;
        _thumbNailController = thumbNailController;
        _photoSessionState = photoSessionState;
        _pump = new W2dActionPump(_d2dCanvas);

        _d2dCanvas.CreateResources += D2dCanvas_CreateResources;
        _d2dCanvas.Update += D2dCanvas_Update;
        _d2dCanvas.Draw += D2dCanvas_Draw;
        _d2dCanvas.SizeChanged += D2dCanvas_SizeChanged;

        _canvasViewState = new CanvasViewState();
        _canvasViewManager = new CanvasViewManager(_canvasViewState);

        // CanvasViewManager events fire on the W2D thread. This is the single place where each one
        // crosses back to the UI thread, so PhotoDisplayWindow's handlers can be plain UI code.
        _canvasViewManager.FitToScreenStateChanged += isFitted =>
            _d2dCanvas.DispatcherQueue.TryEnqueue(() => OnFitToScreenStateChanged?.Invoke(isFitted));
        _canvasViewManager.OneToOneStateChanged += isOneToOne =>
            _d2dCanvas.DispatcherQueue.TryEnqueue(() => OnOneToOneStateChanged?.Invoke(isOneToOne));
        _canvasViewManager.ZoomChanged += RequestZoomUpdate;
        _canvasViewManager.ViewChanged += RequestInvalidate;
    }

    // --- Photo display ---

    /// <summary>
    /// Sets the image source for the canvas, handling different display levels and content types.
    /// This is the primary entry point for changing the displayed photo. It manages race conditions
    /// from rapid photo switching and decides whether to reset the view (pan/zoom) or preserve it
    /// based on user settings and context.
    /// </summary>
    /// <param name="photo">The Photo object containing image data and metadata.</param>
    /// <param name="displayLevel">The quality level to display (e.g., PlaceHolder, Preview, Hq).</param>
    public async Task SetSource(Photo photo, DisplayLevel displayLevel, bool useCrossfade = false)
    {
        // Read the canvas size on the (UI) calling thread; the install action runs on the W2D thread.
        var canvasSize = _d2dCanvas.GetSize();

        var currentOperationId = Interlocked.Increment(ref _latestSetSourceOperationId);
        var isFirstPhotoEver = string.IsNullOrEmpty(_currentPhotoPath);
        var previousPhotoPath = _currentPhotoPath;
        var isNewPhoto = photo.FilePath != _currentPhotoPath;

        if (isNewPhoto)
        {
            _currentPhotoPath = photo.FilePath;
            _realImageDisplayedForCurrentPhoto = false;
        }

        var isUpgradeFromPlaceholder = !_realImageDisplayedForCurrentPhoto && displayLevel > DisplayLevel.PlaceHolder;

        _photoSessionState.CurrentDisplayLevel = displayLevel;
        var displayItem = photo.GetDisplayItemBasedOn(displayLevel);

        var size = photo.GetActualSize();
        _imageSize = new Size(size.Item1, size.Item2);

        Debug.WriteLine($"Displaying {photo.FilePath} at level {displayLevel} with size {_imageSize.Width}x{_imageSize.Height}");

        if (displayItem == null) return;

        if (displayLevel > DisplayLevel.PlaceHolder)
            _realImageDisplayedForCurrentPhoto = true;

        var ctx = new PhotoInstallContext(_currentPhotoPath, previousPhotoPath, canvasSize,
            isFirstPhotoEver, isNewPhoto, isUpgradeFromPlaceholder, useCrossfade);

        // Handle the specific type of display item (Animated, HQ Static, Preview, MultiPage, Tiled)
        switch (displayItem)
        {
            case AnimatedHqDisplayItem animDispItem:
                await HandleHqAnimatedDisplayItemAsync(currentOperationId, photo, animDispItem, ctx);
                break;
            case MultiPageHqDisplayItem multiDispItem:
                HandleHqMultiPageDisplayItem(photo, multiDispItem, ctx);
                break;
            case TiledHqDisplayItem tiledDispItem:
                HandleHqTiledDisplayItem(photo, tiledDispItem, ctx);
                break;
            case HqDisplayItem hqDispItem:
                HandleHqStaticDisplayItem(photo, hqDispItem, ctx);
                break;
            case PreviewDisplayItem previewDispItem:
                HandlePreviewDisplayItem(photo, previewDispItem, ctx);
                break;
        }
    }

    private async Task HandleHqAnimatedDisplayItemAsync(int currentOperationId, Photo photo,
        AnimatedHqDisplayItem animDispItem, PhotoInstallContext ctx)
    {
        try
        {
            // For animated images, first display the static first frame immediately for responsiveness.
            InstallRenderer(
                new StaticImageRenderer(_d2dCanvas, animDispItem.Bitmap,
                    photo.SupportsTransparency, RequestInvalidate, generateMipChain: false),
                _imageSize, animDispItem.Rotation, ctx, forceThumbNailRedraw: true);

            // Asynchronously create the appropriate animator (GIF, WebP, APNG, or AVIF).
            var bytes = animDispItem.FileAsByteArray;
            IAnimator newAnimator = animDispItem.Format switch
            {
                ImageFormat.Avif => await AvifAnimator.CreateAsync(bytes, _d2dCanvas),
                ImageFormat.Gif => await GifAnimator.CreateAsync(bytes, _d2dCanvas),
                ImageFormat.Webp => await WebpAnimator.CreateAsync(bytes, _d2dCanvas),
                ImageFormat.Png => await PngAnimator.CreateAsync(bytes, _d2dCanvas),
                _ => throw new ArgumentOutOfRangeException(nameof(animDispItem), animDispItem.Format, null)
            };

            // RACE CONDITION CHECK: If another SetSource call has started while we were creating the
            // animator, this operation is now obsolete. We should discard the result and clean up.
            if (currentOperationId == _latestSetSourceOperationId)
            {
                await newAnimator.UpdateAsync(TimeSpan.Zero);
                // Swap in the animated renderer without re-resetting the view — the static first
                // frame already placed it (AsFollowUp clears the view-reset flags).
                InstallRenderer(
                    new AnimatedImageRenderer(_d2dCanvas, newAnimator, photo.SupportsTransparency, RequestInvalidate),
                    _imageSize, animDispItem.Rotation, ctx.AsFollowUp(), forceThumbNailRedraw: false);
                // Keep the control running while the animated image is active.
                RequestInvalidate();
            }
            else
            {
                // This operation was superseded; dispose the newly created animator to prevent leaks.
                newAnimator.Dispose();
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to display animated image: {ex.Message}");
        }
    }

    private void HandleHqStaticDisplayItem(Photo photo, HqDisplayItem hqDispItem, PhotoInstallContext ctx)
    {
        InstallRenderer(
            new StaticImageRenderer(_d2dCanvas, hqDispItem.Bitmap,
                photo.SupportsTransparency, RequestInvalidate),
            _imageSize, hqDispItem.Rotation, ctx, forceThumbNailRedraw: true);
    }

    private void HandleHqMultiPageDisplayItem(Photo photo, MultiPageHqDisplayItem multiDispItem, PhotoInstallContext ctx)
    {
        InstallRenderer(
            new MultiPageRenderer(_d2dCanvas, multiDispItem.FileAsByteArray, 0,
                photo.SupportsTransparency, RequestInvalidate, multiDispItem.PageOrder),
            _imageSize, multiDispItem.Rotation, ctx, forceThumbNailRedraw: true);
    }

    private void HandleHqTiledDisplayItem(Photo photo, TiledHqDisplayItem tiledDispItem, PhotoInstallContext ctx)
    {
        InstallRenderer(
            new TiledImageRenderer(_d2dCanvas, tiledDispItem,
                photo.SupportsTransparency, RequestInvalidate),
            _imageSize, tiledDispItem.Rotation, ctx, forceThumbNailRedraw: true);
    }

    private void HandlePreviewDisplayItem(Photo photo, PreviewDisplayItem previewDispItem, PhotoInstallContext ctx)
    {
        // Previews can sometimes have a slightly different aspect ratio than the HQ image.
        // To prevent distortion when the HQ image eventually loads, we adjust the preview's
        // display dimensions to match the final aspect ratio.
        var previewAspectRatio = previewDispItem.Bitmap.Bounds.Width / previewDispItem.Bitmap.Bounds.Height;
        var correctedWidth = _imageSize.Height * previewAspectRatio;

        InstallRenderer(
            new StaticImageRenderer(_d2dCanvas, previewDispItem.Bitmap,
                photo.SupportsTransparency, RequestInvalidate, generateMipChain: false),
            new Size(correctedWidth, _imageSize.Height), previewDispItem.Rotation, ctx, forceThumbNailRedraw: true);
    }

    /// <summary>
    /// Immutable parameters describing a photo-install request, captured on the UI thread and
    /// applied on the W2D thread inside <see cref="InstallRenderer"/>.
    /// </summary>
    private readonly record struct PhotoInstallContext(
        string PhotoPath, string PreviousPhotoPath, Size CanvasSize,
        bool IsFirstPhotoEver, bool IsNewPhoto, bool IsUpgradeFromPlaceholder, bool UseCrossfade) // <-- Added
    {
        public PhotoInstallContext AsFollowUp() =>
            this with { IsFirstPhotoEver = false, IsNewPhoto = false, IsUpgradeFromPlaceholder = false, UseCrossfade = false };
    }

    /// <summary>
    /// Runs <paramref name="action"/> on the W2D thread after all work queued before it — in particular every
    /// renderer swap a preceding <see cref="SetSource"/> queued. Until that swap runs, the old renderer may
    /// still be drawing the previous photo's bitmap, so disposing a photo goes through here.
    /// </summary>
    public void RunAfterQueuedRenderWork(Action action) => _pump.Enqueue(action);

    /// <summary>
    /// Installs a new renderer on the W2D thread. The brush is injected there (W2D-owned), and the
    /// swap + view-state update apply atomically in the same tick — no one-frame mismatch, and Draw
    /// can never see a renderer mid-disposal.
    /// </summary>
    private void InstallRenderer(IRenderer newRenderer, Size imageSize,
        int imageRotation, PhotoInstallContext ctx, bool forceThumbNailRedraw)
    {
        var isMultiPage = newRenderer is IMultiPageRenderer;
        if (isMultiPage != _isMultiPageActive)
        {
            _isMultiPageActive = isMultiPage;
            OnMutliPagePhotoLoaded?.Invoke(isMultiPage);
        }

        _photoSessionState.CurrentPage = newRenderer is IMultiPageRenderer multiPage
            ? new MultiPagePosition(ctx.PhotoPath, 0, multiPage.PageCount,
                (int)imageSize.Width, (int)imageSize.Height)
            : null;

        _pump.Enqueue(() =>
        {
            _checkeredBrush ??= Util.CreateCheckeredBrush(_d2dCanvas, Constants.CheckerSize);
            newRenderer.CheckeredBrush = _checkeredBrush;

            if (ctx.IsNewPhoto && !string.IsNullOrEmpty(ctx.PreviousPhotoPath))
                _canvasViewManager.CacheCurrentViewState(ctx.PreviousPhotoPath, ctx.CanvasSize);

            var oldRenderer = _currentRenderer;

            // --- Handle an in-flight crossfade ---
            if (_crossfadeAnimator != null && _crossfadeAnimator.IsActive)
            {
                if (ctx.IsNewPhoto)
                {
                    // New photo arrives while a crossfade is running (manual nav, thumbnail click,
                    // or rapid slideshow): chain via Complete(). Complete() disposes only the
                    // outgoing renderer and returns the incoming — no double-dispose, no UAF.
                    // _currentRenderer intentionally stays stale (unused while the animator draws).
                    oldRenderer = _crossfadeAnimator.Complete();
                    _crossfadeAnimator.Dispose();
                    _crossfadeAnimator = null;
                }
                else
                {
                    // Same photo, higher quality (HQ upgrade): replace the incoming renderer
                    // and let the crossfade continue seamlessly, matching v1 semantics.
                    var replaced = _crossfadeAnimator.ReplaceIncoming(newRenderer);
                    if (replaced is AnimatedImageRenderer animReplaced)
                        _ = Task.Run(animReplaced.Dispose);
                    else
                        replaced?.Dispose();

                    _canvasViewManager.SetScaleAndPosition(ctx.PhotoPath, imageSize, imageRotation,
                        ctx.CanvasSize, ctx.IsFirstPhotoEver, ctx.IsNewPhoto, ctx.IsUpgradeFromPlaceholder);
                    RequestInvalidate();
                    return;
                }
            }

            // --- Start a crossfade for any new-photo transition while slideshow mode is active ---
            // No UseCrossfade gate: manual navigation (hotkey, thumbnail) crossfades as well.
            if (_isSlideshowMode
                && AppConfig.Settings.EnableCrossfadeTransitions
                && ctx.IsNewPhoto
                && ctx.UseCrossfade
                && oldRenderer != null)
            {
                _crossfadeAnimator = new CrossfadeAnimator(
                    oldRenderer, newRenderer, TimeSpan.FromMilliseconds(Constants.SlideshowCrossfadeDurationMs), _canvasViewState,
                    allowMidpointSwitch: AppConfig.Settings.WaitForAnimationEnd,
                    freezeMode: AppConfig.Settings.FreezeAnimationsDuringCrossfade);

                _canvasViewManager.SetScaleAndPosition(ctx.PhotoPath, imageSize, imageRotation,
                    ctx.CanvasSize, ctx.IsFirstPhotoEver, ctx.IsNewPhoto, ctx.IsUpgradeFromPlaceholder);

                if (forceThumbNailRedraw)
                    _thumbNailController.RequestThumbnailRedraw();

                RequestInvalidate();
                return; // _currentRenderer intentionally remains oldRenderer until the crossfade completes
            }

            // --- Normal path: instant replacement (non-slideshow, or first-photo load) ---
            _currentRenderer = newRenderer;
            if (oldRenderer is AnimatedImageRenderer)
                _ = Task.Run(oldRenderer.Dispose);
            else
                oldRenderer?.Dispose();

            _canvasViewManager.SetScaleAndPosition(ctx.PhotoPath, imageSize, imageRotation,
                ctx.CanvasSize, ctx.IsFirstPhotoEver, ctx.IsNewPhoto, ctx.IsUpgradeFromPlaceholder);

            if (forceThumbNailRedraw)
                _thumbNailController.RequestThumbnailRedraw();
            // Renderer is now the visible one: start any animation it owns, unless the user
            // paused the slideshow (a crossfade finishing during pause must not auto-start).
            if (!_animationsPaused)
                newRenderer.OnBecameVisible();
        });
    }

    // --- Zoom & pan ---

    public void ZoomAtPoint(ZoomDirection zoomDirection, Point zoomAnchor) =>
        SafeEnqueue(v => v.ZoomAtPoint(zoomDirection, zoomAnchor));

    /// <summary>
    /// Precision zoom (e.g., touchpad) anchored at a point: one 120-unit wheel step scales by 1.25.
    /// </summary>
    public void ZoomAtPointPrecision(double delta, Point zoomAnchor)
    {
        const double baseZoomIn = 1.25; // scale for one full mouse-wheel step
        const double wheelDelta = 120.0; // WHEEL_DELTA
        ZoomAtPointByFactor((float)Math.Pow(baseZoomIn, delta / wheelDelta), zoomAnchor);
    }

    /// <summary>
    /// Fine zoom (Shift + wheel): each notch scales by the user's FineZoomStepPercent, relative to the
    /// current scale so it feels the same on an icon and on a huge photo. Stops at 1:1 on the way past.
    /// </summary>
    public void ZoomAtPointFine(int delta, Point zoomAnchor) =>
        ZoomAtPointByFactor((float)Math.Pow(1 + AppConfig.Settings.FineZoomStepPercent / 100.0, delta / 120.0),
            zoomAnchor, stopAtOneToOne: true);

    public void ZoomAtPointByFactor(float scaleFactor, Point zoomAnchor, bool stopAtOneToOne = false)
    {
        // A no-op factor must not re-arm the continuous-zoom debounce below.
        if (scaleFactor == 1f) return;
        _pump.Enqueue(() =>
        {
            if (_currentRenderer == null) return;
            _canvasViewManager.ZoomAtPointByFactor(scaleFactor, zoomAnchor, stopAtOneToOne);

            // Mark the burst as active so the render path uses mip-based quality instead of
            // source-bitmap quality. Debounced 700ms after the last tick so Draw reverts to
            // non-animating mip selection once the zoom burst ends.
            _continuousZoomActive = true;
            _continuousZoomCts?.Cancel();
            _continuousZoomCts?.Dispose();
            _continuousZoomCts = new CancellationTokenSource();
            var token = _continuousZoomCts.Token;
            Task.Run(async () =>
            {
                try { await Task.Delay(700, token); }
                catch (TaskCanceledException) { return; }
                _pump.Enqueue(() => _continuousZoomActive = false);
            }, token);
        });
    }

    public void ZoomByKeyboard(ZoomDirection zoomDirection, Point? zoomAnchor = null)
    {
        var canvasSize = _d2dCanvas.GetSize();
        // While the user is dragging, anchor the keyboard zoom at the cursor (like wheel zoom) so the image
        // doesn't jump away from the point being dragged; otherwise fall back to the canvas centre.
        SafeEnqueue(v =>
        {
            if (zoomAnchor.HasValue)
                v.ZoomAtPoint(zoomDirection, zoomAnchor.Value);
            else
                v.ZoomAtCenter(zoomDirection, canvasSize);
        });
    }

    public void StepZoom(ZoomDirection zoomDirection, Point? zoomAnchor = null)
    {
        var canvasSize = _d2dCanvas.GetSize();
        SafeEnqueue(v => v.StepZoom(zoomDirection, canvasSize, zoomAnchor));
    }

    public void ZoomToHundred()
    {
        var canvasSize = _d2dCanvas.GetSize();
        SafeEnqueue(v => v.ZoomToHundred(canvasSize));
    }

    public void ZoomToHundred(Point anchor)
    {
        var canvasSize = _d2dCanvas.GetSize();
        SafeEnqueue(v => v.ZoomToHundred(canvasSize, anchor));
    }

    public void ZoomOutOnExit(double exitAnimationDuration)
    {
        var canvasSize = _d2dCanvas.GetSize();
        SafeEnqueue(v => v.ZoomOutOnExit(exitAnimationDuration, canvasSize));
    }

    public void FitToScreen(bool animateChange)
    {
        var canvasSize = _d2dCanvas.GetSize();
        var imageSize = _imageSize;
        SafeEnqueue(v => v.ZoomPanToFit(animateChange, imageSize, canvasSize));
    }

    public void Pan(double dx, double dy) => SafeEnqueue(v => v.Pan(dx, dy));

    public void RotateCurrentPhotoBy90(bool clockWise) => SafeEnqueue(v => v.RotateBy(clockWise ? 90 : -90));

    public void Shrug() => SafeEnqueue(v => v.Shrug());

    public async Task ChangePageAsync(NavDirection navDirection)
    {
        var canvasSize = _d2dCanvas.GetSize();
        var photoPath = _currentPhotoPath;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _pump.Enqueue(() =>
        {
            if (_currentRenderer is not IMultiPageRenderer multiPageRenderer)
            {
                tcs.TrySetResult();
                return;
            }

            var targetIndex = navDirection == NavDirection.Next
                ? multiPageRenderer.CurrentPageIndex + 1
                : multiPageRenderer.CurrentPageIndex - 1;

            if (targetIndex < 0 || targetIndex >= multiPageRenderer.PageCount)
            {
                tcs.TrySetResult();
                return;
            }

            var wantsCrossfade = _isSlideshowMode
                                 && AppConfig.Settings.EnableCrossfadeTransitions
                                 && _currentRenderer is IRenderer;

            if (!wantsCrossfade)
            {
                _ = LoadPageAndAdvanceAsync(multiPageRenderer, targetIndex, canvasSize, photoPath, tcs, installCrossfade: false);
                return;
            }

            // 1. Capture current state and freeze the current page into a snapshot.
            var outgoingRenderer = (IRenderer)_currentRenderer!;
            var outgoingViewState = CaptureViewState();
            var snapshot = CreateSnapshot(outgoingRenderer, _imageSize);

            // 2. Install the crossfade BEFORE the page advance. Incoming is the same
            //    MultiPageRenderer, still showing the old page; at Progress=0 both layers
            //    render the old page, so the user sees no change. As soon as LoadPageAsync
            //    completes, the incoming starts showing the new page and the fade takes over.
            _crossfadeAnimator = new CrossfadeAnimator(
                snapshot, outgoingRenderer, TimeSpan.FromMilliseconds(Constants.SlideshowCrossfadeDurationMs),
                outgoingViewState,
                allowMidpointSwitch: AppConfig.Settings.WaitForAnimationEnd,
                freezeMode: AppConfig.Settings.FreezeAnimationsDuringCrossfade);

            RequestInvalidate();

            // 3. Advance the page off the W2D thread.
            _ = LoadPageAndAdvanceAsync(multiPageRenderer, targetIndex, canvasSize, photoPath, tcs, installCrossfade: true);
        });

        await tcs.Task;
    }

    /// <summary>
    /// Loads a page and, when it differs in size from the one on screen, re-fits the view to it.
    /// Pages of equal size (the normal multi-page TIFF case) leave the user's zoom/pan untouched;
    /// ICO frames, which shrink from 256 px to 16 px, get a fresh fit each time.
    /// </summary>
    private async Task LoadPageAndAdvanceAsync(IMultiPageRenderer renderer, int targetIndex, Size canvasSize, string photoPath,
        TaskCompletionSource tcs, bool installCrossfade)
    {
        Size? pageSize = null;
        try
        {
            pageSize = await renderer.LoadPageAsync(targetIndex);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[LoadPageAndAdvanceAsync] LoadPageAsync failed: {ex.Message}");
        }

        _pump.Enqueue(() =>
        {
            // Renderer changed while the load was in flight — bail out. If we installed a
            // crossfade, complete it (promotes incoming to current, disposes snapshot).
            if (!ReferenceEquals(_currentRenderer, renderer))
            {
                if (installCrossfade && _crossfadeAnimator != null && _crossfadeAnimator.IsActive)
                {
                    _currentRenderer = _crossfadeAnimator.Complete();
                    _crossfadeAnimator.Dispose();
                    _crossfadeAnimator = null;
                }
                tcs.TrySetResult();
                return;
            }

            if (pageSize is not { } size)
            {
                if (installCrossfade && _crossfadeAnimator != null && _crossfadeAnimator.IsActive)
                {
                    _currentRenderer = _crossfadeAnimator.Complete();
                    _crossfadeAnimator.Dispose();
                    _crossfadeAnimator = null;
                }
                tcs.TrySetResult();
                return;
            }

            var pageIndex = renderer.CurrentPageIndex;
            var pageCount = renderer.PageCount;

            // For different-size pages (ICO 256→16) this triggers the crossfade's incoming
            // to re-fit. For equal-size pages (normal TIFF) it is a no-op.
            var shownSize = _canvasViewState.ImageRect;
            if (size.Width != shownSize.Width || size.Height != shownSize.Height)
                _canvasViewManager.SetPageSize(size, canvasSize, pageIndex == 0);

            RequestInvalidate();

            _d2dCanvas.DispatcherQueue.TryEnqueue(() =>
            {
                if (_currentPhotoPath != photoPath) return;
                _imageSize = size;
                _photoSessionState.CurrentPage = new MultiPagePosition(photoPath, pageIndex, pageCount,
                    (int)size.Width, (int)size.Height);
                OnPageChanged?.Invoke();
            });

            tcs.TrySetResult();
        });
    }

    private CanvasViewState CaptureViewState()
    {
        return new CanvasViewState
        {
            ImageRect = _canvasViewState.ImageRect,
            Mat = _canvasViewState.Mat,
            MatInv = _canvasViewState.MatInv,
            Scale = _canvasViewState.Scale,
            ImagePos = _canvasViewState.ImagePos,
            Rotation = _canvasViewState.Rotation,
            SnapTranslation = false
        };
    }

    private IRenderer? CreateSnapshot(IRenderer renderer, Size imageSize)
    {
        var rt = new CanvasRenderTarget(_d2dCanvas, (float)imageSize.Width, (float)imageSize.Height, 96);
        using (var ds = rt.CreateDrawingSession())
        {
            ds.Clear(Colors.Transparent);
            var identityState = new CanvasViewState
            {
                ImageRect = new Rect(0, 0, imageSize.Width, imageSize.Height),
                Mat = Matrix3x2.Identity,
                MatInv = Matrix3x2.Identity,
                Scale = 1f,
                ImagePos = new Point(0, 0),
                Rotation = 0
            };
            renderer.Draw(ds, identityState, CanvasImageInterpolation.Linear, false);
        }
        return new StaticImageRenderer(_d2dCanvas, rt, false, RequestInvalidate, generateMipChain: false);
    }

    // --- Win2D event loop ---

    private void D2dCanvas_CreateResources(CanvasAnimatedControl sender,
        Microsoft.Graphics.Canvas.UI.CanvasCreateResourcesEventArgs args)
    {
        // Device (re)created (first load or device loss). Drop the device-bound brush so it is
        // rebuilt lazily, and rebuild the mip chain with the current scaling quality.
        // Note: CanvasBitmaps held in the photo cache are NOT re-created here (accepted risk).
        // Runs on the W2D thread.
        _checkeredBrush?.Dispose();
        _checkeredBrush = null;
        // If we're in slideshow mode, the saved brush is also device-bound and must be dropped.
        // It will be recreated lazily when slideshow mode ends.
        _savedCheckeredBrush?.Dispose();
        _savedCheckeredBrush = null;
        _currentRenderer?.HandleScalingMethodChange();
    }

    /// <summary>
    /// Called on the W2D thread before each Draw. Drains the queue (the single UI->W2D handoff),
    /// drives animation, publishes the hit-test snapshot, and pauses when idle.
    /// </summary>
    private void D2dCanvas_Update(ICanvasAnimatedControl sender, CanvasAnimatedUpdateEventArgs args)
    {
        _pump.Drain();
        _canvasViewManager.OnUpdate();

        var animatedFrameReady = false;

        // Update crossfade progress
        if (_crossfadeAnimator != null && _crossfadeAnimator.IsActive)
        {
            _crossfadeAnimator.Update(args.Timing.ElapsedTime);
            if (!_crossfadeAnimator.IsActive)
            {
                var incoming = _crossfadeAnimator.Complete();
                _currentRenderer = incoming;
                _crossfadeAnimator.Dispose();
                _crossfadeAnimator = null;
                // Midpoint switch (WaitForAnimationEnd) may already have started the
                // incoming animation; do not restart its stopwatch — that would rewind
                // it to frame 0 right when it becomes the visible renderer.
                if (!_animationsPaused && incoming is AnimatedImageRenderer ia && !ia.HasStarted)
                    incoming.OnBecameVisible();
            }
            else if (_crossfadeAnimator.IncomingRenderer is AnimatedImageRenderer incomingAnim)
            {
                // Drive the incoming animation DURING the crossfade. Without this, frames
                // are never decoded on the incoming side: the surface stays on frame 0
                // until the crossfade completes and it becomes _currentRenderer, so the
                // new animation visibly "starts only after the fade ends" even though
                // OnBecameVisible was already called at the midpoint.
                animatedFrameReady |= incomingAnim.OnUpdate();
            }
        }

        if (_currentRenderer is AnimatedImageRenderer animRenderer)
            animatedFrameReady |= animRenderer.OnUpdate();

        lock (_hitTestLock)
        {
            _hitTestMatInv = _canvasViewState.MatInv;
            _hitTestImageRect = _canvasViewState.ImageRect;
        }

        _pump.PauseIfIdle(_canvasViewManager.PanZoomAnimationOnGoing 
            || animatedFrameReady 
            || (_crossfadeAnimator != null && _crossfadeAnimator.IsActive));
    }

    /// <summary>
    /// Called on the W2D thread to draw the current frame. Reads W2D-owned state directly — no lock.
    /// </summary>
    private void D2dCanvas_Draw(ICanvasAnimatedControl sender, CanvasAnimatedDrawEventArgs args)
    {
        args.DrawingSession.Clear(_isSlideshowMode ? Colors.Black : Colors.Transparent);

        var isAnimating = IsPanZoomAnimating;
        var drawingQuality = AppConfig.Settings.ImageScalingQuality.ToCanvasInterpolation(isAnimating);
        args.DrawingSession.Transform = _canvasViewState.Mat;

        if (_crossfadeAnimator != null && _crossfadeAnimator.IsActive)
        {
            _crossfadeAnimator.Draw(args.DrawingSession, _canvasViewState, drawingQuality, isAnimating);
        }
        else
        {
            var renderer = _currentRenderer;
            if (renderer == null) return;
            renderer.Draw(args.DrawingSession, _canvasViewState, drawingQuality, isAnimating);
        }
    }

    private void D2dCanvas_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        var newSize = args.NewSize.AdjustForDpi(_d2dCanvas);
        var previousSize = args.PreviousSize.AdjustForDpi(_d2dCanvas);
        // Consume the pending marker on the first resize either way; it only applies if this is the
        // resize it was prepared for, so a restore that never resized can't hijack a later resize.
        if (_pendingImageSizedResize is { } pending)
        {
            _pendingImageSizedResize = null;
            if (IsSameCanvasSize(newSize, pending.CanvasSize))
            {
                SafeEnqueue(v => v.HandleImageSizedWindowResize(pending.Shift, newSize));
                return;
            }
        }
        SafeEnqueue(v => v.HandleSizeChange(newSize, previousSize));
    }

    /// <summary>
    /// Returns a Task that completes when the next pan/zoom animation finishes (via the W2D-thread
    /// <see cref="CanvasViewManager.AnimationCompleted"/> event), or after <paramref name="timeoutMs"/>
    /// as a safety ceiling so the caller can never hang if the render loop drops the completion. The
    /// one-shot handler is subscribed on the W2D thread, ordered before any subsequently started
    /// animation. Used for the open-zoom (startup) and exit-zoom waits instead of a fixed delay.
    /// </summary>
    public Task WaitForPanZoomAnimationAsync(int timeoutMs)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void handler()
        {
            _canvasViewManager.AnimationCompleted -= handler;
            tcs.TrySetResult();
        }
        // Subscribe on the W2D thread so the add is ordered relative to animation ticks and the
        // permanent subscriber — no cross-thread race on the event delegate.
        _pump.Enqueue(() => _canvasViewManager.AnimationCompleted += handler);

        // Safety net: never hang if AnimationCompleted is missed. Unsubscribe back on the W2D thread.
        _ = Task.Delay(timeoutMs).ContinueWith(_ =>
        {
            if (tcs.TrySetResult())
                _pump.Enqueue(() => _canvasViewManager.AnimationCompleted -= handler);
        });
        return tcs.Task;
    }

    // --- Hit-testing ---

    public bool IsPressedOnImage(Point position)
    {
        Matrix3x2 matInv;
        Rect imageRect;
        lock (_hitTestLock)
        {
            matInv = _hitTestMatInv;
            imageRect = _hitTestImageRect;
        }
        var tp = Vector2.Transform(new Vector2((float)position.X, (float)position.Y), matInv);
        return tp.X >= imageRect.X && tp.Y >= imageRect.Y
                                   && tp.X <= imageRect.Right && tp.Y <= imageRect.Bottom;
    }

    /// <summary>True while a pan/zoom animation or continuous zoom is in progress.</summary>
    public bool IsPanZoomAnimating => _canvasViewManager.PanZoomAnimationOnGoing || _continuousZoomActive;

    /// <summary>
    /// Tries to get the axis-aligned bounds of the displayed image in physical canvas pixels.
    /// </summary>
    /// <param name="bounds">The displayed image bounds when available.</param>
    /// <returns><see langword="true"/> when valid image bounds are available; otherwise, <see langword="false"/>.</returns>
    public bool TryGetDisplayedImageBounds(out Rect bounds)
    {
        Matrix3x2 matInv;
        Rect imageRect;
        lock (_hitTestLock)
        {
            matInv = _hitTestMatInv;
            imageRect = _hitTestImageRect;
        }

        bounds = default;
        if (imageRect.Width <= 0 || imageRect.Height <= 0 || !Matrix3x2.Invert(matInv, out var mat))
            return false;

        // Rotation is in 90° steps, so two opposite corners still span the box; Rect(Point, Point)
        // sorts them into left/top/right/bottom.
        var a = Vector2.Transform(new Vector2((float)imageRect.Left, (float)imageRect.Top), mat);
        var b = Vector2.Transform(new Vector2((float)imageRect.Right, (float)imageRect.Bottom), mat);
        bounds = new Rect(new Point(a.X, a.Y), new Point(b.X, b.Y));
        return true;
    }

    /// <summary>
    /// Marks the next canvas resize as an image-sized window resize and preserves the image's screen position.
    /// </summary>
    /// <param name="canvasOriginShift">How far the canvas origin moves on screen, in physical pixels.</param>
    /// <param name="canvasWidth">The expected canvas width after the resize, in physical pixels.</param>
    /// <param name="canvasHeight">The expected canvas height after the resize, in physical pixels.</param>
    public void PrepareForImageSizedWindow(Point canvasOriginShift, double canvasWidth, double canvasHeight)
    {
        var newSize = new Size(canvasWidth, canvasHeight);
        // Same size → no SizeChanged will follow, so apply the shift now rather than leave a stale marker.
        if (IsSameCanvasSize(_d2dCanvas.GetSize(), newSize))
            SafeEnqueue(v => v.HandleImageSizedWindowResize(canvasOriginShift, newSize));
        else
            _pendingImageSizedResize = (canvasOriginShift, newSize);
    }

    // Layout rounds DIPs to physical pixels, so allow a pixel of slack.
    private static bool IsSameCanvasSize(Size a, Size b) =>
        Math.Abs(a.Width - b.Width) <= 1.5 && Math.Abs(a.Height - b.Height) <= 1.5;

    // --- Settings ---

    /// <summary>
    /// Enables or disables slideshow rendering mode. When enabled:
    /// - Canvas clears to black instead of transparent (proper background for slideshow).
    /// - Checkered background for transparent images is temporarily disabled.
    /// The previous checkered brush is saved and restored when slideshow mode ends.
    /// Safe to call multiple times; idempotent.
    /// </summary>
    public void SetSlideshowMode(bool active)
    {
        _pump.Enqueue(() =>
        {
            if (_isSlideshowMode == active) return; // Already in desired state
            _isSlideshowMode = active;

            if (active)
            {
                // Save current checkered brush and disable it for slideshow
                _savedCheckeredBrush = _checkeredBrush;
                _checkeredBrush = null;
                if (_currentRenderer != null)
                    _currentRenderer.CheckeredBrush = null;
            }
            else
            {
                // Restore checkered brush from saved state
                _checkeredBrush = _savedCheckeredBrush;
                _savedCheckeredBrush = null;
                // The renderer will pick up the restored brush on next InstallRenderer,
                // or we can force it now if a renderer is active
                if (_currentRenderer != null && _checkeredBrush != null)
                    _currentRenderer.CheckeredBrush = _checkeredBrush;
            }

            RequestInvalidate();
        });
    }

    /// <summary>
    /// Enters or exits slideshow view mode (contain for all photos, per-photo store bypassed).
    /// Captures canvas size on the UI thread; the reset itself runs on the W2D thread via the pump,
    /// strictly ordered with subsequent InstallRenderer / SetScaleAndPosition actions.
    /// </summary>
    public void SetSlideshowView(bool active, bool resetView)
    {
        var canvasSize = _d2dCanvas.GetSize();
        _pump.Enqueue(() =>
        {
            _canvasViewManager.SetSlideshowView(active, resetView, canvasSize);
            RequestInvalidate();
        });
    }
    
    /// <summary>
    /// Snapshot of the current animation state, or <c>null</c> when the current renderer is
    /// not animated or a crossfade is in flight. Reads W2D-owned state via the pump, so the
    /// Task completes on the calling thread. Used by SlideshowEngine to compute the number of
    /// full animation cycles that fit into the configured delay.
    /// </summary>
    public Task<CurrentAnimationState?> GetCurrentAnimationState()
    {
        var tcs = new TaskCompletionSource<CurrentAnimationState?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _pump.Enqueue(() =>
        {
            try
            {
                if (_crossfadeAnimator != null && _crossfadeAnimator.IsActive)
                {
                    tcs.TrySetResult(null);
                    return;
                }

                if (_currentRenderer is not AnimatedImageRenderer anim)
                {
                    tcs.TrySetResult(null);
                    return;
                }

                var duration = anim.AnimationDuration;
                if (!duration.HasValue || duration.Value <= TimeSpan.Zero)
                {
                    tcs.TrySetResult(null);
                    return;
                }

                tcs.TrySetResult(new CurrentAnimationState(
                    duration.Value, anim.ElapsedTime, !anim.IsPaused));
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
                tcs.TrySetResult(null);
            }
        });
        return tcs.Task;
    }

    /// <summary>
    /// Duration of the incoming animation, or <c>null</c> for a static photo or unknown
    /// format. While a crossfade is in flight, returns the incoming renderer's duration;
    /// otherwise the current renderer's. Used by the slideshow to compute the interval
    /// for a photo that has just become the visible one.
    /// </summary>
    public Task<TimeSpan?> GetIncomingAnimationDuration()
    {
        var tcs = new TaskCompletionSource<TimeSpan?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _pump.Enqueue(() =>
        {
            try
            {
                if (_crossfadeAnimator != null && _crossfadeAnimator.IsActive)
                    tcs.TrySetResult((_crossfadeAnimator.IncomingRenderer as AnimatedImageRenderer)?.AnimationDuration);
                else
                    tcs.TrySetResult((_currentRenderer as AnimatedImageRenderer)?.AnimationDuration);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
                tcs.TrySetResult(null);
            }
        });
        return tcs.Task;
    }

    /// <summary>
    /// Pauses the animation on the current renderer (if it is animated) and marks the canvas
    /// so a crossfade completing during the pause does not auto-start the incoming animation.
    /// </summary>
    public void PauseAnimations()
    {
        _pump.Enqueue(() =>
        {
            _animationsPaused = true;

            if (_currentRenderer is AnimatedImageRenderer currentAnim)
                currentAnim.PauseAnimation();

            if (_crossfadeAnimator != null && _crossfadeAnimator.IsActive)
            {
                _crossfadeAnimator.Pause();
                if (_crossfadeAnimator.IncomingRenderer is AnimatedImageRenderer incomingAnim)
                    incomingAnim.PauseAnimation();
            }

            RequestInvalidate();
        });
    }

    public void ResetAnimationOnCurrentRenderer()
    {
        _pump.Enqueue(() =>
        {
            if (_currentRenderer is AnimatedImageRenderer anim)
                anim.ResetToStart();
        });
    }

    /// <summary>
    /// Resumes the animation on the current renderer. If the animation had never started
    /// (e.g. the slideshow paused during the crossfade that was about to reveal it),
    /// the full playback is started from the beginning.
    /// </summary>
    public void ResumeAnimations()
    {
        _pump.Enqueue(() =>
        {
            _animationsPaused = false;

            // Freeze-mode crossfade: outgoing is already paused (frozen) and incoming
            // is parked. Do not touch either renderer — just restart the crossfade
            // progression; D2dCanvas_Update will start the incoming on Complete().
            var inFreezeCrossfade = _crossfadeAnimator != null
                                    && _crossfadeAnimator.IsActive
                                    && _crossfadeAnimator.IsFreezeMode;

            if (!inFreezeCrossfade && _currentRenderer is AnimatedImageRenderer currentAnim)
            {
                if (currentAnim.HasStarted)
                    currentAnim.ResumeAnimation();
                else
                    currentAnim.OnBecameVisible();
            }

            if (_crossfadeAnimator != null && _crossfadeAnimator.IsActive)
            {
                _crossfadeAnimator.Resume(); // restarts crossfade progress from 0%
                if (!inFreezeCrossfade
                    && _crossfadeAnimator.IncomingRenderer is AnimatedImageRenderer incomingAnim)
                {
                    if (incomingAnim.HasStarted)
                        incomingAnim.ResumeAnimation();
                    else
                        incomingAnim.OnBecameVisible();
                }
            }

            RequestInvalidate();
        });
    }

    /// <summary>
    /// Safely interrupts an active crossfade animation if one is running.
    /// Used when manual navigation occurs during a slideshow transition to prevent 
    /// race conditions and COM object lifetime crashes (Use-After-Free).
    /// </summary>
    public void InterruptCrossfade()
    {
        _pump.Enqueue(() =>
        {
            if (_crossfadeAnimator != null && _crossfadeAnimator.IsActive)
            {
                // Complete the crossfade immediately: disposes outgoing, promotes incoming to current.
                _currentRenderer = _crossfadeAnimator.Complete();
                _crossfadeAnimator.Dispose();
                _crossfadeAnimator = null;
                
                // Force an immediate redraw of the new current renderer to prevent visual glitches
                // before the next SetSource action is processed.
                if (!_animationsPaused)
                _currentRenderer.OnBecameVisible();
                RequestInvalidate();
            }
        });
    }

    /// <summary>
    /// Returns whether the canvas is currently in slideshow rendering mode.
    /// </summary>
    public bool IsSlideshowMode => _isSlideshowMode;    
    
    public void HandleCheckeredBackgroundChange() => _pump.Wake(); // wake the canvas; Draw() reads the setting live

    public void HandleImageScalingQualityChange() => _pump.Enqueue(() => _currentRenderer?.HandleScalingMethodChange());

    // --- Threading helpers ---

    /// <summary>
    /// Wakes the render loop for at least one more Update+Draw. Safe to call from any thread; used
    /// when a renderer's off-screen surface or animation frame becomes ready.
    /// </summary>
    private void RequestInvalidate() => _pump.Wake();

    /// <summary>
    /// Posts a view-manager mutation to the W2D thread, guarded by the standard
    /// "_currentRenderer == null => no-op" check every uniform forwarder needs. Callers that must
    /// capture UI-thread state (e.g. canvas size) do so before calling this and close over it in
    /// <paramref name="apply"/>.
    /// </summary>
    private void SafeEnqueue(Action<CanvasViewManager> apply)
    {
        _pump.Enqueue(() =>
        {
            if (_currentRenderer == null) return;
            apply(_canvasViewManager);
        });
    }

    // --- Zoom UI publishing ---

    private void RequestZoomUpdate()
    {
        // Capture the zoom percentage here (W2D thread) so the dispatched lambda does not read
        // W2D-owned view state from the UI thread. Coalesced: latest value wins.
        var newZoom = (int)Math.Round(_canvasViewState.Scale * 100);
        // Skip when the displayed integer is unchanged — avoids dispatching to the UI thread
        // every frame during pan animations where scale is constant.
        if (newZoom == _lastDispatchedZoomPercent) return;
        _lastDispatchedZoomPercent = newZoom;
        Volatile.Write(ref _pendingZoomPercent, newZoom);
        if (Interlocked.CompareExchange(ref _zoomPercentUiUpdatePending, 1, 0) == 0)
            _d2dCanvas.DispatcherQueue.TryEnqueue(() =>
            {
                Volatile.Write(ref _zoomPercentUiUpdatePending, 0);
                OnZoomChanged?.Invoke(Volatile.Read(ref _pendingZoomPercent));
            });
    }

    // --- Cleanup ---

    public void Dispose()
    {
        try
        {
            // Stop and join the Win2D worker thread BEFORE freeing GPU resources, so no in-flight
            // Update/Draw can observe a disposed renderer or brush. After this returns there is no
            // concurrency, so disposal needs no lock.
            _d2dCanvas.RemoveFromVisualTree();
            _d2dCanvas.CreateResources -= D2dCanvas_CreateResources;
            _d2dCanvas.Update -= D2dCanvas_Update;
            _d2dCanvas.Draw -= D2dCanvas_Draw;
            _d2dCanvas.SizeChanged -= D2dCanvas_SizeChanged;
            _continuousZoomCts?.Cancel();
            _continuousZoomCts?.Dispose();
            _canvasViewManager?.Dispose();
            _crossfadeAnimator?.Dispose();
            _crossfadeAnimator = null;
            _currentRenderer?.Dispose();
            _currentRenderer = null;
            _checkeredBrush?.Dispose();
            _checkeredBrush = null;
        }
        catch (Exception ex) { Debug.WriteLine(ex); }
    }
}
