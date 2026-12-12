using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using WindowsPowerTools.Services;

namespace WindowsPowerTools.Pages
{
    /// <summary>
    /// 全局唤醒弹出的 AI 单词界面：长方形独立小窗，不打开主界面，
    /// 不自动读取选中内容，由用户手动输入；失去焦点（点击窗口外任意地方）即关闭。
    /// </summary>
    public sealed partial class AiWordPopupWindow : Window
    {
        private const int PopupWidth = 840;
        private const int PopupHeight = 1240;

        private bool _busy;
        private bool _closing;

        /// <summary>鼠标多击用的全局钩子：窗口拿不到前台焦点时靠它判断「点了窗口外面」。</summary>
        private MultiClickWatcher? _clickWatcher;

        /// <summary>屏幕键盘（osk）已打开：点键盘上的按钮也算「窗口内」，不能因此关闭窗口。</summary>
        private bool _oskOpen;

        /// <summary>轮询屏幕键盘是否仍然存在的计时器。</summary>
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _oskTimer;

        /// <summary>防误触是否生效（仅「鼠标唤醒 + 设置打开」时启用）。</summary>
        private bool _guardActive;

        /// <summary>鼠标唤醒后 2 秒内未操作即关窗的计时器。</summary>
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _guardTimer;

        public AiWordPopupWindow(bool wokenByMouse = false)
        {
            InitializeComponent();

            // 跟随主程序的明暗主题
            if (Content is FrameworkElement root)
            {
                root.RequestedTheme = AppSettings.Theme;
            }

            Title = Localization.T("AiWordPopupTitle");
            TitleText.Text = Localization.T("AiWordCardTitle");
            WordConfirmButton.Content = Localization.T("AiWordConfirm");
            TransferChatText.Text = Localization.T("AiWordTransferChat");
            ToolTipService.SetToolTip(TransferChatButton, Localization.T("AiWordTransferChatTooltip"));
            ToolTipService.SetToolTip(KeyboardButton, Localization.T("AiKeyboardTooltip"));
            WordInputBox.PlaceholderText = Localization.T("AiWordInputPlaceholder");
            TranslateTitle.Text = Localization.T("AiWordTranslateTitle");
            UsageTitle.Text = Localization.T("AiWordUsageTitle");
            StatusText.Text = Localization.T("AiWordWaiting");

            ConfigurePresenter();
            CenterOnScreen();

            // 鼠标唤醒 + 防误触：2 秒内没有操作、或首次点击的不是输入框/屏幕键盘按钮就关窗
            if (wokenByMouse && AppSettings.AiWakeMisclickGuard)
            {
                StartMisclickGuard();
            }

            // 每次激活都把焦点放到输入框；失去焦点（点击窗口外任意地方）即关闭
            Activated += (_, args) =>
            {
                if (args.WindowActivationState == WindowActivationState.Deactivated)
                {
                    // 使用屏幕键盘时本窗口会失活，此时不能关窗
                    if (!_oskOpen)
                    {
                        CloseSelf();
                    }

                    return;
                }

                WordInputBox.Focus(FocusState.Programmatic);
            };

            Closed += (_, _) =>
            {
                _closing = true;
                _oskTimer?.Stop();
                _guardTimer?.Stop();

                if (_clickWatcher is { } clickWatcher)
                {
                    clickWatcher.LeftButtonDown -= OnGlobalLeftButtonDown;
                    _clickWatcher = null;
                }
            };
        }

        /// <summary>
        /// 绑定鼠标钩子：被鼠标多击唤起时窗口常常抢不到前台焦点（系统前台锁），
        /// 收不到 Deactivated，于是点窗口外关不掉；这里改用钩子判断点击位置。
        /// </summary>
        internal void AttachClickWatcher(MultiClickWatcher watcher)
        {
            _clickWatcher = watcher;
            watcher.LeftButtonDown += OnGlobalLeftButtonDown;
        }

        /// <summary>钩子线程回调：切到 UI 线程判断是否点在窗口外。</summary>
        private void OnGlobalLeftButtonDown(int x, int y)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_closing || _oskOpen || IsInsideWindow(x, y))
                {
                    return;
                }

                CloseSelf();
            });
        }

        private bool IsInsideWindow(int x, int y)
        {
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (hwnd == 0 || !GetWindowRect(hwnd, out NativeRect rect))
            {
                return false;
            }

            return x >= rect.Left && x < rect.Right && y >= rect.Top && y < rect.Bottom;
        }

        /// <summary>尽量把窗口提到前台（鼠标多击唤起时系统可能不允许）。</summary>
        internal void BringToForeground()
        {
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (hwnd == 0)
            {
                return;
            }

            nint foreground = GetForegroundWindow();
            uint foregroundThread = GetWindowThreadProcessId(foreground, out _);
            uint currentThread = GetCurrentThreadId();

            bool attached = foregroundThread != 0 &&
                            foregroundThread != currentThread &&
                            AttachThreadInput(foregroundThread, currentThread, true);

            try
            {
                SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attached)
                {
                    AttachThreadInput(foregroundThread, currentThread, false);
                }
            }
        }

        /// <summary>防误触：鼠标唤醒后 2 秒内未操作或点到输入框 / 屏幕键盘之外就关窗。</summary>
        private void StartMisclickGuard()
        {
            _guardActive = true;

            // 冒泡阶段兜底（handledEventsToo）：按钮等控件即使已处理点击，也能在这里拦截
            RootGrid.AddHandler(
                UIElement.PointerPressedEvent, new PointerEventHandler(OnGuardPointerPressed), true);

            // 能打字说明用户已经在操作，解除防误触
            WordInputBox.TextChanged += (_, _) =>
            {
                _guardTimer?.Stop();
                _guardActive = false;
            };

            _guardTimer = DispatcherQueue.CreateTimer();
            _guardTimer.Interval = TimeSpan.FromSeconds(2);
            _guardTimer.IsRepeating = false;
            _guardTimer.Tick += (_, _) =>
            {
                _guardTimer?.Stop();
                CloseSelf();
            };
            _guardTimer.Start();
        }

        private void OnGuardPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (!_guardActive)
            {
                return;
            }

            var source = e.OriginalSource as DependencyObject;
            if (IsWithin(source, WordInputBox) || IsWithin(source, KeyboardButton))
            {
                // 有效的首次操作：解除防误触，之后点窗口内部不再关窗
                _guardTimer?.Stop();
                _guardActive = false;
                return;
            }

            // 误触：不执行被点控件的动作，直接关窗
            e.Handled = true;
            CloseSelf();
        }

        /// <summary>element 是否位于 container 内部（含 container 本身）。</summary>
        private static bool IsWithin(DependencyObject? element, DependencyObject container)
        {
            while (element is not null)
            {
                if (ReferenceEquals(element, container))
                {
                    return true;
                }

                element = VisualTreeHelper.GetParent(element);
            }

            return false;
        }

        private void CloseSelf()
        {
            if (_closing)
            {
                return;
            }

            _closing = true;
            Close();
        }

        private void RootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key != VirtualKey.Escape)
            {
                return;
            }

            e.Handled = true;
            CloseSelf();
        }

        private void WordInputBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key != VirtualKey.Enter)
            {
                return;
            }

            e.Handled = true;
            _ = RunLookupAsync(WordInputBox.Text);
        }

        private void WordConfirmButton_Click(object sender, RoutedEventArgs e) => _ = RunLookupAsync(WordInputBox.Text);

        /// <summary>点键盘图标：弹出 Windows 屏幕键盘 osk（打开期间窗口不因失焦而关闭）。</summary>
        private void KeyboardButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo("osk.exe") { UseShellExecute = true });
                _oskOpen = true;
                StartOskWatch();
                AppLog.Operation("AI 单词：打开屏幕键盘");
            }
            catch (Exception ex)
            {
                AppLog.Error("打开屏幕键盘失败", ex);
            }
        }

        /// <summary>
        /// 屏幕键盘是独立窗口，点它的按键必然「在本窗口之外」，
        /// 这里轮询 osk 是否还在运行：运行期间忽略失焦与外部点击，关闭后恢复正常。
        /// </summary>
        private void StartOskWatch()
        {
            if (_oskTimer is null)
            {
                _oskTimer = DispatcherQueue.CreateTimer();
                _oskTimer.Interval = TimeSpan.FromMilliseconds(500);
                _oskTimer.IsRepeating = true;
                _oskTimer.Tick += (_, _) =>
                {
                    if (IsOskRunning())
                    {
                        return;
                    }

                    _oskTimer?.Stop();
                    _oskOpen = false;
                    AppLog.Operation("AI 单词：屏幕键盘已关闭");

                    // 键盘关掉后把焦点还给窗口，方便继续操作
                    if (!_closing)
                    {
                        Activate();
                        WordInputBox.Focus(FocusState.Programmatic);
                    }
                };
            }

            _oskTimer.Start();
        }

        private static bool IsOskRunning()
        {
            try
            {
                return Process.GetProcessesByName("osk").Length > 0;
            }
            catch
            {
                return false;
            }
        }

        private async Task RunLookupAsync(string input)
        {
            string text = input?.Trim() ?? string.Empty;
            if (text.Length == 0)
            {
                StatusText.Text = Localization.T("AiWordWaiting");
                return;
            }

            if (_busy)
            {
                return;
            }

            if (!AiService.HasApiKey)
            {
                // 未配置 Key：提示后打开 AI 页右上角的配置（API KEY 输入）
                StatusText.Text = Localization.T("AiNoKey");
                CloseSelf();
                App.MainWindow?.ShowAiConfig();
                return;
            }

            _busy = true;
            WordConfirmButton.IsEnabled = false;
            StatusText.Text = Localization.T("AiWordTranslating");
            HeadwordPanel.Visibility = Visibility.Collapsed;

            try
            {
                AiWordResult result = await AiService.LookupWordAsync(text);

                // 查询期间窗口可能已被点击关闭
                if (_closing)
                {
                    return;
                }

                ShowResult(text, result);
            }
            catch (Exception ex)
            {
                AppLog.Error("AI 单词查询失败", ex);

                if (!_closing)
                {
                    StatusText.Text = string.Format(Localization.T("AiWordFailed"), ex.Message);
                }
            }
            finally
            {
                _busy = false;
                WordConfirmButton.IsEnabled = true;
            }
        }

        private void ShowResult(string input, AiWordResult result)
        {
            StatusText.Text = input;

            // 输入词本身：单词 + 读音 + 词性
            HeadwordText.Text = result.SourceWord;
            HeadwordPhoneticText.Text = result.SourcePhonetic;
            HeadwordPosText.Text = result.SourcePos;
            HeadwordPanel.Visibility = string.IsNullOrWhiteSpace(result.SourceWord)
                ? Visibility.Collapsed
                : Visibility.Visible;

            TranslateText.Text = result.Translations.Count == 0
                ? Localization.T("AiWordNoUsage")
                : string.Join(Environment.NewLine, result.ToDisplayLines());

            UsageText.Text = result.CommonUsage.Count == 0
                ? Localization.T("AiWordNoUsage")
                : string.Join(Environment.NewLine, result.CommonUsage.Select(usage => "· " + usage));
        }

        /// <summary>转入对话：关闭小窗，把当前词带到 AI 页的聊天里继续问。</summary>
        private void TransferChatButton_Click(object sender, RoutedEventArgs e)
        {
            string word = WordInputBox.Text.Trim();
            if (word.Length == 0)
            {
                word = HeadwordText.Text.Trim();
            }

            if (word.Length == 0)
            {
                WordInputBox.Focus(FocusState.Programmatic);
                return;
            }

            CloseSelf();
            App.MainWindow?.TransferWordToChat(word);
        }

        /// <summary>小窗置顶、内容延伸进标题栏、可拖拽缩放、不可最大化/最小化。</summary>
        private void ConfigurePresenter()
        {
            // 内容延伸进标题栏区域，由系统保留边框（不再手动去边框，避免顶部多出 1px 黑边）
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(TitleText);

            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsAlwaysOnTop = true;
                presenter.IsResizable = true;
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
            }

            // 让标题行与系统标题栏的关闭按钮同高对齐，并避开右上角按钮区域
            // （须在去掉最大化/最小化按钮之后取右边距）
            AlignHeaderWithCaption();
            RootGrid.Loaded += (_, _) => AlignHeaderWithCaption();

            ApplyWindowChrome();
        }

        /// <summary>
        /// 标题行高度取系统标题栏高度、右侧留出关闭按钮宽度，
        /// 使「转入对话」「设置」「关闭」三者在同一水平线上。
        /// </summary>
        private void AlignHeaderWithCaption()
        {
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            double scale = hwnd != 0 ? GetDpiForWindow(hwnd) / 96.0 : 1;
            if (scale <= 0)
            {
                scale = 1;
            }

            // AppWindow.TitleBar 的尺寸是物理像素，XAML 用有效像素
            double captionHeight = AppWindow.TitleBar.Height / scale;
            double captionWidth = AppWindow.TitleBar.RightInset / scale;

            HeaderGrid.Height = Math.Max(32, captionHeight);
            HeaderGrid.Margin = new Thickness(0, 0, Math.Max(0, captionWidth), 0);
        }

        private const int DwmwaUseImmersiveDarkMode = 20;
        private const int DwmwaWindowCornerPreference = 33;
        private const int DwmwcpRound = 2;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);

        [DllImport("user32.dll")]
        private static extern nint GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(nint hwnd);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(nint hwnd);

        /// <summary>窗口圆角交给 DWM 的 DWMWCP_ROUND，并按主题设置深色边框。</summary>
        private void ApplyWindowChrome()
        {
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (hwnd == 0)
            {
                return;
            }

            int round = DwmwcpRound;
            DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));

            int immersiveDark = (Content as FrameworkElement)?.ActualTheme == ElementTheme.Dark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref immersiveDark, sizeof(int));
        }

        /// <summary>显示在鼠标所在的显示器工作区中央。</summary>
        private void CenterOnScreen()
        {
            try
            {
                DisplayArea area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
                RectInt32 work = area.WorkArea;

                // 目标尺寸为 840×1240；屏幕放不下时按工作区留出边距收缩
                int width = Math.Min(PopupWidth, Math.Max(360, work.Width - 80));
                int height = Math.Min(PopupHeight, Math.Max(480, work.Height - 80));

                int x = work.X + Math.Max(0, (work.Width - width) / 2);
                int y = work.Y + Math.Max(0, (work.Height - height) / 2);

                AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
            }
            catch (Exception ex)
            {
                AppLog.Error("AI 单词窗口定位失败", ex);
            }
        }
    }
}
