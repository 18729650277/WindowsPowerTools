using System;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using WindowsPowerTools.Services;

namespace WindowsPowerTools.Pages
{
    /// <summary>
    /// 勒索病毒告警询问窗口：目标进程已由内核暂停，等待用户选择放行或拦截。
    /// 采用 UAC 同款安全桌面样式：全屏遮罩 + 居中圆角卡片，不显示主界面。
    /// </summary>
    public sealed partial class RansomwareAlertWindow : Window
    {
        /// <summary>ZBID_UIACCESS：拦截询问窗口压在其他普通窗口之上。</summary>
        private const uint UiAccessBand = 2;

        private readonly uint _processId;
        private bool _resolved;

        /// <summary>用户完成选择：true = 拦截，false = 放行。</summary>
        public event Action<bool>? Resolved;

        public RansomwareAlertWindow(uint processId)
        {
            InitializeComponent();

            _processId = processId;

            ApplyLanguage();
            ConfigureWindow();
            LoadProcessDetails();

            Activated += (_, _) =>
            {
                BlockButton.Focus(FocusState.Programmatic);
                // 完成一次消息循环后再设置 Z 序层级，避免 HWND 尚未完全就绪
                DispatcherQueue.TryEnqueue(ApplyWindowBand);
            };
        }

        private void ApplyLanguage()
        {
            Title = Localization.T("RansomwareTitle");
            TitleText.Text = Localization.T("RansomwareTitle");
            SuspectText.Text = Localization.T("RansomwareSuspect");
            AllowButton.Content = Localization.T("RansomwareAllow");
            BlockButton.Content = Localization.T("RansomwareBlock");
            HintText.Text = Localization.T("RansomwareHint");
            ToolTipService.SetToolTip(CopyButton, Localization.T("RansomwareCopyPath"));
        }

        private void ConfigureWindow()
        {
            if (Content is FrameworkElement root)
            {
                root.RequestedTheme = AppSettings.Theme;
            }

            try
            {
                AppWindow.Title = Localization.T("RansomwareTitle");

                if (AppWindow.Presenter is OverlappedPresenter presenter)
                {
                    presenter.IsMaximizable = false;
                    presenter.IsMinimizable = false;
                    presenter.IsResizable = false;
                    presenter.IsAlwaysOnTop = true;
                }

                // 安全桌面样式：铺满整个主显示器
                DisplayArea area = DisplayArea.GetFromPoint(
                    new PointInt32(0, 0), DisplayAreaFallback.Primary);
                AppWindow.MoveAndResize(area.OuterBounds);

                // 全屏窗口不要边框与标题栏（圆角由内部卡片提供）
                WindowFrameService.RemoveBorder(this);
            }
            catch (Exception ex)
            {
                AppLog.Error("勒索病毒告警窗口初始化失败", ex);
            }

            // 用户未做出选择前禁止关闭窗口
            AppWindow.Closing += (_, args) => args.Cancel = !_resolved;
        }

        /// <summary>驱动可用时把拦截询问窗口提升到 UIAccess 层级。</summary>
        private void ApplyWindowBand()
        {
            if (!DriverClient.IsDriverRunning())
            {
                return;
            }

            try
            {
                nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                if (hwnd == 0)
                {
                    return;
                }

                DriverCallState state = DriverClient.SetWindowBand(
                    hwnd, UiAccessBand, out int status, out _, out _);
                if (state != DriverCallState.Success)
                {
                    AppLog.Debug($"勒索病毒告警窗口：UIAccess 层级设置失败（{state}，状态 {status}）");
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("勒索病毒告警窗口：设置 UIAccess 层级异常", ex);
            }
        }

        private void LoadProcessDetails()
        {
            string name = _processId.ToString();
            string publisher = string.Empty;
            string path = string.Empty;

            try
            {
                using (var process = System.Diagnostics.Process.GetProcessById((int)_processId))
                {
                    name = process.ProcessName;
                }
            }
            catch
            {
                // 进程可能已退出或权限不足
            }

            try
            {
                ProcessSnapshot snapshot = ProcessInfoService.ReadSnapshot(_processId);
                publisher = snapshot.Publisher;
                path = snapshot.ExecutablePath;
            }
            catch
            {
                // 读取发布者 / 路径失败时保留空值
            }

            ProcessNameText.Text = $"{name}  (PID {_processId})";
            PublisherText.Text = string.IsNullOrEmpty(publisher)
                ? Localization.T("RansomwareUnknownPublisher")
                : publisher;
            PathBox.Text = path;
        }

        private void AllowButton_Click(object sender, RoutedEventArgs e) => Finish(block: false);

        private void BlockButton_Click(object sender, RoutedEventArgs e) => Finish(block: true);

        private void CopyButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var package = new DataPackage();
                package.SetText(PathBox.Text ?? string.Empty);
                Clipboard.SetContent(package);
            }
            catch (Exception ex)
            {
                AppLog.Error("勒索病毒告警窗口：复制路径失败", ex);
            }
        }

        private void Finish(bool block)
        {
            if (_resolved)
            {
                return;
            }

            _resolved = true;
            Resolved?.Invoke(block);
            Close();
        }
    }
}
