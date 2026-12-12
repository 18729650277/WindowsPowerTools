using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 「特殊窗口」拾取：用绿色边框框住鼠标底下的顶层窗口（含 immersive / UWP 窗口），
    /// 边框复用置顶功能的浮层实现（WindowPinService.SetHighlight）。
    /// 光标下有多层窗口时按 Ctrl 依次向下切换，按 Alt 确认，按 Esc 取消。
    /// </summary>
    internal sealed class WindowPickerService : IDisposable
    {
        private const int VkControl = 0x11;
        private const int VkMenu = 0x12; // Alt
        private const int VkEscape = 0x1B;
        private const int TickIntervalMs = 40;
        private const int RescanTicks = 15; // 约 600ms 强制重扫一次

        private readonly DispatcherQueue _dispatcher;
        private readonly Action<nint> _onConfirmed;
        private readonly Action? _onCancelled;

        private DispatcherQueueTimer? _timer;
        private List<nint> _candidates = new();
        private int _index;
        private nint _current;
        private NativePoint _lastPoint;
        private bool _hasPoint;
        private int _ticksSinceScan;
        private bool _ctrlDown;
        private bool _altDown;
        private bool _escDown;
        private bool _finished;
        private bool _disposed;

        public WindowPickerService(
            DispatcherQueue dispatcher,
            Action<nint> onConfirmed,
            Action? onCancelled = null)
        {
            _dispatcher = dispatcher;
            _onConfirmed = onConfirmed;
            _onCancelled = onCancelled;
        }

        /// <summary>开始轮询；失败（无法创建定时器）时返回 false。</summary>
        public bool Start()
        {
            if (_disposed)
            {
                return false;
            }

            try
            {
                // 已经在按下的键不算一次切换 / 确认，避免启动瞬间误触发
                _ctrlDown = IsKeyDown(VkControl);
                _altDown = IsKeyDown(VkMenu);
                _escDown = IsKeyDown(VkEscape);

                _timer = _dispatcher.CreateTimer();
                _timer.Interval = TimeSpan.FromMilliseconds(TickIntervalMs);
                _timer.IsRepeating = true;
                _timer.Tick += OnTick;
                _timer.Start();
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Error($"特殊窗口拾取启动失败：{ex.Message}");
                Dispose();
                return false;
            }
        }

        private void OnTick(DispatcherQueueTimer sender, object args)
        {
            if (_finished || _disposed)
            {
                return;
            }

            // 定时器回调里任何异常都必须吞掉，避免直接把主程序带崩
            try
            {
                Poll();
            }
            catch (Exception ex)
            {
                AppLog.Error($"特殊窗口拾取异常：{ex.Message}");
                Finish(confirm: false);
            }
        }

        private void Poll()
        {
            if (GetCursorPos(out NativePoint point))
            {
                bool moved = !_hasPoint
                    || point.X != _lastPoint.X
                    || point.Y != _lastPoint.Y;
                _ticksSinceScan++;

                // 光标移动或每隔一段时间重新扫描，兼顾即时性与开销
                if (moved || _ticksSinceScan >= RescanTicks)
                {
                    _lastPoint = point;
                    _hasPoint = true;
                    _ticksSinceScan = 0;
                    Scan(point);
                }
            }

            // 边框跟随目标窗口移动 / 缩放
            WindowPinService.UpdateHighlight();

            // Ctrl：按下沿切换到下一个（更下层的）窗口
            bool ctrl = IsKeyDown(VkControl);
            if (ctrl && !_ctrlDown && _candidates.Count > 1)
            {
                _index = (_index + 1) % _candidates.Count;
                _current = _candidates[_index];
                WindowPinService.SetHighlight(_current);
            }

            _ctrlDown = ctrl;

            // Alt：按下沿确认
            bool alt = IsKeyDown(VkMenu);
            if (alt && !_altDown)
            {
                Finish(confirm: true);
                return;
            }

            _altDown = alt;

            // Esc：取消
            bool esc = IsKeyDown(VkEscape);
            if (esc && !_escDown)
            {
                Finish(confirm: false);
                return;
            }

            _escDown = esc;
        }

        /// <summary>扫描光标下的顶层窗口（Z 序，最上层在前），不按可见性 / 类型过滤。</summary>
        private void Scan(NativePoint point)
        {
            var handles = new List<nint>();

            foreach (WindowInfo window in WindowInfoService.EnumerateWindows())
            {
                // 只排除本程序自己的窗口（否则会框到高亮框 / 主界面）
                if (window.ProcessId == (uint)Environment.ProcessId)
                {
                    continue;
                }

                if (!WindowInfoService.TryGetWindowBounds(
                        window.Handle, out int left, out int top, out int width, out int height))
                {
                    continue;
                }

                if (point.X < left || point.Y < top
                    || point.X >= left + width || point.Y >= top + height)
                {
                    continue;
                }

                handles.Add(window.Handle);
            }

            nint previous = _current;
            _candidates = handles;

            // 光标在同一个窗口内移动时保持当前选择，跨窗口时回到最上层
            int keep = previous != 0 ? handles.IndexOf(previous) : -1;
            _index = keep >= 0 ? keep : 0;
            _current = handles.Count > 0 ? handles[_index] : 0;

            WindowPinService.SetHighlight(_current);
        }

        private static bool IsKeyDown(int virtualKey) =>
            (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

        private void Finish(bool confirm)
        {
            if (_finished)
            {
                return;
            }

            _finished = true;
            nint handle = _current;
            Dispose();

            if (confirm)
            {
                if (handle != 0)
                {
                    _onConfirmed(handle);
                }
            }
            else
            {
                _onCancelled?.Invoke();
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            if (_timer is not null)
            {
                _timer.Stop();
                _timer.Tick -= OnTick;
                _timer = null;
            }

            WindowPinService.ClearHighlight();
            _candidates.Clear();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out NativePoint point);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int virtualKey);
    }
}
