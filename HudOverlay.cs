using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace GbfrDbgQuestWatch
{
    /// <summary>
    /// 游戏内透明覆盖层 HUD：显示 Boss 血量（简化单位）与百分比。
    /// 用原生 Win32 分层窗口实现，不依赖 WPF/WinForms，也不碰游戏自身的 UI 函数。
    /// 窗口特性：置顶、无边框、点击穿透、黑色背景做透明色键。
    /// </summary>
    internal static class HudOverlay
    {
        // ── Win32 常量 ──
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WS_POPUP = unchecked((int)0x80000000);
        private const uint LWA_COLORKEY = 0x00000001;
        private const uint LWA_ALPHA = 0x00000002;
        private const int WM_PAINT = 0x000F;
        private const int WM_TIMER = 0x0113;
        private const int WM_DESTROY = 0x0002;
        private const int WM_NCHITTEST = 0x0084;
        private const int HTTRANSPARENT = -1;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const int GWL_EXSTYLE = -20;
        private const uint DT_LEFT = 0x0000;
        private const uint DT_SINGLELINE = 0x0020;
        private const uint DT_NOCLIP = 0x0100;
        private const int TRANSPARENT_BKMODE = 1;
        private const uint FW_BOLD = 700;

        // ── P/Invoke ──
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEXW
        {
            public uint cbSize;
            public uint style;
            public IntPtr lpfnWndProc;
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
            public int ptX;
            public int ptY;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int left, top, right, bottom;
        }

        private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);
        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateWindowExW(int dwExStyle, string lpClassName, string lpWindowName,
            int dwStyle, int x, int y, int nWidth, int nHeight,
            IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);
        [DllImport("user32.dll")]
        private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG lpMsg);
        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessageW(ref MSG lpMsg);
        [DllImport("user32.dll")]
        private static extern void PostQuitMessage(int nExitCode);
        [DllImport("user32.dll")]
        private static extern IntPtr SetTimer(IntPtr hWnd, IntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);
        [DllImport("user32.dll")]
        private static extern bool KillTimer(IntPtr hWnd, IntPtr uIDEvent);
        [DllImport("user32.dll")]
        private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);
        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);
        [DllImport("user32.dll")]
        private static extern int FillRect(IntPtr hDC, ref RECT lprc, IntPtr hbr);
        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateSolidBrush(uint crColor);
        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFontW(int cHeight, int cWidth, int cEscapement, int cOrientation,
            int cWeight, uint bItalic, uint bUnderline, uint bStrikeOut, uint iCharSet, uint iOutPrecision,
            uint iClipPrecision, uint iQuality, uint iPitchAndFamily, string pszFaceName);
        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
        [DllImport("gdi32.dll")]
        private static extern bool SetTextColor(IntPtr hdc, uint crColor);
        [DllImport("gdi32.dll")]
        private static extern int SetBkMode(IntPtr hdc, int mode);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool TextOutW(IntPtr hdc, int x, int y, string lpString, int cchString);
        [DllImport("user32.dll")]
        private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

        private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

        // ── 状态 ──
        private static readonly object _lock = new object();
        private static string _line1 = "";
        private static string _line2 = "";
        private static string _line3 = "";
        private static volatile bool _running;
        private static IntPtr _hwnd = IntPtr.Zero;
        private static WndProcDelegate _wndProc;   // 必须保住委托，否则被 GC 回收后回调会崩
        private static int _posX = 40, _posY = 120;
        private static int _fontSize = 20;
        private static uint _colorNormal = 0x00FFFFFF;   // 白
        private static uint _colorAccent = 0x0000FFFF;   // 黄（BGR）
        private static Thread _thread;
        private static bool _visible = true;

        public static bool IsRunning => _running;

        public static void Start(int posX, int posY, int fontSize)
        {
            if (_running) return;
            _posX = posX;
            _posY = posY;
            _fontSize = Math.Max(10, Math.Min(72, fontSize));
            _running = true;
            _thread = new Thread(ThreadProc)
            {
                IsBackground = true,
                Name = "GbfrQuestHud"
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }

        public static void Stop()
        {
            if (!_running) return;
            _running = false;
            if (_hwnd != IntPtr.Zero)
            {
                try { DestroyWindow(_hwnd); } catch { }
            }
            _hwnd = IntPtr.Zero;
        }

        public static void SetVisible(bool visible)
        {
            _visible = visible;
            if (_hwnd != IntPtr.Zero)
            {
                try
                {
                    SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0,
                        SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | (visible ? SWP_SHOWWINDOW : 0));
                }
                catch { }
            }
        }

        /// <summary>线程安全地更新三行文本。传 null 表示该行不变。</summary>
        public static void SetLines(string l1, string l2, string l3)
        {
            lock (_lock)
            {
                if (l1 != null) _line1 = l1;
                if (l2 != null) _line2 = l2;
                if (l3 != null) _line3 = l3;
            }
        }

        private static void ThreadProc()
        {
            try
            {
                _wndProc = WndProc;
                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEXW)),
                    style = 0,
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                    hInstance = GetModuleHandle(null),
                    hbrBackground = IntPtr.Zero,
                    lpszClassName = "GbfrQuestHudWnd"
                };
                RegisterClassExW(ref wc);

                int width = 520, height = 120;
                _hwnd = CreateWindowExW(
                    WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                    "GbfrQuestHudWnd", "GBFR Quest HUD",
                    WS_POPUP, _posX, _posY, width, height,
                    IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);

                if (_hwnd == IntPtr.Zero) { _running = false; return; }

                SetLayeredWindowAttributes(_hwnd, 0x00000000, 255, LWA_COLORKEY);
                // 防止被 OBS 等采集到（可选，失败忽略）
                try { SetWindowDisplayAffinity(_hwnd, WDA_EXCLUDEFROMCAPTURE); } catch { }
                SetWindowPos(_hwnd, new IntPtr(-1), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
                SetTimer(_hwnd, IntPtr.Zero, 100, IntPtr.Zero);

                while (_running && GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessageW(ref msg);
                }
            }
            catch { }
            finally
            {
                _running = false;
                _hwnd = IntPtr.Zero;
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                switch (msg)
                {
                    case WM_NCHITTEST:
                        return new IntPtr(HTTRANSPARENT);
                    case WM_TIMER:
                        Draw(hWnd);
                        return IntPtr.Zero;
                    case WM_PAINT:
                        Draw(hWnd);
                        return IntPtr.Zero;
                    case WM_DESTROY:
                        PostQuitMessage(0);
                        return IntPtr.Zero;
                }
            }
            catch { }
            return DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        private static void Draw(IntPtr hWnd)
        {
            try
            {
                string l1, l2, l3;
                lock (_lock) { l1 = _line1; l2 = _line2; l3 = _line3; }

                IntPtr hdc = GetDC(hWnd);
                if (hdc == IntPtr.Zero) return;
                try
                {
                    RECT rc;
                    GetClientRect(hWnd, out rc);
                    // 黑色背景 = 透明色键
                    IntPtr br = CreateSolidBrush(0x00000000);
                    FillRect(hdc, ref rc, br);
                    DeleteObject(br);

                    IntPtr font = CreateFontW(_fontSize, 0, 0, 0, (int)FW_BOLD, 0, 0, 0,
                        1, 0, 0, 0, 0, "Microsoft YaHei UI");
                    IntPtr oldFont = SelectObject(hdc, font);
                    SetBkMode(hdc, TRANSPARENT_BKMODE);

                    int y = 4;
                    int lineH = _fontSize + 8;
                    SetTextColor(hdc, _colorAccent);
                    if (!string.IsNullOrEmpty(l1)) TextOutW(hdc, 6, y, l1, l1.Length);
                    y += lineH;
                    SetTextColor(hdc, _colorNormal);
                    if (!string.IsNullOrEmpty(l2)) TextOutW(hdc, 6, y, l2, l2.Length);
                    y += lineH;
                    if (!string.IsNullOrEmpty(l3)) TextOutW(hdc, 6, y, l3, l3.Length);

                    SelectObject(hdc, oldFont);
                    DeleteObject(font);
                }
                finally { ReleaseDC(hWnd, hdc); }
            }
            catch { }
        }
    }
}
