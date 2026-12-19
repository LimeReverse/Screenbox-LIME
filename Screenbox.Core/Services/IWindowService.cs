using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Screenbox.Core.Enums;
using Windows.Foundation;

namespace Screenbox.Core.Services;

public interface IWindowService
{
    public WindowViewMode ViewMode { get; }

    /// <summary>
    /// Gets a value indicating whether the application window is currently pinned always on top in place.
    /// </summary>
    public bool IsPinned { get; }

    public bool TryEnterFullScreen();
    public void ExitFullScreen();
    public Task<bool> TryExitCompactLayoutAsync();
    public Task<bool> TryEnterCompactLayoutAsync(Size viewSize);

    /// <summary>
    /// Occurs when the global double-tap kill switch is triggered.
    /// </summary>
    public event EventHandler<KillSwitchAction>? KillSwitchTriggered;

    /// <summary>
    /// Pins or unpins the application window always on top in place without changing its size or position.
    /// </summary>
    /// <param name="pinned"><see langword="true"/> to pin the window on top; <see langword="false"/> to unpin it.</param>
    /// <returns><see langword="true"/> if the pin state was updated; otherwise, <see langword="false"/>.</returns>
    public Task<bool> TrySetPinnedAsync(bool pinned);

    /// <summary>
    /// Synchronizes global kill switch configuration (single-key double-tap and multi-key combos) with the Win32 helper process.
    /// </summary>
    public Task SyncKillSwitchAsync(bool enabled, KillSwitchAction action, IReadOnlyList<string> triggerSpecs);

    /// <summary>
    /// Shows or hides the system title bar caption buttons via the Win32 helper when auto-hide is enabled.
    /// </summary>
    public void SetTitleBarCaptionButtonsVisible(bool visible, bool autoHideEnabled);
    Size GetMaxWindowSize();

    /// <summary>
    /// Gets the current size of the application window in effective pixels.
    /// </summary>
    Size GetWindowSize();
    double ResizeWindow(Size desiredSize, double scalar = 1);
    void HideCursor();
    void ShowCursor();
}
