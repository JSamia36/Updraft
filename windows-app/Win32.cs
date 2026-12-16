using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace FreefallWindows
{
    public sealed class DisplayInfo
    {
        public int Id;
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public double Scale = 1.0;
        public bool IsMain;
        public string DeviceName = "";
    }

    public sealed class DisplayAppSummary
    {
        public int Id;
        public string PositionTag = "";
        public string Label = "";
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public bool IsMain;
        public List<string> Apps = new List<string>();
    }

    public sealed class AppWindowInfo
    {
        public int Pid;
        public string ProcessName = "";
        public string Title = "";
        public IntPtr Hwnd;
        public Rectangle Bounds;
        public long ProcessStartTicks;
        public bool IsClickThrough;
    }

    public static class Win32
    {
        // Matches src/freefall/_win32.py OUR_TAG = 0x46524545 ("FREE")
        public static readonly UIntPtr OUR_TAG = new UIntPtr(0x46524545U);

        public const int GWL_EXSTYLE = -20;
        public const int WS_EX_TRANSPARENT = 0x00000020;
        public const int WS_EX_TOOLWINDOW = 0x00000080;
        public const int WS_EX_TOPMOST = 0x00000008;
        public const int WS_EX_LAYERED = 0x00080000;
        public const int WS_EX_NOACTIVATE = 0x08000000;

        public const uint WDA_NONE = 0x00000000;
        public const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

        public const uint PW_CLIENTONLY = 0x00000001;
        public const uint PW_RENDERFULLCONTENT = 0x00000002;

        public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        public const int DWMWA_CLOAKED = 14;
        public const int DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19;
        public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        public const int DWMWA_BORDER_COLOR = 34;
        public const int DWMWA_CAPTION_COLOR = 35;
        public const int DWMWA_TEXT_COLOR = 36;
        public const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
        public const int DWMWCP_ROUND = 2;
        public const int DWMSBT_AUTO = 0;
        public const int DWMSBT_NONE = 1;
        public const int DWMSBT_MAINWINDOW = 2;
        public const int DWMSBT_TRANSIENTWINDOW = 3;
        public const int DWMSBT_TABBEDWINDOW = 4;

        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_NOACTIVATE = 0x0010;
        public const uint SWP_FRAMECHANGED = 0x0020;

        public const int EM_SETCUEBANNER = 0x1501;
        public const int MDT_EFFECTIVE_DPI = 0;

        public const byte AC_SRC_OVER = 0x00;
        public const byte AC_SRC_ALPHA = 0x01;
        public const int ULW_ALPHA = 0x00000002;

        public const int WH_KEYBOARD_LL = 13;
        public const int WH_MOUSE_LL = 14;

        public const int WM_ACTIVATE = 0x0006;
        public const int WA_INACTIVE = 0;

        public const int WM_KEYDOWN = 0x0100;
        public const int WM_KEYUP = 0x0101;
        public const int WM_SYSKEYDOWN = 0x0104;
        public const int WM_SYSKEYUP = 0x0105;

        public const int WM_MOUSEMOVE = 0x0200;
        public const int WM_LBUTTONDOWN = 0x0201;
        public const int WM_RBUTTONDOWN = 0x0204;
        public const int WM_MBUTTONDOWN = 0x0207;
        public const int WM_MOUSEWHEEL = 0x020A;
        public const int WM_MOUSEHWHEEL = 0x020E;

        public const uint LLKHF_INJECTED = 0x00000010;
        public const uint LLMHF_INJECTED = 0x00000001;
        public const uint GA_ROOT = 2;

        public const int VK_TAB = 0x09;
        public const int VK_RETURN = 0x0D;
        public const int VK_CAPITAL = 0x14;
        public const int VK_ESCAPE = 0x1B;
        public const int VK_SPACE = 0x20;
        public const int VK_CONTROL = 0x11;
        public const int VK_LCONTROL = 0xA2;
        public const int VK_RCONTROL = 0xA3;
        public const int VK_SHIFT = 0x10;
        public const int VK_LSHIFT = 0xA0;
        public const int VK_RSHIFT = 0xA1;
        public const int VK_LMENU = 0xA4;
        public const int VK_D = 0x44;
        public const int VK_Z = 0x5A;

        public const int INPUT_MOUSE = 0;
        public const int INPUT_KEYBOARD = 1;

        public const uint MOUSEEVENTF_MOVE = 0x0001;
        public const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        public const uint MOUSEEVENTF_LEFTUP = 0x0004;
        public const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        public const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        public const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
        public const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
        public const uint MOUSEEVENTF_WHEEL = 0x0800;
        public const uint MOUSEEVENTF_HWHEEL = 0x1000;
        public const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
        public const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

        public const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        public const uint KEYEVENTF_KEYUP = 0x0002;
        public const uint KEYEVENTF_UNICODE = 0x0004;

        public const int WHEEL_DELTA = 120;

        public const int SM_XVIRTUALSCREEN = 76;
        public const int SM_YVIRTUALSCREEN = 77;
        public const int SM_CXVIRTUALSCREEN = 78;
        public const int SM_CYVIRTUALSCREEN = 79;
        public const int SM_CMONITORS = 80;
        public const int SM_REMOTESESSION = 0x1000;
        public const int SM_REMOTECONTROL = 0x2001;

        private const uint TH32CS_SNAPPROCESS = 0x00000002;
        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        private static readonly HashSet<string> RemoteDesktopProcessNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "SRServer",
            "SRFeature",
            "SplashtopStreamer",
            "parsecd",
            "AnyDesk",
            "TeamViewer",
            "TeamViewer_Service",
            "rustdesk",
            "remoting_host",
            "tvnserver",
            "winvnc",
            "vncserver",
            "sunshine",
            "ScreenConnect.WindowsClient",
            "LogMeIn",
            "nxnode",
            "g2mcomm",
            "MeshAgent"
        };

        private static readonly object _remoteDetectLock = new object();
        private static readonly Stopwatch _remoteDetectClock = Stopwatch.StartNew();
        private static long _remoteDetectCheckedMs = -10000;
        private static bool _remoteDetectCachedValue = false;
        private const long RemoteDetectCacheMs = 3000;

        private static readonly object _displayCacheLock = new object();
        private static List<DisplayInfo> _cachedDisplays;
        private static int _cachedMonitorCount = -1;
        private static int _cachedVirtualW = -1;
        private static int _cachedVirtualH = -1;

        static Win32()
        {
            try
            {
                Microsoft.Win32.SystemEvents.DisplaySettingsChanged += delegate { InvalidateDisplayCache(); };
            }
            catch { }
        }

        public static void InvalidateDisplayCache()
        {
            lock (_displayCacheLock)
            {
                _cachedDisplays = null;
                _cachedMonitorCount = -1;
                _cachedVirtualW = -1;
                _cachedVirtualH = -1;
            }
        }

        public const int MONITORINFOF_PRIMARY = 1;
        public const uint MONITOR_DEFAULTTONEAREST = 2;
        public const int ASFW_ANY = -1;
        public const int SW_SHOW = 5;
        public const int SW_RESTORE = 9;

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SIZE
        {
            public int cx;
            public int cy;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct MONITORINFOEX
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public int dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szDevice;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public UIntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MSLLHOOKSTRUCT
        {
            public POINT pt;
            public uint mouseData;
            public uint flags;
            public uint time;
            public UIntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public UIntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public UIntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        [StructLayout(LayoutKind.Explicit)]
        public struct INPUTUNION
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct INPUT
        {
            public int type;
            public INPUTUNION u;
        }

        public delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);
        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        public delegate IntPtr LowLevelProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct FILETIME
        {
            public uint dwLowDateTime;
            public uint dwHighDateTime;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROCESSENTRY32
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [DllImport("user32.dll")]
        public static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UpdateLayeredWindow(
            IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
            IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

        [DllImport("user32.dll")]
        public static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateCompatibleDC(IntPtr hDC);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        public static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteObject(IntPtr hObject);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll")]
        public static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetCursorPos(int X, int Y);

        [DllImport("user32.dll")]
        public static extern IntPtr WindowFromPoint(POINT point);

        [DllImport("user32.dll")]
        public static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        [DllImport("user32.dll")]
        public static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int attrValue, int attrSize);

        [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
        private static extern int DwmGetWindowAttributeRect(IntPtr hwnd, int attr, out RECT attrValue, int attrSize);

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr hwnd, string pszSubAppName, string pszSubIdList);

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        public static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(IntPtr hProcess, out FILETIME lpCreationTime, out FILETIME lpExitTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        public static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern short VkKeyScanW(char ch);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern short VkKeyScanExW(char ch, IntPtr dwhkl);

        [DllImport("user32.dll")]
        public static extern IntPtr GetKeyboardLayout(uint idThread);

        [DllImport("user32.dll")]
        public static extern short GetKeyState(int nVirtKey);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookExW(int idHook, LowLevelProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("user32.dll")]
        public static extern bool AllowSetForegroundWindow(int dwProcessId);

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        public static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
        public static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr GetModuleHandleW(string lpModuleName);

        [DllImport("user32.dll")]
        public static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        public static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "SendMessageW", CharSet = CharSet.Unicode)]
        public static extern IntPtr SendMessageString(IntPtr hWnd, int Msg, IntPtr wParam, string lParam);

        public static void EnsureDpiAware()
        {
            try
            {
                if (!SetProcessDpiAwarenessContext(new IntPtr(-4)))
                {
                    SetProcessDPIAware();
                }
            }
            catch
            {
                try { SetProcessDPIAware(); } catch { }
            }
        }

        private static int ColorToColorRef(Color c)
        {
            return (c.B << 16) | (c.G << 8) | c.R;
        }

        public static bool IsWindowsLightTheme()
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false))
                {
                    if (key == null) return false;
                    object val = key.GetValue("AppsUseLightTheme");
                    if (val == null) return false;
                    if (val is int) return ((int)val) != 0;
                    int parsed;
                    if (int.TryParse(Convert.ToString(val), out parsed)) return parsed != 0;
                }
            }
            catch { }
            return false;
        }

        public static void ApplyBackdropAndTheme(IntPtr hwnd, bool isLightMode, bool enableAcrylic, Color? borderColor = null)
        {
            if (hwnd == IntPtr.Zero) return;

            try
            {
                int pref = DWMWCP_ROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, Marshal.SizeOf(typeof(int)));
            }
            catch { }

            try
            {
                int useDark = isLightMode ? 0 : 1;
                int hr = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, Marshal.SizeOf(typeof(int)));
                if (hr != 0)
                {
                    DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref useDark, Marshal.SizeOf(typeof(int)));
                }
            }
            catch { }

            if (borderColor.HasValue)
            {
                try
                {
                    int colorRef = ColorToColorRef(borderColor.Value);
                    DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref colorRef, Marshal.SizeOf(typeof(int)));
                }
                catch { }
            }

            try
            {
                int backdrop = enableAcrylic ? DWMSBT_TRANSIENTWINDOW : DWMSBT_NONE;
                DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, Marshal.SizeOf(typeof(int)));
            }
            catch { }

            try
            {
                SetWindowPos(
                    hwnd,
                    IntPtr.Zero,
                    0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            }
            catch { }
        }

        public static void ApplyRoundedDarkChrome(IntPtr hwnd, bool darkTitleBar = false, Color? borderColor = null)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                int pref = DWMWCP_ROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, Marshal.SizeOf(typeof(int)));
            }
            catch { }

            if (darkTitleBar)
            {
                try
                {
                    int useDark = 1;
                    int hr = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, Marshal.SizeOf(typeof(int)));
                    if (hr != 0)
                    {
                        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref useDark, Marshal.SizeOf(typeof(int)));
                    }
                }
                catch { }

                try
                {
                    int captionRef = ColorToColorRef(FreefallTheme.Surface);
                    DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref captionRef, Marshal.SizeOf(typeof(int)));
                }
                catch { }

                try
                {
                    int textRef = ColorToColorRef(FreefallTheme.Ink);
                    DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR, ref textRef, Marshal.SizeOf(typeof(int)));
                }
                catch { }
            }

            if (borderColor.HasValue)
            {
                try
                {
                    int colorRef = ColorToColorRef(borderColor.Value);
                    DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref colorRef, Marshal.SizeOf(typeof(int)));
                }
                catch { }
            }

            if (darkTitleBar || borderColor.HasValue)
            {
                try
                {
                    SetWindowPos(
                        hwnd,
                        IntPtr.Zero,
                        0, 0, 0, 0,
                        SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
                }
                catch { }
            }
        }

        public static void ApplyDarkScrollbar(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            try { SetWindowTheme(hwnd, "DarkMode_Explorer", null); } catch { }
        }

        public static void SetCueBanner(IntPtr hwnd, string placeholder)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                SendMessageString(hwnd, EM_SETCUEBANNER, new IntPtr(1), placeholder ?? "");
            }
            catch { }
        }

        private static bool IsTruthyEnvVar(string name)
        {
            try
            {
                string v = Environment.GetEnvironmentVariable(name);
                if (string.IsNullOrWhiteSpace(v)) return false;
                v = v.Trim();
                return v == "1" ||
                       string.Equals(v, "true", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(v, "yes", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(v, "on", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static bool HasActiveRemoteDesktopProcess()
        {
            IntPtr snap = IntPtr.Zero;
            try
            {
                snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
                if (snap == IntPtr.Zero || snap == INVALID_HANDLE_VALUE) return false;
                var entry = new PROCESSENTRY32();
                entry.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32));
                if (!Process32FirstW(snap, ref entry)) return false;
                do
                {
                    string exe = entry.szExeFile;
                    if (!string.IsNullOrEmpty(exe))
                    {
                        string name = exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                            ? exe.Substring(0, exe.Length - 4)
                            : exe;
                        if (RemoteDesktopProcessNames.Contains(name))
                        {
                            return true;
                        }
                    }
                } while (Process32NextW(snap, ref entry));
            }
            catch { }
            finally
            {
                if (snap != IntPtr.Zero && snap != INVALID_HANDLE_VALUE)
                {
                    try { CloseHandle(snap); } catch { }
                }
            }
            return false;
        }

        /// <summary>
        /// Returns true when a remote desktop / screen-casting session or streamer is active
        /// (RDP, Splashtop, Parsec, AnyDesk, TeamViewer, RustDesk, VNC, ScreenConnect, etc.),
        /// or when UPDRAFT_VISIBLE=1 / FREEFALL_VISIBLE=1 is set. Cached for ~3 seconds.
        /// </summary>
        public static bool IsRemoteDesktopOrScreenCastActive()
        {
            if (IsTruthyEnvVar("UPDRAFT_VISIBLE") || IsTruthyEnvVar("FREEFALL_VISIBLE"))
            {
                return true;
            }

            long nowMs = _remoteDetectClock.ElapsedMilliseconds;
            lock (_remoteDetectLock)
            {
                if (_remoteDetectCheckedMs >= 0 && (nowMs - _remoteDetectCheckedMs) < RemoteDetectCacheMs)
                {
                    return _remoteDetectCachedValue;
                }
            }

            bool active = false;
            try
            {
                if (GetSystemMetrics(SM_REMOTESESSION) != 0 || GetSystemMetrics(SM_REMOTECONTROL) != 0)
                {
                    active = true;
                }
            }
            catch { }

            if (!active)
            {
                active = HasActiveRemoteDesktopProcess();
            }

            lock (_remoteDetectLock)
            {
                _remoteDetectCachedValue = active;
                _remoteDetectCheckedMs = nowMs;
            }
            return active;
        }

        public static void SetCaptureVisibility(IntPtr hwnd, bool visibleToCapture)
        {
            if (hwnd == IntPtr.Zero) return;
            bool effectiveVisible = visibleToCapture || IsRemoteDesktopOrScreenCastActive();
            try { SetWindowDisplayAffinity(hwnd, effectiveVisible ? WDA_NONE : WDA_EXCLUDEFROMCAPTURE); } catch { }
        }

        public static void ExcludeFromCapture(IntPtr hwnd)
        {
            SetCaptureVisibility(hwnd, false);
        }

        public static void SetClickThrough(IntPtr hwnd, bool clickThrough)
        {
            if (hwnd == IntPtr.Zero) return;
            int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            if (clickThrough) ex |= WS_EX_TRANSPARENT;
            else ex &= ~WS_EX_TRANSPARENT;
            SetWindowLong(hwnd, GWL_EXSTYLE, ex);
        }

        public static Point CursorPosition()
        {
            POINT pt;
            if (GetCursorPos(out pt)) return new Point(pt.X, pt.Y);
            return Point.Empty;
        }

        public static Rectangle VirtualScreenBounds()
        {
            return new Rectangle(
                GetSystemMetrics(SM_XVIRTUALSCREEN),
                GetSystemMetrics(SM_YVIRTUALSCREEN),
                Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN)),
                Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN))
            );
        }

        public static double GetMonitorScale(IntPtr hMonitor)
        {
            if (hMonitor == IntPtr.Zero) return 1.0;
            try
            {
                uint dpiX, dpiY;
                if (GetDpiForMonitor(hMonitor, MDT_EFFECTIVE_DPI, out dpiX, out dpiY) == 0 && dpiX >= 48)
                {
                    return Math.Round(dpiX / 96.0, 3);
                }
            }
            catch { }
            return 1.0;
        }

        public static List<DisplayInfo> ListDisplays()
        {
            int monCount = GetSystemMetrics(SM_CMONITORS);
            int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
            int vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
            lock (_displayCacheLock)
            {
                if (_cachedDisplays != null &&
                    _cachedMonitorCount == monCount &&
                    _cachedVirtualW == vw &&
                    _cachedVirtualH == vh)
                {
                    return new List<DisplayInfo>(_cachedDisplays);
                }
            }

            var found = new List<DisplayInfo>();
            MonitorEnumProc cb = delegate(IntPtr hMon, IntPtr hdc, ref RECT r, IntPtr data)
            {
                var info = new MONITORINFOEX();
                info.cbSize = Marshal.SizeOf(typeof(MONITORINFOEX));
                if (GetMonitorInfo(hMon, ref info))
                {
                    int num = found.Count + 1;
                    string dev = info.szDevice ?? "";
                    int digitsStart = dev.Length;
                    while (digitsStart > 0 && char.IsDigit(dev[digitsStart - 1])) digitsStart--;
                    int parsed;
                    if (digitsStart < dev.Length && int.TryParse(dev.Substring(digitsStart), out parsed))
                    {
                        num = parsed;
                    }
                    found.Add(new DisplayInfo
                    {
                        Id = num,
                        X = info.rcMonitor.Left,
                        Y = info.rcMonitor.Top,
                        Width = info.rcMonitor.Right - info.rcMonitor.Left,
                        Height = info.rcMonitor.Bottom - info.rcMonitor.Top,
                        Scale = GetMonitorScale(hMon),
                        IsMain = (info.dwFlags & MONITORINFOF_PRIMARY) != 0,
                        DeviceName = dev
                    });
                }
                return true;
            };
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, cb, IntPtr.Zero);
            found.Sort((a, b) =>
            {
                if (a.IsMain != b.IsMain) return a.IsMain ? -1 : 1;
                if (a.X != b.X) return a.X.CompareTo(b.X);
                return a.Y.CompareTo(b.Y);
            });

            lock (_displayCacheLock)
            {
                _cachedDisplays = new List<DisplayInfo>(found);
                _cachedMonitorCount = monCount;
                _cachedVirtualW = vw;
                _cachedVirtualH = vh;
            }
            return found;
        }

        public static bool IsWindowCloaked(IntPtr hwnd)
        {
            try
            {
                int cloaked = 0;
                int hr = DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out cloaked, Marshal.SizeOf(typeof(int)));
                return hr == 0 && cloaked != 0;
            }
            catch { return false; }
        }

        public static Rectangle GetWindowBounds(IntPtr hwnd)
        {
            RECT r;
            try
            {
                if (DwmGetWindowAttributeRect(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out r, Marshal.SizeOf(typeof(RECT))) == 0)
                {
                    int dw = r.Right - r.Left;
                    int dh = r.Bottom - r.Top;
                    if (dw > 0 && dh > 0) return new Rectangle(r.Left, r.Top, dw, dh);
                }
            }
            catch { }
            if (GetWindowRect(hwnd, out r))
            {
                return new Rectangle(r.Left, r.Top, Math.Max(0, r.Right - r.Left), Math.Max(0, r.Bottom - r.Top));
            }
            return Rectangle.Empty;
        }

        private static readonly int OwnPid = Process.GetCurrentProcess().Id;

        /// <summary>
        /// Fast O(1) native process stem lookup via OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)
        /// + QueryFullProcessImageNameW (avoids Process.GetProcessById's full NT process table scan).
        /// </summary>
        public static string GetProcessNameFast(int pid)
        {
            if (pid <= 0) return "";
            IntPtr hProc = IntPtr.Zero;
            try
            {
                // PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
                hProc = OpenProcess(0x1000, false, pid);
                if (hProc == IntPtr.Zero) return "";
                uint size = 512;
                var sb = new StringBuilder((int)size);
                if (!QueryFullProcessImageNameW(hProc, 0, sb, ref size) || size == 0)
                {
                    return "";
                }
                string fullPath = sb.ToString(0, (int)Math.Min(size, (uint)sb.Length));
                string stem = Path.GetFileNameWithoutExtension(fullPath);
                return (stem ?? "").Trim();
            }
            catch { return ""; }
            finally
            {
                if (hProc != IntPtr.Zero) { try { CloseHandle(hProc); } catch { } }
            }
        }

        public static long GetProcessStartTicks(int pid)
        {
            if (pid <= 0) return 0;
            IntPtr hProc = IntPtr.Zero;
            try
            {
                // PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
                hProc = OpenProcess(0x1000, false, pid);
                if (hProc != IntPtr.Zero)
                {
                    FILETIME c, e, k, u;
                    if (GetProcessTimes(hProc, out c, out e, out k, out u))
                    {
                        return ((long)c.dwHighDateTime << 32) | c.dwLowDateTime;
                    }
                }
            }
            catch { }
            finally
            {
                if (hProc != IntPtr.Zero) { try { CloseHandle(hProc); } catch { } }
            }
            return 0;
        }

        public static List<AppWindowInfo> ListVisibleAppWindows()
        {
            return ListTopLevelWindowsZOrder(false, true);
        }

        public static List<AppWindowInfo> ListTopLevelWindowsZOrder(bool includeOwnProcess, bool appPickerFilter)
        {
            var result = new List<AppWindowInfo>();
            int ownPid = OwnPid;
            var procNameCache = new Dictionary<int, string>();
            var procStartCache = new Dictionary<int, long>();
            var titleBuf = new StringBuilder(256);
            var classBuf = new StringBuilder(128);

            EnumWindowsProc cb = delegate(IntPtr hwnd, IntPtr lParam)
            {
                try
                {
                    if (!IsWindowVisible(hwnd)) return true;
                    if (IsIconic(hwnd)) return true;
                    if (IsWindowCloaked(hwnd)) return true;

                    Rectangle bounds = GetWindowBounds(hwnd);
                    if (bounds.Width < 8 || bounds.Height < 8) return true;

                    classBuf.Length = 0;
                    GetClassNameW(hwnd, classBuf, classBuf.Capacity);
                    string cls = classBuf.ToString();
                    if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd")
                    {
                        return true;
                    }

                    uint upid;
                    GetWindowThreadProcessId(hwnd, out upid);
                    if (upid == 0) return true;
                    int pid = (int)upid;
                    if (!includeOwnProcess && pid == ownPid) return true;

                    int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
                    bool clickThrough = (ex & WS_EX_TRANSPARENT) != 0 && (ex & WS_EX_LAYERED) != 0;

                    titleBuf.Length = 0;
                    GetWindowTextW(hwnd, titleBuf, titleBuf.Capacity);
                    string title = titleBuf.ToString().Trim();

                    if (appPickerFilter)
                    {
                        if ((ex & WS_EX_TOOLWINDOW) != 0) return true;
                        if (string.IsNullOrEmpty(title)) return true;
                        if (cls == "ApplicationFrameWindow" && title == "Program Manager") return true;
                    }

                    string pname;
                    if (!procNameCache.TryGetValue(pid, out pname))
                    {
                        pname = GetProcessNameFast(pid);
                        procNameCache[pid] = pname;
                    }

                    long startTicks;
                    if (!procStartCache.TryGetValue(pid, out startTicks))
                    {
                        startTicks = GetProcessStartTicks(pid);
                        procStartCache[pid] = startTicks;
                    }

                    result.Add(new AppWindowInfo
                    {
                        Pid = pid,
                        ProcessName = pname,
                        Title = title,
                        Hwnd = hwnd,
                        Bounds = bounds,
                        ProcessStartTicks = startTicks,
                        IsClickThrough = clickThrough
                    });
                }
                catch { }
                return true;
            };

            EnumWindows(cb, IntPtr.Zero);
            return result;
        }

        public static bool ForegroundWindowInfo(out int pid, out string processName)
        {
            pid = 0;
            processName = null;
            try
            {
                IntPtr hwnd = GetForegroundWindow();
                if (hwnd == IntPtr.Zero) return false;
                uint upid;
                GetWindowThreadProcessId(hwnd, out upid);
                if (upid == 0) return false;
                pid = (int)upid;
                string name = GetProcessNameFast(pid);
                if (string.IsNullOrEmpty(name)) return false;
                processName = name;
                return true;
            }
            catch { return false; }
        }

        public static string ForegroundAppName()
        {
            int pid;
            string name;
            return ForegroundWindowInfo(out pid, out name) ? name : null;
        }

        public static int DisplayIdForWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return 0;
            try
            {
                var displays = ListDisplays();
                Rectangle bounds = GetWindowBounds(hwnd);
                if (bounds.Width > 0 && bounds.Height > 0)
                {
                    int cx = bounds.X + (bounds.Width / 2);
                    int cy = bounds.Y + (bounds.Height / 2);
                    for (int i = 0; i < displays.Count; i++)
                    {
                        var d = displays[i];
                        if (cx >= d.X && cx < d.X + d.Width && cy >= d.Y && cy < d.Y + d.Height)
                        {
                            return d.Id;
                        }
                    }
                    int bestId = 0;
                    long bestArea = 0;
                    for (int i = 0; i < displays.Count; i++)
                    {
                        var d = displays[i];
                        var inter = Rectangle.Intersect(bounds, new Rectangle(d.X, d.Y, d.Width, d.Height));
                        long area = (long)Math.Max(0, inter.Width) * Math.Max(0, inter.Height);
                        if (area > bestArea)
                        {
                            bestArea = area;
                            bestId = d.Id;
                        }
                    }
                    if (bestId > 0) return bestId;
                }

                // Fallback for minimized/iconic or animating windows via MonitorFromWindow.
                IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                if (hMon != IntPtr.Zero)
                {
                    var mi = new MONITORINFOEX();
                    mi.cbSize = Marshal.SizeOf(typeof(MONITORINFOEX));
                    if (GetMonitorInfo(hMon, ref mi))
                    {
                        for (int i = 0; i < displays.Count; i++)
                        {
                            if (string.Equals(displays[i].DeviceName, mi.szDevice, StringComparison.OrdinalIgnoreCase))
                            {
                                return displays[i].Id;
                            }
                        }
                    }
                }
                return displays.Count > 0 ? displays[0].Id : 0;
            }
            catch { return 0; }
        }

        private static readonly object _extHwndLock = new object();
        private static IntPtr _lastExternalHwnd = IntPtr.Zero;

        public static IntPtr LastExternalHwnd
        {
            get
            {
                lock (_extHwndLock) { return _lastExternalHwnd; }
            }
            set
            {
                lock (_extHwndLock) { _lastExternalHwnd = value; }
            }
        }

        public static IntPtr GetRootWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return IntPtr.Zero;
            try
            {
                IntPtr root = GetAncestor(hwnd, GA_ROOT);
                return root != IntPtr.Zero ? root : hwnd;
            }
            catch { return hwnd; }
        }

        public static IntPtr GetRootWindowAtPoint(Point pt)
        {
            try
            {
                IntPtr hwnd = WindowFromPoint(new POINT { X = pt.X, Y = pt.Y });
                return GetRootWindow(hwnd);
            }
            catch { return IntPtr.Zero; }
        }

        public static bool IsUsableExternalWindow(IntPtr hwnd, int ownPid)
        {
            if (hwnd == IntPtr.Zero) return false;
            try
            {
                IntPtr root = GetRootWindow(hwnd);
                if (root == IntPtr.Zero || !IsWindow(root) || !IsWindowVisible(root) || IsWindowCloaked(root))
                {
                    return false;
                }
                uint upid;
                GetWindowThreadProcessId(root, out upid);
                if (upid == 0 || (int)upid == ownPid) return false;

                var classBuf = new StringBuilder(128);
                GetClassNameW(root, classBuf, classBuf.Capacity);
                string cls = classBuf.ToString();
                if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd")
                {
                    return false;
                }
                return true;
            }
            catch { return false; }
        }

        public static IntPtr RecordExternalWindow(IntPtr hwnd, int ownPid)
        {
            if (hwnd == IntPtr.Zero) return IntPtr.Zero;
            try
            {
                IntPtr root = GetRootWindow(hwnd);
                if (!IsUsableExternalWindow(root, ownPid)) return IntPtr.Zero;
                lock (_extHwndLock)
                {
                    _lastExternalHwnd = root;
                }
                return root;
            }
            catch { return IntPtr.Zero; }
        }

        public static IntPtr RecordForegroundExternalWindow(int ownPid)
        {
            try
            {
                return RecordExternalWindow(GetForegroundWindow(), ownPid);
            }
            catch { return IntPtr.Zero; }
        }

        public static IntPtr GetValidExternalHwnd(int ownPid)
        {
            IntPtr saved = LastExternalHwnd;
            if (IsUsableExternalWindow(saved, ownPid))
            {
                return saved;
            }
            try
            {
                var wins = ListTopLevelWindowsZOrder(false, true);
                for (int i = 0; i < wins.Count; i++)
                {
                    if (wins[i] != null && !wins[i].IsClickThrough && IsUsableExternalWindow(wins[i].Hwnd, ownPid))
                    {
                        LastExternalHwnd = wins[i].Hwnd;
                        return wins[i].Hwnd;
                    }
                }
            }
            catch { }
            return IntPtr.Zero;
        }

        public static bool IsForegroundOwnProcess(int ownPid)
        {
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero) return false;
                uint upid;
                GetWindowThreadProcessId(fg, out upid);
                return upid != 0 && (int)upid == ownPid;
            }
            catch { return false; }
        }

        private static readonly HashSet<string> IgnoredOpenAppProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "TextInputHost",
            "ShellExperienceHost",
            "StartMenuExperienceHost",
            "SearchHost",
            "SearchApp",
            "LockApp",
            "ScreenClippingHost",
            "Idle",
            "System"
        };

        /// <summary>
        /// Returns a clean deduplicated list (max 20) of visible/minimized top-level external
        /// app process names in Z-order (excluding Freefall's own PID and system shells).
        /// </summary>
        public static List<string> ListOpenAppNames()
        {
            var names = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int ownPid = OwnPid;
            var procNameCache = new Dictionary<int, string>();
            var titleBuf = new StringBuilder(256);
            var classBuf = new StringBuilder(128);

            EnumWindowsProc cb = delegate(IntPtr hwnd, IntPtr lParam)
            {
                if (names.Count >= 20) return false;
                try
                {
                    if (!IsWindowVisible(hwnd)) return true;
                    if (IsWindowCloaked(hwnd)) return true;

                    int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
                    if ((ex & WS_EX_TOOLWINDOW) != 0) return true;

                    bool iconic = IsIconic(hwnd);
                    if (!iconic)
                    {
                        Rectangle bounds = GetWindowBounds(hwnd);
                        if (bounds.Width < 16 || bounds.Height < 16) return true;
                    }

                    classBuf.Length = 0;
                    GetClassNameW(hwnd, classBuf, classBuf.Capacity);
                    string cls = classBuf.ToString();
                    if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" ||
                        cls == "Shell_SecondaryTrayWnd" || cls == "Windows.UI.Core.CoreWindow")
                    {
                        return true;
                    }

                    titleBuf.Length = 0;
                    GetWindowTextW(hwnd, titleBuf, titleBuf.Capacity);
                    string title = titleBuf.ToString().Trim();
                    if (string.IsNullOrEmpty(title)) return true;
                    if (cls == "ApplicationFrameWindow" && string.Equals(title, "Program Manager", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    uint upid;
                    GetWindowThreadProcessId(hwnd, out upid);
                    if (upid == 0) return true;
                    int pid = (int)upid;
                    if (pid == ownPid) return true;

                    string pname;
                    if (!procNameCache.TryGetValue(pid, out pname))
                    {
                        pname = GetProcessNameFast(pid);
                        procNameCache[pid] = pname;
                    }

                    if (string.IsNullOrEmpty(pname)) return true;
                    if (IgnoredOpenAppProcesses.Contains(pname)) return true;
                    if (string.Equals(pname, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
                    {
                        // Report hosted UWP apps only when they have a meaningful window title;
                        // skip empty/shell frames.
                        if (string.IsNullOrEmpty(title) ||
                            string.Equals(title, "Program Manager", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }

                    if (seen.Add(pname))
                    {
                        names.Add(pname);
                    }
                }
                catch { }
                return names.Count < 20;
            };

            EnumWindows(cb, IntPtr.Zero);
            return names;
        }

        /// <summary>
        /// Fast per-monitor inventory (&lt; 1 ms) returning geometry-labeled displays and up to 6
        /// unique visible, non-minimized, non-Freefall external app names currently on each display.
        /// </summary>
        public static List<DisplayAppSummary> ListDisplaysWithApps()
        {
            var displays = ListDisplays();
            var summaries = new List<DisplayAppSummary>(displays.Count);
            if (displays.Count == 0) return summaries;

            int minCx = int.MaxValue;
            int maxCx = int.MinValue;
            int minCy = int.MaxValue;
            int maxCy = int.MinValue;
            for (int i = 0; i < displays.Count; i++)
            {
                var d = displays[i];
                int cx = d.X + (d.Width / 2);
                int cy = d.Y + (d.Height / 2);
                if (cx < minCx) minCx = cx;
                if (cx > maxCx) maxCx = cx;
                if (cy < minCy) minCy = cy;
                if (cy > maxCy) maxCy = cy;
            }
            int spanX = maxCx - minCx;
            int spanY = maxCy - minCy;

            var seenPerDisplay = new HashSet<string>[displays.Count];
            var deviceToIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < displays.Count; i++)
            {
                var d = displays[i];
                string posTag;
                string label;
                if (displays.Count == 1)
                {
                    posTag = d.IsMain ? "Primary" : "";
                    label = d.IsMain ? ("Monitor " + d.Id + " (Primary)") : ("Monitor " + d.Id);
                }
                else
                {
                    int cx = d.X + (d.Width / 2);
                    int cy = d.Y + (d.Height / 2);
                    if (spanX >= spanY)
                    {
                        if (displays.Count == 2)
                        {
                            posTag = (cx == minCx) ? "Left" : "Right";
                        }
                        else if (cx == minCx)
                        {
                            posTag = "Left";
                        }
                        else if (cx == maxCx)
                        {
                            posTag = "Right";
                        }
                        else
                        {
                            posTag = "Center";
                        }
                    }
                    else
                    {
                        if (displays.Count == 2)
                        {
                            posTag = (cy == minCy) ? "Top" : "Bottom";
                        }
                        else if (cy == minCy)
                        {
                            posTag = "Top";
                        }
                        else if (cy == maxCy)
                        {
                            posTag = "Bottom";
                        }
                        else
                        {
                            posTag = "Center";
                        }
                    }
                    label = d.IsMain
                        ? ("Monitor " + d.Id + " (" + posTag + ", Primary)")
                        : ("Monitor " + d.Id + " (" + posTag + ")");
                }

                summaries.Add(new DisplayAppSummary
                {
                    Id = d.Id,
                    PositionTag = posTag,
                    Label = label,
                    X = d.X,
                    Y = d.Y,
                    Width = d.Width,
                    Height = d.Height,
                    IsMain = d.IsMain
                });
                seenPerDisplay[i] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(d.DeviceName) && !deviceToIndex.ContainsKey(d.DeviceName))
                {
                    deviceToIndex[d.DeviceName] = i;
                }
            }

            int ownPid = OwnPid;
            int fullDisplays = 0;
            var procNameCache = new Dictionary<int, string>();
            var titleBuf = new StringBuilder(256);
            var classBuf = new StringBuilder(128);

            EnumWindowsProc cb = delegate(IntPtr hwnd, IntPtr lParam)
            {
                if (fullDisplays >= summaries.Count) return false;
                try
                {
                    if (!IsWindowVisible(hwnd)) return true;
                    if (IsIconic(hwnd)) return true;

                    int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
                    if ((ex & WS_EX_TOOLWINDOW) != 0) return true;

                    RECT rc;
                    if (!GetWindowRect(hwnd, out rc)) return true;
                    int rw = rc.Right - rc.Left;
                    int rh = rc.Bottom - rc.Top;
                    if (rw < 16 || rh < 16) return true;

                    uint upid;
                    GetWindowThreadProcessId(hwnd, out upid);
                    if (upid == 0) return true;
                    int pid = (int)upid;
                    if (pid == ownPid) return true;

                    titleBuf.Length = 0;
                    GetWindowTextW(hwnd, titleBuf, titleBuf.Capacity);
                    string title = titleBuf.ToString().Trim();
                    if (string.IsNullOrEmpty(title)) return true;

                    classBuf.Length = 0;
                    GetClassNameW(hwnd, classBuf, classBuf.Capacity);
                    string cls = classBuf.ToString();
                    if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" ||
                        cls == "Shell_SecondaryTrayWnd" || cls == "Windows.UI.Core.CoreWindow")
                    {
                        return true;
                    }
                    if (cls == "ApplicationFrameWindow" && string.Equals(title, "Program Manager", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    if (IsWindowCloaked(hwnd)) return true;

                    string pname;
                    if (!procNameCache.TryGetValue(pid, out pname))
                    {
                        pname = GetProcessNameFast(pid);
                        procNameCache[pid] = pname;
                    }
                    if (string.IsNullOrEmpty(pname)) return true;
                    if (IgnoredOpenAppProcesses.Contains(pname)) return true;

                    string appName = pname;
                    if (string.Equals(pname, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.Equals(title, "Program Manager", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                        appName = title;
                    }

                    int targetIdx = -1;
                    int cx = rc.Left + (rw / 2);
                    int cy = rc.Top + (rh / 2);
                    for (int i = 0; i < displays.Count; i++)
                    {
                        var d = displays[i];
                        if (cx >= d.X && cx < d.X + d.Width && cy >= d.Y && cy < d.Y + d.Height)
                        {
                            targetIdx = i;
                            break;
                        }
                    }

                    if (targetIdx < 0)
                    {
                        var winRect = new Rectangle(rc.Left, rc.Top, rw, rh);
                        long bestArea = 0;
                        for (int i = 0; i < displays.Count; i++)
                        {
                            var d = displays[i];
                            var inter = Rectangle.Intersect(winRect, new Rectangle(d.X, d.Y, d.Width, d.Height));
                            long area = (long)Math.Max(0, inter.Width) * Math.Max(0, inter.Height);
                            if (area > bestArea)
                            {
                                bestArea = area;
                                targetIdx = i;
                            }
                        }
                    }

                    if (targetIdx < 0)
                    {
                        IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                        if (hMon != IntPtr.Zero)
                        {
                            var mi = new MONITORINFOEX();
                            mi.cbSize = Marshal.SizeOf(typeof(MONITORINFOEX));
                            if (GetMonitorInfo(hMon, ref mi) && !string.IsNullOrEmpty(mi.szDevice))
                            {
                                int devIdx;
                                if (deviceToIndex.TryGetValue(mi.szDevice, out devIdx))
                                {
                                    targetIdx = devIdx;
                                }
                            }
                        }
                    }

                    if (targetIdx >= 0 && summaries[targetIdx].Apps.Count < 6)
                    {
                        if (seenPerDisplay[targetIdx].Add(appName))
                        {
                            summaries[targetIdx].Apps.Add(appName);
                            if (summaries[targetIdx].Apps.Count >= 6)
                            {
                                fullDisplays++;
                            }
                        }
                    }
                }
                catch { }
                return fullDisplays < summaries.Count;
            };

            EnumWindows(cb, IntPtr.Zero);
            return summaries;
        }

        public static bool IsSplashWindowClass(string className)
        {
            if (string.IsNullOrEmpty(className)) return false;
            return string.Equals(className, "MsoSplash", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(className, "QSplashScreen", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(className, "SplashScreen", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Searches visible (including minimized) top-level external windows via EnumWindows
        /// to locate the best window matching an application name or process stem.
        /// Skips Office splash screens (MsoSplash) and tiny helper/splash windows (&lt; 200x120).
        /// Far more reliable than Process.MainWindowHandle for multi-window apps like Excel,
        /// Word, Chrome, and VS Code.
        /// </summary>
        public static IntPtr FindAppWindow(string appNameOrStem)
        {
            string query = (appNameOrStem ?? "").Trim();
            if (string.IsNullOrEmpty(query)) return IntPtr.Zero;

            string stem = query;
            if (stem.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && stem.Length > 4)
            {
                stem = stem.Substring(0, stem.Length - 4);
            }

            int ownPid = OwnPid;
            var procNameCache = new Dictionary<int, string>();
            var titleBuf = new StringBuilder(256);
            var classBuf = new StringBuilder(128);

            IntPtr bestHwnd = IntPtr.Zero;
            int bestScore = int.MaxValue;

            EnumWindowsProc cb = delegate(IntPtr hwnd, IntPtr lParam)
            {
                try
                {
                    if (!IsWindowVisible(hwnd)) return true;
                    if (IsWindowCloaked(hwnd)) return true;

                    int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
                    if ((ex & WS_EX_TOOLWINDOW) != 0) return true;

                    classBuf.Length = 0;
                    GetClassNameW(hwnd, classBuf, classBuf.Capacity);
                    string cls = classBuf.ToString();
                    if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" ||
                        cls == "Shell_SecondaryTrayWnd" || IsSplashWindowClass(cls))
                    {
                        return true;
                    }

                    uint upid;
                    GetWindowThreadProcessId(hwnd, out upid);
                    if (upid == 0) return true;
                    int pid = (int)upid;
                    if (pid == ownPid) return true;

                    bool iconic = IsIconic(hwnd);
                    Rectangle bounds = iconic ? Rectangle.Empty : GetWindowBounds(hwnd);
                    if (!iconic && (bounds.Width < 200 || bounds.Height < 120)) return true;

                    titleBuf.Length = 0;
                    GetWindowTextW(hwnd, titleBuf, titleBuf.Capacity);
                    string title = titleBuf.ToString().Trim();
                    bool hasTitle = !string.IsNullOrEmpty(title);

                    string pname;
                    if (!procNameCache.TryGetValue(pid, out pname))
                    {
                        pname = GetProcessNameFast(pid);
                        procNameCache[pid] = pname;
                    }

                    bool exactProc = !string.IsNullOrEmpty(pname) &&
                        (string.Equals(pname, stem, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(pname, query, StringComparison.OrdinalIgnoreCase));

                    int score = int.MaxValue;
                    if (exactProc)
                    {
                        if (hasTitle && !iconic) score = 0;
                        else if (hasTitle && iconic) score = 1;
                        else if (!iconic) score = 2;
                        else score = 3;
                    }
                    else if (hasTitle && string.Equals(pname, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.Equals(title, query, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(title, stem, StringComparison.OrdinalIgnoreCase) ||
                            title.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            score = iconic ? 5 : 4;
                        }
                    }
                    else if (hasTitle && IsTitleAppSuffixMatch(title, query, stem))
                    {
                        score = iconic ? 7 : 6;
                    }
                    else if (!string.IsNullOrEmpty(pname) && stem.Length >= 4 &&
                             pname.StartsWith(stem, StringComparison.OrdinalIgnoreCase) && hasTitle)
                    {
                        score = iconic ? 9 : 8;
                    }

                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestHwnd = hwnd;
                        if (bestScore == 0) return false;
                    }
                }
                catch { }
                return true;
            };

            EnumWindows(cb, IntPtr.Zero);
            return bestHwnd;
        }

        private static bool IsTitleAppSuffixMatch(string title, string query, string stem)
        {
            if (string.IsNullOrEmpty(title)) return false;
            if (string.Equals(title, query, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(title, stem, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (query.Length >= 3 &&
                (title.EndsWith(" - " + query, StringComparison.OrdinalIgnoreCase) ||
                 title.EndsWith(" \u2014 " + query, StringComparison.OrdinalIgnoreCase) ||
                 title.EndsWith(" \u2013 " + query, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
            if (stem.Length >= 3 && !string.Equals(stem, query, StringComparison.OrdinalIgnoreCase) &&
                (title.EndsWith(" - " + stem, StringComparison.OrdinalIgnoreCase) ||
                 title.EndsWith(" \u2014 " + stem, StringComparison.OrdinalIgnoreCase) ||
                 title.EndsWith(" \u2013 " + stem, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
            return false;
        }

        public static bool FocusWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            try
            {
                IntPtr target = GetRootWindow(hwnd);
                if (target == IntPtr.Zero || !IsWindow(target)) return false;

                int ownPid = Process.GetCurrentProcess().Id;
                uint targetPid;
                uint targetTid = GetWindowThreadProcessId(target, out targetPid);

                if (IsIconic(target))
                {
                    ShowWindow(target, SW_RESTORE);
                    Thread.Sleep(25);
                }
                else if (!IsWindowVisible(target) || IsWindowCloaked(target))
                {
                    ShowWindow(target, SW_SHOW);
                    Thread.Sleep(20);
                }

                try { AllowSetForegroundWindow(ASFW_ANY); } catch { }
                if (targetPid != 0)
                {
                    try { AllowSetForegroundWindow((int)targetPid); } catch { }
                }

                if (GetRootWindow(GetForegroundWindow()) == target)
                {
                    if (targetPid != 0 && (int)targetPid != ownPid)
                    {
                        LastExternalHwnd = target;
                    }
                    return true;
                }

                // Attempt 1: direct BringWindowToTop + SetForegroundWindow
                BringWindowToTop(target);
                if (SetForegroundWindow(target) && GetRootWindow(GetForegroundWindow()) == target)
                {
                    if (targetPid != 0 && (int)targetPid != ownPid)
                    {
                        LastExternalHwnd = target;
                    }
                    return true;
                }

                // Attempt 2: reliable Win32 AttachThreadInput fallback (never calls SetFocus on
                // top-level hwnd so child controls such as TextBoxes keep their internal caret focus).
                if (TryAttachAndFocusWindow(target, targetTid))
                {
                    if (targetPid != 0 && (int)targetPid != ownPid)
                    {
                        LastExternalHwnd = target;
                    }
                    return true;
                }

                // Attempt 3: safe Alt-key tap fallback ONLY when first SetForegroundWindow +
                // AttachThreadInput didn't take due to Windows foreground-lock timeout.
                // Tagged with OUR_TAG so Freefall's SafetyHooks ignores it completely.
                try
                {
                    ushort altScan = (ushort)(MapVirtualKeyW((uint)VK_LMENU, 0) & 0xFF);
                    var altTap = new INPUT[2];
                    altTap[0] = new INPUT
                    {
                        type = INPUT_KEYBOARD,
                        u = new INPUTUNION
                        {
                            ki = new KEYBDINPUT
                            {
                                wVk = (ushort)VK_LMENU,
                                wScan = altScan,
                                dwFlags = KEYEVENTF_EXTENDEDKEY,
                                time = 0,
                                dwExtraInfo = OUR_TAG
                            }
                        }
                    };
                    altTap[1] = new INPUT
                    {
                        type = INPUT_KEYBOARD,
                        u = new INPUTUNION
                        {
                            ki = new KEYBDINPUT
                            {
                                wVk = (ushort)VK_LMENU,
                                wScan = altScan,
                                dwFlags = KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP,
                                time = 0,
                                dwExtraInfo = OUR_TAG
                            }
                        }
                    };
                    SendInput((uint)altTap.Length, altTap, Marshal.SizeOf(typeof(INPUT)));
                }
                catch { }

                bool focusedAfterAlt = TryAttachAndFocusWindow(target, targetTid);
                if (!focusedAfterAlt)
                {
                    BringWindowToTop(target);
                    SetForegroundWindow(target);
                    focusedAfterAlt = (GetRootWindow(GetForegroundWindow()) == target);
                }

                if (focusedAfterAlt && targetPid != 0 && (int)targetPid != ownPid)
                {
                    LastExternalHwnd = target;
                }
                return focusedAfterAlt;
            }
            catch { return false; }
        }

        private static bool TryAttachAndFocusWindow(IntPtr target, uint targetTid)
        {
            IntPtr curFg = GetForegroundWindow();
            uint fgPid;
            uint fgTid = curFg != IntPtr.Zero ? GetWindowThreadProcessId(curFg, out fgPid) : 0;
            uint curTid = GetCurrentThreadId();
            bool attachedFg = false;
            bool attachedTarget = false;
            try
            {
                if (fgTid != 0 && fgTid != curTid)
                {
                    attachedFg = AttachThreadInput(curTid, fgTid, true);
                }
                if (targetTid != 0 && targetTid != curTid && targetTid != fgTid)
                {
                    attachedTarget = AttachThreadInput(curTid, targetTid, true);
                }
                BringWindowToTop(target);
                SetForegroundWindow(target);
            }
            finally
            {
                if (attachedTarget) { try { AttachThreadInput(curTid, targetTid, false); } catch { } }
                if (attachedFg) { try { AttachThreadInput(curTid, fgTid, false); } catch { } }
            }
            return GetRootWindow(GetForegroundWindow()) == target;
        }

        public static bool FocusExternalWindow(int ownPid, IntPtr preferredHwnd)
        {
            try
            {
                IntPtr target = IsUsableExternalWindow(preferredHwnd, ownPid)
                    ? GetRootWindow(preferredHwnd)
                    : GetValidExternalHwnd(ownPid);
                if (target == IntPtr.Zero) return false;
                return FocusWindow(target);
            }
            catch { return false; }
        }

        public static IntPtr GetForegroundKeyboardLayout()
        {
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg != IntPtr.Zero)
                {
                    uint pid;
                    uint tid = GetWindowThreadProcessId(fg, out pid);
                    if (tid != 0)
                    {
                        IntPtr hkl = GetKeyboardLayout(tid);
                        if (hkl != IntPtr.Zero) return hkl;
                    }
                }
                return GetKeyboardLayout(0);
            }
            catch { return IntPtr.Zero; }
        }

        public static bool IsCapsLockOn()
        {
            try { return (GetKeyState(VK_CAPITAL) & 0x0001) != 0; }
            catch { return false; }
        }

        public static int ForegroundExternalDisplayId(int ownPid)
        {
            try
            {
                IntPtr hwnd = GetForegroundWindow();
                if (hwnd == IntPtr.Zero) return 0;
                uint upid;
                GetWindowThreadProcessId(hwnd, out upid);
                if (upid == 0 || (int)upid == ownPid) return 0;
                RecordExternalWindow(hwnd, ownPid);
                return DisplayIdForWindow(hwnd);
            }
            catch { return 0; }
        }

        public static int WindowProcessIdAtPoint(Point pt)
        {
            try
            {
                IntPtr hwnd = WindowFromPoint(new POINT { X = pt.X, Y = pt.Y });
                if (hwnd == IntPtr.Zero) return 0;
                uint upid;
                GetWindowThreadProcessId(hwnd, out upid);
                return (int)upid;
            }
            catch { return 0; }
        }

        public static bool IsKeyDown(int vk)
        {
            return (GetAsyncKeyState(vk) & 0x8000) != 0;
        }
    }
}
