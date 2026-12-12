using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using WindowsPowerTools.Pages;
using WindowsPowerTools.Services;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace WindowsPowerTools
{
    /// <summary>
    /// 主窗口：无系统边框/标题栏 + 自绘极简标题栏 + 左侧导航栏 + 内容 Frame。
    /// </summary>
    public sealed partial class MainWindow : Window
    {
        private readonly OverlappedPresenter? _presenter;

        /// <summary>托盘图标；窗口关闭后仍存活，直到用户选择「退出」。</summary>
        private TrayIcon? _trayIcon;

        /// <summary>「快捷键置顶窗口」用的全局快捷键。</summary>
        private GlobalHotKey? _hotKey;

        /// <summary>把「当前前台（激活）窗口」置顶 / 取消置顶，并绘制提示边框。</summary>
        private readonly WindowPinService _windowPinService = new();

        /// <summary>「窗口反捕获」用的全局快捷键；一个 GlobalHotKey 实例只能绑定一个组合键。</summary>
        private GlobalHotKey? _antiCaptureHotKey;

        /// <summary>把「当前前台（激活）窗口」设为捕获时排除 / 恢复正常，并绘制提示边框。</summary>
        private readonly AntiCaptureService _antiCaptureService = new();

        /// <summary>「AI 单词全局唤醒」用的全局快捷键。</summary>
        private GlobalHotKey? _aiWakeHotKey;

        /// <summary>「AI 单词全局唤醒」用的鼠标多击检测。</summary>
        private MultiClickWatcher? _aiWakeClickWatcher;

        /// <summary>
        /// 「卡死窗口强制关闭」（2 秒内按两次 Alt + F4）。
        /// 检测走原始输入（<see cref="MouseButtonSink.AltF4Pressed"/>），不用低级键盘钩子：
        /// 钩子会被系统静默卸载，之后完全收不到按键，原始输入没有这个问题。
        /// </summary>
        private bool _killHungSuspended;

        /// <summary>第一次按下 Alt + F4 时的前台窗口所属进程 ID 与时间戳。</summary>
        private uint _hungProcessId;
        private long _hungFirstPressTick;
        private bool _killHungBusy;

        /// <summary>结束这些系统关键进程会直接导致蓝屏，强制关闭时跳过。</summary>
        private static readonly HashSet<string> CriticalProcessNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "system",
            "registry",
            "smss",
            "csrss",
            "wininit",
            "services",
            "lsass",
            "winlogon",
            "memory compression",
        };

        /// <summary>「快捷键置顶窗口」的鼠标多击检测（第二种触发方式）。</summary>
        private MultiClickWatcher? _pinClickWatcher;

        /// <summary>「窗口反捕获」的鼠标多击检测（第二种触发方式）。</summary>
        private MultiClickWatcher? _antiCaptureClickWatcher;

        /// <summary>全局唤醒查词结果弹窗（同一时间只保留一个）。</summary>
        private AiWordPopupWindow? _wordPopup;

        /// <summary>定时跟随被置顶窗口的位置与大小。</summary>
        private DispatcherTimer? _pinFollowTimer;

        /// <summary>是否正在真正退出应用（真退出时不再拦截关闭、并负责销毁托盘图标）。</summary>
        private bool _isExiting;

        /// <summary>管理员身份检查是否已执行（仅在首次激活时检查一次）。</summary>
        private bool _adminChecked;

        public MainWindow()
        {
            InitializeComponent();

            // 提权窗口（高完整性级别）默认收不到资源管理器（中完整性级别）的拖放消息（UIPI）。
            // 这里放开消息过滤，并用 DragAcceptFiles + WM_DROPFILES 接管文件拖入，转成事件供页面使用。
            // 同时记录主窗口句柄：RawInput 键盘和弦（Ctrl+C/X/V）只在前台是本窗口时转发。
            DispatcherQueue.TryEnqueue(() =>
            {
                nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                MouseButtonSink.MainWindowHandle = hwnd;
                WindowDropService.Attach(hwnd);
            });

            // 窗口内部右下角的成功操作气泡（带文件操作进度条与停止按钮）
            ToastService.Initialize(
                ToastHost, ToastText, ToastIcon, ToastProgress, ToastStopButton, ToastStopText);

            // 进入时先检测管理员身份；是管理员则启用令牌中的全部特权（供首页展示）
            PrivilegeService.Initialize();

            // 记录本次实际拿到的权限，便于排查「功能没权限」类问题
            AppLog.Operation(PrivilegeService.IsElevated
                ? $"启动：以管理员身份运行，已启用特权 {PrivilegeService.EnabledCount}/{PrivilegeService.TotalCount}（{string.Join(", ", PrivilegeService.EnabledNames)}）"
                : "启动：未以管理员身份运行");

            // 亚克力毛玻璃背景，由系统随明暗主题自动着色。
            // 必须使用系统内置的 DesktopAcrylicBackdrop：自定义 SystemBackdrop 时，
            // 切换 RequestedTheme 会触发框架回调 OnDefaultSystemBackdropConfigurationChanged，
            // 其基类实现会抛 ArgumentException（表现为 0xC000027B 卡死崩溃）。
            if (DesktopAcrylicController.IsSupported())
            {
                SystemBackdrop = new DesktopAcrylicBackdrop();
            }

            // 默认主题来自配置文件
            SetTheme(AppSettings.Theme);

            // 内容延伸进标题栏区域，并把自绘标题栏注册为窗口拖动区域
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);

            _presenter = AppWindow.Presenter as OverlappedPresenter;

            // 只做两件事：窗口圆角 + 深色边框（其余交给系统默认边框，避免出现标题栏顶部的 1px 黑边）
            ApplyWindowChrome();

            // 界面首帧加载完成后再检查管理员身份：非管理员弹提示后退出。
            // 直接在首次 Activated 里弹 ContentDialog 时窗口首帧尚未渲染完成，弹层不会合成，
            // 表现为「要切换一次窗口才弹出」，故改到内容加载完成后（并再延后一帧）执行。
            if (Content is FrameworkElement rootElement)
            {
                rootElement.Loaded += OnRootContentLoaded;
            }

            // 记录系统标题栏实际预留的左右内边距（系统标题栏按钮宽度）
            TrayIcon.Log($"TitleBar: LeftInset={AppWindow.TitleBar.LeftInset} " +
                $"RightInset={AppWindow.TitleBar.RightInset} Height={AppWindow.TitleBar.Height}");

            ContentFrame.Navigate(typeof(HomePage));

            SetUpTrayIcon();

            SetUpGlobalHotKey();

            SetUpAiWake();

            SetUpPinFollowTimer();

            ApplyLanguage();
            ApplyAdvancedMode();
            ApplyAiEnabled();
            Localization.LanguageChanged += ApplyLanguage;

            // 点击关闭按钮：按设置决定「隐藏到托盘」还是「退出程序」。
            // 使用 AppWindow.Closing（而非 Window.Closed）才能取消系统默认的关闭行为。
            AppWindow.Closing += OnAppWindowClosing;
        }

        /// <summary>
        /// 主窗口右侧页面区域（窗口宽度减去左侧导航栏）在屏幕上的矩形，单位为物理像素。
        /// 供进程属性 / 窗口详情等子窗口对齐使用；布局尚未完成时返回全零。
        /// </summary>
        internal RectInt32 GetContentAreaRect()
        {
            try
            {
                if (Content is not FrameworkElement root || ContentFrame.XamlRoot is null)
                {
                    return default;
                }

                double scale = ContentFrame.XamlRoot.RasterizationScale;
                Point offset = ContentFrame.TransformToVisual(root)
                    .TransformPoint(new Point(0, 0));
                PointInt32 origin = AppWindow.Position;

                int width = (int)Math.Round(ContentFrame.ActualWidth * scale);
                int height = (int)Math.Round(ContentFrame.ActualHeight * scale);
                if (width <= 0 || height <= 0)
                {
                    return default;
                }

                return new RectInt32(
                    origin.X + (int)Math.Round(offset.X * scale),
                    origin.Y + (int)Math.Round(offset.Y * scale),
                    width,
                    height);
            }
            catch (Exception ex)
            {
                AppLog.Error("获取主窗口页面区域失败", ex);
                return default;
            }
        }

        /// <summary>创建托盘图标，并接好双击打开 / 右键退出的交互。</summary>
        private void SetUpTrayIcon()
        {
            try
            {
                TrayIcon.Log("SetUpTrayIcon: 开始创建托盘图标");
                _trayIcon = new TrayIcon(Localization.T("TrayIconTooltip"));

                // 单击 / 双击托盘图标：显示并激活主界面
                _trayIcon.Clicked += ShowFromTray;

                // 右键菜单：关闭（文案取自当前语言，弹出时实时求值）
                _trayIcon.AddCommand(1, () => Localization.T("TrayMenuClose"), ExitApplication);
                TrayIcon.Log("SetUpTrayIcon: 完成");
            }
            catch (Exception ex)
            {
                // 托盘创建失败不应影响主程序使用，但要留下日志便于排查
                AppLog.Error("SetUpTrayIcon 异常", ex);
                _trayIcon = null;
            }
        }

        /// <summary>关闭按钮被点击时触发；开启「回退到托盘」则取消关闭并隐藏窗口。</summary>
        private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
        {
            if (!_isExiting && AppSettings.MinimizeToTray)
            {
                TrayIcon.Log("AppWindow.Closing: 取消关闭并隐藏到托盘");
                args.Cancel = true;
                HideToTray();
                return;
            }

            // 真正关闭窗口：在这里统一销毁托盘图标与全局快捷键，否则通知区域会残留一个失效的「幽灵」图标
            TrayIcon.Log("AppWindow.Closing: 允许关闭，销毁托盘图标");

            // 先停止勒索病毒防护（删除诱饵文件），再停止驱动
            RansomwareGuardService.Stop();

            // 退出时检测驱动状态并停止（与进程退出 / 看门狗共用同一个幂等入口）
            DriverLoadService.StopIfRunningOnExit("主窗口关闭");

            _trayIcon?.Dispose();
            _trayIcon = null;

            _hotKey?.Dispose();
            _hotKey = null;

            _pinFollowTimer?.Stop();
            _pinFollowTimer = null;
            _windowPinService.Dispose();

            _antiCaptureHotKey?.Dispose();
            _antiCaptureHotKey = null;
            _antiCaptureService.Dispose();

            _aiWakeHotKey?.Dispose();
            _aiWakeHotKey = null;

            _aiWakeClickWatcher?.Dispose();
            _aiWakeClickWatcher = null;

            MouseButtonSink.AltF4Pressed -= OnRawAltF4Pressed;

            _pinClickWatcher?.Dispose();
            _pinClickWatcher = null;

            _antiCaptureClickWatcher?.Dispose();
            _antiCaptureClickWatcher = null;

            _wordPopup?.Close();
            _wordPopup = null;
        }

        /// <summary>创建全局快捷键服务，并接上「置顶 / 取消置顶」与「窗口反捕获」动作。</summary>
        private void SetUpGlobalHotKey()
        {
            try
            {
                _hotKey = new GlobalHotKey();
                _hotKey.Pressed += ToggleAlwaysOnTop;
                _hotKey.Captured += key => PinHotKeyCaptured?.Invoke(key);
            }
            catch (Exception ex)
            {
                // 快捷键创建失败不影响主程序使用
                AppLog.Error("SetUpGlobalHotKey 异常：" + ex.Message);
                _hotKey = null;
            }

            try
            {
                _antiCaptureHotKey = new GlobalHotKey();
                _antiCaptureHotKey.Pressed += ToggleAntiCapture;
                _antiCaptureHotKey.Captured += key => AntiCaptureHotKeyCaptured?.Invoke(key);
            }
            catch (Exception ex)
            {
                AppLog.Error("SetUpGlobalHotKey（反捕获）异常：" + ex.Message);
                _antiCaptureHotKey = null;
            }

            try
            {
                _pinClickWatcher = new MultiClickWatcher();
                _pinClickWatcher.Triggered += ToggleAlwaysOnTop;
            }
            catch (Exception ex)
            {
                AppLog.Error("SetUpGlobalHotKey（置顶多击）异常", ex);
                _pinClickWatcher = null;
            }

            try
            {
                // 卡死窗口强制关闭：Alt + F4 由键盘原始输入检测（不吞按键）。
                // 不用低级键盘钩子：回调超时会被系统静默卸载，之后完全收不到按键（日志也没有）。
                MouseButtonSink.EnsureStarted();
                MouseButtonSink.AltF4Pressed -= OnRawAltF4Pressed;
                MouseButtonSink.AltF4Pressed += OnRawAltF4Pressed;
            }
            catch (Exception ex)
            {
                AppLog.Error("SetUpGlobalHotKey（卡死窗口）异常", ex);
            }

            try
            {
                _antiCaptureClickWatcher = new MultiClickWatcher();
                _antiCaptureClickWatcher.Triggered += ToggleAntiCapture;
            }
            catch (Exception ex)
            {
                AppLog.Error("SetUpGlobalHotKey（反捕获多击）异常", ex);
                _antiCaptureClickWatcher = null;
            }

            ApplyPinHotKey();
            ApplyAntiCaptureHotKey();
            ApplyPinMouse();
            ApplyAntiCaptureMouse();
            ApplyKillHungWindowHotKey();
        }

        /// <summary>按当前设置更新「置顶窗口」的鼠标多击触发。</summary>
        public void ApplyPinMouse() =>
            _pinClickWatcher?.Configure(AppSettings.PinWindowMouseEnabled, AppSettings.PinWindowClickCount);

        /// <summary>按当前设置更新「窗口反捕获」的鼠标多击触发。</summary>
        public void ApplyAntiCaptureMouse() =>
            _antiCaptureClickWatcher?.Configure(AppSettings.AntiCaptureMouseEnabled, AppSettings.AntiCaptureClickCount);

        // ------------------------------------------------------------------
        // AI 单词 · 全局唤醒（快捷键 / 鼠标多击）
        // ------------------------------------------------------------------

        /// <summary>创建「全局唤醒」的快捷键钩子与鼠标多击检测，并按当前设置启用。</summary>
        private void SetUpAiWake()
        {
            try
            {
                _aiWakeHotKey = new GlobalHotKey();
                _aiWakeHotKey.Pressed += TriggerAiWordWake;
                _aiWakeHotKey.Captured += key => AiWakeHotKeyCaptured?.Invoke(key);
            }
            catch (Exception ex)
            {
                AppLog.Error("SetUpAiWake（快捷键）异常", ex);
                _aiWakeHotKey = null;
            }

            try
            {
                _aiWakeClickWatcher = new MultiClickWatcher();
                _aiWakeClickWatcher.Triggered += TriggerAiWordWakeByMouse;
            }
            catch (Exception ex)
            {
                AppLog.Error("SetUpAiWake（鼠标多击）异常", ex);
                _aiWakeClickWatcher = null;
            }

            ApplyAiWakeHotKey();
            ApplyAiWakeMouse();
        }

        /// <summary>录入「全局唤醒」快捷键期间，钩子独占捕获到的按键（已切回 UI 线程）。</summary>
        internal event Action<GlobalHotKey.CapturedKey>? AiWakeHotKeyCaptured;

        /// <summary>按当前设置启用 / 停用「全局唤醒」快捷键。</summary>
        public void ApplyAiWakeHotKey()
        {
            if (_aiWakeHotKey is null)
            {
                return;
            }

            if (AppSettings.AiEnabled && AppSettings.AiWakeHotkeyEnabled)
            {
                _aiWakeHotKey.Apply(AppSettings.AiWakeHotkey);
            }
            else
            {
                _aiWakeHotKey.Clear();
            }
        }

        /// <summary>按当前设置更新鼠标多击检测。</summary>
        public void ApplyAiWakeMouse() =>
            _aiWakeClickWatcher?.Configure(
                AppSettings.AiEnabled && AppSettings.AiWakeMouseEnabled,
                AppSettings.AiWakeClickCount);

        /// <summary>进入「全局唤醒」快捷键录入：其余钩子全部停用，由它独占键盘。</summary>
        public void BeginAiWakeHotKeyCapture()
        {
            _hotKey?.Clear();
            _antiCaptureHotKey?.Clear();
            _aiWakeHotKey?.Clear();
            _killHungSuspended = true;
            _aiWakeHotKey?.BeginCapture();
        }

        /// <summary>结束「全局唤醒」快捷键录入，恢复正常按键通路。</summary>
        public void EndAiWakeHotKeyCapture()
        {
            _aiWakeHotKey?.EndCapture();
            ApplyPinHotKey();
            ApplyAntiCaptureHotKey();
            ApplyAiWakeHotKey();
            ApplyKillHungWindowHotKey();
        }

        /// <summary>
        /// 全局唤醒：直接弹出 AI 单词界面（长方形小窗），不读取选中内容、不激活主界面。
        /// 小窗失去焦点（点击窗口外任意地方）即关闭。
        /// </summary>
        private void TriggerAiWordWake()
        {
            if (!AppSettings.AiEnabled)
            {
                return;
            }

            AppLog.Operation("全局唤醒：打开 AI 单词窗口");
            ShowWordPopup();
        }

        /// <summary>鼠标多击唤醒：与快捷键区分开，供小窗启用防误触判断。</summary>
        private void TriggerAiWordWakeByMouse()
        {
            if (!AppSettings.AiEnabled)
            {
                return;
            }

            AppLog.Operation("全局唤醒：鼠标多击打开 AI 单词窗口");
            ShowWordPopup(wokenByMouse: true);
        }

        /// <summary>供 AI 页右上角「AI 单词」按钮调用：打开查词小窗。</summary>
        public void ShowAiWordWindow()
        {
            if (!AppSettings.AiEnabled)
            {
                return;
            }

            ShowWordPopup();
        }

        /// <summary>打开主窗口 AI 页并展开右上角的 AI 配置（用于未配置 API KEY 时引导填写）。</summary>
        public void ShowAiConfig()
        {
            if (!AppSettings.AiEnabled)
            {
                return;
            }

            ShowFromTray();
            NavigateByTag("ai");
            SelectNavItem("ai");

            if (ContentFrame.Content is AiPage ai)
            {
                ai.OpenAiConfig();
            }
        }

        /// <summary>打开设置页。</summary>
        public void ShowSettingsPage()
        {
            ShowFromTray();
            NavigateByTag("settings");
            SelectNavItem("settings");
        }

        /// <summary>AI 单词窗「转入对话」：打开主窗口、切到 AI 页，并把该单词作为提问发进对话。</summary>
        public void TransferWordToChat(string word)
        {
            if (!AppSettings.AiEnabled)
            {
                return;
            }

            ShowFromTray();
            NavigateByTag("ai");
            SelectNavItem("ai");

            if (ContentFrame.Content is AiPage ai)
            {
                ai.StartWordChat(word);
            }
        }

        /// <summary>弹出 AI 单词小窗（同一时间只保留一个）。</summary>
        private void ShowWordPopup(bool wokenByMouse = false)
        {
            try
            {
                var popup = new AiWordPopupWindow(wokenByMouse);
                popup.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_wordPopup, popup))
                    {
                        _wordPopup = null;
                    }
                };

                _wordPopup?.Close();
                _wordPopup = popup;

                // 鼠标多击唤起时窗口可能抢不到前台焦点，交给钩子判断「点了窗口外面」来关闭
                if (_aiWakeClickWatcher is { } clickWatcher)
                {
                    popup.AttachClickWatcher(clickWatcher);
                }

                popup.Activate();
                popup.BringToForeground();
            }
            catch (Exception ex)
            {
                AppLog.Error("显示 AI 单词窗口失败", ex);
            }
        }

        internal event Action<GlobalHotKey.CapturedKey>? PinHotKeyCaptured;

        /// <summary>按当前设置启用 / 停用「置顶窗口」全局快捷键。由超级功能页在设置变化后调用。</summary>
        public void ApplyPinHotKey()
        {
            if (_hotKey is null)
            {
                return;
            }

            if (AppSettings.PinWindowHotkeyEnabled)
            {
                _hotKey.Apply(AppSettings.PinWindowHotkey);
            }
            else
            {
                _hotKey.Clear();
            }
        }

        /// <summary>
        /// 进入快捷键录入：先阻断当前全局快捷键，再让钩子独占键盘。
        /// 独占期间所有按键都被吞掉（系统快捷键与其他程序都收不到），
        /// 组合键改由 <see cref="PinHotKeyCaptured"/> 回调给录入界面。
        /// </summary>
        public void BeginPinHotKeyCapture()
        {
            _hotKey?.Clear();
            // 另一个钩子会先收到按键，录入期间也必须停用，否则会顺带触发反捕获
            _antiCaptureHotKey?.Clear();
            _aiWakeHotKey?.Clear();
            _killHungSuspended = true;
            _hotKey?.BeginCapture();
        }

        /// <summary>结束快捷键录入，恢复正常按键通路。</summary>
        public void EndPinHotKeyCapture()
        {
            _hotKey?.EndCapture();
            ApplyPinHotKey();
            ApplyAntiCaptureHotKey();
            ApplyAiWakeHotKey();
            ApplyKillHungWindowHotKey();
        }

        /// <summary>录入反捕获快捷键期间，钩子独占捕获到的按键（已切回 UI 线程）。</summary>
        internal event Action<GlobalHotKey.CapturedKey>? AntiCaptureHotKeyCaptured;

        /// <summary>按当前设置启用 / 停用「窗口反捕获」全局快捷键。</summary>
        public void ApplyAntiCaptureHotKey()
        {
            if (_antiCaptureHotKey is null)
            {
                return;
            }

            if (AppSettings.AntiCaptureEnabled)
            {
                _antiCaptureHotKey.Apply(AppSettings.AntiCaptureHotkey);
            }
            else
            {
                _antiCaptureHotKey.Clear();
            }
        }

        /// <summary>按当前设置启用 / 停用「卡死窗口强制关闭」（2 秒内按两次 Alt + F4）。</summary>
        public void ApplyKillHungWindowHotKey()
        {
            _killHungSuspended = false;

            if (!AppSettings.KillHungWindowEnabled)
            {
                ResetHungProcess();
                return;
            }

            // 检测走键盘原始输入：不吞按键，普通窗口的 Alt+F4 仍然正常关闭。
            // 注册失败时会每几秒自动重试，这里只记录当前状态。
            AppLog.Debug("卡死窗口强制关闭：已启用（Alt + F4 由键盘原始输入检测，" +
                (MouseButtonSink.KeyboardAvailable ? "已就绪）" : "等待注册，稍后自动重试）"));
        }

        /// <summary>
        /// 原始输入检测到 Alt + F4（在接收线程上触发，已经过滤掉普通 F4 与长按重复）。
        /// 切回界面线程再做双击判断与结束进程。
        /// </summary>
        private void OnRawAltF4Pressed()
        {
            if (_killHungSuspended || !AppSettings.KillHungWindowEnabled)
            {
                return;
            }

            if (!DispatcherQueue.TryEnqueue(OnKillHungWindowPressed))
            {
                AppLog.Debug("卡死窗口强制关闭：事件派发到界面线程失败");
            }
        }

        /// <summary>
        /// 第一次按 Alt+F4 记录前台窗口所属进程；2 秒内在该进程的任意窗口上再按一次才执行强制结束，
        /// 避免前台窗口已经切换到其他进程时误杀。
        /// </summary>
        private void OnKillHungWindowPressed()
        {
            if (!AppSettings.KillHungWindowEnabled)
            {
                ResetHungProcess();
                return;
            }

            nint foreground = GetForegroundWindow();
            if (foreground == 0)
            {
                ResetHungProcess();
                return;
            }

            GetWindowThreadProcessId(foreground, out uint processId);
            if (processId == 0 || processId == (uint)Environment.ProcessId)
            {
                ResetHungProcess();
                return;
            }

            long now = Environment.TickCount64;
            if (_hungProcessId == processId
                && _hungFirstPressTick != 0
                && now - _hungFirstPressTick <= 2000)
            {
                AppLog.Debug($"卡死窗口强制关闭：第二次按下 Alt + F4，结束进程 {processId}");
                ResetHungProcess();
                _ = ForceCloseHungWindowAsync(processId);
                return;
            }

            AppLog.Debug($"卡死窗口强制关闭：第一次按下 Alt + F4，记录前台进程 {processId}");
            _hungProcessId = processId;
            _hungFirstPressTick = now;
        }

        private void ResetHungProcess()
        {
            _hungProcessId = 0;
            _hungFirstPressTick = 0;
        }

        /// <summary>先普通结束进程；失败且高级模式 + 驱动已加载时改用内核结束。</summary>
        private async Task ForceCloseHungWindowAsync(uint processId)
        {
            if (_killHungBusy)
            {
                return;
            }

            _killHungBusy = true;
            try
            {
                string processName;
                try
                {
                    using Process process = Process.GetProcessById((int)processId);
                    processName = process.ProcessName;
                }
                catch (Exception)
                {
                    processName = processId.ToString();
                }

                if (CriticalProcessNames.Contains(processName))
                {
                    _trayIcon?.ShowBalloon(
                        Localization.T("HungKillBlockedTitle"),
                        string.Format(Localization.T("HungKillBlockedText"), processName));
                    return;
                }

                bool success = ProcessInfoService.Terminate(processId).Success;
                if (success)
                {
                    // 结束请求已下发，但卡死进程可能迟迟不退出；等待后仍存活才尝试驱动
                    await Task.Delay(700);
                    try
                    {
                        using Process process = Process.GetProcessById((int)processId);
                        success = process.HasExited;
                    }
                    catch (Exception)
                    {
                        success = true;
                    }
                }

                if (!success && AppSettings.AdvancedMode && DriverClient.IsDriverRunning())
                {
                    foreach (ProcessKillMethod method in new[]
                    {
                        ProcessKillMethod.ZwTerminateProcess,
                        ProcessKillMethod.PsTerminateProcess,
                        ProcessKillMethod.PspTerminateProcess,
                    })
                    {
                        if (DriverClient.TerminateProcess(processId, method, out _) == DriverCallState.Success)
                        {
                            success = true;
                            break;
                        }
                    }
                }

                if (success)
                {
                    AppLog.Operation($"卡死窗口强制关闭：已结束 {processName}（PID {processId}）");
                    _trayIcon?.ShowBalloon(
                        Localization.T("HungKillSuccessTitle"),
                        string.Format(Localization.T("HungKillSuccessText"), processName, processId));
                }
                else
                {
                    AppLog.Error($"卡死窗口强制关闭失败：{processName}（PID {processId}）");
                    _trayIcon?.ShowBalloon(
                        Localization.T("HungKillFailedTitle"),
                        string.Format(Localization.T("HungKillFailedText"), processName, processId));
                }
            }
            finally
            {
                _killHungBusy = false;
            }
        }

        /// <summary>进入反捕获快捷键录入：两个钩子都先停用，再由反捕获钩子独占键盘。</summary>
        public void BeginAntiCaptureHotKeyCapture()
        {
            _hotKey?.Clear();
            _antiCaptureHotKey?.Clear();
            _aiWakeHotKey?.Clear();
            _killHungSuspended = true;
            _antiCaptureHotKey?.BeginCapture();
        }

        /// <summary>结束反捕获快捷键录入，恢复正常按键通路。</summary>
        public void EndAntiCaptureHotKeyCapture()
        {
            _antiCaptureHotKey?.EndCapture();
            ApplyPinHotKey();
            ApplyAntiCaptureHotKey();
            ApplyAiWakeHotKey();
            ApplyKillHungWindowHotKey();
        }

        /// <summary>反捕获边框外观变化后重绘。</summary>
        public void RefreshAntiCaptureBorder() => _antiCaptureService.RefreshAppearance();

        /// <summary>
        /// 全局快捷键触发：把当前前台窗口在「反捕获 / 取消反捕获」之间切换。
        /// 开启成功 / 取消 / 注入失败分别播放不同提示音（提示音开关打开时）。
        /// </summary>
        private void ToggleAntiCapture()
        {
            AntiCaptureService.ToggleResult result = _antiCaptureService.ToggleForegroundWindow();

            if (!AppSettings.AntiCaptureSoundEnabled)
            {
                return;
            }

            switch (result)
            {
                case AntiCaptureService.ToggleResult.Enabled:
                    PlayWavSound("lineAdd.wav");
                    break;
                case AntiCaptureService.ToggleResult.Disabled:
                    PlayWavSound("lineDelete.wav");
                    break;
                case AntiCaptureService.ToggleResult.Failed:
                    PlayWavSound("error.wav", 400);
                    break;
            }
        }

        /// <summary>定时跟随被置顶窗口，更新提示边框的位置与大小。</summary>
        private void SetUpPinFollowTimer()
        {
            _pinFollowTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
            _pinFollowTimer.Tick += (_, _) =>
            {
                // 位置 / 大小仍需定时跟随；层级由边框与窗口的 owner 关系自动维护
                _windowPinService.UpdateAll();
                _antiCaptureService.UpdateAll();
            };
            _pinFollowTimer.Start();
        }

        /// <summary>边框粗细 / 颜色变化后重绘所有置顶提示边框。</summary>
        public void RefreshPinBorder() => _windowPinService.RefreshAppearance();

        /// <summary>
        /// 全局快捷键触发：把「当前前台（激活）窗口」在置顶 / 取消置顶之间切换。
        /// 置顶成功 / 取消置顶分别播放不同提示音（提示音开关打开时）。
        /// </summary>
        private void ToggleAlwaysOnTop()
        {
            bool pinned = _windowPinService.ToggleForegroundWindow();

            if (AppSettings.PinSoundEnabled)
            {
                PlayWavSound(pinned ? "lineAdd.wav" : "lineDelete.wav");
            }
        }

        /// <summary>播放 audio 目录下的提示音（由 SoundService 选择 MediaPlayer / winmm / Beep）。</summary>
        private static void PlayWavSound(string fileName, uint fallbackFrequency = 70) =>
            SoundService.Play(fileName, fallbackFrequency);

        [DllImport("user32.dll")]
        private static extern nint GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);

        /// <summary>隐藏窗口到托盘。</summary>
        private void HideToTray()
        {
            // 用 AppWindow.Hide() 隐藏整个窗口（比最小化更彻底：不出现在任务栏）。
            // 窗口样式被手动剥离过，失败时回退到最小化，保证用户至少能找回界面。
            try
            {
                AppWindow.Hide();
                TrayIcon.Log("HideToTray: AppWindow.Hide() 成功，程序继续在托盘运行");
            }
            catch (Exception ex)
            {
                AppLog.Error("HideToTray: Hide() 失败，回退到最小化：" + ex.Message);
                _presenter?.Minimize();
            }
        }

        /// <summary>从托盘中恢复并激活主界面。</summary>
        private void ShowFromTray()
        {
            try
            {
                AppWindow.Show();
            }
            catch
            {
                // 被最小化时直接 Activate 也能拉回前台
            }

            if (_presenter?.State == OverlappedPresenterState.Minimized)
            {
                _presenter.Restore();
            }

            Activate();
            BringToForeground();
        }

        /// <summary>
        /// 用原生 API 把窗口强制提到最前：先还原最小化状态，再设置为前台窗口。
        /// 被其他实例唤起时，系统前台锁定策略可能拦截单纯的 Activate，需此兜底。
        /// </summary>
        private void BringToForeground()
        {
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (hwnd == 0)
            {
                return;
            }

            if (IsIconic(hwnd))
            {
                ShowWindow(hwnd, SwRestore);
            }

            SetForegroundWindow(hwnd);
        }

        /// <summary>被其他实例唤起时显示并激活主界面。</summary>
        public void ShowFromOtherInstance() => ShowFromTray();

        /// <summary>收到 --exit 请求：走正常退出流程（停驱动、释放托盘与快捷键等资源）。</summary>
        public void ExitFromOtherInstance() => ExitApplication();

        /// <summary>真正退出应用：标记为退出状态后关闭窗口，托盘图标由关闭流程统一释放。</summary>
        private void ExitApplication()
        {
            _isExiting = true;
            Close();
        }

        /// <summary>气泡中的停止按钮：请求取消当前文件操作。</summary>
        private void ToastStopButton_Click(object sender, RoutedEventArgs e) => ToastService.InvokeStop();

        /// <summary>界面内容加载完成后触发一次管理员检查（再延后一帧，确保窗口已渲染）。</summary>
        private void OnRootContentLoaded(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement element)
            {
                element.Loaded -= OnRootContentLoaded;
            }

            // XAML 内容岛的子窗口在首帧后才创建，这里再挂一次，确保拖放落在子窗口上也能收到
            WindowDropService.Attach(WinRT.Interop.WindowNative.GetWindowHandle(this));

            // 用全限定名避免与 Windows.System.DispatcherQueuePriority 冲突
            DispatcherQueue.TryEnqueue(
                Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () => _ = CheckAdministratorAsync());
        }

        /// <summary>
        /// 检查管理员身份：非管理员弹提示（仅「关闭」按钮），关闭后退出程序。
        /// </summary>
        private async Task CheckAdministratorAsync()
        {
            if (_adminChecked)
            {
                return;
            }

            _adminChecked = true;

            if (PrivilegeService.IsElevated)
            {
                // 驱动已由其他进程拉起时也启用自我保护
                _ = Task.Run(DriverLoadService.EnsureSelfProtection);

                // 管理员身份已确认：按设置自动加载内核驱动（未开启高级模式时不执行）
                _ = AutoLoadDriverAsync();
                return;
            }

            try
            {
                var dialog = new ContentDialog
                {
                    // ContentDialog 是独立弹层，不会继承窗口根元素的 RequestedTheme，需显式指定
                    RequestedTheme = AppSettings.Theme,
                    Content = Localization.T("AdminRequired"),
                    CloseButtonText = Localization.T("Close"),
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = Content.XamlRoot,
                };

                await dialog.ShowAsync();
            }
            catch
            {
                // 即使提示框未能显示，也要退出程序
            }

            ExitApplication();
        }

        /// <summary>
        /// 按设置自动加载内核驱动：仅在开启高级模式且开启「启动时自动加载驱动」时执行。
        /// </summary>
        private async Task AutoLoadDriverAsync()
        {
            if (!AppSettings.AdvancedMode || !AppSettings.AutoLoadDriver)
            {
                return;
            }

            (DriverLoadService.LoadState state, int errorCode, string errorMessage) = await Task.Run(() =>
            {
                DriverLoadService.LoadState result = DriverLoadService.Load(
                    out int code, out string message);
                return (result, code, message);
            });

            switch (state)
            {
                case DriverLoadService.LoadState.Success:
                    AppLog.Operation("驱动自动加载：已启动内核服务 WindowsPowerToolsDriver");
                    break;
                case DriverLoadService.LoadState.AlreadyRunning:
                    AppLog.Debug("驱动自动加载：驱动已在运行");
                    break;
                case DriverLoadService.LoadState.Unsupported:
                    AppLog.Operation("驱动自动加载：当前系统不支持（需要 Windows 10 及以上）");
                    break;
                case DriverLoadService.LoadState.NotBuilt:
                    AppLog.Error($"驱动自动加载失败：未找到驱动文件 {DriverLoadService.ExpectedDriverPath}");
                    ToastService.Show(Localization.T("AutoLoadDriverFailedText"));
                    break;
                case DriverLoadService.LoadState.StaleDriver:
                    AppLog.Error("驱动自动加载失败：检测到无法动态卸载的旧版驱动仍在运行");
                    ToastService.Show(Localization.T("AutoLoadDriverFailedText"));
                    break;
                default:
                    AppLog.Error($"驱动自动加载失败：Win32 {errorCode} {errorMessage}");
                    ToastService.Show(Localization.T("AutoLoadDriverFailedText"));
                    break;
            }

            // 驱动就绪后按设置恢复勒索病毒防护
            RansomwareGuardService.SyncWithSettings();
        }

        /// <summary>按当前语言刷新窗口外壳（标题、导航项、标题栏按钮提示）。</summary>
        private void ApplyLanguage()
        {
            Title = Localization.T("AppTitle");
            AppTitleText.Text = Localization.T("AppTitle");
            HomeNavItem.Content = Localization.T("NavHome");
            PowerToolsNavItem.Content = Localization.T("NavPowerTools");
            ProgrammerNavItem.Content = Localization.T("NavProgrammer");
            AiNavItem.Content = Localization.T("NavAi");
            SettingsNavItem.Content = Localization.T("NavSettings");
            SearchPlaceholderText.Text = Localization.T("SearchPlaceholder");
            ToolTipService.SetToolTip(SearchClearButton, Localization.T("TooltipSearchClear"));

            // 托盘提示文字（右键菜单文案需下次弹出时再生效，重启后保持一致）
            if (_trayIcon is not null)
            {
                _trayIcon.Tooltip = Localization.T("TrayIconTooltip");
                _trayIcon.Refresh();
            }

            // 文件右键菜单文案随语言同步
            FileContextMenuService.Apply();
        }

        /// <summary>按设置刷新「高级模式」：只有打开时才显示侧边栏的「程序员」入口。</summary>
        public void ApplyAdvancedMode()
        {
            // 复用搜索过滤逻辑：空查询时按高级模式决定程序员入口是否可见
            ApplySearchFilter(SearchBox.Text.Trim());

            // 需要驱动的功能（强制删除 / 勒索病毒防护）只在高级模式下出现
            if (ContentFrame.Content is PowerToolsPage powerTools)
            {
                powerTools.ApplyAdvancedModeVisibility();
            }

            // 关闭高级模式时移除强制删除右键菜单，并停止勒索病毒防护
            FileContextMenuService.Apply();
            RansomwareGuardService.SyncWithSettings();

            // 关闭高级模式时若正停留在程序员页，退回首页
            if (!AppSettings.AdvancedMode && ContentFrame.Content is ProgrammerPage)
            {
                HomeNavItem.IsSelected = true;
                NavigateTo(typeof(HomePage));
            }
        }

        /// <summary>按设置刷新 AI 功能：关闭时隐藏 AI 入口、停用全局唤醒并退出 AI 页。</summary>
        public void ApplyAiEnabled()
        {
            ApplySearchFilter(SearchBox.Text.Trim());
            ApplyAiWakeHotKey();
            ApplyAiWakeMouse();

            if (AppSettings.AiEnabled)
            {
                return;
            }

            _wordPopup?.Close();

            if (ContentFrame.Content is AiPage)
            {
                HomeNavItem.IsSelected = true;
                NavigateTo(typeof(HomePage));
            }
        }

        private const int DwmwaUseImmersiveDarkMode = 20;
        private const int DwmwaWindowCornerPreference = 33;
        private const int DwmwcpRound = 2;

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(nint hwnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(nint hwnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(nint hwnd);

        private const int SwRestore = 9;

        /// <summary>
        /// 切换整个应用的明暗主题。由设置页调用。毛玻璃由系统随主题自动着色。
        /// </summary>
        public void SetTheme(ElementTheme theme)
        {
            if (Content is FrameworkElement root)
            {
                root.RequestedTheme = theme;
            }

            // 主题变化后同步窗口边框的深色标记
            ApplyWindowChrome();
        }

        /// <summary>
        /// 窗口外观只依赖系统默认边框：圆角交给 DWM 的 DWMWCP_ROUND，
        /// 深色主题下让 DWM 用深色规则绘制边框（否则会浅色描边）。
        /// </summary>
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

        private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
        {
            if (args.SelectedItem is NavigationViewItem { Tag: string tag })
            {
                NavigateByTag(tag);
            }
        }

        private void NavigateByTag(string tag)
        {
            switch (tag)
            {
                case "home":
                    NavigateTo(typeof(HomePage));
                    break;
                case "powertools":
                    NavigateTo(typeof(PowerToolsPage));
                    break;
                case "programmer":
                    NavigateTo(typeof(ProgrammerPage));
                    break;
                case "ai":
                    if (AppSettings.AiEnabled)
                    {
                        NavigateTo(typeof(AiPage));
                    }
                    else
                    {
                        NavigateTo(typeof(HomePage));
                    }

                    break;
                case "settings":
                    NavigateTo(typeof(SettingsPage));
                    break;
            }
        }

        /// <summary>离开后超过 1 分钟未再次打开的页面。</summary>
        private readonly Dictionary<Page, DispatcherTimer> _pageEvictions = new();

        private void NavigateTo(System.Type pageType)
        {
            Page? previous = ContentFrame.Content as Page;

            if (ContentFrame.CurrentSourcePageType != pageType)
            {
                ContentFrame.Navigate(pageType);
            }

            if (ContentFrame.Content is Page current)
            {
                CancelPageEviction(current);
            }

            // 普通页面默认不缓存；需要保留状态的页面在离开 1 分钟后销毁（AI 页面除外）
            if (previous is not null
                && !ReferenceEquals(previous, ContentFrame.Content)
                && previous is not AiPage
                && previous.NavigationCacheMode != NavigationCacheMode.Disabled)
            {
                SchedulePageEviction(previous);
            }
        }

        private void SchedulePageEviction(Page page)
        {
            CancelPageEviction(page);

            var timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                _pageEvictions.Remove(page);

                if (!ReferenceEquals(ContentFrame.Content, page))
                {
                    try
                    {
                        // 置为 Disabled 后 Frame 会把该页面实例移出缓存
                        page.NavigationCacheMode = NavigationCacheMode.Disabled;
                        AppLog.Debug($"页面缓存：超过 1 分钟未打开，已销毁 {page.GetType().Name}");
                    }
                    catch (Exception ex)
                    {
                        AppLog.Error($"页面缓存：销毁 {page.GetType().Name} 失败", ex);
                    }
                }
            };

            _pageEvictions[page] = timer;
            timer.Start();
        }

        private void CancelPageEviction(Page page)
        {
            if (_pageEvictions.Remove(page, out DispatcherTimer? timer))
            {
                timer.Stop();
            }
        }

        /// <summary>
        /// 打开某个功能（首页快捷栏调用）：先切到功能所在页面，再让页面直接执行该功能。
        /// 页面刚导航过来时还没加载完成，由页面自己在 Loaded 后补执行。
        /// </summary>
        public void OpenFeature(string featureId)
        {
            SearchKeyword? feature = AppSettings.FindFeature(featureId);
            if (feature is null)
            {
                AppLog.Debug($"OpenFeature：未找到功能 {featureId}");
                return;
            }

            AppLog.Debug($"OpenFeature：{featureId} → Tag={feature.Tag}");

            NavigateByTag(feature.Tag);
            SelectNavItem(feature.Tag);

            switch (ContentFrame.Content)
            {
                case HomePage home:
                    home.InvokeFeature(featureId);
                    break;
                case PowerToolsPage tools:
                    tools.InvokeFeature(featureId);
                    break;
                case AiPage ai:
                    ai.InvokeFeature(featureId);
                    break;
            }
        }

        // ------------------------------------------------------------------
        // 侧边栏全局搜索
        // ------------------------------------------------------------------

        /// <summary>导航项及其搜索关键词 Tag。</summary>
        private IEnumerable<(NavigationViewItem Item, string Tag)> NavItems()
        {
            yield return (HomeNavItem, "home");
            yield return (PowerToolsNavItem, "powertools");
            yield return (ProgrammerNavItem, "programmer");
            yield return (AiNavItem, "ai");
            yield return (SettingsNavItem, "settings");
        }

        /// <summary>输入法正在合成候选（例如正在打拼音）时为 true，此时暂不搜索。</summary>
        private bool _searchComposing;

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            string query = SearchBox.Text.Trim();
            SearchClearButton.Visibility = query.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            SearchPlaceholderText.Visibility = query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

            // 输入法合成中（如正在打拼音）不触发搜索：结果下拉会改变窗口激活状态，导致输入法被强制提交/退出
            if (_searchComposing)
            {
                return;
            }

            ApplySearchFilter(query);
            ShowSearchResults(query);
        }

        private void SearchBox_TextCompositionStarted(TextBox sender, TextCompositionStartedEventArgs args)
        {
            _searchComposing = true;
            SearchResultsPopup.IsOpen = false;
        }

        private void SearchBox_TextCompositionEnded(TextBox sender, TextCompositionEndedEventArgs args)
        {
            _searchComposing = false;

            // 合成结束（文字已上屏）后再搜索一次
            string query = SearchBox.Text.Trim();
            ApplySearchFilter(query);
            ShowSearchResults(query);
        }

        /// <summary>
        /// 按关键词过滤侧边栏项目：该页面自身或其任一功能选项命中即保留，否则隐藏；清空后全部恢复。
        /// </summary>
        private void ApplySearchFilter(string query)
        {
            foreach ((NavigationViewItem item, string tag) in NavItems())
            {
                // 高级模式关闭时，「程序员」入口始终隐藏；AI 功能关闭时隐藏 AI 入口
                bool available = (AppSettings.AdvancedMode || tag != "programmer")
                    && (AppSettings.AiEnabled || tag != "ai");
                bool visible = available && (query.Length == 0 || PageMatches(tag, query));
                item.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        /// <summary>该页面下的任意条目（页面本身或页面内选项）命中查询串即算命中。</summary>
        private static bool PageMatches(string pageTag, string query)
        {
            foreach (SearchKeyword keyword in AppSettings.SearchKeywords)
            {
                if (keyword.Tag == pageTag && keyword.Matches(query))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>收集所有命中条目（页面 + 页面内功能选项），保持声明顺序。</summary>
        private static List<SearchKeyword> FindMatches(string query)
        {
            var hits = new List<SearchKeyword>();
            foreach (SearchKeyword keyword in AppSettings.SearchKeywords)
            {
                if (!AppSettings.AdvancedMode && keyword.Tag == "programmer")
                {
                    continue;
                }

                if (!AppSettings.AiEnabled && keyword.Tag == "ai")
                {
                    continue;
                }

                if (keyword.Matches(query))
                {
                    hits.Add(keyword);
                }
            }

            return hits;
        }

        /// <summary>把命中的条目显示在搜索框下方的下拉列表中；无命中或未输入时收起。</summary>
        private void ShowSearchResults(string query)
        {
            List<SearchKeyword> hits = query.Length == 0 ? new List<SearchKeyword>() : FindMatches(query);
            if (hits.Count == 0)
            {
                SearchResultsPopup.IsOpen = false;
                return;
            }

            SearchResultsList.ItemsSource = hits;
            PositionSearchResults();
            SearchResultsPopup.IsOpen = true;
        }

        /// <summary>把结果下拉框对齐到搜索框正下方，宽度与搜索框一致。</summary>
        private void PositionSearchResults()
        {
            try
            {
                GeneralTransform transform = SearchBox.TransformToVisual(null);
                Point origin = transform.TransformPoint(new Point(0, SearchBox.ActualHeight + 4));
                SearchResultsPanel.Width = SearchBox.ActualWidth > 0 ? SearchBox.ActualWidth : 220;
                SearchResultsPopup.HorizontalOffset = origin.X;
                SearchResultsPopup.VerticalOffset = origin.Y;
            }
            catch
            {
                // 布局尚未完成时忽略定位，系统会放在默认位置
            }
        }

        private void SearchResultsList_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is not SearchKeyword keyword)
            {
                return;
            }

            SearchResultsPopup.IsOpen = false;
            NavigateByTag(keyword.Tag);
            SelectNavItem(keyword.Tag);
        }

        /// <summary>同步侧边栏选中态（会顺带触发一次导航）。</summary>
        private void SelectNavItem(string tag)
        {
            foreach ((NavigationViewItem item, string itemTag) in NavItems())
            {
                if (itemTag == tag)
                {
                    NavView.SelectedItem = item;
                    return;
                }
            }
        }

        private void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Escape)
            {
                SearchResultsPopup.IsOpen = false;
                e.Handled = true;
                return;
            }

            if (e.Key != VirtualKey.Enter)
            {
                return;
            }

            e.Handled = true;

            string query = SearchBox.Text.Trim();
            if (query.Length == 0)
            {
                return;
            }

            List<SearchKeyword> hits = FindMatches(query);
            if (hits.Count == 0)
            {
                return;
            }

            // 回车跳到第一个命中条目所在的页面
            SearchResultsPopup.IsOpen = false;
            NavigateByTag(hits[0].Tag);
            SelectNavItem(hits[0].Tag);
        }

        private void SearchClearButton_Click(object sender, RoutedEventArgs e)
        {
            SearchBox.Text = string.Empty;
            SearchBox.Focus(FocusState.Programmatic);
        }
    }
}
