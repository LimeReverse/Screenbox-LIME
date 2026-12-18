using System.Threading.Tasks;
using Screenbox.Core.Enums;
using Windows.Foundation;

namespace Screenbox.Core.Services;

public interface IWindowService
{
    public WindowViewMode ViewMode { get; }
    public bool TryEnterFullScreen();
    public void ExitFullScreen();
    public Task<bool> TryExitCompactLayoutAsync();
    public Task<bool> TryEnterCompactLayoutAsync(Size viewSize);
    Size GetMaxWindowSize();

    /// <summary>
    /// Gets the current size of the application window in effective pixels.
    /// </summary>
    Size GetWindowSize();
    double ResizeWindow(Size desiredSize, double scalar = 1);
    void HideCursor();
    void ShowCursor();
}
