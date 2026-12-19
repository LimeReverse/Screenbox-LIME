using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Screenbox.Core.Contexts;
using Screenbox.Core.Enums;
using Windows.ApplicationModel;
using Windows.Foundation;
using Windows.Foundation.Metadata;
using Windows.Graphics.Display;
using Windows.Storage;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using Windows.UI.WindowManagement;
using Windows.UI.Xaml;

namespace Screenbox.Core.Services;

public sealed class WindowService : IWindowService
{
    public WindowViewMode ViewMode => _windowContext.ViewMode;

    /// <inheritdoc/>
    public bool IsPinned => _windowContext.IsPinned;

    private readonly WindowContext _windowContext;
    private readonly SemaphoreSlim _pinLock = new(1, 1);
    private int _pinSequence;
    private CoreCursor? _cursor;

    public WindowService(WindowContext windowContext)
    {
        _windowContext = windowContext;
        Window.Current.SizeChanged += OnWindowSizeChanged;
    }

    private void OnWindowSizeChanged(object sender, WindowSizeChangedEventArgs e)
    {
        ApplicationView view = ApplicationView.GetForCurrentView();
        if (_windowContext.ViewMode == WindowViewMode.FullScreen && !view.IsFullScreenMode)
            _windowContext.ViewMode = WindowViewMode.Default;
    }

    public bool TryEnterFullScreen()
    {
        ApplicationView? view = ApplicationView.GetForCurrentView();
        if (view.TryEnterFullScreenMode())
        {
            _windowContext.ViewMode = WindowViewMode.FullScreen;
            if (_windowContext.IsPinned)
            {
                _ = TrySetPinnedAsync(false);
            }

            return true;
        }

        return false;
    }

    public void ExitFullScreen()
    {
        ApplicationView? view = ApplicationView.GetForCurrentView();
        view?.ExitFullScreenMode();
        if (_windowContext.ViewMode == WindowViewMode.FullScreen)
            _windowContext.ViewMode = WindowViewMode.Default;
    }

    public async Task<bool> TryExitCompactLayoutAsync()
    {
        ApplicationView? view = ApplicationView.GetForCurrentView();
        if (await view.TryEnterViewModeAsync(ApplicationViewMode.Default))
        {
            if (_windowContext.ViewMode == WindowViewMode.Compact)
                _windowContext.ViewMode = WindowViewMode.Default;
            return true;
        }

        return false;
    }

    public async Task<bool> TryEnterCompactLayoutAsync(Size viewSize)
    {
        ApplicationView? view = ApplicationView.GetForCurrentView();
        ViewModePreferences? preferences = ViewModePreferences.CreateDefault(ApplicationViewMode.CompactOverlay);
        if (!viewSize.IsEmpty)
        {
            preferences.ViewSizePreference = ViewSizePreference.Custom;
            preferences.CustomSize = viewSize;
        }

        if (await view.TryEnterViewModeAsync(ApplicationViewMode.CompactOverlay, preferences))
        {
            _windowContext.ViewMode = WindowViewMode.Compact;
            return true;
        }

        return false;
    }

    /// <inheritdoc/>
    public async Task<bool> TrySetPinnedAsync(bool pinned)
    {
        if (!ApiInformation.IsApiContractPresent("Windows.ApplicationModel.FullTrustAppContract", 1, 0))
        {
            return false;
        }

        await _pinLock.WaitAsync();
        try
        {
            if (pinned && _windowContext.ViewMode == WindowViewMode.FullScreen)
            {
                ExitFullScreen();
                ApplicationView view = ApplicationView.GetForCurrentView();
                for (int i = 0; i < 10 && view.IsFullScreenMode; i++)
                {
                    await Task.Delay(30);
                }

                await Task.Delay(80);
            }
            else if (pinned && _windowContext.ViewMode == WindowViewMode.Compact)
            {
                await TryExitCompactLayoutAsync();
            }

            int pid = Environment.ProcessId;
            int seq = Interlocked.Increment(ref _pinSequence);
            string localFolderPath = ApplicationData.Current.LocalFolder.Path;
            string cmdPath = Path.Combine(localFolderPath, "lime_pin_cmd.txt");
            string ackPath = Path.Combine(localFolderPath, $"lime_pin_ack_{pid}.txt");

            WritePinCommand(cmdPath, pid, seq, pinned);

            await FullTrustProcessLauncher.LaunchFullTrustProcessForCurrentAppAsync(pinned ? "Pin" : "Unpin");

            bool? verifiedTopMost = await WaitForPinAckAsync(ackPath, seq, TimeSpan.FromMilliseconds(3500));
            if (verifiedTopMost.HasValue)
            {
                _windowContext.IsPinned = verifiedTopMost.Value;
                return verifiedTopMost.Value == pinned;
            }

            return false;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            _pinLock.Release();
        }
    }

    private static void WritePinCommand(string cmdPath, int pid, int seq, bool pinned)
    {
        string tempPath = $"{cmdPath}.{pid}.{seq}.tmp";
        string payload = string.Create(CultureInfo.InvariantCulture, $"{pid}|{seq}|{(pinned ? 1 : 0)}");

        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                File.WriteAllText(tempPath, payload, Encoding.UTF8);
                File.Move(tempPath, cmdPath, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 3)
            {
                Thread.Sleep(15);
            }
        }
    }

    private static async Task<bool?> WaitForPinAckAsync(string ackPath, int expectedSeq, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (TryReadPinAck(ackPath, expectedSeq, out bool actualTopMost))
            {
                return actualTopMost;
            }

            await Task.Delay(25);
        }

        return TryReadPinAck(ackPath, expectedSeq, out bool finalTopMost) ? finalTopMost : null;
    }

    private static bool TryReadPinAck(string ackPath, int expectedSeq, out bool actualTopMost)
    {
        actualTopMost = false;
        try
        {
            if (!File.Exists(ackPath))
            {
                return false;
            }

            string text;
            using (FileStream fs = new(ackPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (StreamReader reader = new(fs, Encoding.UTF8))
            {
                text = reader.ReadToEnd().Trim();
            }

            string[] parts = text.Split('|');
            if (parts.Length < 2)
            {
                return false;
            }

            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int ackSeq)
                || ackSeq != expectedSeq)
            {
                return false;
            }

            if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int stateVal))
            {
                return false;
            }

            actualTopMost = stateVal != 0;
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public Size GetMaxWindowSize()
    {
        DisplayInformation displayInformation = DisplayInformation.GetForCurrentView();
        ApplicationView view = ApplicationView.GetForCurrentView();
        return GetMaxWindowSize(view, displayInformation);
    }

    /// <inheritdoc/>
    public Size GetWindowSize()
    {
        Rect bounds = Window.Current.Bounds;
        return new Size(bounds.Width, bounds.Height);
    }

    private static Size GetMaxWindowSize(ApplicationView view, DisplayInformation displayInformation)
    {
        double maxWidth = displayInformation.ScreenWidthInRawPixels / displayInformation.RawPixelsPerViewPixel;
        double maxHeight = (displayInformation.ScreenHeightInRawPixels / displayInformation.RawPixelsPerViewPixel) - 48;
        if (Windows.Foundation.Metadata.ApiInformation.IsApiContractPresent("Windows.Foundation.UniversalApiContract", 8))
        {
            DisplayRegion? displayRegion = view.GetDisplayRegions()[0]; // Active display region
            maxWidth = displayRegion.WorkAreaSize.Width / displayInformation.RawPixelsPerViewPixel;
            maxHeight = displayRegion.WorkAreaSize.Height / displayInformation.RawPixelsPerViewPixel;
        }

        // Cannot use the full work area size. Subtract some padding.
        maxHeight -= 16;
        maxWidth -= 16;
        return new Size(maxWidth, maxHeight);
    }

    public double ResizeWindow(Size desiredSize, double scalar = 1)
    {
        if (scalar < 0 || desiredSize.IsEmpty) return -1;
        ApplicationView view = ApplicationView.GetForCurrentView();
        DisplayInformation displayInformation = DisplayInformation.GetForCurrentView();
        Size maxWindowSize = GetMaxWindowSize(view, displayInformation);
        double maxWidth = maxWindowSize.Width;
        double maxHeight = maxWindowSize.Height;

        if (scalar == 0)
        {
            double widthRatio = maxWidth / desiredSize.Width;
            double heightRatio = maxHeight / desiredSize.Height;
            scalar = Math.Min(widthRatio, heightRatio);
        }

        double aspectRatio = desiredSize.Width / desiredSize.Height;
        double newWidth = desiredSize.Width * scalar;
        if (newWidth > maxWidth) newWidth = maxWidth;
        double newHeight = newWidth / aspectRatio;
        scalar = newWidth / desiredSize.Width;
        if (view.TryResizeView(new Size(newWidth, newHeight)))
        {
            return scalar;
        }

        return -1;
    }

    public void HideCursor()
    {
        CoreWindow? coreWindow = Window.Current.CoreWindow;
        if (coreWindow.PointerCursor?.Type == CoreCursorType.Arrow)
        {
            _cursor = coreWindow.PointerCursor;
            coreWindow.PointerCursor = null;
        }
    }

    public void ShowCursor()
    {
        CoreWindow? coreWindow = Window.Current.CoreWindow;
        coreWindow.PointerCursor ??= _cursor;
    }
}

