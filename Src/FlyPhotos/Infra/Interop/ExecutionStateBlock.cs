#nullable enable
using System;
using System.Runtime.InteropServices;

namespace FlyPhotos.Infra.Interop;

/// <summary>
/// RAII wrapper around the Win32 SetThreadExecutionState API.
/// Prevents the system from entering sleep mode or turning off the display
/// while the object is alive. Automatically resets the execution state when disposed.
/// 
/// Usage:
/// <code>
/// using var _ = new ExecutionStateBlock();
/// // System will not sleep or turn off display until this scope exits
/// </code>
/// </summary>
/// <remarks>
/// This is critical for slideshow mode: without this, the system might turn off
/// the display after the configured idle timeout, interrupting the slideshow.
/// The RAII pattern ensures the state is always reset, even if an exception occurs.
/// </remarks>
internal sealed class ExecutionStateBlock : IDisposable
{
    // Win32 execution state flags
    private const uint ES_CONTINUOUS = 0x80000000;
    private const uint ES_DISPLAY_REQUIRED = 0x00000002;
    private const uint ES_SYSTEM_REQUIRED = 0x00000001;

    private bool _disposed;

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern uint SetThreadExecutionState(uint esFlags);

    /// <summary>
    /// Initializes a new instance and immediately prevents sleep/display-off.
    /// </summary>
    public ExecutionStateBlock()
    {
        // Prevent the system from sleeping and the display from turning off.
        // ES_CONTINUOUS makes this setting persistent until explicitly reset.
        SetThreadExecutionState(ES_CONTINUOUS | ES_DISPLAY_REQUIRED | ES_SYSTEM_REQUIRED);
    }

    /// <summary>
    /// Resets the execution state to default system behavior.
    /// Called automatically when the object is disposed (via using statement).
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        
        // Reset to default: allow the system to sleep and turn off display again.
        // ES_CONTINUOUS alone clears the previous flags.
        SetThreadExecutionState(ES_CONTINUOUS);
        
        _disposed = true;
    }
}