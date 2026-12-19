using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace LimePinHelper
{
    /// <summary>
    /// Full-trust Win32 helper launched by LimeBox via <c>FullTrustProcessLauncher</c>.
    /// Handles:
    /// 1) Verified in-place Pin-on-Top (<c>pin</c>/<c>unpin</c>) with <c>LocalState</c> command/ack
    ///    and an event-driven WinEvent guardian while pinned;
    /// 2) Global Kill Switch (<c>killsync</c>) supporting BOTH single-key double-tap AND multi-key combos
    ///    via passive Raw Input keyboard monitoring (<c>RIDEV_INPUTSINK</c>); and
    /// 3) True caption-button hiding (<c>captionsync</c>) by toggling <c>ApplicationFrameTitleBarWindow</c>
    ///    with <c>SW_HIDE</c> / <c>SW_SHOWNA</c> driven by <c>FindFirstChangeNotificationW</c> on <c>LocalState</c>.
    /// Runs as a single per-PID zero-idle resident process ONLY while at least one feature is active,
    /// and always restores caption buttons and exits cleanly when all features are off or LimeBox exits.
    /// </summary>
    internal static class Program
    {
        private const string FrameWindowClass = "ApplicationFrameWindow";
        private const string CoreWindowClass = "Windows.UI.Core.CoreWindow";
        private const string TitleBarWindowClass = "ApplicationFrameTitleBarWindow";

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
        private const uint SwpNoZOrder = 0x0004;
        private const uint SwpNoActivate = 0x0010;
        private const uint SwpShowWindow = 0x0040;
        private const uint SwpHideWindow = 0x0080;
        private const uint TopMostFlags = SwpNoMove | SwpNoSize | SwpNoActivate;
        private const uint CaptionVisibilityFlags = SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate;

        private const int SwHide = 0;
        private const int SwMinimize = 6;
        private const int SwShowNoActivate = 8;
        private const uint WmClose = 0x0010;
        private const uint WmQuit = 0x0012;
        private const uint WmInput = 0x00FF;

        private const uint EventSystemForeground = 0x0003;
        private const uint EventSystemMoveSizeEnd = 0x000B;
        private const uint EventSystemMinimizeEnd = 0x0017;
        private const uint EventObjectShow = 0x8002;
        private const uint WinEventOutOfContext = 0x0000;
        private const uint WinEventSkipOwnProcess = 0x0002;

        private const uint QsAllInput = 0x04FF;
        private const uint WaitObject0 = 0x00000000;
        private const uint WaitTimeout = 0x00000102;
        private const uint WaitFailed = 0xFFFFFFFF;
        private const uint WaitInfinite = 0xFFFFFFFF;
        private const uint PmRemove = 0x0001;

        private const uint FileNotifyChangeFileName = 0x00000001;
        private const uint FileNotifyChangeLastWrite = 0x00000010;

        private const ushort HidUsagePageGeneric = 0x01;
        private const ushort HidUsageGenericKeyboard = 0x06;
        private const uint RidevRemove = 0x00000001;
        private const uint RidevInputSink = 0x00000100;
        private const uint RidInput = 0x10000003;
        private const uint RimTypeKeyboard = 1;
        private const ushort RiKeyBreak = 0x0001;

        private const int VkShift = 0x10;
        private const int VkControl = 0x11;
        private const int VkMenu = 0x12;
        private const int VkLShift = 0xA0;
        private const int VkRShift = 0xA1;
        private const int VkLControl = 0xA2;
        private const int VkRControl = 0xA3;
        private const int VkLMenu = 0xA4;
        private const int VkRMenu = 0xA5;

        private static readonly IntPtr HwndTopMost = new IntPtr(-1);
        private static readonly IntPtr HwndNoTopMost = new IntPtr(-2);
        private static readonly IntPtr HwndMessage = new IntPtr(-3);
        private static readonly IntPtr InvalidHandleValue = new IntPtr(-1);

        private enum LaunchMode
        {
            None = 0,
            Pin = 1,
            Unpin = 2,
            KillSync = 3,
            CaptionSync = 4
        }

        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        private delegate void WinEventDelegate(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime);

        private delegate IntPtr WndProcDelegate(
            IntPtr hWnd,
            uint msg,
            IntPtr wParam,
            IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct PointStruct
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RectStruct
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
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

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WndClassEx
        {
            public uint CbSize;
            public uint Style;
            public WndProcDelegate LpfnWndProc;
            public int CbClsExtra;
            public int CbWndExtra;
            public IntPtr HInstance;
            public IntPtr HIcon;
            public IntPtr HCursor;
            public IntPtr HbrBackground;
            public string LpszMenuName;
            public string LpszClassName;
            public IntPtr HIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RawInputDevice
        {
            public ushort UsagePage;
            public ushort Usage;
            public uint Flags;
            public IntPtr Target;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RawInputHeader
        {
            public uint Type;
            public uint Size;
            public IntPtr Device;
            public IntPtr WParam;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RawKeyboard
        {
            public ushort MakeCode;
            public ushort Flags;
            public ushort Reserved;
            public ushort VKey;
            public uint Message;
            public uint ExtraInformation;
        }

        private sealed class PinCommand
        {
            public uint Pid;
            public int Sequence;
            public bool? RequestedPin;
        }

        private sealed class KillConfig
        {
            public uint Pid;
            public int Sequence;
            public bool Enabled;
            public bool CloseApp;
            public int WindowMs = 400;
            public readonly HashSet<int> SingleKeys = new HashSet<int>();
            public readonly List<int[]> Combos = new List<int[]>();

            public bool IsActive
            {
                get { return Enabled && (SingleKeys.Count > 0 || Combos.Count > 0); }
            }
        }

        private sealed class CaptionConfig
        {
            public int Sequence;
            public bool FeatureEnabled;
            public bool Visible = true;
        }

        private sealed class ResidentState
        {
            public string LocalStateDir;
            public uint TargetPid;
            public IntPtr OverrideHwnd;
            public IntPtr TargetWindow;

            public bool IsPinned;
            public int LastHandledPinSeq;

            public KillConfig KillConfig = new KillConfig();
            public int LastHandledKillSeq;
            public int TriggerSeq;

            public bool CaptionFeatureEnabled;
            public bool CaptionVisible = true;
            public bool CaptionCurrentlyHidden;
            public int LastHandledCaptionSeq;
            public readonly List<IntPtr> TitleBarWindows = new List<IntPtr>();

            public IntPtr ForegroundHook;
            public IntPtr MoveRestoreHook;
            public IntPtr CaptionShowHook;
            public WinEventDelegate WinEventCallback;

            public IntPtr MessageHwnd;
            public string MessageClassName;
            public WndProcDelegate WndProcCallback;
            public bool RawInputRegistered;

            public IntPtr RawInputBuffer;
            public uint RawInputBufferSize;

            public readonly bool[] KeyDown = new bool[256];
            public int LastTapVk;
            public long LastTapTicks;

            public bool ShouldStayResident
            {
                get { return IsPinned || KillConfig.IsActive || CaptionFeatureEnabled; }
            }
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

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hWnd, out RectStruct lpRect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShowWindow(IntPtr hwnd, int nCmdShow);

        [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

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

        [DllImport("user32.dll", EntryPoint = "RegisterClassExW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClassEx(ref WndClassEx lpwcx);

        [DllImport("user32.dll", EntryPoint = "UnregisterClassW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnregisterClass(string lpClassName, IntPtr hInstance);

        [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowEx(
            uint dwExStyle,
            string lpClassName,
            string lpWindowName,
            uint dwStyle,
            int x,
            int y,
            int nWidth,
            int nHeight,
            IntPtr hWndParent,
            IntPtr hMenu,
            IntPtr hInstance,
            IntPtr lpParam);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
        private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RegisterRawInputDevices(
            [In] RawInputDevice[] pRawInputDevices,
            uint uiNumDevices,
            uint cbSize);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetRawInputData(
            IntPtr hRawInput,
            uint uiCommand,
            IntPtr pData,
            ref uint pcbSize,
            uint cbSizeHeader);

        [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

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

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", EntryPoint = "FindFirstChangeNotificationW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstChangeNotification(
            string lpPathName,
            [MarshalAs(UnmanagedType.Bool)] bool bWatchSubtree,
            uint dwNotifyFilter);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindNextChangeNotification(IntPtr hChangeHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindCloseChangeNotification(IntPtr hChangeHandle);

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
                LaunchMode mode;
                string overrideStateDir;
                IntPtr overrideHwnd;
                uint overridePid;
                ParseArguments(args, out mode, out overrideStateDir, out overrideHwnd, out overridePid);

                string localStateDir = !string.IsNullOrEmpty(overrideStateDir)
                    ? overrideStateDir
                    : ResolveLocalStateDirectory();

                PinCommand initialPinCmd = TryReadPinCommand(localStateDir);
                if (mode == LaunchMode.None && initialPinCmd != null && initialPinCmd.RequestedPin.HasValue)
                {
                    mode = initialPinCmd.RequestedPin.Value ? LaunchMode.Pin : LaunchMode.Unpin;
                }

                if (mode == LaunchMode.None)
                {
                    return 1;
                }

                uint targetPid = ResolveTargetPid(mode, overridePid, localStateDir, initialPinCmd);

                IntPtr initialWindow = IntPtr.Zero;
                if (mode == LaunchMode.Pin || mode == LaunchMode.Unpin)
                {
                    initialWindow = overrideHwnd != IntPtr.Zero && IsWindow(overrideHwnd)
                        ? overrideHwnd
                        : FindTargetWindowWithRetry(targetPid, maxWaitMs: 600);
                }
                else if (overrideHwnd != IntPtr.Zero && IsWindow(overrideHwnd))
                {
                    initialWindow = overrideHwnd;
                }

                string ownerKey = targetPid != 0
                    ? targetPid.ToString(CultureInfo.InvariantCulture)
                    : (initialWindow != IntPtr.Zero
                        ? initialWindow.ToInt64().ToString("X", CultureInfo.InvariantCulture)
                        : "global");

                string mutexName = "Local\\LimePinHelper_Mutex_" + ownerKey;
                string refreshEventName = "Local\\LimePinHelper_Refresh_" + ownerKey;

                using (Mutex instanceMutex = new Mutex(false, mutexName))
                {
                    bool acquired = AcquireMutexSafe(instanceMutex, 0);
                    if (!acquired)
                    {
                        // A per-PID resident helper is already running: signal it to reload
                        // pin / kill-switch / caption files immediately. Wait briefly to handle
                        // the rare race where the old resident exited right as we signaled.
                        SignalNamedEvent(refreshEventName);
                        acquired = AcquireMutexSafe(instanceMutex, 150);
                        if (!acquired)
                        {
                            return 0;
                        }
                    }

                    try
                    {
                        return RunAsOwner(
                            mode,
                            localStateDir,
                            targetPid,
                            overrideHwnd,
                            initialWindow,
                            initialPinCmd,
                            refreshEventName);
                    }
                    finally
                    {
                        try
                        {
                            instanceMutex.ReleaseMutex();
                        }
                        catch
                        {
                        }
                    }
                }
            }
            catch
            {
                return 4;
            }
        }

        private static int RunAsOwner(
            LaunchMode mode,
            string localStateDir,
            uint targetPid,
            IntPtr overrideHwnd,
            IntPtr initialWindow,
            PinCommand initialPinCmd,
            string refreshEventName)
        {
            ResidentState state = new ResidentState();
            state.LocalStateDir = localStateDir;
            state.TargetPid = targetPid;
            state.OverrideHwnd = overrideHwnd;
            state.TargetWindow = initialWindow;

            if (targetPid != 0)
            {
                KillConfig initialKillCfg = TryReadKillConfig(localStateDir, targetPid);
                if (initialKillCfg != null)
                {
                    state.KillConfig = initialKillCfg;
                    state.LastHandledKillSeq = initialKillCfg.Sequence;
                }

                CaptionConfig initialCaptionCfg = TryReadCaptionConfig(localStateDir, targetPid);
                if (initialCaptionCfg != null)
                {
                    state.CaptionFeatureEnabled = initialCaptionCfg.FeatureEnabled;
                    state.CaptionVisible = initialCaptionCfg.Visible;
                    state.LastHandledCaptionSeq = initialCaptionCfg.Sequence;
                }
            }

            if (mode == LaunchMode.KillSync || mode == LaunchMode.CaptionSync)
            {
                if (targetPid != 0 && !IsProcessAlive(targetPid))
                {
                    return 0;
                }

                if (state.TargetWindow == IntPtr.Zero && targetPid != 0)
                {
                    state.TargetWindow = FindTargetWindow(targetPid);
                }

                ApplyCaptionVisibility(state);

                if (!state.ShouldStayResident)
                {
                    return 0;
                }
            }
            else
            {
                bool shouldPin = mode == LaunchMode.Pin;
                int sequence = initialPinCmd != null ? initialPinCmd.Sequence : 0;
                if (initialPinCmd != null && (targetPid == 0 || initialPinCmd.Pid == targetPid))
                {
                    state.LastHandledPinSeq = initialPinCmd.Sequence;
                }

                if (state.TargetWindow == IntPtr.Zero)
                {
                    if (initialPinCmd != null)
                    {
                        TryWritePinAck(localStateDir, targetPid, sequence, false, IntPtr.Zero);
                    }

                    if (!state.ShouldStayResident)
                    {
                        return 2;
                    }
                }
                else
                {
                    bool verified = ApplyAndVerifyTopMost(state.TargetWindow, shouldPin, maxAttempts: 6, retryDelayMs: 40);
                    bool actualTopMost = IsWindowTopMost(state.TargetWindow);
                    state.IsPinned = shouldPin && actualTopMost;

                    if (initialPinCmd != null)
                    {
                        TryWritePinAck(localStateDir, targetPid, sequence, actualTopMost, state.TargetWindow);
                    }

                    ApplyCaptionVisibility(state);

                    if (!state.ShouldStayResident)
                    {
                        return verified ? 0 : 3;
                    }
                }
            }

            if (!state.ShouldStayResident)
            {
                return 0;
            }

            RunResidentLoop(state, refreshEventName);
            return 0;
        }

        private static void RunResidentLoop(ResidentState state, string refreshEventName)
        {
            IntPtr processHandle = IntPtr.Zero;
            IntPtr dirChangeHandle = InvalidHandleValue;
            EventWaitHandle refreshEvent = null;

            state.WinEventCallback = delegate(
                IntPtr hWinEventHook,
                uint eventType,
                IntPtr eventHwnd,
                int idObject,
                int idChild,
                uint dwEventThread,
                uint dwmsEventTime)
            {
                if (eventType == EventObjectShow)
                {
                    if (state.CaptionCurrentlyHidden
                        && state.CaptionFeatureEnabled
                        && !state.CaptionVisible
                        && idObject == 0
                        && idChild == 0
                        && eventHwnd != IntPtr.Zero)
                    {
                        bool isCached = state.TitleBarWindows.Contains(eventHwnd);
                        bool isTargetChild = !isCached
                            && state.TargetWindow != IntPtr.Zero
                            && GetAncestor(eventHwnd, GaRoot) == state.TargetWindow
                            && string.Equals(GetWindowClassName(eventHwnd), TitleBarWindowClass, StringComparison.Ordinal);

                        if (isCached || isTargetChild)
                        {
                            if (isTargetChild)
                            {
                                RectStruct rect;
                                if (!GetWindowRect(eventHwnd, out rect)
                                    || rect.Right - rect.Left <= 0
                                    || rect.Bottom - rect.Top <= 0)
                                {
                                    return;
                                }

                                state.TitleBarWindows.Add(eventHwnd);
                            }

                            HideTitleBarWindow(eventHwnd);
                        }
                    }

                    return;
                }

                if (!state.IsPinned)
                {
                    return;
                }

                IntPtr targetWindow = state.TargetWindow;
                if (targetWindow == IntPtr.Zero || !IsWindow(targetWindow))
                {
                    state.IsPinned = false;
                    UpdatePinHooks(state);
                    if (!state.ShouldStayResident)
                    {
                        PostQuitMessage(0);
                    }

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

            state.WndProcCallback = delegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
            {
                if (msg == WmInput && state.KillConfig.IsActive)
                {
                    HandleRawInputMessage(state, lParam);
                }

                return DefWindowProc(hWnd, msg, wParam, lParam);
            };

            try
            {
                bool createdNew;
                refreshEvent = new EventWaitHandle(false, EventResetMode.ManualReset, refreshEventName, out createdNew);
                refreshEvent.Reset();

                if (state.TargetPid != 0)
                {
                    processHandle = OpenProcess(ProcessSynchronize, false, state.TargetPid);
                    if (processHandle == IntPtr.Zero)
                    {
                        return;
                    }
                }

                if (!string.IsNullOrEmpty(state.LocalStateDir) && Directory.Exists(state.LocalStateDir))
                {
                    dirChangeHandle = FindFirstChangeNotification(
                        state.LocalStateDir,
                        false,
                        FileNotifyChangeFileName | FileNotifyChangeLastWrite);
                }

                UpdatePinHooks(state);
                UpdateRawInputRegistration(state);
                ApplyCaptionVisibility(state);

                if (!state.ShouldStayResident)
                {
                    return;
                }

                IntPtr refreshHandle = refreshEvent.SafeWaitHandle.DangerousGetHandle();
                List<IntPtr> handlesList = new List<IntPtr>(3);
                int refreshIndex = 0;
                handlesList.Add(refreshHandle);

                int processIndex = -1;
                if (processHandle != IntPtr.Zero)
                {
                    processIndex = handlesList.Count;
                    handlesList.Add(processHandle);
                }

                int dirChangeIndex = -1;
                if (dirChangeHandle != IntPtr.Zero && dirChangeHandle != InvalidHandleValue)
                {
                    dirChangeIndex = handlesList.Count;
                    handlesList.Add(dirChangeHandle);
                }

                IntPtr[] waitHandles = handlesList.ToArray();

                while (true)
                {
                    if (!state.ShouldStayResident)
                    {
                        break;
                    }

                    if (state.IsPinned && (state.TargetWindow == IntPtr.Zero || !IsWindow(state.TargetWindow)))
                    {
                        state.IsPinned = false;
                        UpdatePinHooks(state);
                        if (!state.ShouldStayResident)
                        {
                            break;
                        }
                    }

                    // 0% idle CPU when only Kill Switch and/or visible Caption Auto-Hide are active.
                    // Keep 500 ms safety net while pinned, caption buttons are hidden, or without a target PID.
                    uint waitTimeout = (state.IsPinned || state.CaptionCurrentlyHidden || processHandle == IntPtr.Zero)
                        ? 500u
                        : WaitInfinite;

                    uint waitResult = MsgWaitForMultipleObjects(
                        (uint)waitHandles.Length,
                        waitHandles,
                        false,
                        waitTimeout,
                        QsAllInput);

                    if (waitResult == WaitFailed)
                    {
                        break;
                    }

                    if (processIndex >= 0 && waitResult == WaitObject0 + (uint)processIndex)
                    {
                        // LimeBox process exited -> tear down, restore caption bar, exit cleanly.
                        break;
                    }

                    if (waitResult == WaitObject0 + (uint)refreshIndex)
                    {
                        refreshEvent.Reset();
                        ProcessRefresh(state);
                        if (!state.ShouldStayResident)
                        {
                            break;
                        }

                        continue;
                    }

                    if (dirChangeIndex >= 0 && waitResult == WaitObject0 + (uint)dirChangeIndex)
                    {
                        // Re-arm directory change notification BEFORE reading files so rapid
                        // consecutive writes (e.g. hover out -> hover in) are never missed.
                        if (!FindNextChangeNotification(dirChangeHandle))
                        {
                            FindCloseChangeNotification(dirChangeHandle);
                            dirChangeHandle = InvalidHandleValue;
                            break;
                        }

                        ProcessRefresh(state);
                        if (!state.ShouldStayResident)
                        {
                            break;
                        }

                        continue;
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

                        if (quit || !state.ShouldStayResident)
                        {
                            break;
                        }
                    }
                    else if (waitResult == WaitTimeout)
                    {
                        if (state.CaptionCurrentlyHidden && state.CaptionFeatureEnabled && !state.CaptionVisible)
                        {
                            EnsureHiddenTitleBarWindowsStayHidden(state);
                        }

                        if (state.IsPinned)
                        {
                            if (state.TargetWindow == IntPtr.Zero || !IsWindow(state.TargetWindow))
                            {
                                state.IsPinned = false;
                                UpdatePinHooks(state);
                                if (!state.ShouldStayResident)
                                {
                                    break;
                                }
                            }
                            else if (IsWindowVisible(state.TargetWindow) && !IsIconic(state.TargetWindow))
                            {
                                if (!IsWindowTopMost(state.TargetWindow))
                                {
                                    SetWindowPos(state.TargetWindow, HwndTopMost, 0, 0, 0, 0, TopMostFlags);
                                }
                                else
                                {
                                    IntPtr fg = GetForegroundWindow();
                                    if (fg != IntPtr.Zero
                                        && fg != state.TargetWindow
                                        && IsWindow(fg)
                                        && !IsWindowTopMost(fg)
                                        && IsWindowAbove(fg, state.TargetWindow))
                                    {
                                        SetWindowPos(state.TargetWindow, HwndTopMost, 0, 0, 0, 0, TopMostFlags);
                                    }
                                }
                            }
                        }
                    }
                }
            }
            finally
            {
                // CRITICAL: Always restore hidden caption buttons before exiting!
                RestoreTitleBarWindows(state);

                state.IsPinned = false;
                UpdatePinHooks(state);

                UnregisterRawInput(state);
                DestroyMessageWindow(state);

                if (state.RawInputBuffer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(state.RawInputBuffer);
                    state.RawInputBuffer = IntPtr.Zero;
                    state.RawInputBufferSize = 0;
                }

                if (dirChangeHandle != IntPtr.Zero && dirChangeHandle != InvalidHandleValue)
                {
                    FindCloseChangeNotification(dirChangeHandle);
                }

                if (processHandle != IntPtr.Zero)
                {
                    CloseHandle(processHandle);
                }

                if (refreshEvent != null)
                {
                    refreshEvent.Close();
                }

                GC.KeepAlive(state.WinEventCallback);
                GC.KeepAlive(state.WndProcCallback);
            }
        }

        private static void ProcessRefresh(ResidentState state)
        {
            // 1. Check for a new pin/unpin command for our PID.
            // ALWAYS re-resolve FindTargetWindow fresh (never trust stale HWND after minimize/restore)
            // and ALWAYS write lime_pin_ack_<pid>.txt for every new sequence.
            PinCommand pinCmd = TryReadPinCommand(state.LocalStateDir);
            if (pinCmd != null
                && pinCmd.RequestedPin.HasValue
                && pinCmd.Sequence > state.LastHandledPinSeq
                && (state.TargetPid == 0 || pinCmd.Pid == state.TargetPid))
            {
                state.LastHandledPinSeq = pinCmd.Sequence;
                bool shouldPin = pinCmd.RequestedPin.Value;

                IntPtr targetWindow = ResolveFrameWindowFresh(state, maxWaitMs: 400);
                if (targetWindow != IntPtr.Zero)
                {
                    state.TargetWindow = targetWindow;
                    ApplyAndVerifyTopMost(targetWindow, shouldPin, maxAttempts: 6, retryDelayMs: 40);
                    bool actualTopMost = IsWindowTopMost(targetWindow);
                    state.IsPinned = shouldPin && actualTopMost;
                    TryWritePinAck(state.LocalStateDir, state.TargetPid, pinCmd.Sequence, actualTopMost, targetWindow);
                }
                else
                {
                    state.IsPinned = false;
                    TryWritePinAck(state.LocalStateDir, state.TargetPid, pinCmd.Sequence, false, IntPtr.Zero);
                }

                UpdatePinHooks(state);
            }

            // 2. Check for updated kill-switch config for our PID.
            if (state.TargetPid != 0)
            {
                KillConfig killCfg = TryReadKillConfig(state.LocalStateDir, state.TargetPid);
                if (killCfg != null && killCfg.Sequence != state.LastHandledKillSeq)
                {
                    state.KillConfig = killCfg;
                    state.LastHandledKillSeq = killCfg.Sequence;
                    state.LastTapVk = 0;
                    state.LastTapTicks = 0;
                    Array.Clear(state.KeyDown, 0, state.KeyDown.Length);
                    UpdateRawInputRegistration(state);
                }

                // 3. Check for updated caption-button visibility state for our PID.
                CaptionConfig captionCfg = TryReadCaptionConfig(state.LocalStateDir, state.TargetPid);
                if (captionCfg != null && captionCfg.Sequence != state.LastHandledCaptionSeq)
                {
                    state.LastHandledCaptionSeq = captionCfg.Sequence;
                    state.CaptionFeatureEnabled = captionCfg.FeatureEnabled;
                    state.CaptionVisible = captionCfg.Visible;
                    ApplyCaptionVisibility(state);
                }
            }
        }

        private static void ApplyCaptionVisibility(ResidentState state)
        {
            bool shouldHide = state.CaptionFeatureEnabled && !state.CaptionVisible;
            if (!shouldHide)
            {
                RestoreTitleBarWindows(state);
                return;
            }

            IntPtr frameHwnd = ResolveFrameWindowFresh(state, maxWaitMs: 0);
            if (frameHwnd == IntPtr.Zero)
            {
                return;
            }

            state.TargetWindow = frameHwnd;
            DiscoverTitleBarWindows(frameHwnd, state.TitleBarWindows);

            bool hidAny = false;
            for (int i = 0; i < state.TitleBarWindows.Count; i++)
            {
                IntPtr tb = state.TitleBarWindows[i];
                if (tb != IntPtr.Zero && IsWindow(tb))
                {
                    HideTitleBarWindow(tb);
                    hidAny = true;
                }
            }

            if (hidAny)
            {
                state.CaptionCurrentlyHidden = true;
                UpdateCaptionHooks(state);
            }
        }

        private static void EnsureHiddenTitleBarWindowsStayHidden(ResidentState state)
        {
            for (int i = state.TitleBarWindows.Count - 1; i >= 0; i--)
            {
                IntPtr tb = state.TitleBarWindows[i];
                if (tb == IntPtr.Zero || !IsWindow(tb))
                {
                    state.TitleBarWindows.RemoveAt(i);
                    continue;
                }

                if (IsWindowVisible(tb))
                {
                    HideTitleBarWindow(tb);
                }
            }
        }

        private static void HideTitleBarWindow(IntPtr tb)
        {
            SetWindowPos(tb, IntPtr.Zero, 0, 0, 0, 0, CaptionVisibilityFlags | SwpHideWindow);
            ShowWindow(tb, SwHide);
        }

        private static void ShowTitleBarWindow(IntPtr tb)
        {
            SetWindowPos(tb, IntPtr.Zero, 0, 0, 0, 0, CaptionVisibilityFlags | SwpShowWindow);
            ShowWindow(tb, SwShowNoActivate);
        }

        private static void RestoreTitleBarWindows(ResidentState state)
        {
            bool wasHidden = state.CaptionCurrentlyHidden;
            // CRITICAL: Unhook EVENT_OBJECT_SHOW BEFORE restoring so we never re-hide our own show.
            state.CaptionCurrentlyHidden = false;
            UpdateCaptionHooks(state);

            if (state.TargetWindow != IntPtr.Zero && IsWindow(state.TargetWindow))
            {
                DiscoverTitleBarWindows(state.TargetWindow, state.TitleBarWindows);
            }
            else if (state.TargetPid != 0 && state.TitleBarWindows.Count == 0)
            {
                IntPtr frameHwnd = FindTargetWindow(state.TargetPid);
                if (frameHwnd != IntPtr.Zero)
                {
                    DiscoverTitleBarWindows(frameHwnd, state.TitleBarWindows);
                }
            }

            for (int i = state.TitleBarWindows.Count - 1; i >= 0; i--)
            {
                IntPtr tb = state.TitleBarWindows[i];
                if (tb == IntPtr.Zero || !IsWindow(tb))
                {
                    state.TitleBarWindows.RemoveAt(i);
                    continue;
                }

                if (wasHidden || !IsWindowVisible(tb))
                {
                    ShowTitleBarWindow(tb);
                }
            }
        }

        private static void UpdateCaptionHooks(ResidentState state)
        {
            if (state.CaptionCurrentlyHidden && state.CaptionFeatureEnabled && !state.CaptionVisible)
            {
                if (state.CaptionShowHook == IntPtr.Zero && state.WinEventCallback != null)
                {
                    state.CaptionShowHook = SetWinEventHook(
                        EventObjectShow,
                        EventObjectShow,
                        IntPtr.Zero,
                        state.WinEventCallback,
                        0,
                        0,
                        WinEventOutOfContext | WinEventSkipOwnProcess);
                }
            }
            else if (state.CaptionShowHook != IntPtr.Zero)
            {
                UnhookWinEvent(state.CaptionShowHook);
                state.CaptionShowHook = IntPtr.Zero;
            }
        }

        private static void DiscoverTitleBarWindows(IntPtr frameHwnd, List<IntPtr> cache)
        {
            if (frameHwnd == IntPtr.Zero || !IsWindow(frameHwnd))
            {
                return;
            }

            for (int i = cache.Count - 1; i >= 0; i--)
            {
                if (cache[i] == IntPtr.Zero || !IsWindow(cache[i]))
                {
                    cache.RemoveAt(i);
                }
            }

            EnumChildWindows(
                frameHwnd,
                delegate(IntPtr childHwnd, IntPtr lParam)
                {
                    if (!string.Equals(GetWindowClassName(childHwnd), TitleBarWindowClass, StringComparison.Ordinal))
                    {
                        return true;
                    }

                    RectStruct rect;
                    if (!GetWindowRect(childHwnd, out rect))
                    {
                        return true;
                    }

                    int w = rect.Right - rect.Left;
                    int h = rect.Bottom - rect.Top;
                    if (w > 0 && h > 0 && !cache.Contains(childHwnd))
                    {
                        cache.Add(childHwnd);
                    }

                    return true;
                },
                IntPtr.Zero);
        }

        private static void UpdatePinHooks(ResidentState state)
        {
            if (state.IsPinned)
            {
                if (state.ForegroundHook == IntPtr.Zero)
                {
                    state.ForegroundHook = SetWinEventHook(
                        EventSystemForeground,
                        EventSystemForeground,
                        IntPtr.Zero,
                        state.WinEventCallback,
                        0,
                        0,
                        WinEventOutOfContext | WinEventSkipOwnProcess);
                }

                if (state.MoveRestoreHook == IntPtr.Zero)
                {
                    state.MoveRestoreHook = SetWinEventHook(
                        EventSystemMoveSizeEnd,
                        EventSystemMinimizeEnd,
                        IntPtr.Zero,
                        state.WinEventCallback,
                        0,
                        0,
                        WinEventOutOfContext | WinEventSkipOwnProcess);
                }
            }
            else
            {
                if (state.ForegroundHook != IntPtr.Zero)
                {
                    UnhookWinEvent(state.ForegroundHook);
                    state.ForegroundHook = IntPtr.Zero;
                }

                if (state.MoveRestoreHook != IntPtr.Zero)
                {
                    UnhookWinEvent(state.MoveRestoreHook);
                    state.MoveRestoreHook = IntPtr.Zero;
                }
            }
        }

        private static void UpdateRawInputRegistration(ResidentState state)
        {
            if (state.KillConfig.IsActive)
            {
                EnsureMessageWindow(state);
                if (state.MessageHwnd != IntPtr.Zero && !state.RawInputRegistered)
                {
                    RawInputDevice[] devices = new RawInputDevice[1];
                    devices[0].UsagePage = HidUsagePageGeneric;
                    devices[0].Usage = HidUsageGenericKeyboard;
                    devices[0].Flags = RidevInputSink;
                    devices[0].Target = state.MessageHwnd;

                    if (RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf(typeof(RawInputDevice))))
                    {
                        state.RawInputRegistered = true;
                    }
                }
            }
            else
            {
                UnregisterRawInput(state);
            }
        }

        private static void UnregisterRawInput(ResidentState state)
        {
            if (!state.RawInputRegistered)
            {
                return;
            }

            RawInputDevice[] devices = new RawInputDevice[1];
            devices[0].UsagePage = HidUsagePageGeneric;
            devices[0].Usage = HidUsageGenericKeyboard;
            devices[0].Flags = RidevRemove;
            devices[0].Target = IntPtr.Zero;

            RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf(typeof(RawInputDevice)));
            state.RawInputRegistered = false;
        }

        private static void EnsureMessageWindow(ResidentState state)
        {
            if (state.MessageHwnd != IntPtr.Zero)
            {
                return;
            }

            IntPtr hInstance = GetModuleHandle(null);
            string className = "LimePinHelperMsgWnd_" + Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture);

            WndClassEx wcx = new WndClassEx();
            wcx.CbSize = (uint)Marshal.SizeOf(typeof(WndClassEx));
            wcx.LpfnWndProc = state.WndProcCallback;
            wcx.HInstance = hInstance;
            wcx.LpszClassName = className;

            ushort atom = RegisterClassEx(ref wcx);
            if (atom == 0)
            {
                return;
            }

            state.MessageClassName = className;
            state.MessageHwnd = CreateWindowEx(
                0,
                className,
                string.Empty,
                0,
                0,
                0,
                0,
                0,
                HwndMessage,
                IntPtr.Zero,
                hInstance,
                IntPtr.Zero);
        }

        private static void DestroyMessageWindow(ResidentState state)
        {
            if (state.MessageHwnd != IntPtr.Zero)
            {
                DestroyWindow(state.MessageHwnd);
                state.MessageHwnd = IntPtr.Zero;
            }

            if (!string.IsNullOrEmpty(state.MessageClassName))
            {
                UnregisterClass(state.MessageClassName, GetModuleHandle(null));
                state.MessageClassName = null;
            }
        }

        private static int NormalizeVirtualKey(int vk)
        {
            if (vk == VkLShift || vk == VkRShift)
            {
                return VkShift;
            }

            if (vk == VkLControl || vk == VkRControl)
            {
                return VkControl;
            }

            if (vk == VkLMenu || vk == VkRMenu)
            {
                return VkMenu;
            }

            return vk;
        }

        private static void HandleRawInputMessage(ResidentState state, IntPtr lParam)
        {
            uint headerSize = (uint)Marshal.SizeOf(typeof(RawInputHeader));
            uint dataSize = 0;

            if (GetRawInputData(lParam, RidInput, IntPtr.Zero, ref dataSize, headerSize) != 0
                || dataSize == 0
                || dataSize > 4096)
            {
                return;
            }

            if (state.RawInputBuffer == IntPtr.Zero || state.RawInputBufferSize < dataSize)
            {
                if (state.RawInputBuffer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(state.RawInputBuffer);
                }

                state.RawInputBuffer = Marshal.AllocHGlobal((int)dataSize);
                state.RawInputBufferSize = dataSize;
            }

            uint copied = GetRawInputData(lParam, RidInput, state.RawInputBuffer, ref dataSize, headerSize);
            if (copied == uint.MaxValue || copied < headerSize + (uint)Marshal.SizeOf(typeof(RawKeyboard)))
            {
                return;
            }

            RawInputHeader header = (RawInputHeader)Marshal.PtrToStructure(state.RawInputBuffer, typeof(RawInputHeader));
            if (header.Type != RimTypeKeyboard)
            {
                return;
            }

            IntPtr kbPtr = new IntPtr(state.RawInputBuffer.ToInt64() + headerSize);
            RawKeyboard kb = (RawKeyboard)Marshal.PtrToStructure(kbPtr, typeof(RawKeyboard));

            int vk = NormalizeVirtualKey(kb.VKey);
            if (vk <= 0 || vk >= 0xFF)
            {
                // Ignore invalid keys and 0xFF keyboard overrun packets.
                return;
            }

            bool isBreak = (kb.Flags & RiKeyBreak) != 0;
            if (isBreak)
            {
                state.KeyDown[vk] = false;
                return;
            }

            // Key-down: ignore held auto-repeat events.
            if (state.KeyDown[vk])
            {
                return;
            }

            state.KeyDown[vk] = true;

            // 1. Check multi-key combos first (triggers immediately once all keys in combo are down).
            List<int[]> combos = state.KillConfig.Combos;
            for (int c = 0; c < combos.Count; c++)
            {
                int[] combo = combos[c];
                if (combo.Length < 2)
                {
                    continue;
                }

                bool containsCurrent = false;
                bool allDown = true;
                for (int k = 0; k < combo.Length; k++)
                {
                    int requiredVk = combo[k];
                    if (requiredVk == vk)
                    {
                        containsCurrent = true;
                    }

                    if (!state.KeyDown[requiredVk])
                    {
                        allDown = false;
                        break;
                    }
                }

                if (containsCurrent && allDown)
                {
                    state.LastTapVk = 0;
                    state.LastTapTicks = 0;
                    ExecuteKillSwitch(state);
                    return;
                }
            }

            // 2. Check single-key double-tap triggers within window_ms.
            if (state.KillConfig.SingleKeys.Contains(vk))
            {
                long now = Stopwatch.GetTimestamp();
                double elapsedMs = state.LastTapTicks > 0
                    ? ((now - state.LastTapTicks) * 1000.0) / Stopwatch.Frequency
                    : double.MaxValue;

                if (state.LastTapVk == vk && elapsedMs <= state.KillConfig.WindowMs)
                {
                    state.LastTapVk = 0;
                    state.LastTapTicks = 0;
                    ExecuteKillSwitch(state);
                }
                else
                {
                    state.LastTapVk = vk;
                    state.LastTapTicks = now;
                }
            }
            else
            {
                // Any non-kill key pressed down in between resets the double-tap sequence.
                state.LastTapVk = 0;
                state.LastTapTicks = 0;
            }
        }

        private static void ExecuteKillSwitch(ResidentState state)
        {
            state.TriggerSeq++;
            bool closeApp = state.KillConfig.CloseApp;
            string actionName = closeApp ? "close" : "hide";

            IntPtr frameHwnd = ResolveFrameWindowFresh(state, maxWaitMs: 0);
            if (frameHwnd != IntPtr.Zero)
            {
                state.TargetWindow = frameHwnd;
            }

            if (closeApp)
            {
                if (state.TargetPid != 0)
                {
                    TryWriteKillTrigger(state.LocalStateDir, state.TargetPid, state.TriggerSeq, actionName);
                }

                if (frameHwnd != IntPtr.Zero)
                {
                    PostMessage(frameHwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
                }
            }
            else
            {
                if (state.IsPinned)
                {
                    state.IsPinned = false;
                    UpdatePinHooks(state);
                    if (frameHwnd != IntPtr.Zero)
                    {
                        ApplyAndVerifyTopMost(frameHwnd, false, maxAttempts: 4, retryDelayMs: 20);
                    }
                }
                else if (frameHwnd != IntPtr.Zero && IsWindowTopMost(frameHwnd))
                {
                    SetWindowPos(frameHwnd, HwndNoTopMost, 0, 0, 0, 0, TopMostFlags);
                }

                // Restore caption bar if hidden so LimeBox restores cleanly later.
                RestoreTitleBarWindows(state);

                // Write atomic trigger file so WindowService's FileSystemWatcher wakes immediately
                // across AppContainer <-> FullTrust boundaries.
                if (state.TargetPid != 0)
                {
                    TryWriteKillTrigger(state.LocalStateDir, state.TargetPid, state.TriggerSeq, actionName);
                }

                if (frameHwnd != IntPtr.Zero)
                {
                    ShowWindow(frameHwnd, SwMinimize);
                }
            }
        }

        private static IntPtr ResolveFrameWindowFresh(ResidentState state, int maxWaitMs)
        {
            if (state.OverrideHwnd != IntPtr.Zero && IsWindow(state.OverrideHwnd))
            {
                return state.OverrideHwnd;
            }

            IntPtr found = maxWaitMs > 0
                ? FindTargetWindowWithRetry(state.TargetPid, maxWaitMs)
                : FindTargetWindow(state.TargetPid);
            if (found != IntPtr.Zero)
            {
                return found;
            }

            return state.TargetWindow != IntPtr.Zero && IsWindow(state.TargetWindow)
                ? state.TargetWindow
                : IntPtr.Zero;
        }

        private static void ParseArguments(
            string[] args,
            out LaunchMode mode,
            out string stateDir,
            out IntPtr overrideHwnd,
            out uint overridePid)
        {
            mode = LaunchMode.None;
            stateDir = null;
            overrideHwnd = IntPtr.Zero;
            overridePid = 0;

            if (args == null || args.Length == 0)
            {
                return;
            }

            // FullTrustProcessLauncher may prepend activation arguments before ParameterGroup values,
            // so scan from the end to match the explicit mode argument first.
            for (int i = args.Length - 1; i >= 0; i--)
            {
                string arg = args[i];
                if (string.IsNullOrEmpty(arg))
                {
                    continue;
                }

                string trimmed = arg.Trim();
                if (mode == LaunchMode.None)
                {
                    if (string.Equals(trimmed, "pin", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(trimmed, "/pin", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(trimmed, "--pin", StringComparison.OrdinalIgnoreCase))
                    {
                        mode = LaunchMode.Pin;
                        continue;
                    }

                    if (string.Equals(trimmed, "unpin", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(trimmed, "/unpin", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(trimmed, "--unpin", StringComparison.OrdinalIgnoreCase))
                    {
                        mode = LaunchMode.Unpin;
                        continue;
                    }

                    if (string.Equals(trimmed, "killsync", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(trimmed, "/killsync", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(trimmed, "--killsync", StringComparison.OrdinalIgnoreCase))
                    {
                        mode = LaunchMode.KillSync;
                        continue;
                    }

                    if (string.Equals(trimmed, "captionsync", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(trimmed, "/captionsync", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(trimmed, "--captionsync", StringComparison.OrdinalIgnoreCase))
                    {
                        mode = LaunchMode.CaptionSync;
                        continue;
                    }
                }

                const string statePrefix = "--state-dir=";
                if (trimmed.StartsWith(statePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    stateDir = trimmed.Substring(statePrefix.Length).Trim('"');
                    continue;
                }

                const string pidPrefix = "--pid=";
                if (trimmed.StartsWith(pidPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    uint parsedPid;
                    if (uint.TryParse(trimmed.Substring(pidPrefix.Length).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedPid))
                    {
                        overridePid = parsedPid;
                    }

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

        private static uint ResolveTargetPid(
            LaunchMode mode,
            uint overridePid,
            string localStateDir,
            PinCommand pinCmd)
        {
            if (overridePid != 0)
            {
                return overridePid;
            }

            if (mode == LaunchMode.KillSync)
            {
                uint fromLatest = TryReadPidFile(localStateDir, "lime_kill_latest.txt");
                if (fromLatest != 0)
                {
                    return fromLatest;
                }

                uint fromScan = FindNewestPidByPattern(localStateDir, "lime_kill_cfg_", "lime_kill_cfg_*.txt");
                if (fromScan != 0)
                {
                    return fromScan;
                }

                if (pinCmd != null && pinCmd.Pid != 0)
                {
                    return pinCmd.Pid;
                }

                return TryReadPidFile(localStateDir, "lime_caption_latest.txt");
            }

            if (mode == LaunchMode.CaptionSync)
            {
                uint fromLatest = TryReadPidFile(localStateDir, "lime_caption_latest.txt");
                if (fromLatest != 0)
                {
                    return fromLatest;
                }

                uint fromScan = FindNewestPidByPattern(localStateDir, "lime_caption_", "lime_caption_*.txt");
                if (fromScan != 0)
                {
                    return fromScan;
                }

                if (pinCmd != null && pinCmd.Pid != 0)
                {
                    return pinCmd.Pid;
                }

                return TryReadPidFile(localStateDir, "lime_kill_latest.txt");
            }

            if (pinCmd != null && pinCmd.Pid != 0)
            {
                return pinCmd.Pid;
            }

            uint killPid = TryReadPidFile(localStateDir, "lime_kill_latest.txt");
            return killPid != 0 ? killPid : TryReadPidFile(localStateDir, "lime_caption_latest.txt");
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
            string text = TryReadFileText(cmdPath);
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }

            string[] parts = text.Trim().Split('|');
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

        private static uint TryReadPidFile(string localStateDir, string fileName)
        {
            if (string.IsNullOrEmpty(localStateDir))
            {
                return 0;
            }

            string text = TryReadFileText(Path.Combine(localStateDir, fileName));
            if (string.IsNullOrEmpty(text))
            {
                return 0;
            }

            uint pid;
            return uint.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out pid)
                ? pid
                : 0;
        }

        private static uint FindNewestPidByPattern(string localStateDir, string prefix, string searchPattern)
        {
            if (string.IsNullOrEmpty(localStateDir) || !Directory.Exists(localStateDir))
            {
                return 0;
            }

            try
            {
                string[] files = Directory.GetFiles(localStateDir, searchPattern);
                if (files == null || files.Length == 0)
                {
                    return 0;
                }

                DateTime bestAliveTime = DateTime.MinValue;
                uint bestAlivePid = 0;
                DateTime bestAnyTime = DateTime.MinValue;
                uint bestAnyPid = 0;

                for (int i = 0; i < files.Length; i++)
                {
                    string file = files[i];
                    string name = Path.GetFileNameWithoutExtension(file);
                    if (string.IsNullOrEmpty(name) || !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    uint pid;
                    if (!uint.TryParse(name.Substring(prefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out pid)
                        || pid == 0)
                    {
                        continue;
                    }

                    DateTime writeTime = File.GetLastWriteTimeUtc(file);
                    if (writeTime >= bestAnyTime)
                    {
                        bestAnyTime = writeTime;
                        bestAnyPid = pid;
                    }

                    if (IsProcessAlive(pid) && writeTime >= bestAliveTime)
                    {
                        bestAliveTime = writeTime;
                        bestAlivePid = pid;
                    }
                }

                return bestAlivePid != 0 ? bestAlivePid : bestAnyPid;
            }
            catch
            {
                return 0;
            }
        }

        private static KillConfig TryReadKillConfig(string localStateDir, uint pid)
        {
            if (string.IsNullOrEmpty(localStateDir) || pid == 0)
            {
                return null;
            }

            string cfgPath = Path.Combine(
                localStateDir,
                "lime_kill_cfg_" + pid.ToString(CultureInfo.InvariantCulture) + ".txt");
            string text = TryReadFileText(cfgPath);
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }

            KillConfig cfg = new KillConfig();
            cfg.Pid = pid;

            string[] lines = text.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                int eq = line.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                string key = line.Substring(0, eq).Trim();
                string val = line.Substring(eq + 1).Trim();

                if (string.Equals(key, "pid", StringComparison.OrdinalIgnoreCase))
                {
                    uint parsedPid;
                    if (uint.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedPid) && parsedPid != 0)
                    {
                        cfg.Pid = parsedPid;
                    }
                }
                else if (string.Equals(key, "seq", StringComparison.OrdinalIgnoreCase))
                {
                    int parsedSeq;
                    if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedSeq))
                    {
                        cfg.Sequence = parsedSeq;
                    }
                }
                else if (string.Equals(key, "enabled", StringComparison.OrdinalIgnoreCase))
                {
                    cfg.Enabled = string.Equals(val, "1", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);
                }
                else if (string.Equals(key, "action", StringComparison.OrdinalIgnoreCase))
                {
                    cfg.CloseApp = string.Equals(val, "close", StringComparison.OrdinalIgnoreCase);
                }
                else if (string.Equals(key, "window_ms", StringComparison.OrdinalIgnoreCase))
                {
                    int parsedWindow;
                    if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedWindow)
                        && parsedWindow >= 100
                        && parsedWindow <= 2000)
                    {
                        cfg.WindowMs = parsedWindow;
                    }
                }
                else if (string.Equals(key, "keys", StringComparison.OrdinalIgnoreCase))
                {
                    ParseKillTriggerSpecs(val, cfg);
                }
            }

            return cfg;
        }

        private static void ParseKillTriggerSpecs(string csv, KillConfig cfg)
        {
            if (string.IsNullOrEmpty(csv))
            {
                return;
            }

            string[] tokens = csv.Split(',');
            for (int i = 0; i < tokens.Length; i++)
            {
                string spec = tokens[i].Trim();
                if (string.IsNullOrEmpty(spec))
                {
                    continue;
                }

                if (spec.IndexOf('+') >= 0)
                {
                    string[] parts = spec.Split('+');
                    List<int> comboKeys = new List<int>(parts.Length);
                    for (int p = 0; p < parts.Length; p++)
                    {
                        int vk;
                        if (int.TryParse(parts[p].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out vk))
                        {
                            vk = NormalizeVirtualKey(vk);
                            if (vk > 0 && vk < 0xFF && !comboKeys.Contains(vk))
                            {
                                comboKeys.Add(vk);
                            }
                        }
                    }

                    if (comboKeys.Count >= 2)
                    {
                        cfg.Combos.Add(comboKeys.ToArray());
                    }
                    else if (comboKeys.Count == 1)
                    {
                        cfg.SingleKeys.Add(comboKeys[0]);
                    }
                }
                else
                {
                    int vk;
                    if (int.TryParse(spec, NumberStyles.Integer, CultureInfo.InvariantCulture, out vk))
                    {
                        vk = NormalizeVirtualKey(vk);
                        if (vk > 0 && vk < 0xFF)
                        {
                            cfg.SingleKeys.Add(vk);
                        }
                    }
                }
            }
        }

        private static CaptionConfig TryReadCaptionConfig(string localStateDir, uint pid)
        {
            if (string.IsNullOrEmpty(localStateDir) || pid == 0)
            {
                return null;
            }

            string captionPath = Path.Combine(
                localStateDir,
                "lime_caption_" + pid.ToString(CultureInfo.InvariantCulture) + ".txt");
            string text = TryReadFileText(captionPath);
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }

            CaptionConfig cfg = new CaptionConfig();
            string[] lines = text.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                int eq = line.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                string key = line.Substring(0, eq).Trim();
                string val = line.Substring(eq + 1).Trim();

                if (string.Equals(key, "seq", StringComparison.OrdinalIgnoreCase))
                {
                    int parsedSeq;
                    if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedSeq))
                    {
                        cfg.Sequence = parsedSeq;
                    }
                }
                else if (string.Equals(key, "feature_enabled", StringComparison.OrdinalIgnoreCase))
                {
                    cfg.FeatureEnabled = string.Equals(val, "1", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);
                }
                else if (string.Equals(key, "visible", StringComparison.OrdinalIgnoreCase))
                {
                    cfg.Visible = string.Equals(val, "1", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);
                }
            }

            return cfg;
        }

        private static void TryWriteKillTrigger(
            string localStateDir,
            uint pid,
            int sequence,
            string actionName)
        {
            if (string.IsNullOrEmpty(localStateDir) || pid == 0 || sequence <= 0)
            {
                return;
            }

            string trigPath = Path.Combine(
                localStateDir,
                "lime_kill_trig_" + pid.ToString(CultureInfo.InvariantCulture) + ".txt");
            string tempPath = trigPath + "." + sequence.ToString(CultureInfo.InvariantCulture) + ".tmp";
            string payload = "seq=" + sequence.ToString(CultureInfo.InvariantCulture) + "\naction=" + actionName + "\n";
            TryWriteFileAtomically(trigPath, tempPath, payload);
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
            TryWriteFileAtomically(ackPath, tempPath, payload);
        }

        private static string TryReadFileText(string path)
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (!File.Exists(path))
                    {
                        return null;
                    }

                    using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (StreamReader reader = new StreamReader(fs, Encoding.UTF8))
                    {
                        return reader.ReadToEnd();
                    }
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

        private static void TryWriteFileAtomically(string targetPath, string tempPath, string payload)
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    File.WriteAllText(tempPath, payload, Encoding.UTF8);
                    File.Copy(tempPath, targetPath, true);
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

        private static void SignalNamedEvent(string eventName)
        {
            try
            {
                EventWaitHandle existing = EventWaitHandle.OpenExisting(eventName);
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

        private static bool IsProcessAlive(uint pid)
        {
            if (pid == 0)
            {
                return false;
            }

            IntPtr handle = OpenProcess(ProcessSynchronize, false, pid);
            if (handle == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                return WaitForSingleObject(handle, 0) == WaitTimeout;
            }
            finally
            {
                CloseHandle(handle);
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
