using System;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 窗口内部的轻量提示气泡：右下角（不是系统通知），普通提示默认 0.8 秒后自动隐藏。
    /// 另提供带进度条的进行中提示：不确定进度显示左右移动的进度条，确定进度按实际完成度推进。
    /// 只在主窗口内浮层显示，不拦截鼠标。
    /// </summary>
    internal static class ToastService
    {
        private static Border? _host;
        private static TextBlock? _text;
        private static FontIcon? _icon;
        private static ProgressBar? _progress;
        private static Button? _stopButton;
        private static TextBlock? _stopText;
        private static Action? _stopAction;
        private static bool _stopInvoked;
        private static DispatcherQueue? _dispatcher;
        private static DispatcherQueueTimer? _timer;

        /// <summary>气泡停留时长（毫秒）。</summary>
        public static int DurationMs { get; set; } = 800;

        /// <summary>由主窗口在初始化时绑定气泡控件。</summary>
        public static void Initialize(
            Border host,
            TextBlock text,
            FontIcon icon,
            ProgressBar progress,
            Button stopButton,
            TextBlock stopText)
        {
            _host = host;
            _text = text;
            _icon = icon;
            _progress = progress;
            _stopButton = stopButton;
            _stopText = stopText;
            _dispatcher = host.DispatcherQueue;

            _timer = host.DispatcherQueue.CreateTimer();
            _timer.IsRepeating = false;
            _timer.Tick += (_, _) => Dismiss();
        }

        /// <summary>显示一条普通提示（重复调用会重新计时），同时收起进度条。</summary>
        public static void Show(string message)
        {
            RunOnUi(() =>
            {
                if (_host is null || _text is null)
                {
                    return;
                }

                if (_progress is not null)
                {
                    _progress.Visibility = Visibility.Collapsed;
                }

                ResetStop();
                _host.IsHitTestVisible = false;

                if (_icon is not null)
                {
                    _icon.Glyph = "\uE73E";
                }

                _text.Text = message;
                _host.Visibility = Visibility.Visible;
                _host.Opacity = 1;

                if (_timer is null)
                {
                    return;
                }

                _timer.Stop();
                _timer.Interval = TimeSpan.FromMilliseconds(DurationMs);
                _timer.Start();
            });
        }

        /// <summary>
        /// 显示带进度条的进行中提示（不会自动隐藏，需后续 Show 或 Dismiss 收起）。
        /// onStop 非空时在进度条上方显示「停止」按钮；后续不带 action 的更新会沿用已注册的停止操作。
        /// </summary>
        public static void ShowProgress(string message, bool indeterminate, Action? onStop = null)
        {
            RunOnUi(() =>
            {
                if (_host is null || _text is null || _progress is null)
                {
                    return;
                }

                _timer?.Stop();
                _text.Text = message;
                _progress.Visibility = Visibility.Visible;
                _progress.IsIndeterminate = indeterminate;
                if (!indeterminate)
                {
                    _progress.Value = 0;
                }

                if (onStop is not null)
                {
                    _stopAction = onStop;
                    _stopInvoked = false;
                    if (_stopText is not null)
                    {
                        _stopText.Text = Localization.T("FileStop");
                    }

                    if (_stopButton is not null)
                    {
                        _stopButton.IsEnabled = true;
                    }
                }

                if (_stopButton is not null)
                {
                    _stopButton.Visibility = _stopAction is null
                        ? Visibility.Collapsed
                        : Visibility.Visible;
                }

                // 只有带停止按钮时才拦截鼠标；普通进度气泡仍保持点击穿透
                _host.IsHitTestVisible = _stopAction is not null;

                if (_icon is not null)
                {
                    _icon.Glyph = "\uE895";
                }

                _host.Visibility = Visibility.Visible;
                _host.Opacity = 1;
            });
        }

        /// <summary>气泡里的「停止」按钮：请求取消当前操作（只触发一次）。</summary>
        public static void InvokeStop()
        {
            RunOnUi(() =>
            {
                if (_stopAction is null || _stopInvoked)
                {
                    return;
                }

                _stopInvoked = true;
                if (_stopButton is not null)
                {
                    _stopButton.IsEnabled = false;
                }

                if (_stopText is not null)
                {
                    _stopText.Text = Localization.T("FileStopping");
                }

                _stopAction();
            });
        }

        private static void ResetStop()
        {
            _stopAction = null;
            _stopInvoked = false;
            if (_stopButton is not null)
            {
                _stopButton.Visibility = Visibility.Collapsed;
                _stopButton.IsEnabled = true;
            }
        }

        /// <summary>更新确定进度（0-100），可选择同时更新提示文字。</summary>
        public static void UpdateProgress(double percent, string? message = null)
        {
            RunOnUi(() =>
            {
                if (_progress is null)
                {
                    return;
                }

                _progress.IsIndeterminate = false;
                _progress.Value = Math.Clamp(percent, 0, 100);

                if (message is not null && _text is not null)
                {
                    _text.Text = message;
                }
            });
        }

        /// <summary>立即收起气泡与进度条。</summary>
        public static void Dismiss()
        {
            RunOnUi(() =>
            {
                if (_host is not null)
                {
                    _host.Visibility = Visibility.Collapsed;
                    _host.IsHitTestVisible = false;
                }

                if (_progress is not null)
                {
                    _progress.Visibility = Visibility.Collapsed;
                }

                ResetStop();
            });
        }

        private static void RunOnUi(Action action)
        {
            if (_dispatcher is null)
            {
                return;
            }

            if (_dispatcher.HasThreadAccess)
            {
                action();
            }
            else
            {
                _dispatcher.TryEnqueue(() => action());
            }
        }
    }
}
