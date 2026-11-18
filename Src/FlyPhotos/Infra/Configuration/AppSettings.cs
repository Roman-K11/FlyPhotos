
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using FlyPhotos.Core.Model;
using Microsoft.UI.Xaml;

namespace FlyPhotos.Infra.Configuration;

public class AppSettings
{
    // ElementTheme is a WinUI/SDK enum — converter must be at property level
    [JsonConverter(typeof(JsonStringEnumConverter<ElementTheme>))]
    public ElementTheme Theme { get; set; } = ElementTheme.Default;

    [JsonConverter(typeof(JsonStringEnumConverter<WindowBackdropType>))]
    public WindowBackdropType WindowBackdrop { get; set; } = WindowBackdropType.Transparent;

    /// <summary>Opaque window colour for <see cref="WindowBackdropType.Custom"/>, as "#RRGGBB".</summary>
    public string WindowBackgroundColor { get; set; } = "#000000";

    [JsonConverter(typeof(JsonStringEnumConverter<DefaultMouseWheelBehavior>))]
    public DefaultMouseWheelBehavior DefaultMouseWheelBehavior { get; set; } = DefaultMouseWheelBehavior.Zoom;
    public int FineZoomStepPercent { get; set; } = 2;

    [JsonConverter(typeof(JsonStringEnumConverter<PanZoomBehaviourOnNavigation>))]
    public PanZoomBehaviourOnNavigation PanZoomBehaviourOnNavigation { get; set; } = PanZoomBehaviourOnNavigation.Reset;

    public int CacheSizeOneSideHqImages { get; set; } = 2;
    public int CacheSizeOneSidePreviews { get; set; } = 200;
    public bool ShowThumbnails { get; set; } = true;
    public bool EnableThumbnailAnimation { get; set; } = false;
    public string ThumbnailSelectionColor { get; set; } = "#ADFF2F";
    public bool AutoFade { get; set; } = true;
    public int FadeIntensity { get; set; } = 60;
    public bool OpenExitZoom { get; set; } = false;

    [JsonConverter(typeof(JsonStringEnumConverter<ImageInterpolation>))]
    public ImageInterpolation ImageScalingQuality { get; set; } = ImageInterpolation.Linear;

    public bool CheckeredBackground { get; set; } = false;
    public int ImageFitPercentage { get; set; } = 100;
    public bool StretchSmallImages { get; set; } = false;
    public int TransparentBackgroundIntensity { get; set; } = 40;
    public int ThumbnailSize { get; set; } = 40;
    public int ScrollThreshold { get; set; } = 60;

    [JsonConverter(typeof(JsonStringEnumConverter<MouseFwdBackBehavior>))]
    public MouseFwdBackBehavior MouseFwdBackBehavior { get; set; } = MouseFwdBackBehavior.Navigate;
    public bool SwapMouseFwdBack { get; set; } = false;

    [JsonConverter(typeof(JsonStringEnumConverter<MiddleClickBehavior>))]
    public MiddleClickBehavior MiddleClickBehavior { get; set; } = MiddleClickBehavior.FullScreen;

    [JsonConverter(typeof(JsonStringEnumConverter<RightClickHoldBehavior>))]
    public RightClickHoldBehavior RightClickHoldBehavior { get; set; } = RightClickHoldBehavior.ZoomIn;

    public bool ConfirmForDelete { get; set; } = true;
    public bool ShowFileName { get; set; } = true;
    public bool ShowCacheStatus { get; set; } = true;
    public bool ShowImageDimensions { get; set; } = false;
    public bool AutoHideMouse { get; set; } = false;
    public bool AutoHideCaptionButtons { get; set; } = false;
    public bool SizeWindowToImageOnRestore { get; set; } = false;

    [JsonConverter(typeof(JsonStringEnumConverter<ClickOutsideBehavior>))]
    public ClickOutsideBehavior ClickOutsideBehavior { get; set; } = ClickOutsideBehavior.RestoreWindow;

    public bool UseExternalExeForContextMenu { get; set; } = false;
    public bool ShowExternalAppShortcuts { get; set; } = false;
    public string ExternalApp1 { get; set; } = string.Empty;
    public string ExternalApp2 { get; set; } = string.Empty;
    public string ExternalApp3 { get; set; } = string.Empty;
    public string ExternalApp4 { get; set; } = string.Empty;
    public bool ShowZoomPercent { get; set; } = true;
    /// <summary>
    /// When true (default), pressing Esc in full-screen mode exits full-screen first;
    /// a second press closes the app. When false, Esc always closes the app directly.
    /// </summary>
    public bool TwoStageEsc { get; set; } = true;
    public bool ShowEdgeNavArrows { get; set; } = false;
    public bool DecodeRawData { get; set; } = false;
    public string Language { get; set; } = "Default";

    [JsonConverter(typeof(JsonStringEnumConverter<WindowLaunchMode>))]
    public WindowLaunchMode WindowLaunchMode { get; set; } = WindowLaunchMode.Maximized;

    public string WindowState { get; set; } = "";
    public bool StickyZoomLevels { get; set; } = true;
    /// <summary>
    /// How a new file opened via double-click is presented while a PhotoDisplayWindow already exists.
    /// (The property name is intentionally distinct from the enum type name: a property and a type
    /// with the same identifier make every use of the enum ambiguous to the compiler.)
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter<NewFileOpenBehavior>))]
    [JsonPropertyName("NewFileOpenBehavior")]
    public NewFileOpenBehavior OpenBehavior { get; set; } = NewFileOpenBehavior.ApplyLaunchMode;

    /// <summary>
    /// When true, every file opened from outside starts its own process and window.
    /// Drag&amp;drop is unaffected: it always opens in the window it was dropped on.
    /// </summary>
    public bool MultiWindowEnabled { get; set; } = false;
    /// <summary>
    /// Delay in seconds between slides during slideshow mode.
    /// Valid values: 3, 5, 10, 15, 30. Default is 3.
    /// </summary>
    public int SlideshowDelaySeconds { get; set; } = 3;
    
    /// <summary>
    /// When true (default), slideshow transitions use a 400 ms crossfade
    /// between slides. When false, slides switch instantly.
    /// </summary>
    public bool EnableCrossfadeTransitions { get; set; } = true;

    /// <summary>
    /// When true, the slideshow waits for animated images to finish their current loop
    /// before advancing. Delay is honored fully for static images; for animations the slide
    /// stays until the current cycle ends (one full loop after the crossfade finishes).
    /// Hard cap: 60 seconds. Default false (animation does not extend the slide).
    /// </summary>
    public bool WaitForAnimationEnd { get; set; } = false;
    /// <summary>
    /// When true, animated images freeze during slideshow transitions: the outgoing
    /// animation holds on its last frame through the crossfade, and the incoming one
    /// starts playing only after the fade completes. When false (default), animations
    /// keep playing during the fade.
    /// </summary>
    public bool FreezeAnimationsDuringCrossfade { get; set; } = false;
    [JsonConverter(typeof(JsonStringEnumConverter<ListSource>))]
    public ListSource ListSource { get; set; } = ListSource.Explorer;

    [JsonConverter(typeof(JsonStringEnumConverter<FolderSortBy>))]
    public FolderSortBy FolderSortBy { get; set; } = FolderSortBy.Name;

    public bool FolderSortDescending { get; set; } = false;

    // String serialization for elements is handled by [JsonConverter] on the RawDecoder type,
    // since property-level JsonStringEnumConverter<T> does not apply to collection elements.
    public ObservableCollection<RawDecoder> RawDecoderPriority { get; set; } =
        [RawDecoder.WIC, RawDecoder.Rawler, RawDecoder.ImageMagick];

    /// <summary>
    /// Only the commands whose keys the user changed, keyed by CommandId member name (never its
    /// numeric value, so reordering the enum cannot remap anybody's bindings). A command that is
    /// absent uses its code defaults, which is what lets a later release add commands with working
    /// keys and no migration; an empty list means the user deliberately unbound it.
    ///
    /// The setter substitutes an empty map for null: the property initializer covers a key that is
    /// absent from usersettings.json, but a hand-written <c>"KeyBindings": null</c> deserializes as
    /// null and would take the app down on the first lookup.
    /// </summary>
    public Dictionary<string, List<string>> KeyBindings { get; set => field = value ?? []; } = [];
}

public enum NewFileOpenBehavior
{
    ApplyLaunchMode,
    CurrentWindow
}