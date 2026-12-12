using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 鼠标多击检测。
    ///
    /// 在设定时间窗口（2 秒）内、同一位置附近统计鼠标左键按下次数，达到目标次数（4 / 5 / 6）时触发
    /// <see cref="Triggered"/>，随后清空计数重新统计。位置变化会重新开始计数。
    ///
    /// 鼠标按键来自「原始输入（Raw Input）」，而不是 WH_MOUSE_LL 低级钩子：
    /// 低级钩子一旦处理超时会被系统静默卸载（Windows 10 1709+ 超时上限 1000ms），
    /// 应用无法得知，表现为「装好了但永远不触发」。微软也建议这类场景改用原始输入。
    ///
    /// 同一进程里原始输入只能有一个接收窗口（同一设备类只能注册一次），
    /// 所以窗口统一由 <see cref="MouseButtonSink"/> 持有，多个检测器共享它。
    ///
    /// 本程序自己的窗口内的点击会被忽略，避免正常操作界面时误触发。
    /// </summary>
    internal sealed class MultiClickWatcher : IDisposable
    {
        /// <summary>统计窗口：2 秒内的连击才算一次多击。</summary>
        private const long ClickWindowMs = 2000;

        /// <summary>
        /// 相邻两次点击的位置容差（12 个逻辑像素）：超出视为换了地方，重新计数。
        /// 按系统 DPI 折算成物理像素，避免高缩放（200%）下 12 物理像素过小、
        /// 手轻微抖动就把计数清空，表现为「点几次之后就再也凑不够次数」。
        /// 只和上一次点击比较，避免多次点击的手抖逐次累积后超出容差。
        /// </summary>
        private static readonly int ClickPositionTolerance = GetClickTolerance();

        private static int GetClickTolerance()
        {
            try
            {
                uint dpi = GetDpiForSystem();
                return dpi > 0 ? (int)Math.Round(12 * dpi / 96.0) : 12;
            }
            catch
            {
                return 12;
            }
        }

        /// <summary>
        /// 连点停止后的等待时间：达到较短次数后先等一下，
        /// 确认用户没有继续点更多次（去触发更长次数的动作）再执行。
        /// </summary>
        private const int SettleDelayMs = 400;

        private readonly Microsoft.UI.Dispatching.DispatcherQueue? _dispatcher;
        private readonly object _sync = new();

        /// <summary>最近若干次左键按下（时间戳 + 屏幕坐标，接收线程访问，需加锁）。</summary>
        private readonly List<(long Time, int X, int Y)> _clicks = new();

        private volatile bool _enabled;
        private volatile int _target = 4;
        private bool _disposed;

        /// <summary>达到目标次数后等待「是否继续点」的计时器。</summary>
        private readonly Timer _settleTimer;

        /// <summary>是否有一次触发在排队等待（期间再来点击就取消）。</summary>
        private bool _pending;

        /// <summary>连击次数达到目标时触发，已切回 UI 线程。</summary>
        public event Action? Triggered;

        /// <summary>
        /// 任意一次左键按下（在接收线程上触发，参数为屏幕坐标）。
        /// 用于「点击窗口外关闭」：窗口被鼠标多击唤起时可能拿不到前台焦点，
        /// 收不到 Deactivated，只能靠这个判断用户点了外面。
        /// </summary>
        public event Action<int, int>? LeftButtonDown;

        /// <summary>鼠标按键接收是否注册成功。</summary>
        public bool IsAvailable => MouseButtonSink.IsAvailable;

        public MultiClickWatcher()
        {
            _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            _settleTimer = new Timer(OnSettleElapsed, null, Timeout.Infinite, Timeout.Infinite);

            MouseButtonSink.EnsureStarted();
            MouseButtonSink.LeftButtonDown += OnGlobalLeftButtonDown;
        }

        /// <summary>更新检测参数：是否启用、目标连击次数（4 / 5 / 6）。</summary>
        public void Configure(bool enabled, int target)
        {
            _target = Math.Clamp(target, 2, 10);

            lock (_sync)
            {
                _clicks.Clear();
                _pending = false;
            }

            _settleTimer.Change(Timeout.Infinite, Timeout.Infinite);

            _enabled = enabled;

            // 让其他检测器知道这个次数被占用了：较短次数要等一等，避免同时触发
            MouseButtonSink.UpdateRegistration(this, enabled, _target);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _enabled = false;

            lock (_sync)
            {
                _pending = false;
            }

            _settleTimer.Dispose();
            MouseButtonSink.RemoveRegistration(this);
            MouseButtonSink.LeftButtonDown -= OnGlobalLeftButtonDown;
        }

        private void OnGlobalLeftButtonDown(int x, int y)
        {
            if (_disposed)
            {
                return;
            }

            // 先通知订阅者（点击窗口外关闭需要用，即使多击检测未开启）
            if (LeftButtonDown is { } clickHandler)
            {
                clickHandler(x, y);
            }

            // 只忽略「点在程序自己的窗口上」的点击，而不是看前台窗口：
            // 程序窗口（尤其是弹出的 AI 单词窗）拿到前台后，用户在别处点击仍然要能计数。
            bool ownWindow = IsOwnWindowAt(x, y);

            AppLog.Debug($"鼠标多击：收到左键 ({x},{y}) enabled={_enabled} own={ownWindow} target={_target}");

            if (!_enabled || ownWindow)
            {
                return;
            }

            bool reached = false;
            bool fireNow = false;
            bool reset = false;

            lock (_sync)
            {
                long now = Environment.TickCount64;
                _clicks.RemoveAll(click => now - click.Time > ClickWindowMs);

                // 位置变了就重新开始计数：只和上一次点击比较，
                // 避免手抖逐次累积后超出容差（表现为点几次就再也凑不够次数）
                if (_clicks.Count > 0)
                {
                    (_, int lastX, int lastY) = _clicks[^1];
                    if (Math.Abs(x - lastX) > ClickPositionTolerance ||
                        Math.Abs(y - lastY) > ClickPositionTolerance)
                    {
                        _clicks.Clear();
                        reset = true;
                    }
                }

                // 又来了一次点击：说明用户还在连点，取消上一次排队中的触发
                _pending = false;

                _clicks.Add((now, x, y));

                if (_clicks.Count == _target)
                {
                    // 还有更长次数的动作在用：先等一小会儿，避免 4 下就把 5/6 下的动作一起触发
                    if (MouseButtonSink.HasHigherTarget(_target))
                    {
                        _pending = true;
                        reached = true;
                    }
                    else
                    {
                        _clicks.Clear();
                        fireNow = true;
                    }
                }
                else if (_clicks.Count > _target)
                {
                    // 用户点得比本动作要求的更多：这一轮交给更长次数的动作
                    _clicks.Clear();
                }
            }

            if (reset)
            {
                AppLog.Debug($"鼠标多击：位置变化，重新计数 ({x},{y})");
            }

            if (reached)
            {
                _settleTimer.Change(SettleDelayMs, Timeout.Infinite);
            }

            if (fireNow)
            {
                AppLog.Operation($"鼠标多击：触发（{_target} 连击）");
                RaiseTriggered();
            }
        }

        /// <summary>等待时间到了：这段时间内没有新的点击，才真正触发。</summary>
        private void OnSettleElapsed(object? state)
        {
            bool fire = false;

            lock (_sync)
            {
                if (_pending && !_disposed)
                {
                    _pending = false;
                    _clicks.Clear();
                    fire = true;
                }
            }

            if (fire)
            {
                AppLog.Operation($"鼠标多击：触发（{_target} 连击）");
                RaiseTriggered();
            }
        }

        /// <summary>点击位置落在本程序的窗口上时不计数，避免在程序界面里正常点击时误触发。</summary>
        private static bool IsOwnWindowAt(int x, int y)
        {
            var point = new NativePoint { X = x, Y = y };
            IntPtr window = WindowFromPoint(point);
            if (window == IntPtr.Zero)
            {
                return false;
            }

            // 点到的是子控件时向上找到顶层窗口
            IntPtr root = GetAncestor(window, GaRoot);
            if (root != IntPtr.Zero)
            {
                window = root;
            }

            GetWindowThreadProcessId(window, out uint processId);
            return processId == GetCurrentProcessId();
        }

        private void RaiseTriggered()
        {
            if (_dispatcher is null || _dispatcher.HasThreadAccess)
            {
                Triggered?.Invoke();
                return;
            }

            _dispatcher.TryEnqueue(() => Triggered?.Invoke());
        }

        // ------------------------------------------------------------------
        // Win32 互操作
        // ------------------------------------------------------------------

        private const int ThreadPriorityHighest = 2;

        private const uint GaRoot = 2;

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(NativePoint point);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForSystem();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentProcessId();

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentThread();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetThreadPriority(IntPtr hThread, int nPriority);
    }

    /// <summary>
    /// 进程内唯一的原始输入接收器：一个隐藏窗口 + RIDEV_INPUTSINK，
    /// 非前台也能收到按键。多个 <see cref="MultiClickWatcher"/> 共享同一个接收窗口。
    ///
    /// 除了鼠标左键，还接收键盘原始输入，供「卡死窗口强制关闭」检测 Alt + F4：
    /// 低级键盘钩子一旦回调超时会被系统静默卸载（应用无法得知），之后再也收不到按键，
    /// 表现为「快捷键突然完全不触发、日志也没有」；原始输入没有这个问题，而且不吞按键。
    /// </summary>
    internal static class MouseButtonSink
    {
        private const uint WmInput = 0x00FF;

        private const uint RidInput = 0x10000003;
        private const uint RimTypeMouse = 0;
        private const uint RimTypeKeyboard = 1;
        private const ushort RiMouseLeftButtonDown = 0x0001;
        private const ushort RiKeyBreak = 0x0001;
        private const uint RidevInputSink = 0x00000100;
        private const ushort HidUsagePageGenericDesktop = 0x01;
        private const ushort HidUsageMouse = 0x02;
        private const ushort HidUsageKeyboard = 0x06;

        private const uint WmKeyDown = 0x0100;
        private const uint WmKeyUp = 0x0101;
        private const uint WmSysKeyDown = 0x0104;
        private const uint WmSysKeyUp = 0x0105;
        private const ushort VkMenu = 0x12;
        private const ushort VkControl = 0x11;
        private const ushort VkShift = 0x10;
        private const ushort VkA = 0x41;
        private const ushort VkC = 0x43;
        private const ushort VkF = 0x46;
        private const ushort VkX = 0x58;
        private const ushort VkV = 0x56;
        private const ushort VkF4 = 0x73;

        private const string WindowClassName = "WPT.MouseButtonSink.RawInput";
        private const int ErrorClassAlreadyExists = 1410;
        private const int ThreadPriorityHighest = 2;

        private static readonly object Sync = new();
        private static readonly WndProcDelegate WindowProcDelegate = WindowProc; // 字段持有，避免被 GC 回收
        private static Thread? _sinkThread;

        /// <summary>当前接收窗口（供定时重新注册原始输入使用）。</summary>
        private static IntPtr _sinkWindow;

        /// <summary>定时重新注册原始输入：注册可能因会话切换 / 系统策略被静默丢弃。</summary>
        private static Timer? _reRegisterTimer;

        /// <summary>接收线程上触发：鼠标左键按下，参数为屏幕坐标。</summary>
        public static event Action<int, int>? LeftButtonDown;

        /// <summary>接收线程上触发：检测到 Alt + F4 按下（不吞按键，前台程序照常收到）。</summary>
        public static event Action? AltF4Pressed;

        /// <summary>接收线程上触发：Ctrl + A / C / X / V 按下（参数为虚拟键码与 Shift 状态）。</summary>
        public static event Action<ushort, bool>? ControlChordPressed;

        /// <summary>
        /// 主窗口句柄：键盘和弦只在前台窗口为主窗口时转发（由主窗口设置）。
        /// RawInput 使用 RIDEV_INPUTSINK，非前台也会收到消息，必须在这里过滤。
        /// </summary>
        public static nint MainWindowHandle { get; set; }

        private static volatile bool _mouseAvailable;
        private static volatile bool _keyboardAvailable;

        /// <summary>鼠标按键接收是否注册成功。</summary>
        public static bool IsAvailable => _mouseAvailable;

        /// <summary>键盘原始输入是否注册成功（Alt + F4 检测用）。</summary>
        public static bool KeyboardAvailable => _keyboardAvailable;

        /// <summary>上次记录的注册结果：只在状态变化时写日志，避免定时重注册时刷屏。</summary>
        private static bool? _lastMouseRegistered;
        private static bool? _lastKeyboardRegistered;

        /// <summary>F4 当前是否按住：过滤长按产生的自动重复。</summary>
        private static bool _f4Down;

        /// <summary>上一次处理的 Ctrl 和弦（不依赖按键抬起事件，避免漏事件后一直失效）。</summary>
        private static long _lastChordTick;
        private static ushort _lastChordKey;

        /// <summary>各检测器当前启用的目标次数（同一进程内的检测器共享，用于判断有没有更长的动作）。</summary>
        private static readonly Dictionary<MultiClickWatcher, int> Registrations = new();

        /// <summary>登记检测器的启用状态与目标次数；未启用则移除。</summary>
        public static void UpdateRegistration(MultiClickWatcher owner, bool enabled, int target)
        {
            lock (Sync)
            {
                if (enabled)
                {
                    Registrations[owner] = target;
                }
                else
                {
                    Registrations.Remove(owner);
                }
            }
        }

        /// <summary>注销检测器。</summary>
        public static void RemoveRegistration(MultiClickWatcher owner)
        {
            lock (Sync)
            {
                Registrations.Remove(owner);
            }
        }

        /// <summary>是否存在比指定次数更长、且已启用的连击动作。</summary>
        public static bool HasHigherTarget(int target)
        {
            lock (Sync)
            {
                foreach (int value in Registrations.Values)
                {
                    if (value > target)
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        /// <summary>启动接收线程；线程意外退出后再次调用会重新拉起。</summary>
        public static void EnsureStarted()
        {
            lock (Sync)
            {
                if (_sinkThread is { IsAlive: true })
                {
                    return;
                }

                _sinkThread = new Thread(ThreadMain)
                {
                    IsBackground = true,
                    Name = "WPT.MouseButtonSink",
                };
                _sinkThread.Start();
            }
        }

        private static void ThreadMain()
        {
            try
            {
                SetThreadPriority(GetCurrentThread(), ThreadPriorityHighest);
                PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
            }
            catch (Exception ex)
            {
                AppLog.Error("鼠标原始输入：线程初始化异常", ex);
            }

            // 接收线程必须一直活着：初始化失败 / 消息循环意外结束时自动重建并重新注册，
            // 否则会出现「点了几次之后再也收不到按键、日志也没有」的现象。
            while (true)
            {
                IntPtr window = IntPtr.Zero;

                try
                {
                    window = CreateSinkWindow();
                    if (window == IntPtr.Zero)
                    {
                        AppLog.Error("鼠标原始输入：接收窗口创建失败，1 秒后重试");
                        Thread.Sleep(1000);
                        continue;
                    }

                    lock (Sync)
                    {
                        _sinkWindow = window;
                    }

                    // 接收线程重建后按键状态从零开始，避免上次残留的「按住」状态吃掉之后的 Alt + F4 / Ctrl 和弦
                    _f4Down = false;
                    _lastChordKey = 0;
                    _lastChordTick = 0;

                    // 鼠标（多击检测）与键盘（Alt + F4）一起注册；失败会在定时器里自动重试
                    RegisterDevices(window);
                    StartReRegisterTimer();

                    while (true)
                    {
                        int result = GetMessage(out Msg msg, IntPtr.Zero, 0, 0);
                        if (result == -1)
                        {
                            AppLog.Error("鼠标原始输入：GetMessage 失败，准备重启接收线程");
                            break;
                        }

                        if (result == 0)
                        {
                            // WM_QUIT：本线程没有主动退出路径，收到就重建
                            break;
                        }

                        TranslateMessage(ref msg);
                        DispatchMessage(ref msg);
                    }
                }
                catch (Exception ex)
                {
                    AppLog.Error("鼠标原始输入：接收线程异常，准备重启", ex);
                }
                finally
                {
                    _mouseAvailable = false;
                    _keyboardAvailable = false;

                    if (window != IntPtr.Zero)
                    {
                        lock (Sync)
                        {
                            if (_sinkWindow == window)
                            {
                                _sinkWindow = IntPtr.Zero;
                            }
                        }

                        DestroyWindow(window);
                    }
                }

                AppLog.Error("鼠标原始输入：接收循环已退出，1 秒后重启");
                Thread.Sleep(1000);
            }
        }

        private static IntPtr CreateSinkWindow()
        {
            IntPtr module = GetModuleHandle(null);
            var windowClass = new WndClassEx
            {
                cbSize = (uint)Marshal.SizeOf<WndClassEx>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(WindowProcDelegate),
                hInstance = module,
                lpszClassName = WindowClassName,
            };

            if (RegisterClassEx(ref windowClass) == 0
                && Marshal.GetLastWin32Error() != ErrorClassAlreadyExists)
            {
                AppLog.Error($"鼠标原始输入：注册窗口类失败，lastError={Marshal.GetLastWin32Error()}");
                return IntPtr.Zero;
            }

            // 不显示的顶层窗口：原始输入（RIDEV_INPUTSINK）要求有一个真实窗口做投递目标，
            // 消息专用窗口（HWND_MESSAGE）收不到 WM_INPUT，因此用普通隐藏窗口。
            IntPtr window = CreateWindowEx(
                0, WindowClassName, string.Empty, 0,
                0, 0, 0, 0,
                IntPtr.Zero, IntPtr.Zero, module, IntPtr.Zero);

            if (window == IntPtr.Zero)
            {
                AppLog.Error($"鼠标原始输入：创建接收窗口失败，lastError={Marshal.GetLastWin32Error()}");
            }

            return window;
        }

        /// <summary>
        /// 每隔几秒重新注册一次原始输入。注册在会话切换（锁屏 / 远程桌面）后可能被系统丢弃，
        /// 表现为「之前能用，突然再也收不到鼠标按键」，重新注册即可恢复。
        /// </summary>
        private static void StartReRegisterTimer()
        {
            lock (Sync)
            {
                _reRegisterTimer ??= new Timer(_ => ReRegisterRawInput(), null, 3000, 3000);
            }
        }

        private static void ReRegisterRawInput()
        {
            IntPtr window;
            lock (Sync)
            {
                window = _sinkWindow;
            }

            if (window == IntPtr.Zero)
            {
                return;
            }

            RegisterDevices(window);
        }

        /// <summary>
        /// 注册鼠标与键盘的原始输入（RIDEV_INPUTSINK：非前台也能收到，且不吞按键）。
        /// 键盘用于「卡死窗口强制关闭」的 Alt + F4 检测，避免低级键盘钩子被系统静默卸载后失效。
        /// 两个设备分开注册：其中一个失败不会影响另一个。
        /// </summary>
        private static void RegisterDevices(IntPtr window)
        {
            int size = Marshal.SizeOf<RawInputDevice>();

            var mouse = new RawInputDevice
            {
                UsagePage = HidUsagePageGenericDesktop,
                Usage = HidUsageMouse,
                Flags = RidevInputSink,
                Target = window,
            };
            bool mouseOk = RegisterRawInputDevices(ref mouse, 1, (uint)size);
            int mouseError = mouseOk ? 0 : Marshal.GetLastWin32Error();

            var keyboard = new RawInputDevice
            {
                UsagePage = HidUsagePageGenericDesktop,
                Usage = HidUsageKeyboard,
                Flags = RidevInputSink,
                Target = window,
            };
            bool keyboardOk = RegisterRawInputDevices(ref keyboard, 1, (uint)size);
            int keyboardError = keyboardOk ? 0 : Marshal.GetLastWin32Error();

            _mouseAvailable = mouseOk;
            _keyboardAvailable = keyboardOk;

            if (_lastMouseRegistered != mouseOk)
            {
                _lastMouseRegistered = mouseOk;
                if (mouseOk)
                {
                    AppLog.Operation("鼠标多击：原始输入已注册");
                }
                else
                {
                    AppLog.Error($"鼠标原始输入注册失败，lastError={mouseError}");
                }
            }

            if (_lastKeyboardRegistered != keyboardOk)
            {
                _lastKeyboardRegistered = keyboardOk;
                if (keyboardOk)
                {
                    AppLog.Operation("卡死窗口强制关闭：键盘原始输入已注册");
                }
                else
                {
                    AppLog.Error($"键盘原始输入注册失败，lastError={keyboardError}");
                }
            }
        }

        private static IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (msg == WmInput)
                {
                    ProcessRawInput(lParam);
                }
            }
            catch
            {
                // 窗口过程里绝不能抛异常
            }

            return DefWindowProc(hwnd, msg, wParam, lParam);
        }

        /// <summary>从 WM_INPUT 的数据里取出鼠标左键按下事件。</summary>
        private static void ProcessRawInput(IntPtr rawInputHandle)
        {
            uint headerSize = (uint)Marshal.SizeOf<RawInputHeader>();
            uint size = 0;
            GetRawInputData(rawInputHandle, RidInput, IntPtr.Zero, ref size, headerSize);
            if (size == 0)
            {
                return;
            }

            IntPtr buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (GetRawInputData(rawInputHandle, RidInput, buffer, ref size, headerSize) != size)
                {
                    return;
                }

                var header = Marshal.PtrToStructure<RawInputHeader>(buffer);

                if (header.Type == RimTypeKeyboard)
                {
                    HandleKeyboardInput(Marshal.PtrToStructure<RawKeyboard>(IntPtr.Add(buffer, (int)headerSize)));
                    return;
                }

                if (header.Type != RimTypeMouse)
                {
                    return;
                }

                var mouse = Marshal.PtrToStructure<RawMouse>(IntPtr.Add(buffer, (int)headerSize));
                if ((mouse.ButtonFlags & RiMouseLeftButtonDown) == 0)
                {
                    return;
                }

                if (!GetCursorPos(out NativePoint point))
                {
                    return;
                }

                RaiseLeftButtonDown(point.X, point.Y);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        /// <summary>
        /// 键盘原始输入：Alt + F4（卡死窗口强制关闭）与 Ctrl + C / X / V（文件页快捷键）。
        ///
        /// 修饰键是否按住不靠自己维护状态（漏掉抬起事件会让状态卡住），而是取系统实时按键状态，
        /// 在目标键按下这一刻判断，既准确又不会因为按键抬起事件丢失而误判。
        /// </summary>
        private static void HandleKeyboardInput(RawKeyboard keyboard)
        {
            bool isBreak = (keyboard.Flags & RiKeyBreak) != 0;
            bool isUp = keyboard.Message == WmKeyUp
                || keyboard.Message == WmSysKeyUp
                || (keyboard.Message == 0 && isBreak);

            if (keyboard.VKey == VkF4)
            {
                if (isUp)
                {
                    _f4Down = false;
                    return;
                }

                bool isF4Down = keyboard.Message == WmKeyDown
                    || keyboard.Message == WmSysKeyDown
                    || (keyboard.Message == 0 && !isBreak);

                // 长按 F4 时系统会持续重复按下事件，只在第一次按下时触发
                if (!isF4Down || _f4Down)
                {
                    return;
                }

                _f4Down = true;

                if ((GetAsyncKeyState(VkMenu) & 0x8000) == 0)
                {
                    return;   // 普通 F4，不是 Alt + F4
                }

                RaiseAltF4Pressed();
                return;
            }

            // Ctrl + A / C / F / X / V：交给前台主窗口的文件页（焦点不在任何元素上时 KeyDown 收不到）
            if (keyboard.VKey is not (VkA or VkC or VkF or VkX or VkV))
            {
                return;
            }

            bool isChordDown = keyboard.Message == WmKeyDown
                || keyboard.Message == WmSysKeyDown
                || (keyboard.Message == 0 && !isBreak);

            if (isUp || !isChordDown)
            {
                return;
            }

            // 长按会产生重复按下事件；不依赖抬起事件去重（漏一条抬起会让快捷键永久失效）
            long now = Environment.TickCount64;
            if (_lastChordKey == keyboard.VKey && now - _lastChordTick < 400)
            {
                return;
            }

            if ((GetAsyncKeyState(VkControl) & 0x8000) == 0)
            {
                return;   // 普通 C / F / X / V，不处理
            }

            _lastChordKey = keyboard.VKey;
            _lastChordTick = now;

            bool shift = (GetAsyncKeyState(VkShift) & 0x8000) != 0;
            AppLog.Debug($"文件快捷键：RawInput 收到 Ctrl+{(shift ? "Shift+" : "")}0x{keyboard.VKey:X2}");
            RaiseControlChord(keyboard.VKey, shift);
        }

        /// <summary>只有前台窗口是主窗口时才转发 Ctrl 和弦，避免在其他程序里误触发文件操作。</summary>
        private static void RaiseControlChord(ushort virtualKey, bool shift)
        {
            nint mainWindow = MainWindowHandle;
            nint foreground = GetForegroundWindow();
            if (mainWindow == 0 || foreground != mainWindow)
            {
                AppLog.Debug(
                    $"文件快捷键：忽略前台不是主窗口（foreground=0x{(ulong)foreground:X} " +
                    $"main=0x{(ulong)mainWindow:X}）");
                return;
            }

            Action<ushort, bool>? handlers = ControlChordPressed;
            if (handlers is null)
            {
                return;
            }

            foreach (Delegate handler in handlers.GetInvocationList())
            {
                try
                {
                    ((Action<ushort, bool>)handler)(virtualKey, shift);
                }
                catch (Exception ex)
                {
                    AppLog.Error("文件快捷键：处理 Ctrl 组合键异常", ex);
                }
            }
        }

        private static void RaiseAltF4Pressed()
        {
            Action? handlers = AltF4Pressed;
            if (handlers is null)
            {
                return;
            }

            AppLog.Debug("卡死窗口强制关闭：原始输入检测到 Alt + F4");

            // 逐个调用并隔离异常，避免某个订阅者出错影响后续
            foreach (Delegate handler in handlers.GetInvocationList())
            {
                try
                {
                    ((Action)handler)();
                }
                catch (Exception ex)
                {
                    AppLog.Error("卡死窗口强制关闭：处理 Alt + F4 事件异常", ex);
                }
            }
        }

        private static void RaiseLeftButtonDown(int x, int y)
        {
            Action<int, int>? handlers = LeftButtonDown;
            if (handlers is null)
            {
                return;
            }

            // 逐个调用并隔离异常，避免某个订阅者出错影响其他检测器
            foreach (Delegate handler in handlers.GetInvocationList())
            {
                try
                {
                    ((Action<int, int>)handler)(x, y);
                }
                catch (Exception ex)
                {
                    AppLog.Error("鼠标多击：处理左键事件异常", ex);
                }
            }
        }

        private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WndClassEx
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
            public string? lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RawInputHeader
        {
            public uint Type;
            public uint Size;
            public IntPtr Device;
            public IntPtr WParam;
        }

        /// <summary>
        /// RAWMOUSE：usFlags 后面是 4 字节对齐的联合体（ulButtons / usButtonFlags + usButtonData），
        /// 因此按键标志位在偏移 4，不能按顺序布局直接排（会读错字节）。
        /// </summary>
        [StructLayout(LayoutKind.Explicit)]
        private struct RawMouse
        {
            [FieldOffset(0)] public ushort Flags;
            [FieldOffset(4)] public ushort ButtonFlags;
            [FieldOffset(6)] public ushort ButtonData;
            [FieldOffset(8)] public uint RawButtons;
            [FieldOffset(12)] public int LastX;
            [FieldOffset(16)] public int LastY;
            [FieldOffset(20)] public uint ExtraInformation;
        }

        /// <summary>RAWKEYBOARD：MakeCode / Flags / Reserved / VKey / Message / ExtraInformation。</summary>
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

        [StructLayout(LayoutKind.Sequential)]
        private struct RawInputDevice
        {
            public ushort UsagePage;
            public ushort Usage;
            public uint Flags;
            public IntPtr Target;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Msg
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public NativePoint pt;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClassEx(ref WndClassEx lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowEx(
            uint exStyle, string className, string windowName, uint style,
            int x, int y, int width, int height,
            IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyWindow(IntPtr hwnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterRawInputDevices(ref RawInputDevice devices, uint count, uint size);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetRawInputData(IntPtr rawInput, uint command, IntPtr data, ref uint size, uint headerSize);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out NativePoint point);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        private static extern nint GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern int GetMessage(out Msg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        private static extern bool PeekMessage(out Msg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref Msg lpMsg);

        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref Msg lpMsg);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetModuleHandle(string? lpModuleName);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentThread();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetThreadPriority(IntPtr hThread, int nPriority);
    }
}
