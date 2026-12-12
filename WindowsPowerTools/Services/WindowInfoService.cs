using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace WindowsPowerTools.Services
{
    /// <summary>窗口列表中的一项（顶层窗口）。</summary>
    public sealed class WindowInfo : INotifyPropertyChanged
    {
        private ImageSource? _icon;
        private string _title = string.Empty;
        private string _className = string.Empty;
        private uint _processId;
        private uint _threadId;
        private string _processName = string.Empty;
        private bool _isVisible;
        private bool _isMinimized;
        private bool _isMaximized;
        private bool _isEnabled;
        private uint _band;

        public nint Handle { get; init; }

        public string Title
        {
            get => _title;
            set
            {
                if (string.Equals(_title, value, StringComparison.Ordinal))
                {
                    return;
                }

                _title = value;
                OnPropertyChanged(nameof(Title));
                OnPropertyChanged(nameof(TitleText));
            }
        }

        public string ClassName
        {
            get => _className;
            set
            {
                if (string.Equals(_className, value, StringComparison.Ordinal))
                {
                    return;
                }

                _className = value;
                OnPropertyChanged(nameof(ClassName));
            }
        }

        public uint ProcessId
        {
            get => _processId;
            set
            {
                if (_processId == value)
                {
                    return;
                }

                _processId = value;
                OnPropertyChanged(nameof(ProcessId));
                OnPropertyChanged(nameof(ProcessText));
            }
        }

        public uint ThreadId
        {
            get => _threadId;
            set
            {
                if (_threadId == value)
                {
                    return;
                }

                _threadId = value;
                OnPropertyChanged(nameof(ThreadId));
            }
        }

        public string ProcessName
        {
            get => _processName;
            set
            {
                if (string.Equals(_processName, value, StringComparison.Ordinal))
                {
                    return;
                }

                _processName = value;
                OnPropertyChanged(nameof(ProcessName));
                OnPropertyChanged(nameof(ProcessText));
            }
        }

        public bool IsVisible
        {
            get => _isVisible;
            set
            {
                if (_isVisible == value)
                {
                    return;
                }

                _isVisible = value;
                OnPropertyChanged(nameof(IsVisible));
                OnPropertyChanged(nameof(VisibleText));
            }
        }

        public bool IsMinimized
        {
            get => _isMinimized;
            set
            {
                if (_isMinimized == value)
                {
                    return;
                }

                _isMinimized = value;
                OnPropertyChanged(nameof(IsMinimized));
            }
        }

        public bool IsMaximized
        {
            get => _isMaximized;
            set
            {
                if (_isMaximized == value)
                {
                    return;
                }

                _isMaximized = value;
                OnPropertyChanged(nameof(IsMaximized));
            }
        }

        public bool IsEnabled
        {
            get => _isEnabled;
            set
            {
                if (_isEnabled == value)
                {
                    return;
                }

                _isEnabled = value;
                OnPropertyChanged(nameof(IsEnabled));
            }
        }

        /// <summary>窗口所在的 Z 序层级（ZBID 数值）。</summary>
        public uint Band
        {
            get => _band;
            set
            {
                if (_band == value)
                {
                    return;
                }

                _band = value;
                OnPropertyChanged(nameof(Band));
                OnPropertyChanged(nameof(BandText));
            }
        }

        /// <summary>Z 序层级名称（如 ZBID_SYSTEM_TOOLS）。</summary>
        public string BandText => WindowBands.GetName(_band);

        /// <summary>用一次新的枚举结果更新自身（保持对象引用不变，选中与菜单不受影响）。</summary>
        public void Update(WindowInfo source)
        {
            Title = source.Title;
            ClassName = source.ClassName;
            ProcessId = source.ProcessId;
            ThreadId = source.ThreadId;
            ProcessName = source.ProcessName;
            IsVisible = source.IsVisible;
            IsMinimized = source.IsMinimized;
            IsMaximized = source.IsMaximized;
            IsEnabled = source.IsEnabled;
            Band = source.Band;
        }

        /// <summary>句柄文本（十六进制）。</summary>
        public string HandleText => $"0x{Handle.ToInt64():X8}";

        /// <summary>列表里显示的标题（空标题显示本地化占位）。</summary>
        public string TitleText => Title.Length == 0 ? Localization.T("WindowUntitled") : Title;

        /// <summary>进程名与 PID。</summary>
        public string ProcessText => ProcessName.Length == 0
            ? $"PID {ProcessId}"
            : $"{ProcessName} ({ProcessId})";

        /// <summary>是否可见（本地化文案）。</summary>
        public string VisibleText => Localization.T(IsVisible ? "WindowYes" : "WindowNo");

        /// <summary>窗口图标（异步加载，加载前为 null）。</summary>
        public ImageSource? Icon
        {
            get => _icon;
            set
            {
                if (ReferenceEquals(_icon, value))
                {
                    return;
                }

                _icon = value;
                OnPropertyChanged(nameof(Icon));
                OnPropertyChanged(nameof(IconVisibility));
                OnPropertyChanged(nameof(IconPlaceholderVisibility));
            }
        }

        public Visibility IconVisibility => _icon is null ? Visibility.Collapsed : Visibility.Visible;

        public Visibility IconPlaceholderVisibility => _icon is null ? Visibility.Visible : Visibility.Collapsed;

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged(string name) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>窗口详情：一次性读取某个窗口的全部信息。</summary>
    public sealed class WindowDetails
    {
        public nint Handle { get; init; }

        public string Title { get; init; } = string.Empty;

        public string ClassName { get; init; } = string.Empty;

        public uint ProcessId { get; init; }

        public uint ThreadId { get; init; }

        public string ProcessName { get; init; } = string.Empty;

        public int Style { get; init; }

        public int ExStyle { get; init; }

        public int WindowX { get; init; }

        public int WindowY { get; init; }

        public int WindowWidth { get; init; }

        public int WindowHeight { get; init; }

        public int ClientWidth { get; init; }

        public int ClientHeight { get; init; }

        public int ClientX { get; init; }

        public int ClientY { get; init; }

        public nint Parent { get; init; }

        public IReadOnlyList<nint> Children { get; init; } = Array.Empty<nint>();

        public nint ZPrevious { get; init; }

        public nint ZNext { get; init; }

        public bool Visible { get; init; }

        public bool Minimized { get; init; }

        public bool Maximized { get; init; }

        public bool Enabled { get; init; }

        /// <summary>窗口的 Z 序层级（ZBID 数值）。</summary>
        public uint Band { get; init; }

        public string BandText => WindowBands.GetName(Band);
    }

    /// <summary>窗口 Z 序层级（ZBID）编号与名称的对应表。</summary>
    public static class WindowBands
    {
        /// <summary>从低到高排列的全部层级（默认层级为 0）。</summary>
        public static readonly IReadOnlyList<(uint Id, string Name)> All = new (uint Id, string Name)[]
        {
            (0, "ZBID_DEFAULT"),
            (1, "ZBID_DESKTOP"),
            (2, "ZBID_UIACCESS"),
            (3, "ZBID_IMMERSIVE_IHM"),
            (4, "ZBID_IMMERSIVE_NOTIFICATION"),
            (5, "ZBID_IMMERSIVE_APPCHROME"),
            (6, "ZBID_IMMERSIVE_MOGO"),
            (7, "ZBID_IMMERSIVE_EDGY"),
            (8, "ZBID_IMMERSIVE_INACTIVEMOBODY"),
            (9, "ZBID_IMMERSIVE_INACTIVEDOCK"),
            (10, "ZBID_IMMERSIVE_ACTIVEMOBODY"),
            (11, "ZBID_IMMERSIVE_ACTIVEDOCK"),
            (12, "ZBID_IMMERSIVE_BACKGROUND"),
            (13, "ZBID_IMMERSIVE_SEARCH"),
            (14, "ZBID_GENUINE_WINDOWS"),
            (15, "ZBID_IMMERSIVE_RESTRICTED"),
            (16, "ZBID_SYSTEM_TOOLS"),
            (17, "ZBID_LOCK"),
            (18, "ZBID_ABOVELOCK_UX"),
        };

        /// <summary>取层级名称；未知编号返回 ZBID_编号 形式。</summary>
        public static string GetName(uint band)
        {
            foreach ((uint id, string name) in All)
            {
                if (id == band)
                {
                    return name;
                }
            }

            return $"ZBID_{band}";
        }
    }

    /// <summary>设置窗口状态时可用的动作。</summary>
    public enum WindowShowState
    {
        Show = 5,
        Hide = 0,
        Maximize = 3,
        Minimize = 6,
    }

    /// <summary>
    /// 窗口工具：顶层窗口枚举、详情读取与常用窗口操作（全部走 user32 原生接口）。
    /// </summary>
    public static class WindowInfoService
    {
        /// <summary>按 Z 序（从上到下）枚举所有顶层窗口（含 immersive / UWP 窗口）。</summary>
        public static List<WindowInfo> EnumerateWindows()
        {
            var windows = new List<WindowInfo>();
            var processNames = new Dictionary<uint, string>();

            foreach (nint hwnd in EnumerateWindowHandles())
            {
                uint threadId = GetWindowThreadProcessId(hwnd, out uint processId);

                windows.Add(new WindowInfo
                {
                    Handle = hwnd,
                    Title = GetWindowTitle(hwnd),
                    ClassName = GetWindowClassName(hwnd),
                    ProcessId = processId,
                    ThreadId = threadId,
                    ProcessName = GetProcessName(processId, processNames),
                    IsVisible = IsWindowVisible(hwnd),
                    IsMinimized = IsIconic(hwnd),
                    IsMaximized = IsZoomed(hwnd),
                    IsEnabled = IsWindowEnabled(hwnd),
                    Band = GetWindowBandValue(hwnd),
                });
            }

            return windows;
        }

        /// <summary>
        /// 取顶层窗口句柄：优先用 NtUserBuildHwndList（RemoveImmersive = false），
        /// 不会像 EnumWindows 那样过滤 immersive / UWP 窗口；接口不可用时回退 EnumWindows。
        /// </summary>
        private static List<nint> EnumerateWindowHandles()
        {
            List<nint>? handles = TryBuildHwndList();
            if (handles is { Count: > 0 })
            {
                return handles;
            }

            handles = new List<nint>();
            EnumWindows((hwnd, _) =>
            {
                handles.Add(hwnd);
                return true;
            }, 0);
            return handles;
        }

        /// <summary>调用 win32u 的 NtUserBuildHwndList 一次性取回窗口列表；失败返回 null。</summary>
        private static List<nint>? TryBuildHwndList()
        {
            try
            {
                nint desktop = GetThreadDesktop(GetCurrentThreadId());
                if (desktop == 0)
                {
                    return null;
                }

                // 先查询所需数量（此时返回 STATUS_BUFFER_TOO_SMALL 属正常）
                NtUserBuildHwndList(
                    desktop, 0, false, 0, 0, null, out uint needed, false);
                if (needed == 0)
                {
                    return null;
                }

                // 预留余量：枚举期间可能有新窗口创建
                var buffer = new nint[needed + 16];
                int status = NtUserBuildHwndList(
                    desktop,
                    0,
                    false,
                    0,
                    (uint)buffer.Length,
                    buffer,
                    out needed,
                    false);

                if (status < 0 && (uint)status != StatusBufferTooSmall)
                {
                    return null;
                }

                int count = (int)Math.Min(needed, (uint)buffer.Length);
                var handles = new List<nint>(count);
                for (int index = 0; index < count; index++)
                {
                    if (buffer[index] != 0)
                    {
                        handles.Add(buffer[index]);
                    }
                }

                return handles;
            }
            catch (Exception ex) when (
                ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                return null;
            }
        }

        /// <summary>读取单个窗口的完整信息。</summary>
        public static WindowDetails GetDetails(nint hwnd)
        {
            uint threadId = GetWindowThreadProcessId(hwnd, out uint processId);

            GetWindowRect(hwnd, out NativeRect rect);
            GetClientRect(hwnd, out NativeRect client);
            ClientToScreen(hwnd, out NativePoint clientOrigin);

            var children = new List<nint>();
            nint child = GetWindow(hwnd, GwChild);
            while (child != 0)
            {
                children.Add(child);
                child = GetWindow(child, GwHwndNext);
            }

            nint parent = GetParent(hwnd);
            if (parent == GetDesktopWindow())
            {
                parent = 0;
            }

            return new WindowDetails
            {
                Handle = hwnd,
                Title = GetWindowTitle(hwnd),
                ClassName = GetWindowClassName(hwnd),
                ProcessId = processId,
                ThreadId = threadId,
                ProcessName = GetProcessName(processId, new Dictionary<uint, string>()),
                Style = GetWindowLongW(hwnd, GwlStyle),
                ExStyle = GetWindowLongW(hwnd, GwlExStyle),
                WindowX = rect.Left,
                WindowY = rect.Top,
                WindowWidth = rect.Right - rect.Left,
                WindowHeight = rect.Bottom - rect.Top,
                ClientWidth = client.Right - client.Left,
                ClientHeight = client.Bottom - client.Top,
                ClientX = clientOrigin.X,
                ClientY = clientOrigin.Y,
                Parent = parent,
                Children = children,
                ZPrevious = GetWindow(hwnd, GwHwndPrev),
                ZNext = GetWindow(hwnd, GwHwndNext),
                Visible = IsWindowVisible(hwnd),
                Minimized = IsIconic(hwnd),
                Maximized = IsZoomed(hwnd),
                Enabled = IsWindowEnabled(hwnd),
                Band = GetWindowBandValue(hwnd),
            };
        }

        /// <summary>读取窗口的 Z 序层级；接口不可用时按 0（默认层级）处理。</summary>
        public static uint GetWindowBandValue(nint hwnd) =>
            // GetWindowBand 写出的是 HWND（8 字节），不能用 out uint，否则会写坏 4 字节以外的栈
            GetWindowBand(hwnd, out nint band) ? (uint)band : 0;

        /// <summary>
        /// 窗口可视范围（DWM 扩展边框优先，避免多出不可见的调整边缘）；
        /// 宽或高为 0 时返回 false。
        /// </summary>
        public static bool TryGetWindowBounds(
            nint hwnd, out int left, out int top, out int width, out int height)
        {
            left = 0;
            top = 0;
            width = 0;
            height = 0;

            NativeRect rect;
            if (DwmGetWindowAttribute(
                    hwnd, DwmaExtendedFrameBounds, out rect, Marshal.SizeOf<NativeRect>()) != 0
                && !GetWindowRect(hwnd, out rect))
            {
                return false;
            }

            width = rect.Right - rect.Left;
            height = rect.Bottom - rect.Top;
            if (width <= 0 || height <= 0)
            {
                return false;
            }

            left = rect.Left;
            top = rect.Top;
            return true;
        }

        /// <summary>窗口是否被 DWM 隐身（其他虚拟桌面上的窗口、UWP 后台窗口等）。</summary>
        public static bool IsWindowCloaked(nint hwnd) =>
            DwmGetWindowAttribute(hwnd, DwmaCloaked, out int cloaked, sizeof(int)) == 0
            && cloaked != 0;

        public static bool IsWindow(nint hwnd) => hwnd != 0 && IsWindowNative(hwnd);

        /// <summary>当前前台窗口句柄。</summary>
        public static nint GetForegroundWindowHandle() => GetForegroundWindow();

        /// <summary>窗口所属进程 ID。</summary>
        public static uint GetWindowProcessId(nint hwnd)
        {
            GetWindowThreadProcessId(hwnd, out uint processId);
            return processId;
        }

        /// <summary>窗口标题（GetWindowText）。</summary>
        public static string GetWindowTitle(nint hwnd)
        {
            var buffer = new char[512];
            int length = GetWindowTextW(hwnd, buffer, buffer.Length);
            return length > 0 ? new string(buffer, 0, length) : string.Empty;
        }

        /// <summary>类名（GetClassName）。</summary>
        public static string GetWindowClassName(nint hwnd)
        {
            var buffer = new char[256];
            int length = GetClassNameW(hwnd, buffer, buffer.Length);
            return length > 0 ? new string(buffer, 0, length) : string.Empty;
        }

        /// <summary>置顶 / 取消置顶（不移动、不激活）。</summary>
        public static bool SetTopMost(nint hwnd, bool topMost) =>
            SetWindowPos(hwnd, topMost ? HwndTopMost : HwndNotTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);

        /// <summary>显示 / 隐藏 / 最大化 / 最小化。</summary>
        public static bool SetWindowState(nint hwnd, WindowShowState state) => ShowWindow(hwnd, (int)state);

        /// <summary>向窗口投递一条无参数的窗口消息；返回是否成功与错误码。</summary>
        public static (bool Success, int Error) PostWindowMessage(nint hwnd, uint message)
        {
            bool sent = PostMessageW(hwnd, message, 0, 0);
            return (sent, sent ? 0 : Marshal.GetLastWin32Error());
        }

        /// <summary>在任务栏闪烁窗口，直到窗口被激活。</summary>
        public static void FlashWindow(nint hwnd)
        {
            var info = new FlashWindowInfo
            {
                cbSize = (uint)Marshal.SizeOf<FlashWindowInfo>(),
                hwnd = hwnd,
                dwFlags = FlashwAll | FlashwTimerNoFg,
                uCount = 5,
                dwTimeout = 0,
            };

            FlashWindowEx(ref info);
        }

        private static string GetProcessName(uint processId, Dictionary<uint, string> cache)
        {
            if (cache.TryGetValue(processId, out string? cached))
            {
                return cached;
            }

            string name;
            try
            {
                name = Process.GetProcessById((int)processId).ProcessName;
            }
            catch
            {
                // 受保护的系统进程无法打开，拿不到名字
                name = string.Empty;
            }

            cache[processId] = name;
            return name;
        }

        // ------------------------------------------------------------------
        // Win32 互操作
        // ------------------------------------------------------------------

        private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FlashWindowInfo
        {
            public uint cbSize;
            public nint hwnd;
            public uint dwFlags;
            public uint uCount;
            public uint dwTimeout;
        }

        private const int GwlStyle = -16;
        private const int GwlExStyle = -20;

        // DWMWA_EXTENDED_FRAME_BOUNDS / DWMWA_CLOAKED
        private const int DwmaExtendedFrameBounds = 9;
        private const int DwmaCloaked = 14;

        private const uint GwHwndNext = 2;
        private const uint GwHwndPrev = 3;
        private const uint GwChild = 5;

        private const uint SwpNoMove = 0x0002;
        private const uint SwpNoSize = 0x0001;
        private const uint SwpNoActivate = 0x0010;

        private const uint FlashwAll = 0x00000003;
        private const uint FlashwTimerNoFg = 0x0000000C;

        // STATUS_BUFFER_TOO_SMALL：缓冲区不足时仍会回填所需数量
        private const uint StatusBufferTooSmall = 0xC0000023;

        private static readonly IntPtr HwndTopMost = new(-1);
        private static readonly IntPtr HwndNotTopMost = new(-2);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, nint lParam);

        /// <summary>
        /// 底层窗口枚举（win32u，Win10 1903+）：RemoveImmersive 传 false，
        /// 保留 immersive / UWP 窗口；EnumWindows 内部会过滤它们。
        /// </summary>
        [DllImport("win32u.dll")]
        private static extern int NtUserBuildHwndList(
            nint desktop,
            nint hwndNext,
            bool enumChildren,
            uint threadId,
            uint maxCount,
            [Out] nint[]? windowList,
            out uint needed,
            bool removeImmersive);

        [DllImport("user32.dll")]
        private static extern nint GetThreadDesktop(uint threadId);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(
            nint hwnd, int attribute, out NativeRect value, int size);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(
            nint hwnd, int attribute, out int value, int size);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextW(nint hwnd, char[] text, int maxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassNameW(nint hwnd, char[] className, int maxCount);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);

        [DllImport("user32.dll")]
        private static extern nint GetForegroundWindow();

        [DllImport("user32.dll", EntryPoint = "IsWindow")]
        private static extern bool IsWindowNative(nint hwnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(nint hwnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowEnabled(nint hwnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(nint hwnd);

        [DllImport("user32.dll")]
        private static extern bool IsZoomed(nint hwnd);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(nint hwnd, out NativeRect rect);

        [DllImport("user32.dll")]
        private static extern bool ClientToScreen(nint hwnd, out NativePoint point);

        [DllImport("user32.dll")]
        private static extern nint GetParent(nint hwnd);

        [DllImport("user32.dll")]
        private static extern nint GetWindow(nint hwnd, uint command);

        [DllImport("user32.dll")]
        private static extern nint GetDesktopWindow();

        [DllImport("user32.dll")]
        private static extern int GetWindowLongW(nint hwnd, int index);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(
            nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(nint hwnd, int command);

        /// <summary>读取窗口的 Z 序层级（未文档化接口，Win8 及以上可用，只读不涉及权限）。</summary>
        [DllImport("user32.dll")]
        private static extern bool GetWindowBand(nint hwnd, out nint band);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessageW(nint hwnd, uint message, nint wParam, nint lParam);

        [DllImport("user32.dll")]
        private static extern bool FlashWindowEx(ref FlashWindowInfo info);
    }
}
