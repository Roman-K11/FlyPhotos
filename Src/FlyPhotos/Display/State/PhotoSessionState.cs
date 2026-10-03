#nullable enable

using System;
using System.Collections.Generic;
using FlyPhotos.Core.Model;

namespace FlyPhotos.Display.State;

internal class PhotoSessionState
{
    private volatile int _currentPhotoKey;
    private volatile int _currentPhotoListPosition;

    public int CurrentPhotoKey => _currentPhotoKey;
    public int CurrentPhotoListPosition => _currentPhotoListPosition;

    public DisplayLevel CurrentDisplayLevel { get; set; }

    private volatile MultiPagePosition? _currentPage;

    /// <summary>
    /// The page currently shown by a multi-page renderer (multi-page TIFF, multi-frame ICO), or null
    /// when the current photo is not multi-page. Written by CanvasController on the UI thread, read on
    /// PhotoDisplayController's STA thread to label the filename bar. A volatile reference assignment
    /// publishes the whole value at once, the same guarantee the volatile ints above rely on.
    /// </summary>
    public MultiPagePosition? CurrentPage { get => _currentPage; set => _currentPage = value; }
    public int PhotosCount { get; set; }
    
    // Changing 'init' to 'set' to support seamless state initialization across all layout handlers
    public string FirstPhotoPath { get; set; } = string.Empty;
    
    /// <summary>
    /// Gets or sets the explicit list of files to display (Picasa-style conditional playlist).
    /// When multiple files are provided, folder discovery is bypassed.
    /// </summary>
    public IReadOnlyList<string> ExplicitFilePaths { get; set; } = Array.Empty<string>();
    
    public bool FlyLaunchedExternally { get; set; }

    public void SetCurrentPhotoKeyAndListPosition(int newKey, int newPosition)
    {
        _currentPhotoKey = newKey;
        _currentPhotoListPosition = newPosition;
    }
}
