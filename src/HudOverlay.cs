using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;

namespace WinPilot
{
    /// <summary>
    /// Ultra-lightweight native Win32 click-through transparent HUD overlay + global Emergency Kill-Switch (Ctrl+Alt+Esc).
    /// Uses WDA_EXCLUDEFROMCAPTURE so the HUD is visible to humans yet 100% invisible to screenshots and OCR!
    /// Never steals focus, never blocks mouse clicks, zero flicker via UpdateLayeredWindow.
    /// </summary>
    public sealed class HudOverlay : IDisposable
    {
        private const int WM_HOTKEY = 0x0312;
        private const int WM_TIMER = 0x0113;
        private const int WM_DESTROY = 0x0002;
        private const int WM_APP_UPDATE = 0x8001;
        private const int HOTKEY_ID_KILL = 0x5750;
        private const uint MOD_ALT = 0x0001;
        private const uint MOD_CONTROL = 0x0002;
        private const uint VK_ESCAPE = 0x1B;
        private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

        private const int WS_POPUP = unchecked((int)0x80000000);
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const byte AC_SRC_OVER = 0x00;
        private const byte AC_SRC_ALPHA = 0x01;
        private const uint ULW_ALPHA = 0x00000002;

        private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public uint cbSize;
            public uint style;
            public WndProcDelegate lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public NativeWin32.POINT pt;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE { public int cx, cy; }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClassExW(ref WNDCLASSEX lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowExW(
            int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
            int x, int y, int nWidth, int nHeight,
            IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

        [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
        [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG lpMsg);
        [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG lpMsg);
        [DllImport("user32.dll")] private static extern void PostQuitMessage(int nExitCode);
        [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("user32.dll")] private static extern UIntPtr SetTimer(IntPtr hWnd, UIntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);
        [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr hWnd, UIntPtr uIDEvent);
        [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
        [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref NativeWin32.POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref NativeWin32.POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hDC);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hDC);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string lpModuleName);

        private readonly SafetyPolicy _policy;
        private readonly object _stateLock = new object();
        private Thread _uiThread;
        private IntPtr _hwnd;
        private WndProcDelegate _wndProcKeepAlive;
        private volatile bool _disposed;
        private volatile bool _hotkeyRegistered;

        private RectBox _highlightRect;
        private bool _hasHighlight;
        private int _rippleX, _rippleY;
        private bool _hasRipple;
        private string _statusText = "";
        private bool _isAlert;
        private DateTime _hideAtUtc = DateTime.MinValue;

        public bool HotkeyActive { get { return _hotkeyRegistered; } }

        public HudOverlay(SafetyPolicy policy, bool startThread = true)
        {
            _policy = policy;
            if (startThread) StartUiThread();
        }

        private void StartUiThread()
        {
            _uiThread = new Thread(UiThreadMain);
            _uiThread.IsBackground = true;
            _uiThread.SetApartmentState(ApartmentState.STA);
            _uiThread.Name = "WinPilotHUD";
            _uiThread.Start();
        }

        private void UiThreadMain()
        {
            try
            {
                _wndProcKeepAlive = WndProc;
                IntPtr hInst = GetModuleHandleW(null);
                string cls = "WinPilotHudOverlay_" + Environment.TickCount;

                var wc = new WNDCLASSEX
                {
                    cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEX)),
                    lpfnWndProc = _wndProcKeepAlive,
                    hInstance = hInst,
                    lpszClassName = cls
                };
                RegisterClassExW(ref wc);

                RectBox vs = NativeWin32.GetVirtualScreenRect();
                int exStyle = WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                _hwnd = CreateWindowExW(exStyle, cls, "WinPilot HUD", WS_POPUP,
                    vs.Left, vs.Top, Math.Max(1, vs.Width), Math.Max(1, vs.Height),
                    IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);

                if (_hwnd == IntPtr.Zero) return;

                // Invisible to all screen capture & OCR APIs while visible to human eye!
                try { SetWindowDisplayAffinity(_hwnd, WDA_EXCLUDEFROMCAPTURE); } catch { }

                // Register global emergency kill-switch hotkey: Ctrl+Alt+Esc
                _hotkeyRegistered = RegisterHotKey(_hwnd, HOTKEY_ID_KILL, MOD_CONTROL | MOD_ALT, VK_ESCAPE);

                SetTimer(_hwnd, new UIntPtr(1), 250, IntPtr.Zero);

                MSG msg;
                while (GetMessageW(out msg, IntPtr.Zero, 0, 0))
                {
                    TranslateMessage(ref msg);
                    DispatchMessageW(ref msg);
                }
            }
            catch { }
        }

        private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID_KILL)
            {
                bool nowPaused = !_policy.IsPaused;
                _policy.SetPaused(nowPaused, nowPaused ? "hotkey_ctrl_alt_esc" : "");
                if (nowPaused)
                {
                    ShowBanner("WinPilot 已急停暂停 · 再次按 Ctrl+Alt+Esc 恢复", true, 6000);
                }
                else
                {
                    ShowBanner("WinPilot 已恢复运行", false, 1800);
                }
                return IntPtr.Zero;
            }
            if (msg == WM_APP_UPDATE)
            {
                RenderOverlay();
                return IntPtr.Zero;
            }
            if (msg == WM_TIMER)
            {
                bool needHide = false;
                lock (_stateLock)
                {
                    if (!_policy.IsPaused && _hideAtUtc != DateTime.MinValue && DateTime.UtcNow >= _hideAtUtc)
                    {
                        _hasHighlight = false;
                        _hasRipple = false;
                        _statusText = "";
                        _hideAtUtc = DateTime.MinValue;
                        needHide = true;
                    }
                }
                if (needHide) ClearOverlay();
                return IntPtr.Zero;
            }
            if (msg == WM_DESTROY)
            {
                if (_hotkeyRegistered) UnregisterHotKey(hWnd, HOTKEY_ID_KILL);
                KillTimer(hWnd, new UIntPtr(1));
                PostQuitMessage(0);
                return IntPtr.Zero;
            }
            return DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        public void ShowAction(IntPtr targetHwnd, string label, int? pointX = null, int? pointY = null, int durationMs = 1400)
        {
            if (_disposed || _hwnd == IntPtr.Zero || !_policy.HudEnabled) return;
            RectBox r = new RectBox(0, 0, 0, 0);
            bool hasRect = false;
            if (targetHwnd != IntPtr.Zero && NativeWin32.IsWindow(targetHwnd) && !NativeWin32.IsIconic(targetHwnd))
            {
                r = NativeWin32.GetVisibleWindowRect(targetHwnd);
                hasRect = !r.IsEmpty;
            }
            lock (_stateLock)
            {
                _highlightRect = r;
                _hasHighlight = hasRect;
                _hasRipple = pointX.HasValue && pointY.HasValue;
                if (_hasRipple) { _rippleX = pointX.Value; _rippleY = pointY.Value; }
                _statusText = label ?? "WinPilot";
                _isAlert = _policy.IsPaused;
                _hideAtUtc = DateTime.UtcNow.AddMilliseconds(Math.Max(400, durationMs));
            }
            NativeWin32.PostMessageW(_hwnd, WM_APP_UPDATE, IntPtr.Zero, IntPtr.Zero);
        }

        public void ShowBanner(string text, bool isAlert, int durationMs = 2200)
        {
            if (_disposed || _hwnd == IntPtr.Zero) return;
            if (!_policy.HudEnabled && !isAlert) return;
            lock (_stateLock)
            {
                _hasHighlight = false;
                _hasRipple = false;
                _statusText = text ?? "";
                _isAlert = isAlert;
                _hideAtUtc = isAlert && _policy.IsPaused
                    ? DateTime.MaxValue
                    : DateTime.UtcNow.AddMilliseconds(Math.Max(500, durationMs));
            }
            NativeWin32.PostMessageW(_hwnd, WM_APP_UPDATE, IntPtr.Zero, IntPtr.Zero);
        }

        public void Hide()
        {
            if (_disposed || _hwnd == IntPtr.Zero) return;
            lock (_stateLock)
            {
                _hasHighlight = false;
                _hasRipple = false;
                _statusText = "";
                _hideAtUtc = DateTime.MinValue;
            }
            NativeWin32.PostMessageW(_hwnd, WM_APP_UPDATE, IntPtr.Zero, IntPtr.Zero);
        }

        private void ClearOverlay()
        {
            if (_hwnd == IntPtr.Zero) return;
            NativeWin32.ShowWindow(_hwnd, NativeWin32.SW_HIDE);
        }

        private void RenderOverlay()
        {
            if (_hwnd == IntPtr.Zero) return;
            RectBox hl; bool hasHl; bool hasRip; int rx, ry; string text; bool alert;
            lock (_stateLock)
            {
                hl = _highlightRect; hasHl = _hasHighlight;
                hasRip = _hasRipple; rx = _rippleX; ry = _rippleY;
                text = _statusText; alert = _isAlert;
            }

            if (!hasHl && !hasRip && string.IsNullOrEmpty(text))
            {
                ClearOverlay();
                return;
            }

            // Compute minimal dirty bounding rect to keep UpdateLayeredWindow sub-5ms even on 4K!
            RectBox vs = NativeWin32.GetVirtualScreenRect();
            int pillW = Math.Min(680, Math.Max(260, (text != null ? text.Length * 13 : 0) + 120));
            int pillH = 40;
            int pillX = vs.Left + (vs.Width - pillW) / 2;
            int pillY = vs.Top + 18;

            int minX = pillX - 8, minY = pillY - 8, maxX = pillX + pillW + 8, maxY = pillY + pillH + 8;
            if (hasHl)
            {
                minX = Math.Min(minX, hl.Left - 4);
                minY = Math.Min(minY, hl.Top - 4);
                maxX = Math.Max(maxX, hl.Right + 4);
                maxY = Math.Max(maxY, hl.Bottom + 4);
            }
            if (hasRip)
            {
                minX = Math.Min(minX, rx - 32);
                minY = Math.Min(minY, ry - 32);
                maxX = Math.Max(maxX, rx + 32);
                maxY = Math.Max(maxY, ry + 32);
            }
            minX = Math.Max(vs.Left, minX);
            minY = Math.Max(vs.Top, minY);
            maxX = Math.Min(vs.Right, maxX);
            maxY = Math.Min(vs.Bottom, maxY);

            int w = Math.Max(1, maxX - minX);
            int h = Math.Max(1, maxY - minY);

            try
            {
                using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.Clear(Color.Transparent);

                        Color accent = alert ? Color.FromArgb(235, 239, 68, 68) : Color.FromArgb(220, 16, 185, 129);

                        if (hasHl)
                        {
                            int bx = hl.Left - minX;
                            int by = hl.Top - minY;
                            int bw = Math.Max(2, hl.Width - 2);
                            int bh = Math.Max(2, hl.Height - 2);
                            using (var glow = new Pen(Color.FromArgb(90, accent.R, accent.G, accent.B), 7f))
                            using (var border = new Pen(accent, 2.5f))
                            {
                                g.DrawRectangle(glow, bx + 2, by + 2, Math.Max(1, bw - 4), Math.Max(1, bh - 4));
                                g.DrawRectangle(border, bx + 1, by + 1, Math.Max(1, bw - 2), Math.Max(1, bh - 2));
                            }
                        }

                        if (hasRip)
                        {
                            int cx = rx - minX;
                            int cy = ry - minY;
                            using (var outer = new Pen(Color.FromArgb(160, 249, 115, 22), 2.5f))
                            using (var inner = new SolidBrush(Color.FromArgb(220, 239, 68, 68)))
                            {
                                g.DrawEllipse(outer, cx - 18, cy - 18, 36, 36);
                                g.DrawEllipse(outer, cx - 10, cy - 10, 20, 20);
                                g.FillEllipse(inner, cx - 4, cy - 4, 8, 8);
                            }
                        }

                        if (!string.IsNullOrEmpty(text))
                        {
                            string full = alert ? text : (text + "  ·  Ctrl+Alt+Esc 急停");
                            using (var font = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold))
                            {
                                var sz = g.MeasureString(full, font);
                                int bw = Math.Min(w - 16, (int)Math.Ceiling(sz.Width) + 34);
                                int bh = (int)Math.Ceiling(sz.Height) + 14;
                                int px = Math.Max(4, Math.Min(w - bw - 4, (pillX - minX) + (pillW - bw) / 2));
                                int py = Math.Max(4, pillY - minY);

                                using (var path = RoundedRect(px, py, bw, bh, bh / 2))
                                using (var bg = new SolidBrush(alert ? Color.FromArgb(230, 153, 27, 27) : Color.FromArgb(215, 17, 24, 39)))
                                using (var pen = new Pen(accent, 1.5f))
                                using (var dot = new SolidBrush(accent))
                                using (var txtBrush = new SolidBrush(Color.White))
                                {
                                    g.FillPath(bg, path);
                                    g.DrawPath(pen, path);
                                    g.FillEllipse(dot, px + 12, py + (bh - 8) / 2, 8, 8);
                                    g.DrawString(full, font, txtBrush, px + 26, py + 7);
                                }
                            }
                        }
                    }

                    PushBitmapToLayeredWindow(bmp, minX, minY);
                }
            }
            catch { }
        }

        private void PushBitmapToLayeredWindow(Bitmap bmp, int screenX, int screenY)
        {
            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memDc = CreateCompatibleDC(screenDc);
            IntPtr hBitmap = IntPtr.Zero;
            IntPtr oldBitmap = IntPtr.Zero;
            try
            {
                hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
                oldBitmap = SelectObject(memDc, hBitmap);
                var ptDst = new NativeWin32.POINT { X = screenX, Y = screenY };
                var sz = new SIZE { cx = bmp.Width, cy = bmp.Height };
                var ptSrc = new NativeWin32.POINT { X = 0, Y = 0 };
                var blend = new BLENDFUNCTION { BlendOp = AC_SRC_OVER, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = AC_SRC_ALPHA };

                NativeWin32.ShowWindow(_hwnd, NativeWin32.SW_SHOWNOACTIVATE);
                UpdateLayeredWindow(_hwnd, screenDc, ref ptDst, ref sz, memDc, ref ptSrc, 0, ref blend, ULW_ALPHA);
            }
            finally
            {
                if (oldBitmap != IntPtr.Zero) SelectObject(memDc, oldBitmap);
                if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
                DeleteDC(memDc);
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        private static GraphicsPath RoundedRect(int x, int y, int w, int h, int radius)
        {
            int d = Math.Min(radius * 2, Math.Min(w, h));
            var path = new GraphicsPath();
            path.AddArc(x, y, d, d, 180, 90);
            path.AddArc(x + w - d, y, d, d, 270, 90);
            path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            path.AddArc(x, y + h - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public void Dispose()
        {
            _disposed = true;
            if (_hwnd != IntPtr.Zero)
            {
                try { NativeWin32.PostMessageW(_hwnd, NativeWin32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero); } catch { }
                _hwnd = IntPtr.Zero;
            }
        }
    }
}
