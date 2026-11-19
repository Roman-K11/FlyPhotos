using System.Threading.Tasks;
using FlyPhotos.Core.Model;

namespace FlyPhotos.Display.ImageRendering;

/// <summary>
/// A renderer that shows one page of a multi-page document at a time (multi-page TIFF and
/// ICO today; PDF when supported). CanvasController, page navigation and the slideshow key
/// off this interface - never off a concrete renderer or a file extension - so a new
/// document type only needs a renderer implementing it.
/// </summary>
internal interface IMultiPageRenderer
{
    int CurrentPageIndex { get; }
    int PageCount { get; }
    Task<Size> LoadPageAsync(int pageIndex);
}