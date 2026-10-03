#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Infra.Interop;
using NLog;

namespace FlyPhotos.Services;

internal static partial class FileDiscovery
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    /// <summary>
    /// The comparison Explorer itself sorts filenames with: digit runs compare as numbers, so
    /// "(3)" sorts before "(12)". Ordinal comparison puts '1' before '3' and gives 1, 12, 3.
    /// </summary>
    [LibraryImport("shlwapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int StrCmpLogicalW(string psz1, string psz2);

    private sealed class NaturalComparer : IComparer<string>
    {
        public static readonly NaturalComparer Instance = new();
        public int Compare(string? x, string? y) => StrCmpLogicalW(x ?? string.Empty, y ?? string.Empty);
    }

    /// <summary>
    /// Filters a full Explorer-sorted file list to keep only the specified paths,
    /// preserving the Explorer sort order. Used to fix the anchor-file reorder bug
    /// in multi-file Drag & Drop.
    /// </summary>
    /// <remarks>
    /// The <paramref name="droppedPaths"/> set MUST be initialized with 
    /// <see cref="StringComparer.OrdinalIgnoreCase"/> by the caller to handle 
    /// Windows case-insensitive file paths correctly.
    /// </remarks>
    public static IReadOnlyList<string> FilterByExplorerOrder(
        IReadOnlyList<string> explorerSortedFiles,
        IReadOnlySet<string> droppedPaths)
    {
        var result = new List<string>(droppedPaths.Count);
        foreach (var file in explorerSortedFiles)
        {
            if (droppedPaths.Contains(file))
            {
                result.Add(file);
            }
        }
        return result;
    }

    public static IReadOnlyList<string> DiscoverFiles(string selectedFilePath, bool flyLaunchedExternally)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var files = ListFiles(selectedFilePath, flyLaunchedExternally);
        sw.Stop();
        Logger.Trace($"Discovered {files.Count} files in {sw.ElapsedMilliseconds} ms");
        return files;
    }

    /// <summary>
    ///     Discover files for a Drag & Drop operation. Uses the snapshot source Explorer window's
    ///     view (preserving sort order, filters and search results) when available;
    ///     otherwise falls back to a plain directory scan with natural logical sort.
    /// </summary>
    public static IReadOnlyList<string> DiscoverFilesFromDragDrop(string selectedFilePath, IntPtr sourceHwnd)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        IReadOnlyList<string> files = Array.Empty<string>();

        // 1. Try to query the snapshot source Explorer window if it was captured successfully during DragEnter.
        if (sourceHwnd != IntPtr.Zero)
        {
            try
            {
                files = NativeWrapper.GetFileListFromExplorerWindow(sourceHwnd);
            }
            catch (Exception ex)
            {
                Logger.Trace($"Explorer query failed for DragDrop source HWND {sourceHwnd}: {ex.Message}");
            }
        }

        // 2. Fall back to standard directory scan if the source window didn't return any files 
        //    (e.g., file was dragged from a browser, messenger, or desktop).
        if (files.Count == 0)
        {
            string? directory = Path.GetDirectoryName(selectedFilePath);
            if (directory != null)
            {
                files = FindAllFilesFromDirectory(directory);
            }
        }

        // 3. Filter for supported extensions, always including the selected file, while preserving active order.
        var filteredFiles = new List<string>(files.Count);
        foreach (var file in files)
        {
            var extension = Path.GetExtension(file);
            if ((!string.IsNullOrEmpty(extension) && CodecDiscovery.SupportedExtensions.Contains(extension)) ||
                (string.Equals(file, selectedFilePath, StringComparison.OrdinalIgnoreCase)))
            {
                filteredFiles.Add(file);
            }
        }

        // 4. Ensure at least the dragged file itself is in the list as an absolute safeguard.
        if (filteredFiles.Count == 0)
            filteredFiles.Add(selectedFilePath);

        sw.Stop();
        Logger.Trace($"DragDrop discovery completed: {filteredFiles.Count} files in {sw.ElapsedMilliseconds} ms " +
                     $"(source HWND context {(sourceHwnd != IntPtr.Zero && files.Count > 0 ? "applied" : "skipped/fallback")})");
        
        return filteredFiles;
    }

    public static int FindSelectedFileIndex(string selectedFilePath, IReadOnlyList<string> files)
    {
        var targetName = Path.GetFileName(selectedFilePath.AsSpan());
        for (var i = 0; i < files.Count; i++)
        {
            var currentName = Path.GetFileName(files[i].AsSpan());
            if (targetName.Equals(currentName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return 0;
    }

    private static IReadOnlyList<string> ListFiles(string selectedFilePath, bool flyLaunchedExternally)
    {
        IReadOnlyList<string> files = Array.Empty<string>();

        // 1. If fly launched externally, Attempt to get files from the active Explorer window.
        // Most probably Fly would have been launched from an explorer window
        if (flyLaunchedExternally)
            files = FindAllFilesFromExplorerWindowNative();

        // 2. If explorer gives no files, fall back to reading from the directory.
        if (files.Count == 0)
        {
            // Path.GetDirectoryName can return null if the path is a root directory.
            string? directory = Path.GetDirectoryName(selectedFilePath);
            if (directory != null)
            {
                files = FindAllFilesFromDirectory(directory);
            }
        }

        // 3. Filter for supported extensions, always including the selected file, while preserving order.
        var filteredFiles = new List<string>(files.Count);

        foreach (var file in files)
        {
            // Get the file extension once.
            var extension = Path.GetExtension(file);
            // Check if the file meets either of the criteria for inclusion.
            if ((!string.IsNullOrEmpty(extension) && CodecDiscovery.SupportedExtensions.Contains(extension)) ||
                (string.Equals(file, selectedFilePath, StringComparison.OrdinalIgnoreCase)))
                filteredFiles.Add(file);
        }

        // 4. If, after all fallbacks and filters, the list is empty (which can happen
        //    if the initial 'files' list was empty or didn't contain the selected file),
        //    add the selected file to ensure we have at least one item.
        if (filteredFiles.Count == 0)
            filteredFiles.Add(selectedFilePath);

        return filteredFiles;
    }

    private static List<string> FindAllFilesFromExplorerWindowNative()
    {
        var fileList = NativeWrapper.GetFileListFromExplorerWindow(AppConfig.Volatile.LaunchForegroundWindow);
        return fileList;
    }

    private static IReadOnlyList<string> FindAllFilesFromDirectory(string dirPath)
    {
        if (!Directory.Exists(dirPath)) return Array.Empty<string>();

        // Standard constructor with object initializer
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            AttributesToSkip = 0 // Default in .NET is FileAttributes.Hidden | FileAttributes.System
        };

        // Directory.GetFiles is highly optimized in .NET 6+ to work with these options
        string[] files = Directory.GetFiles(dirPath, "*", options);

        // Must match the order Explorer shows, because the other discovery path (SVGIO_FLAG_VIEWORDER)
        // returns Explorer's own view order. Sorting ordinally here made the two paths disagree
        // whenever filenames contained numbers — see issue #228.
        Array.Sort(files, NaturalComparer.Instance);

        return files;
    }
}
