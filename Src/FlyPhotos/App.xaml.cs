#nullable enable annotations
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.Activation;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Infra.Interop;
using FlyPhotos.Infra.Localization;
using FlyPhotos.Services;
using FlyPhotos.UI.Views;
using Microsoft.Windows.AppLifecycle;
using NLog;
using WinUIEx;
using LaunchActivatedEventArgs = Microsoft.UI.Xaml.LaunchActivatedEventArgs;

namespace FlyPhotos;

/// <summary>
///     Provides application-specific behavior to supplement the default Application class.
/// </summary>
public partial class App
{
    private const string PrimaryInstanceKey = "FlyPhotosMain";
    private static Microsoft.UI.Dispatching.DispatcherQueue? _uiDispatcherQueue;
    private IReadOnlyList<string> _selectedFilePaths;
    private static Mutex _mutex;
    private PhotoDisplayWindow _photoDisplayWindow;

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
    /// <param name="args">Details about the launch request and process.</param>
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Single-instance path (AllowMultiInstance = false, the default): if another
        // FlyPhotos process is already running, hand the activation off to it and exit.
        // The primary instance receives it via AppInstance.Activated and replaces the
        // photo in the existing window (LoadFilesIntoExistingWindowAsync). This preserves
        // window mode, position, fullscreen, and slideshow — a kill-and-restart approach
        // would lose all of these.
        //
        // AllowMultiInstance = true keeps the previous multi-instance behaviour: every
        // launch spawns its own process; no redirect.
        
        _uiDispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        
        if (!AppConfig.Settings.AllowMultiInstance)
        {
            var primary = AppInstance.FindOrRegisterForKey(PrimaryInstanceKey);

            if (!primary.IsCurrent)
            {
                var activationArgs = AppInstance.GetCurrent().GetActivatedEventArgs();
                primary.RedirectActivationToAsync(activationArgs).AsTask().GetAwaiter().GetResult();
                Environment.Exit(0);
                return;
            }

            primary.Activated += OnInstanceActivated;
        }

        _selectedFilePaths = PathResolver.IsPackagedApp 
            ? GetFilePathsFromArgsPackaged(AppInstance.GetCurrent().GetActivatedEventArgs().Data as IFileActivatedEventArgs) 
            : GetFilePathsFromCommandLine();

        if (_selectedFilePaths.Count == 0) // Check for an empty list
        {
            var initWindow = new InitWindow();
            initWindow.SetWindowSize(600, 600);
            initWindow.CenterOnScreen();
            initWindow.Activate();
            initWindow.Closed += delegate
            {
                if (File.Exists(initWindow.SelectedFile))
                    LaunchPhotoDisplayWindow(new[] { initWindow.SelectedFile }, false); // Pass as a single-element array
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
        _photoDisplayWindow.ActivateForStartup();
    }

    private static void OnInstanceActivated(object? sender, AppActivationArguments activationArgs)
    {
        var paths = ExtractPathsFromAppArgs(activationArgs);
        if (paths.Count == 0) return;

        // Capture the foreground window now — Explorer is still foreground because the
        // user just double-clicked. File discovery uses it to preserve Explorer sort order
        // (same pattern MainLayout_DragEnter uses for drag&drop).
        AppConfig.Volatile.LaunchForegroundWindow = Win32Methods.GetForegroundWindow();

        var app = (App)Current;
        _uiDispatcherQueue?.TryEnqueue(() => _ = app.LoadIntoExistingWindowAsync(paths));
    }

    private static IReadOnlyList<string> ExtractPathsFromAppArgs(AppActivationArguments args)
    {
        if (PathResolver.IsPackagedApp)
        {
            if (args.Data is IFileActivatedEventArgs fileArgs && fileArgs.Files.Count > 0)
                return fileArgs.Files.Select(f => f.Path).ToList();
            return Array.Empty<string>();
        }

        if (args.Data is ILaunchActivatedEventArgs launchArgs)
        {
            var parsed = ParseCommandLineArgs(launchArgs.Arguments);

            // WinUI 3 unpackaged frequently includes the executable path in
            // ILaunchActivatedEventArgs.Arguments (in addition to the file path).
            // Without filtering, the exe is passed to the photo loader, which fails
            // to decode it and shows the "invalid file" placeholder. Drop anything
            // that is not an existing file, plus the current executable by identity.
            var exePath = Environment.ProcessPath;
            return parsed
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Where(p => exePath == null ||
                            !string.Equals(p, exePath, StringComparison.OrdinalIgnoreCase))
                .Where(p => File.Exists(p))
                .ToList();
        }

        return Array.Empty<string>();
    }

    private static IReadOnlyList<string> ParseCommandLineArgs(string? args)
    {
        if (string.IsNullOrWhiteSpace(args)) return Array.Empty<string>();

        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        bool inQuotes = false;
        foreach (var c in args)
        {
            if (c == '"') { inQuotes = !inQuotes; continue; }
            if (!inQuotes && char.IsWhiteSpace(c))
            {
                if (current.Length > 0) { result.Add(current.ToString()); current.Clear(); }
                continue;
            }
            current.Append(c);
        }
        if (current.Length > 0) result.Add(current.ToString());
        return result;
    }

    private async Task LoadIntoExistingWindowAsync(IReadOnlyList<string> filePaths)
    {
        if (_photoDisplayWindow is null)
        {
            // Window was closed between activations — create a new one normally.
            LaunchPhotoDisplayWindow(filePaths, extLaunch: true);
            return;
        }
        await _photoDisplayWindow.LoadFilesIntoExistingWindowAsync(filePaths);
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
            AppConfig.Volatile.IsSecondaryInstance = !createdNew;
        }
        else
        {
            // Single-instance mode: do NOT kill other instances here.
            // Let OnLaunched decide whether to redirect or kill based on ReuseExistingWindow.
            AppConfig.Volatile.IsSecondaryInstance = false;
        }
    }

    private static IReadOnlyList<string> GetFilePathsFromCommandLine() => 
        Environment.GetCommandLineArgs().Skip(1).ToList(); // Забираем все аргументы, кроме пути самого .exe

    private static IReadOnlyList<string> GetFilePathsFromArgsPackaged(IFileActivatedEventArgs fileArgs)
    {
        if (fileArgs == null || fileArgs.Files.Count <= 0)
            return Array.Empty<string>();
        
        return fileArgs.Files.Select(f => f.Path).ToList(); // Вытаскиваем пути для всех выделенных файлов из контейнера Windows
    }
}