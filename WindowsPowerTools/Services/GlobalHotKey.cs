using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Windows.System;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 全局快捷键（系统级键盘钩子）。
    ///
    /// 为了拿到尽可能高的优先级，这里不使用 RegisterHotKey，而是装一个低级键盘钩子
    /// （WH_KEYBOARD_LL）：它在按键进入任何进程的消息队列之前就被调用，命中目标组合键时
    /// 直接吞掉该按键，既能抢在系统快捷键（如 Win+T）和其他程序之前，也不会把按键漏给前台程序。
    ///
    /// 钩子安装在一个专用的高优先级线程上，该线程只负责泵消息，因此回调几乎不会被界面渲染拖慢。
    /// </summary>
    internal sealed class GlobalHotKey : IDisposable
    {
        private const int WhKeyboardLl = 13;
        private const int WmKeyDown = 0x0100;
        private const int WmKeyUp = 0x0101;
        private const int WmSysKeyDown = 0x0104;
        private const int WmSysKeyUp = 0x0105;
        private const int WmQuit = 0x0012;
        private const int WmHotKey = 0x0312;

        /// <summary>发给钩子线程的自定义消息：重新注册 / 注销系统热键。</summary>
        private const int WmApplyHotKey = 0x0400 + 101;
        private const int WmClearHotKey = 0x0400 + 102;

        private static int s_nextHotKeyId = 0x5750;

        /// <summary>THREAD_PRIORITY_HIGHEST：比普通线程高，又不会像 TIME_CRITICAL 那样抢占系统。</summary>
        private const int ThreadPriorityHighest = 2;

        private const uint ModAlt = 0x0001;
        private const uint ModControl = 0x0002;
        private const uint ModShift = 0x0004;
        private const uint ModWin = 0x0008;

        /// <summary>按住热键时不重复触发（RegisterHotKey 的 MOD_NOREPEAT）。</summary>
        private const uint ModNoRepeat = 0x4000;

        private const int VkShift = 0x10;
        private const int VkControl = 0x11;
        private const int VkMenu = 0x12;
        private const int VkLeftShift = 0xA0;
        private const int VkRightShift = 0xA1;
        private const int VkLeftControl = 0xA2;
        private const int VkRightControl = 0xA3;
        private const int VkLeftMenu = 0xA4;
        private const int VkRightMenu = 0xA5;
        private const int VkLeftWin = 0x5B;
        private const int VkRightWin = 0x5C;

        private readonly LowLevelKeyboardProc _proc; // 字段持有委托，避免被 GC 回收
        private readonly ManualResetEventSlim _ready = new(false);
        private readonly Microsoft.UI.Dispatching.DispatcherQueue? _dispatcher;

        private Thread? _thread;
        private uint _threadId;
        private IntPtr _hook;
        private volatile bool _hookInstalled;
        private bool _disposed;

        // 当前生效的组合键；_active 为 false 表示未启用
        private volatile uint _requiredModifiers;
        private volatile uint _virtualKey;
        private volatile bool _active;

        /// <summary>命中时是否吞掉按键；关闭后按键会继续传给系统与前台程序（如 Alt+F4 关窗）。</summary>
        private volatile bool _swallow = true;

        // 系统级热键（RegisterHotKey）兜底：部分安全软件会拦截低级键盘钩子，
        // 此时钩子收不到任何按键，只能依靠系统热键消息触发。
        private readonly int _hotKeyId = Interlocked.Increment(ref s_nextHotKeyId);
        private long _lastTriggerTick;

        // 录入（独占）模式：钩子吞掉所有按键，把组合键直接回调给界面，
        // 系统快捷键与其他程序都收不到按键，从而保证录入期间真正「独占」键盘。
        private volatile bool _capturing;
        private readonly HashSet<uint> _capturedKeys = new(); // 已吞下的按键，配对的 keyup 也要吞掉

        // 左右修饰键分开跟踪：低级钩子对 Ctrl / Alt / Shift 上报的是左右键码（0xA2、0xA4…），
        // 只认 0x11 / 0x12 会导致录入时识别不到 Ctrl 与 Alt。
        private bool _ctrlLeft;
        private bool _ctrlRight;
        private bool _altLeft;
        private bool _altRight;
        private bool _shiftLeft;
        private bool _shiftRight;
        private bool _winLeft;
        private bool _winRight;

        private bool CaptureCtrl => _ctrlLeft || _ctrlRight;

        private bool CaptureAlt => _altLeft || _altRight;

        private bool CaptureShift => _shiftLeft || _shiftRight;

        private bool CaptureWin => _winLeft || _winRight;

        /// <summary>热键被按下时触发，已切回 UI 线程。</summary>
        public event Action? Pressed;

        /// <summary>独占录入期间每捕获到一个按键（含修饰键）触发一次，已切回 UI 线程。</summary>
        public event Action<CapturedKey>? Captured;

        /// <summary>录入期间捕获到的按键及其修饰键状态。</summary>
        public readonly record struct CapturedKey(VirtualKey Key, bool Ctrl, bool Alt, bool Shift, bool Win);

        /// <summary>钩子是否安装成功。</summary>
        public bool IsAvailable => _hookInstalled;

        public GlobalHotKey()
        {
            _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            _proc = HookCallback;

            _thread = new Thread(HookThreadMain)
            {
                IsBackground = true,
                Name = "WPT.GlobalHotKey",
            };
            _thread.Start();

            // 等待钩子安装完成，避免构造后立刻注册时拿不到状态
            _ready.Wait(2000);
        }

        /// <summary>
        /// 启用并绑定快捷键。<paramref name="hotkey"/> 形如 <c>Ctrl + Win + T</c>；
        /// <paramref name="swallow"/> 为 false 时不吞按键（也不注册系统热键），仅做回调。
        /// </summary>
        public bool Apply(string hotkey, bool swallow = true)
        {
            if (!TryParse(hotkey, out uint modifiers, out uint virtualKey))
            {
                Clear();
                return false;
            }

            _virtualKey = virtualKey;
            _requiredModifiers = modifiers;
            _swallow = swallow;
            _active = true;

            // 钩子线程负责注册系统热键（WM_HOTKEY 也由它接收）
            if (_threadId != 0)
            {
                PostThreadMessage(_threadId, WmApplyHotKey, IntPtr.Zero, IntPtr.Zero);
            }

            return _hookInstalled;
        }

        /// <summary>停用快捷键（钩子仍挂着，只是不再匹配）。</summary>
        public void Clear()
        {
            _active = false;

            if (_threadId != 0)
            {
                PostThreadMessage(_threadId, WmClearHotKey, IntPtr.Zero, IntPtr.Zero);
            }
        }

        /// <summary>进入独占录入模式：吞掉所有按键并通过 <see cref="Captured"/> 回调。</summary>
        public void BeginCapture()
        {
            // 以当前物理按键状态为初始值：若进入录入时某个修饰键已按住，也能被识别到
            _ctrlLeft = IsKeyDown(VkLeftControl);
            _ctrlRight = IsKeyDown(VkRightControl);
            _altLeft = IsKeyDown(VkLeftMenu);
            _altRight = IsKeyDown(VkRightMenu);
            _shiftLeft = IsKeyDown(VkLeftShift);
            _shiftRight = IsKeyDown(VkRightShift);
            _winLeft = IsKeyDown(VkLeftWin);
            _winRight = IsKeyDown(VkRightWin);

            lock (_capturedKeys)
            {
                _capturedKeys.Clear();
            }

            _capturing = true;
        }

        /// <summary>退出独占录入模式，恢复正常的按键通路。</summary>
        public void EndCapture() => _capturing = false;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _active = false;
            _capturing = false;

            // 让钩子线程退出循环，并在那个线程上卸载钩子
            if (_threadId != 0)
            {
                PostThreadMessage(_threadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
            }

            _thread?.Join(1000);
            _thread = null;
            _ready.Dispose();
        }

        private void HookThreadMain()
        {
            try
            {
                // 钩子回调在本线程执行，优先级越高越不容易错过按键
                SetThreadPriority(GetCurrentThread(), ThreadPriorityHighest);
                _threadId = GetCurrentThreadId();

                // 强制创建本线程的消息队列，否则钩子消息可能无处投递
                PeekMessage(out _, IntPtr.Zero, 0, 0, 0);

                _hook = SetWindowsHookEx(WhKeyboardLl, _proc, GetModuleHandle(null), 0);
                _hookInstalled = _hook != IntPtr.Zero;

                if (!_hookInstalled)
                {
                    AppLog.Error($"SetWindowsHookEx 失败，lastError={Marshal.GetLastWin32Error()}");
                }
                else
                {
                    AppLog.Debug($"键盘钩子线程就绪：thread={_threadId} hook=0x{_hook.ToInt64():X}");
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("GlobalHotKey 安装钩子异常：" + ex.Message);
            }
            finally
            {
                _ready.Set();
            }

            // 低级键盘钩子要求安装它的线程持续泵消息；系统热键（WM_HOTKEY）也投递到本线程队列
            while (GetMessage(out Msg msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.hwnd == IntPtr.Zero && msg.message == WmApplyHotKey)
                {
                    ApplyHotKeyOnThread();
                    continue;
                }

                if (msg.hwnd == IntPtr.Zero && msg.message == WmClearHotKey)
                {
                    UnregisterHotKey(IntPtr.Zero, _hotKeyId);
                    continue;
                }

                if (msg.hwnd == IntPtr.Zero
                    && msg.message == WmHotKey
                    && msg.wParam.ToInt32() == _hotKeyId)
                {
                    // 钩子与系统热键可能同时生效，300ms 内只触发一次
                    if (_active && Environment.TickCount64 - Interlocked.Read(ref _lastTriggerTick) > 300)
                    {
                        Interlocked.Exchange(ref _lastTriggerTick, Environment.TickCount64);
                        RaisePressed();
                    }

                    continue;
                }

                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }

            AppLog.Debug($"键盘钩子线程退出：thread={_threadId}");

            UnregisterHotKey(IntPtr.Zero, _hotKeyId);

            if (_hook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hook);
                _hook = IntPtr.Zero;
            }
        }

        /// <summary>在钩子线程上注册系统热键；安全软件拦截键盘钩子时由它兜底触发。</summary>
        private void ApplyHotKeyOnThread()
        {
            UnregisterHotKey(IntPtr.Zero, _hotKeyId);

            // 不吞按键的组合键（如 Alt+F4）不能注册系统热键，否则会把按键抢走
            if (!_active || !_swallow)
            {
                return;
            }

            bool registered = RegisterHotKey(
                IntPtr.Zero,
                _hotKeyId,
                _requiredModifiers | ModNoRepeat,
                _virtualKey);

            if (registered)
            {
                AppLog.Debug($"快捷键：RegisterHotKey 注册成功（修饰=0x{_requiredModifiers:X} vk=0x{_virtualKey:X}）");
            }
            else
            {
                AppLog.Debug($"快捷键：RegisterHotKey 注册失败（修饰=0x{_requiredModifiers:X} vk=0x{_virtualKey:X}，lastError={Marshal.GetLastWin32Error()}）");
            }
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (nCode >= 0)
                {
                    KbdLlHookStruct data = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
                    uint message = (uint)wParam;

                    // 录入模式优先：独占键盘，按键只回调给界面，不再传给系统快捷键与前台程序
                    if (_capturing && IsOwnWindowForeground() && HandleCapture(message, data.vkCode))
                    {
                        return 1;
                    }

                    // 诊断：绑定的主键按下时记录修饰键状态，便于排查快捷键不触发
                    if ((message == WmKeyDown || message == WmSysKeyDown) && data.vkCode == _virtualKey)
                    {
                        uint modifiers = CurrentModifiers();
                        AppLog.Debug($"快捷键诊断：vk=0x{data.vkCode:X} 修饰=0x{modifiers:X} " +
                            $"期望=0x{_requiredModifiers:X} active={_active}");

                        if (_active && modifiers == _requiredModifiers)
                        {
                            // 仅在吞键模式下去重：此时钩子与系统热键可能同时触发同一次按键。
                            // 非吞键模式（如 Alt+F4）没有注册系统热键，连续两次按键就是真实双击，不能去重。
                            if (!_swallow
                                || Environment.TickCount64 - Interlocked.Read(ref _lastTriggerTick) > 300)
                            {
                                Interlocked.Exchange(ref _lastTriggerTick, Environment.TickCount64);
                                RaisePressed();
                            }

                            // 吞掉按键：不再传给系统快捷键与前台程序
                            if (_swallow)
                            {
                                return 1;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // 钩子回调里绝不能抛异常，否则会破坏整个系统按键链
                AppLog.Error("快捷键钩子异常", ex);
            }

            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        /// <summary>
        /// 独占录入期间处理一个按键：记录修饰键状态并回调界面。
        /// 返回 true 表示已吞掉该按键（按住时也不放行，避免系统快捷键生效）。
        /// </summary>
        private bool HandleCapture(uint message, uint vkCode)
        {
            bool isDown = message == WmKeyDown || message == WmSysKeyDown;
            bool isUp = message == WmKeyUp || message == WmSysKeyUp;

            if (!isDown && !isUp)
            {
                return false;
            }

            bool swallowed;
            lock (_capturedKeys)
            {
                swallowed = isUp ? _capturedKeys.Remove(vkCode) : _capturedKeys.Add(vkCode);
            }

            UpdateCaptureModifiers(vkCode, isDown);

            // 只回调「按下」，避免界面重复处理；抬起事件仍要吞掉，保证按键完全不出本进程
            if (isDown)
            {
                RaiseCaptured(vkCode);
            }

            // 按下一定吞；抬起只在按下时也吞过的情况下吞
            return isDown || swallowed;
        }

        /// <summary>自行跟踪修饰键状态：按键被吞后 GetAsyncKeyState 不再可靠。</summary>
        private void UpdateCaptureModifiers(uint vkCode, bool isDown)
        {
            switch (vkCode)
            {
                // 部分来源会发送通用修饰键码，此时左右一并视为按下 / 抬起
                case VkControl:
                    _ctrlLeft = isDown;
                    _ctrlRight = isDown;
                    break;
                case VkLeftControl:
                    _ctrlLeft = isDown;
                    break;
                case VkRightControl:
                    _ctrlRight = isDown;
                    break;

                case VkMenu:
                    _altLeft = isDown;
                    _altRight = isDown;
                    break;
                case VkLeftMenu:
                    _altLeft = isDown;
                    break;
                case VkRightMenu:
                    _altRight = isDown;
                    break;

                case VkShift:
                    _shiftLeft = isDown;
                    _shiftRight = isDown;
                    break;
                case VkLeftShift:
                    _shiftLeft = isDown;
                    break;
                case VkRightShift:
                    _shiftRight = isDown;
                    break;

                case VkLeftWin:
                    _winLeft = isDown;
                    break;
                case VkRightWin:
                    _winRight = isDown;
                    break;
            }
        }

        /// <summary>前台窗口是否属于本进程：只在录入窗口仍在前台时才吞键，避免异常情况下键盘被锁死。</summary>
        private static bool IsOwnWindowForeground()
        {
            IntPtr foreground = GetForegroundWindow();
            if (foreground == IntPtr.Zero)
            {
                return false;
            }

            GetWindowThreadProcessId(foreground, out uint processId);
            return processId == GetCurrentProcessId();
        }

        /// <summary>把事件切回 UI 线程：处理器要操作 WinRT 窗口对象，不能在工作线程上直接调。</summary>
        private void RaisePressed()
        {
            if (_dispatcher is null || _dispatcher.HasThreadAccess)
            {
                Pressed?.Invoke();
                return;
            }

            if (!_dispatcher.TryEnqueue(() => Pressed?.Invoke()))
            {
                AppLog.Debug("快捷键：Pressed 事件派发到界面线程失败");
            }
        }

        private void RaiseCaptured(uint vkCode)
        {
            var captured = new CapturedKey((VirtualKey)vkCode, CaptureCtrl, CaptureAlt, CaptureShift, CaptureWin);

            if (_dispatcher is null || _dispatcher.HasThreadAccess)
            {
                Captured?.Invoke(captured);
                return;
            }

            _dispatcher.TryEnqueue(() => Captured?.Invoke(captured));
        }

        private static uint CurrentModifiers()
        {
            uint modifiers = 0;

            if (IsKeyDown(VkControl))
            {
                modifiers |= ModControl;
            }

            if (IsKeyDown(VkMenu))
            {
                modifiers |= ModAlt;
            }

            if (IsKeyDown(VkShift))
            {
                modifiers |= ModShift;
            }

            if (IsKeyDown(VkLeftWin) || IsKeyDown(VkRightWin))
            {
                modifiers |= ModWin;
            }

            return modifiers;
        }

        private static bool IsKeyDown(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

        // ------------------------------------------------------------------
        // 快捷键字符串 <-> 虚拟键码
        // ------------------------------------------------------------------

        /// <summary>是否只是修饰键（Ctrl / Alt / Shift / Win 及其左右键）。</summary>
        public static bool IsModifierKey(VirtualKey key) => key is
            VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl or
            VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu or
            VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift or
            VirtualKey.LeftWindows or VirtualKey.RightWindows;

        /// <summary>取按键的显示名称；不支持作为主键的按键返回 null。</summary>
        public static string? GetKeyName(VirtualKey key) =>
            VkToName.TryGetValue((uint)key, out string? name) ? name : null;

        /// <summary>拼出规范化的快捷键文本，例如 <c>Ctrl + Win + T</c>。</summary>
        public static string BuildText(bool ctrl, bool alt, bool shift, bool win, string? keyName)
        {
            var parts = new List<string>(4);
            if (ctrl)
            {
                parts.Add("Ctrl");
            }

            if (alt)
            {
                parts.Add("Alt");
            }

            if (shift)
            {
                parts.Add("Shift");
            }

            if (win)
            {
                parts.Add("Win");
            }

            if (!string.IsNullOrEmpty(keyName))
            {
                parts.Add(keyName);
            }

            return string.Join(" + ", parts);
        }

        /// <summary>把快捷键文本解析为修饰符与虚拟键码。</summary>
        public static bool TryParse(string hotkey, out uint modifiers, out uint virtualKey)
        {
            modifiers = 0;
            virtualKey = 0;

            if (string.IsNullOrWhiteSpace(hotkey))
            {
                return false;
            }

            bool hasKey = false;

            foreach (string raw in hotkey.Split('+'))
            {
                string part = raw.Trim();
                if (part.Length == 0)
                {
                    continue;
                }

                switch (part.ToLowerInvariant())
                {
                    case "ctrl":
                    case "control":
                        modifiers |= ModControl;
                        continue;
                    case "alt":
                        modifiers |= ModAlt;
                        continue;
                    case "shift":
                        modifiers |= ModShift;
                        continue;
                    case "win":
                    case "windows":
                        modifiers |= ModWin;
                        continue;
                }

                if (!NameToVk.TryGetValue(part, out uint vk))
                {
                    return false;
                }

                virtualKey = vk;
                hasKey = true;
            }

            return hasKey;
        }

        private static readonly Dictionary<string, uint> NameToVk = BuildNameToVk();
        private static readonly Dictionary<uint, string> VkToName = BuildVkToName();

        private static Dictionary<string, uint> BuildNameToVk()
        {
            var map = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < 26; i++)
            {
                map[((char)('A' + i)).ToString()] = (uint)(0x41 + i);
            }

            for (int i = 0; i < 10; i++)
            {
                map[((char)('0' + i)).ToString()] = (uint)(0x30 + i);
            }

            for (int i = 1; i <= 24; i++)
            {
                map["F" + i] = (uint)(0x70 + i - 1);
            }

            map["Space"] = 0x20;
            map["Tab"] = 0x09;
            map["Enter"] = 0x0D;
            map["Esc"] = 0x1B;
            map["Backspace"] = 0x08;
            map["Delete"] = 0x2E;
            map["Insert"] = 0x2D;
            map["Home"] = 0x24;
            map["End"] = 0x23;
            map["PageUp"] = 0x21;
            map["PageDown"] = 0x22;
            map["Left"] = 0x25;
            map["Up"] = 0x26;
            map["Right"] = 0x27;
            map["Down"] = 0x28;

            return map;
        }

        private static Dictionary<uint, string> BuildVkToName()
        {
            var map = new Dictionary<uint, string>();
            foreach (KeyValuePair<string, uint> pair in BuildNameToVk())
            {
                map[pair.Value] = pair.Key;
            }

            return map;
        }

        // ------------------------------------------------------------------
        // Win32 互操作
        // ------------------------------------------------------------------

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct KbdLlHookStruct
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;
            public int Y;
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

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern int GetMessage(out Msg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        private static extern bool PeekMessage(out Msg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref Msg lpMsg);

        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref Msg lpMsg);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetModuleHandle(string? lpModuleName);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentThread();

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentProcessId();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetThreadPriority(IntPtr hThread, int nPriority);
    }
}
