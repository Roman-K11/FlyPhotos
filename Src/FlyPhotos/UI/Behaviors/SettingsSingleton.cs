#nullable enable
using System;
using System.IO.MemoryMappedFiles;
using System.Threading;
using FlyPhotos.Infra.Interop;

namespace FlyPhotos.UI.Behaviors;

internal sealed class SettingsSingleton : IDisposable
{
    private const string MutexName = @"Local\FlyPhotos_Settings_Mutex";
    private const string MapName = @"Local\FlyPhotos_Settings_Hwnd";
    private const int WM_SYSCOMMAND = 0x0112;
    private const int SC_RESTORE = 0xF120;

    private readonly Mutex _mutex;
    private readonly MemoryMappedFile? _map;
    private readonly MemoryMappedViewAccessor? _view;
    private readonly bool _ownsMutex;
    private bool _disposed;

    public bool IsOwner => _ownsMutex;

    /// <summary>
    /// Returns null when another process already owns the settings window
    /// (after signalling it to the foreground). Caller must not use the
    /// returned instance when null.
    /// </summary>
    public static SettingsSingleton? TryAcquire(out bool becameOwner)
    {
        try
        {
            var instance = new SettingsSingleton(out becameOwner);
            if (!becameOwner)
            {
                instance.SignalExisting();
                instance.Dispose();
                return null;
            }
            return instance;
        }
        catch (Exception ex)
        {
            // Never let synchronization primitives escape into the XAML event handler:
            // an unhandled exception from async void is stowed by WinUI and kills the process (0xc000027b).
            becameOwner = false;
            System.Diagnostics.Debug.WriteLine($"SettingsSingleton.TryAcquire failed: {ex}");
            return null; // Degrade gracefully: settings just don't open.
        }
    }

    private SettingsSingleton(out bool acquired)
    {
        _mutex = new Mutex(initiallyOwned: false, MutexName, out var createdNew);
        // WaitOne(0): peek without blocking. Only treat "we created it" as ownership.
        acquired = createdNew && _mutex.WaitOne(0);
        if (acquired)
        {
            _map = MemoryMappedFile.CreateOrOpen(MapName, sizeof(long));
            _view = _map.CreateViewAccessor();
        }
        // If !acquired, the mutex was NOT acquired — nothing to release.
    }

    public void PublishHwnd(IntPtr hwnd)
    {
        if (_disposed) return;
        if (_ownsMutex && _view != null) _view.Write(0, (long)hwnd);
    }

    public void ClearHwnd()
    {
        if (_disposed) return;
        if (_ownsMutex && _view != null) _view.Write(0, 0L);
    }

    private void SignalExisting()
    {
        try
        {
            using var map = MemoryMappedFile.OpenExisting(MapName);
            using var view = map.CreateViewAccessor();
            view.Read(0, out long raw);
            var hwnd = (IntPtr)raw;
            if (hwnd == IntPtr.Zero || !Win32Methods.IsWindow(hwnd)) return;
            
            // Add timeout to prevent hanging if the target window is unresponsive
            var result = Win32Methods.SendMessageTimeout(
                hwnd, 
                WM_SYSCOMMAND, 
                (IntPtr)SC_RESTORE, 
                IntPtr.Zero,
                Win32Methods.SMTO_ABORTIFHUNG | Win32Methods.SMTO_NOTIMEOUTIFNOTHUNG,
                2000, // 2 second timeout
                out _);
            
            if (result)
            {
                Win32Methods.SetForegroundWindow(hwnd);
            }
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_ownsMutex)
        {
            ClearHwnd();
            try { _mutex.ReleaseMutex(); } catch { }
        }
        _view?.Dispose();
        _map?.Dispose();
        _mutex.Dispose();
    }
}