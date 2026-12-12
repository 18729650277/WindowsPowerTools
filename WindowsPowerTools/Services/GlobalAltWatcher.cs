using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.UI.Dispatching;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 全局「单独按下 Alt」监听（WH_KEYBOARD_LL）。
    ///
    /// 用于让用户在任意窗口上按一下 Alt 选择目标窗口：钩子装在专用线程上，
    /// 只识别「按下 Alt 后没有按其它键就抬起」的情况，Alt+Tab / Alt+F4 等组合键不会触发。
    /// </summary>
    internal sealed class GlobalAltWatcher : IDisposable
    {
        private const int WhKeyboardLl = 13;
        private const int WmKeyDown = 0x0100;
        private const int WmKeyUp = 0x0101;
        private const int WmSysKeyDown = 0x0104;
        private const int WmSysKeyUp = 0x0105;
        private const int WmQuit = 0x0012;

        private const int ThreadPriorityHighest = 2;

        private const uint VkMenu = 0x12;
        private const uint VkLeftMenu = 0xA4;
        private const uint VkRightMenu = 0xA5;

        private readonly LowLevelKeyboardProc _proc; // 字段持有委托，避免被 GC 回收
        private readonly ManualResetEventSlim _ready = new(false);
        private readonly DispatcherQueue? _dispatcher;

        private Thread? _thread;
        private uint _threadId;
        private nint _hook;
        private volatile bool _hookInstalled;
        private volatile bool _enabled;
        private bool _disposed;

        // 只在钩子线程上访问：记录本次 Alt 是否被其它按键打断
        private bool _altDown;
        private bool _otherKeyPressed;

        /// <summary>单独按了一下 Alt（已切回 UI 线程）。</summary>
        public event Action? AltTapped;

        public GlobalAltWatcher()
        {
            _dispatcher = DispatcherQueue.GetForCurrentThread();
            _proc = HookCallback;

            _thread = new Thread(HookThreadMain)
            {
                IsBackground = true,
                Name = "WPT.GlobalAltWatcher",
            };
            _thread.Start();

            _ready.Wait(2000);
        }

        /// <summary>钩子是否安装成功。</summary>
        public bool IsAvailable => _hookInstalled;

        /// <summary>开始监听（只有监听期间才会上报 Alt）。</summary>
        public void Start()
        {
            _altDown = false;
            _otherKeyPressed = false;
            _enabled = true;
        }

        /// <summary>停止监听（钩子仍然挂着，只是不再上报）。</summary>
        public void Stop() => _enabled = false;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _enabled = false;

            if (_threadId != 0)
            {
                PostThreadMessage(_threadId, WmQuit, 0, 0);
            }

            _thread?.Join(1000);
            _thread = null;
            _ready.Dispose();
        }

        private void HookThreadMain()
        {
            try
            {
                SetThreadPriority(GetCurrentThread(), ThreadPriorityHighest);
                _threadId = GetCurrentThreadId();

                // 强制创建本线程的消息队列，否则钩子消息可能无处投递
                PeekMessage(out _, 0, 0, 0, 0);

                _hook = SetWindowsHookEx(WhKeyboardLl, _proc, GetModuleHandle(null), 0);
                _hookInstalled = _hook != 0;

                if (!_hookInstalled)
                {
                    AppLog.Error($"窗口目标捕获：SetWindowsHookEx 失败，lastError={Marshal.GetLastWin32Error()}");
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("窗口目标捕获：安装键盘钩子异常：" + ex.Message);
            }
            finally
            {
                _ready.Set();
            }

            while (GetMessage(out Msg msg, 0, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }

            if (_hook != 0)
            {
                UnhookWindowsHookEx(_hook);
                _hook = 0;
            }
        }

        private nint HookCallback(int nCode, nint wParam, nint lParam)
        {
            try
            {
                if (nCode >= 0 && _enabled)
                {
                    KbdLlHookStruct data = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
                    uint message = (uint)wParam;
                    bool isDown = message == WmKeyDown || message == WmSysKeyDown;
                    bool isUp = message == WmKeyUp || message == WmSysKeyUp;

                    if (data.vkCode == VkMenu || data.vkCode == VkLeftMenu || data.vkCode == VkRightMenu)
                    {
                        if (isDown && !_altDown)
                        {
                            _altDown = true;
                            _otherKeyPressed = false;
                        }
                        else if (isUp && _altDown)
                        {
                            bool bare = !_otherKeyPressed;
                            _altDown = false;
                            _otherKeyPressed = false;

                            if (bare)
                            {
                                RaiseAltTapped();
                            }
                        }
                    }
                    else if (_altDown && isDown)
                    {
                        // Alt 按住期间按了别的键（Alt+Tab、Alt+F4…），这次不算
                        _otherKeyPressed = true;
                    }
                }
            }
            catch
            {
                // 钩子回调里绝不能抛异常，否则会破坏整个系统按键链
            }

            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        private void RaiseAltTapped()
        {
            if (_dispatcher is null || _dispatcher.HasThreadAccess)
            {
                AltTapped?.Invoke();
                return;
            }

            _dispatcher.TryEnqueue(() => AltTapped?.Invoke());
        }

        // ------------------------------------------------------------------
        // Win32 互操作
        // ------------------------------------------------------------------

        private delegate nint LowLevelKeyboardProc(int nCode, nint wParam, nint lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct KbdLlHookStruct
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public nint dwExtraInfo;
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
            public nint hwnd;
            public uint message;
            public nint wParam;
            public nint lParam;
            public uint time;
            public NativePoint pt;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern nint SetWindowsHookEx(
            int idHook, LowLevelKeyboardProc callback, nint module, uint threadId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(nint hook);

        [DllImport("user32.dll")]
        private static extern nint CallNextHookEx(nint hook, int nCode, nint wParam, nint lParam);

        [DllImport("user32.dll")]
        private static extern int GetMessage(out Msg msg, nint hwnd, uint filterMin, uint filterMax);

        [DllImport("user32.dll")]
        private static extern bool PeekMessage(out Msg msg, nint hwnd, uint filterMin, uint filterMax, uint removeMsg);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref Msg msg);

        [DllImport("user32.dll")]
        private static extern nint DispatchMessage(ref Msg msg);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostThreadMessage(uint threadId, uint message, nint wParam, nint lParam);

        [DllImport("kernel32.dll")]
        private static extern nint GetModuleHandle(string? moduleName);

        [DllImport("kernel32.dll")]
        private static extern nint GetCurrentThread();

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetThreadPriority(nint thread, int priority);
    }
}
