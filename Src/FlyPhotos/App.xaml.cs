#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Infra.Interop;
using FlyPhotos.Infra.Localization;
using FlyPhotos.Services;
using FlyPhotos.UI.Views;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using NLog;
using WinUIEx;
using LaunchActivatedEventArgs = Microsoft.UI.Xaml.LaunchActivatedEventArgs;

namespace FlyPhotos;

/// <summary>
///     Provides application-specific behavior to supplement the default Application class.
/// </summary>
public partial class App : Microsoft.UI.Xaml.Application
{
    private IReadOnlyList<string> _selectedFilePaths = Array.Empty<string>();
    private static Mutex? _mutex;
    private PhotoDisplayWindow? _photoDisplayWindow;

    /// <summary>
    ///     Bundled Segoe Fluent Icons font, loaded from the app package path (the "FluentIcons"
    ///     resource in App.xaml). Use for code-behind FontIcons so they render identically on
    ///     Windows 10/11 and in both packaged and unpackaged builds, independent of any
    ///     system-installed font.
    /// </summary>
    public static Microsoft.UI.Xaml.Media.FontFamily FluentIconFont =>
        (Microsoft.UI.Xaml.Media.FontFamily)Microsoft.UI.Xaml.Application.Current.Resources["FluentIcons"];

    /// <summary>
    ///     Initializes the singleton application object.  This is the first line of authored code
    ///     executed, and as such is the logical equivalent of main() or WinMain().
    /// </summary>
    public App()
    {
        GlobalDiagnosticsContext.Set("LogPath", PathResolver.GetLogFolderPath());
        
        // Must call Initialize before reading AllowMultiInstance setting.
        AppConfig.Initialize();
        
        // Sample the launching Explorer window before we create any window of our own. File discovery
        // needs it on a background thread later, by which point our own window may be foreground.
        AppConfig.Volatile.LaunchForegroundWindow = Win32Methods.GetForegroundWindow();
        
        HandleInstanceManagement();
        
        var appliedLanguage = Localizer.ApplyLanguage(AppConfig.Settings.Language);
        if (appliedLanguage != AppConfig.Settings.Language)
        {
            AppConfig.Settings.Language = appliedLanguage;
            AppConfig.Save();
        }
        
        InitializeComponent();
    }

    /// <summary>
    ///     Invoked when the application is launched.
    /// </summary>
    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Явное указание пространства имен устраняет ошибку CS0104 (неоднозначность)
        var currentInstance = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent();
        var activatedArgs = currentInstance.GetActivatedEventArgs();

        // 1. Single-instance check: redirect activation if another instance is running
        if (activatedArgs.Kind == ExtendedActivationKind.File && activatedArgs.Data is IFileActivatedEventArgs fileArgs && fileArgs.Files.Count > 0)
        {
            var otherInstance = Microsoft.Windows.AppLifecycle.AppInstance.GetInstances().FirstOrDefault(i => i != currentInstance);
            
            // Redirect only if: another instance exists, multi-instance is disabled, and reuse is enabled
            if (otherInstance != null && 
                !AppConfig.Settings.AllowMultiInstance && 
                AppConfig.Settings.ReuseExistingWindow)
            {
                await otherInstance.RedirectActivationToAsync(activatedArgs);
                Process.GetCurrentProcess().Kill(); // Terminate this new instance
                return;
            }
        }

        // 2. Subscribe to future activation events (for subsequent file opens while app is running)
        currentInstance.Activated += AppInstance_Activated;

        // 3. Normal startup logic
        _selectedFilePaths = PathResolver.IsPackagedApp ?
            GetFilePathsFromArgsPackaged(activatedArgs.Data as IFileActivatedEventArgs) :
            GetFilePathsFromCommandLine();

        if (_selectedFilePaths.Count == 0)
        {
            var initWindow = new InitWindow();
            initWindow.SetWindowSize(600, 600);
            initWindow.CenterOnScreen();
            initWindow.Activate();
            initWindow.Closed += delegate
            {
                if (File.Exists(initWindow.SelectedFile))
                    LaunchPhotoDisplayWindow(new[] { initWindow.SelectedFile }, false);
            };
        }
        else
        {
            LaunchPhotoDisplayWindow(_selectedFilePaths, true);
        }
    }

    private void LaunchPhotoDisplayWindow(IReadOnlyList<string> selectedFilePaths, bool extLaunch)
    {
        _photoDisplayWindow = new PhotoDisplayWindow(selectedFilePaths, extLaunch);
        _photoDisplayWindow.Closed += (s, e) => _photoDisplayWindow = null;
        _photoDisplayWindow.ActivateForStartup();
    }

    /// <summary>
    ///     Handles single/multi-instance startup logic.
    ///     When AllowMultiInstance is false (default): kills any existing FlyPhotos processes (original behavior).
    ///     When AllowMultiInstance is true: the first instance acquires the mutex and is the full-featured primary.
    ///     Subsequent instances become secondary — they launch with restricted mode (no folder scan, no Settings, no Delete).
    /// </summary>
    private void HandleInstanceManagement()
    {
        const string appName = "FlyPhotosFlyPhotosWinUI";
        _mutex = new Mutex(true, appName, out var createdNew);
        
        if (AppConfig.Settings.AllowMultiInstance)
        {
            // Multi-instance mode: first instance is primary, others are secondary.
            AppConfig.Volatile.IsSecondaryInstance = !createdNew;
        }
        else
        {
            // Single-instance mode (default): kill any other running instances.
            if (!createdNew)
            {
                // If a Fly launches a packaged instance of Fly and if the child kills the parent too quickly,
                // the launch broker may consider the launch "Failed" and kill the child itself.
                // Instead, we delay the kill by 0.5 second so that Windows considers the launch "Successful" first.
                // In unpackaged mode, we can kill other instances immediately since there's no launch broker to worry about.
                if (PathResolver.IsPackagedApp)
                    Task.Run(async () => { await Task.Delay(500); KillOtherFlys(); });
                else
                    KillOtherFlys();
            }
            AppConfig.Volatile.IsSecondaryInstance = false;
        }
    }

    private static void KillOtherFlys()
    {
        var current = Process.GetCurrentProcess();
        foreach (var process in Process.GetProcessesByName(current.ProcessName))
        {
            if (process.Id != current.Id)
            {
                try { process.Kill(); }
                catch (Exception ex) { Debug.WriteLine($"Failed to kill previous instance {process.Id} {ex.Message}"); }
            }
        }
    }

    private static IReadOnlyList<string> GetFilePathsFromCommandLine() =>
        Environment.GetCommandLineArgs().Skip(1).ToList(); // Get all arguments except for the .exe path itself

    private static IReadOnlyList<string> GetFilePathsFromArgsPackaged(IFileActivatedEventArgs? fileArgs)
    {
        if (fileArgs == null || fileArgs.Files.Count <= 0)
            return Array.Empty<string>();
        return fileArgs.Files.Select(f => f.Path).ToList(); // Extract paths for all selected files from the Windows container
    }

    /// <summary>
    /// Accepts files redirected by the operating system from other processes
    /// </summary>
    private void AppInstance_Activated(object? sender, AppActivationArguments args)
    {
        if (args.Kind == ExtendedActivationKind.File && args.Data is IFileActivatedEventArgs fileArgs)
        {
            var filePaths = fileArgs.Files.Select(f => f.Path).ToList();
            if (filePaths.Count > 0 && _photoDisplayWindow != null)
            {
                // Important: the event arrives on a background thread; dispatch execution to the UI thread
                _photoDisplayWindow.DispatcherQueue.TryEnqueue(async () =>
                {
                    await _photoDisplayWindow.LoadFileFromExternalActivation(filePaths);
                });
            }
        }
    }
}