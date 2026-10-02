#nullable enable
using System;
using FlyPhotos.Infra.Interop;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace FlyPhotos.UI.Behaviors;

/// <summary>
///     Manages full-screen toggling and restore for a WinUI 3 window.
/// </summary>
/// <remarks>
///     Raises <see cref="FullScreenToggled"/> so that a companion placement
///     manager can suspend geometry capture while the window is in full-screen mode,
///     without either class holding a reference to the other.
/// </remarks>
internal sealed class WindowFullScreenManager
{
    private readonly Window _window;
    private AppWindow AppWindow => _window.AppWindow;

    // Step 1. Replaced the boolean flag with a WINDOWPLACEMENT snapshot to capture precise window geometry.
    private Win32Methods.WINDOWPLACEMENT? _placementBeforeFullScreen;

    /// <summary>
    ///     Raised when full-screen is entered (<see langword="true" />) or exited (<see langword="false" />).
    /// </summary>
    internal event Action<bool>? FullScreenToggled;

    internal WindowFullScreenManager(Window window)
    {
        _window = window;
    }

    // .Kind discriminates without a memberless cast; { State: ... } reads a member to root the
    // OverlappedPresenter projection under NativeAOT+Release. See the full note in Restore().
    internal bool IsMaximizedOrFullScreen =>
        AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen ||
        (AppWindow.Presenter.Kind == AppWindowPresenterKind.Overlapped &&
         AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized });

    /// <summary>
    ///     Gets a value indicating whether the window is strictly in full-screen mode.
    /// </summary>
    internal bool IsFullScreen => AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
    
    internal void Maximize()
    {
        // { State: ... } reads a member to root the projection under NativeAOT+Release. See Restore().
        if (AppWindow.Presenter.Kind == AppWindowPresenterKind.Overlapped &&
            AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored } op)
            op.Maximize();
    }

    /// <summary>
    ///     Restores the window from a maximized or full-screen state to its normal overlapped (windowed) state.
    /// </summary>
    /// <param name="exitFullScreenButton">
    ///     An optional UI element (e.g., an 'Exit Full Screen' button) to collapse when
    ///     restoring from full-screen mode.
    /// </param>
    internal void Restore(UIElement? exitFullScreenButton = null)
    {
        // --- WinRT presenter checks under NativeAOT + Release ---
        // Discriminate the presenter via .Kind (a plain enum). A *memberless* type check such as
        // `is OverlappedPresenter` / `as OverlappedPresenter` can silently return false/null under
        // NativeAOT + Release: CsWinRT may not retain the projected type's vtable / type-mapping, so
        // the QueryInterface yields nothing. Debug and non-AOT builds are unaffected, which makes it
        // an easy regression to miss. See CsWinRT#1930 and microsoft-ui-xaml#10471 (both still open).
        //
        // The `is OverlappedPresenter { State: ... }` patterns used below ARE safe precisely because
        // they read a member (.State / .Restore): that member reference roots the projection mapping,
        // which is the same effect as the documented `Presenter.As<OverlappedPresenter>()` workaround.
        // Do NOT "simplify" these into a memberless cast — that reintroduces the silent AOT failure.
        if (AppWindow.Presenter.Kind == AppWindowPresenterKind.Overlapped)
        {
            if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized } op)
                op.Restore();
        }
        // Step 4. Synchronized the Restore method to utilize the captured WINDOWPLACEMENT snapshot.
        else if (AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen)
        {
            FullScreenToggled?.Invoke(false);
            exitFullScreenButton?.Visibility = Visibility.Collapsed;
            
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            
            if (_placementBeforeFullScreen is { } saved)
            {
                var hwnd = WindowNative.GetWindowHandle(_window);
                Win32Methods.SetWindowPlacement(hwnd, in saved);
                _placementBeforeFullScreen = null;
            }
        }
    }

    /// <summary>
    ///     Toggles the window between full-screen mode and the normal overlapped state.
    ///     Tracks previous window placement to avoid flickering and correctly restore geometry.
    /// </summary>
    /// <param name="exitFullScreenButton">
    ///     An optional UI element (e.g., an 'Exit Full Screen' button) to show during
    ///     full-screen mode and hide otherwise.
    /// </param>
    internal void ToggleFullScreen(UIElement? exitFullScreenButton = null)
    {
        // .Kind discriminates the presenter; the `is OverlappedPresenter { State: ... }` capture below
        // reads .State, which roots the projection so the cast resolves under NativeAOT + Release.
        // See the full note in Restore(). Refs: CsWinRT#1930, microsoft-ui-xaml#10471.
        // Do NOT reduce the State read to a memberless `is/as OverlappedPresenter`.
        if (AppWindow.Presenter.Kind == AppWindowPresenterKind.Overlapped)
        {
            // Step 2. Capture and save the WINDOWPLACEMENT snapshot before entering full-screen mode.
            var hwnd = WindowNative.GetWindowHandle(_window);
            Win32Methods.GetWindowPlacement(hwnd, out var placement);
            _placementBeforeFullScreen = placement;

            AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            exitFullScreenButton?.Visibility = Visibility.Visible;
            // Fires last so a subscribed caption-button fader's hide decision (if auto-hide is
            // enabled) is the one that sticks, instead of being clobbered by the Visible set above.
            FullScreenToggled?.Invoke(true);
        }
        else if (AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen)
        {
            // Step 3. Restore the window to its exact pre-fullscreen placement state.
            FullScreenToggled?.Invoke(false);
            exitFullScreenButton?.Visibility = Visibility.Collapsed;
            
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            
            if (_placementBeforeFullScreen is { } saved)
            {
                var hwnd = WindowNative.GetWindowHandle(_window);
                Win32Methods.SetWindowPlacement(hwnd, in saved);
                _placementBeforeFullScreen = null;
            }
        }
    }

    // Step 5. Removed the NoFlickerMaximize method completely, as its functionality 
    // is now fully absorbed by the atomic SetWindowPlacement call.
}
