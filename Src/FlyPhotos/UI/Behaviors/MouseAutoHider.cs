#nullable enable
using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Windows.UI.Core;

namespace FlyPhotos.UI.Behaviors;

/// <summary>
/// Automatically hides the mouse cursor after a period of inactivity.
/// Supports two independent modes:
/// - <see cref="Enabled"/>: user-controlled auto-hide (from settings)
/// - <see cref="ForceHide"/>: slideshow mode, always hides regardless of <see cref="Enabled"/>
/// 
/// Uses Win32 ShowCursor API for reliable cursor hiding in WinUI 3,
/// since CoreWindow.PointerCursor = null is not available.
/// </summary>
internal sealed class MouseAutoHider : IDisposable
{
    [DllImport("user32.dll")]
    private static extern int ShowCursor(bool bShow);

    private readonly UIElement _target;
    private readonly DispatcherTimer _hideTimer;
    private bool _isCursorHidden;
    private bool _disposed;

    /// <summary>
    /// Gets or sets whether the auto-hide feature is enabled based on user settings.
    /// When true, the cursor hides after the configured delay of inactivity.
    /// </summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            UpdateTimerState();
        }
    }
    private bool _enabled;

    /// <summary>
    /// Gets or sets whether the cursor should be forcibly hidden (e.g., during slideshow).
    /// When true, the cursor is hidden immediately and remains hidden regardless of the
    /// <see cref="Enabled"/> setting or mouse activity.
    /// </summary>
    public bool ForceHide
    {
        get => _forceHide;
        set
        {
            if (_forceHide == value) return;
            _forceHide = value;
            
            if (_forceHide)
            {
                // Immediately hide cursor and stop the timer
                HideCursor();
                _hideTimer.Stop();
            }
            else
            {
                // Show cursor and restart the timer if Enabled is true
                ShowCursorInternal();
                UpdateTimerState();
            }
        }
    }
    private bool _forceHide;

    /// <summary>
    /// Initializes a new instance of the <see cref="MouseAutoHider"/> class.
    /// </summary>
    /// <param name="target">The UI element to track pointer movement on.</param>
    /// <param name="enabled">Whether auto-hide is enabled by default (from settings).</param>
    /// <param name="hideDelay">The delay before hiding the cursor after inactivity.</param>
    public MouseAutoHider(UIElement target, bool enabled, TimeSpan hideDelay)
    {
        _target = target ?? throw new ArgumentNullException(nameof(target));
        _enabled = enabled;

        _hideTimer = new DispatcherTimer { Interval = hideDelay };
        _hideTimer.Tick += HideTimer_Tick;

        _target.PointerMoved += Target_PointerMoved;
        _target.PointerEntered += Target_PointerEntered;

        // Start the timer if enabled
        UpdateTimerState();
    }

    private void Target_PointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_forceHide) return; // Ignore mouse movement when forced to hide
        
        ShowCursorInternal();
        ResetTimer();
    }

    private void Target_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_forceHide) return; // Ignore mouse movement when forced to hide
        
        ShowCursorInternal();
        ResetTimer();
    }

    private void HideTimer_Tick(object? sender, object e)
    {
        if (_forceHide) return; // Should not happen, but safety check
        
        HideCursor();
        _hideTimer.Stop(); // Stop the timer after hiding
    }

    private void ResetTimer()
    {
        if (!Enabled || _forceHide) return;
        
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private void UpdateTimerState()
    {
        if (_forceHide)
        {
            _hideTimer.Stop();
            return;
        }

        if (Enabled)
        {
            // Show cursor and start timer
            ShowCursorInternal();
            _hideTimer.Start();
        }
        else
        {
            // Stop timer and show cursor
            _hideTimer.Stop();
            ShowCursorInternal();
        }
    }

    private void HideCursor()
    {
        if (_isCursorHidden) return;
        
        // ShowCursor returns the current counter. We call it with FALSE to decrement.
        // Keep calling until the counter is negative (cursor hidden).
        while (ShowCursor(false) >= 0) { }
        
        _isCursorHidden = true;
    }

    private void ShowCursorInternal()
    {
        if (!_isCursorHidden) return;
        
        // ShowCursor returns the current counter. We call it with TRUE to increment.
        // Keep calling until the counter is non-negative (cursor visible).
        while (ShowCursor(true) < 0) { }
        
        _isCursorHidden = false;
    }

    /// <summary>
    /// Releases all resources and ensures the cursor is visible.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _hideTimer.Stop();
        _hideTimer.Tick -= HideTimer_Tick;
        _target.PointerMoved -= Target_PointerMoved;
        _target.PointerEntered -= Target_PointerEntered;

        // Ensure cursor is visible when disposing
        ShowCursorInternal();
    }
}