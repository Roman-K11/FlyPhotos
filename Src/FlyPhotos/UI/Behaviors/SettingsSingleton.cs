#nullable enable
using System;
using System.IO.MemoryMappedFiles;
using System.Threading;
using FlyPhotos.Infra.Interop;

namespace FlyPhotos.UI.Behaviors;

internal sealed class SettingsSingleton : IDisposable
{
    private const string MutexName = @"Global\FlyPhotos_Settings_Mutex";
    private const string MapName = @"Global\FlyPhotos_Settings_Hwnd";
    private const int WM_SYSCOMMAND = 0x0112;
    private const int SC_RESTORE = 0xF120;

    private readonly Mutex _mutex;
    private readonly MemoryMappedFile? _map;
    private readonly MemoryMappedViewAccessor? _view;
    private readonly bool _ownsMutex;

    public bool IsOwner => _ownsMutex;

    public static SettingsSingleton TryAcquire(out bool becameOwner)
    {
        var instance = new SettingsSingleton(out becameOwner);
        if (!becameOwner)
        {
            instance.SignalExisting();
            instance.Dispose();
        }
        return instance;
    }

    private SettingsSingleton(out bool acquired)
    {
        _mutex = new Mutex(initiallyOwned: true, MutexName, out acquired);
        _ownsMutex = acquired;

        if (acquired)
        {
            _map = MemoryMappedFile.CreateOrOpen(MapName, sizeof(long));
            _view = _map.CreateViewAccessor();
        }
    }

    public void PublishHwnd(IntPtr hwnd)
    {
        if (_ownsMutex && _view != null) _view.Write(0, (long)hwnd);
    }

    public void ClearHwnd()
    {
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

            Win32Methods.PostMessage(hwnd, WM_SYSCOMMAND, (IntPtr)SC_RESTORE, IntPtr.Zero);
            Win32Methods.SetForegroundWindow(hwnd);
        }
        catch { }
    }

    public void Dispose()
    {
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