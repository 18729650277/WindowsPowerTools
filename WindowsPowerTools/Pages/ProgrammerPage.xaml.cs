﻿﻿using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using WindowsPowerTools.Pages.Programmer;
using WindowsPowerTools.Services;

namespace WindowsPowerTools.Pages
{
    /// <summary>
    /// 程序员页：顶部栏切换「进程 / 线程 / 窗口 / 文件 / 内存」五个标签。
    /// 「内存」支持读取任意地址的十六进制与反汇编，解锁后可写回。
    /// </summary>
    public sealed partial class ProgrammerPage : Page
    {
        private enum ProgrammerTab
        {
            Process,
            Thread,
            Window,
            File,
            Memory,
        }

        private ProgrammerTab _tab = ProgrammerTab.Window;

        public ProgrammerPage()
        {
            InitializeComponent();

            ApplyLanguage();
            ApplyTab();

            WindowView.OpenProcessRequested += OnOpenProcessRequested;
            ProcessView.ShowProcessWindowsRequested += OnShowProcessWindowsRequested;
            ProcessView.ShowProcessThreadsRequested += OnShowProcessThreadsRequested;
            ProcessView.ShowProcessMemoryRequested += OnShowProcessMemoryRequested;
            ProcessView.ShowProcessSearchRequested += OnShowProcessSearchRequested;
            ProcessView.ViewProtectedPathRequested += OnViewProtectedPathRequested;
            ProcessView.DriverStateChanged += UpdateDriverButtonState;
            ThreadView.JumpToMemoryRequested += OnThreadJumpToMemoryRequested;

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        /// <summary>窗口页「在“进程”中打开」：切到进程标签并选中拥有的进程。</summary>
        private void OnOpenProcessRequested(uint processId)
        {
            SelectTab(ProgrammerTab.Process);

            // 等进程视图从隐藏变为可见并完成布局后再选中，滚动到该行才会生效
            DispatcherQueue.TryEnqueue(() => ProcessView.SelectProcess(processId));
        }

        /// <summary>进程页「查看进程所有窗口」：切到窗口标签并按进程名写入过滤框。</summary>
        private void OnShowProcessWindowsRequested(string processName)
        {
            SelectTab(ProgrammerTab.Window);

            // 等窗口视图从隐藏变为可见并完成布局后再过滤
            DispatcherQueue.TryEnqueue(() => WindowView.FilterByProcess(processName));
        }

        /// <summary>进程页「查看线程」：切到线程标签并按 PID 枚举。</summary>
        private void OnShowProcessThreadsRequested(uint processId)
        {
            SelectTab(ProgrammerTab.Thread);

            // 等线程视图从隐藏变为可见并完成布局后再枚举
            DispatcherQueue.TryEnqueue(() => ThreadView.LoadProcess(processId));
        }

        /// <summary>进程页「查看进程内存」：切到内存标签并列出该进程的全部内存区域。</summary>
        private void OnShowProcessMemoryRequested(uint processId)
        {
            SelectTab(ProgrammerTab.Memory);
            DispatcherQueue.TryEnqueue(() => _ = MemoryView.LoadProcessMemoryAsync(processId));
        }

        /// <summary>进程页「搜索进程内存」：切到内存标签并打开全进程搜索面板。</summary>
        private void OnShowProcessSearchRequested(uint processId)
        {
            SelectTab(ProgrammerTab.Memory);
            DispatcherQueue.TryEnqueue(() => MemoryView.OpenProcessSearch(processId));
        }

        /// <summary>线程页「跳转到内存」：切到内存标签，加载该进程内存并定位到指定范围。</summary>
        private void OnThreadJumpToMemoryRequested(uint processId, ulong start, ulong end)
        {
            SelectTab(ProgrammerTab.Memory);
            DispatcherQueue.TryEnqueue(async () =>
            {
                await MemoryView.LoadProcessMemoryAsync(processId);
                await MemoryView.SetRangeAndReadAsync(start, end);
            });
        }

        /// <summary>进程页「查看」受保护项：切到文件标签并跳转到该路径。</summary>
        private void OnViewProtectedPathRequested(string path)
        {
            SelectTab(ProgrammerTab.File);
            DispatcherQueue.TryEnqueue(() => _ = FileView.NavigateToPathAsync(path));
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            Localization.LanguageChanged += ApplyLanguage;

            // 页面被缓存，离开期间语言可能已切换，重新进入时需要重新套用文案
            ApplyLanguage();

            // 离开页面时各视图会停掉刷新定时器，重新进入要按当前标签恢复
            ApplyTab();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            Localization.LanguageChanged -= ApplyLanguage;
        }

        /// <summary>按当前语言刷新顶部标签与各视图文案。</summary>
        private void ApplyLanguage()
        {
            ProcessTab.Content = Localization.T("ProgrammerTabProcess");
            ThreadTab.Content = Localization.T("ProgrammerTabThread");
            WindowTab.Content = Localization.T("ProgrammerTabWindow");
            FileTab.Content = Localization.T("ProgrammerTabFile");
            MemoryTab.Content = Localization.T("ProgrammerTabMemory");
            UpdateDriverButtonState();

            ProcessView.ApplyLanguage();
            ThreadView.ApplyLanguage();
            WindowView.ApplyLanguage();
            FileView.ApplyLanguage();
            MemoryView.ApplyLanguage();
        }

        /// <summary>
        /// 刷新驱动按钮：仅 Win10 及以上显示；驱动已加载时显示「卸载驱动」。
        /// </summary>
        private void UpdateDriverButtonState()
        {
            if (!DriverClient.IsWindows10OrLater)
            {
                LoadDriverButton.Visibility = Visibility.Collapsed;
                return;
            }

            LoadDriverButton.Visibility = Visibility.Visible;
            LoadDriverButton.Content = Localization.T(
                DriverLoadService.IsRunning() ? "DriverUnloadButton" : "DriverLoadButton");
        }

        private void ProcessTab_Click(object sender, RoutedEventArgs e) => SelectTab(ProgrammerTab.Process);

        private void ThreadTab_Click(object sender, RoutedEventArgs e) => SelectTab(ProgrammerTab.Thread);

        private void WindowTab_Click(object sender, RoutedEventArgs e) => SelectTab(ProgrammerTab.Window);

        private void FileTab_Click(object sender, RoutedEventArgs e) => SelectTab(ProgrammerTab.File);

        private void MemoryTab_Click(object sender, RoutedEventArgs e) => SelectTab(ProgrammerTab.Memory);

        /// <summary>
        /// 「加载驱动」按钮：未加载时注册并启动内核服务；已加载时先确认再卸载。
        /// </summary>
        private async void LoadDriverButton_Click(object sender, RoutedEventArgs e)
        {
            if (DriverLoadService.IsRunning())
            {
                await ConfirmUnloadDriverAsync();
                return;
            }

            string content;
            bool signatureFailure = false;
            DriverLoadService.LoadState state = DriverLoadService.Load(
                out int errorCode, out string errorMessage);

            switch (state)
            {
                case DriverLoadService.LoadState.Success:
                    AppLog.Operation("驱动加载：已启动内核服务 WindowsPowerToolsDriver");
                    content = Localization.T("DriverLoadSuccess");
                    break;
                case DriverLoadService.LoadState.AlreadyRunning:
                    content = Localization.T("DriverLoadRunning");
                    break;
                case DriverLoadService.LoadState.Unsupported:
                    content = Localization.T("KernelRequiresWindows10");
                    break;
                case DriverLoadService.LoadState.StaleDriver:
                    AppLog.Error("驱动加载失败：检测到无法动态卸载的旧版驱动仍在运行");
                    content = Localization.T("DriverStaleMessage");
                    break;
                case DriverLoadService.LoadState.NotBuilt:
                    content = string.Format(
                        Localization.T("DriverLoadMissing"),
                        DriverLoadService.ExpectedDriverPath);
                    break;
                default:
                    AppLog.Error($"驱动加载失败：Win32 {errorCode} {errorMessage}");
                    content = string.Format(
                        Localization.T("DriverLoadFailed"), errorCode, errorMessage);
                    if (errorCode == 577)
                    {
                        content += "\n\n" + Localization.T("DriverLoadUnsignedHint");
                    }

                    signatureFailure = ProcessExplorerView.IsDriverSignatureFailure(errorCode);
                    break;
            }

            UpdateDriverButtonState();
            RansomwareGuardService.SyncWithSettings();

            if (signatureFailure)
            {
                await ProcessExplorerView.OfferSignatureFixAsync(
                    XamlRoot, errorCode, errorMessage);
                return;
            }

            var dialog = new ContentDialog
            {
                Title = Localization.T("DriverLoadTitle"),
                Content = new TextBlock
                {
                    Text = content,
                    TextWrapping = TextWrapping.Wrap,
                },
                CloseButtonText = Localization.T("Close"),
                RequestedTheme = AppSettings.Theme,
                XamlRoot = XamlRoot,
            };

            await dialog.ShowAsync();
        }

        /// <summary>确认卸载驱动，成功后按钮恢复为「加载驱动」。</summary>
        private async Task ConfirmUnloadDriverAsync()
        {
            var confirm = new ContentDialog
            {
                Title = Localization.T("DriverUnloadConfirmTitle"),
                Content = new TextBlock
                {
                    Text = Localization.T("DriverUnloadConfirmMessage"),
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = Localization.T("DriverUnloadConfirmPrimary"),
                CloseButtonText = Localization.T("WindowCancel"),
                DefaultButton = ContentDialogButton.Close,
                RequestedTheme = AppSettings.Theme,
                XamlRoot = XamlRoot,
            };

            if (await confirm.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            (DriverLoadService.StopState state, int errorCode, string errorMessage) = await Task.Run(() =>
            {
                DriverLoadService.StopState result = DriverLoadService.Stop(
                    out int code, out string message);
                return (result, code, message);
            });

            string content;
            switch (state)
            {
                case DriverLoadService.StopState.Success:
                    AppLog.Operation("驱动卸载：已停止内核服务 WindowsPowerToolsDriver");
                    content = Localization.T("DriverUnloadSuccess");
                    break;
                case DriverLoadService.StopState.NotRunning:
                    content = Localization.T("DriverUnloadNotRunning");
                    break;
                case DriverLoadService.StopState.StaleDriver:
                    AppLog.Error("驱动卸载失败：正在运行的驱动不支持动态卸载");
                    content = Localization.T("DriverStaleMessage");
                    break;
                default:
                    AppLog.Error($"驱动卸载失败：Win32 {errorCode} {errorMessage}");
                    content = string.Format(
                        Localization.T("DriverUnloadFailed"), errorCode, errorMessage);
                    break;
            }

            UpdateDriverButtonState();
            RansomwareGuardService.SyncWithSettings();

            var resultDialog = new ContentDialog
            {
                Title = Localization.T("DriverUnloadConfirmTitle"),
                Content = new TextBlock
                {
                    Text = content,
                    TextWrapping = TextWrapping.Wrap,
                },
                CloseButtonText = Localization.T("Close"),
                RequestedTheme = AppSettings.Theme,
                XamlRoot = XamlRoot,
            };

            await resultDialog.ShowAsync();
        }

        private void SelectTab(ProgrammerTab tab)
        {
            _tab = tab;
            ApplyTab();

            // 切到文件页时把焦点交给列表，Ctrl+F / Ctrl+C 与键入定位可立即使用
            if (tab == ProgrammerTab.File)
            {
                DispatcherQueue.TryEnqueue(() => FileView.FocusList());
            }

            // 驱动可能在其他页面或外部被加载/卸载，切换标签时重新核对状态
            UpdateDriverButtonState();
        }

        private void ApplyTab()
        {
            SetTabStyle(ProcessTab, _tab == ProgrammerTab.Process);
            SetTabStyle(ThreadTab, _tab == ProgrammerTab.Thread);
            SetTabStyle(WindowTab, _tab == ProgrammerTab.Window);
            SetTabStyle(FileTab, _tab == ProgrammerTab.File);
            SetTabStyle(MemoryTab, _tab == ProgrammerTab.Memory);

            ProcessView.Visibility = _tab == ProgrammerTab.Process ? Visibility.Visible : Visibility.Collapsed;
            ThreadView.Visibility = _tab == ProgrammerTab.Thread ? Visibility.Visible : Visibility.Collapsed;
            MemoryView.Visibility = _tab == ProgrammerTab.Memory ? Visibility.Visible : Visibility.Collapsed;
            WindowView.Visibility = _tab == ProgrammerTab.Window ? Visibility.Visible : Visibility.Collapsed;
            FileView.Visibility = _tab == ProgrammerTab.File ? Visibility.Visible : Visibility.Collapsed;

            // 只有当前标签页才跑每秒刷新，隐藏的标签不枚举也不重建列表
            ProcessView.SetActive(_tab == ProgrammerTab.Process);
            WindowView.SetActive(_tab == ProgrammerTab.Window);
        }

        private void SetTabStyle(ToggleButton tab, bool selected)
        {
            tab.IsChecked = selected;
            tab.Style = (Style)Resources[selected ? "TabButtonOnStyle" : "TabButtonOffStyle"];
        }
    }
}
