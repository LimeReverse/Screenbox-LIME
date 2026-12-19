using System;
using System.Collections.Generic;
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
using Windows.System;
using Windows.UI;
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

    /// <inheritdoc/>
    public event EventHandler<KillSwitchAction>? KillSwitchTriggered;

    private readonly WindowContext _windowContext;
    private readonly DispatcherQueue? _dispatcherQueue;
    private readonly SemaphoreSlim _pinLock = new(1, 1);
    private readonly SemaphoreSlim _killLock = new(1, 1);
    private readonly object _killListenerSync = new();
    private readonly object _captionSync = new();
    private int _pinSequence;
    private int _killConfigSequence;
    private int _captionSequence;
    private int _lastHandledKillTriggerSeq;
    private bool _killSwitchWasEnabled;
    private bool _captionHelperStarted;
    private bool? _lastAppliedTitleBarIsLight;
    private bool? _lastCaptionFeatureEnabled;
    private bool? _lastCaptionVisible;
    private FileSystemWatcher? _killTriggerWatcher;
    private string? _killTriggerPath;
    private CoreCursor? _cursor;

    public WindowService(WindowContext windowContext)
    {
        _windowContext = windowContext;
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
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

    /// <inheritdoc/>
    public async Task SyncKillSwitchAsync(bool enabled, KillSwitchAction action, IReadOnlyList<string> triggerSpecs)
    {
        if (!ApiInformation.IsApiContractPresent("Windows.ApplicationModel.FullTrustAppContract", 1, 0))
        {
            return;
        }

        await _killLock.WaitAsync();
        try
        {
            List<string> validSpecs = NormalizeTriggerSpecs(triggerSpecs);
            bool effectiveEnabled = enabled && validSpecs.Count > 0;
            if (!effectiveEnabled && !_killSwitchWasEnabled)
            {
                DisposeKillTriggerListener();
                return;
            }

            int pid = Environment.ProcessId;
            int seq = Interlocked.Increment(ref _killConfigSequence);
            string localFolderPath = ApplicationData.Current.LocalFolder.Path;
            string cfgPath = Path.Combine(localFolderPath, $"lime_kill_cfg_{pid}.txt");
            string latestPath = Path.Combine(localFolderPath, "lime_kill_latest.txt");

            if (effectiveEnabled)
            {
                EnsureKillTriggerListener(localFolderPath, pid);
            }
            else
            {
                DisposeKillTriggerListener();
            }

            WriteKillConfig(cfgPath, latestPath, pid, seq, effectiveEnabled, action, validSpecs);
            _killSwitchWasEnabled = effectiveEnabled;

            await FullTrustProcessLauncher.LaunchFullTrustProcessForCurrentAppAsync("KillSync");
        }
        catch (Exception)
        {
            // Ignore helper launch errors so settings UI never crashes.
        }
        finally
        {
            _killLock.Release();
        }
    }

    /// <inheritdoc/>
    public void SetTitleBarCaptionButtonsVisible(bool visible, bool autoHideEnabled)
    {
        ApplyNormalTitleBarThemeColors();

        if (!ApiInformation.IsApiContractPresent("Windows.ApplicationModel.FullTrustAppContract", 1, 0))
        {
            return;
        }

        bool effectiveVisible = !autoHideEnabled || visible;
        bool shouldLaunchHelper = false;
        bool? prevFeatureEnabled;
        bool? prevVisible;

        lock (_captionSync)
        {
            if (_lastCaptionFeatureEnabled == autoHideEnabled && _lastCaptionVisible == effectiveVisible)
            {
                return;
            }

            if (!autoHideEnabled && !_captionHelperStarted)
            {
                _lastCaptionFeatureEnabled = false;
                _lastCaptionVisible = true;
                return;
            }

            prevFeatureEnabled = _lastCaptionFeatureEnabled;
            prevVisible = _lastCaptionVisible;
            _lastCaptionFeatureEnabled = autoHideEnabled;
            _lastCaptionVisible = effectiveVisible;

            if (autoHideEnabled && !_captionHelperStarted)
            {
                _captionHelperStarted = true;
                shouldLaunchHelper = true;
            }
            else if (!autoHideEnabled)
            {
                _captionHelperStarted = false;
            }
        }

        try
        {
            int pid = Environment.ProcessId;
            int seq = Interlocked.Increment(ref _captionSequence);
            string localFolderPath = ApplicationData.Current.LocalFolder.Path;
            string captionPath = Path.Combine(localFolderPath, $"lime_caption_{pid}.txt");
            string latestPath = Path.Combine(localFolderPath, "lime_caption_latest.txt");

            WriteCaptionState(captionPath, latestPath, pid, seq, autoHideEnabled, effectiveVisible);

            if (shouldLaunchHelper)
            {
                _ = LaunchCaptionSyncHelperAsync();
            }
        }
        catch (Exception)
        {
            lock (_captionSync)
            {
                _lastCaptionFeatureEnabled = prevFeatureEnabled;
                _lastCaptionVisible = prevVisible;
                if (shouldLaunchHelper)
                {
                    _captionHelperStarted = false;
                }
            }
        }
    }

    private async Task LaunchCaptionSyncHelperAsync()
    {
        try
        {
            await FullTrustProcessLauncher.LaunchFullTrustProcessForCurrentAppAsync("CaptionSync");
        }
        catch (Exception)
        {
            lock (_captionSync)
            {
                _captionHelperStarted = false;
            }
        }
    }

    private void ApplyNormalTitleBarThemeColors()
    {
        try
        {
            bool isLight = IsLightTheme();
            if (_lastAppliedTitleBarIsLight == isLight)
            {
                return;
            }

            ApplicationViewTitleBar titleBar = ApplicationView.GetForCurrentView().TitleBar;

            titleBar.ButtonBackgroundColor = Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;

            if (isLight)
            {
                titleBar.ButtonForegroundColor = Colors.Black;
                titleBar.ButtonInactiveForegroundColor = Color.FromArgb(0x70, 0x00, 0x00, 0x00);
                titleBar.ButtonHoverForegroundColor = Colors.Black;
                titleBar.ButtonHoverBackgroundColor = Color.FromArgb(0x14, 0x00, 0x00, 0x00);
                titleBar.ButtonPressedForegroundColor = Color.FromArgb(0x9E, 0x00, 0x00, 0x00);
                titleBar.ButtonPressedBackgroundColor = Color.FromArgb(0x0A, 0x00, 0x00, 0x00);
            }
            else
            {
                titleBar.ButtonForegroundColor = Colors.White;
                titleBar.ButtonInactiveForegroundColor = Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF);
                titleBar.ButtonHoverForegroundColor = Colors.White;
                titleBar.ButtonHoverBackgroundColor = Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF);
                titleBar.ButtonPressedForegroundColor = Color.FromArgb(0xC5, 0xFF, 0xFF, 0xFF);
                titleBar.ButtonPressedBackgroundColor = Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF);
            }

            _lastAppliedTitleBarIsLight = isLight;
        }
        catch (Exception)
        {
            // Ignore if called before view initialization or off-UI thread.
        }
    }

    private static bool IsLightTheme()
    {
        if (Window.Current?.Content is FrameworkElement root)
        {
            ElementTheme effectiveTheme = root.RequestedTheme != ElementTheme.Default
                ? root.RequestedTheme
                : root.ActualTheme;
            return effectiveTheme == ElementTheme.Light;
        }

        return false;
    }

    private void EnsureKillTriggerListener(string localFolderPath, int pid)
    {
        lock (_killListenerSync)
        {
            if (_killTriggerWatcher is not null)
            {
                return;
            }

            string fileName = string.Create(CultureInfo.InvariantCulture, $"lime_kill_trig_{pid}.txt");
            _killTriggerPath = Path.Combine(localFolderPath, fileName);

            FileSystemWatcher watcher = new(localFolderPath, fileName)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.Size,
                IncludeSubdirectories = false
            };

            watcher.Changed += OnKillTriggerFileChanged;
            watcher.Created += OnKillTriggerFileChanged;
            watcher.Renamed += OnKillTriggerFileRenamed;
            watcher.EnableRaisingEvents = true;

            _killTriggerWatcher = watcher;
        }
    }

    private void DisposeKillTriggerListener()
    {
        lock (_killListenerSync)
        {
            if (_killTriggerWatcher is not null)
            {
                try
                {
                    _killTriggerWatcher.EnableRaisingEvents = false;
                    _killTriggerWatcher.Changed -= OnKillTriggerFileChanged;
                    _killTriggerWatcher.Created -= OnKillTriggerFileChanged;
                    _killTriggerWatcher.Renamed -= OnKillTriggerFileRenamed;
                    _killTriggerWatcher.Dispose();
                }
                catch (Exception)
                {
                }

                _killTriggerWatcher = null;
            }

            _killTriggerPath = null;
        }
    }

    private void OnKillTriggerFileChanged(object sender, FileSystemEventArgs e)
    {
        ProcessKillTriggerFile(e.FullPath);
    }

    private void OnKillTriggerFileRenamed(object sender, RenamedEventArgs e)
    {
        ProcessKillTriggerFile(e.FullPath);
    }

    private void ProcessKillTriggerFile(string? trigPath)
    {
        string? effectivePath = !string.IsNullOrEmpty(trigPath) ? trigPath : _killTriggerPath;
        if (string.IsNullOrEmpty(effectivePath))
        {
            return;
        }

        if (!TryReadKillTrigger(effectivePath, out int seq, out KillSwitchAction action))
        {
            return;
        }

        while (true)
        {
            int current = Volatile.Read(ref _lastHandledKillTriggerSeq);
            if (seq <= current)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _lastHandledKillTriggerSeq, seq, current) == current)
            {
                break;
            }
        }

        if (action == KillSwitchAction.StopAndHide)
        {
            if (_dispatcherQueue is not null)
            {
                _dispatcherQueue.TryEnqueue(() => _windowContext.IsPinned = false);
            }
            else
            {
                _windowContext.IsPinned = false;
            }
        }

        try
        {
            KillSwitchTriggered?.Invoke(this, action);
        }
        catch (Exception)
        {
        }
    }

    private static List<string> NormalizeTriggerSpecs(IReadOnlyList<string>? triggerSpecs)
    {
        List<string> results = new();
        if (triggerSpecs is null)
        {
            return results;
        }

        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (string? rawSpec in triggerSpecs)
        {
            if (string.IsNullOrWhiteSpace(rawSpec))
            {
                continue;
            }

            string[] parts = rawSpec.Split('+', StringSplitOptions.RemoveEmptyEntries);
            List<int> vks = new();
            foreach (string part in parts)
            {
                if (int.TryParse(part.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int vk))
                {
                    vk = NormalizeVirtualKey(vk);
                    if (vk > 0 && vk < 255 && !vks.Contains(vk))
                    {
                        vks.Add(vk);
                    }
                }
            }

            if (vks.Count == 0)
            {
                continue;
            }

            string normalized = vks.Count == 1
                ? vks[0].ToString(CultureInfo.InvariantCulture)
                : string.Join("+", vks);

            if (seen.Add(normalized))
            {
                results.Add(normalized);
            }
        }

        return results;
    }

    private static int NormalizeVirtualKey(int vk) => vk switch
    {
        0xA0 or 0xA1 => 0x10, // VK_LSHIFT / VK_RSHIFT -> VK_SHIFT
        0xA2 or 0xA3 => 0x11, // VK_LCONTROL / VK_RCONTROL -> VK_CONTROL
        0xA4 or 0xA5 => 0x12, // VK_LMENU / VK_RMENU -> VK_MENU
        _ => vk
    };

    private static void WriteKillConfig(
        string cfgPath,
        string latestPath,
        int pid,
        int seq,
        bool enabled,
        KillSwitchAction action,
        List<string> validSpecs)
    {
        string keysCsv = validSpecs.Count > 0
            ? string.Join(",", validSpecs)
            : string.Empty;
        string actionValue = action == KillSwitchAction.CloseApp ? "close" : "hide";

        StringBuilder sb = new();
        sb.Append("pid=").Append(pid.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("seq=").Append(seq.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("enabled=").Append(enabled ? "1" : "0").Append('\n');
        sb.Append("action=").Append(actionValue).Append('\n');
        sb.Append("keys=").Append(keysCsv).Append('\n');
        sb.Append("window_ms=400\n");

        WriteTextAtomically(cfgPath, $"{cfgPath}.{seq}.tmp", sb.ToString());
        WriteTextAtomically(latestPath, $"{latestPath}.{pid}.{seq}.tmp", pid.ToString(CultureInfo.InvariantCulture));
    }

    private static void WriteCaptionState(
        string captionPath,
        string latestPath,
        int pid,
        int seq,
        bool featureEnabled,
        bool visible)
    {
        StringBuilder sb = new();
        sb.Append("seq=").Append(seq.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("feature_enabled=").Append(featureEnabled ? "1" : "0").Append('\n');
        sb.Append("visible=").Append(visible ? "1" : "0").Append('\n');

        WriteTextAtomically(captionPath, $"{captionPath}.{seq}.tmp", sb.ToString());
        WriteTextAtomically(latestPath, $"{latestPath}.{pid}.{seq}.tmp", pid.ToString(CultureInfo.InvariantCulture));
    }

    private static bool TryReadKillTrigger(string trigPath, out int seq, out KillSwitchAction action)
    {
        seq = 0;
        action = KillSwitchAction.StopAndHide;

        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                if (!File.Exists(trigPath))
                {
                    return false;
                }

                string content;
                using (FileStream fs = new(trigPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader reader = new(fs, Encoding.UTF8))
                {
                    content = reader.ReadToEnd();
                }

                int parsedSeq = 0;
                KillSwitchAction parsedAction = KillSwitchAction.StopAndHide;

                string[] lines = content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (string rawLine in lines)
                {
                    int eq = rawLine.IndexOf('=');
                    if (eq <= 0)
                    {
                        continue;
                    }

                    string key = rawLine.Substring(0, eq).Trim();
                    string val = rawLine.Substring(eq + 1).Trim();
                    if (key.Equals("seq", StringComparison.OrdinalIgnoreCase))
                    {
                        int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedSeq);
                    }
                    else if (key.Equals("action", StringComparison.OrdinalIgnoreCase))
                    {
                        parsedAction = val.Equals("close", StringComparison.OrdinalIgnoreCase)
                            ? KillSwitchAction.CloseApp
                            : KillSwitchAction.StopAndHide;
                    }
                }

                if (parsedSeq <= 0)
                {
                    return false;
                }

                seq = parsedSeq;
                action = parsedAction;
                return true;
            }
            catch (IOException) when (attempt < 3)
            {
                Thread.Sleep(15);
            }
            catch (Exception)
            {
                return false;
            }
        }

        return false;
    }

    private static void WriteTextAtomically(string targetPath, string tempPath, string payload)
    {
        try
        {
            for (int attempt = 0; attempt < 8; attempt++)
            {
                try
                {
                    using (FileStream fs = new(tempPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                    using (StreamWriter writer = new(fs, Encoding.UTF8))
                    {
                        writer.Write(payload);
                    }

                    File.Move(tempPath, targetPath, overwrite: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt < 7)
                    {
                        Thread.Sleep(10);
                    }
                }
            }

            // Fallback: write directly with shared access if atomic move collided repeatedly.
            using (FileStream fs = new(targetPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            using (StreamWriter writer = new(fs, Encoding.UTF8))
            {
                writer.Write(payload);
            }
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (Exception)
            {
            }
        }
    }

    private static void WritePinCommand(string cmdPath, int pid, int seq, bool pinned)
    {
        string tempPath = $"{cmdPath}.{pid}.{seq}.tmp";
        string payload = string.Create(CultureInfo.InvariantCulture, $"{pid}|{seq}|{(pinned ? 1 : 0)}");
        WriteTextAtomically(cmdPath, tempPath, payload);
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
            using (FileStream fs = new(ackPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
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
