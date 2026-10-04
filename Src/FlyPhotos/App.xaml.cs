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
        
        var appliedLanguage = Localizer.ApplyLanguage(AppConfig.Settings.Language);
        if (appliedLanguage != AppConfig.Settings.Language)
        {
            AppConfig.Settings.Language = appliedLanguage;
            AppConfig.Save();
        }
        
        InitializeComponent();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var currentInstance = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent();
        var activatedArgs = currentInstance.GetActivatedEventArgs();
        
        const string appKey = "FlyPhotosMainInstanceKey";
        
        if (AppConfig.Settings.AllowMultiInstance)
        {
            // Multi-instance mode: register each under a unique key
            var multiKeyInstance = Microsoft.Windows.AppLifecycle.AppInstance.FindOrRegisterForKey(Guid.NewGuid().ToString());
            AppConfig.Volatile.IsSecondaryInstance = multiKeyInstance != currentInstance;
        }
        else
        {
            // Single-instance mode
            var mainInstance = Microsoft.Windows.AppLifecycle.AppInstance.FindOrRegisterForKey(appKey);
            
            // If the returned instance is not the current one, the main instance is already running
            if (mainInstance != currentInstance)
            {
                if (AppConfig.Settings.ReuseExistingWindow)
                {
                    // Redirect to the existing window
                    // Using AsTask().Wait() on the WinRT async operation blocks the transient thread safely
                    mainInstance.RedirectActivationToAsync(activatedArgs).AsTask().Wait();
                    
                    // CRITICAL: Give the main instance a short window to copy the activation arguments
                    // via RPC before this process's memory space is destroyed.
                    // Prevents silent RPC_S_SERVER_UNAVAILABLE failures.
                    System.Threading.Thread.Sleep(250);
                    
                    Process.GetCurrentProcess().Kill();
                    return;
                }
                else
                {
                    // Kill existing instance and create new window
                    KillOtherInstances();
                    
                    // Re-register the key to the new process after killing the previous one
                    Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().UnregisterKey();
                    mainInstance = Microsoft.Windows.AppLifecycle.AppInstance.FindOrRegisterForKey(appKey);
                }
            }
            
            AppConfig.Volatile.IsSecondaryInstance = false;
        }
        
        // Subscribe to future activation events (for subsequent file opens while app is running)
        currentInstance.Activated += AppInstance_Activated;
        
        // Normal startup logic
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
    ///     Kills other running instances of FlyPhotos. Used when ReuseExistingWindow is false
    ///     to ensure only one window exists at a time.
    /// </summary>
    private static void KillOtherInstances()
    {
        var current = Process.GetCurrentProcess();
        foreach (var process in Process.GetProcessesByName(current.ProcessName))
        {
            if (process.Id != current.Id)
            {
                try { process.Kill(); }
                catch (Exception ex) { Debug.WriteLine($"Failed to kill other instance {process.Id}: {ex.Message}"); }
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
    ///     Accepts files redirected by the operating system from other processes
    /// </summary>
    private void AppInstance_Activated(object? sender, AppActivationArguments args)
    {
        IReadOnlyList<string> filePaths = Array.Empty<string>();

        // Extract file paths based on how the activation was redirected
        if (args.Kind == ExtendedActivationKind.File && args.Data is IFileActivatedEventArgs fileArgs)
        {
            filePaths = fileArgs.Files.Select(f => f.Path).ToList();
        }
        else if (args.Kind == ExtendedActivationKind.Launch && args.Data is Microsoft.Windows.AppLifecycle.ILaunchActivatedEventArgs launchArgs)
        {
            // For unpackaged deployments, parse the arguments sent from the secondary instance's command line
            var commandLineArgs = launchArgs.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (commandLineArgs.Length > 0)
            {
                // Skip the executable name if present, filter valid paths
                filePaths = commandLineArgs.Select(p => p.Trim('"')).Where(File.Exists).ToList();
            }
        }

        if (filePaths.Count > 0 && _photoDisplayWindow != null)
        {
            // The event arrives on a background RPC thread; dispatch execution to the main UI thread
            _photoDisplayWindow.DispatcherQueue.TryEnqueue(async () =>
            {
                await _photoDisplayWindow.LoadFileFromExternalActivation(filePaths);
            });
        }
    }
}
