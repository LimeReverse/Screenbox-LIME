using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace LimePinHelper
{
    /// <summary>
    /// Full-trust Win32 helper launched by LimeBox via <c>FullTrustProcessLauncher</c>.
    /// Applies verified <c>HWND_TOPMOST</c> / <c>HWND_NOTOPMOST</c> to the exact caller's
    /// <c>ApplicationFrameWindow</c>, acknowledges the real OS <c>WS_EX_TOPMOST</c> state
    /// back through <c>LocalState</c>, and stays resident as a zero-idle event-driven
    /// guardian ONLY while pinned so Windows Shell / <c>ApplicationFrameHost</c> transitions
    /// cannot silently drop topmost status.
    /// </summary>
    internal static class Program
    {
        private const string FrameWindowClass = "ApplicationFrameWindow";
        private const string CoreWindowClass = "Windows.UI.Core.CoreWindow";

        private const uint GaRoot = 2;
        private const uint GwHwndPrev = 3;
        private const int GwlExStyle = -20;
        private const long WsExTopMost = 0x00000008L;

        private const uint ProcessSynchronize = 0x00100000;
        private const uint ProcessQueryLimitedInformation = 0x1000;
        private const int DwmwaCloaked = 14;
        private const int ErrorSuccess = 0;
        private const int ErrorInsufficientBuffer = 122;

        private const uint SwpNoSize = 0x0001;
        private const uint SwpNoMove = 0x0002;
        private const uint SwpNoActivate = 0x0010;
        private const uint TopMostFlags = SwpNoMove | SwpNoSize | SwpNoActivate;

        private const uint EventSystemForeground = 0x0003;
        private const uint EventSystemMoveSizeEnd = 0x000B;
        private const uint EventSystemMinimizeEnd = 0x0017;
        private const uint WinEventOutOfContext = 0x0000;
        private const uint WinEventSkipOwnProcess = 0x0002;

        private const uint QsAllInput = 0x04FF;
        private const uint WaitObject0 = 0x00000000;
        private const uint WaitTimeout = 0x00000102;
        private const uint WaitFailed = 0xFFFFFFFF;
        private const uint PmRemove = 0x0001;
        private const uint WmQuit = 0x0012;

        private static readonly IntPtr HwndTopMost = new IntPtr(-1);
        private static readonly IntPtr HwndNoTopMost = new IntPtr(-2);

        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        private delegate void WinEventDelegate(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime);

        [StructLayout(LayoutKind.Sequential)]
        private struct PointStruct
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Msg
        {
            public IntPtr Hwnd;
            public uint Message;
            public IntPtr WParam;
            public IntPtr LParam;
            public uint Time;
            public PointStruct Pt;
        }

        private sealed class PinCommand
        {
            public uint Pid;
            public int Sequence;
            public bool? RequestedPin;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hwnd, uint uCmd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr hwnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsIconic(IntPtr hwnd);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
        private static extern int GetWindowLong32(IntPtr hwnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hwnd, int nIndex);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int GetClassName(IntPtr hwnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int GetWindowText(IntPtr hwnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint lpdwProcessId);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int x,
            int y,
            int cx,
            int cy,
            uint uFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr SetWinEventHook(
            uint eventMin,
            uint eventMax,
            IntPtr hmodWinEventProc,
            WinEventDelegate lpfnWinEventProc,
            uint idProcess,
            uint idThread,
            uint dwFlags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint MsgWaitForMultipleObjects(
            uint nCount,
            IntPtr[] pHandles,
            [MarshalAs(UnmanagedType.Bool)] bool bWaitAll,
            uint dwMilliseconds,
            uint dwWakeMask);

        [DllImport("user32.dll", EntryPoint = "PeekMessageW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PeekMessage(
            out Msg lpMsg,
            IntPtr hWnd,
            uint wMsgFilterMin,
            uint wMsgFilterMax,
            uint wRemoveMsg);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TranslateMessage(ref Msg lpMsg);

        [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
        private static extern IntPtr DispatchMessage(ref Msg lpMsg);

        [DllImport("user32.dll")]
        private static extern void PostQuitMessage(int nExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(
            uint dwDesiredAccess,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
            uint dwProcessId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryFullProcessImageName(
            IntPtr hProcess,
            uint dwFlags,
            StringBuilder lpExeName,
            ref uint lpdwSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetCurrentPackageFamilyName(
            ref uint packageFamilyNameLength,
            StringBuilder packageFamilyName);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(
            IntPtr hwnd,
            int dwAttribute,
            out int pvAttribute,
            int cbAttribute);

        private static int Main(string[] args)
        {
            try
            {
                bool? argPin;
                string overrideStateDir;
                IntPtr overrideHwnd;
                ParseArguments(args, out argPin, out overrideStateDir, out overrideHwnd);

                string localStateDir = !string.IsNullOrEmpty(overrideStateDir)
                    ? overrideStateDir
                    : ResolveLocalStateDirectory();

                PinCommand cmd = TryReadPinCommand(localStateDir);
                bool? shouldPin = argPin.HasValue ? argPin : (cmd != null ? cmd.RequestedPin : null);
                if (!shouldPin.HasValue)
                {
                    return 1;
                }

                uint targetPid = cmd != null ? cmd.Pid : 0;
                int sequence = cmd != null ? cmd.Sequence : 0;

                IntPtr targetWindow = overrideHwnd != IntPtr.Zero && IsWindow(overrideHwnd)
                    ? overrideHwnd
                    : FindTargetWindowWithRetry(targetPid, maxWaitMs: 600);

                if (targetWindow == IntPtr.Zero)
                {
                    if (cmd != null)
                    {
                        TryWritePinAck(localStateDir, targetPid, sequence, false, IntPtr.Zero);
                    }

                    return 2;
                }

                string ownerKey = targetPid != 0
                    ? targetPid.ToString(CultureInfo.InvariantCulture)
                    : targetWindow.ToInt64().ToString("X", CultureInfo.InvariantCulture);

                string stopEventName = "Local\\LimeBoxPinStop_" + ownerKey;
                string guardMutexName = "Local\\LimeBoxPinGuard_" + ownerKey;

                // Stop any existing guardian for this window/PID BEFORE changing topmost state
                // so a previous guardian can never race with Unpin or a replacement Pin.
                SignalExistingGuardian(stopEventName);

                using (Mutex guardMutex = new Mutex(false, guardMutexName))
                {
                    bool acquired = AcquireMutexSafe(guardMutex, 1200);
                    try
                    {
                        bool verified = ApplyAndVerifyTopMost(targetWindow, shouldPin.Value, maxAttempts: 6, retryDelayMs: 40);
                        bool actualTopMost = IsWindowTopMost(targetWindow);

                        if (cmd != null)
                        {
                            TryWritePinAck(localStateDir, targetPid, sequence, actualTopMost, targetWindow);
                        }

                        if (!shouldPin.Value || !actualTopMost)
                        {
                            return verified ? 0 : 3;
                        }

                        // Stay resident as a lightweight event-driven guardian ONLY while pinned.
                        RunPinGuardian(targetWindow, targetPid, stopEventName);
                        return 0;
                    }
                    finally
                    {
                        if (acquired)
                        {
                            try
                            {
                                guardMutex.ReleaseMutex();
                            }
                            catch
                            {
                            }
                        }
                    }
                }
            }
            catch
            {
                return 4;
            }
        }

        private static void ParseArguments(
            string[] args,
            out bool? shouldPin,
            out string stateDir,
            out IntPtr overrideHwnd)
        {
            shouldPin = null;
            stateDir = null;
            overrideHwnd = IntPtr.Zero;

            if (args == null || args.Length == 0)
            {
                return;
            }

            // FullTrustProcessLauncher may prepend activation arguments before ParameterGroup values,
            // so scan from the end to match the explicit pin/unpin argument first.
            for (int i = args.Length - 1; i >= 0; i--)
            {
                string arg = args[i];
                if (string.IsNullOrEmpty(arg))
                {
                    continue;
                }

                string trimmed = arg.Trim();
                if (!shouldPin.HasValue)
                {
                    if (string.Equals(trimmed, "pin", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(trimmed, "/pin", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(trimmed, "--pin", StringComparison.OrdinalIgnoreCase))
                    {
                        shouldPin = true;
                        continue;
                    }

                    if (string.Equals(trimmed, "unpin", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(trimmed, "/unpin", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(trimmed, "--unpin", StringComparison.OrdinalIgnoreCase))
                    {
                        shouldPin = false;
                        continue;
                    }
                }

                const string statePrefix = "--state-dir=";
                if (trimmed.StartsWith(statePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    stateDir = trimmed.Substring(statePrefix.Length).Trim('"');
                    continue;
                }

                const string hwndPrefix = "--hwnd=";
                if (trimmed.StartsWith(hwndPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    string hex = trimmed.Substring(hwndPrefix.Length).Trim();
                    if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                    {
                        hex = hex.Substring(2);
                    }

                    long parsed;
                    if (long.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out parsed))
                    {
                        overrideHwnd = new IntPtr(parsed);
                    }
                }
            }
        }

        private static string ResolveLocalStateDirectory()
        {
            try
            {
                uint length = 0;
                int rc = GetCurrentPackageFamilyName(ref length, null);
                if (rc == ErrorInsufficientBuffer && length > 0)
                {
                    StringBuilder pfn = new StringBuilder((int)length);
                    rc = GetCurrentPackageFamilyName(ref length, pfn);
                    if (rc == ErrorSuccess && pfn.Length > 0)
                    {
                        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                        if (!string.IsNullOrEmpty(localAppData))
                        {
                            return Path.Combine(
                                Path.Combine(Path.Combine(localAppData, "Packages"), pfn.ToString()),
                                "LocalState");
                        }
                    }
                }
            }
            catch
            {
            }

            return null;
        }

        private static PinCommand TryReadPinCommand(string localStateDir)
        {
            if (string.IsNullOrEmpty(localStateDir))
            {
                return null;
            }

            string cmdPath = Path.Combine(localStateDir, "lime_pin_cmd.txt");
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (!File.Exists(cmdPath))
                    {
                        return null;
                    }

                    string text;
                    using (FileStream fs = new FileStream(cmdPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (StreamReader reader = new StreamReader(fs, Encoding.UTF8))
                    {
                        text = reader.ReadToEnd().Trim();
                    }

                    string[] parts = text.Split('|');
                    if (parts.Length < 3)
                    {
                        return null;
                    }

                    uint pid;
                    int seq;
                    int pinVal;
                    if (!uint.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out pid)
                        || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out seq)
                        || !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out pinVal))
                    {
                        return null;
                    }

                    PinCommand result = new PinCommand();
                    result.Pid = pid;
                    result.Sequence = seq;
                    result.RequestedPin = pinVal != 0;
                    return result;
                }
                catch (IOException)
                {
                    Thread.Sleep(15);
                }
                catch
                {
                    return null;
                }
            }

            return null;
        }

        private static void TryWritePinAck(
            string localStateDir,
            uint pid,
            int sequence,
            bool actualTopMost,
            IntPtr hwnd)
        {
            if (string.IsNullOrEmpty(localStateDir) || pid == 0 || sequence <= 0)
            {
                return;
            }

            string ackFileName = "lime_pin_ack_" + pid.ToString(CultureInfo.InvariantCulture) + ".txt";
            string ackPath = Path.Combine(localStateDir, ackFileName);
            string tempPath = ackPath + "." + sequence.ToString(CultureInfo.InvariantCulture) + ".tmp";
            string payload = sequence.ToString(CultureInfo.InvariantCulture)
                + "|" + (actualTopMost ? "1" : "0")
                + "|" + hwnd.ToInt64().ToString("X", CultureInfo.InvariantCulture);

            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    File.WriteAllText(tempPath, payload, Encoding.UTF8);
                    File.Copy(tempPath, ackPath, true);
                    try
                    {
                        File.Delete(tempPath);
                    }
                    catch
                    {
                    }

                    return;
                }
                catch (IOException)
                {
                    Thread.Sleep(15);
                }
                catch
                {
                    return;
                }
            }
        }

        private static void SignalExistingGuardian(string stopEventName)
        {
            try
            {
                EventWaitHandle existing = EventWaitHandle.OpenExisting(stopEventName);
                try
                {
                    existing.Set();
                }
                finally
                {
                    existing.Close();
                }
            }
            catch (WaitHandleCannotBeOpenedException)
            {
            }
            catch
            {
            }
        }

        private static bool AcquireMutexSafe(Mutex mutex, int timeoutMs)
        {
            try
            {
                return mutex.WaitOne(timeoutMs);
            }
            catch (AbandonedMutexException)
            {
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool ApplyAndVerifyTopMost(IntPtr hwnd, bool shouldPin, int maxAttempts, int retryDelayMs)
        {
            IntPtr insertAfter = shouldPin ? HwndTopMost : HwndNoTopMost;

            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                if (!IsWindow(hwnd))
                {
                    return false;
                }

                SetWindowPos(hwnd, insertAfter, 0, 0, 0, 0, TopMostFlags);
                if (IsWindowTopMost(hwnd) == shouldPin)
                {
                    return true;
                }

                if (attempt + 1 < maxAttempts)
                {
                    Thread.Sleep(retryDelayMs);
                }
            }

            return IsWindowTopMost(hwnd) == shouldPin;
        }

        private static void RunPinGuardian(IntPtr targetWindow, uint targetPid, string stopEventName)
        {
            IntPtr processHandle = IntPtr.Zero;
            IntPtr foregroundHook = IntPtr.Zero;
            IntPtr moveRestoreHook = IntPtr.Zero;
            EventWaitHandle stopEvent = null;

            WinEventDelegate callback = delegate(
                IntPtr hWinEventHook,
                uint eventType,
                IntPtr eventHwnd,
                int idObject,
                int idChild,
                uint dwEventThread,
                uint dwmsEventTime)
            {
                if (!IsWindow(targetWindow))
                {
                    PostQuitMessage(0);
                    return;
                }

                if (!IsWindowVisible(targetWindow) || IsIconic(targetWindow))
                {
                    return;
                }

                if (!IsWindowTopMost(targetWindow))
                {
                    SetWindowPos(targetWindow, HwndTopMost, 0, 0, 0, 0, TopMostFlags);
                    return;
                }

                // If another NON-topmost window became foreground and somehow ended up above
                // our pinned ApplicationFrameWindow in Z-order (Win11 Shell/DWM desync), re-assert topmost.
                if (eventType == EventSystemForeground
                    && eventHwnd != IntPtr.Zero
                    && eventHwnd != targetWindow
                    && IsWindow(eventHwnd)
                    && !IsWindowTopMost(eventHwnd)
                    && IsWindowAbove(eventHwnd, targetWindow))
                {
                    SetWindowPos(targetWindow, HwndTopMost, 0, 0, 0, 0, TopMostFlags);
                }
            };

            try
            {
                bool createdNew;
                stopEvent = new EventWaitHandle(false, EventResetMode.ManualReset, stopEventName, out createdNew);
                stopEvent.Reset();

                if (targetPid != 0)
                {
                    processHandle = OpenProcess(ProcessSynchronize, false, targetPid);
                }

                foregroundHook = SetWinEventHook(
                    EventSystemForeground,
                    EventSystemForeground,
                    IntPtr.Zero,
                    callback,
                    0,
                    0,
                    WinEventOutOfContext | WinEventSkipOwnProcess);

                moveRestoreHook = SetWinEventHook(
                    EventSystemMoveSizeEnd,
                    EventSystemMinimizeEnd,
                    IntPtr.Zero,
                    callback,
                    0,
                    0,
                    WinEventOutOfContext | WinEventSkipOwnProcess);

                IntPtr stopHandle = stopEvent.SafeWaitHandle.DangerousGetHandle();
                IntPtr[] waitHandles = processHandle != IntPtr.Zero
                    ? new IntPtr[] { stopHandle, processHandle }
                    : new IntPtr[] { stopHandle };

                while (true)
                {
                    if (!IsWindow(targetWindow) || stopEvent.WaitOne(0))
                    {
                        break;
                    }

                    uint waitResult = MsgWaitForMultipleObjects(
                        (uint)waitHandles.Length,
                        waitHandles,
                        false,
                        500,
                        QsAllInput);

                    if (waitResult == WaitObject0 || waitResult == WaitFailed)
                    {
                        break;
                    }

                    if (processHandle != IntPtr.Zero && waitResult == WaitObject0 + 1)
                    {
                        break;
                    }

                    if (waitResult == WaitObject0 + (uint)waitHandles.Length)
                    {
                        Msg msg;
                        bool quit = false;
                        while (PeekMessage(out msg, IntPtr.Zero, 0, 0, PmRemove))
                        {
                            if (msg.Message == WmQuit)
                            {
                                quit = true;
                                break;
                            }

                            TranslateMessage(ref msg);
                            DispatchMessage(ref msg);
                        }

                        if (quit)
                        {
                            break;
                        }
                    }
                    else if (waitResult == WaitTimeout)
                    {
                        if (!IsWindow(targetWindow))
                        {
                            break;
                        }

                        if (IsWindowVisible(targetWindow) && !IsIconic(targetWindow))
                        {
                            if (!IsWindowTopMost(targetWindow))
                            {
                                SetWindowPos(targetWindow, HwndTopMost, 0, 0, 0, 0, TopMostFlags);
                            }
                            else
                            {
                                IntPtr fg = GetForegroundWindow();
                                if (fg != IntPtr.Zero
                                    && fg != targetWindow
                                    && IsWindow(fg)
                                    && !IsWindowTopMost(fg)
                                    && IsWindowAbove(fg, targetWindow))
                                {
                                    SetWindowPos(targetWindow, HwndTopMost, 0, 0, 0, 0, TopMostFlags);
                                }
                            }
                        }
                    }
                }
            }
            finally
            {
                if (foregroundHook != IntPtr.Zero)
                {
                    UnhookWinEvent(foregroundHook);
                }

                if (moveRestoreHook != IntPtr.Zero)
                {
                    UnhookWinEvent(moveRestoreHook);
                }

                if (processHandle != IntPtr.Zero)
                {
                    CloseHandle(processHandle);
                }

                if (stopEvent != null)
                {
                    stopEvent.Close();
                }

                GC.KeepAlive(callback);
            }
        }

        private static bool IsWindowTopMost(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
            {
                return false;
            }

            long exStyle = IntPtr.Size == 8
                ? GetWindowLongPtr64(hwnd, GwlExStyle).ToInt64()
                : GetWindowLong32(hwnd, GwlExStyle);
            return (exStyle & WsExTopMost) != 0;
        }

        private static bool IsWindowAbove(IntPtr candidate, IntPtr reference)
        {
            IntPtr current = GetWindow(reference, GwHwndPrev);
            int guard = 0;
            while (current != IntPtr.Zero && guard < 256)
            {
                if (current == candidate)
                {
                    return true;
                }

                current = GetWindow(current, GwHwndPrev);
                guard++;
            }

            return false;
        }

        private static IntPtr FindTargetWindowWithRetry(uint targetPid, int maxWaitMs)
        {
            int elapsed = 0;
            const int stepMs = 40;
            while (elapsed <= maxWaitMs)
            {
                IntPtr found = FindTargetWindow(targetPid);
                if (found != IntPtr.Zero)
                {
                    return found;
                }

                if (elapsed >= maxWaitMs)
                {
                    break;
                }

                Thread.Sleep(stepMs);
                elapsed += stepMs;
            }

            return IntPtr.Zero;
        }

        private static IntPtr FindTargetWindow(uint targetPid)
        {
            if (targetPid != 0)
            {
                IntPtr byPid = FindFrameWindowForPid(targetPid);
                if (byPid != IntPtr.Zero)
                {
                    return byPid;
                }
            }

            IntPtr foreground = GetForegroundWindow();
            if (foreground != IntPtr.Zero)
            {
                IntPtr root = GetAncestor(foreground, GaRoot);
                if (root == IntPtr.Zero)
                {
                    root = foreground;
                }

                if (IsLimeBoxFrameWindow(root))
                {
                    return root;
                }
            }

            IntPtr bestMatch = IntPtr.Zero;
            IntPtr secondaryMatch = IntPtr.Zero;

            EnumWindows(
                delegate(IntPtr hwnd, IntPtr lParam)
                {
                    if (!IsWindowVisible(hwnd))
                    {
                        return true;
                    }

                    if (!string.Equals(GetWindowClassName(hwnd), FrameWindowClass, StringComparison.Ordinal))
                    {
                        return true;
                    }

                    bool hasTargetCoreWindow = HasTargetCoreWindow(hwnd);
                    bool hasTargetTitle = !hasTargetCoreWindow && TitleMatchesApp(hwnd);
                    if (!hasTargetCoreWindow && !hasTargetTitle)
                    {
                        return true;
                    }

                    if (hasTargetCoreWindow && !IsWindowCloaked(hwnd))
                    {
                        bestMatch = hwnd;
                        return false;
                    }

                    if (secondaryMatch == IntPtr.Zero)
                    {
                        secondaryMatch = hwnd;
                    }

                    return true;
                },
                IntPtr.Zero);

            return bestMatch != IntPtr.Zero ? bestMatch : secondaryMatch;
        }

        private static IntPtr FindFrameWindowForPid(uint targetPid)
        {
            IntPtr foreground = GetForegroundWindow();
            if (foreground != IntPtr.Zero)
            {
                IntPtr root = GetAncestor(foreground, GaRoot);
                if (root == IntPtr.Zero)
                {
                    root = foreground;
                }

                if (string.Equals(GetWindowClassName(root), FrameWindowClass, StringComparison.Ordinal)
                    && HasChildWindowForPid(root, targetPid))
                {
                    return root;
                }
            }

            IntPtr bestMatch = IntPtr.Zero;
            IntPtr cloakedMatch = IntPtr.Zero;

            EnumWindows(
                delegate(IntPtr hwnd, IntPtr lParam)
                {
                    if (!IsWindowVisible(hwnd))
                    {
                        return true;
                    }

                    if (!string.Equals(GetWindowClassName(hwnd), FrameWindowClass, StringComparison.Ordinal))
                    {
                        return true;
                    }

                    if (!HasChildWindowForPid(hwnd, targetPid))
                    {
                        return true;
                    }

                    if (!IsWindowCloaked(hwnd))
                    {
                        bestMatch = hwnd;
                        return false;
                    }

                    if (cloakedMatch == IntPtr.Zero)
                    {
                        cloakedMatch = hwnd;
                    }

                    return true;
                },
                IntPtr.Zero);

            return bestMatch != IntPtr.Zero ? bestMatch : cloakedMatch;
        }

        private static bool HasChildWindowForPid(IntPtr frameHwnd, uint targetPid)
        {
            bool found = false;
            EnumChildWindows(
                frameHwnd,
                delegate(IntPtr childHwnd, IntPtr lParam)
                {
                    uint pid;
                    GetWindowThreadProcessId(childHwnd, out pid);
                    if (pid == targetPid)
                    {
                        found = true;
                        return false;
                    }

                    return true;
                },
                IntPtr.Zero);

            return found;
        }

        private static bool IsLimeBoxFrameWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
            {
                return false;
            }

            if (!string.Equals(GetWindowClassName(hwnd), FrameWindowClass, StringComparison.Ordinal))
            {
                return false;
            }

            return HasTargetCoreWindow(hwnd) || TitleMatchesApp(hwnd);
        }

        private static bool HasTargetCoreWindow(IntPtr frameHwnd)
        {
            bool found = false;
            EnumChildWindows(
                frameHwnd,
                delegate(IntPtr childHwnd, IntPtr lParam)
                {
                    if (!string.Equals(GetWindowClassName(childHwnd), CoreWindowClass, StringComparison.Ordinal))
                    {
                        return true;
                    }

                    uint pid;
                    GetWindowThreadProcessId(childHwnd, out pid);
                    if (pid != 0 && IsTargetProcess(pid))
                    {
                        found = true;
                        return false;
                    }

                    return true;
                },
                IntPtr.Zero);

            return found;
        }

        private static bool IsTargetProcess(uint pid)
        {
            IntPtr processHandle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (processHandle == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                StringBuilder buffer = new StringBuilder(1024);
                uint size = (uint)buffer.Capacity;
                if (!QueryFullProcessImageName(processHandle, 0, buffer, ref size) || size == 0)
                {
                    return false;
                }

                string fileName = Path.GetFileNameWithoutExtension(buffer.ToString());
                return string.Equals(fileName, "Screenbox", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fileName, "LimeBox", StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                CloseHandle(processHandle);
            }
        }

        private static bool TitleMatchesApp(IntPtr hwnd)
        {
            StringBuilder titleBuilder = new StringBuilder(512);
            int length = GetWindowText(hwnd, titleBuilder, titleBuilder.Capacity);
            if (length <= 0)
            {
                return false;
            }

            string title = titleBuilder.ToString();
            return title.IndexOf("LimeBox", StringComparison.OrdinalIgnoreCase) >= 0
                || title.IndexOf("Screenbox", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string GetWindowClassName(IntPtr hwnd)
        {
            StringBuilder classBuilder = new StringBuilder(256);
            int length = GetClassName(hwnd, classBuilder, classBuilder.Capacity);
            return length > 0 ? classBuilder.ToString() : string.Empty;
        }

        private static bool IsWindowCloaked(IntPtr hwnd)
        {
            try
            {
                int cloaked;
                int hr = DwmGetWindowAttribute(hwnd, DwmwaCloaked, out cloaked, sizeof(int));
                return hr == 0 && cloaked != 0;
            }
            catch
            {
                return false;
            }
        }
    }
}
