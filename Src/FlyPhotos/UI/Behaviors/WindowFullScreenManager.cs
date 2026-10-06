#nullable enable
using System;
using System.Runtime.InteropServices;
using FlyPhotos.Infra.Interop;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace FlyPhotos.UI.Behaviors;

/// <summary>
///     Manages full-screen toggling, maximization, restore, and minimization for a WinUI 3 window.
/// </summary>
/// <remarks>
///     Raises <see cref="FullScreenToggled"/> so that a companion placement
///     manager can suspend geometry capture while the window is in full-screen mode,
///     without either class holding a reference to the other.
///     
///     Raises <see cref="TransitionStarted"/> and <see cref="TransitionCompleted"/> to allow 
///     the UI layer to hide the DirectX canvas during state changes, preventing layout lag 
///     and rendering artifacts (the "Blackout" approach).
/// </remarks>
internal sealed class WindowFullScreenManager
{
    // --- Local Win32 P/Invoke Declarations to avoid Win32Methods missing definitions ---
    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out Win32Methods.RECT lpRect);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter,
        int X, int Y, int cx, int cy, uint uFlags);

    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;

    private readonly Window _window;
    private AppWindow AppWindow => _window.AppWindow;

    // Captured state variables for robust window geometry preservation.
    // Used for FullScreen and Maximize transitions to correctly restore Aero Snap and custom sizes.
    private Win32Methods.WINDOWPLACEMENT? _savedPlacement;
    private Win32Methods.RECT? _savedRect;

    /// <summary>
    ///     Raised when full-screen is entered (<see langword="true" />) or exited (<see langword="false" />).
    /// </summary>
    internal event Action<bool>? FullScreenToggled;

    /// <summary>
    ///     Raised immediately before a window state transition (Maximize, Restore, FullScreen, Minimize).
    ///     Used by the UI layer to hide the DirectX canvas and prevent rendering artifacts.
    /// </summary>
    internal event Action? TransitionStarted;

    /// <summary>
    ///     Raised after the window state transition has settled.
    ///     Used by the UI layer to show the DirectX canvas again.
    /// </summary>
    internal event Action? TransitionCompleted;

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

    /// <summary>
    ///     Maximizes the window. Saves the current geometry (including Aero Snap bounds)
    ///     so that Restore() can accurately return to the exact previous state.
    /// </summary>
    internal void Maximize()
    {
        // { State: ... } reads a member to root the projection under NativeAOT+Release. See Restore().
        if (AppWindow.Presenter.Kind == AppWindowPresenterKind.Overlapped &&
            AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored } op)
        {
            TransitionStarted?.Invoke();

            // Save current geometry before maximizing to allow precise restoration later.
            var hwnd = WindowNative.GetWindowHandle(_window);
            Win32Methods.GetWindowPlacement(hwnd, out var placement);
            _savedPlacement = placement;
            GetWindowRect(hwnd, out var rect);
            _savedRect = rect;

            op.Maximize();
            ScheduleTransitionCompletion();
        }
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
        // the QueryInterface yields nothing. Debug and non-AOT builds are unaffected.
        //
        // The `is OverlappedPresenter { State: ... }` patterns used below ARE safe precisely because
        // they read a member (.State / .Restore): that member reference roots the projection mapping.
        if (AppWindow.Presenter.Kind == AppWindowPresenterKind.Overlapped)
        {
            if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized } op)
            {
                TransitionStarted?.Invoke();
                op.Restore();
                // Apply the saved geometry (Aero Snap or custom size) after transitioning state.
                RestoreWindowGeometry();
                ScheduleTransitionCompletion();
            }
        }
        else if (AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen)
        {
            TransitionStarted?.Invoke();
            FullScreenToggled?.Invoke(false);
            exitFullScreenButton?.Visibility = Visibility.Collapsed;
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            RestoreWindowGeometry();
            ScheduleTransitionCompletion();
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
        // 1. Signal UI to hide the canvas BEFORE the presenter changes to prevent artifacts.
        TransitionStarted?.Invoke();

        if (AppWindow.Presenter.Kind == AppWindowPresenterKind.Overlapped)
        {
            // Capture both WINDOWPLACEMENT and exact screen RECT to fully preserve geometry contexts.
            var hwnd = WindowNative.GetWindowHandle(_window);
            Win32Methods.GetWindowPlacement(hwnd, out var placement);
            _savedPlacement = placement;
            GetWindowRect(hwnd, out var rect);
            _savedRect = rect;

            AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            exitFullScreenButton?.Visibility = Visibility.Visible;
            // Fires last so a subscribed caption-button fader's hide decision (if auto-hide is
            // enabled) is the one that sticks, instead of being clobbered by the Visible set above.
            FullScreenToggled?.Invoke(true);
        }
        else if (AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen)
        {
            FullScreenToggled?.Invoke(false);
            exitFullScreenButton?.Visibility = Visibility.Collapsed;
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            RestoreWindowGeometry();
        }

        // 2. Signal UI to show the canvas AFTER the layout has settled.
        ScheduleTransitionCompletion();
    }

    /// <summary>
    ///     Minimizes the window to the taskbar. When in full-screen mode, it seamlessly
    ///     switches the presenter to Overlapped first to prevent standard WinUI 3 render crash bugs,
    ///     clears geometry state, and minimizes via the overlapped presenter.
    /// </summary>
    internal void Minimize()
    {
        TransitionStarted?.Invoke();

        if (AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen)
        {
            // Switch presenter to Overlapped to prevent WinUI 3 render crashes
            FullScreenToggled?.Invoke(false);
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            _savedPlacement = null;
            _savedRect = null;

            if (AppWindow.Presenter is OverlappedPresenter op)
            {
                op.Minimize();
            }
        }
        else if (AppWindow.Presenter.Kind == AppWindowPresenterKind.Overlapped)
        {
            if (AppWindow.Presenter is OverlappedPresenter op)
            {
                op.Minimize();
            }
        }

        // For minimize, we still schedule completion so the canvas opacity resets.
        // This prevents the canvas from staying invisible if the user quickly restores the window.
        ScheduleTransitionCompletion();
    }

    /// <summary>
    ///     Enqueues the TransitionCompleted event on the UI thread dispatcher.
    ///     This ensures the canvas is shown again only after WinUI 3 and DWM have 
    ///     finished processing the layout and presenter swap.
    /// </summary>
    private void ScheduleTransitionCompletion()
    {
        _window.DispatcherQueue.TryEnqueue(() => TransitionCompleted?.Invoke());
    }

    /// <summary>
    ///     Dynamically evaluates and accurately applies the correct Win32 restoration sequence
    ///     depending on whether the previous state was Maximized, Normal, or Aero-Snapped.
    /// </summary>
    private void RestoreWindowGeometry()
    {
        var hwnd = WindowNative.GetWindowHandle(_window);

        // Scenario A: Window was maximized before the state change.
        if (_savedPlacement is { } placement &&
            placement.showCmd == Win32Methods.SW_SHOWMAXIMIZED)
        {
            Win32Methods.SetWindowPlacement(hwnd, in placement);
            _savedPlacement = null;
            _savedRect = null;
            return;
        }

        // Scenario B: Window was in Normal or Aero Snap layout. Apply raw screen pixels via SetWindowPos
        // to bypass the internal normal-position fallback of GetWindowPlacement.
        if (_savedRect is { } rect)
        {
            int width = rect.Right - rect.Left;
            int height = rect.Bottom - rect.Top;

            // SWP_NOZORDER | SWP_NOACTIVATE preserves stack order and focus flags.
            // SWP_FRAMECHANGED forces DWM to recompute non-client padding bounds following a presenter swap.
            SetWindowPos(
                hwnd,
                IntPtr.Zero,
                rect.Left,
                rect.Top,
                width,
                height,
                SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);

            _savedRect = null;
            _savedPlacement = null;
            return;
        }

        // Safe cleanup fallback.
        _savedPlacement = null;
        _savedRect = null;
    }
}