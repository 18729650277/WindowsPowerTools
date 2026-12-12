using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 窗口反捕获服务：把「当前前台（激活）窗口」在「捕获时排除 / 恢复正常」之间切换，
    /// 并在窗口四周绘制一圈提示边框。
    ///
    /// 真正生效的是 <c>SetWindowDisplayAffinity</c>（WDA_EXCLUDEFROMCAPTURE / WDA_NONE），
    /// 它只能由窗口所属进程调用，所以由 <see cref="AntiCaptureInjector"/> 负责注入 DLL 完成。
    /// 边框与「快捷键置顶窗口」一样是独立的 Win32 浮层窗口。
    /// </summary>
    internal sealed class AntiCaptureService : IDisposable
    {
        private readonly Dictionary<nint, AntiCaptureOverlay> _applied = new();
        private bool _disposed;

        /// <summary>当前处于反捕获状态的窗口数量。</summary>
        public int AppliedCount => _applied.Count;

        /// <summary>切换结果：注入并绘制边框成功 / 已取消 / 注入失败。</summary>
        public enum ToggleResult
        {
            Failed,
            Enabled,
            Disabled,
        }

        /// <summary>把当前前台窗口在「反捕获 / 取消反捕获」之间切换，并返回三种结果之一。</summary>
        public ToggleResult ToggleForegroundWindow()
        {
            nint target = GetForegroundWindow();
            if (target == 0 || !IsWindow(target) || IsShellWindow(target))
            {
                AppLog.Error("反捕获失败：步骤=获取前台窗口，没有可操作的前台窗口（桌面 / 任务栏不支持）");
                return ToggleResult.Failed;
            }

            return Toggle(target);
        }

        private ToggleResult Toggle(nint target)
        {
            if (_applied.TryGetValue(target, out AntiCaptureOverlay? existing))
            {
                existing.Dispose();
                _applied.Remove(target);

                AntiCaptureInjector.SetDisplayAffinity(target, false);
                AppLog.Operation($"取消反捕获：0x{target:X}，{AntiCaptureInjector.DescribeWindow(target)}");
                return ToggleResult.Disabled;
            }

            // 先确认反捕获得以生效，再画边框；否则会出现「有边框但截得了」的假象
            if (!AntiCaptureInjector.SetDisplayAffinity(target, true))
            {
                AppLog.Error($"反捕获注入失败：0x{target:X}，{AntiCaptureInjector.DescribeWindow(target)}");
                return ToggleResult.Failed;
            }

            var overlay = new AntiCaptureOverlay(target);
            _applied[target] = overlay;
            overlay.Update();
            AppLog.Operation($"开启反捕获：0x{target:X}，{AntiCaptureInjector.DescribeWindow(target)}");
            return ToggleResult.Enabled;
        }

        /// <summary>跟随目标窗口的位置 / 大小，并清理已经关闭的窗口。由定时器驱动。</summary>
        public void UpdateAll()
        {
            if (_applied.Count == 0)
            {
                return;
            }

            var closed = new List<nint>();

            foreach (KeyValuePair<nint, AntiCaptureOverlay> pair in _applied)
            {
                if (!IsWindow(pair.Key))
                {
                    closed.Add(pair.Key);
                    continue;
                }

                pair.Value.Update();
            }

            foreach (nint hwnd in closed)
            {
                _applied[hwnd].Dispose();
                _applied.Remove(hwnd);
            }
        }

        /// <summary>边框粗细 / 颜色 / 圆角变化后重建所有浮层。</summary>
        public void RefreshAppearance()
        {
            foreach (AntiCaptureOverlay overlay in _applied.Values)
            {
                overlay.RefreshAppearance();
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            foreach (KeyValuePair<nint, AntiCaptureOverlay> pair in _applied)
            {
                pair.Value.Dispose();

                // 程序退出时恢复目标窗口的捕获状态，避免留下「没有边框但截不了」的窗口
                AntiCaptureInjector.SetDisplayAffinity(pair.Key, false);
            }

            _applied.Clear();
        }

        /// <summary>桌面 / 任务栏这类窗口不适合作为反捕获目标。</summary>
        private static bool IsShellWindow(nint hwnd)
        {
            var buffer = new char[64];
            int length = GetClassNameW(hwnd, buffer, buffer.Length);
            string className = new(buffer, 0, Math.Max(length, 0));

            return className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
        }

        // ------------------------------------------------------------------
        // 边框浮层
        // ------------------------------------------------------------------

        private sealed class AntiCaptureOverlay : IDisposable
        {
            private const int WsPopup = unchecked((int)0x80000000);
            private const int WsExTransparent = 0x00000020;
            private const int WsExToolWindow = 0x00000080;
            private const int WsExLayered = 0x00080000;
            private const int WsExNoActivate = 0x08000000;

            private const uint SwpNoMove = 0x0002;
            private const uint SwpNoSize = 0x0001;
            private const uint SwpNoZOrder = 0x0004;
            private const uint SwpNoActivate = 0x0010;
            private const uint SwpShowWindow = 0x0040;

            private const int WmPaint = 0x000F;
            private const int WmEraseBkgnd = 0x0014;

            private const int LwaAlpha = 0x00000002;
            private const int RgnDiff = 4;

            /// <summary>DWMWA_EXTENDED_FRAME_BOUNDS：取不含隐形调整边框的可视范围。</summary>
            private const int DwmaExtendedFrameBounds = 9;

            private static readonly Dictionary<nint, AntiCaptureOverlay> Instances = new();
            private static bool _classRegistered;

            private readonly nint _target;
            private readonly WindowProcDelegate _proc; // 保活
            private nint _hwnd;
            private int _lastWidth;
            private int _lastHeight;
            private bool _isTopmost;
            private bool _disposed;

            public AntiCaptureOverlay(nint target)
            {
                _target = target;
                _proc = WindowProcess;

                EnsureClassRegistered();

                // hWndParent 指定目标窗口 = 以目标窗口为 owner：
                // 系统自动保证边框永远紧贴在自己窗口的正上方，并随其最小化 / 关闭联动
                _hwnd = CreateWindowExW(
                    WsExTransparent | WsExToolWindow | WsExLayered | WsExNoActivate,
                    OverlayClassName,
                    "AntiCaptureBorder",
                    WsPopup,
                    0, 0, 0, 0,
                    _target, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);

                if (_hwnd == IntPtr.Zero)
                {
                    return;
                }

                Instances[_hwnd] = this;

                // 分层窗口默认全透明，必须显式给一个不透明度才会显示
                SetLayeredWindowAttributes(_hwnd, 0, 255, LwaAlpha);
            }

            /// <summary>跟随目标窗口：重算位置、大小与「回」字形区域。</summary>
            public void Update()
            {
                if (_disposed || _hwnd == IntPtr.Zero)
                {
                    return;
                }

                if (!IsWindowVisible(_target) || IsIconic(_target) || !TryGetBounds(_target, out Rect bounds))
                {
                    ShowWindow(_hwnd, SwHide);
                    return;
                }

                int t = (int)Math.Round(AppSettings.AntiCaptureBorderThickness);

                int width = bounds.Right - bounds.Left + (2 * t);
                int height = bounds.Bottom - bounds.Top + (2 * t);

                if (t <= 0 || width <= 0 || height <= 0)
                {
                    ShowWindow(_hwnd, SwHide);
                    return;
                }

                // 参与全局层叠顺序：粗边框在下、细边框在上
                BorderOverlayZOrder.Register(_hwnd, _target, t);

                // 目标窗口是置顶窗口时，边框才跟着置顶
                _isTopmost = BorderOverlayZOrder.SyncTopmost(_hwnd, _target, _isTopmost);

                if (width != _lastWidth || height != _lastHeight)
                {
                    ApplyFrameRegion(width, height, t);
                    _lastWidth = width;
                    _lastHeight = height;
                }

                // 层级由 owner 关系自动维护，这里只负责移动 / 改大小
                SetWindowPos(
                    _hwnd, IntPtr.Zero,
                    bounds.Left - t, bounds.Top - t, width, height,
                    SwpNoZOrder | SwpNoActivate | SwpShowWindow);
            }

            /// <summary>颜色 / 粗细 / 圆角变化后重画。</summary>
            public void RefreshAppearance()
            {
                if (_disposed || _hwnd == IntPtr.Zero)
                {
                    return;
                }

                // 强制下次 Update 重算区域，同时立刻重绘颜色
                _lastWidth = 0;
                _lastHeight = 0;
                Update();
                InvalidateRect(_hwnd, IntPtr.Zero, true);
            }

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;

                if (_hwnd != IntPtr.Zero)
                {
                    BorderOverlayZOrder.Unregister(_hwnd);
                    Instances.Remove(_hwnd);

                    // 目标窗口关闭时系统会连带销毁被拥有的浮层，先确认还活着
                    if (IsWindow(_hwnd))
                    {
                        DestroyWindow(_hwnd);
                    }

                    _hwnd = IntPtr.Zero;
                }
            }

            private void ApplyFrameRegion(int width, int height, int thickness)
            {
                int radius = Math.Max(0, (int)Math.Round(AppSettings.AntiCaptureBorderCornerRadius));

                // CreateRoundRectRgn 的椭圆参数是圆角「直径」，故取半径的两倍；
                // 内圈半径要扣掉边框厚度，避免内圆角大于外圆角。
                int outerDiameter = radius * 2;
                int innerDiameter = Math.Max(0, radius - thickness) * 2;

                nint outer = CreateRoundRectRgn(0, 0, width, height, outerDiameter, outerDiameter);
                nint inner = CreateRoundRectRgn(
                    thickness, thickness, width - thickness, height - thickness,
                    innerDiameter, innerDiameter);

                CombineRgn(outer, outer, inner, RgnDiff);
                DeleteObject(inner);

                // 成功后区域归系统所有，不要再删
                if (SetWindowRgn(_hwnd, outer, true) == 0)
                {
                    DeleteObject(outer);
                }
            }

            private void Paint(nint hwnd)
            {
                nint hdc = BeginPaint(hwnd, out PaintStruct ps);

                GetClientRect(hwnd, out Rect rect);
                nint brush = CreateSolidBrush(ToColorRef(AppSettings.AntiCaptureBorderColor));
                FillRect(hdc, ref rect, brush);
                DeleteObject(brush);

                EndPaint(hwnd, ref ps);
            }

            private nint WindowProcess(nint hWnd, uint message, nint wParam, nint lParam)
            {
                switch (message)
                {
                    case WmEraseBkgnd:
                        // 背景统一交给 WM_PAINT 填充，避免闪烁
                        return 1;
                    case WmPaint:
                        Paint(hWnd);
                        return IntPtr.Zero;
                }

                return DefWindowProcW(hWnd, message, wParam, lParam);
            }

            private static void EnsureClassRegistered()
            {
                if (_classRegistered)
                {
                    return;
                }

                var wndClass = new WindowClass
                {
                    lpfnWndProc = StaticWindowProcess,
                    hInstance = GetModuleHandle(null),
                    lpszClassName = OverlayClassName,
                };

                RegisterClassW(ref wndClass);
                _classRegistered = true;
            }

            /// <summary>类窗口过程是静态的，按句柄找到实例再转发。</summary>
            private static nint StaticWindowProcess(nint hWnd, uint message, nint wParam, nint lParam)
            {
                if (Instances.TryGetValue(hWnd, out AntiCaptureOverlay? overlay))
                {
                    return overlay.WindowProcess(hWnd, message, wParam, lParam);
                }

                return DefWindowProcW(hWnd, message, wParam, lParam);
            }

            private static bool TryGetBounds(nint hwnd, out Rect bounds)
            {
                // DWM 扩展边框才是用户看到的范围（GetWindowRect 会多出不可见的调整边缘）
                if (DwmGetWindowAttribute(hwnd, DwmaExtendedFrameBounds, out bounds, Marshal.SizeOf<Rect>()) == 0)
                {
                    return true;
                }

                return GetWindowRect(hwnd, out bounds);
            }

            private static uint ToColorRef(string hexColor)
            {
                try
                {
                    string value = hexColor.Trim().TrimStart('#');
                    byte r = Convert.ToByte(value.Substring(0, 2), 16);
                    byte g = Convert.ToByte(value.Substring(2, 2), 16);
                    byte b = Convert.ToByte(value.Substring(4, 2), 16);

                    // COLORREF 为 0x00BBGGRR
                    return (uint)(r | (g << 8) | (b << 16));
                }
                catch
                {
                    return 0x00FFFFFF; // 白色
                }
            }
        }

        // ------------------------------------------------------------------
        // Win32 互操作
        // ------------------------------------------------------------------

        private const string OverlayClassName = "WindowsPowerTools.AntiCaptureBorder";
        private const int SwHide = 0;

        private delegate nint WindowProcDelegate(nint hWnd, uint msg, nint wParam, nint lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WindowClass
        {
            public uint style;
            public WindowProcDelegate lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public nint hInstance;
            public nint hIcon;
            public nint hCursor;
            public nint hbrBackground;
            public string? lpszMenuName;
            public string lpszClassName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PaintStruct
        {
            public nint hdc;
            public bool fErase;
            public Rect rcPaint;
            public bool fRestore;
            public bool fIncUpdate;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
            public byte[] rgbReserved;
        }

        [DllImport("user32.dll")]
        private static extern nint GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool IsWindow(nint hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(nint hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(nint hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassNameW(nint hWnd, char[] lpClassName, int nMaxCount);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(nint hWnd, out Rect lpRect);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(nint hWnd, out Rect lpRect);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out Rect value, int size);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern ushort RegisterClassW(ref WindowClass lpWndClass);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint CreateWindowExW(
            int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
            int x, int y, int nWidth, int nHeight,
            nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(nint hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(nint hWnd, int nCmdShow);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern nint DefWindowProcW(nint hWnd, uint msg, nint wParam, nint lParam);

        [DllImport("user32.dll")]
        private static extern bool SetLayeredWindowAttributes(nint hwnd, uint crKey, byte bAlpha, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool InvalidateRect(nint hWnd, nint lpRect, bool bErase);

        [DllImport("user32.dll")]
        private static extern nint BeginPaint(nint hWnd, out PaintStruct lpPaint);

        [DllImport("user32.dll")]
        private static extern bool EndPaint(nint hWnd, ref PaintStruct lpPaint);

        [DllImport("user32.dll")]
        private static extern int FillRect(nint hDC, ref Rect lprc, nint hbr);

        [DllImport("gdi32.dll")]
        private static extern nint CreateSolidBrush(uint color);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(nint hObject);

        [DllImport("gdi32.dll")]
        private static extern nint CreateRoundRectRgn(int x1, int y1, int x2, int y2, int nWidthEllipse, int nHeightEllipse);

        [DllImport("gdi32.dll")]
        private static extern int CombineRgn(nint hrgnDest, nint hrgnSrc1, nint hrgnSrc2, int fnCombineMode);

        [DllImport("user32.dll")]
        private static extern int SetWindowRgn(nint hWnd, nint hRgn, bool bRedraw);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern nint GetModuleHandle(string? lpModuleName);
    }
}
