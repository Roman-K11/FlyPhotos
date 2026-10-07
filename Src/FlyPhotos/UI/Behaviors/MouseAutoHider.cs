#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;

namespace FlyPhotos.UI.Behaviors;

/// <summary>
/// Automatically hides the mouse cursor after a period of inactivity.
/// Uses native WinUI 3 ProtectedCursor API (no external .cur files needed).
/// Supports multiple targets (e.g., MainLayout and D2dCanvas) to ensure 
/// cursor auto-hide works even when Win2D intercepts pointer input.
/// </summary>
internal sealed class MouseAutoHider : IDisposable
{
    private readonly List<FrameworkElement> _targets;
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
    public MouseAutoHider(FrameworkElement target, bool enabled, TimeSpan hideDelay)
        : this(new[] { target }, enabled, hideDelay)
    {
    }

    /// <summary>
    /// Initializes a new instance for multiple UI elements.
    /// Pointer events are tracked on all targets, ensuring cursor auto-hide works
    /// even when some elements (e.g., Win2D CanvasAnimatedControl) intercept pointer input.
    /// </summary>
    public MouseAutoHider(IEnumerable<FrameworkElement> targets, bool enabled, TimeSpan hideDelay)
    {
        if (targets == null) throw new ArgumentNullException(nameof(targets));
        _targets = targets.ToList();
        if (_targets.Count == 0) throw new ArgumentException("At least one valid FrameworkElement target is required.", nameof(targets));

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
        foreach (var target in _targets)
        {
            // Native WinUI 3 API: create a standard arrow cursor and make it invisible.
            target.ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.Arrow);
            target.ProtectedCursor.Visible = false;
        }
        _isCursorHidden = true;
    }

    private void ShowCursorInternal()
    {
        if (!_isCursorHidden) return;
        foreach (var target in _targets)
        {
            // Clearing ProtectedCursor restores the default system cursor.
            target.ProtectedCursor = null;
        }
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