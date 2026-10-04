#nullable enable
using System;
using System.Runtime.InteropServices;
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
    // --- Local Win32 P/Invoke Declarations to avoid Win32Methods missing definitions ---
    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out Win32Methods.RECT lpRect);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private const int SW_MINIMIZE = 6;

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

    // Step 1. Captured state variables for robust window geometry preservation.
    // WINDOWPLACEMENT tracks the Maximized/Normal states accurately.
    private Win32Methods.WINDOWPLACEMENT? _placementBeforeFullScreen;
    // RECT tracks precise real-time display coordinates, critical for restoring Windows Aero Snap bounds.
    private Win32Methods.RECT? _rectBeforeFullScreen;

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
    ///     Minimizes the window to the taskbar. When in full-screen mode, uses a direct
    ///     Win32 ShowWindow(SW_MINIMIZE) call to avoid the visual flicker of transitioning
    ///     through the overlapped state first. The presenter remains FullScreen so that
    ///     restoring from the taskbar returns directly to full-screen without intermediate
    ///     windowed frames.
    /// </summary>
    internal void Minimize()
    {
        var hwnd = WindowNative.GetWindowHandle(_window);

        if (AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen)
        {
            // Direct Win32 minimize — bypasses WinUI presenter transition, no flicker.
            // Presenter stays FullScreen, so restore from taskbar returns to full-screen.
            ShowWindow(hwnd, SW_MINIMIZE);
        }
        else if (AppWindow.Presenter.Kind == AppWindowPresenterKind.Overlapped)
        {
            // Standard minimize for windowed/maximized/snap states.
            if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized } op)
                op.Minimize();
            else if (AppWindow.Presenter is OverlappedPresenter op2)
                op2.Minimize();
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
        // Step 3. Synchronized the Restore path to call the advanced multi-scenario geometry restoration logic.
        else if (AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen)
        {
            FullScreenToggled?.Invoke(false);
            exitFullScreenButton?.Visibility = Visibility.Collapsed;
            
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            
            RestoreWindowGeometry();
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
            // Step 2. Capture both WINDOWPLACEMENT and exact screen RECT to fully preserve geometry contexts.
            var hwnd = WindowNative.GetWindowHandle(_window);
            
            Win32Methods.GetWindowPlacement(hwnd, out var placement);
            _placementBeforeFullScreen = placement;

            // Using local P/Invoke signature to capture absolute pixel geometry
            GetWindowRect(hwnd, out var rect);
            _rectBeforeFullScreen = rect;

            AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            exitFullScreenButton?.Visibility = Visibility.Visible;
            // Fires last so a subscribed caption-button fader's hide decision (if auto-hide is
            // enabled) is the one that sticks, instead of being clobbered by the Visible set above.
            FullScreenToggled?.Invoke(true);
        }
        else if (AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen)
        {
            // Step 3. Restore the window using advanced state branching to properly handle Aero Snap.
            FullScreenToggled?.Invoke(false);
            exitFullScreenButton?.Visibility = Visibility.Collapsed;
            
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            
            RestoreWindowGeometry();
        }
    }

    /// <summary>
    ///     Step 4. Dynamically evaluates and accurately applies the correct Win32 restoration sequence
    ///     depending on whether the previous state was Maximized, Normal, or Aero-Snapped.
    /// </summary>
    private void RestoreWindowGeometry()
    {
        var hwnd = WindowNative.GetWindowHandle(_window);

        // Scenario A: Window was maximized. Use SetWindowPlacement to cleanly trigger system maximization.
        if (_placementBeforeFullScreen is { } placement &&
            placement.showCmd == Win32Methods.SW_SHOWMAXIMIZED)
        {
            Win32Methods.SetWindowPlacement(hwnd, in placement);
            _placementBeforeFullScreen = null;
            _rectBeforeFullScreen = null;
            return;
        }

        // Scenario B: Window was in Normal or Aero Snap layout. Apply raw screen pixels via SetWindowPos
        // to bypass the internal normal-position fallback of GetWindowPlacement.
        // Fixed CS1061 errors by capitalizing property accessors (.Left, .Top, .Right, .Bottom).
        if (_rectBeforeFullScreen is { } rect)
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

            _rectBeforeFullScreen = null;
            _placementBeforeFullScreen = null;
            return;
        }

        // Safe cleanup fallback.
        _placementBeforeFullScreen = null;
        _rectBeforeFullScreen = null;
    }
    // Step 5. Removed the NoFlickerMaximize method completely, as its functionality 
    // is now fully absorbed by the atomic SetWindowPlacement call.
}
