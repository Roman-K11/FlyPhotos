#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;

namespace FlyPhotos.UI.Behaviors;

/// <summary>
/// Automatically hides the mouse cursor after a period of inactivity.
/// Supports tracking multiple UI elements (e.g., MainLayout and D2dCanvas) 
/// to ensure cursor auto-hide works even when Win2D intercepts pointer input.
/// </summary>
internal sealed class MouseAutoHider : IDisposable
{
    [DllImport("user32.dll")]
    private static extern int ShowCursor(bool bShow);

    private readonly List<UIElement> _targets;
    private readonly DispatcherTimer _hideTimer;
    private bool _isCursorHidden;
    private bool _disposed;
    private bool _enabled;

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

    /// <summary>
    /// Initializes a new instance for a single UI element (backward compatibility).
    /// </summary>
    public MouseAutoHider(UIElement target, bool enabled, TimeSpan hideDelay)
        : this(new[] { target }, enabled, hideDelay)
    {
    }

    /// <summary>
    /// Initializes a new instance for multiple UI elements.
    /// Pointer events are tracked on all targets, ensuring cursor auto-hide works
    /// even when some elements (e.g., Win2D CanvasAnimatedControl) intercept pointer input.
    /// </summary>
    public MouseAutoHider(IEnumerable<UIElement> targets, bool enabled, TimeSpan hideDelay)
    {
        if (targets == null) throw new ArgumentNullException(nameof(targets));
        _targets = targets.ToList();
        if (_targets.Count == 0) throw new ArgumentException("At least one target is required.", nameof(targets));
        
        _enabled = enabled;
        _hideTimer = new DispatcherTimer { Interval = hideDelay };
        _hideTimer.Tick += HideTimer_Tick;

        foreach (var target in _targets)
        {
            target.PointerMoved += Target_PointerMoved;
            target.PointerEntered += Target_PointerEntered;
        }

        UpdateTimerState();
    }

    private void Target_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        ShowCursorInternal();
        ResetTimer();
    }

    private void Target_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        ShowCursorInternal();
        ResetTimer();
    }

    private void HideTimer_Tick(object? sender, object e)
    {
        HideCursor();
        _hideTimer.Stop();
    }

    private void ResetTimer()
    {
        if (!Enabled) return;
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private void UpdateTimerState()
    {
        if (Enabled)
        {
            ShowCursorInternal();
            _hideTimer.Start();
        }
        else
        {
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
        foreach (var target in _targets)
        {
            target.PointerMoved -= Target_PointerMoved;
            target.PointerEntered -= Target_PointerEntered;
        }

        ShowCursorInternal();
    }
}