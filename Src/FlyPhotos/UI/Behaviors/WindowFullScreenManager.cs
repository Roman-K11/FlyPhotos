#nullable enable
using System;
using System.Runtime.InteropServices;
using FlyPhotos.Infra.Interop;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using WinRT.Interop;

namespace FlyPhotos.UI.Behaviors;

/// <summary>
///     Manages full-screen toggling, maximization, restore, and minimization for a WinUI 3 window.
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

    private readonly nint _hwnd;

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
        _hwnd = WindowNative.GetWindowHandle(window);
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
            // Save current geometry before maximizing to allow precise restoration later.
            var hwnd = WindowNative.GetWindowHandle(_window);
            Win32Methods.GetWindowPlacement(hwnd, out var placement);
            _savedPlacement = placement;
            GetWindowRect(hwnd, out var rect);
            _savedRect = rect;

            op.Maximize();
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
                op.Restore();
                // Apply the saved geometry (Aero Snap or custom size) after transitioning state.
                RestoreWindowGeometry();
            }
        }
        else if (AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen)
        {
            FullScreenToggled?.Invoke(false);
            exitFullScreenButton?.Visibility = Visibility.Collapsed;
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            RestoreWindowGeometry();
        }
    }

    /// <summary>
    /// Gets the window's client area in physical screen pixels.
    /// </summary>
    internal bool TryGetClientScreenRect(out RectInt32 rect)
    {
        rect = default;
        var origin = new Win32Methods.POINT();
        if (!Win32Methods.ClientToScreen(_hwnd, ref origin) ||
            !Win32Methods.GetClientRect(_hwnd, out var client))
            return false;

        rect = new RectInt32(origin.X, origin.Y, client.Right - client.Left, client.Bottom - client.Top);
        return true;
    }

    /// <summary>
    /// Restores the window and makes its client area match the requested screen-space rectangle.
    /// </summary>
    /// <param name="clientRect">The desired client-area rectangle in physical screen pixels, already
    /// passed through <see cref="ConstrainToWorkArea"/>.</param>
    /// <param name="exitFullScreenButton">The optional button to hide when leaving full-screen mode.</param>
    internal void RestoreToClientRect(RectInt32 clientRect, UIElement? exitFullScreenButton = null)
    {
        var hwnd = _hwnd;

        void SetTransitionsDisabled(int disabled) => Win32Methods.DwmSetWindowAttribute(
            hwnd, Win32Methods.DWMWA_TRANSITIONS_FORCEDISABLED, ref disabled, sizeof(int));

        // The image has already been prepared for the destination client rect. Suppress the
        // DWM resize transition so Windows does not move the photo during this transition.
        SetTransitionsDisabled(1);
        try
        {
            // Seed the hidden normal placement with the requested rectangle so the presenter switch
            // reveals the window near its destination instead of at the old bounds. This is only a
            // flicker hint — the exact geometry is applied by AlignClientRect below, because the real
            // non-client offsets cannot be derived from system metrics on a window that extends its
            // content into the title bar (they are asymmetric: ~0 at the top, a resize border
            // elsewhere) and cannot be measured at all while the full-screen presenter is live.
            Win32Methods.GetWindowPlacement(hwnd, out var placement);
            placement.rcNormalPosition = new Win32Methods.RECT
            {
                Left = clientRect.X,
                Top = clientRect.Y,
                Right = clientRect.X + clientRect.Width,
                Bottom = clientRect.Y + clientRect.Height
            };
            placement.showCmd = Win32Methods.SW_SHOWNORMAL;

            var wasFullScreen = AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;

            Win32Methods.SetWindowPlacement(hwnd, in placement);

            if (wasFullScreen)
            {
                exitFullScreenButton?.Visibility = Visibility.Collapsed;
                AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
                FullScreenToggled?.Invoke(false);
            }

            AlignClientRect(hwnd, clientRect);
        }
        finally
        {
            SetTransitionsDisabled(0);
        }
    }

    /// <summary>The work area (excluding taskbar) of the monitor the window is on, in physical pixels.</summary>
    internal RectInt32 WorkArea => DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;

    /// <summary>
    /// Shrinks and moves <paramref name="clientRect"/> as needed to fit inside <paramref name="workArea"/>.
    /// </summary>
    internal static RectInt32 ConstrainToWorkArea(RectInt32 clientRect, RectInt32 workArea)
    {
        var width = Math.Min(clientRect.Width, workArea.Width);
        var height = Math.Min(clientRect.Height, workArea.Height);
        var maxX = workArea.X + workArea.Width - width;
        var maxY = workArea.Y + workArea.Height - height;

        return new RectInt32(
            Math.Clamp(clientRect.X, workArea.X, maxX),
            Math.Clamp(clientRect.Y, workArea.Y, maxY),
            width,
            height);
    }

    /// <summary>
    /// Positions the window so its client area matches <paramref name="targetClientRect"/> exactly,
    /// using measured (not estimated) non-client offsets.
    /// </summary>
    private static void AlignClientRect(nint hwnd, RectInt32 targetClientRect)
    {
        if (!Win32Methods.GetWindowRect(hwnd, out var windowRect) ||
            !Win32Methods.GetClientRect(hwnd, out var clientRect))
            return;

        var clientOrigin = new Win32Methods.POINT();
        if (!Win32Methods.ClientToScreen(hwnd, ref clientOrigin))
            return;

        var extraLeft = clientOrigin.X - windowRect.Left;
        var extraTop = clientOrigin.Y - windowRect.Top;
        var extraWidth = windowRect.Right - windowRect.Left - clientRect.Right;
        var extraHeight = windowRect.Bottom - windowRect.Top - clientRect.Bottom;

        var desiredLeft = targetClientRect.X - extraLeft;
        var desiredTop = targetClientRect.Y - extraTop;
        var desiredWidth = targetClientRect.Width + extraWidth;
        var desiredHeight = targetClientRect.Height + extraHeight;

        if (desiredLeft == windowRect.Left && desiredTop == windowRect.Top &&
            desiredWidth == windowRect.Right - windowRect.Left &&
            desiredHeight == windowRect.Bottom - windowRect.Top)
            return;

        Win32Methods.SetWindowPos(hwnd, 0, desiredLeft, desiredTop, desiredWidth, desiredHeight,
            Win32Methods.SWP_NOACTIVATE | Win32Methods.SWP_NOZORDER);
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
    }

    /// <summary>
    /// Raised just before the window enters the minimized state. Fires from both the
    /// MinimizeWindow hotkey and a system-triggered minimize, after the presenter has
    /// been moved out of full-screen. Listeners (the photo window) pause the slideshow
    /// here so its timer does not advance while the window is invisible.
    /// </summary>
    internal event Action? Minimized;

    /// <summary>
    /// Raised when the window is restored from minimize. If the window was minimized
    /// from full-screen, the full-screen presenter is already re-attached when this
    /// fires. Listeners resume a paused slideshow here.
    /// </summary>
    internal event Action? RestoredFromMinimize;

    private bool _wasFullScreenBeforeMinimize;
    private bool _wasMinimized;
    /// <summary>
    /// Diagnostics-only: exposes the private minimize flag so WindowPlacementManager's
    /// WM logging can read it without reflection. Remove once the minimize/restore
    /// detection is verified, or keep if the log line is permanent.
    /// </summary>
    internal bool WasMinimizedForDebug => _wasMinimized;

    /// <summary>
    /// Prepares the window for minimize: moves the presenter out of full-screen (WinUI 3
    /// cannot minimize a full-screen presenter directly) and records the state needed to
    /// rebuild it on restore. Both the MinimizeWindow hotkey and the system minimize path
    /// call this; the actual minimize is performed by the caller.
    /// </summary>
    internal void PrepareForMinimize()
    {
        TransitionStarted?.Invoke();

        if (AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen)
        {
            _wasFullScreenBeforeMinimize = true;
            FullScreenToggled?.Invoke(false);

            // SetPresenter(Overlapped) preserves the current (full-screen) bounds, which
            // Windows then records as the "restore bounds" for SW_MINIMIZE. On restore,
            // a window sized exactly to the work area is auto-classified as Maximized,
            // so the user comes back to Maximized instead of the pre-full-screen geometry.
            // Move the window to the saved pre-full-screen geometry BEFORE minimizing so
            // the restore target is what the user actually left.
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);

            var hwnd = WindowNative.GetWindowHandle(_window);
            if (_savedRect is { } rect)
            {
                // Restored / Aero Snap geometry: raw pixel bounds.
                SetWindowPos(hwnd, 0,
                    rect.Left, rect.Top,
                    rect.Right - rect.Left, rect.Bottom - rect.Top,
                    SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            }
            else if (_savedPlacement is { } placement && placement.showCmd == Win32Methods.SW_SHOWMAXIMIZED)
            {
                // Maximized before full-screen: restore the Maximized state.
                Win32Methods.SetWindowPlacement(hwnd, in placement);
            }

            // _savedPlacement / _savedRect are intentionally NOT cleared: they will be
            // consumed by the eventual Restore() so leaving full-screen after a minimize/
            // restore still lands in the original pre-full-screen geometry.
        }
        else
        {
            _wasFullScreenBeforeMinimize = false;
        }

        _wasMinimized = true;
        Minimized?.Invoke();
    }

    /// <summary>
    /// Minimizes the window via the Overlapped presenter. Hotkey path: called after
    /// PrepareForMinimize. The system minimize path (WM_SYSCOMMAND SC_MINIMIZE) calls
    /// PrepareForMinimize and ShowWindow(SW_MINIMIZE) instead, so this method and that
    /// path never overlap.
    /// </summary>
    internal void Minimize()
    {
        PrepareForMinimize();
        (AppWindow.Presenter as OverlappedPresenter)?.Minimize();
        ScheduleTransitionCompletion();
    }

    /// <summary>
    /// Rebuilds the pre-minimize presenter state after the window becomes visible again.
    /// Called synchronously from WM_SHOWWINDOW so the full-screen presenter is in place
    /// before the first paint, avoiding a visible Maximized → FullScreen flicker.
    /// No-op when the window was not actually minimized, so the first show of a fresh
    /// window is unaffected.
    /// </summary>
    internal void RestoreFromMinimize()
    {
        if (!_wasMinimized) return;
        _wasMinimized = false;

        if (_wasFullScreenBeforeMinimize)
        {
            _wasFullScreenBeforeMinimize = false;

            // SetPresenter(FullScreen) inside WM_SIZE / WM_ACTIVATE is too early:
            // WinUI 3 has not finished its restore transition yet, and the next
            // Activate() resets the presenter back to Overlapped. Defer the switch
            // to the dispatcher so it runs after the restore transition settles.
            // This is the documented workaround for the same problem in kiosk mode.
            _window.DispatcherQueue.TryEnqueue(() =>
            {
                if (AppWindow.Presenter.Kind != AppWindowPresenterKind.FullScreen)
                {
                    AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
                }
                FullScreenToggled?.Invoke(true);
                ScheduleTransitionCompletion();
                RestoredFromMinimize?.Invoke();
            });
        }
        else
        {
            // Not a full-screen restore: notify listeners immediately.
            RestoredFromMinimize?.Invoke();
        }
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