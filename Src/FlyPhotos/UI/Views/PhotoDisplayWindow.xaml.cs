#nullable enable
using System.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using FlyPhotos.Core;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.Controllers;
using FlyPhotos.Display.State;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Infra.Interop;
using FlyPhotos.Infra.Localization;
using FlyPhotos.Infra.Utils;
using FlyPhotos.Services;
using FlyPhotos.Services.ExternalAppListing;
using FlyPhotos.UI.Actions;
using FlyPhotos.UI.Behaviors;
using FlyPhotos.UI.Controls;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using NLog;
using WinUIEx;

namespace FlyPhotos.UI.Views;

public sealed partial class PhotoDisplayWindow : Microsoft.UI.Xaml.Window
{
    #region Fields

    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private const int MinWindowWidth = 400;
    private const int MinWindowHeight = 300;

    private readonly CanvasController _canvasController;
    private readonly ThumbNailController _thumbNailController;
    private readonly PhotoDisplayController _photoController;

    private Settings? _settingWindow;

    private readonly SingleFlightGate _shortcutsGate = new();
    private readonly SingleFlightGate _moreMenuGate = new();
    private readonly IntPtr _hwnd;
    private readonly PointerEventHandler _pointerReleasedHandler;
    private ShortcutsFlyoutControl? _shortcutsControl;
    private FileActionDelete? _fileActionDelete;
    private FileActionRename? _fileActionRename;
    private readonly long _backIsPressedToken;
    private readonly long _nextIsPressedToken;
    private readonly long _edgePrevIsPressedToken;
    private readonly long _edgeNextIsPressedToken;
    private readonly DispatcherTimer _wheelScrollBrakeTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private PointerUpdateKind _lastPointerDownKind;
    private readonly SideButtonNavBehavior _sideButtonNav = null!;

    private Dictionary<CommandId, Func<Task>> _commands = null!;
    private Dictionary<KeyChord, CommandId> _routes = ShortcutCatalog.Resolve();
    private SettingsSingleton? _settingsSingleton;

    /// <summary>The key currently held down on a navigation burst, so key-up brakes on whatever
    /// chord is bound to Next/Prev rather than on a hard-coded Left/Right.</summary>
    private VirtualKey _burstKey = VirtualKey.None;

    private bool _cacheStatusExpanded;

    private readonly OpacityFader _opacityFader;
    private readonly InactivityFader _inactivityFader;
    private readonly InactivityFader _folderNameFader;
    private readonly MouseAutoHider _mouseAutoHider;
    private readonly WindowCaptionButtonFader _captionButtonFader;
    private readonly EdgeNavArrowFader _edgeNavArrowFader;
    private readonly CaptionScrimFader _captionScrimFader;
    private readonly WindowPlacementManager _windPlacementManager;
    private readonly WindowFullScreenManager _windFullScreenManager;
    private readonly WindowAppearanceManager _windAppearanceManager;
    private readonly CtrlDragWindowMover _ctrlDragWindowMover;

    private bool _loadingStarted;
    private bool _isClosing;
    // --- Slideshow state ---
    private SlideshowEngine? _slideshowEngine;
    // Tracks whether the window was in full-screen mode before the slideshow started,
    // so we can restore that state when the slideshow ends.
    private bool _wasFullScreenBeforeSlideshow;
    // True when the slideshow was playing when the window was minimized. Used to decide
    // whether to Resume() on restore, so a user-set pause is not overridden by the
    // minimize/restore cycle. Reset to false on the first RestoredFromMinimize.
    private bool _slideshowWasPlayingBeforeMinimize;
    // Accumulators for smooth scrolling
    private int _verticalDeltaAccumulator;
    private int _horizontalDeltaAccumulator;

    // For Dragging
    private Point _lastPoint;
    private bool _isDragging;

    // Last double tapped tick count, used to differentiate single/double taps
    private long _lastDoubleTappedAt;

    // For Right Click Zoom
    private readonly DispatcherTimer _rightClickZoomHoldTimer = new() { Interval = TimeSpan.FromMilliseconds(1000) };
    private readonly DispatcherTimer _rightClickZoomRepeatTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    // True for as long as the right button is physically held; guards a Tick that was already
    // queued on the dispatcher at the moment the button is released from acting on stale state.
    private bool _isRightClickHeld;
    private Point _rightClickPosition;

    #endregion

    #region Construction & Init

    public PhotoDisplayWindow(IReadOnlyList<string> firstPhotoPaths, bool extLaunch)
    {
        InitializeComponent();
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        D2dCanvasThumbNail.Height = AppConfig.Settings.ThumbnailSize;

        Title = "FlyPhotos";
        Util.SetWindowIcon(this);

        (AppWindow.Presenter as OverlappedPresenter)?.PreferredMinimumWidth = MinWindowWidth;
        (AppWindow.Presenter as OverlappedPresenter)?.PreferredMinimumHeight = MinWindowHeight;

        _windAppearanceManager = new WindowAppearanceManager(this, AppConfig.Settings.WindowBackdrop);
        _windAppearanceManager.SetupTransparentTitleBar(AppTitlebar);

        DispatcherQueue.EnsureSystemDispatcherQueue();

        // Initialize state supporting both sequential discovery and explicit playlists
        var photoSessionState = new PhotoSessionState 
        { 
            FirstPhotoPath = firstPhotoPaths.FirstOrDefault() ?? string.Empty, 
            ExplicitFilePaths = firstPhotoPaths,
            FlyLaunchedExternally = extLaunch 
        };
        _thumbNailController = new ThumbNailController(D2dCanvasThumbNail, photoSessionState);
        _canvasController = new CanvasController(D2dCanvas, _thumbNailController, photoSessionState);
        _photoController = new PhotoDisplayController(D2dCanvas, _canvasController, _thumbNailController, photoSessionState);
        _photoController.CacheStatusChanged += PhotoController_CacheStatusChanged;
        _photoController.FileNameOrDetailsChanged += PhotoController_FileNameOrDetailsChanged;
        _photoController.FirstPhotoLoaded += OnFirstPhotoLoaded;
        _canvasController.OnZoomChanged += CanvasController_OnZoomChanged;
        _canvasController.OnFitToScreenStateChanged += CanvasController_OnFitToScreenStateChanged;
        _canvasController.OnOneToOneStateChanged += CanvasController_OnOneToOneStateChanged;
        _canvasController.OnMutliPagePhotoLoaded += CanvasController_OnMultiPagePhotoLoaded;
        _canvasController.OnPageChanged += CanvasController_OnPageChanged;
        _thumbNailController.ThumbnailClicked += Thumbnail_Clicked;

        TxtFileName.Text = Path.GetFileName(firstPhotoPaths.FirstOrDefault() ?? string.Empty);
        BorderTxtFileName.Visibility = AppConfig.Settings.ShowFileName ? Visibility.Visible : Visibility.Collapsed;
        ButtonExpander.Visibility = AppConfig.Settings.ShowCacheStatus ? Visibility.Visible : Visibility.Collapsed;

        // The canvas/photo and keyboard navigation must never mirror, regardless of app
        // language or ambient system FlowDirection.
        RtlLayoutBehavior.ForceLeftToRight((FrameworkElement)Content);
        RtlLayoutBehavior.ApplyFlowDirection(ButtonMoreMenuFlyout, AppConfig.Settings.Language);

        AppWindow.Closing += PhotoDisplayWindow_Closing;
        Closed += PhotoDisplayWindow_Closed;

        D2dCanvas.CreateResources += D2dCanvas_CreateResources;
        D2dCanvas.PointerPressed += D2dCanvas_PointerPressed;
        D2dCanvas.PointerMoved += D2dCanvas_PointerMoved;
        D2dCanvas.PointerReleased += D2dCanvas_PointerReleased;
        D2dCanvas.DoubleTapped += D2dCanvas_DoubleTapped;
        D2dCanvas.PointerWheelChanged += D2dCanvas_PointerWheelChanged;
        // Touchscreen pan/pinch (#246). Mouse and pen stay on the pointer handlers above.
        D2dCanvas.ManipulationMode = ManipulationModes.TranslateX | ManipulationModes.TranslateY | ManipulationModes.Scale;
        D2dCanvas.ManipulationStarted += D2dCanvas_ManipulationStarted;
        D2dCanvas.ManipulationDelta += D2dCanvas_ManipulationDelta;
        D2dCanvas.Tapped += D2dCanvas_Tapped;

        D2dCanvasThumbNail.PointerWheelChanged += ThumbNail_PointerWheelChanged;

        MainLayout.Loaded += MainLayout_Loaded;
        MainLayout.KeyDown += HandleKeyDown;
        MainLayout.KeyUp += HandleKeyUp;

        // ButtonBase marks PointerReleased as handled before bubbling, so a plain
        // XAML += subscription on MainLayout never fires. Register with
        // handledEventsToo: true to see it anyway.
        _pointerReleasedHandler = MainLayout_PointerReleased;
        MainLayout.AddHandler(UIElement.PointerReleasedEvent,
            _pointerReleasedHandler,
            handledEventsToo: true);

        _backIsPressedToken = ButtonBack.RegisterPropertyChangedCallback(ButtonBase.IsPressedProperty, ButtonBackNext_IsPressedChanged);
        _nextIsPressedToken = ButtonNext.RegisterPropertyChangedCallback(ButtonBase.IsPressedProperty, ButtonBackNext_IsPressedChanged);
        _edgePrevIsPressedToken = EdgeButtonPrev.RegisterPropertyChangedCallback(ButtonBase.IsPressedProperty, ButtonBackNext_IsPressedChanged);
        _edgeNextIsPressedToken = EdgeButtonNext.RegisterPropertyChangedCallback(ButtonBase.IsPressedProperty, ButtonBackNext_IsPressedChanged);

        _wheelScrollBrakeTimer.Tick += WheelScrollBrakeTimer_Tick;
        _rightClickZoomHoldTimer.Tick += RightClickZoomHoldTimer_Tick;
        _rightClickZoomRepeatTimer.Tick += RightClickZoomRepeatTimer_Tick;

        _sideButtonNav = new SideButtonNavBehavior(
            MainLayout,
            dir => _photoController.Fly(dir),
            () => _photoController.Brake(),
            () => AppConfig.Settings.MouseFwdBackBehavior == MouseFwdBackBehavior.StepZoom,
            () => AppConfig.Settings.SwapMouseFwdBack);
        _opacityFader = new OpacityFader([BorderButtonPanel, SlideshowToolbar, D2dCanvasThumbNail, BorderTxtFileName], MainLayout, BottomPanel, AppConfig.Settings.AutoFade);
        _inactivityFader = new InactivityFader(BorderTxtZoom);
        _folderNameFader = new InactivityFader(BorderTxtFolderName, hideDelayMs: 1500);
        _mouseAutoHider = new MouseAutoHider(MainLayout, AppConfig.Settings.AutoHideMouse, TimeSpan.FromSeconds(1));
        // Create the full-screen manager BEFORE the placement manager: the placement
        // manager holds a reference to it and calls PrepareForMinimize / RestoreFromMinimize
        // from WM_SYSCOMMAND / WM_SIZE handlers. Creating the placement manager first
        // would pass null and leave every minimize/restore hook dead.
        _windFullScreenManager = new WindowFullScreenManager(this);
        _windPlacementManager = new WindowPlacementManager(this, AppConfig.Settings.WindowState, _windFullScreenManager);
        _captionButtonFader = new WindowCaptionButtonFader(AppWindow.TitleBar, MainLayout, AppConfig.Settings.AutoHideCaptionButtons, ButtonFullScreenClose);
        _edgeNavArrowFader = new EdgeNavArrowFader(MainLayout, EdgeButtonPrev, EdgeButtonNext, EdgeNavArrowsWanted());
        _captionScrimFader = new CaptionScrimFader(MainLayout, CaptionScrim, CaptionScrimTop, CaptionScrimBottom,
            AppWindow, _windAppearanceManager.CaptionButtonForeground);
        _windAppearanceManager.CaptionButtonForegroundChanged += WindAppearanceManager_CaptionButtonForegroundChanged;
        // Drag-to-move-window is no longer a setting. Enabled stays on the mover so the
        // toggle can come back without touching this class.
        _ctrlDragWindowMover = new CtrlDragWindowMover(D2dCanvas, AppWindow, enabled: true);
        _ctrlDragWindowMover.IsOnBackground = pos => !_canvasController.IsPressedOnImage(pos.AdjustForDpi(D2dCanvas));
        _windFullScreenManager.FullScreenToggled += WindFullScreenManager_FullScreenToggled;
        _windFullScreenManager.Minimized += WindFullScreenManager_Minimized;
        _windFullScreenManager.RestoredFromMinimize += WindFullScreenManager_RestoredFromMinimize;
        // Initialize the slideshow engine. The state-changed callback keeps the UI
        // (pause indicator, button icon) in sync with the engine's state.
        _slideshowEngine = new SlideshowEngine(
            DispatcherQueue,
            _photoController,
            _canvasController,
            OnSlideshowStateChanged);
        _windFullScreenManager.TransitionStarted += OnWindowTransitionStarted;
        _windFullScreenManager.TransitionCompleted += OnWindowTransitionCompleted;
        InitCommands();
    }

    private static Func<Task> Act(Action a) => () =>
    {
        a();
        return Task.CompletedTask;
    };

    /// <summary>
    /// What each command does. The chords that reach them come from <see cref="ShortcutCatalog"/>,
    /// so this table says nothing about keys. The handlers stay closures over window-local state
    /// (<see cref="CurrentDragAnchor"/>, ButtonFullScreenClose, ExifInfoPanel, the gates) rather
    /// than becoming command objects that would each need the window injected into them.
    /// </summary>
    private void InitCommands()
    {
        _commands = new Dictionary<CommandId, Func<Task>>
        {
            // File operations
            [CommandId.CopyPhoto] = () => _photoController.CopyFileToClipboardAsync(),
            [CommandId.DeletePhoto] = DeleteCurrentlyDisplayedPhoto,
            [CommandId.RenamePhoto] = ShowRenameFlyoutAsync,
            [CommandId.ShowInExplorer] = Act(OpenFileInExplorer),
            [CommandId.SharePhoto] = Act(() => FileShareDialogService.ShareFile(this, _photoController.GetFullPathCurrentFile())),
            [CommandId.PrintPhoto] = Act(() => Util.PrintFile(_photoController.GetFullPathCurrentFile())),
            [CommandId.MoreActionsMenu] = ShowMoreMenuAsync,
            [CommandId.MinimizeWindow] = Act(() => _windFullScreenManager.Minimize()),

            // Window
            [CommandId.CloseApp] = HandleCloseOrExitFullScreen,
            [CommandId.FullScreen] = Act(() => _windFullScreenManager.ToggleFullScreen(ButtonFullScreenClose)),
            [CommandId.MaximizeRestore] = Act(ToggleMaximizeRestore),
            [CommandId.ToggleSlideshow] = Act(ToggleSlideshow),
            [CommandId.SlideshowPause] = Act(ToggleSlideshowPause),

            // Photo navigation
            [CommandId.NextPhoto] = async () => { await _photoController.Fly(NavDirection.Next); _slideshowEngine?.ResetTimer(); },
            [CommandId.PrevPhoto] = async () => { await _photoController.Fly(NavDirection.Prev); _slideshowEngine?.ResetTimer(); },
            [CommandId.FirstPhoto] = async () => { await _photoController.FlyToFirst(); _slideshowEngine?.ResetTimer(); },
            [CommandId.LastPhoto] = async () => { await _photoController.FlyToLast(); _slideshowEngine?.ResetTimer(); },
            [CommandId.NextFolder] = () => FlyToSiblingFolderAsync(NavDirection.Next),
            [CommandId.PrevFolder] = () => FlyToSiblingFolderAsync(NavDirection.Prev),

            // Multi-page navigation
            [CommandId.NextPage] = Act(() => _canvasController.ChangePage(NavDirection.Next)),
            [CommandId.PrevPage] = Act(() => _canvasController.ChangePage(NavDirection.Prev)),

            // Zoom
            [CommandId.ZoomIn] = Act(() => _canvasController.ZoomByKeyboard(ZoomDirection.In, CurrentDragAnchor())),
            [CommandId.ZoomOut] = Act(() => _canvasController.ZoomByKeyboard(ZoomDirection.Out, CurrentDragAnchor())),
            [CommandId.StepZoomIn] = Act(() => _canvasController.StepZoom(ZoomDirection.In, CurrentDragAnchor())),
            [CommandId.StepZoomOut] = Act(() => _canvasController.StepZoom(ZoomDirection.Out, CurrentDragAnchor())),

            // Pan
            [CommandId.PanUp] = Act(() => _canvasController.Pan(0, -20)),
            [CommandId.PanDown] = Act(() => _canvasController.Pan(0, 20)),
            [CommandId.PanLeft] = Act(() => _canvasController.Pan(-20, 0)),
            [CommandId.PanRight] = Act(() => _canvasController.Pan(20, 0)),

            // Rotate
            [CommandId.RotateLeft] = Act(() => _canvasController.RotateCurrentPhotoBy90(false)),
            [CommandId.RotateRight] = Act(() => _canvasController.RotateCurrentPhotoBy90(true)),

            // View
            [CommandId.FitToWindow] = Act(() => _canvasController.FitToScreen(true)),
            [CommandId.ActualSize] = Act(() => _canvasController.ZoomToHundred()),

            // File properties
            [CommandId.FileProperties] = Act(() => Util.ShowFileProperties(_photoController.GetFullPathCurrentFile())),
            [CommandId.FileDetails] = Act(() => Util.ShowFileProperties(_photoController.GetFullPathCurrentFile(), true)),
            [CommandId.PhotoInfoPanel] = Act(() => ExifInfoPanel.Toggle(_photoController.GetFullPathCurrentFile())),

            // External apps
            [CommandId.OpenWithPanel] = ShowShortcutsPanelAsync,
            [CommandId.OpenWithApp1] = () => LaunchExternalAppAsync(0),
            [CommandId.OpenWithApp2] = () => LaunchExternalAppAsync(1),
            [CommandId.OpenWithApp3] = () => LaunchExternalAppAsync(2),
            [CommandId.OpenWithApp4] = () => LaunchExternalAppAsync(3)
        };

#if DEBUG
        ShortcutCatalog.AssertConsistent(_commands.Keys);
#endif
    }

    #endregion

    #region Window Lifecycle & Closing

    private async void PhotoDisplayWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        args.Cancel = true;
        await AnimatePhotoDisplayWindowClose();
    }

    private async void ButtonFullScreenClose_Click(object sender, RoutedEventArgs e) =>
        await AnimatePhotoDisplayWindowClose();

    private void PhotoDisplayWindow_Closed(object sender, WindowEventArgs args)
    {
        ButtonBack.UnregisterPropertyChangedCallback(ButtonBase.IsPressedProperty, _backIsPressedToken);
        ButtonNext.UnregisterPropertyChangedCallback(ButtonBase.IsPressedProperty, _nextIsPressedToken);
        EdgeButtonPrev.UnregisterPropertyChangedCallback(ButtonBase.IsPressedProperty, _edgePrevIsPressedToken);
        EdgeButtonNext.UnregisterPropertyChangedCallback(ButtonBase.IsPressedProperty, _edgeNextIsPressedToken);
        _wheelScrollBrakeTimer.Stop();
        _wheelScrollBrakeTimer.Tick -= WheelScrollBrakeTimer_Tick;
        _rightClickZoomHoldTimer.Stop();
        _rightClickZoomHoldTimer.Tick -= RightClickZoomHoldTimer_Tick;
        _rightClickZoomRepeatTimer.Stop();
        _rightClickZoomRepeatTimer.Tick -= RightClickZoomRepeatTimer_Tick;
        _sideButtonNav.Detach();
        _edgeNavArrowFader.Enabled = false;

        AppWindow.Closing -= PhotoDisplayWindow_Closing;

        _photoController.FirstPhotoLoaded -= OnFirstPhotoLoaded;
        _photoController.CacheStatusChanged -= PhotoController_CacheStatusChanged;
        _photoController.FileNameOrDetailsChanged -= PhotoController_FileNameOrDetailsChanged;

        _canvasController.OnZoomChanged -= CanvasController_OnZoomChanged;
        _canvasController.OnFitToScreenStateChanged -= CanvasController_OnFitToScreenStateChanged;
        _canvasController.OnOneToOneStateChanged -= CanvasController_OnOneToOneStateChanged;
        _canvasController.OnMutliPagePhotoLoaded -= CanvasController_OnMultiPagePhotoLoaded;
        _canvasController.OnPageChanged -= CanvasController_OnPageChanged;

        _thumbNailController.ThumbnailClicked -= Thumbnail_Clicked;

        D2dCanvas.CreateResources -= D2dCanvas_CreateResources;
        D2dCanvas.PointerPressed -= D2dCanvas_PointerPressed;
        D2dCanvas.PointerMoved -= D2dCanvas_PointerMoved;
        D2dCanvas.PointerReleased -= D2dCanvas_PointerReleased;
        D2dCanvas.DoubleTapped -= D2dCanvas_DoubleTapped;
        D2dCanvas.PointerWheelChanged -= D2dCanvas_PointerWheelChanged;
        D2dCanvas.ManipulationStarted -= D2dCanvas_ManipulationStarted;
        D2dCanvas.ManipulationDelta -= D2dCanvas_ManipulationDelta;
        D2dCanvas.Tapped -= D2dCanvas_Tapped;

        D2dCanvasThumbNail.PointerWheelChanged -= ThumbNail_PointerWheelChanged;

        MainLayout.Loaded -= MainLayout_Loaded;
        MainLayout.KeyDown -= HandleKeyDown;
        MainLayout.KeyUp -= HandleKeyUp;
        MainLayout.RemoveHandler(UIElement.PointerReleasedEvent,
            _pointerReleasedHandler);

        _windFullScreenManager.FullScreenToggled -= WindFullScreenManager_FullScreenToggled;
        _windFullScreenManager.Minimized -= WindFullScreenManager_Minimized;
        _windFullScreenManager.RestoredFromMinimize -= WindFullScreenManager_RestoredFromMinimize;
        _windFullScreenManager.TransitionStarted -= OnWindowTransitionStarted;
        _windFullScreenManager.TransitionCompleted -= OnWindowTransitionCompleted;
        _windAppearanceManager.CaptionButtonForegroundChanged -= WindAppearanceManager_CaptionButtonForegroundChanged;
        _captionScrimFader.Dispose();

        _canvasController.Dispose();
        _slideshowEngine?.Dispose();
        _slideshowEngine = null;
        _thumbNailController.Dispose();
        _photoController.Dispose();
        _opacityFader.Dispose();
        _inactivityFader.Dispose();
        _folderNameFader.Dispose();
        _mouseAutoHider.Dispose();
        _ctrlDragWindowMover.Dispose();
        DiskCacherWithSqlite.Shutdown();

        _windAppearanceManager.Dispose();
        _windPlacementManager.Dispose();
    }

    private void WindFullScreenManager_FullScreenToggled(bool isFullScreen)
    {
        _windPlacementManager.PauseTracking = isFullScreen;
        _captionButtonFader.IsFullScreen = isFullScreen;
        _captionScrimFader.IsFullScreen = isFullScreen;
    }

    /// <summary>
    /// Pauses the slideshow when the window is minimized, so its timer does not keep
    /// advancing in the background. Fires from both the MinimizeWindow hotkey and the
    /// system minimize path, after the presenter has been moved out of full-screen.
    /// The manual-pause state is preserved: only IsPlaying slideshows are paused here.
    /// </summary>
    private void WindFullScreenManager_Minimized()
    {
        if (_slideshowEngine is { IsPlaying: true })
        {
            _slideshowWasPlayingBeforeMinimize = true;
            _slideshowEngine.Pause();
        }
    }

    /// <summary>
    /// Resumes the slideshow after the window is restored from minimize, but only if it
    /// was actually playing before the minimize. When the slideshow was running from
    /// full-screen, the full-screen presenter has already been rebuilt by the time this
    /// fires, so the resume lands in the same visual state the user left.
    /// </summary>
    private void WindFullScreenManager_RestoredFromMinimize()
    {
        if (!_slideshowWasPlayingBeforeMinimize) return;
        _slideshowWasPlayingBeforeMinimize = false;
        if (_slideshowEngine is { State: SlideshowEngine.SlideshowState.Paused })
            _slideshowEngine.Resume();
    }

    /// <summary>
    /// Hides the canvas immediately before a window state transition
    /// (Maximize, Restore, FullScreen, Minimize) to prevent rendering artifacts
    /// such as layout lag, misalignment, or viewport jumps during the transition.
    /// Uses Opacity instead of Visibility to avoid triggering a full layout pass.
    /// </summary>
    private void OnWindowTransitionStarted()
    {
        D2dCanvas.Opacity = 0;
    }

    /// <summary>
    /// Restores the DirectX canvas visibility after the window state transition
    /// has fully settled. Called via DispatcherQueue to ensure WinUI 3 and DWM
    /// have completed their layout and presenter swap operations.
    /// </summary>
    private void OnWindowTransitionCompleted()
    {
        D2dCanvas.Opacity = 1;
    }
    private void WindAppearanceManager_CaptionButtonForegroundChanged(Color glyphColor) =>
        _captionScrimFader.GlyphColor = glyphColor;

    private void ToggleMaximizeRestore()
    {
        if (_windFullScreenManager.IsMaximizedOrFullScreen)
            _windFullScreenManager.Restore(ButtonFullScreenClose);
        else
            _windFullScreenManager.Maximize();
    }

    // --- Slideshow implementation ---

    /// <summary>
    /// Toggles slideshow mode on/off.
    /// - When starting: enters full-screen (if not already), hides the toolbar,
    ///   enables slideshow rendering (black background, no checkered pattern),
    ///   and starts the slide timer.
    /// - When stopping: stops the timer, restores the toolbar, restores the
    ///   canvas rendering mode, and returns the window to the state it was in
    ///   before the slideshow started.
    /// Silently ignored when only a single photo is loaded.
    /// </summary>
    private void ToggleSlideshow()
    {
        if (_slideshowEngine == null) return;

        // Single-photo guard: slideshow requires at least two photos to be meaningful.
        if (_photoController.IsSinglePhoto()) return;

        if (_slideshowEngine.IsActive)
        {
            StopSlideshow();
        }
        else
        {
            StartSlideshow();
        }
    }

    /// <summary>
    /// Starts the slideshow. Captures the current window state, enters full-screen,
    /// hides the toolbar, enables slideshow rendering, and starts the engine.
    /// </summary>
    private void StartSlideshow()
    {
        if (_slideshowEngine == null) return;

        // Remember the window state so we can restore it on exit.
        _wasFullScreenBeforeSlideshow = _windFullScreenManager.IsFullScreen;

        // Enter full-screen if not already there.
        if (!_wasFullScreenBeforeSlideshow)
        {
            _windFullScreenManager.ToggleFullScreen(ButtonFullScreenClose);
            // Wait for the transition to complete before starting the slideshow
            // This ensures the canvas is properly sized for full-screen
            DispatcherQueue.TryEnqueue(async () =>
            {
                await Task.Delay(100);
                try { StartSlideshowEngine(); }
                catch (Exception ex)
                {
                    Logger.Error(ex, "StartSlideshowEngine failed");
                    // Roll back the UI to non-slideshow state so the user is not stuck
                    // with the slideshow toolbar and a frozen photo.
                    try { StopSlideshow(); } catch (Exception inner) { Logger.Error(inner, "Rollback failed"); }
                }
            });
        }
        else
        {
            StartSlideshowEngine();
        }
    }

    private void StartSlideshowEngine()
    {
        if (_slideshowEngine == null) return;
        
        _canvasController.SetSlideshowMode(true);
        _canvasController.SetSlideshowView(true, resetView: true);

        // Hide canvas for a split second to hide the old frame while the pump applies the reset.
        // ResetAnimationOnCurrentRenderer is now invoked inside SlideshowEngine.Start(),
        // so it can capture the exact tick origin for freeze-mode alignment.
        D2dCanvas.Opacity = 0;
        DispatcherQueue.TryEnqueue(() => D2dCanvas.Opacity = 1);

        BorderButtonPanel.Visibility = Visibility.Collapsed;
        SlideshowToolbar.Visibility = Visibility.Visible;

        _opacityFader.ForceAutoHide = true;
        _opacityFader.Enabled = true;
        _opacityFader.ForceHide();

        BorderTxtZoom.Visibility = Visibility.Collapsed;

        ButtonSlideshow.Content = "\uE769";
        ButtonSlideshow.IsChecked = true;
        BorderPauseIndicator.Visibility = Visibility.Collapsed;

        _slideshowEngine.Start();
    }

    /// <summary>
    /// Stops the slideshow. Stops the engine, restores the toolbar, restores the
    /// canvas rendering mode, and returns the window to its pre-slideshow state.
    /// </summary>
    private void StopSlideshow()
    {
        if (_slideshowEngine == null) return;

        // Stop the engine (stops the timer, disposes ExecutionStateBlock).
        _slideshowEngine.Stop();

        // Restore the canvas rendering mode (transparent background, checkered pattern).
        _canvasController.SetSlideshowMode(false);

        // Clear the slideshow view flag only. Do NOT reset the view here: the subsequent
        // Restore() (when leaving fullscreen) resizes the window, and HandleSizeChange will
        // re-fit the image to the new window size (Shrink to Fit) because IsFittedToScreen
        // is still true from the slideshow's contain view.
        _canvasController.SetSlideshowView(false, resetView: false);
        
        // Restore the normal toolbar and hide the slideshow-specific one.
        SlideshowToolbar.Visibility = Visibility.Collapsed;
        BorderButtonPanel.Visibility = Visibility.Visible;

        // Restore the user's AutoFade preference.
        _opacityFader.ForceAutoHide = false;
        _opacityFader.Enabled = AppConfig.Settings.AutoFade;

        // Reset the button icon.
        ButtonSlideshow.Content = "\uE768"; // Play icon
        ButtonSlideshow.IsChecked = false;

        // Hide the pause indicator.
        BorderPauseIndicator.Visibility = Visibility.Collapsed;

        // Exit full-screen only if we were NOT in full-screen before the slideshow started.
        // This implements the requirement: "Esc returns the window to the state it was in
        // before the slideshow started."
        if (!_wasFullScreenBeforeSlideshow && _windFullScreenManager.IsFullScreen)
        {
            _windFullScreenManager.Restore(ButtonFullScreenClose);
        }
    }

    /// <summary>
    /// Toggles slideshow pause state. Only effective when slideshow is active.
    /// Shows/hides the pause indicator in the top-right corner.
    /// </summary>
    private void ToggleSlideshowPause()
    {
        if (_slideshowEngine == null || !_slideshowEngine.IsActive) return;

        if (_slideshowEngine.IsPlaying)
        {
            _slideshowEngine.Pause();
        }
        else
        {
            _slideshowEngine.Resume();
        }
    }

    /// <summary>
    /// Callback invoked by <see cref="SlideshowEngine"/> when its state changes.
    /// Updates the pause indicator visibility to reflect the current state.
    /// </summary>
    private void OnSlideshowStateChanged(SlideshowEngine.SlideshowState state)
    {
        bool isPaused = state == SlideshowEngine.SlideshowState.Paused;

        // The pause indicator is only visible when the slideshow is paused.
        BorderPauseIndicator.Visibility = isPaused ? Visibility.Visible : Visibility.Collapsed;

        // Sync the slideshow toolbar's pause button (icon and checked state).
        if (SlideshowToolbar != null)
        {
            ButtonSlideshowPause.Content = isPaused ? "\uE768" : "\uE769"; // Play if paused, Pause if playing
            ButtonSlideshowPause.IsChecked = isPaused;
        }
    }

    /// <summary>
    /// Click handler for the slideshow ToggleButton in the toolbar.
    /// Delegates to the same logic as the F5 hotkey.
    /// </summary>
    private void ButtonSlideshow_Click(object sender, RoutedEventArgs e)
    {
        try { ToggleSlideshow(); }
        catch (Exception ex) { Logger.Error(ex, "ToggleSlideshow failed"); }
    }

    private void ButtonSlideshowPause_Click(object sender, RoutedEventArgs e)
    {
        ToggleSlideshowPause();
    }

    /// <summary>
    /// Two-stage Esc behavior (when enabled):
    /// 1. If slideshow is active, stop the slideshow and exit full-screen (if entered by slideshow).
    /// 2. Otherwise, if in full-screen mode, exit full-screen but keep the app running.
    /// 3. Otherwise (windowed or maximized), perform the normal close-with-animation flow.
    ///
    /// When the option is disabled, Esc always closes the app directly, regardless of mode.
    /// </summary>
    private async Task HandleCloseOrExitFullScreen()
    {
        // Slideshow takes priority: Esc always stops the slideshow first.
        if (_slideshowEngine is { IsActive: true })
        {
            StopSlideshow();
            return;
        }

        // Если двухуровневый Esc отключен в настройках, сразу закрываем приложение
        if (!AppConfig.Settings.TwoStageEsc)
        {
            await AnimatePhotoDisplayWindowClose();
            return;
        }

        // Если включен и приложение в полноэкранном режиме — выходим из него
        if (_windFullScreenManager.IsFullScreen)
        {
            _windFullScreenManager.Restore(ButtonFullScreenClose);
            // Позволяем UI-потоку WinUI 3 корректно завершить смену презентера окна,
            // предотвращая возможные race conditions при повторных нажатиях.
            await Task.Yield();
            return;
        }

        // Во всех остальных случаях (оконный режим или максимизированный) — закрываем приложение
        await AnimatePhotoDisplayWindowClose();
    }
    /// <summary>
    /// Restores the window with its client area sized around the currently displayed image.
    /// </summary>
    /// <returns><see langword="false"/> if the image bounds aren't usable; the caller does a plain restore.</returns>
    private bool TryRestoreWindowToImage()
    {
        // Mid-animation bounds are an in-between frame; sizing to them would freeze the zoom there.
        if (_canvasController.IsPanZoomAnimating ||
            !_canvasController.TryGetDisplayedImageBounds(out var imageBounds))
            return false;

        if (!_windFullScreenManager.TryGetClientScreenRect(out var client))
            return false;

        var canvasSize = D2dCanvas.GetSize();
        var nonCanvasWidth = client.Width - (int)Math.Round(canvasSize.Width);
        var nonCanvasHeight = client.Height - (int)Math.Round(canvasSize.Height);

        // The image's rect on screen (physical pixels) plus the non-canvas part of the client area, cut
        // to the work area: sides where the image is visible align to its edges, sides where it crosses
        // a screen edge stop there. Zoom and pan are kept, so the visible part of the image doesn't move.
        // The canvas's offset inside the client area is the same before and after, so it cancels out.
        var workArea = _windFullScreenManager.WorkArea;
        var left = Math.Max(client.X + (int)Math.Floor(imageBounds.Left), workArea.X);
        var top = Math.Max(client.Y + (int)Math.Floor(imageBounds.Top), workArea.Y);
        var right = Math.Min(client.X + (int)Math.Ceiling(imageBounds.Right) + nonCanvasWidth,
            workArea.X + workArea.Width);
        var bottom = Math.Min(client.Y + (int)Math.Ceiling(imageBounds.Bottom) + nonCanvasHeight,
            workArea.Y + workArea.Height);
        if (right - left <= nonCanvasWidth || bottom - top <= nonCanvasHeight)
            return false;

        var requested = new RectInt32(left, top, right - left, bottom - top);
        var dpiScale = D2dCanvas.Dpi / 96.0;

        // Windows enforces the minimum window size anyway; grow around the image's centre ourselves so
        // the image stays centred instead of pinned to the top-left. Scaling by DPI over-sizes slightly
        // if the minimum is already in physical pixels, which is harmless.
        var minWidth = (int)Math.Ceiling(MinWindowWidth * dpiScale);
        var minHeight = (int)Math.Ceiling(MinWindowHeight * dpiScale);
        if (requested.Width < minWidth)
        {
            requested.X -= (minWidth - requested.Width) / 2;
            requested.Width = minWidth;
        }
        if (requested.Height < minHeight)
        {
            requested.Y -= (minHeight - requested.Height) / 2;
            requested.Height = minHeight;
        }

        // Only needed if the minimum-size growth above pushed the rect off the work area.
        var target = WindowFullScreenManager.ConstrainToWorkArea(requested, workArea);

        // The canvas origin moves with the client origin; shifting by the final rect keeps the image
        // at the same place on screen.
        _canvasController.PrepareForImageSizedWindow(
            new Point(target.X - client.X, target.Y - client.Y),
            target.Width - nonCanvasWidth,
            target.Height - nonCanvasHeight);
        _windFullScreenManager.RestoreToClientRect(target, ButtonFullScreenClose);
        return true;
    }
    private async Task AnimatePhotoDisplayWindowClose()
    {
        if (_isClosing) return; // A second Esc / click-outside during the exit animation.
        _isClosing = true;
        _settingWindow?.Close();

        if (AppConfig.Settings.OpenExitZoom)
        {
            // Arm before starting so the W2D subscribe is enqueued (FIFO) ahead of ZoomOutOnExit's
            // start action, then wait for the actual animation to finish instead of a fixed delay.
            var exitAnimation = _canvasController.WaitForPanZoomAnimationAsync(
                Constants.PanZoomAnimationDurationForExit * 2);
            _canvasController.ZoomOutOnExit(Constants.PanZoomAnimationDurationForExit);
            await exitAnimation;
        }
        SaveLastWindowState();
        this.Hide();
        Close();
    }

    private void SaveLastWindowState()
    {
        if (AppConfig.Settings.WindowLaunchMode == WindowLaunchMode.LastWindowState)
        {
            AppConfig.Settings.WindowState = _windPlacementManager.Data;
            AppConfig.Save();
        }
    }

    /// <summary>
    ///     Activates the window and applies the configured launch mode (maximized, full-screen,
    ///     or last window state). <c>Activate()</c> is always called first so that
    ///     <c>ExtendsContentIntoTitleBar</c> is stable before any maximize, avoiding the
    ///     top-edge position jag that occurs when <c>SW_SHOWMAXIMIZED</c> is applied inside
    ///     <c>WM_SHOWWINDOW</c> before the title-bar geometry has settled.
    /// </summary>
    internal void ActivateForStartup()
    {
        Activate();
        switch (AppConfig.Settings.WindowLaunchMode)
        {
            case WindowLaunchMode.Maximized:
                this.Maximize();
                break;
            case WindowLaunchMode.FullScreen:
                _windFullScreenManager.ToggleFullScreen(ButtonFullScreenClose);
                break;
            case WindowLaunchMode.LastWindowState:
                if (_windPlacementManager.WasMaximized)
                    this.Maximize();
                break;
        }
    }
    private void ApplyLaunchModeToExistingWindow()
    {
        switch (AppConfig.Settings.WindowLaunchMode)
        {
            case WindowLaunchMode.Maximized:
                if (!_windFullScreenManager.IsMaximizedOrFullScreen)
                    _windFullScreenManager.Maximize();
                break;
            case WindowLaunchMode.FullScreen:
                if (!_windFullScreenManager.IsFullScreen)
                    _windFullScreenManager.ToggleFullScreen(ButtonFullScreenClose);
                break;
            case WindowLaunchMode.LastWindowState:
                if (_windPlacementManager.WasMaximized && !_windFullScreenManager.IsMaximizedOrFullScreen)
                    _windFullScreenManager.Maximize();
                break;
        }
    }

    internal void RefreshFromSettings()
    {
        _opacityFader.Enabled = AppConfig.Settings.AutoFade || _opacityFader.ForceAutoHide;
        _mouseAutoHider.Enabled = AppConfig.Settings.AutoHideMouse;
        _captionButtonFader.Enabled = AppConfig.Settings.AutoHideCaptionButtons;
        _edgeNavArrowFader.Enabled = EdgeNavArrowsWanted();
        BorderTxtFileName.Visibility = AppConfig.Settings.ShowFileName ? Visibility.Visible : Visibility.Collapsed;
        ButtonExpander.Visibility = AppConfig.Settings.ShowCacheStatus ? Visibility.Visible : Visibility.Collapsed;
        _photoController.UpdateFileNameAndDetails();
    }

    /// <summary>
    /// Replaces the current photo (or playlist) without recreating the window.
    /// Uses the same code paths as drag&amp;drop: a single file goes through
    /// <see cref="PhotoDisplayController.LoadPhotoFromNewFolderAsync"/> (preserves
    /// Explorer sort order via the captured foreground HWND); multiple files go
    /// through <see cref="PhotoDisplayController.LoadExplicitPhotoListAsync"/>.
    ///
    /// Window mode, position, and fullscreen state are left untouched:
    /// ActivateForStartup is intentionally NOT called — it would re-apply
    /// WindowLaunchMode and break the user's current viewing state.
    /// Slideshow is stopped first: the timer ticks against _photoList, which is
    /// about to be replaced, so continuing would advance through the new list
    /// without the user's intent. StopSlideshow restores the window state that
    /// existed before the slideshow started (windowed stays windowed, fullscreen
    /// stays fullscreen).
    /// </summary>
    internal async Task LoadFilesIntoExistingWindowAsync(IReadOnlyList<string> filePaths)
    {
        if (filePaths.Count == 0) return;

        if (_slideshowEngine is { IsActive: true })
            StopSlideshow();

        if (AppConfig.Settings.OpenBehavior == NewFileOpenBehavior.ApplyLaunchMode)
            ApplyLaunchModeToExistingWindow();

        if (filePaths.Count == 1)
            await _photoController.LoadPhotoFromNewFolderAsync(filePaths[0], AppConfig.Volatile.LaunchForegroundWindow);
        else
            await _photoController.LoadExplicitPhotoListAsync(filePaths);

        Activate();
    }

    #endregion

    #region Keyboard Input

    /// <summary>
    /// Restores focus to the canvas when WinUI restores it to a button after a dialog
    /// closes (FocusState.Programmatic). Mouse-driven focus is handled in
    /// MainLayout_PointerReleased so it does not race with ButtonBase's click pipeline.
    /// </summary>
    private void MainLayout_GotFocus(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, D2dCanvas)) return;

        if (e.OriginalSource is Control control &&
            control.FocusState == FocusState.Programmatic)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (Win32Methods.GetForegroundWindow() != _hwnd) return;
                D2dCanvas.Focus(FocusState.Programmatic);
            });
        }
    }

    /// <summary>
    /// Restores focus to the canvas after a toolbar button is clicked. PointerReleased
    /// fires after ButtonBase has already raised Click, so clearing focus here cannot
    /// cancel the click. The FocusManager check avoids enqueueing work on every click
    /// that lands on the canvas, a thumbnail, or empty space.
    /// </summary>
    private void MainLayout_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        var xamlRoot = D2dCanvas.XamlRoot;
        if (xamlRoot is null) return;

        if (FocusManager.GetFocusedElement(xamlRoot) is Control control &&
            !ReferenceEquals(control, D2dCanvas) &&
            control.FocusState == FocusState.Pointer)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (Win32Methods.GetForegroundWindow() != _hwnd) return;
                D2dCanvas.Focus(FocusState.Programmatic);
            });
        }
    }

    private async void HandleKeyDown(object sender, KeyRoutedEventArgs e)
    {
        try
        {
            if (!_routes.TryGetValue(KeyChord.FromCurrentModifiers(e.Key), out var id)) return;
            if (!_commands.TryGetValue(id, out var action)) return;

            // Set before awaiting: an async handler suspends here and the routed event finishes
            // bubbling while it runs, so an e.Handled set afterwards is ignored. Suppression also
            // has to survive the repeat guard below, or a held Enter reaches the focused button.
            if (ShortcutCatalog.Has(id, CommandFlags.Suppress)) e.Handled = true;

            // Windows repeats KeyDown while a key is held. That is the point for navigation, zoom
            // and pan; for anything that toggles it flickers, which is what holding I used to do.
            if (e.KeyStatus.WasKeyDown && !ShortcutCatalog.Has(id, CommandFlags.Repeat)) return;

            if (ShortcutCatalog.Has(id, CommandFlags.Burst)) _burstKey = e.Key;
            await action();
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }
    }

    /// <summary>
    /// Ends a navigation burst. Fly() parks the HQ tier for as long as the key is held and only
    /// Brake() unwinds it, so this has to follow whatever chord is bound to Next/Prev — braking on
    /// a hard-coded Left/Right would leave every photo at preview quality once they are rebound.
    /// </summary>
    private async void HandleKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != _burstKey) return;
        _burstKey = VirtualKey.None;
        await _photoController.Brake();
    }

    #endregion

    #region Navigation

    private async void ButtonBackNext_OnClick(object sender, RoutedEventArgs e)
    {
        if (_photoController.IsSinglePhoto()) return;
        var isPrev = ReferenceEquals(sender, ButtonBack) || 
                    ReferenceEquals(sender, EdgeButtonPrev) || 
                    ReferenceEquals(sender, ButtonSlideshowPrev);
        await _photoController.Fly(isPrev ? NavDirection.Prev : NavDirection.Next);
        _slideshowEngine?.ResetTimer();
    }

    /// <summary>Secondary instances hide the toolbar nav buttons, so they get no edge arrows either.</summary>
    private static bool EdgeNavArrowsWanted() => AppConfig.Settings.ShowEdgeNavArrows;

    /// <summary>
    /// Brakes once neither nav RepeatButton is held. RepeatButton has no "released" event, but
    /// IsPressed is a DependencyProperty, so its transition is observable directly. The brake is
    /// enqueued rather than run inline: this callback sits on ButtonBase's own SetValue stack, and
    /// the re-check on the next dispatcher turn debounces a pointer that drags off a held button
    /// and back on — without it, every edge crossing zeroes the burst counter mid-flight.
    /// </summary>
    private void ButtonBackNext_IsPressedChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (AnyNavButtonPressed()) return;
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (AnyNavButtonPressed()) return; // re-pressed before this ran
            if (_photoController.IsSinglePhoto()) return;             // no navigation happened, nothing to brake
            try { await _photoController.Brake(); }
            catch (Exception ex) { Logger.Error(ex); }
        });
    }

    private bool AnyNavButtonPressed() =>
        ButtonBack.IsPressed || ButtonNext.IsPressed || EdgeButtonPrev.IsPressed || EdgeButtonNext.IsPressed;

    private async void ButtonBackNext_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var props = e.GetCurrentPoint((UIElement)sender).Properties;
        await HandleMouseWheelNavigation(props.MouseWheelDelta, props.IsHorizontalMouseWheel);
    }

    private void ButtonRotate_OnClick(object sender, RoutedEventArgs e) =>
        _canvasController.RotateCurrentPhotoBy90(true);

    private void ButtonRotate_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_photoController.IsSinglePhoto()) return;
        var delta = e.GetCurrentPoint(ButtonBack).Properties.MouseWheelDelta;
        _canvasController.RotateCurrentPhotoBy90(delta > 0);
    }

    private void ButtonPrevNextPage_OnClick(object sender, RoutedEventArgs e) =>
        _canvasController.ChangePage(ReferenceEquals(sender, ButtonPrevPage) ? NavDirection.Prev : NavDirection.Next);

    private void ButtonBackNextPage_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var delta = e.GetCurrentPoint(ButtonBack).Properties.MouseWheelDelta;
        _canvasController.ChangePage(delta > 0 ? NavDirection.Prev : NavDirection.Next);
    }

    private async void Thumbnail_Clicked(int shiftIndex)
    {
        await _photoController.FlyBy(shiftIndex);
        _slideshowEngine?.ResetTimer();
    }

    #endregion

    #region Zoom / Fit Toolbar

    private void ButtonScaleSet_Click(object sender, RoutedEventArgs e)
    {
        if (ButtonScaleSet.IsChecked != false)
            _canvasController.FitToScreen(true);
        else
            ButtonScaleSet.IsChecked = true;
    }

    private void ButtonOneIsToOne_Click(object sender, RoutedEventArgs e)
    {
        if (ButtonOneIsToOne.IsChecked != false)
            _canvasController.ZoomToHundred();
        else
            ButtonOneIsToOne.IsChecked = true;
    }

    #endregion

    #region Canvas Pointer Input

    private void D2dCanvas_CreateResources(CanvasAnimatedControl sender,
        CanvasCreateResourcesEventArgs args)
    {
        // This flag is needed to prevent multiple calls to LoadFirstPhoto
        // CreateResources can be called again after the initial call
        // if the device is lost and recreated which can happen when there is a DPI change for example.
        if (!_loadingStarted)
        {
            _loadingStarted = true;
            _ = _photoController.LoadFirstPhoto();
        }
    }

    private void D2dCanvas_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        // Touch pans/pinches through the manipulation handlers; the mouse-drag path below would
        // jitter between contacts because each finger overwrites _lastPoint.
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch) return;

        var pointerPoint = e.GetCurrentPoint(D2dCanvas);
        var dpiAdjustedPos = pointerPoint.Position.AdjustForDpi(D2dCanvas);
        var updateKind = pointerPoint.Properties.PointerUpdateKind;
        _lastPointerDownKind = updateKind;
        var pointerOverImage = _canvasController.IsPressedOnImage(dpiAdjustedPos);

        switch (updateKind)
        {
            case PointerUpdateKind.RightButtonPressed when pointerOverImage:
                D2dCanvas.CapturePointer(e.Pointer);
                _rightClickZoomHoldTimer.Stop();
                _rightClickZoomRepeatTimer.Stop();
                _rightClickPosition = dpiAdjustedPos;
                _isRightClickHeld = true;
                // Not starting the timer leaves the release path to open the context menu as usual.
                if (AppConfig.Settings.RightClickHoldBehavior == RightClickHoldBehavior.ZoomIn)
                    _rightClickZoomHoldTimer.Start();
                break;

            case PointerUpdateKind.LeftButtonPressed when pointerOverImage:
                if (_ctrlDragWindowMover.Enabled && Util.IsControlPressed()) break;
                D2dCanvas.CapturePointer(e.Pointer);
                _lastPoint = pointerPoint.Position;
                _isDragging = true;
                break;
        }
    }

    /// <summary>
    /// The DPI-adjusted cursor position to anchor a keyboard zoom at while a left-button drag is in progress,
    /// or null when not dragging (so the zoom falls back to the canvas centre). Keeps keyboard zoom anchored at
    /// the same point the user is panning, matching wheel-zoom behaviour.
    /// </summary>
    private Point? CurrentDragAnchor() => _isDragging ? _lastPoint.AdjustForDpi(D2dCanvas) : null;

    private void D2dCanvas_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging) return;
        var pp = e.GetCurrentPoint(D2dCanvas);
        if (!pp.Properties.IsLeftButtonPressed) { _isDragging = false; return; }
        var currentPoint = pp.Position;
        // Calculate logical delta
        double deltaX = currentPoint.X - _lastPoint.X;
        double deltaY = currentPoint.Y - _lastPoint.Y;
        // Adjust delta for DPI
        deltaX = deltaX.AdjustForDpi(D2dCanvas);
        deltaY = deltaY.AdjustForDpi(D2dCanvas);
        _canvasController.Pan(deltaX, deltaY);
        _lastPoint = currentPoint;
    }

    private void D2dCanvas_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        var currentPoint = e.GetCurrentPoint(D2dCanvas);
        var properties = currentPoint.Properties;
        var dpiAdjustedPosition = currentPoint.Position.AdjustForDpi(D2dCanvas);

        switch (properties.PointerUpdateKind)
        {
            case PointerUpdateKind.RightButtonReleased:
                _isRightClickHeld = false;
                var wasZooming = _rightClickZoomRepeatTimer.IsEnabled;
                _rightClickZoomHoldTimer.Stop();
                _rightClickZoomRepeatTimer.Stop();
                D2dCanvas.ReleasePointerCapture(e.Pointer);
                if (!wasZooming && _canvasController.IsPressedOnImage(dpiAdjustedPosition))
                {
                    var filePath = _photoController.GetFullPathCurrentFile();
                    if (File.Exists(filePath))
                        ContextMenuHelper.ShowContextMenu(this, filePath);
                }
                break;

            case PointerUpdateKind.LeftButtonReleased when _isDragging:
                D2dCanvas.ReleasePointerCapture(e.Pointer);
                _isDragging = false;
                break;

            // Touch goes through Tapped instead, which WinUI doesn't raise after a pan/pinch.
            case PointerUpdateKind.LeftButtonReleased when e.Pointer.PointerDeviceType != PointerDeviceType.Touch:
                HandleClickOutside(currentPoint.Position);
                break;

            case PointerUpdateKind.MiddleButtonReleased:
                switch (AppConfig.Settings.MiddleClickBehavior)
                {
                    case MiddleClickBehavior.FullScreen:
                        _windFullScreenManager.ToggleFullScreen(ButtonFullScreenClose);
                        break;
                    case MiddleClickBehavior.MaximizeRestore:
                        if (_windFullScreenManager.IsMaximizedOrFullScreen)
                            _windFullScreenManager.Restore(ButtonFullScreenClose);
                        else
                            _windFullScreenManager.Maximize();
                        break;
                }
                break;

            case PointerUpdateKind.XButton1Released:
            case PointerUpdateKind.XButton2Released:
                if (AppConfig.Settings.MouseFwdBackBehavior == MouseFwdBackBehavior.StepZoom)
                {
                    var isBack = (properties.PointerUpdateKind == PointerUpdateKind.XButton1Released)
                                 != AppConfig.Settings.SwapMouseFwdBack;
                    _canvasController.StepZoom(isBack ? ZoomDirection.Out : ZoomDirection.In, dpiAdjustedPosition);
                }
                break;
        }
    }

    private async void D2dCanvas_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var props = e.GetCurrentPoint(D2dCanvas).Properties;
        var delta = props.MouseWheelDelta;
        var scroll = props.IsHorizontalMouseWheel ? ScrollDirection.Horizontal : ScrollDirection.Vertical;
        var currentPoint = e.GetCurrentPoint(D2dCanvas).Position;

        switch (scroll)
        {
            case ScrollDirection.Horizontal:
                await HandleMouseWheelNavigation(delta, true);
                break;
            // Alt + vertical scroll always navigates
            case ScrollDirection.Vertical when Util.IsAltPressed():
                await HandleMouseWheelNavigation(delta, false);
                break;
            // Shift + vertical scroll always zooms, in fine steps. Checked before Ctrl so Shift also
            // slows a touchpad pinch, which Windows delivers as Ctrl + wheel.
            case ScrollDirection.Vertical when Util.IsShiftPressed():
                _canvasController.ZoomAtPointFine(delta, currentPoint.AdjustForDpi(D2dCanvas));
                break;
            // Ctrl + vertical scroll always zooms
            case ScrollDirection.Vertical when Util.IsControlPressed():
                HandleMouseWheelZoom(delta, currentPoint);
                break;
            // When Alt and Ctrl are not pressed, behave based on settings
            case ScrollDirection.Vertical when AppConfig.Settings.DefaultMouseWheelBehavior == DefaultMouseWheelBehavior.Navigate:
                await HandleMouseWheelNavigation(delta, false);
                break;
            case ScrollDirection.Vertical when AppConfig.Settings.DefaultMouseWheelBehavior == DefaultMouseWheelBehavior.Zoom:
                if (props.IsLeftButtonPressed) // A quirky interaction to ease one-handed mouse operation.
                    await HandleMouseWheelNavigation(delta, false);
                else
                    HandleMouseWheelZoom(delta, currentPoint);
                break;
        }
    }
    private void HandleClickOutside(Point rawPosition)
    {
        if (Environment.TickCount64 - _lastDoubleTappedAt < Win32Methods.GetDoubleClickTime()) return;

        // A running slideshow is stopped by any outside click, regardless of
        // ClickOutsideBehavior. This took priority over the CloseApp/RestoreWindow
        // branches in the pre-merge code; keep it in the extracted helper so both
        // mouse and touch taps behave identically.
        if (_slideshowEngine is { IsActive: true })
        {
            try { StopSlideshow(); }
            catch (Exception ex) { Logger.Error(ex, "StopSlideshow failed from click-outside"); }
            return;
        }

        if (rawPosition.Y < AppTitlebar.ActualHeight ||
            _canvasController.IsPressedOnImage(rawPosition.AdjustForDpi(D2dCanvas))) return;

        switch (AppConfig.Settings.ClickOutsideBehavior)
        {
            case ClickOutsideBehavior.RestoreWindow when _windFullScreenManager.IsMaximizedOrFullScreen:
                if (!AppConfig.Settings.SizeWindowToImageOnRestore || !TryRestoreWindowToImage())
                    _windFullScreenManager.Restore(ButtonFullScreenClose);
                break;
            case ClickOutsideBehavior.CloseApp:
                _ = AnimatePhotoDisplayWindowClose();
                break;
        }
    }
    private void D2dCanvas_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (e.PointerDeviceType == PointerDeviceType.Touch)
            HandleClickOutside(e.GetPosition(D2dCanvas));
    }

    // Mouse/pen manipulations are completed at once, so ManipulationDelta only ever sees touch.
    // Like a mouse drag, a touch gesture must start on the image; on the background it's left to
    // CtrlDragWindowMover (window move when restored, nothing when maximized).
    // Start position is the contacts' centroid just past the drag threshold, not the exact press point.
    private void D2dCanvas_ManipulationStarted(object sender, ManipulationStartedRoutedEventArgs e)
    {
        if (e.PointerDeviceType != PointerDeviceType.Touch ||
            !_canvasController.IsPressedOnImage(e.Position.AdjustForDpi(D2dCanvas)))
        {
            e.Complete();
            return;
        }
        // A pinch whose first finger landed on the background started a window move; the image wins.
        _ctrlDragWindowMover.CancelDrag();
    }

    private void D2dCanvas_ManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
    {
        var delta = e.Delta;
        // Pan(0,0) isn't a no-op (it clears the fitted state), so skip pure-scale events.
        if (delta.Translation.X != 0 || delta.Translation.Y != 0)
            _canvasController.Pan(delta.Translation.X.AdjustForDpi(D2dCanvas), delta.Translation.Y.AdjustForDpi(D2dCanvas));
        // Pan first, then scale about the contacts' current centroid so the pinch point stays under the fingers.
        _canvasController.ZoomAtPointByFactor(delta.Scale, e.Position.AdjustForDpi(D2dCanvas));
    }

    private void D2dCanvas_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        // Touch presses don't update _lastPointerDownKind, so the X-button check only applies to mouse.
        if (e.PointerDeviceType != PointerDeviceType.Touch &&
            _lastPointerDownKind is PointerUpdateKind.XButton1Pressed or PointerUpdateKind.XButton2Pressed) return;
        var rawPosition = e.GetPosition(D2dCanvas);
        var point = rawPosition.AdjustForDpi(D2dCanvas);

        if (_canvasController.IsPressedOnImage(point))
        {
            _lastDoubleTappedAt = Environment.TickCount64;
            // Double-tap on image: toggle between 1:1 and Fit.
            // CanvasController raises events to update button states.
            if (ButtonOneIsToOne.IsChecked == true)
                _canvasController.FitToScreen(true);
            else
                _canvasController.ZoomToHundred(point);
        }
        else
        {
            if (AppConfig.Settings.ClickOutsideBehavior == ClickOutsideBehavior.RestoreWindow &&
                !(rawPosition.Y < AppTitlebar.ActualHeight) &&
                !_windFullScreenManager.IsMaximizedOrFullScreen)
            {
                _windFullScreenManager.Maximize();
                _lastDoubleTappedAt = Environment.TickCount64;
            }
        }
    }

    #endregion

    #region Drag & Drop

    private void MainLayout_DragEnter(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            // Capture the source window HWND while Explorer still has focus.
            // At Drop time our window will be foreground, so we must snapshot now.
            AppConfig.Volatile.LaunchForegroundWindow = Win32Methods.GetForegroundWindow();
        }
    }

    
    private void MainLayout_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            // This is the correct and sufficient place to set AcceptedOperation and DragUIOverride.
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.IsCaptionVisible = true;
            e.DragUIOverride.Caption = "Open image";
        }
        else
        {
            e.AcceptedOperation = DataPackageOperation.None;
        }
    }

    private void MainLayout_DragLeave(object sender, DragEventArgs e)
    {
        // Optional: reset visual feedback if you add any
    }    
    private async void MainLayout_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            return;

        try
        {
            var deferral = e.GetDeferral();
            IReadOnlyList<string> droppedPaths;
            try
            {
                var storageItems = await e.DataView.GetStorageItemsAsync();
                var paths = new List<string>(storageItems.Count);
                foreach (var item in storageItems)
                {
                    if (item is Windows.Storage.StorageFile file)
                    {
                        var ext = System.IO.Path.GetExtension(file.Path);
                        if (!string.IsNullOrEmpty(ext) &&
                            CodecDiscovery.SupportedExtensions.Contains(ext))
                        {
                            paths.Add(file.Path);
                        }
                    }
                }
                droppedPaths = paths;
            }
            finally
            {
                // CRITICAL: complete the deferral BEFORE any shell COM call.
                deferral.Complete();
            }

            if (droppedPaths.Count == 0)
                return;

            if (droppedPaths.Count == 1)
            {
                var sourceHwnd = AppConfig.Volatile.LaunchForegroundWindow;
                await _photoController.LoadPhotoFromNewFolderAsync(droppedPaths[0], sourceHwnd);
                return;
            }

            var sourceHwndForList = AppConfig.Volatile.LaunchForegroundWindow;
            IReadOnlyList<string>? orderedList = null;

            if (sourceHwndForList != IntPtr.Zero)
            {
                try
                {
                    var fullExplorerList = NativeWrapper.GetFileListFromExplorerWindow(sourceHwndForList);
                    if (fullExplorerList.Count > 0)
                    {
                        var set = new HashSet<string>(droppedPaths, StringComparer.OrdinalIgnoreCase);
                        orderedList = FileDiscovery.FilterByExplorerOrder(fullExplorerList, set);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Trace($"Explorer query failed during multi-drop: {ex.Message}");
                }
            }

            orderedList ??= droppedPaths;
            await _photoController.LoadExplicitPhotoListAsync(orderedList);
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }
    }

    #endregion

    #region Mouse Wheel Nav & Zoom

    private async void ThumbNail_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var props = e.GetCurrentPoint(D2dCanvasThumbNail).Properties;
        int delta = props.MouseWheelDelta;
        bool isHorizontal = props.IsHorizontalMouseWheel;
        await HandleMouseWheelNavigation(delta, isHorizontal);
    }

    private async Task HandleMouseWheelNavigation(int delta, bool isHorizontalScroll)
    {
        if (_photoController.IsSinglePhoto()) return;

        if (isHorizontalScroll)
            _horizontalDeltaAccumulator += delta;
        else
            _verticalDeltaAccumulator += delta;

        int accumulator = isHorizontalScroll
            ? _horizontalDeltaAccumulator
            : _verticalDeltaAccumulator;

        if (Math.Abs(accumulator) < AppConfig.Settings.ScrollThreshold) return;

        var direction = isHorizontalScroll ?
            (accumulator > 0 ? NavDirection.Next : NavDirection.Prev) :
            (accumulator > 0 ? NavDirection.Prev : NavDirection.Next);

        // Reset the accumulator before awaiting (a ref local cannot cross an await boundary).
        if (isHorizontalScroll)
            _horizontalDeltaAccumulator = 0;
        else
            _verticalDeltaAccumulator = 0;

        await _photoController.Fly(direction);
        RestartBrakeTimer();
        _slideshowEngine?.ResetTimer();
    }

    private void HandleMouseWheelZoom(int delta, Point point)
    {
        var adjustedPoint = point.AdjustForDpi(D2dCanvas);

        if (IsPrecisionTouchpad(delta))
            _canvasController.ZoomAtPointPrecision(delta, adjustedPoint);
        else
            _canvasController.ZoomAtPoint(delta > 0 ? ZoomDirection.In : ZoomDirection.Out, adjustedPoint);
    }

    /// <summary>
    /// Heuristic to detect precision touchpad / smooth pinch scroll.
    /// Returns true if delta is not a multiple of standard WHEEL_DELTA (120),
    /// which usually indicates a touchpad gesture.
    /// </summary>
    private static bool IsPrecisionTouchpad(int delta) => Math.Abs(delta) % 120 != 0;

    private void RestartBrakeTimer()
    {
        _wheelScrollBrakeTimer.Stop();
        _wheelScrollBrakeTimer.Start();
    }

    private async void WheelScrollBrakeTimer_Tick(object? sender, object e)
    {
        _wheelScrollBrakeTimer.Stop();
        // The gesture ended: drop any sub-threshold delta so it can't carry into the next one.
        _verticalDeltaAccumulator = 0;
        _horizontalDeltaAccumulator = 0;
        await _photoController.Brake();
    }

    #endregion

    #region Right-Click Zoom

    // Long-press threshold before right-click-hold starts zooming.
    private void RightClickZoomHoldTimer_Tick(object? sender, object e)
    {
        _rightClickZoomHoldTimer.Stop();
        if (!_isRightClickHeld) return; // button was released before this queued tick ran
        _rightClickZoomRepeatTimer.Start();
    }

    private void RightClickZoomRepeatTimer_Tick(object? sender, object e)
    {
        if (!_isRightClickHeld) { _rightClickZoomRepeatTimer.Stop(); return; } // released before this queued tick ran
        _canvasController.ZoomAtPointPrecision(10, _rightClickPosition);
    }

    #endregion

    #region More Menu

    private async void ButtonMore_OnClick(object sender, RoutedEventArgs e)
    {
        try { await ShowMoreMenuAsync(); }catch (Exception ex) { Logger.Error(ex); }
    }

    private Task ShowMoreMenuAsync() => _moreMenuGate.RunAsync(async () =>
    {
        if (!File.Exists(_photoController.GetFullPathCurrentFile())) return;
        await PopulateOpenWithSectionAsync();
        FlyoutBase.ShowAttachedFlyout(ButtonMore);
    });

    private void MenuItemPrint_OnClick(object sender, RoutedEventArgs e) =>
        Util.PrintFile(_photoController.GetFullPathCurrentFile());

    private void MenuItemShare_OnClick(object sender, RoutedEventArgs e) =>
        FileShareDialogService.ShareFile(this, _photoController.GetFullPathCurrentFile());

    private void MenuItemPhotoInfo_OnClick(object sender, RoutedEventArgs e) =>
        ExifInfoPanel.Toggle(_photoController.GetFullPathCurrentFile());

    private void MenuItemFileInfo_OnClick(object sender, RoutedEventArgs e) =>
        Util.ShowFileProperties(_photoController.GetFullPathCurrentFile());

    private void MenuItemOpenFileLocation_OnClick(object sender, RoutedEventArgs e) =>
        OpenFileInExplorer();

    private void OpenFileInExplorer()
    {
        var filePath = _photoController.GetFullPathCurrentFile();
        if (File.Exists(filePath))
            Process.Start("explorer.exe", $"/select,\"{filePath}\"");
    }

    #endregion

    #region External App Shortcuts

    private async Task LaunchExternalAppAsync(int index)
    {
        var filePathArgument = _photoController.GetFullPathCurrentFile();
        if (!File.Exists(filePathArgument)) return;

        var apps = await ExternalAppResolver.GetConfiguredAsync();
        if (index < 0 || index >= apps.Length) return;

        var app = apps[index];
        if (app != null)
            _ = app.LaunchAsync(filePathArgument);
    }

    private void LaunchExternalAppFromSender(object sender)
    {
        var filePathArgument = _photoController.GetFullPathCurrentFile();
        if (sender is FrameworkElement { Tag: InstalledApp app })
            _ = app.LaunchAsync(filePathArgument); // Fire and forget the launch, we don't need to await it here
    }

    private void MenuItemOpenWithApp_OnClick(object sender, RoutedEventArgs e) =>
        LaunchExternalAppFromSender(sender);

    /// <summary>
    /// Shows a Flyout of configured external-app shortcuts, anchored to the bottom toolbar panel.
    /// App resolution stays here (shared with the More menu / Ctrl+1..4 cache); the control lays
    /// out the buttons and raises <see cref="ShortcutsFlyoutControl.AppLaunchRequested"/> on click.
    /// </summary>
    private Task ShowShortcutsPanelAsync() => _shortcutsGate.RunAsync(async () =>
    {
        if (!File.Exists(_photoController.GetFullPathCurrentFile())) return;

        var apps = await ExternalAppResolver.GetConfiguredAsync();
        _shortcutsControl ??= CreateShortcutsControl();
        _shortcutsControl.Show(BorderButtonPanel, apps);
    });

    private ShortcutsFlyoutControl CreateShortcutsControl()
    {
        var control = new ShortcutsFlyoutControl();
        control.AppLaunchRequested += app => _ = app.LaunchAsync(_photoController.GetFullPathCurrentFile());
        return control;
    }

    private async Task PopulateOpenWithSectionAsync()
    {
        while (ButtonMoreMenuFlyout.Items[0] != SeparatorAfterOpenWith)
            ButtonMoreMenuFlyout.Items.RemoveAt(0);

        if (!AppConfig.Settings.ShowExternalAppShortcuts)
        {
            SeparatorAfterOpenWith.Visibility = Visibility.Collapsed;
            return;
        }
        SeparatorAfterOpenWith.Visibility = Visibility.Visible;

        var insertAt = 0;
        ButtonMoreMenuFlyout.Items.Insert(insertAt++,
            new MenuFlyoutItem { Text = L.Get("MenuItemOpenWithHeader/Text"), IsEnabled = false });

        var apps = await ExternalAppResolver.GetConfiguredAsync();
        var anyAdded = false;
        foreach (var app in apps)
        {
            if (app == null) continue;
            var item = new MenuFlyoutItem { Text = TruncateAppName(app.DisplayName), Tag = app, Icon = AppIconFactory.Build(app) };
            ToolTipService.SetToolTip(item, app.DisplayName);
            item.Click += MenuItemOpenWithApp_OnClick;
            ButtonMoreMenuFlyout.Items.Insert(insertAt++, item);
            anyAdded = true;
        }

        if (!anyAdded)
            ButtonMoreMenuFlyout.Items.Insert(insertAt,
                new MenuFlyoutItem { Text = L.Get("NoShortcutsCreated/Message"), IsEnabled = false });
    }

    private static string TruncateAppName(string name, int maxLength = 24) =>
        name.Length > maxLength ? name[..maxLength] + "…" : name;

    #endregion

    #region Rename

    private async void MenuItemRename_OnClick(object sender, RoutedEventArgs e)
    {
        try { await ShowRenameFlyoutAsync(); }
        catch (Exception ex) { Logger.Error(ex); }
    }
    private Task ShowRenameFlyoutAsync()
    {
        _fileActionRename ??= new FileActionRename(
            preExecute:       _photoController.CanRenameCurrentPhoto,
            preExecuteFailed: () => _canvasController.Shrug(),
            anchorProvider:   () => BorderButtonPanel,
            filePathProvider: _photoController.GetFullPathCurrentFile,
            execute:          _photoController.RenameCurrentPhoto);
        return _fileActionRename.ExecuteAsync();
    }

    private void CloseRenameFlyoutIfFileChanged(string currentFilePath) =>
        _fileActionRename?.Close(currentFilePath);

    #endregion

    #region Delete

    private async void MenuItemDelete_OnClick(object sender, RoutedEventArgs e)
    {
        try { await DeleteCurrentlyDisplayedPhoto(); }
        catch (Exception ex) { Logger.Error(ex); }
    }

    private Task DeleteCurrentlyDisplayedPhoto()
    {
        _fileActionDelete ??= new FileActionDelete(
            xamlRootProvider: () => Content.XamlRoot,
            preExecute: _photoController.CanDeleteCurrentPhoto,
            preExecuteFailed: () => { TxtZoom.Text = L.Get("LoadingHighQuality/Message");
                                      _inactivityFader.ReportActivity(); _canvasController.Shrug(); },
            execute: _photoController.DeleteCurrentPhoto,
            executeFailed: () => _canvasController.Shrug(),
            postExecute: () => Task.CompletedTask,                 // no-op today
            postExecuteLastItem: AnimatePhotoDisplayWindowClose);

        return _fileActionDelete.ExecuteAsync();
    }

    #endregion

    #region Settings Window

private void ButtonSettings_OnClick(object sender, RoutedEventArgs e)
{
    if (_settingWindow != null)
    {
        _settingWindow.Activate();
        return;
    }

    Logger.Info("ButtonSettings_OnClick: acquiring singleton...");
    var singleton = SettingsSingleton.TryAcquire(out bool owner);
    if (singleton is null)
    {
        Logger.Info("Settings already open in another process");
        return;
    }

    try
    {
        Logger.Info("Creating Settings window...");
        _settingWindow = new Settings { IsCurrentPhotoRaw = () => _photoController.CurrentPhotoIsRaw };
        Logger.Info("Settings window created, subscribing to events...");
        _settingWindow.Closed += SettingWindow_Closed;
        _settingWindow.SettingChanged += SettingWindow_SettingChanged;
        Logger.Info("Initializing Settings window...");
        _settingWindow.Initialize(Util.GetMonitorForWindow(this));
        Logger.Info("Publishing hwnd...");
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_settingWindow);
        singleton.PublishHwnd(hwnd);
        _settingsSingleton = singleton;
        Logger.Info("Activating Settings window...");
        _settingWindow.Activate();
        Logger.Info("Settings window activated successfully");
    }
    catch (Exception ex)
    {
        Logger.Error(ex, "Failed to open Settings");
        singleton.Dispose();
        _settingWindow = null;
        _settingsSingleton = null;
    }
}
    private void SettingWindow_Closed(object sender, WindowEventArgs args)
    {
        _settingsSingleton?.Dispose();
        _settingsSingleton = null;
        if (_settingWindow != null)
        {
            _settingWindow.Closed -= SettingWindow_Closed;
            _settingWindow.SettingChanged -= SettingWindow_SettingChanged;
        }
        _settingWindow = null;

        // WinUI restores focus to ButtonSettings with FocusState.Pointer (the value retained
        // from the click that opened Settings), not FocusState.Programmatic. MainLayout_GotFocus
        // only handles Programmatic, so ButtonSettings keeps focus indefinitely and Enter
        // re-opens Settings instead of running the bound command. Restore focus to the canvas
        // explicitly. Guard: only steal focus if the current holder is still a Pointer-focused
        // control (an intentional Keyboard-focus on some button is left alone).
        DispatcherQueue.TryEnqueue(() =>
        {
            if (Win32Methods.GetForegroundWindow() != _hwnd) return;
            var xamlRoot = D2dCanvas.XamlRoot;
            if (xamlRoot == null) return;
            var focused = FocusManager.GetFocusedElement(xamlRoot);
            if (focused is Control c && !ReferenceEquals(c, D2dCanvas) &&
                c.FocusState == FocusState.Pointer)
            {
                D2dCanvas.Focus(FocusState.Programmatic);
            }
        });
    }

    private void SettingWindow_SettingChanged(Setting setting)
    {
        switch (setting)
        {
            case Setting.ThumbnailSizeSize:
                D2dCanvasThumbNail.Height = AppConfig.Settings.ThumbnailSize;
                // CanvasAnimatedControl has no Invalidate(); RefreshThumbnail() flags a rebuild on its loop.
                _thumbNailController.RefreshThumbnail();
                break;
            case Setting.ThumbnailSelectionColor:
                _thumbNailController.RefreshThumbnail();
                break;
            case Setting.ThumbnailShowHide:
                _thumbNailController.ShowHideThumbnailBasedOnSettings();
                break;
            case Setting.CheckeredBackgroundShowHide:
                _canvasController.HandleCheckeredBackgroundChange();
                break;
            case Setting.ImageScalingQualityChange:
                _canvasController.HandleImageScalingQualityChange();
                break;
            case Setting.RawDecodingChange:
                _ = _photoController.InvalidateRawHqCache();
                break;
            case Setting.Theme:
                _windAppearanceManager.SetWindowTheme(AppConfig.Settings.Theme);
                break;
            case Setting.BackDrop:
                _windAppearanceManager.SetWindowBackdrop(AppConfig.Settings.WindowBackdrop);
                break;
            case Setting.BackDropTransparency:
                _windAppearanceManager.SetWindowBackdropTransparency(AppConfig.Settings.TransparentBackgroundIntensity);
                break;
            case Setting.FileNameShowHide:
                BorderTxtFileName.Visibility = AppConfig.Settings.ShowFileName ? Visibility.Visible : Visibility.Collapsed;
                break;
            case Setting.ImageDimensionsShowHide:
                _photoController.UpdateFileNameAndDetails();
                break;
            case Setting.CacheStatusShowHide:
                ButtonExpander.Visibility = AppConfig.Settings.ShowCacheStatus ? Visibility.Visible : Visibility.Collapsed;
                break;
            case Setting.CaptionButtonsAutoHideToggle:
                _captionButtonFader.Enabled = AppConfig.Settings.AutoHideCaptionButtons;
                break;
            case Setting.AutoFadeToggle:
                _opacityFader.Enabled = AppConfig.Settings.AutoFade || _opacityFader.ForceAutoHide;
                break;
            case Setting.AutoHideMouseToggle:
                _mouseAutoHider.Enabled = AppConfig.Settings.AutoHideMouse;
                break;
            case Setting.KeyBindingsChanged:
                _routes = ShortcutCatalog.Resolve();
                break;
            case Setting.EdgeNavArrowsShowHide:
                _edgeNavArrowFader.Enabled = EdgeNavArrowsWanted();
                break;
            case Setting.SlideshowDelayChange:
                _slideshowEngine?.ResetTimer();
                break;
        }
    }

    #endregion

    #region Cache Status

    private void ButtonExpander_Click(object sender, RoutedEventArgs e)
    {
        _cacheStatusExpanded = !_cacheStatusExpanded;
        IconExpander.Text = ((char)(_cacheStatusExpanded ? 0xE760 : 0xE761)).ToString();
        CacheStatusProgress.Visibility = _cacheStatusExpanded ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PhotoController_CacheStatusChanged(string cacheProgressStatus) =>
        DispatcherQueue.TryEnqueue(() => { CacheStatusProgress.Text = cacheProgressStatus; });

    #endregion

    #region State Callbacks

    private void PhotoController_FileNameOrDetailsChanged(FileDisplayDetails fileDisplayDetails)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            var currentFilePath = _photoController.GetFullPathCurrentFile();
            ExifInfoPanel.CloseIfFileChanged(currentFilePath);
            CloseRenameFlyoutIfFileChanged(currentFilePath);
            TxtFileName.Text = fileDisplayDetails.DisplayText;
            Title = fileDisplayDetails.FileName;
        });
    }

    /// <summary>Ctrl+PageUp / Ctrl+PageDown in Folder mode: open the sibling folder and flash its name.</summary>
    private async Task FlyToSiblingFolderAsync(NavDirection direction)
    {
        if (await _photoController.TryOpenSiblingFolderAsync(direction) is not { } folderName) return;
        TxtFolderName.Text = folderName;
        _folderNameFader.ReportActivity();
    }

    private void CanvasController_OnZoomChanged(int zoomPercent)
    {
        // Suppress the zoom-percentage badge during slideshow: the slideshow
        // experience is meant to be distraction-free, and the badge would flash
        // on every slide transition as the view refits.
        if (AppConfig.Settings.ShowZoomPercent && !(_slideshowEngine?.IsActive ?? false))
        {
            TxtZoom.Text = $"{zoomPercent}%";
            _inactivityFader.ReportActivity();
        }
    }

    // CanvasController marshals this event to the UI thread.
    private void CanvasController_OnFitToScreenStateChanged(bool isFitted) => ButtonScaleSet.IsChecked = isFitted;

    // CanvasController marshals this event to the UI thread.
    private void CanvasController_OnOneToOneStateChanged(bool isOneToOne) => ButtonOneIsToOne.IsChecked = isOneToOne;

    private void CanvasController_OnMultiPagePhotoLoaded(bool isMultiPagePhoto)
    {
        var visibilityState = isMultiPagePhoto ? Visibility.Visible : Visibility.Collapsed;
        ButtonNextPage.Visibility = visibilityState;
        ButtonPrevPage.Visibility = visibilityState;
    }

    // CanvasController raises this on the UI thread once a page navigation settled, so the filename
    // bar can pick up the new page's size and index.
    private void CanvasController_OnPageChanged() => _photoController.UpdateFileNameAndDetails();

    #endregion

    #region License

    private ActionCheckLicense LicenseAction => field ??= new ActionCheckLicense(
        xamlRootProvider: () => Content?.XamlRoot, onTrialExpired: AnimatePhotoDisplayWindowClose);

    // FirstPhotoLoaded fires on the controller's STA thread; marshal to the UI thread.
    private void OnFirstPhotoLoaded() => DispatcherQueue.TryEnqueue(async () =>
    {
        try { await LicenseAction.PhotoLoadedAsync(); }
        catch (Exception ex) { Logger.Error(ex); }
    });

    private async void MainLayout_Loaded(object sender, RoutedEventArgs e)
    {
        try { await LicenseAction.WindowLoadedAsync(); }
        catch (Exception ex) { Logger.Error(ex); }
    }

    #endregion

    #region Infrastructure

    /// <summary>
    /// Ensures only one async run of a guarded action is in flight at a time; a call that
    /// arrives while one is already running is dropped instead of overlapping with it.
    /// </summary>
    private sealed class SingleFlightGate
    {
        private bool _isRunning;
        public async Task RunAsync(Func<Task> action)
        {
            if (_isRunning) return;
            _isRunning = true;
            try { await action(); }
            finally { _isRunning = false; }
        }
    }

    #endregion
}
