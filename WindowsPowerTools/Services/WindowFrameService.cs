using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 去掉 WinUI 3 全局弹窗的系统边框与标题栏。
    /// WinAppSDK 未提供公开 API，这里直接调整窗口样式并刷新非客户区。
    /// </summary>
    internal static class WindowFrameService
    {
        private const int GwlStyle = -16;
        private const long WsCaption = 0x00C00000L;   // 标题栏 + 边框
        private const long WsThickFrame = 0x00040000L; // 可调整大小的厚边框
        private const long WsBorder = 0x00800000L;

        private const uint SwpNoSize = 0x0001;
        private const uint SwpNoMove = 0x0002;
        private const uint SwpNoZOrder = 0x0004;
        private const uint SwpFrameChanged = 0x0020;

        public static void RemoveBorder(Window window)
        {
            try
            {
                nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
                if (hwnd == 0)
                {
                    return;
                }

                long style = GetWindowLongPtrW(hwnd, GwlStyle).ToInt64();
                style &= ~(WsCaption | WsThickFrame | WsBorder);
                SetWindowLongPtrW(hwnd, GwlStyle, (nint)style);
                SetWindowPos(hwnd, 0, 0, 0, 0, 0,
                    SwpNoMove | SwpNoSize | SwpNoZOrder | SwpFrameChanged);
            }
            catch (Exception ex)
            {
                AppLog.Error("去除窗口边框失败", ex);
            }
        }

        /// <summary>当前窗口的 DPI 缩放比例（96 DPI = 1.0）。</summary>
        public static double GetDpiScale(Window window)
        {
            try
            {
                nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
                if (hwnd == 0)
                {
                    return 1.0;
                }

                uint dpi = GetDpiForWindow(hwnd);
                return dpi > 0 ? dpi / 96.0 : 1.0;
            }
            catch
            {
                return 1.0;
            }
        }

        /// <summary>让无边框窗口保留 Windows 11 的圆角效果。</summary>
        public static void ApplyRoundedCorners(Window window)
        {
            try
            {
                nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
                if (hwnd == 0)
                {
                    return;
                }

                // DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWCP_ROUND = 2
                int preference = 2;
                DwmSetWindowAttribute(hwnd, 33, ref preference, sizeof(int));
            }
            catch
            {
                // Windows 10 等不支持时忽略
            }
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(
            nint hwnd, int attribute, ref int value, int size);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(nint hwnd);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
        private static extern nint GetWindowLongPtrW(nint hwnd, int index);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
        private static extern nint SetWindowLongPtrW(nint hwnd, int index, nint value);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(
            nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);
    }
}
