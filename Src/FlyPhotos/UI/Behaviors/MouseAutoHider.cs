#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using FlyPhotos.Infra.Interop;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace FlyPhotos.UI.Behaviors;

/// <summary>
/// A custom Grid that exposes the ProtectedCursor property for easy access.
/// This is required because UIElement.ProtectedCursor has a protected setter,
/// preventing external classes from modifying it directly.
/// </summary>
public sealed partial class CursorHost : Grid
{
    public InputCursor? PublicCursor
    {
        get => ProtectedCursor;
        set => ProtectedCursor = value;
    }
}

/// <summary>
/// Manages mouse cursor visibility, hiding it after a period of inactivity
/// and showing it again on any pointer activity.
/// </summary>
public sealed class MouseAutoHider : IDisposable
{
    private readonly List<CursorHost> _targets;
    private readonly DispatcherTimer _hideTimer;
    private bool _isCursorHidden;
    private bool _disposed;
    private bool _enabled;
    private bool _forceHide;

    // The pre-loaded invisible cursor resource.
    private readonly InputCursor? _transparentCursor;
    // The pre-loaded visible cursor resource.
    private readonly InputCursor _defaultCursor = InputSystemCursor.Create(InputSystemCursorShape.Arrow);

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
    /// Gets or sets whether the cursor should be forcibly hidden (e.g., during slideshow).
    /// When true, the cursor is hidden immediately and remains hidden regardless of
    /// the <see cref="Enabled"/> setting or mouse activity.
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
                HideCursor();
                _hideTimer.Stop();
            }
            else
            {
                ShowCursorInternal();
                UpdateTimerState();
            }
        }
    }   
    public MouseAutoHider(CursorHost target, bool enabled, TimeSpan hideDelay)
        : this(new[] { target }, enabled, hideDelay)
    {
    }

    public MouseAutoHider(IEnumerable<CursorHost> targets, bool enabled, TimeSpan hideDelay)
    {
        if (targets == null) throw new ArgumentNullException(nameof(targets));
        _targets = targets.ToList();
        if (_targets.Count == 0) throw new ArgumentException("At least one target is required.", nameof(targets));

        _enabled = enabled;
        _hideTimer = new DispatcherTimer { Interval = hideDelay };
        _hideTimer.Tick += HideTimer_Tick;

        // Load the transparent cursor from the Assets folder.
        var cursorPath = Path.Combine(AppContext.BaseDirectory, "Assets", "transparent.cur");
        _transparentCursor = Win32CursorMethods.LoadCursor(cursorPath);
        if (_transparentCursor == null)
        {
            Debug.WriteLine($"MouseAutoHider: failed to load transparent cursor from '{cursorPath}'. Cursor hiding will be a no-op.");
        }

        foreach (var target in _targets)
        {
            target.PublicCursor = _defaultCursor;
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
        if (_isCursorHidden || _transparentCursor == null) return;
        foreach (var target in _targets)
        {
            target.PublicCursor = _transparentCursor;
        }
        _isCursorHidden = true;
    }

    private void ShowCursorInternal()
    {
        if (!_isCursorHidden) return;
        foreach (var target in _targets)
        {
            target.PublicCursor = _defaultCursor;
        }
        _isCursorHidden = false;
    }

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
            target.PublicCursor = null; // Restore default system cursor
        }
        
        _transparentCursor?.Dispose();
        _defaultCursor?.Dispose();
    }
    /// <summary>
    /// Manually reports user activity to reset the auto-hide timer and show the cursor.
    /// Used for elements like Win2D Canvas that intercept pointer events and don't bubble them up.
    /// </summary>
    public void ReportActivity()
    {
        if (_forceHide) return;
        ShowCursorInternal();
        ResetTimer();
    }
}