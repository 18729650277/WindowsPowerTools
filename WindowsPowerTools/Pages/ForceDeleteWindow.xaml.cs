using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using WindowsPowerTools.Services;

namespace WindowsPowerTools.Pages
{
    /// <summary>
    /// 资源管理器「强制删除」入口的 WinUI 确认窗口。
    /// 该入口由独立进程启动（App.MainWindow 为空），窗口负责完成确认、按需加载驱动、
    /// 批量执行内核强制删除并展示结果，结束后进程自行退出。
    /// </summary>
    public sealed partial class ForceDeleteWindow : Window
    {
        private enum Stage
        {
            Confirm,
            AskDriver,
            Working,
            Done,
        }

        /// <summary>ZBID_SYSTEM_TOOLS：强制删除确认窗口放在系统工具层级。</summary>
        private const uint SystemToolsBand = 16;

        private readonly List<string> _paths = new();
        private readonly List<string> _existing = new();
        private Stage _stage = Stage.Confirm;
        private bool _exitOnClose = true;

        private ForceDeleteWindow(IEnumerable<string> paths)
        {
            InitializeComponent();

            foreach (string path in paths)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                string full;
                try
                {
                    full = Path.GetFullPath(path);
                }
                catch
                {
                    full = path;
                }

                if (!_paths.Exists(p => string.Equals(p, full, StringComparison.OrdinalIgnoreCase)))
                {
                    _paths.Add(full);
                }
            }

            ApplyLanguage();
            ConfigureWindow();

            // 窗口激活并完成一次消息循环后再设置 Z 序层级，避免 HWND 尚未完全就绪
            Activated += (_, _) => DispatcherQueue.TryEnqueue(ApplyWindowBand);

            foreach (string path in _paths)
            {
                if (File.Exists(path))
                {
                    _existing.Add(path);
                }
            }

            if (_paths.Count == 0)
            {
                ShowError(Localization.T("ForceDeleteNoFileText"));
                return;
            }

            if (_existing.Count == 0)
            {
                ShowError(Localization.T("ForceDeleteNotFileText"));
                return;
            }

            ShowConfirm();
        }

        /// <summary>结果窗口：每次都用全新的 Window 实例展示删除结果。</summary>
        private ForceDeleteWindow(string title, IEnumerable<string> paths, string status)
        {
            InitializeComponent();

            ApplyLanguage();
            ConfigureWindow();

            Activated += (_, _) => DispatcherQueue.TryEnqueue(ApplyWindowBand);

            ShowResult(title, paths, status);
        }

        /// <summary>启动强制删除窗口（必须在界面线程调用）。</summary>
        internal static void Run(IEnumerable<string> paths)
        {
            var window = new ForceDeleteWindow(paths);
            window.Activate();
        }

        /// <summary>关闭当前窗口并新建一个结果窗口，避免复用同一个窗口实例。</summary>
        private void OpenResultWindow(string title, IEnumerable<string> paths, string status)
        {
            var window = new ForceDeleteWindow(title, paths, status);

            // 旧窗口关闭时不结束进程，等结果窗口关闭后再退出
            _exitOnClose = false;

            window.Activate();
            Close();
        }

        private void ApplyLanguage()
        {
            Title = Localization.T("ForceDeleteWindowTitle");
            TitleText.Text = Localization.T("ForceDeleteWindowTitle");
        }

        private void ConfigureWindow()
        {
            if (Content is FrameworkElement root)
            {
                root.RequestedTheme = AppSettings.Theme;
            }

            try
            {
                if (AppWindow.Presenter is OverlappedPresenter presenter)
                {
                    presenter.IsMaximizable = false;
                    presenter.IsMinimizable = false;
                    presenter.IsResizable = false;
                    presenter.IsAlwaysOnTop = true;
                }

                // 逻辑尺寸 560×400；按 DPI 换算并限制在工作区内，避免高缩放下按钮被裁掉。
                const int logicalWidth = 560;
                const int logicalHeight = 400;
                DisplayArea area = DisplayArea.GetFromPoint(
                    new PointInt32(0, 0), DisplayAreaFallback.Primary);
                RectInt32 work = area.WorkArea;
                double scale = WindowFrameService.GetDpiScale(this);
                int width = Math.Min((int)(logicalWidth * scale), Math.Max(560, work.Width - 40));
                int height = Math.Min((int)(logicalHeight * scale), Math.Max(420, work.Height - 40));
                int x = work.X + Math.Max(0, (work.Width - width) / 2);
                int y = work.Y + Math.Max(0, (work.Height - height) / 2);
                AppWindow.MoveAndResize(new RectInt32(x, y, width, height));

                // 全局弹窗不要边框与标题栏，并保留圆角
                WindowFrameService.RemoveBorder(this);
                WindowFrameService.ApplyRoundedCorners(this);

                // 创建期也尝试一次，激活后的延迟调用作为兜底
                ApplyWindowBand();
            }
            catch (Exception ex)
            {
                AppLog.Error("强制删除窗口初始化失败", ex);
            }

            // 最后一个窗口关闭后结束助手进程
            Closed += (_, _) =>
            {
                if (_exitOnClose)
                {
                    Environment.Exit(0);
                }
            };
        }

        /// <summary>驱动可用时把强制删除窗口提升到系统工具层级。</summary>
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
                    hwnd, SystemToolsBand, out int status, out uint stage, out _);
                if (state != DriverCallState.Success)
                {
                    AppLog.Debug($"强制删除窗口：系统工具层级设置失败（{state}，状态 {status}，阶段 {stage}）");
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("强制删除窗口：设置系统工具层级异常", ex);
            }
        }

        private void ShowConfirm()
        {
            _stage = Stage.Confirm;
            TitleText.Text = Localization.T("ForceDeleteConfirmTitle");
            FileList.ItemsSource = new List<string>(_existing);
            StatusText.Text = Localization.T("ForceDeleteConfirmPrompt");
            CancelButton.IsEnabled = true;
            CancelButton.Content = Localization.T("Cancel");
            PrimaryButton.IsEnabled = true;
            PrimaryButton.Content = Localization.T("ForceDeleteConfirmPrimary");
        }

        private void ShowAskDriver()
        {
            _stage = Stage.AskDriver;
            StatusText.Text = Localization.T("ForceDeleteNeedDriverText");
            CancelButton.IsEnabled = true;
            CancelButton.Content = Localization.T("Cancel");
            PrimaryButton.IsEnabled = true;
            PrimaryButton.Content = Localization.T("ForceDeleteLoadDriver");
        }

        private void ShowWorking(string message)
        {
            _stage = Stage.Working;
            StatusText.Text = message;
            CancelButton.IsEnabled = false;
            PrimaryButton.IsEnabled = false;
        }

        /// <summary>结果状态：标题、路径列表、附加说明；取消 / 确认都用于关闭窗口。</summary>
        private void ShowResult(string title, IEnumerable<string> paths, string status)
        {
            _stage = Stage.Done;
            TitleText.Text = title;
            FileList.ItemsSource = new List<string>(paths);
            StatusText.Text = status;
            CancelButton.IsEnabled = true;
            CancelButton.Content = Localization.T("Cancel");
            PrimaryButton.IsEnabled = true;
            PrimaryButton.Content = Localization.T("ForceDeleteConfirmPrimary");
        }

        private void ShowError(string message) =>
            ShowResult(
                Localization.T("ForceDeleteWindowTitle"),
                _existing.Count > 0 ? _existing : _paths,
                message);

        private async void PrimaryButton_Click(object sender, RoutedEventArgs e)
        {
            switch (_stage)
            {
                case Stage.Confirm:
                    if (!DriverClient.IsDriverRunning())
                    {
                        ShowAskDriver();
                        return;
                    }

                    await DeleteAsync();
                    break;

                case Stage.AskDriver:
                {
                    ShowWorking(Localization.T("ForceDeleteWorking"));

                    DriverLoadService.LoadState state = await Task.Run(() =>
                        DriverLoadService.Load(out _, out _));

                    if (state is not (DriverLoadService.LoadState.Success
                        or DriverLoadService.LoadState.AlreadyRunning))
                    {
                        ShowError(Localization.T("ForceDeleteDriverLoadFailedText"));
                        return;
                    }

                    // 驱动就绪后补设系统工具层级
                    ApplyWindowBand();

                    await DeleteAsync();
                    break;
                }

                case Stage.Done:
                    Close();
                    break;
            }
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e) => Close();

        private async Task DeleteAsync()
        {
            ShowWorking(Localization.T("ForceDeleteWorking"));

            var deleted = new List<string>();
            var failures = new List<string>();

            await Task.Run(() =>
            {
                foreach (string path in _existing)
                {
                    if (!File.Exists(path))
                    {
                        continue;
                    }

                    // 只读文件先去掉只读属性，否则 ZwDeleteFile 会失败
                    try
                    {
                        FileAttributes attributes = File.GetAttributes(path);
                        if ((attributes & FileAttributes.ReadOnly) != 0)
                        {
                            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
                        }
                    }
                    catch
                    {
                        // 属性修改失败不阻断，交给删除结果判断
                    }

                    string? ntPath = FileContextMenuService.TryGetNtPath(path);
                    if (ntPath is null)
                    {
                        failures.Add($"{path}：{Localization.T("ForceDeleteUnsupportedPathText")}");
                        continue;
                    }

                    DriverCallState state = DriverClient.ForceDeleteFile(
                        ntPath, out int closedHandles, out int status, out int stage, out int openMode);

                    if (state == DriverCallState.Success)
                    {
                        deleted.Add(path);
                        AppLog.Operation(
                            $"强制删除成功：{path}（关闭句柄 {closedHandles} 个，打开方式 {openMode}）");
                        continue;
                    }

                    AppLog.Error(
                        $"强制删除失败：{path}，状态 0x{status:X8}，关闭句柄 {closedHandles} 个，阶段 {stage}，打开方式 {openMode}");

                    if (state == DriverCallState.NotLoaded)
                    {
                        failures.Add($"{path}：{Localization.T("ForceDeleteDriverNotLoadedText")}");
                    }
                    else if (status is 1 or 87)
                    {
                        failures.Add($"{path}：{Localization.T("ForceDeleteDriverOutdatedText")}");
                    }
                    else if (status == unchecked((int)0xC0000022))
                    {
                        failures.Add($"{path}：{Localization.T("ForceDeleteAccessDeniedText")}");
                    }
                    else
                    {
                        failures.Add($"{path}：{string.Format(Localization.T("ForceDeleteFailedText"), status)}");
                    }
                }
            });

            if (deleted.Count == 0)
            {
                OpenResultWindow(
                    Localization.T("ForceDeleteWindowTitle"),
                    _existing,
                    string.Join(Environment.NewLine, failures));
                return;
            }

            OpenResultWindow(
                Localization.T("ForceDeleteDoneTitle"),
                deleted,
                failures.Count == 0
                    ? Localization.T("ForceDeleteSuccessText")
                    : string.Join(Environment.NewLine, failures));
        }
    }
}
