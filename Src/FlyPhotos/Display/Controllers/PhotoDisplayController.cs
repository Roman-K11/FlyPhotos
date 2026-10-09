#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FlyPhotos.Core;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Display.State;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Services;
using Microsoft.Graphics.Canvas.UI.Xaml;
using NLog;

namespace FlyPhotos.Display.Controllers;

internal partial class PhotoDisplayController
{
    public event Action<string>? CacheStatusChanged;
    public event Action<FileDisplayDetails>? FileNameOrDetailsChanged;
    public event Action? FirstPhotoLoaded;

    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource<bool> _firstPhotoLoadedTcs = new();

    private volatile int _keyPressCounter;
    private const int ContinuousPressThreshold = 1;

    // The photo collection: Photo objects + the sorted-key snapshot. Its concurrency model (a
    // ConcurrentDictionary for lock-free reads + a volatile copy-on-write key snapshot) lives inside it.
    private readonly PhotoList _photoList = new();

    // Owns all background loading (preview/HQ/disk tiers, threads, throttling, the sliding window,
    // disk write-back). The controller keeps the photo list and navigation; it drives the cache with
    // MoveWindow and listens to its ready events.
    private readonly PrefetchCache _cache;

    private Photo _firstPhoto;
    private volatile bool _initialFileListingCompleted = false;

    private readonly CanvasAnimatedControl _d2dCanvas;
    private readonly ICanvasController _canvasController;
    private readonly IThumbnailController _thumbNailController;
    private readonly PhotoSessionState _photoSessionState;

    // --- Initialization ---

    public PhotoDisplayController(CanvasAnimatedControl d2dCanvas, ICanvasController canvasController, IThumbnailController thumbNailController,
        PhotoSessionState photoSessionState)
    {
        _d2dCanvas = d2dCanvas;
        _canvasController = canvasController;
        _thumbNailController = thumbNailController;
        _photoSessionState = photoSessionState;

        _cache = new PrefetchCache(_photoList.GetPhoto, _d2dCanvas, IsContinuousKeyPress);
        _cache.PreviewReady += OnPreviewReady;
        _cache.HqReady += OnHqReady;
        _cache.CacheStatusChanged += status => CacheStatusChanged?.Invoke(status);

        _thumbNailController.SetPhotoProvider(_photoList);
        _thumbNailController.SetPreviewLoadedProbe(_cache.IsPreviewLoaded);
        _firstPhoto = Photo.Empty();

        // Pass an explicit file list, the first file, and an external launch flag
        var thread = new Thread(() =>
        {
            DoStartupActivities(
                _photoSessionState.ExplicitFilePaths,
                _photoSessionState.FirstPhotoPath,
                _photoSessionState.FlyLaunchedExternally,
                _cts.Token);
        });
        thread.SetApartmentState(ApartmentState.STA); // This is needed for COM interaction.
        thread.Start();
    }

    public async Task LoadFirstPhoto()
    {
        ImageReader.Initialize(_d2dCanvas);

        _firstPhoto = new Photo(_photoSessionState.FirstPhotoPath);
        bool continueLoadingHq = await _firstPhoto.LoadPreviewFirstPhoto(_d2dCanvas);

        // The open-zoom animation begins on the FIRST SetSource below. Arm the completion wait now
        // so the W2D subscribe is enqueued (FIFO) before that SetSource installs/starts the animation.
        Task openZoomAnimation = AppConfig.Settings.OpenExitZoom
            ? _canvasController.WaitForPanZoomAnimationAsync(Constants.PanZoomAnimationDurationNormal * 2)
            : Task.CompletedTask;

        if (continueLoadingHq)
        {
            await SetSourceAsync(_firstPhoto, DisplayLevel.Preview);
            await _firstPhoto.LoadHqFirstPhoto(_d2dCanvas);
        }

        await SetSourceAsync(_firstPhoto, DisplayLevel.Hq);

        // Wait for the actual animation to finish rather than a fixed delay; already-complete is a no-op.
        await openZoomAnimation;
        _firstPhotoLoadedTcs.SetResult(true);
    }

    private void DoStartupActivities(
        IReadOnlyList<string> explicitFilePaths,
        string firstPhotoPath,
        bool flyLaunchedExternally,
        CancellationToken token)
    {
        try
        {
            IReadOnlyList<string> files;

            // If the app is launched as a secondary window, isolate a single photo
            if (AppConfig.Volatile.IsSecondaryInstance)
            {
                files = [firstPhotoPath];
            }
            // Picasa-style playlist: if multiple files are passed, use them directly
            else if (explicitFilePaths.Count > 1)
            {
                files = explicitFilePaths;
            }
            // Fallback: if 1 file is passed or the list is empty, start standard folder scanning
            else
            {
                files = FileDiscovery.DiscoverFiles(firstPhotoPath, flyLaunchedExternally);
            }

            _photoSessionState.PhotosCount = files.Count;
            _photoList.Initialize(files);

            _firstPhotoLoadedTcs.Task.Wait(token);

            var currentDisplayIndex = FileDiscovery.FindSelectedFileIndex(firstPhotoPath, files);
            _photoSessionState.SetCurrentPhotoKeyAndListPosition(currentDisplayIndex, currentDisplayIndex);

            _photoList.Set(_photoSessionState.CurrentPhotoKey, _firstPhoto);
            _cache.SeedHqLoaded(_photoSessionState.CurrentPhotoKey);
            _firstPhoto = Photo.Empty(); // Release the redundant reference; the object is now owned by _photoList

            _initialFileListingCompleted = true;

            _cache.MoveWindow(_photoSessionState.CurrentPhotoListPosition, _photoList.Keys, signalHqLoading: true);
            UpdateFileNameAndDetails();

            FirstPhotoLoaded?.Invoke();

            // Secondary processes do not launch background prefetch threads
            if (AppConfig.Volatile.IsSecondaryInstance) return;

            _cache.Start();
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }
    }

    // --- Cache events & display upgrade ---

    // The cache fires these on a ThreadPool thread when a load completes. The controller decides
    // whether the freshly-loaded key is the one on screen and upgrades the display if so. This is the
    // single place that used to be UpgradeImageIfNeeded + the thumbnail redraw inside the loader.
    private void OnPreviewReady(int key)
    {
        if (_photoSessionState.CurrentPhotoKey == key && _photoList.GetPhoto(key) is { } photo)
            UpgradeImageIfNeeded(photo, DisplayLevel.PlaceHolder, DisplayLevel.Preview);
        _thumbNailController.RedrawThumbNailsIfNeeded(key);
    }

    private void OnHqReady(int key)
    {
        if (_photoSessionState.CurrentPhotoKey == key && _photoList.GetPhoto(key) is { } photo)
            UpgradeImageIfNeeded(photo, DisplayLevel.Preview, DisplayLevel.Hq);
    }

    private async Task DisplayPhotoAtKey(int key, bool triggerHqCaching, bool useCrossfade = false)
    {
        if (_photoList.GetPhoto(key) is not { } photo) return;

        if (_cache.IsHqLoaded(key))
            await SetSourceAsync(photo, DisplayLevel.Hq, useCrossfade);
        else if (_cache.IsPreviewLoaded(key))
            await SetSourceAsync(photo, DisplayLevel.Preview, useCrossfade);
        else
            await SetSourceAsync(photo, DisplayLevel.PlaceHolder, useCrossfade);

        _cache.MoveWindow(_photoSessionState.CurrentPhotoListPosition, _photoList.Keys, signalHqLoading: triggerHqCaching);
    }

    private void UpgradeImageIfNeeded(Photo photo, DisplayLevel fromDisplayState,
        DisplayLevel toDisplayState)
    {
        if (_photoSessionState.CurrentDisplayLevel == fromDisplayState)
            _d2dCanvas.DispatcherQueue.TryEnqueue(() =>
            {
                _ = SetSourceAsync(photo, toDisplayState);
            });
    }

    private async Task SetSourceAsync(Photo photo, DisplayLevel displayLevel, bool useCrossfade = false)
    {
        await _canvasController.SetSource(photo, displayLevel, useCrossfade);
        UpdateFileNameAndDetails();
    }

    // --- Navigation ---

    public async Task Fly(NavDirection direction, bool wrapAround = false)
    {
        var keys = _photoList.Keys;
        if (keys.Count <= 1) return;

        // Slideshow auto-advance is not a user burst: Brake() is never called by the timer,
        // so an unconditional increment keeps IsContinuousKeyPress() true forever and parks
        // the HQ worker (PrefetchCache.HqImageCacheBuilderDoWork).
        if (!wrapAround)
        {
            Interlocked.Increment(ref _keyPressCounter);
        }

        int currentPosition = _photoSessionState.CurrentPhotoListPosition;
        if (currentPosition < 0) return;
        int newPosition = currentPosition + (direction == NavDirection.Next ? 1 : -1);

        if (wrapAround)
        {
            if (newPosition >= keys.Count) newPosition = 0;
            else if (newPosition < 0) newPosition = keys.Count - 1;
        }
        else
        {
            if (newPosition < 0 || newPosition >= keys.Count) return;
        }

        // Distance is positional, not parameter-based: a wrap (last -> first) is a large jump in the
        // list even though it originates from a +/-1 direction, and such a jump evicts the outgoing
        // bitmap exactly like a distant thumbnail click would.
        int actualDistance = Math.Abs(newPosition - currentPosition);
        bool useCrossfade = actualDistance <= SafeCrossfadeRadius();

        int newKey = keys[newPosition];
        await FlyTo(newKey, newPosition, triggerHqCaching: wrapAround, useCrossfade: useCrossfade);
    }

    public async Task FlyToFirst()
    {
        var keys = _photoList.Keys;
        if (keys.Count <= 1) return;
        await FlyTo(keys[0], 0, true);
    }

    public async Task FlyToLast()
    {
        var keys = _photoList.Keys;
        if (keys.Count <= 1) return;
        await FlyTo(keys[^1], keys.Count - 1, true);
    }

    public async Task FlyBy(int shiftBy)
    {
        var keys = _photoList.Keys;
        if (keys.Count <= 1) return;
        int currentPosition = _photoSessionState.CurrentPhotoListPosition;
        if (currentPosition < 0) return;

        Interlocked.Exchange(ref _keyPressCounter, 0);
        _cache.SignalHqLoading();

        int newPosition    = Math.Clamp(currentPosition + shiftBy, 0, keys.Count - 1);
        int actualDistance = Math.Abs(newPosition - currentPosition);
        int radius         = SafeCrossfadeRadius();
        bool useCrossfade  = actualDistance <= radius;

        Logger.Info($"FlyBy: shift={shiftBy} pos={currentPosition}->{newPosition} " +
                    $"distance={actualDistance} radius={radius} crossfade={useCrossfade}");

        await FlyTo(keys[newPosition], newPosition, triggerHqCaching: true, useCrossfade: useCrossfade);
    }
    private async Task FlyTo(int toKey, int toPosition, bool triggerHqCaching, bool useCrossfade = false)
    {
        if (!_photoList.Contains(toKey)) return;
        _photoSessionState.SetCurrentPhotoKeyAndListPosition(toKey, toPosition);
        await DisplayPhotoAtKey(_photoSessionState.CurrentPhotoKey, triggerHqCaching, useCrossfade);
    }

    public async Task Brake()
    {
        var currentKey = _photoSessionState.CurrentPhotoKey;
        if (_photoSessionState.CurrentDisplayLevel != DisplayLevel.Hq
            && _cache.IsHqLoaded(currentKey)
            && _photoList.GetPhoto(currentKey) is { } hqPhoto)
            await SetSourceAsync(hqPhoto, DisplayLevel.Hq);
        _cache.SignalHqLoading();
        _keyPressCounter = 0;
    }

    // --- Drag & Drop ---

    /// <summary>
    /// Loads an explicit list of files (e.g., from multi-select Drag & Drop).
    /// Bypasses folder discovery to create a conditional playlist, preserving the OS-provided order.
    /// </summary>
    public async Task LoadExplicitPhotoListAsync(IReadOnlyList<string> filePaths)
    {
        if (filePaths == null || filePaths.Count == 0)
        {
            Logger.Warn("LoadExplicitPhotoListAsync called with empty list");
            return;
        }

        try
        {
            _cache.ResetForNewFolder();
            _photoList.Clear();

            _photoSessionState.PhotosCount = filePaths.Count;
            _photoList.Initialize(filePaths);

            var firstPath = filePaths[0];
            var droppedPhoto = new Photo(firstPath);
            bool continueLoadingHq = await droppedPhoto.LoadPreviewFirstPhoto(_d2dCanvas);

            if (continueLoadingHq)
            {
                await SetSourceAsync(droppedPhoto, DisplayLevel.Preview);
                await droppedPhoto.LoadHqFirstPhoto(_d2dCanvas);
            }
            await SetSourceAsync(droppedPhoto, DisplayLevel.Hq);

            _photoSessionState.SetCurrentPhotoKeyAndListPosition(0, 0);
            _photoList.Set(_photoSessionState.CurrentPhotoKey, droppedPhoto);
            _cache.SeedHqLoaded(_photoSessionState.CurrentPhotoKey);

            _initialFileListingCompleted = true;
            _cache.MoveWindow(
                _photoSessionState.CurrentPhotoListPosition,
                _photoList.Keys,
                signalHqLoading: true);

            UpdateFileNameAndDetails();
            _thumbNailController.RequestThumbnailRedraw();
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }
    }

    /// <summary>
    /// Loads a photo from a new folder, using the source Explorer window (if any) to
    /// preserve its sort order, filters and search results. Falls back to a plain
    /// directory scan when the file was dragged from a non-Explorer source.
    /// </summary>
    public async Task LoadPhotoFromNewFolderAsync(string newFilePath, IntPtr sourceHwnd)
    {
        if (string.IsNullOrEmpty(newFilePath) || !File.Exists(newFilePath))
        {
            Logger.Warn($"LoadPhotoFromNewFolderAsync: invalid path '{newFilePath}'");
            return;
        }

        try
        {
            _cache.ResetForNewFolder();
            _photoList.Clear();

            // Try Explorer-aware discovery first; fall back to plain directory scan.
            IReadOnlyList<string> files = FileDiscovery.DiscoverFilesFromDragDrop(newFilePath, sourceHwnd);

            _photoSessionState.PhotosCount = files.Count;
            _photoList.Initialize(files);

            var droppedPhoto = new Photo(newFilePath);
            bool continueLoadingHq = await droppedPhoto.LoadPreviewFirstPhoto(_d2dCanvas);

            if (continueLoadingHq)
            {
                await SetSourceAsync(droppedPhoto, DisplayLevel.Preview);
                await droppedPhoto.LoadHqFirstPhoto(_d2dCanvas);
            }

            await SetSourceAsync(droppedPhoto, DisplayLevel.Hq);

            var currentIndex = FileDiscovery.FindSelectedFileIndex(newFilePath, files);
            _photoSessionState.SetCurrentPhotoKeyAndListPosition(currentIndex, currentIndex);
            _photoList.Set(_photoSessionState.CurrentPhotoKey, droppedPhoto);
            _cache.SeedHqLoaded(_photoSessionState.CurrentPhotoKey);

            _initialFileListingCompleted = true;
            _cache.MoveWindow(
                _photoSessionState.CurrentPhotoListPosition,
                _photoList.Keys,
                signalHqLoading: true);

            UpdateFileNameAndDetails();
            _thumbNailController.RequestThumbnailRedraw();
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }
    }

    // --- File info ---

    public void UpdateFileNameAndDetails()
    {
        try
        {
            var initialFileListingCompleted = _initialFileListingCompleted;
            var currentKey = _photoSessionState.CurrentPhotoKey;
            var photo = initialFileListingCompleted ? _photoList.GetPhoto(currentKey) : _firstPhoto;

            if (photo == null) return;

            string? positionText = null;
            var fileName = Path.GetFileName(photo.FilePath);
            string? dimensionText = null;

            if (initialFileListingCompleted)
            {
                var currentPosition = _photoSessionState.CurrentPhotoListPosition;
                if (currentPosition < 0) return;
                var totalFileCount = _photoList.Keys.Count;
                positionText = $"[{currentPosition + 1}/{totalFileCount}]";
            }

            var showDimension = AppConfig.Settings.ShowImageDimensions &&
                                _photoSessionState.CurrentDisplayLevel != DisplayLevel.PlaceHolder &&
                                !photo.IsVector &&
                                !photo.IsErrorScreen(_photoSessionState.CurrentDisplayLevel);

            if (showDimension)
            {
                // A multi-page photo reports the page on screen, not the whole file - ICO frames each
                // have their own size, so the file's "actual size" would be wrong on every page but the first.
                if (_photoSessionState.CurrentPage is { } page && page.Path == photo.FilePath)
                {
                    dimensionText = $"({page.Width} x {page.Height} - {page.Index + 1}/{page.Count})";
                }
                else
                {
                    var (w, h) = photo.GetActualSize();
                    dimensionText = $"({w} x {h})";
                }
            }

            FileNameOrDetailsChanged?.Invoke(new FileDisplayDetails(positionText, fileName, dimensionText));
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }
    }

    // --- RAW decode settings changed ---

    // Drops cached RAW HQ bitmaps so the new decoder settings take effect, and re-decodes them.
    // Called from the UI thread when a RAW decode setting (DecodeRawData / decoder priority) changes.
    public async Task InvalidateRawHqCache()
    {
        var currentKey = _photoSessionState.CurrentPhotoKey;
        var currentPhoto = _photoList.GetPhoto(currentKey);

        // If a RAW HQ bitmap we're about to dispose is on screen, step the display down first so the
        // renderer isn't holding a disposed CanvasBitmap. OnHqReady upgrades it back once re-decoded.
        if (currentPhoto is { IsRaw: true } &&
            _photoSessionState.CurrentDisplayLevel == DisplayLevel.Hq)
        {
            var level = _cache.IsPreviewLoaded(currentKey)
                ? DisplayLevel.Preview : DisplayLevel.PlaceHolder;
            await SetSourceAsync(currentPhoto, level);
        }

        _cache.InvalidateHqForRawFiles();
    }

    // --- Deletion ---

    public bool CanDeleteCurrentPhoto()
    {
        if (_photoList.Keys.Count == 0) return false;
        if (IsContinuousKeyPress()) return false;
        if (_photoSessionState.CurrentDisplayLevel != DisplayLevel.Hq) return false;
        return true;
    }
    public async Task<DeleteResult> DeleteCurrentPhoto()
    {
        // --- Step 1: Guard Clauses and State Capture ---
        var keyToDelete = _photoSessionState.CurrentPhotoKey;
        int currentPosition = _photoSessionState.CurrentPhotoListPosition;
        // Safety check: If the current key isn't in our sorted list, something is wrong.
        if (currentPosition < 0)
        {
            Logger.Error($"Inconsistent state: Could not find key {keyToDelete} in sorted list during deletion.");
            return new DeleteResult(false, false, "App - Inconsistent State");
        }

        if (_photoList.GetPhoto(keyToDelete) is not { } photo)
        {
            Logger.Error($"DeleteFileFromDiskAsync failed: Key {keyToDelete} not found in the collection.");
            return new DeleteResult(false, false, "App - Inconsistent State");
        }

        var delResult = await StorageOps.DeleteFileFromDisk(photo.FilePath);
        if (!delResult.DeleteSuccess) return delResult;

        // --- Step 2: Determine the Next Photo to Display ---
        var currentKeys = _photoList.Keys; // capture snapshot before mutating
        int nextPosition = (currentPosition >= currentKeys.Count - 1) ? currentPosition - 1 : currentPosition;

        // --- Step 3: Remove from the collection (drops the dictionary entry and republishes the snapshot) ---
        var deletedPhoto = _photoList.RemoveAt(currentPosition);
        _cache.Evict(keyToDelete);

        // --- Step 4: Navigate to the New Photo or Handle Empty State ---
        var updatedKeys = _photoList.Keys;
        if (updatedKeys.Count > 0)
        {
            await FlyTo(updatedKeys[nextPosition], nextPosition, true);
            // --- Step 5: Clean Up Resources ---
            deletedPhoto?.Dispose();
            return new DeleteResult(true, false);
        }
        else
        {
            // TODO - Cleanup properly. If we call dispose now, the zoom out animation during
            // app close will crash as the draw call will try to display disposed canvas bitmaps.
            return new DeleteResult(true, true);
        }
    }

    // --- Rename ---

    public bool CanRenameCurrentPhoto()
    {
        if (_photoList.Keys.Count == 0) return false;
        if (IsContinuousKeyPress()) return false;
        if (_photoSessionState.CurrentDisplayLevel != DisplayLevel.Hq) return false;
        return true;
    }

    public async Task<RenameResult> RenameCurrentPhoto(string newFileName)
    {
        var currentKey = _photoSessionState.CurrentPhotoKey;
        if (_photoList.GetPhoto(currentKey) is not { } photo)
        {
            Logger.Error($"RenameCurrentPhoto failed: Key {currentKey} not found in the collection.");
            return new RenameResult(false, "App - Inconsistent State");
        }

        var newPath = Path.Combine(Path.GetDirectoryName(photo.FilePath) ?? "", newFileName);
        var result = await StorageOps.RenameFileOnDisk(photo.FilePath, newPath);
        if (result.Success)
        {
            photo.Rename(newPath);
            UpdateFileNameAndDetails();
        }
        return result;
    }

    // --- Clipboard ---

    public Task CopyFileToClipboardAsync()
    {
        if (_photoList.GetPhoto(_photoSessionState.CurrentPhotoKey) is not { } photo)
            return Task.CompletedTask;
        return PhotoClipboard.CopyToClipboardAsync(photo, _photoSessionState.CurrentDisplayLevel);
    }

    // --- Queries ---

    private bool IsContinuousKeyPress() => _keyPressCounter > ContinuousPressThreshold;

    public bool IsSinglePhoto() => _photoList.Count <= 1;

    /// <summary>
    /// Maximum navigation distance (in list positions) at which starting a crossfade is safe.
    /// Beyond this, the outgoing photo may be evicted from the HQ or Preview cache window by
    /// PrefetchCache.MoveWindow -> SyncCacheTier before the animator installs, and the first
    /// Draw would then touch a disposed CanvasBitmap (Win2D -> STATUS_STOWED_EXCEPTION 0xc000027b).
    /// Bounded by the tighter of the two cache windows, with a floor of 1 so adjacent navigation
    /// always animates even if the user configures zero-sided caches.
    /// </summary>
    private static int SafeCrossfadeRadius()
    {
        var hq      = AppConfig.Settings.CacheSizeOneSideHqImages;
        var preview = AppConfig.Settings.CacheSizeOneSidePreviews;
        return Math.Max(1, Math.Min(hq, preview));
    }

    // Before the initial file listing completes, CurrentPhotoKey is still its default (0), which
    // does not necessarily correspond to the first photo's real position in the sorted list (e.g.
    // it isn't 0 whenever the opened file isn't alphabetically first). Mirror the same fallback
    // UpdateFileNameAndDetails uses so callers see the actual on-screen file during that window.
    public string GetFullPathCurrentFile() =>
        _initialFileListingCompleted ? _photoList[_photoSessionState.CurrentPhotoKey].FilePath : _firstPhoto.FilePath;

    /// <summary>Whether the on-screen photo is a RAW file. Lock-free read; safe to call cross-thread.</summary>
    public bool CurrentPhotoIsRaw =>
        _photoList.GetPhoto(_photoSessionState.CurrentPhotoKey) is { IsRaw: true };

    // --- Cleanup ---

    public void Dispose()
    {
        _cts.Cancel();
        _firstPhotoLoadedTcs.TrySetCanceled();
        _cache.Dispose();
        _cts.Dispose();
        Logger.Info("PhotoDisplayController disposed.");
    }
}
