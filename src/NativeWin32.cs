using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace WinPilot
{
    public struct RectBox
    {
        public int Left, Top, Right, Bottom;
        public int Width { get { return Math.Max(0, Right - Left); } }
        public int Height { get { return Math.Max(0, Bottom - Top); } }
        public int CenterX { get { return Left + Width / 2; } }
        public int CenterY { get { return Top + Height / 2; } }
        public bool IsEmpty { get { return Width <= 0 || Height <= 0; } }

        public RectBox(int l, int t, int r, int b)
        {
            Left = l; Top = t; Right = r; Bottom = b;
        }

        public int[] ToArray() { return new[] { Left, Top, Right, Bottom }; }

        public RectBox Intersect(RectBox other)
        {
            int l = Math.Max(Left, other.Left);
            int t = Math.Max(Top, other.Top);
            int r = Math.Min(Right, other.Right);
            int b = Math.Min(Bottom, other.Bottom);
            if (r <= l || b <= t) return new RectBox(0, 0, 0, 0);
            return new RectBox(l, t, r, b);
        }
    }

    public sealed class DisplayInfo
    {
        public int Index;
        public string Name;
        public bool IsPrimary;
        public RectBox Bounds;
        public RectBox WorkArea;
        public int DpiX;
        public int DpiY;
        public double Scale { get { return Math.Round(DpiX / 96.0, 2); } }

        public Dictionary<string, object> ToDict()
        {
            return new Dictionary<string, object>
            {
                { "index", Index },
                { "name", Name },
                { "primary", IsPrimary },
                { "rect", Bounds.ToArray() },
                { "width", Bounds.Width },
                { "height", Bounds.Height },
                { "work_area", WorkArea.ToArray() },
                { "dpi", DpiX },
                { "scale", Scale }
            };
        }
    }

    public sealed class WindowInfo
    {
        public long Hwnd;
        public string Title;
        public string ProcessName;
        public int Pid;
        public string ClassName;
        public RectBox Rect;
        public bool IsForeground;
        public bool IsMinimized;
        public bool IsMaximized;
        public int ZOrder;

        public Dictionary<string, object> ToDict()
        {
            return new Dictionary<string, object>
            {
                { "hwnd", Hwnd },
                { "title", Title },
                { "process", ProcessName },
                { "pid", Pid },
                { "class", ClassName },
                { "rect", Rect.ToArray() },
                { "width", Rect.Width },
                { "height", Rect.Height },
                { "foreground", IsForeground },
                { "minimized", IsMinimized },
                { "maximized", IsMaximized },
                { "z_order", ZOrder }
            };
        }
    }

    public static class NativeWin32
    {
        public static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new IntPtr(-4);

        [DllImport("user32.dll")]
        public static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);

        [DllImport("shcore.dll")]
        public static extern int SetProcessDpiAwareness(int awareness);

        [DllImport("shcore.dll")]
        public static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        public static void EnablePerMonitorDpiAwareness()
        {
            try
            {
                if (!SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2))
                {
                    SetProcessDpiAwareness(2);
                }
            }
            catch { }
        }

        public const int SM_XVIRTUALSCREEN = 76;
        public const int SM_YVIRTUALSCREEN = 77;
        public const int SM_CXVIRTUALSCREEN = 78;
        public const int SM_CYVIRTUALSCREEN = 79;

        [DllImport("user32.dll")]
        public static extern int GetSystemMetrics(int nIndex);

        public static RectBox GetVirtualScreenRect()
        {
            int x = GetSystemMetrics(SM_XVIRTUALSCREEN);
            int y = GetSystemMetrics(SM_YVIRTUALSCREEN);
            int w = GetSystemMetrics(SM_CXVIRTUALSCREEN);
            int h = GetSystemMetrics(SM_CYVIRTUALSCREEN);
            return new RectBox(x, y, x + w, y + h);
        }

        private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

        [DllImport("user32.dll")]
        private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEX lpmi);

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MONITORINFOEX
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szDevice;
        }

        public static List<DisplayInfo> GetDisplays()
        {
            var list = new List<DisplayInfo>();
            int idx = 0;
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, delegate (IntPtr hMon, IntPtr hdc, ref RECT r, IntPtr data)
            {
                var mi = new MONITORINFOEX();
                mi.cbSize = Marshal.SizeOf(typeof(MONITORINFOEX));
                if (GetMonitorInfoW(hMon, ref mi))
                {
                    uint dx = 96, dy = 96;
                    try { GetDpiForMonitor(hMon, 0, out dx, out dy); } catch { }
                    list.Add(new DisplayInfo
                    {
                        Index = idx++,
                        Name = mi.szDevice,
                        IsPrimary = (mi.dwFlags & 1) != 0,
                        Bounds = new RectBox(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom),
                        WorkArea = new RectBox(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom),
                        DpiX = (int)dx,
                        DpiY = (int)dy
                    });
                }
                return true;
            }, IntPtr.Zero);
            return list;
        }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsZoomed(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        public static extern bool MoveWindow(IntPtr hWnd, int X, int Y, int nWidth, int nHeight, bool bRepaint);

        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        public static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        public static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

        [DllImport("user32.dll")]
        public static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowTextLengthW(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        public static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        [DllImport("user32.dll")]
        public static extern IntPtr WindowFromPoint(POINT pt);

        [DllImport("user32.dll")]
        public static extern IntPtr ChildWindowFromPointEx(IntPtr hwndParent, POINT pt, uint uFlags);

        [DllImport("user32.dll")]
        public static extern int GetWindowLongW(IntPtr hWnd, int nIndex);

        [DllImport("dwmapi.dll")]
        public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

        [DllImport("dwmapi.dll")]
        public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

        [DllImport("user32.dll")]
        public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

        [DllImport("user32.dll")]
        public static extern bool PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern IntPtr SendMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        public static extern bool SetCursorPos(int X, int Y);

        [DllImport("user32.dll")]
        public static extern short VkKeyScanExW(char ch, IntPtr dwhkl);

        [DllImport("user32.dll")]
        public static extern IntPtr GetKeyboardLayout(uint idThread);

        [DllImport("user32.dll")]
        public static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

        [StructLayout(LayoutKind.Sequential)]
        private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

        [DllImport("user32.dll")]
        private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

        public static long GetIdleTimeMs()
        {
            var lii = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO)) };
            if (!GetLastInputInfo(ref lii)) return 0;
            uint tick = unchecked((uint)Environment.TickCount);
            return unchecked(tick - lii.dwTime);
        }

        public const int SW_HIDE = 0;
        public const int SW_SHOWNORMAL = 1;
        public const int SW_SHOWMINIMIZED = 2;
        public const int SW_SHOWMAXIMIZED = 3;
        public const int SW_SHOWNOACTIVATE = 4;
        public const int SW_RESTORE = 9;

        public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        public const int DWMWA_CLOAKED = 14;
        public const int GWL_EXSTYLE = -20;
        public const int WS_EX_TOOLWINDOW = 0x00000080;

        public const uint WM_CLOSE = 0x0010;
        public const uint WM_KEYDOWN = 0x0100;
        public const uint WM_KEYUP = 0x0101;
        public const uint WM_CHAR = 0x0102;
        public const uint WM_MOUSEMOVE = 0x0200;
        public const uint WM_LBUTTONDOWN = 0x0201;
        public const uint WM_LBUTTONUP = 0x0202;
        public const uint WM_LBUTTONDBLCLK = 0x0203;
        public const uint WM_RBUTTONDOWN = 0x0204;
        public const uint WM_RBUTTONUP = 0x0205;
        public const uint WM_MBUTTONDOWN = 0x0207;
        public const uint WM_MBUTTONUP = 0x0208;
        public const uint WM_MOUSEWHEEL = 0x020A;
        public const uint WM_MOUSEHWHEEL = 0x020E;

        public static string GetWindowTitle(IntPtr hWnd)
        {
            int len = GetWindowTextLengthW(hWnd);
            if (len <= 0) return "";
            var sb = new StringBuilder(len + 1);
            GetWindowTextW(hWnd, sb, sb.Capacity);
            return sb.ToString();
        }

        public static string GetClassName(IntPtr hWnd)
        {
            var sb = new StringBuilder(256);
            int n = GetClassNameW(hWnd, sb, sb.Capacity);
            return n > 0 ? sb.ToString() : "";
        }

        public static RectBox GetVisibleWindowRect(IntPtr hWnd)
        {
            RECT r;
            if (DwmGetWindowAttribute(hWnd, DWMWA_EXTENDED_FRAME_BOUNDS, out r, Marshal.SizeOf(typeof(RECT))) == 0)
            {
                if (r.Right > r.Left && r.Bottom > r.Top)
                    return new RectBox(r.Left, r.Top, r.Right, r.Bottom);
            }
            if (GetWindowRect(hWnd, out r))
                return new RectBox(r.Left, r.Top, r.Right, r.Bottom);
            return new RectBox(0, 0, 0, 0);
        }

        public static RectBox GetRawWindowRect(IntPtr hWnd)
        {
            RECT r;
            if (GetWindowRect(hWnd, out r))
                return new RectBox(r.Left, r.Top, r.Right, r.Bottom);
            return new RectBox(0, 0, 0, 0);
        }

        public static bool IsCloaked(IntPtr hWnd)
        {
            int cloaked = 0;
            if (DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out cloaked, sizeof(int)) == 0)
                return cloaked != 0;
            return false;
        }

        public static string GetProcessNameSafe(int pid)
        {
            try
            {
                using (var p = Process.GetProcessById(pid))
                    return p.ProcessName;
            }
            catch { return ""; }
        }

        public static WindowInfo GetWindowInfo(IntPtr hWnd, int zOrder = 0)
        {
            if (hWnd == IntPtr.Zero || !IsWindow(hWnd)) return null;
            uint pid;
            GetWindowThreadProcessId(hWnd, out pid);
            IntPtr fg = GetForegroundWindow();
            return new WindowInfo
            {
                Hwnd = hWnd.ToInt64(),
                Title = GetWindowTitle(hWnd),
                ProcessName = GetProcessNameSafe((int)pid),
                Pid = (int)pid,
                ClassName = GetClassName(hWnd),
                Rect = GetVisibleWindowRect(hWnd),
                IsForeground = hWnd == fg,
                IsMinimized = IsIconic(hWnd),
                IsMaximized = IsZoomed(hWnd),
                ZOrder = zOrder
            };
        }

        public static List<WindowInfo> EnumerateTopLevelWindows(string filter = null, bool includeMinimized = true)
        {
            var res = new List<WindowInfo>();
            IntPtr fg = GetForegroundWindow();
            int z = 0;
            string flt = string.IsNullOrWhiteSpace(filter) ? null : filter.Trim();

            EnumWindows(delegate (IntPtr hWnd, IntPtr lParam)
            {
                if (!IsWindowVisible(hWnd)) return true;
                if (IsCloaked(hWnd)) return true;

                int exStyle = GetWindowLongW(hWnd, GWL_EXSTYLE);
                if ((exStyle & WS_EX_TOOLWINDOW) != 0) return true;

                bool minimized = IsIconic(hWnd);
                if (minimized && !includeMinimized) return true;

                string title = GetWindowTitle(hWnd);
                if (string.IsNullOrWhiteSpace(title)) return true;

                string cls = GetClassName(hWnd);
                if (cls == "Progman" || cls == "WorkerW" || cls == "Windows.UI.Core.CoreWindow")
                    return true;

                RectBox rect = GetVisibleWindowRect(hWnd);
                if (!minimized && (rect.Width < 20 || rect.Height < 20)) return true;

                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                string proc = GetProcessNameSafe((int)pid);

                if (flt != null)
                {
                    bool match = title.IndexOf(flt, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 proc.IndexOf(flt, StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!match) return true;
                }

                res.Add(new WindowInfo
                {
                    Hwnd = hWnd.ToInt64(),
                    Title = title,
                    ProcessName = proc,
                    Pid = (int)pid,
                    ClassName = cls,
                    Rect = rect,
                    IsForeground = hWnd == fg,
                    IsMinimized = minimized,
                    IsMaximized = IsZoomed(hWnd),
                    ZOrder = z++
                });
                return true;
            }, IntPtr.Zero);
            return res;
        }

        public static IntPtr ResolveWindow(long? hwnd, string windowQuery)
        {
            if (hwnd.HasValue && hwnd.Value != 0)
            {
                IntPtr h = new IntPtr(hwnd.Value);
                if (IsWindow(h)) return h;
                throw new InvalidOperationException("Window handle " + hwnd.Value + " no longer exists.");
            }
            if (!string.IsNullOrWhiteSpace(windowQuery))
            {
                var wins = EnumerateTopLevelWindows(windowQuery, true);
                if (wins.Count == 0)
                    throw new InvalidOperationException("No visible window matching '" + windowQuery + "'.");
                WindowInfo best = wins[0];
                foreach (var w in wins)
                {
                    if (w.Title.Equals(windowQuery, StringComparison.OrdinalIgnoreCase) ||
                        w.ProcessName.Equals(windowQuery, StringComparison.OrdinalIgnoreCase))
                    {
                        best = w;
                        break;
                    }
                    if (best.IsMinimized && !w.IsMinimized) best = w;
                }
                return new IntPtr(best.Hwnd);
            }
            return GetForegroundWindow();
        }

        public static bool ForceForegroundWindow(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero || !IsWindow(hWnd)) return false;
            if (IsIconic(hWnd))
            {
                ShowWindow(hWnd, SW_RESTORE);
                Thread.Sleep(60);
            }
            if (GetForegroundWindow() == hWnd) return true;

            IntPtr fg = GetForegroundWindow();
            uint curTid = GetCurrentThreadId();
            uint dummy;
            uint fgTid = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out dummy) : 0;
            uint targetTid = GetWindowThreadProcessId(hWnd, out dummy);

            bool attachedFg = false, attachedTarget = false;
            try
            {
                if (fgTid != 0 && fgTid != curTid) attachedFg = AttachThreadInput(curTid, fgTid, true);
                if (targetTid != 0 && targetTid != curTid) attachedTarget = AttachThreadInput(curTid, targetTid, true);

                BringWindowToTop(hWnd);
                SetForegroundWindow(hWnd);
            }
            finally
            {
                if (attachedTarget) AttachThreadInput(curTid, targetTid, false);
                if (attachedFg) AttachThreadInput(curTid, fgTid, false);
            }

            if (GetForegroundWindow() != hWnd)
            {
                SendKeyTap(0x12);
                SetForegroundWindow(hWnd);
            }
            return GetForegroundWindow() == hWnd;
        }

        public const uint INPUT_MOUSE = 0;
        public const uint INPUT_KEYBOARD = 1;

        public const uint MOUSEEVENTF_MOVE = 0x0001;
        public const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        public const uint MOUSEEVENTF_LEFTUP = 0x0004;
        public const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        public const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        public const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
        public const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
        public const uint MOUSEEVENTF_WHEEL = 0x0800;
        public const uint MOUSEEVENTF_HWHEEL = 0x01000;
        public const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
        public const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

        public const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        public const uint KEYEVENTF_KEYUP = 0x0002;
        public const uint KEYEVENTF_UNICODE = 0x0004;

        [StructLayout(LayoutKind.Sequential)]
        public struct INPUT
        {
            public uint type;
            public InputUnion U;
        }

        [StructLayout(LayoutKind.Explicit)]
        public struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        private static readonly IntPtr WINPILOT_EXTRA_INFO = new IntPtr(0x57504C54);

        public static void MoveMouseAbsolute(int screenX, int screenY)
        {
            RectBox vs = GetVirtualScreenRect();
            int w = Math.Max(1, vs.Width);
            int h = Math.Max(1, vs.Height);
            int normX = (int)Math.Round(((screenX - vs.Left) * 65535.0) / Math.Max(1, w - 1));
            int normY = (int)Math.Round(((screenY - vs.Top) * 65535.0) / Math.Max(1, h - 1));
            normX = Math.Max(0, Math.Min(65535, normX));
            normY = Math.Max(0, Math.Min(65535, normY));

            var inp = new INPUT[1];
            inp[0].type = INPUT_MOUSE;
            inp[0].U.mi = new MOUSEINPUT
            {
                dx = normX,
                dy = normY,
                dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK,
                dwExtraInfo = WINPILOT_EXTRA_INFO
            };
            SendInput(1, inp, Marshal.SizeOf(typeof(INPUT)));
            SetCursorPos(screenX, screenY);
        }

        public static void SendMouseButton(uint flags, uint mouseData = 0)
        {
            var inp = new INPUT[1];
            inp[0].type = INPUT_MOUSE;
            inp[0].U.mi = new MOUSEINPUT
            {
                mouseData = mouseData,
                dwFlags = flags,
                dwExtraInfo = WINPILOT_EXTRA_INFO
            };
            SendInput(1, inp, Marshal.SizeOf(typeof(INPUT)));
        }

        public static void SendKeyDown(ushort vk)
        {
            var inp = new INPUT[1];
            inp[0].type = INPUT_KEYBOARD;
            inp[0].U.ki = new KEYBDINPUT
            {
                wVk = vk,
                wScan = (ushort)MapVirtualKeyW(vk, 0),
                dwFlags = IsExtendedKey(vk) ? KEYEVENTF_EXTENDEDKEY : 0,
                dwExtraInfo = WINPILOT_EXTRA_INFO
            };
            SendInput(1, inp, Marshal.SizeOf(typeof(INPUT)));
        }

        public static void SendKeyUp(ushort vk)
        {
            var inp = new INPUT[1];
            inp[0].type = INPUT_KEYBOARD;
            inp[0].U.ki = new KEYBDINPUT
            {
                wVk = vk,
                wScan = (ushort)MapVirtualKeyW(vk, 0),
                dwFlags = KEYEVENTF_KEYUP | (IsExtendedKey(vk) ? KEYEVENTF_EXTENDEDKEY : 0),
                dwExtraInfo = WINPILOT_EXTRA_INFO
            };
            SendInput(1, inp, Marshal.SizeOf(typeof(INPUT)));
        }

        public static void SendKeyTap(ushort vk)
        {
            var inp = new INPUT[2];
            ushort scan = (ushort)MapVirtualKeyW(vk, 0);
            uint ext = IsExtendedKey(vk) ? KEYEVENTF_EXTENDEDKEY : 0;
            inp[0].type = INPUT_KEYBOARD;
            inp[0].U.ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = ext, dwExtraInfo = WINPILOT_EXTRA_INFO };
            inp[1].type = INPUT_KEYBOARD;
            inp[1].U.ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = ext | KEYEVENTF_KEYUP, dwExtraInfo = WINPILOT_EXTRA_INFO };
            SendInput(2, inp, Marshal.SizeOf(typeof(INPUT)));
        }

        public static void SendUnicodeText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            var inputs = new List<INPUT>(text.Length * 2);
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch == '\r')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                    AddVkTap(inputs, 0x0D);
                    continue;
                }
                if (ch == '\n') { AddVkTap(inputs, 0x0D); continue; }
                if (ch == '\t') { AddVkTap(inputs, 0x09); continue; }
                inputs.Add(new INPUT
                {
                    type = INPUT_KEYBOARD,
                    U = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE, dwExtraInfo = WINPILOT_EXTRA_INFO } }
                });
                inputs.Add(new INPUT
                {
                    type = INPUT_KEYBOARD,
                    U = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP, dwExtraInfo = WINPILOT_EXTRA_INFO } }
                });
            }
            if (inputs.Count > 0)
            {
                int cb = Marshal.SizeOf(typeof(INPUT));
                for (int idx = 0; idx < inputs.Count; idx += 64)
                {
                    int n = Math.Min(64, inputs.Count - idx);
                    var chunk = inputs.GetRange(idx, n).ToArray();
                    SendInput((uint)n, chunk, cb);
                    if (idx + n < inputs.Count) Thread.Sleep(4);
                }
            }
        }

        private static void AddVkTap(List<INPUT> list, ushort vk)
        {
            ushort scan = (ushort)MapVirtualKeyW(vk, 0);
            list.Add(new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = 0, dwExtraInfo = WINPILOT_EXTRA_INFO } } });
            list.Add(new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = KEYEVENTF_KEYUP, dwExtraInfo = WINPILOT_EXTRA_INFO } } });
        }

        private static bool IsExtendedKey(ushort vk)
        {
            return (vk >= 0x21 && vk <= 0x2E) || vk == 0x5B || vk == 0x5C || vk == 0x5D || vk == 0xA3 || vk == 0xA5 || vk == 0x6F;
        }

        private static readonly Dictionary<string, ushort> KeyMap = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase)
        {
            { "ctrl", 0x11 }, { "control", 0x11 }, { "lctrl", 0xA2 }, { "rctrl", 0xA3 },
            { "alt", 0x12 }, { "menu", 0x12 }, { "lalt", 0xA4 }, { "ralt", 0xA5 },
            { "shift", 0x10 }, { "lshift", 0xA0 }, { "rshift", 0xA1 },
            { "win", 0x5B }, { "lwin", 0x5B }, { "rwin", 0x5C }, { "meta", 0x5B }, { "cmd", 0x5B }, { "super", 0x5B },
            { "enter", 0x0D }, { "return", 0x0D },
            { "tab", 0x09 }, { "space", 0x20 }, { "backspace", 0x08 }, { "bs", 0x08 },
            { "esc", 0x1B }, { "escape", 0x1B },
            { "del", 0x2E }, { "delete", 0x2E }, { "ins", 0x2D }, { "insert", 0x2D },
            { "home", 0x24 }, { "end", 0x23 },
            { "pageup", 0x21 }, { "pgup", 0x21 }, { "pagedown", 0x22 }, { "pgdn", 0x22 },
            { "left", 0x25 }, { "up", 0x26 }, { "right", 0x27 }, { "down", 0x28 },
            { "capslock", 0x14 }, { "numlock", 0x90 }, { "scrolllock", 0x91 },
            { "printscreen", 0x2C }, { "prtsc", 0x2C }, { "pause", 0x13 }, { "apps", 0x5D },
            { "f1", 0x70 }, { "f2", 0x71 }, { "f3", 0x72 }, { "f4", 0x73 },
            { "f5", 0x74 }, { "f6", 0x75 }, { "f7", 0x76 }, { "f8", 0x77 },
            { "f9", 0x78 }, { "f10", 0x79 }, { "f11", 0x7A }, { "f12", 0x7B },
            { "plus", 0xBB }, { "=", 0xBB }, { "minus", 0xBD }, { "-", 0xBD },
            { "comma", 0xBC }, { ",", 0xBC }, { "period", 0xBE }, { ".", 0xBE },
            { "slash", 0xBF }, { "/", 0xBF }, { "backslash", 0xDC }, { "\\", 0xDC },
            { "semicolon", 0xBA }, { ";", 0xBA }, { "quote", 0xDE }, { "'", 0xDE },
            { "[", 0xDB }, { "]", 0xDD }, { "`", 0xC0 }, { "tilde", 0xC0 },
            { "volumeup", 0xAF }, { "volumedown", 0xAE }, { "volumemute", 0xAD },
            { "mediaplaypause", 0xB3 }, { "medianext", 0xB0 }, { "mediaprev", 0xB1 }
        };

        public static ushort ResolveVirtualKey(string token)
        {
            if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("Empty key token");
            string t = token.Trim();
            ushort vk;
            if (KeyMap.TryGetValue(t, out vk)) return vk;
            if (t.Length == 1)
            {
                char c = char.ToUpperInvariant(t[0]);
                if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
                    return (ushort)c;
                short scan = VkKeyScanExW(t[0], GetKeyboardLayout(0));
                if (scan != -1) return (ushort)(scan & 0xFF);
            }
            throw new ArgumentException("Unknown key: " + token);
        }

        private const uint CF_UNICODETEXT = 13;
        private const uint GMEM_MOVEABLE = 0x0002;

        [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr hWndNewOwner);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseClipboard();
        [DllImport("user32.dll", SetLastError = true)] private static extern bool EmptyClipboard();
        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr GetClipboardData(uint uFormat);
        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);
        [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalLock(IntPtr hMem);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalUnlock(IntPtr hMem);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalFree(IntPtr hMem);

        private static bool OpenClipboardWithRetry()
        {
            for (int i = 0; i < 8; i++)
            {
                if (OpenClipboard(IntPtr.Zero)) return true;
                Thread.Sleep(10);
            }
            return false;
        }

        public static string GetClipboardText()
        {
            if (!IsClipboardFormatAvailable(CF_UNICODETEXT)) return null;
            if (!OpenClipboardWithRetry()) return null;
            try
            {
                IntPtr hData = GetClipboardData(CF_UNICODETEXT);
                if (hData == IntPtr.Zero) return null;
                IntPtr ptr = GlobalLock(hData);
                if (ptr == IntPtr.Zero) return null;
                try { return Marshal.PtrToStringUni(ptr); }
                finally { GlobalUnlock(hData); }
            }
            finally { CloseClipboard(); }
        }

        public static bool SetClipboardText(string text)
        {
            if (text == null) text = "";
            if (!OpenClipboardWithRetry()) return false;
            try
            {
                EmptyClipboard();
                int bytes = (text.Length + 1) * 2;
                IntPtr hGlobal = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes);
                if (hGlobal == IntPtr.Zero) return false;
                IntPtr ptr = GlobalLock(hGlobal);
                if (ptr == IntPtr.Zero) { GlobalFree(hGlobal); return false; }
                try
                {
                    Marshal.Copy(text.ToCharArray(), 0, ptr, text.Length);
                    Marshal.WriteInt16(ptr, text.Length * 2, 0);
                }
                finally { GlobalUnlock(hGlobal); }

                if (SetClipboardData(CF_UNICODETEXT, hGlobal) == IntPtr.Zero)
                {
                    GlobalFree(hGlobal);
                    return false;
                }
                return true;
            }
            finally { CloseClipboard(); }
        }

        public static bool ClearClipboard()
        {
            if (!OpenClipboardWithRetry()) return false;
            try { return EmptyClipboard(); }
            finally { CloseClipboard(); }
        }

        public static IntPtr MakeLParam(int low, int high)
        {
            return new IntPtr((high << 16) | (low & 0xFFFF));
        }

        public static IntPtr MakeWParam(int low, int high)
        {
            return new IntPtr((high << 16) | (low & 0xFFFF));
        }
    }
}
