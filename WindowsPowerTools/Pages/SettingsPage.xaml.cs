using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WindowsPowerTools.Services;

namespace WindowsPowerTools.Pages
{
    public sealed partial class SettingsPage : Page
    {
        // 初始化期间会触发 SelectionChanged，用该标记避免把控件默认值误当成用户改动
        private bool _initialized;

        /// <summary>程序集版本（形如 1.1.001），与 exe 文件版本、安装包版本保持一致。</summary>
        private static readonly string AppVersion = GetAppVersion();

        private static string GetAppVersion()
        {
            // InformationalVersion 保留 csproj 中 <Version> 的原始写法（如 1.1.001），
            // 而 AssemblyVersion 会把 001 归一化成 1，所以优先取前者。
            var informational = typeof(SettingsPage).Assembly
                .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?.InformationalVersion;

            if (!string.IsNullOrWhiteSpace(informational))
            {
                // 去掉版本控制写入的 +commit 后缀
                int plus = informational.IndexOf('+');
                return plus >= 0 ? informational[..plus] : informational;
            }

            System.Version? version = typeof(SettingsPage).Assembly.GetName().Version;
            if (version is null)
            {
                return "1.0.000";
            }

            return $"{version.Major}.{version.Minor}.{System.Math.Max(version.Build, 0):D3}";
        }

        public SettingsPage()
        {
            InitializeComponent();

            ApplyLanguage();

            // 主题：0=深色 1=明亮 2=跟随系统
            ThemeComboBox.SelectedIndex = AppSettings.Theme switch
            {
                ElementTheme.Light => 1,
                ElementTheme.Default => 2,
                _ => 0,
            };

            // 语言：0=简体中文 1=English
            LanguageComboBox.SelectedIndex = AppSettings.Language == Localization.English ? 1 : 0;

            // 关闭按钮回退托盘
            TrayToggleSwitch.IsOn = AppSettings.MinimizeToTray;

            // 高级模式（决定侧边栏是否显示「程序员」）
            AdvancedModeToggle.IsOn = AppSettings.AdvancedMode;

            // 高级子项：启动时自动加载驱动
            AutoLoadDriverToggle.IsOn = AppSettings.AutoLoadDriver;
            UpdateAutoLoadDriverState();

            // AI 功能总开关（默认打开）
            AiEnabledToggle.IsOn = AppSettings.AiEnabled;

            // 日志等级：0=调试 1=默认
            LogLevelComboBox.SelectedIndex = AppSettings.IsDebugLogging ? 0 : 1;

            // 开机自启动以计划任务的实际状态为准；老版本的 Run 项在这里迁移掉
            AutoStartService.MigrateIfNeeded();
            AutoStartToggle.IsOn = AutoStartService.IsEnabled;

            _initialized = true;
        }

        private void ApplyLanguage()
        {
            TitleText.Text = Localization.T("SettingsTitle");
            ThemeCardTitle.Text = Localization.T("ThemeCardTitle");
            ThemeCardDescription.Text = Localization.T("ThemeCardDescription");
            ThemeDarkItem.Content = Localization.T("ThemeDark");
            ThemeLightItem.Content = Localization.T("ThemeLight");
            ThemeSystemItem.Content = Localization.T("ThemeSystem");
            LanguageCardTitle.Text = Localization.T("LanguageCardTitle");
            LanguageCardDescription.Text = Localization.T("LanguageCardDescription");
            TrayCardTitle.Text = Localization.T("TrayCardTitle");
            TrayCardDescription.Text = Localization.T("TrayCardDescription");
            AdvancedCardTitle.Text = Localization.T("AdvancedCardTitle");
            AdvancedCardDescription.Text = Localization.T("AdvancedCardDescription");
            AutoLoadDriverCardTitle.Text = Localization.T("AutoLoadDriverCardTitle");
            AutoLoadDriverCardDescription.Text = Localization.T("AutoLoadDriverCardDescription");
            AiEnabledCardTitle.Text = Localization.T("AiEnabledCardTitle");
            AiEnabledCardDescription.Text = Localization.T("AiEnabledCardDescription");
            LogLevelCardTitle.Text = Localization.T("LogLevelCardTitle");
            LogLevelCardDescription.Text = Localization.T("LogLevelCardDescription");
            LogLevelDebugItem.Content = Localization.T("LogLevelDebug");
            LogLevelNormalItem.Content = Localization.T("LogLevelNormal");
            StorageCardTitle.Text = Localization.T("StorageCardTitle");
            StorageCardDescription.Text = Localization.T("StorageCardDescription");
            StorageOpenButton.Content = Localization.T("StorageOpen");
            StorageLogButton.Content = Localization.T("StorageLogOpen");

            AutoStartCardTitle.Text = Localization.T("AutoStartCardTitle");
            AutoStartCardDescription.Text = Localization.T("AutoStartCardDescription");

            VersionText.Text = string.Format(Localization.T("Version"), AppVersion);
            CreatorLabelRun.Text = Localization.T("Creator");

            // ComboBox 会缓存“已选项”的显示文本，仅改 ComboBoxItem.Content 时下拉框收起后仍显示旧语言；
            // 重设一次选中项，强制它按新文本重建显示。
            RefreshSelectionBox(ThemeComboBox);
            RefreshSelectionBox(LanguageComboBox);
            RefreshSelectionBox(LogLevelComboBox);
        }

        private void RefreshSelectionBox(ComboBox combo)
        {
            bool initialized = _initialized;
            _initialized = false;
            int index = combo.SelectedIndex;
            combo.SelectedIndex = -1;
            combo.SelectedIndex = index;
            _initialized = initialized;
        }

        private void ThemeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            ElementTheme theme = ThemeComboBox.SelectedIndex switch
            {
                1 => ElementTheme.Light,
                2 => ElementTheme.Default,
                _ => ElementTheme.Dark,
            };

            if (theme == AppSettings.Theme)
            {
                return;
            }

            AppSettings.Theme = theme;
            AppSettings.Save();
            App.MainWindow?.SetTheme(theme);
        }

        private void LanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            string language = LanguageComboBox.SelectedIndex == 1
                ? Localization.English
                : Localization.ChineseSimplified;

            if (language == AppSettings.Language)
            {
                return;
            }

            AppSettings.Language = language;
            AppSettings.Save();

            // 广播给窗口外壳刷新，再刷新本页文案
            Localization.Current = language;
            ApplyLanguage();
        }

        private void TrayToggleSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            AppSettings.MinimizeToTray = TrayToggleSwitch.IsOn;
            AppSettings.Save();
        }

        private void AdvancedModeToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            AppSettings.AdvancedMode = AdvancedModeToggle.IsOn;
            AppSettings.Save();

            // 高级模式决定子项是否可操作
            UpdateAutoLoadDriverState();

            // 立即刷新侧边栏的「程序员」入口
            App.MainWindow?.ApplyAdvancedMode();
        }

        /// <summary>「启动时自动加载驱动」仅在高级模式开启时可操作。</summary>
        private void UpdateAutoLoadDriverState()
        {
            bool enabled = AdvancedModeToggle.IsOn;
            AutoLoadDriverToggle.IsEnabled = enabled;
            AutoLoadDriverCard.Opacity = enabled ? 1 : 0.5;
        }

        private void AutoLoadDriverToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            AppSettings.AutoLoadDriver = AutoLoadDriverToggle.IsOn;
            AppSettings.Save();
            AppLog.Operation(AutoLoadDriverToggle.IsOn
                ? "启动时自动加载驱动：已开启"
                : "启动时自动加载驱动：已关闭");
        }

        private void AiEnabledToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            AppSettings.AiEnabled = AiEnabledToggle.IsOn;
            AppSettings.Save();

            // 立即刷新侧边栏与全局唤醒
            App.MainWindow?.ApplyAiEnabled();
            AppLog.Operation(AiEnabledToggle.IsOn ? "AI 功能：已打开" : "AI 功能：已关闭");
        }

        private void LogLevelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            string level = LogLevelComboBox.SelectedIndex == 0 ? "debug" : "normal";
            if (level == AppSettings.LogLevel)
            {
                return;
            }

            AppSettings.LogLevel = level;
            AppSettings.Save();
            AppLog.Operation(level == "debug" ? "日志等级切换为：调试" : "日志等级切换为：默认");
        }

        /// <summary>启用 / 停用开机自启动（注册 / 删除计划任务，失败时回滚开关）。</summary>
        private void AutoStartToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            bool enable = AutoStartToggle.IsOn;
            if (AutoStartService.SetEnabled(enable))
            {
                AutoStartStatusText.Text = string.Empty;
                AppLog.Operation(enable ? "开机自启动：已启用" : "开机自启动：已停用");
                return;
            }

            // 写入失败（通常是缺少管理员权限）：把开关还原成真实状态
            _initialized = false;
            AutoStartToggle.IsOn = !enable;
            _initialized = true;
            AutoStartStatusText.Text = Localization.T("AutoStartFailed");
        }

        /// <summary>在资源管理器中定位并选中配置文件 WPT.Settings.Json。</summary>
        private void StorageOpenButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // 首次运行时文件可能还不存在，先写一次，保证资源管理器能选中它
                AppSettings.Save();
            }
            catch
            {
                return;
            }

            OpenInExplorer(AppSettings.ConfigPath);
        }

        /// <summary>在资源管理器中定位并选中日志文件 app.log。</summary>
        private void StorageLogButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // 首次运行时日志文件可能还不存在，先写一条记录，保证资源管理器能选中它
                AppLog.Operation("打开日志所在位置");
            }
            catch
            {
                return;
            }

            OpenInExplorer(AppLog.FilePath);
        }

        private static void OpenInExplorer(string path)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{path}\"",
                    UseShellExecute = true,
                });
            }
            catch
            {
                // 打开失败时忽略（例如系统策略禁用了资源管理器）
            }
        }
    }
}
