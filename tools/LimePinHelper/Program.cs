using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace LimePinHelper
{
    /// <summary>
    /// Full-trust Win32 helper launched by the UWP app via <c>FullTrustProcessLauncher</c>
    /// to toggle <c>HWND_TOPMOST</c> on the active LimeBox <c>ApplicationFrameWindow</c>
    /// without resizing or moving the window.
    /// </summary>
    internal static class Program
    {
        private const string FrameWindowClass = "ApplicationFrameWindow";
        private const string CoreWindowClass = "Windows.UI.Core.CoreWindow";

        private const uint GaRoot = 2;
        private const uint ProcessQueryLimitedInformation = 0x1000;
        private const int DwmwaCloaked = 14;

        private const uint SwpNoSize = 0x0001;
        private const uint SwpNoMove = 0x0002;
        private const uint SwpNoActivate = 0x0010;

        private static readonly IntPtr HwndTopMost = new IntPtr(-1);
        private static readonly IntPtr HwndNoTopMost = new IntPtr(-2);

        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr hwnd);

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
                bool? shouldPin = ParsePinArgument(args);
                if (!shouldPin.HasValue)
                {
                    return 1;
                }

                IntPtr targetWindow = FindTargetWindow();
                if (targetWindow == IntPtr.Zero)
                {
                    return 2;
                }

                IntPtr insertAfter = shouldPin.Value ? HwndTopMost : HwndNoTopMost;
                bool ok = SetWindowPos(
                    targetWindow,
                    insertAfter,
                    0,
                    0,
                    0,
                    0,
                    SwpNoMove | SwpNoSize | SwpNoActivate);

                return ok ? 0 : 3;
            }
            catch
            {
                return 4;
            }
        }

        private static bool? ParsePinArgument(string[] args)
        {
            if (args == null || args.Length == 0)
            {
                return null;
            }

            // FullTrustProcessLauncher prepends internal activation arguments before ParameterGroup values,
            // so scan from the end to match the explicit action argument first.
            for (int i = args.Length - 1; i >= 0; i--)
            {
                string arg = args[i];
                if (string.IsNullOrEmpty(arg))
                {
                    continue;
                }

                string trimmed = arg.Trim();
                if (string.Equals(trimmed, "pin", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(trimmed, "/pin", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(trimmed, "--pin", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (string.Equals(trimmed, "unpin", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(trimmed, "/unpin", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(trimmed, "--unpin", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return null;
        }

        private static IntPtr FindTargetWindow()
        {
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
