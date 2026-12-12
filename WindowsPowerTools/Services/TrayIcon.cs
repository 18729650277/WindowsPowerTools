using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 系统托盘图标（通知区域图标）。
    ///
    /// 直接使用 Shell_NotifyIcon + 自建 Win32 消息窗口实现：
    /// - 不依赖第三方 NuGet 包；
    /// - 不使用 WinForms，因为 WinForms 的 Control 会与 WinUI 3 在同一线程上的
    ///   XAML / Dispatcher 初始化冲突，导致启动时在 Microsoft.UI.Xaml.dll 中
    ///   以 0xC000027B 崩溃（本机复现并确认）。
    ///
    /// 交互约定：
    /// - 单击 / 双击左键 —— 显示 / 激活主窗口（<see cref="Clicked"/>）；
    /// - 右键单击   —— 弹出右键菜单（默认只有「关闭」，<see cref="AddCommand"/>）；
    /// - 悬停       —— 显示提示文字。
    ///
    /// 所有 Win32 调用都在创建时所在线程（UI 线程）上进行，消息由该线程已有的
    /// WinUI 消息循环派发到本窗口过程，无需自建消息循环。
    /// </summary>
    internal sealed class TrayIcon : IDisposable
    {
        // 接收托盘回调消息用的自定义消息号。从 WM_APP 段取值，避免与系统消息（如 WM_LBUTTONUP）语义冲突。
        private const int TrayCallbackMessage = 0x8000 + 1;

        private const int WmLButtonUp = 0x0202;
        private const int WmLButtonDblClk = 0x0203;
        private const int WmRButtonUp = 0x0205;
        private const int WmContextMenu = 0x007B;

        private const int NimAdd = 0x00000000;
        private const int NimModify = 0x00000001;
        private const int NimDelete = 0x00000002;
        private const int NifMessage = 0x00000001;
        private const int NifIcon = 0x00000002;
        private const int NifTip = 0x00000004;
        private const int NifInfo = 0x00000010;

        /// <summary>气泡图标：信息。</summary>
        private const int NiifInfo = 0x00000001;

        private const int MfString = 0x00000000;
        private const int MfSeparator = 0x00000800;
        private const int TpmRightButton = 0x0002;
        private const int TpmReturnCmd = 0x0100;

        private readonly IntPtr _hwnd;
        private readonly uint _taskbarCreatedMessage;
        private readonly IntPtr _iconHandle;
        private readonly List<TrayCommand> _commands = new();
        private readonly WindowProcDelegate _windowProc; // 字段持有委托，避免被 GC 回收

        private bool _added;
        private bool _disposed;

        /// <summary>单击或双击托盘图标时触发（两者都用于显示 / 激活主窗口）。</summary>
        public event Action? Clicked;

        public TrayIcon(string tooltip)
        {
            Tooltip = tooltip;
            _windowProc = WindowProcess;
            _taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");
            _iconHandle = LoadAppIconHandle();

            Log($"ctor: pid={Environment.ProcessId} exe={Environment.ProcessPath} " +
                $"TaskbarCreated=0x{_taskbarCreatedMessage:X} iconHandle=0x{_iconHandle:X}");

            // 先提升再注册：explorer 在收到注册请求时读取该设置，这样图标直接显示在任务栏上
            PromoteOnTaskbar();

            // 创建一个不可见的消息窗口，专用于接收托盘与 Shell 回调
            var wndClass = new WindowClass
            {
                lpfnWndProc = _windowProc,
                hInstance = GetModuleHandle(null),
                lpszClassName = "WindowsPowerToolsTraySink",
            };
            ushort atom = RegisterClassW(ref wndClass);
            if (atom == 0)
            {
                Log($"RegisterClassW 失败，GetLastError={Marshal.GetLastWin32Error()}");
                throw new InvalidOperationException("注册托盘消息窗口类失败。");
            }

            Log($"RegisterClassW OK atom={atom}");

            // 这里刻意使用「隐藏的顶层窗口」而不是 HWND_MESSAGE 消息窗口：
            // 消息窗口收不到 TaskbarCreated 这类广播消息，资源管理器重启后图标就再也回不来；
            // 也不能成为前台窗口，右键菜单点击别处时不会自动关闭。
            // WS_POPUP + 不带 WS_VISIBLE 即为不可见顶层窗口。
            const int WsPopup = unchecked((int)0x80000000);
            _hwnd = CreateWindowExW(
                0, wndClass.lpszClassName, "TraySink",
                WsPopup, 0, 0, 0, 0,
                IntPtr.Zero, IntPtr.Zero, wndClass.hInstance, IntPtr.Zero);

            if (_hwnd == IntPtr.Zero)
            {
                Log($"CreateWindowExW 失败，GetLastError={Marshal.GetLastWin32Error()}");
                throw new InvalidOperationException("创建托盘消息窗口失败。");
            }

            Log($"CreateWindowExW OK hwnd=0x{_hwnd:X}");

            var data = CreateData();
            data.uFlags = NifMessage | NifIcon | NifTip;
            data.uCallbackMessage = TrayCallbackMessage;
            data.hIcon = _iconHandle;
            data.szTip = tooltip;
            _added = Shell_NotifyIcon(NimAdd, ref data);

            Log($"Shell_NotifyIcon(NIM_ADD) => {_added} cbSize={data.cbSize} " +
                $"uID={data.uID} hIcon=0x{data.hIcon:X} lastError={Marshal.GetLastWin32Error()}");

            // 反查 Shell 是否真的记住了这个图标，以及它被放在哪个屏幕位置
            var id = new NotifyIconIdentifier
            {
                cbSize = Marshal.SizeOf<NotifyIconIdentifier>(),
                hWnd = _hwnd,
                uID = 1,
            };
            int hr = Shell_NotifyIconGetRect(ref id, out Rect rect);
            Log($"Shell_NotifyIconGetRect hr=0x{hr:X8} " +
                $"rect=({rect.Left},{rect.Top},{rect.Right},{rect.Bottom})");
        }

        /// <summary>诊断日志：排查托盘图标等问题时使用，仅在「调试」日志等级写入 app.log。</summary>
        internal static void Log(string message) => AppLog.Debug(message);

        /// <summary>
        /// 把本程序的托盘图标设为「常驻任务栏」。
        ///
        /// Windows 11 默认把新注册的托盘图标收进任务栏的「隐藏的图标」溢出区，用户往往找不到。
        /// explorer 把每个图标的显示状态记在 HKCU\Control Panel\NotifyIconSettings 下，
        /// 其中 IsPromoted=1 表示直接显示在任务栏上。这里在注册图标之前把它置 1，
        /// explorer 处理注册请求时读到的就是「已提升」。首次运行时该子键尚不存在，下次启动生效。
        /// </summary>
        private static void PromoteOnTaskbar()
        {
            try
            {
                string exePath = Environment.ProcessPath ?? string.Empty;
                if (exePath.Length == 0)
                {
                    return;
                }

                using RegistryKey? root = Registry.CurrentUser.OpenSubKey(
                    @"Control Panel\NotifyIconSettings", writable: true);
                if (root is null)
                {
                    Log("不存在 NotifyIconSettings，跳过提升");
                    return;
                }

                foreach (string subName in root.GetSubKeyNames())
                {
                    using RegistryKey? key = root.OpenSubKey(subName, writable: true);
                    if (key is null)
                    {
                        continue;
                    }

                    if (key.GetValue("ExecutablePath") as string != exePath)
                    {
                        continue;
                    }

                    key.SetValue("IsPromoted", 1, RegistryValueKind.DWord);
                    Log($"已设为常驻任务栏：子键 {subName}");
                    return;
                }

                Log("NotifyIconSettings 尚无本程序条目，本次跳过提升（下次启动生效）");
            }
            catch (Exception ex)
            {
                Log("PromoteOnTaskbar 失败：" + ex.Message);
            }
        }

        /// <summary>悬停提示文字。</summary>
        public string Tooltip { get; set; } = string.Empty;

        /// <summary>
        /// 注册一项右键菜单命令（Id 为 0 表示分隔线）。
        /// <paramref name="text"/> 为委托而非字符串，这样语言切换后菜单文案能实时更新。
        /// </summary>
        public void AddCommand(int id, Func<string> text, Action action)
        {
            _commands.Add(new TrayCommand(id, text, action));
        }

        /// <summary>刷新图标与提示文字（语言切换后调用）。</summary>
        public void Refresh()
        {
            if (_disposed || !_added)
            {
                return;
            }

            var data = CreateData();
            data.uFlags = NifIcon | NifTip;
            data.hIcon = _iconHandle;
            data.szTip = Tooltip;
            Shell_NotifyIcon(NimModify, ref data);
        }

        /// <summary>
        /// 弹出托盘气泡提示（全局唤醒查词结果用，不激活主界面）。
        /// <paramref name="text"/> 超过 255 字符会被截断，因为通知结构体字段长度固定。
        /// </summary>
        public void ShowBalloon(string title, string text)
        {
            if (_disposed || !_added)
            {
                return;
            }

            var data = CreateData();
            data.uFlags = NifInfo;
            data.szInfoTitle = Truncate(title, 63);
            data.szInfo = Truncate(text, 255);
            data.dwInfoFlags = NiifInfo;
            Shell_NotifyIcon(NimModify, ref data);
        }

        private static string Truncate(string text, int maxLength) =>
            string.IsNullOrEmpty(text) || text.Length <= maxLength ? text ?? string.Empty : text[..maxLength] + "…";

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            if (_added)
            {
                var data = CreateData();
                Shell_NotifyIcon(NimDelete, ref data);
                _added = false;
            }

            if (_hwnd != IntPtr.Zero)
            {
                DestroyWindow(_hwnd);
            }
        }

        private NotifyIconData CreateData() => new()
        {
            cbSize = Marshal.SizeOf<NotifyIconData>(),
            hWnd = _hwnd,
            uID = 1,
            szTip = string.Empty,
            szInfo = string.Empty,
            szInfoTitle = string.Empty,
        };

        private IntPtr WindowProcess(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam)
        {
            if (message == TrayCallbackMessage)
            {
                switch ((int)lParam)
                {
                    // 单击与双击都用于显示 / 激活主窗口：
                    // 双击的消息序列里本身就包含一次 WM_LBUTTONUP，因此这里统一处理即可。
                    case WmLButtonUp:
                    case WmLButtonDblClk:
                        Clicked?.Invoke();
                        return IntPtr.Zero;
                    case WmRButtonUp:
                    case WmContextMenu:
                        ShowContextMenu(hWnd);
                        return IntPtr.Zero;
                }
            }
            else if (_taskbarCreatedMessage != 0 && message == _taskbarCreatedMessage)
            {
                // 资源管理器重启后重新注册图标
                var data = CreateData();
                data.uFlags = NifMessage | NifIcon | NifTip;
                data.uCallbackMessage = TrayCallbackMessage;
                data.hIcon = _iconHandle;
                data.szTip = Tooltip;
                _added = Shell_NotifyIcon(NimAdd, ref data);
                return IntPtr.Zero;
            }

            return DefWindowProcW(hWnd, message, wParam, lParam);
        }

        private void ShowContextMenu(IntPtr hWnd)
        {
            IntPtr menu = CreatePopupMenu();
            if (menu == IntPtr.Zero)
            {
                return;
            }

            try
            {
                foreach (TrayCommand command in _commands)
                {
                    if (command.Id == 0)
                    {
                        AppendMenu(menu, MfSeparator, UIntPtr.Zero, null);
                    }
                    else
                    {
                        AppendMenu(menu, MfString, (UIntPtr)(uint)command.Id, command.Text());
                    }
                }

                GetCursorPos(out Point pt);

                // 必须先 SetForegroundWindow，否则菜单点击外部时不会自动关闭
                SetForegroundWindow(hWnd);

                int selected = (int)TrackPopupMenuEx(
                    menu, TpmRightButton | TpmReturnCmd, pt.X, pt.Y, hWnd, IntPtr.Zero);

                if (selected != 0)
                {
                    foreach (TrayCommand command in _commands)
                    {
                        if (command.Id == selected)
                        {
                            command.Action();
                            return;
                        }
                    }
                }

                PostMessage(hWnd, 0, IntPtr.Zero, IntPtr.Zero);
            }
            finally
            {
                DestroyMenu(menu);
            }
        }

        /// <summary>取出可执行文件自身的图标作为托盘图标，失败时回退到系统默认图标。</summary>
        private static IntPtr LoadAppIconHandle()
        {
            string exePath = Environment.ProcessPath ?? string.Empty;
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            {
                try
                {
                    exePath = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName ?? string.Empty;
                }
                catch
                {
                    exePath = string.Empty;
                }
            }

            // 注意：ExtractIcon 的第三个参数是图标索引（0 = 第一个图标），并非图标尺寸，
            // 传尺寸只会取到不存在的索引，必须用 0 才是可执行文件自身的图标。
            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
            {
                IntPtr icon = ExtractIcon(IntPtr.Zero, exePath, 0);
                if (icon != IntPtr.Zero && icon != new IntPtr(1))
                {
                    return icon;
                }
            }

            return LoadIcon(IntPtr.Zero, 32512); // IDI_APPLICATION
        }

        /// <summary>托盘右键菜单中的一项（Id 为 0 表示分隔线；Text 为实时求值的文案提供者）。</summary>
        private sealed record TrayCommand(int Id, Func<string> Text, Action Action);

        // ------------------------------------------------------------------
        // Win32 互操作
        // ------------------------------------------------------------------
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NotifyIconData
        {
            public int cbSize;
            public IntPtr hWnd;
            public uint uID;
            public uint uFlags;
            public uint uCallbackMessage;
            public IntPtr hIcon;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szTip;

            public uint dwState;
            public uint dwStateMask;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string szInfo;

            public uint uVersion;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string szInfoTitle;

            public uint dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NotifyIconIdentifier
        {
            public int cbSize;
            public IntPtr hWnd;
            public uint uID;
            public Guid guidItem;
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
        private struct Point
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WindowClass
        {
            public uint style;
            public WindowProcDelegate lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string? lpszMenuName;
            public string lpszClassName;
        }

        private delegate IntPtr WindowProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Shell_NotifyIcon(int dwMessage, ref NotifyIconData lpData);

        [DllImport("shell32.dll")]
        private static extern int Shell_NotifyIconGetRect(ref NotifyIconIdentifier identifier, out Rect iconLocation);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterWindowMessage(string lpString);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern ushort RegisterClassW(ref WindowClass lpWndClass);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowExW(
            int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
            int x, int y, int nWidth, int nHeight,
            IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string? lpModuleName);

        [DllImport("user32.dll")]
        private static extern IntPtr CreatePopupMenu();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool AppendMenu(IntPtr hMenu, int uFlags, UIntPtr uIDNewItem, string? lpNewItem);

        [DllImport("user32.dll")]
        private static extern bool DestroyMenu(IntPtr hMenu);

        [DllImport("user32.dll")]
        private static extern IntPtr TrackPopupMenuEx(IntPtr hMenu, int uFlags, int x, int y, IntPtr hWnd, IntPtr lptpm);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out Point lpPoint);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr ExtractIcon(IntPtr hInst, string lpszExeFileName, int nIconIndex);

        [DllImport("user32.dll")]
        private static extern IntPtr LoadIcon(IntPtr hInstance, int lpIconName);
    }
}
