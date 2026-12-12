using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using QRCoder;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;
using WindowsPowerTools.Services;

namespace WindowsPowerTools.Pages
{
    /// <summary>
    /// 超级功能（PowerTools）：面向高级用户的增强功能集合。
    /// 当前包含「快捷键置顶窗口」（开关、快捷键录入、提示边框、提示音）、「GitHub 修复」与「二维码工具」。
    /// </summary>
    public sealed partial class PowerToolsPage : Page
    {
        /// <summary>初始化期间控件会触发变更事件，用该标记避免把初始值误当成用户改动。</summary>
        private bool _initialized;

        /// <summary>是否正在录入快捷键（点击输入框后进入该状态）。</summary>
        private bool _recording;

        /// <summary>卡片是否已展开；默认收起。</summary>
        private bool _pinExpanded;

        /// <summary>反捕获卡片是否已展开；默认收起。</summary>
        private bool _antiCaptureExpanded;

        /// <summary>是否正在录入反捕获快捷键（点击输入框后进入该状态）。</summary>
        private bool _antiCaptureRecording;

        /// <summary>「GitHub 修复」对话框；非 null 表示已打开。</summary>
        private ContentDialog? _dnsDialog;

        /// <summary>当前正在运行的 GitHub 修复任务；取消即停止。</summary>
        private CancellationTokenSource? _dnsCts;

        /// <summary>「二维码工具」对话框；非 null 表示已打开。</summary>
        private ContentDialog? _qrDialog;

        /// <summary>「隐藏/显示系统设备」对话框；非 null 表示已打开。</summary>
        private ContentDialog? _devicesDialog;

        /// <summary>「激活 Windows」对话框；非 null 表示已打开。</summary>
        private ContentDialog? _activationDialog;

        /// <summary>「PNG 转 ICO」对话框；非 null 表示已打开。</summary>
        private ContentDialog? _pngIcoDialog;

        /// <summary>激活方式：脚本基名、脚本参数、显示文案的本地化键。</summary>
        private static readonly (string BaseName, string Arguments, string LabelKey)[] ActivationMethods =
        {
            ("HWID_Activation", "/HWID", "ActivationMethodHwid"),
            ("Ohook_Activation_AIO", "/Ohook", "ActivationMethodOhook"),
            ("Online_KMS_Activation", "/K-Windows", "ActivationMethodKms"),
            ("TSforge_Activation", "/Z-Windows", "ActivationMethodTsforge"),
        };

        /// <summary>每个方块渲染成多少像素（尺寸选项只决定方块数，输出图片大小由此固定推算）。</summary>
        private const int QrPixelsPerModule = 8;

        /// <summary>二维码最大版本；方块数 = 版本 × 4 + 17，即版本 1 = 21×21、版本 40 = 177×177。</summary>
        private const int QrMaxVersion = 40;

        public PowerToolsPage()
        {
            InitializeComponent();

            ApplyLanguage();

            PinToggleSwitch.IsOn = AppSettings.PinWindowHotkeyEnabled;
            BorderThicknessBox.Value = AppSettings.PinBorderThickness;
            BorderCornerRadiusBox.Value = AppSettings.PinBorderCornerRadius;
            PinSoundCheckBox.IsChecked = AppSettings.PinSoundEnabled;
            PinMouseCheckBox.IsChecked = AppSettings.PinWindowMouseEnabled;
            PinClickComboBox.SelectedIndex = ClickCountToIndex(AppSettings.PinWindowClickCount);

            Windows.UI.Color borderColor = ParseColor(AppSettings.PinBorderColor);
            BorderColorPicker.Color = borderColor;
            UpdateColorPreview(borderColor);

            AntiCaptureToggleSwitch.IsOn = AppSettings.AntiCaptureEnabled;
            AntiCaptureThicknessBox.Value = AppSettings.AntiCaptureBorderThickness;
            AntiCaptureCornerRadiusBox.Value = AppSettings.AntiCaptureBorderCornerRadius;
            AntiCaptureSoundCheckBox.IsChecked = AppSettings.AntiCaptureSoundEnabled;
            AntiCaptureMouseCheckBox.IsChecked = AppSettings.AntiCaptureMouseEnabled;
            AntiCaptureClickComboBox.SelectedIndex = ClickCountToIndex(AppSettings.AntiCaptureClickCount);

            KillHungToggleSwitch.IsOn = AppSettings.KillHungWindowEnabled;
            ForceDeleteToggleSwitch.IsOn = AppSettings.ForceDeleteContextMenuEnabled;
            RansomwareToggleSwitch.IsOn = AppSettings.RansomwareProtectionEnabled;

            Windows.UI.Color antiCaptureColor = ParseColor(AppSettings.AntiCaptureBorderColor, Microsoft.UI.Colors.White);
            AntiCaptureColorPicker.Color = antiCaptureColor;
            UpdateAntiCaptureColorPreview(antiCaptureColor);

            _initialized = true;

            // 需要驱动的功能仅在高级模式下显示
            ApplyAdvancedModeVisibility();

            // 卡片默认收起，箭头按当前状态初始化
            SetPinExpanded(false);
            SetAntiCaptureExpanded(false);

            // 页面在可视期间才订阅语言变更与按键捕获，离开时退订，避免静态事件长期持有页面实例
            Loaded += (_, _) =>
            {
                ApplyAdvancedModeVisibility();
                Localization.LanguageChanged += ApplyLanguage;
                if (App.MainWindow is { } window)
                {
                    window.PinHotKeyCaptured += OnPinHotKeyCaptured;
                    window.AntiCaptureHotKeyCaptured += OnAntiCaptureHotKeyCaptured;
                }
            };
            Unloaded += (_, _) =>
            {
                Localization.LanguageChanged -= ApplyLanguage;
                if (App.MainWindow is { } window)
                {
                    window.PinHotKeyCaptured -= OnPinHotKeyCaptured;
                    window.AntiCaptureHotKeyCaptured -= OnAntiCaptureHotKeyCaptured;
                }

                // 兜底：页面离开时若仍在录入，务必结束独占，避免键盘被一直吞掉
                App.MainWindow?.EndPinHotKeyCapture();
                App.MainWindow?.EndAntiCaptureHotKeyCapture();
            };
        }

        /// <summary>右键功能卡片：加入快捷栏（置顶与窗口反捕获没有 Id，不会弹出菜单）。</summary>
        private void FeatureCard_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            if (sender is not FrameworkElement element || element.Tag is not string featureId)
            {
                return;
            }

            QuickBarMenus.ShowAddMenu(element, featureId, e.GetPosition(element));
            e.Handled = true;
        }

        /// <summary>执行本页的某个功能（供快捷栏调用）；页面尚未加载完成时等 Loaded 后再执行。</summary>
        internal void InvokeFeature(string featureId)
        {
            if (!IsLoaded)
            {
                void OnLoadedOnce(object sender, RoutedEventArgs e)
                {
                    Loaded -= OnLoadedOnce;
                    InvokeFeature(featureId);
                }

                Loaded += OnLoadedOnce;
                return;
            }

            switch (featureId)
            {
                case "dns":
                    DnsOpenButton_Click(this, new RoutedEventArgs());
                    break;
                case "qr":
                    QrOpenButton_Click(this, new RoutedEventArgs());
                    break;
                case "activation":
                    ActivationOpenButton_Click(this, new RoutedEventArgs());
                    break;
                case "pngico":
                    PngIcoOpenButton_Click(this, new RoutedEventArgs());
                    break;
                case "devices":
                    DevicesOpenButton_Click(this, new RoutedEventArgs());
                    break;
            }
        }

        private void ApplyLanguage()
        {
            TitleText.Text = Localization.T("PowerToolsTitle");
            DescriptionText.Text = Localization.T("PowerToolsDescription");
            PinCardTitle.Text = Localization.T("PinCardTitle");
            PinCardDescription.Text = Localization.T("PinCardDescription");
            HotkeyLabel.Text = Localization.T("HotkeyLabel");
            HotkeyBox.PlaceholderText = Localization.T("HotkeyPlaceholder");
            BorderLabel.Text = Localization.T("PinBorderLabel");
            BorderThicknessLabel.Text = Localization.T("PinBorderThicknessLabel");
            BorderCornerRadiusLabel.Text = Localization.T("PinBorderCornerRadiusLabel");
            PinSoundCheckBox.Content = Localization.T("PinSoundLabel");
            PinMouseCheckBox.Content = Localization.T("AiWakeMouseCheckBox");
            PinClick4Item.Content = string.Format(Localization.T("AiWakeClickCount"), 4);
            PinClick5Item.Content = string.Format(Localization.T("AiWakeClickCount"), 5);
            PinClick6Item.Content = string.Format(Localization.T("AiWakeClickCount"), 6);
            DnsCardTitle.Text = Localization.T("DnsCardTitle");
            DnsCardDescription.Text = Localization.T("DnsCardDescription");
            DnsOpenButton.Content = Localization.T("DnsOpen");
            QrCardTitle.Text = Localization.T("QrCardTitle");
            QrCardDescription.Text = Localization.T("QrCardDescription");
            QrOpenButton.Content = Localization.T("QrOpen");
            DevicesCardTitle.Text = Localization.T("DevicesCardTitle");
            DevicesCardDescription.Text = Localization.T("DevicesCardDescription");
            DevicesOpenButton.Content = Localization.T("Open");
            ActivationCardTitle.Text = Localization.T("ActivationCardTitle");
            ActivationCardDescription.Text = Localization.T("ActivationCardDescription");
            ActivationOpenButton.Content = Localization.T("Open");
            PngIcoCardTitle.Text = Localization.T("PngIcoCardTitle");
            PngIcoCardDescription.Text = Localization.T("PngIcoCardDescription");
            PngIcoOpenButton.Content = Localization.T("Open");
            AntiCaptureCardTitle.Text = Localization.T("AntiCaptureCardTitle");
            AntiCaptureCardDescription.Text = Localization.T("AntiCaptureCardDescription");
            AntiCaptureHotkeyLabel.Text = Localization.T("HotkeyLabel");
            AntiCaptureHotkeyBox.PlaceholderText = Localization.T("HotkeyPlaceholder");
            AntiCaptureBorderLabel.Text = Localization.T("AntiCaptureBorderLabel");
            AntiCaptureThicknessLabel.Text = Localization.T("PinBorderThicknessLabel");
            AntiCaptureCornerRadiusLabel.Text = Localization.T("PinBorderCornerRadiusLabel");
            AntiCaptureSoundCheckBox.Content = Localization.T("PinSoundLabel");
            AntiCaptureMouseCheckBox.Content = Localization.T("AiWakeMouseCheckBox");
            AntiCaptureClick4Item.Content = string.Format(Localization.T("AiWakeClickCount"), 4);
            AntiCaptureClick5Item.Content = string.Format(Localization.T("AiWakeClickCount"), 5);
            AntiCaptureClick6Item.Content = string.Format(Localization.T("AiWakeClickCount"), 6);
            KillHungCardTitle.Text = Localization.T("KillHungCardTitle");
            KillHungCardDescription.Text = Localization.T(
                AppSettings.AdvancedMode
                    ? "KillHungCardDescription"
                    : "KillHungCardDescriptionNormal");
            ForceDeleteCardTitle.Text = Localization.T("ForceDeleteCardTitle");
            ForceDeleteCardDescription.Text = Localization.T("ForceDeleteCardDescription");
            RansomwareCardTitle.Text = Localization.T("RansomwareCardTitle");
            RansomwareCardDescription.Text = Localization.T("RansomwareCardDescription");
            SetPinExpanded(_pinExpanded);
            SetAntiCaptureExpanded(_antiCaptureExpanded);

            if (!_recording)
            {
                HotkeyBox.Text = AppSettings.PinWindowHotkey;
            }

            if (!_antiCaptureRecording)
            {
                AntiCaptureHotkeyBox.Text = AppSettings.AntiCaptureHotkey;
            }
        }

        // ------------------------------------------------------------------
        // 新增超级功能开关
        // ------------------------------------------------------------------

        private void KillHungToggleSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            AppSettings.KillHungWindowEnabled = KillHungToggleSwitch.IsOn;
            AppSettings.Save();
            App.MainWindow?.ApplyKillHungWindowHotKey();
        }

        private void ForceDeleteToggleSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            AppSettings.ForceDeleteContextMenuEnabled = ForceDeleteToggleSwitch.IsOn;
            AppSettings.Save();
            FileContextMenuService.Apply();
        }

        /// <summary>
        /// 按高级模式刷新本页：强制删除与勒索病毒防护都需要驱动，只在高级模式下显示；
        /// 卡死窗口强制关闭始终显示（非高级模式时只是普通结束进程）。
        /// </summary>
        public void ApplyAdvancedModeVisibility()
        {
            Visibility visibility = AppSettings.AdvancedMode
                ? Visibility.Visible
                : Visibility.Collapsed;

            ForceDeleteCard.Visibility = visibility;
            RansomwareCard.Visibility = visibility;

            KillHungCardDescription.Text = Localization.T(
                AppSettings.AdvancedMode
                    ? "KillHungCardDescription"
                    : "KillHungCardDescriptionNormal");
        }

        private async void RansomwareToggleSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            bool enable = RansomwareToggleSwitch.IsOn;

            if (!enable)
            {
                AppSettings.RansomwareProtectionEnabled = false;
                AppSettings.Save();
                RansomwareGuardService.Stop();
                ToastService.Show(Localization.T("RansomwareDisabledToast"));
                return;
            }

            if (!AppSettings.AdvancedMode)
            {
                RansomwareToggleSwitch.IsOn = false;
                ToastService.Show(Localization.T("RansomwareAdvancedRequired"));
                return;
            }

            // 需要驱动：未加载时先询问并加载
            if (!DriverClient.IsDriverRunning())
            {
                var confirm = new ContentDialog
                {
                    RequestedTheme = AppSettings.Theme,
                    Content = Localization.T("RansomwareDriverConfirm"),
                    PrimaryButtonText = Localization.T("DriverLoadButton"),
                    CloseButtonText = Localization.T("Cancel"),
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = XamlRoot,
                };

                if (await confirm.ShowAsync() != ContentDialogResult.Primary)
                {
                    RansomwareToggleSwitch.IsOn = false;
                    return;
                }

                DriverLoadService.LoadState state = await Task.Run(() =>
                    DriverLoadService.Load(out _, out _));

                if (state is not (DriverLoadService.LoadState.Success
                    or DriverLoadService.LoadState.AlreadyRunning))
                {
                    RansomwareToggleSwitch.IsOn = false;
                    ToastService.Show(Localization.T("RansomwareDriverLoadFailed"));
                    return;
                }
            }

            AppSettings.RansomwareProtectionEnabled = true;
            AppSettings.Save();

            if (!RansomwareGuardService.Start(out string message))
            {
                AppSettings.RansomwareProtectionEnabled = false;
                AppSettings.Save();
                RansomwareToggleSwitch.IsOn = false;
                ToastService.Show(string.Format(Localization.T("RansomwareStartFailed"), message));
                return;
            }

            ToastService.Show(Localization.T("RansomwareEnabledToast"));
        }

        // ------------------------------------------------------------------
        // 快捷键录入
        // ------------------------------------------------------------------
        /// <summary>点击输入框后进入录入状态，接下来按下的组合键即为新快捷键。</summary>
        private void HotkeyBox_GotFocus(object sender, RoutedEventArgs e) => StartPinHotKeyRecording();

        /// <summary>单击 / 双击都重新进入录入并给出提示：焦点已在输入框时 GotFocus 不会再触发，只能靠这里。</summary>
        private void HotkeyBox_Tapped(object sender, TappedRoutedEventArgs e) => StartPinHotKeyRecording(restart: true);

        private void StartPinHotKeyRecording(bool restart = false)
        {
            if (_recording && !restart)
            {
                return;
            }

            _recording = true;
            HotkeyBox.Text = Localization.T("HotkeyRecording");

            // 录入期间由钩子独占键盘：既不触发全局快捷键，也不让系统快捷键/其他程序抢走按键
            App.MainWindow?.BeginPinHotKeyCapture();
        }

        private void HotkeyBox_LostFocus(object sender, RoutedEventArgs e)
        {
            _recording = false;
            HotkeyBox.Text = AppSettings.PinWindowHotkey;

            // 离开输入框时结束独占，并按最新设置重新启用快捷键
            App.MainWindow?.EndPinHotKeyCapture();
            App.MainWindow?.ApplyPinHotKey();
        }

        /// <summary>快捷键录入时收到独占捕获的按键：更新显示并在组合合法时保存。</summary>
        private void OnPinHotKeyCaptured(GlobalHotKey.CapturedKey captured)
        {
            if (!_recording)
            {
                return;
            }

            // Esc：取消本次改动，保持录入状态，方便继续重按
            if (captured.Key == VirtualKey.Escape)
            {
                HotkeyBox.Text = AppSettings.PinWindowHotkey;
                return;
            }

            // Tab：结束录入并放行，让焦点能正常移到下一个控件
            if (captured.Key == VirtualKey.Tab)
            {
                _recording = false;
                HotkeyBox.Text = AppSettings.PinWindowHotkey;
                App.MainWindow?.EndPinHotKeyCapture();
                FocusManager.TryMoveFocus(FocusNavigationDirection.Next);
                return;
            }

            // 只按下修饰键时，先实时显示已经按下的组合
            if (GlobalHotKey.IsModifierKey(captured.Key))
            {
                HotkeyBox.Text = GlobalHotKey.BuildText(captured.Ctrl, captured.Alt, captured.Shift, captured.Win, null);
                HotkeyBox.Select(0, 0);
                return;
            }

            string? keyName = GlobalHotKey.GetKeyName(captured.Key);
            if (keyName is null)
            {
                return;
            }

            // 全局快捷键需要修饰键；单独的功能键（F1~F24）也允许，普通按键会抢占全局输入故排除
            bool hasModifier = captured.Ctrl || captured.Alt || captured.Shift || captured.Win;
            bool isFunctionKey = captured.Key >= VirtualKey.F1 && captured.Key <= VirtualKey.F24;
            if (!hasModifier && !isFunctionKey)
            {
                return;
            }

            string text = GlobalHotKey.BuildText(captured.Ctrl, captured.Alt, captured.Shift, captured.Win, keyName);
            if (!GlobalHotKey.TryParse(text, out _, out _))
            {
                return;
            }

            // 录入期间只保存，不立刻重新注册：否则新组合键会被钩子吞掉，无法连续改键
            AppSettings.PinWindowHotkey = text;
            AppSettings.Save();
            HotkeyBox.Text = text;
            HotkeyBox.Select(0, 0);
        }

        // ------------------------------------------------------------------
        // 置顶提示边框
        // ------------------------------------------------------------------

        /// <summary>点击卡片右侧的箭头：在展开 / 收起之间切换。</summary>
        private void PinExpandButton_Click(object sender, RoutedEventArgs e) => SetPinExpanded(!_pinExpanded);

        /// <summary>展开 / 收起卡片详情区域，并同步箭头方向与提示文字。</summary>
        private void SetPinExpanded(bool expanded)
        {
            _pinExpanded = expanded;
            PinDetailsPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            PinExpandIcon.Glyph = expanded ? "\uE70E" : "\uE70D"; // ChevronUp : ChevronDown
            ToolTipService.SetToolTip(
                PinExpandButton,
                Localization.T(expanded ? "TooltipCollapse" : "TooltipExpand"));
        }

        private void PinToggleSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            // 操作开关时自动展开卡片，露出对应的配置项
            SetPinExpanded(true);

            AppSettings.PinWindowHotkeyEnabled = PinToggleSwitch.IsOn;
            AppSettings.Save();

            // 开关状态直接决定全局快捷键是否启用
            App.MainWindow?.ApplyPinHotKey();
        }

        private void BorderThicknessBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        {
            if (!_initialized || double.IsNaN(args.NewValue))
            {
                return;
            }

            AppSettings.PinBorderThickness = args.NewValue;
            AppSettings.Save();
            App.MainWindow?.RefreshPinBorder();
        }

        private void BorderCornerRadiusBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        {
            if (!_initialized || double.IsNaN(args.NewValue))
            {
                return;
            }

            AppSettings.PinBorderCornerRadius = args.NewValue;
            AppSettings.Save();
            App.MainWindow?.RefreshPinBorder();
        }

        private void PinSoundCheckBox_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            AppSettings.PinSoundEnabled = PinSoundCheckBox.IsChecked == true;
            AppSettings.Save();
        }

        /// <summary>置顶窗口的第二种触发方式：鼠标多击开关。</summary>
        private void PinMouseCheckBox_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            AppSettings.PinWindowMouseEnabled = PinMouseCheckBox.IsChecked == true;
            AppSettings.Save();
            App.MainWindow?.ApplyPinMouse();
        }

        private void PinClickComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            int count = IndexToClickCount(PinClickComboBox.SelectedIndex);
            if (count == AppSettings.PinWindowClickCount)
            {
                return;
            }

            AppSettings.PinWindowClickCount = count;
            AppSettings.Save();
            App.MainWindow?.ApplyPinMouse();
        }

        private void BorderColorPicker_ColorChanged(ColorPicker sender, ColorChangedEventArgs args)
        {
            if (!_initialized)
            {
                return;
            }

            UpdateColorPreview(args.NewColor);
            AppSettings.PinBorderColor = ToHex(args.NewColor);
            AppSettings.Save();
            App.MainWindow?.RefreshPinBorder();
        }

        private void UpdateColorPreview(Windows.UI.Color color)
        {
            BorderColorSwatch.Background = new SolidColorBrush(color);
            BorderColorText.Text = ToHex(color);
        }

        private static string ToHex(Windows.UI.Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

        /// <summary>连击次数（4/5/6）与下拉框索引（0/1/2）互转。</summary>
        private static int ClickCountToIndex(int count) => count switch
        {
            5 => 1,
            6 => 2,
            _ => 0,
        };

        private static int IndexToClickCount(int index) => index switch
        {
            1 => 5,
            2 => 6,
            _ => 4,
        };

        /// <summary>把 #RRGGBB 解析为颜色；格式非法时回退到指定颜色（默认绿色）。</summary>
        private static Windows.UI.Color ParseColor(string hex, Windows.UI.Color? fallback = null)
        {
            try
            {
                string value = hex.Trim().TrimStart('#');
                return Windows.UI.Color.FromArgb(
                    255,
                    Convert.ToByte(value.Substring(0, 2), 16),
                    Convert.ToByte(value.Substring(2, 2), 16),
                    Convert.ToByte(value.Substring(4, 2), 16));
            }
            catch
            {
                return fallback ?? Microsoft.UI.Colors.Lime;
            }
        }

        // ------------------------------------------------------------------
        // 窗口反捕获
        // ------------------------------------------------------------------

        /// <summary>点击卡片右侧的箭头：在展开 / 收起之间切换。</summary>
        private void AntiCaptureExpandButton_Click(object sender, RoutedEventArgs e) =>
            SetAntiCaptureExpanded(!_antiCaptureExpanded);

        /// <summary>展开 / 收起卡片详情区域，并同步箭头方向与提示文字。</summary>
        private void SetAntiCaptureExpanded(bool expanded)
        {
            _antiCaptureExpanded = expanded;
            AntiCaptureDetailsPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            AntiCaptureExpandIcon.Glyph = expanded ? "\uE70E" : "\uE70D"; // ChevronUp : ChevronDown
            ToolTipService.SetToolTip(
                AntiCaptureExpandButton,
                Localization.T(expanded ? "TooltipCollapse" : "TooltipExpand"));
        }

        private void AntiCaptureToggleSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            // 操作开关时自动展开卡片，露出对应的配置项
            SetAntiCaptureExpanded(true);

            AppSettings.AntiCaptureEnabled = AntiCaptureToggleSwitch.IsOn;
            AppSettings.Save();

            // 开关状态直接决定全局快捷键是否启用
            App.MainWindow?.ApplyAntiCaptureHotKey();
        }

        private void AntiCaptureHotkeyBox_GotFocus(object sender, RoutedEventArgs e) => StartAntiCaptureHotKeyRecording();

        /// <summary>单击 / 双击都重新进入录入并给出提示：焦点已在输入框时 GotFocus 不会再触发，只能靠这里。</summary>
        private void AntiCaptureHotkeyBox_Tapped(object sender, TappedRoutedEventArgs e) => StartAntiCaptureHotKeyRecording(restart: true);

        private void StartAntiCaptureHotKeyRecording(bool restart = false)
        {
            if (_antiCaptureRecording && !restart)
            {
                return;
            }

            _antiCaptureRecording = true;
            AntiCaptureHotkeyBox.Text = Localization.T("HotkeyRecording");

            App.MainWindow?.BeginAntiCaptureHotKeyCapture();
        }

        private void AntiCaptureHotkeyBox_LostFocus(object sender, RoutedEventArgs e)
        {
            _antiCaptureRecording = false;
            AntiCaptureHotkeyBox.Text = AppSettings.AntiCaptureHotkey;

            App.MainWindow?.EndAntiCaptureHotKeyCapture();
        }

        /// <summary>快捷键录入时收到独占捕获的按键：更新显示并在组合合法时保存。</summary>
        private void OnAntiCaptureHotKeyCaptured(GlobalHotKey.CapturedKey captured)
        {
            if (!_antiCaptureRecording)
            {
                return;
            }

            // Esc：取消本次改动，保持录入状态，方便继续重按
            if (captured.Key == VirtualKey.Escape)
            {
                AntiCaptureHotkeyBox.Text = AppSettings.AntiCaptureHotkey;
                return;
            }

            // Tab：结束录入并放行，让焦点能正常移到下一个控件
            if (captured.Key == VirtualKey.Tab)
            {
                _antiCaptureRecording = false;
                AntiCaptureHotkeyBox.Text = AppSettings.AntiCaptureHotkey;
                App.MainWindow?.EndAntiCaptureHotKeyCapture();
                FocusManager.TryMoveFocus(FocusNavigationDirection.Next);
                return;
            }

            // 只按下修饰键时，先实时显示已经按下的组合
            if (GlobalHotKey.IsModifierKey(captured.Key))
            {
                AntiCaptureHotkeyBox.Text = GlobalHotKey.BuildText(captured.Ctrl, captured.Alt, captured.Shift, captured.Win, null);
                AntiCaptureHotkeyBox.Select(0, 0);
                return;
            }

            string? keyName = GlobalHotKey.GetKeyName(captured.Key);
            if (keyName is null)
            {
                return;
            }

            // 全局快捷键需要修饰键；单独的功能键（F1~F24）也允许，普通按键会抢占全局输入故排除
            bool hasModifier = captured.Ctrl || captured.Alt || captured.Shift || captured.Win;
            bool isFunctionKey = captured.Key >= VirtualKey.F1 && captured.Key <= VirtualKey.F24;
            if (!hasModifier && !isFunctionKey)
            {
                return;
            }

            string text = GlobalHotKey.BuildText(captured.Ctrl, captured.Alt, captured.Shift, captured.Win, keyName);
            if (!GlobalHotKey.TryParse(text, out _, out _))
            {
                return;
            }

            // 录入期间只保存，不立刻重新注册：否则新组合键会被钩子吞掉，无法连续改键
            AppSettings.AntiCaptureHotkey = text;
            AppSettings.Save();
            AntiCaptureHotkeyBox.Text = text;
            AntiCaptureHotkeyBox.Select(0, 0);
        }

        private void AntiCaptureThicknessBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        {
            if (!_initialized || double.IsNaN(args.NewValue))
            {
                return;
            }

            AppSettings.AntiCaptureBorderThickness = args.NewValue;
            AppSettings.Save();
            App.MainWindow?.RefreshAntiCaptureBorder();
        }

        private void AntiCaptureCornerRadiusBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        {
            if (!_initialized || double.IsNaN(args.NewValue))
            {
                return;
            }

            AppSettings.AntiCaptureBorderCornerRadius = args.NewValue;
            AppSettings.Save();
            App.MainWindow?.RefreshAntiCaptureBorder();
        }

        private void AntiCaptureSoundCheckBox_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            AppSettings.AntiCaptureSoundEnabled = AntiCaptureSoundCheckBox.IsChecked == true;
            AppSettings.Save();
        }

        /// <summary>窗口反捕获的第二种触发方式：鼠标多击开关。</summary>
        private void AntiCaptureMouseCheckBox_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            AppSettings.AntiCaptureMouseEnabled = AntiCaptureMouseCheckBox.IsChecked == true;
            AppSettings.Save();
            App.MainWindow?.ApplyAntiCaptureMouse();
        }

        private void AntiCaptureClickComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            int count = IndexToClickCount(AntiCaptureClickComboBox.SelectedIndex);
            if (count == AppSettings.AntiCaptureClickCount)
            {
                return;
            }

            AppSettings.AntiCaptureClickCount = count;
            AppSettings.Save();
            App.MainWindow?.ApplyAntiCaptureMouse();
        }

        private void AntiCaptureColorPicker_ColorChanged(ColorPicker sender, ColorChangedEventArgs args)
        {
            if (!_initialized)
            {
                return;
            }

            UpdateAntiCaptureColorPreview(args.NewColor);
            AppSettings.AntiCaptureBorderColor = ToHex(args.NewColor);
            AppSettings.Save();
            App.MainWindow?.RefreshAntiCaptureBorder();
        }

        private void UpdateAntiCaptureColorPreview(Windows.UI.Color color)
        {
            AntiCaptureColorSwatch.Background = new SolidColorBrush(color);
            AntiCaptureColorText.Text = ToHex(color);
        }

        // ------------------------------------------------------------------
        // GitHub 修复
        // ------------------------------------------------------------------

        /// <summary>GitHub 加速代理前缀。</summary>
        private static readonly string[] GitHubProxyPrefixes =
        {
            "https://ghfast.top/",
            "https://gh-proxy.com/",
            "https://ghproxy.net/",
            "https://github-speedup.com/",
        };

        /// <summary>单次访问的超时时间。</summary>
        private static readonly TimeSpan GitHubFixTimeout = TimeSpan.FromSeconds(0.4);

        /// <summary>DNS 刷新轮数与每轮访问次数。</summary>
        private const int GitHubFixRounds = 2;
        private const int GitHubFixAttemptsPerRound = 10;

        /// <summary>刷新系统 DNS 解析缓存（无需管理员权限）。</summary>
        [DllImport("dnsapi.dll")]
        private static extern int DnsFlushResolverCache();

        /// <summary>打开「GitHub 修复」对话框：填写网址后刷新 DNS 并分批重试访问。</summary>
        private void DnsOpenButton_Click(object sender, RoutedEventArgs e)
        {
            if (_dnsDialog is not null)
            {
                return;
            }

            var urlBox = new TextBox
            {
                Text = "https://github.com/",
                PlaceholderText = "https://github.com/",
            };

            var statusText = new TextBlock { TextWrapping = TextWrapping.Wrap };

            var proxyLabel = new TextBlock
            {
                Text = Localization.T("GitHubFixProxyLabel"),
                Visibility = Visibility.Collapsed,
            };
            var proxyPanel = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };

            var panel = new StackPanel { Spacing = 12, Width = 480 };
            panel.Children.Add(new TextBlock { Text = Localization.T("DnsUrlLabel") });
            panel.Children.Add(urlBox);
            panel.Children.Add(statusText);
            panel.Children.Add(proxyLabel);
            panel.Children.Add(proxyPanel);

            var dialog = new ContentDialog
            {
                Title = Localization.T("DnsDialogTitle"),
                Content = panel,
                PrimaryButtonText = Localization.T("DnsStart"),
                CloseButtonText = Localization.T("DnsClose"),
                DefaultButton = ContentDialogButton.Primary,
                RequestedTheme = AppSettings.Theme,
                XamlRoot = XamlRoot,
            };

            // 边输入边判断：Release 下载链接无需访问重试，直接显示加速地址并禁用「启动」
            urlBox.TextChanged += (_, _) =>
            {
                if (_dnsCts is not null)
                {
                    return;
                }

                if (TryNormalizeUrl(urlBox.Text, out Uri current) && IsReleaseDownloadLink(current))
                {
                    BuildProxyRows(proxyPanel, proxyLabel, current);
                    dialog.IsPrimaryButtonEnabled = false;
                }
                else
                {
                    BuildProxyRows(proxyPanel, proxyLabel, null);
                    dialog.IsPrimaryButtonEnabled = true;
                }
            };

            dialog.PrimaryButtonClick += (sender, args) =>
            {
                // 对话框始终由运行状态控制关闭，这里不自动关闭
                args.Cancel = true;

                if (_dnsCts is not null)
                {
                    return;
                }

                if (!TryNormalizeUrl(urlBox.Text, out Uri uri))
                {
                    statusText.Text = Localization.T("DnsInvalidUrl");
                    return;
                }

                statusText.Text = string.Empty;
                urlBox.IsEnabled = false;
                dialog.IsPrimaryButtonEnabled = false;
                dialog.CloseButtonText = Localization.T("DnsStop");

                _dnsCts = new CancellationTokenSource();
                _ = RunGitHubFixAsync(uri, statusText, dialog, urlBox, _dnsCts);
            };

            dialog.CloseButtonClick += (_, _) =>
            {
                // 运行中点「停止」取消本次任务；未运行时就是普通关闭
                _dnsCts?.Cancel();
            };

            dialog.Closed += (_, _) =>
            {
                _dnsCts?.Cancel();
                _dnsDialog = null;
            };

            _dnsDialog = dialog;
            _ = dialog.ShowAsync();
        }

        /// <summary>生成 GitHub Release 下载链接的加速地址；非下载链接时隐藏该区域。</summary>
        private static void BuildProxyRows(StackPanel proxyPanel, TextBlock proxyLabel, Uri? uri)
        {
            proxyPanel.Children.Clear();

            if (uri is null || !IsReleaseDownloadLink(uri))
            {
                proxyLabel.Visibility = Visibility.Collapsed;
                proxyPanel.Visibility = Visibility.Collapsed;
                return;
            }

            string url = uri.AbsoluteUri;
            foreach (string prefix in GitHubProxyPrefixes)
            {
                proxyPanel.Children.Add(CreateProxyRow(prefix + url));
            }

            proxyLabel.Visibility = Visibility.Visible;
            proxyPanel.Visibility = Visibility.Visible;
        }

        /// <summary>判断是否为 GitHub Release 下载链接（/releases/.../download/...）。</summary>
        private static bool IsReleaseDownloadLink(Uri uri)
        {
            if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                && !uri.Host.Equals("www.github.com", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string path = uri.AbsolutePath;
            return path.Contains("/releases/", StringComparison.OrdinalIgnoreCase)
                && path.Contains("/download/", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>创建单条加速地址：左侧网址，右侧复制与下载图标按钮。</summary>
        private static Border CreateProxyRow(string url)
        {
            var linkText = new TextBlock
            {
                Text = url,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var copyButton = CreateIconButton("\uE8C8", Localization.T("GitHubFixCopy"));
            copyButton.Click += (_, _) =>
            {
                var package = new DataPackage();
                package.SetText(url);
                Clipboard.SetContent(package);
            };

            var downloadButton = CreateIconButton("\uE896", Localization.T("GitHubFixDownload"));
            downloadButton.Click += (_, _) => _ = Launcher.LaunchUriAsync(new Uri(url));

            var grid = new Grid { ColumnSpacing = 4 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(linkText, 0);
            Grid.SetColumn(copyButton, 1);
            Grid.SetColumn(downloadButton, 2);
            grid.Children.Add(linkText);
            grid.Children.Add(copyButton);
            grid.Children.Add(downloadButton);

            return new Border
            {
                Padding = new Thickness(10, 6, 6, 6),
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x14, 0x80, 0x80, 0x80)),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0x30, 0x80, 0x80, 0x80)),
                Child = grid,
            };
        }

        /// <summary>创建仅图标的小按钮。</summary>
        private static Button CreateIconButton(string glyph, string tooltip)
        {
            var button = new Button
            {
                Content = new FontIcon { Glyph = glyph, FontSize = 14 },
                Width = 32,
                Height = 32,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(button, tooltip);
            return button;
        }

        /// <summary>
        /// 刷新 DNS 后连续访问 10 次（超时 0.4 秒），仍失败则再次刷新 DNS 并再试 10 次。
        /// </summary>
        private async Task RunGitHubFixAsync(
            Uri uri,
            TextBlock statusText,
            ContentDialog dialog,
            TextBox urlBox,
            CancellationTokenSource cts)
        {
            int attempts = 0;
            bool succeeded = false;

            try
            {
                for (int round = 1; round <= GitHubFixRounds && !cts.IsCancellationRequested; round++)
                {
                    statusText.Text = string.Format(Localization.T("DnsFlushing"), round);
                    FlushDnsCache();

                    for (int i = 1; i <= GitHubFixAttemptsPerRound && !cts.IsCancellationRequested; i++)
                    {
                        attempts++;
                        statusText.Text = string.Format(Localization.T("DnsAttempting"), round, i);

                        try
                        {
                            // 每次新建 HttpClient：连接池与 DNS 记录都是新的，相当于强制刷新
                            using var client = new HttpClient { Timeout = GitHubFixTimeout };
                            using HttpResponseMessage response = await client.GetAsync(
                                uri,
                                HttpCompletionOption.ResponseHeadersRead,
                                cts.Token);

                            succeeded = true;
                            statusText.Text = string.Format(
                                Localization.T("DnsSucceeded"),
                                round,
                                i,
                                (int)response.StatusCode);
                            return;
                        }
                        catch (OperationCanceledException) when (!cts.IsCancellationRequested)
                        {
                            // 本次请求超时：继续重试
                        }
                        catch (OperationCanceledException)
                        {
                            // 用户点了「停止」
                            break;
                        }
                        catch (Exception)
                        {
                            // 连接失败 / DNS 解析失败：继续重试
                        }

                        // 稍作停顿，避免解析瞬间失败时把 CPU 打满
                        try
                        {
                            await Task.Delay(150, cts.Token);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                    }
                }

                if (!succeeded && !cts.IsCancellationRequested)
                {
                    statusText.Text = string.Format(
                        Localization.T("DnsFailed"),
                        GitHubFixRounds,
                        attempts);
                }
            }
            finally
            {
                if (!succeeded && cts.IsCancellationRequested)
                {
                    statusText.Text = string.Format(Localization.T("DnsStopped"), attempts);
                }

                // 恢复界面，允许再次启动
                urlBox.IsEnabled = true;
                dialog.IsPrimaryButtonEnabled = true;
                dialog.CloseButtonText = Localization.T("DnsClose");

                if (ReferenceEquals(_dnsCts, cts))
                {
                    _dnsCts = null;
                }

                cts.Dispose();
            }
        }

        /// <summary>刷新系统 DNS 解析缓存；失败只记日志，不影响后续重试。</summary>
        private static void FlushDnsCache()
        {
            try
            {
                DnsFlushResolverCache();
            }
            catch (Exception ex)
            {
                AppLog.Error("刷新 DNS 缓存失败", ex);
            }
        }

        /// <summary>校验并规范化用户输入的网址：缺少协议时按 http 补全。</summary>
        private static bool TryNormalizeUrl(string? text, out Uri uri)
        {
            uri = null!;

            string raw = (text ?? string.Empty).Trim();
            if (raw.Length == 0)
            {
                return false;
            }

            if (!raw.Contains("://", StringComparison.Ordinal))
            {
                raw = "http://" + raw;
            }

            if (!Uri.TryCreate(raw, UriKind.Absolute, out Uri? parsed) || parsed is null)
            {
                return false;
            }

            if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
            {
                return false;
            }

            uri = parsed;
            return true;
        }

        // ------------------------------------------------------------------
        // 二维码工具
        // ------------------------------------------------------------------

        /// <summary>打开「二维码工具」对话框：填写数据、尺寸、颜色、背景色与容错率。</summary>
        private void QrOpenButton_Click(object sender, RoutedEventArgs e)
        {
            if (_qrDialog is not null)
            {
                return;
            }

            var dataBox = new TextBox
            {
                PlaceholderText = Localization.T("QrDataPlaceholder"),
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 72,
            };

            // 尺寸：二维码每行 / 每列的方块数（版本 1~40），默认 auto 由数据量自动决定
            var sizeBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            sizeBox.Items.Add("auto");
            for (int version = 1; version <= QrMaxVersion; version++)
            {
                int side = GetQrSide(version);
                sizeBox.Items.Add($"{side}×{side}");
            }
            sizeBox.SelectedIndex = 0;

            // 容错率：默认 Q
            var eccBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            eccBox.Items.Add("L");
            eccBox.Items.Add("M");
            eccBox.Items.Add("Q");
            eccBox.Items.Add("H");
            eccBox.SelectedIndex = 2;

            (Button foregroundButton, ColorPicker foregroundPicker) =
                CreateColorField(Microsoft.UI.Colors.Black);
            (Button backgroundButton, ColorPicker backgroundPicker) =
                CreateColorField(Microsoft.UI.Colors.White);

            var statusText = new TextBlock { TextWrapping = TextWrapping.Wrap };

            var form = new StackPanel { Spacing = 8, Width = 260 };
            form.Children.Add(new TextBlock { Text = Localization.T("QrDataLabel") });
            form.Children.Add(dataBox);
            form.Children.Add(CreateFieldRow(
                Localization.T("QrSizeLabel"), sizeBox,
                Localization.T("QrEccLabel"), eccBox));
            form.Children.Add(CreateFieldRow(
                Localization.T("QrForegroundLabel"), foregroundButton,
                Localization.T("QrBackgroundLabel"), backgroundButton));
            form.Children.Add(statusText);

            // 预览区固定尺寸、图片自适应铺满：对话框内容区横向不可滚动，
            // 内容总宽必须小于 ContentDialog 的最大宽度，否则右侧会被裁掉。
            var previewImage = new Image { Stretch = Stretch.Uniform };
            var previewBorder = new Border
            {
                Width = 176,
                Height = 176,
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0x40, 0x80, 0x80, 0x80)),
                Child = previewImage,
            };

            // 最近一次生成的图片；没有生成过时复制 / 保存按钮不可用
            byte[]? lastPng = null;

            var copyButton = new Button
            {
                Content = Localization.T("QrCopyToClipboard"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsEnabled = false,
            };
            var saveButton = new Button
            {
                Content = Localization.T("QrSaveToFile"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsEnabled = false,
            };

            var previewPanel = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Top };
            previewPanel.Children.Add(previewBorder);
            previewPanel.Children.Add(copyButton);
            previewPanel.Children.Add(saveButton);

            var content = new Grid { ColumnSpacing = 16 };
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(form, 0);
            Grid.SetColumn(previewPanel, 1);
            content.Children.Add(form);
            content.Children.Add(previewPanel);

            var dialog = new ContentDialog
            {
                Title = Localization.T("QrDialogTitle"),
                Content = content,
                PrimaryButtonText = Localization.T("QrGenerate"),
                CloseButtonText = Localization.T("QrClose"),
                DefaultButton = ContentDialogButton.Primary,
                RequestedTheme = AppSettings.Theme,
                XamlRoot = XamlRoot,
            };

            dialog.PrimaryButtonClick += (sender, args) =>
            {
                // 生成后保持对话框打开，方便继续调整参数
                args.Cancel = true;
                statusText.Text = string.Empty;

                if (string.IsNullOrEmpty(dataBox.Text))
                {
                    statusText.Text = Localization.T("QrEmptyData");
                    return;
                }

                // 下拉第 0 项是 auto，第 n 项对应版本 n
                int requestedVersion = sizeBox.SelectedIndex <= 0 ? -1 : sizeBox.SelectedIndex;

                try
                {
                    byte[] png = CreateQrPng(
                        dataBox.Text,
                        requestedVersion,
                        foregroundPicker.Color,
                        backgroundPicker.Color,
                        eccBox.SelectedItem as string ?? "Q",
                        out int actualSide);

                    _ = ShowQrImageAsync(previewImage, png);

                    lastPng = png;
                    copyButton.IsEnabled = true;
                    saveButton.IsEnabled = true;

                    // 指定尺寸装不下数据时库会自动放大，提示真实尺寸
                    if (requestedVersion > 0 && actualSide > GetQrSide(requestedVersion))
                    {
                        statusText.Text = string.Format(Localization.T("QrSizeGrown"), actualSide, actualSide);
                    }
                }
                catch (Exception ex)
                {
                    statusText.Text = ex.GetType().Name == "DataTooLongException"
                        ? Localization.T("QrDataTooLong")
                        : string.Format(Localization.T("QrFailed"), ex.Message);
                }
            };

            copyButton.Click += async (sender, args) =>
            {
                if (lastPng is not { } png)
                {
                    return;
                }

                try
                {
                    await CopyPngToClipboardAsync(png);
                    statusText.Text = Localization.T("QrCopied");
                }
                catch (Exception ex)
                {
                    statusText.Text = string.Format(Localization.T("QrCopyFailed"), ex.Message);
                }
            };

            saveButton.Click += async (sender, args) =>
            {
                if (lastPng is not { } png)
                {
                    return;
                }

                try
                {
                    StorageFile? file = await PickSaveFileAsync();
                    if (file is null)
                    {
                        return; // 用户取消
                    }

                    await FileIO.WriteBytesAsync(file, png);
                    statusText.Text = string.Format(Localization.T("QrSaved"), file.Path);
                }
                catch (Exception ex)
                {
                    statusText.Text = string.Format(Localization.T("QrSaveFailed"), ex.Message);
                }
            };

            dialog.Closed += (sender, args) => _qrDialog = null;

            _qrDialog = dialog;
            _ = dialog.ShowAsync();
        }

        /// <summary>竖向排布「标签 + 控件」，两列并排放在同一行里。</summary>
        private static Grid CreateFieldRow(string leftLabel, FrameworkElement leftControl, string rightLabel, FrameworkElement rightControl)
        {
            var left = new StackPanel { Spacing = 6 };
            left.Children.Add(new TextBlock { Text = leftLabel });
            left.Children.Add(leftControl);

            var right = new StackPanel { Spacing = 6 };
            right.Children.Add(new TextBlock { Text = rightLabel });
            right.Children.Add(rightControl);

            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(left, 0);
            Grid.SetColumn(right, 1);
            row.Children.Add(left);
            row.Children.Add(right);

            return row;
        }

        /// <summary>颜色字段：一个色块按钮，点开后用 ColorPicker 选色。</summary>
        private static (Button Button, ColorPicker Picker) CreateColorField(Windows.UI.Color initial)
        {
            var swatch = new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(3),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0x40, 0x80, 0x80, 0x80)),
                Background = new SolidColorBrush(initial),
            };

            var picker = new ColorPicker { IsAlphaEnabled = false, Color = initial };
            picker.ColorChanged += (sender, args) => swatch.Background = new SolidColorBrush(args.NewColor);

            var button = new Button
            {
                Content = swatch,
                MinWidth = 0,
                Padding = new Thickness(8, 6, 8, 6),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
            };
            button.Flyout = new Flyout { Content = picker };

            return (button, picker);
        }

        /// <summary>版本对应的方块数（每行 / 每列）。</summary>
        private static int GetQrSide(int version) => version * 4 + 17;

        /// <summary>
        /// 按参数生成二维码 PNG 字节。<paramref name="requestedVersion"/> 是期望的版本（-1 = 由数据量自动决定），
        /// 数据装不下时库会自动改用更大的版本，实际方块数由 <paramref name="actualSide"/> 返回。
        /// </summary>
        private static byte[] CreateQrPng(
            string data,
            int requestedVersion,
            Windows.UI.Color foreground,
            Windows.UI.Color background,
            string eccLevel,
            out int actualSide)
        {
            using var generator = new QRCodeGenerator();
            QRCodeData qrData = generator.CreateQrCode(data, ToEccLevel(eccLevel), requestedVersion: requestedVersion);

            actualSide = qrData.ModuleMatrix.Count;

            var png = new PngByteQRCode(qrData);
            return png.GetGraphic(QrPixelsPerModule, ToRgba(foreground), ToRgba(background), drawQuietZones: true);
        }

        private static QRCodeGenerator.ECCLevel ToEccLevel(string level) => level switch
        {
            "L" => QRCodeGenerator.ECCLevel.L,
            "M" => QRCodeGenerator.ECCLevel.M,
            "H" => QRCodeGenerator.ECCLevel.H,
            _ => QRCodeGenerator.ECCLevel.Q,
        };

        private static byte[] ToRgba(Windows.UI.Color color) => new[] { color.R, color.G, color.B, byte.MaxValue };

        /// <summary>把 PNG 字节解码成位图并显示在对话框里。</summary>
        private static async Task ShowQrImageAsync(Image target, byte[] png)
        {
            var bitmap = new BitmapImage();

            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream))
            {
                writer.WriteBytes(png);
                await writer.StoreAsync();
                await writer.FlushAsync();

                // 交给 BitmapImage 读取，别让 DataWriter 把流一起关掉
                writer.DetachStream();
            }

            stream.Seek(0);
            await bitmap.SetSourceAsync(stream);
            target.Source = bitmap;
        }

        /// <summary>把 PNG 图片放进剪贴板，其他程序可直接粘贴。</summary>
        private static async Task CopyPngToClipboardAsync(byte[] png)
        {
            // 剪贴板会一直持有这个流，所以不能释放
            var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream))
            {
                writer.WriteBytes(png);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }

            stream.Seek(0);

            var package = new DataPackage();
            package.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));
            Clipboard.SetContent(package);
        }

        /// <summary>弹出「另存为」对话框选保存位置；用户取消时返回 null。</summary>
        private static async Task<StorageFile?> PickSaveFileAsync()
        {
            // Windows 10 下 UWP 选择器在管理员运行时失效，改用 Win32 对话框
            if (NativeFileDialog.IsWindows10)
            {
                string? path = NativeFileDialog.SaveFile(GetOwnerWindowHandle(), "qrcode", ".png", ".png");
                return path is null ? null : await NativeFileDialog.ToStorageFileAsync(path, createIfMissing: true);
            }

            var picker = new FileSavePicker { SuggestedFileName = "qrcode" };
            picker.FileTypeChoices.Add("PNG", new List<string> { ".png" });

            // 未打包应用必须显式指定宿主窗口，否则弹不出对话框
            if (App.MainWindow is { } window)
            {
                nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
                if (hwnd != 0)
                {
                    WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
                }
            }

            return await picker.PickSaveFileAsync();
        }

        // ------------------------------------------------------------------
        // 隐藏 / 显示系统设备
        // ------------------------------------------------------------------

        /// <summary>打开「隐藏/显示系统设备」对话框：列出 Enum\USB 下的设备并切换可见状态。</summary>
        private void DevicesOpenButton_Click(object sender, RoutedEventArgs e)
        {
            if (_devicesDialog is not null)
            {
                return;
            }

            // 次要文字统一用灰色，明暗主题下都清晰
            var secondaryBrush = new SolidColorBrush(Microsoft.UI.Colors.Gray);
            var statusText = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var rows = new StackPanel();

            var root = new StackPanel { Spacing = 10, Width = 500 };

            // 表头：名称 / 类型 / 状态 / 可见
            var header = new Grid { ColumnSpacing = 12 };
            AddDeviceColumns(header);
            header.Children.Add(CreateDeviceHeader(Localization.T("DevicesColumnName"), 0, secondaryBrush));
            header.Children.Add(CreateDeviceHeader(Localization.T("DevicesColumnType"), 1, secondaryBrush));
            header.Children.Add(CreateDeviceHeader(Localization.T("DevicesColumnStatus"), 2, secondaryBrush));
            header.Children.Add(CreateDeviceHeader(Localization.T("DevicesColumnVisible"), 3, secondaryBrush));
            root.Children.Add(header);

            root.Children.Add(new ScrollViewer
            {
                Content = rows,
                Height = 340,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            });

            root.Children.Add(new TextBlock
            {
                Text = Localization.T("DevicesHint"),
                TextWrapping = TextWrapping.Wrap,
                Foreground = secondaryBrush,
                FontSize = 12,
            });
            root.Children.Add(statusText);

            // 重新扫描并重建表格；刷新按钮也走这里
            void Refresh()
            {
                rows.Children.Clear();

                IReadOnlyList<UsbDeviceInfo> devices = UsbDeviceService.Enumerate();
                if (devices.Count == 0)
                {
                    rows.Children.Add(new TextBlock
                    {
                        Text = Localization.T("DevicesEmpty"),
                        Foreground = secondaryBrush,
                        Margin = new Thickness(0, 12, 0, 12),
                    });
                }
                else
                {
                    foreach (UsbDeviceInfo device in devices)
                    {
                        rows.Children.Add(CreateDeviceRow(device, statusText, secondaryBrush));
                    }
                }

                statusText.Text = string.Empty;
            }

            Refresh();

            var dialog = new ContentDialog
            {
                Title = Localization.T("DevicesDialogTitle"),
                Content = root,
                SecondaryButtonText = Localization.T("DevicesRefresh"),
                CloseButtonText = Localization.T("Close"),
                RequestedTheme = AppSettings.Theme,
                XamlRoot = XamlRoot,
            };
            dialog.SecondaryButtonClick += (_, args) =>
            {
                args.Cancel = true;   // 只刷新，不关闭对话框
                Refresh();
            };
            dialog.Closed += (_, _) => _devicesDialog = null;

            _devicesDialog = dialog;
            _ = dialog.ShowAsync();
        }

        /// <summary>表格统一的四列：名称（自适应）、类型（120）、状态（64）、可见（64）。</summary>
        private static void AddDeviceColumns(Grid grid)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
        }

        private static TextBlock CreateDeviceHeader(string text, int column, Brush brush)
        {
            var header = new TextBlock { Text = text, Foreground = brush, FontSize = 12 };
            Grid.SetColumn(header, column);
            return header;
        }

        /// <summary>构造一行设备：名称、类型、在线状态，以及切换可见状态的开关。</summary>
        private static Grid CreateDeviceRow(UsbDeviceInfo device, TextBlock statusText, Brush secondaryBrush)
        {
            var row = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 4, 0, 4) };
            AddDeviceColumns(row);

            // 脱机设备整行变暗
            if (!device.Online)
            {
                row.Opacity = 0.55;
            }

            var name = new TextBlock
            {
                Text = device.Name,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(name, device.Name);
            Grid.SetColumn(name, 0);

            var type = new TextBlock
            {
                Text = device.Type,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = secondaryBrush,
            };
            ToolTipService.SetToolTip(type, device.Type);
            Grid.SetColumn(type, 1);

            var state = new TextBlock
            {
                Text = device.Online
                    ? Localization.T("DevicesStatusOnline")
                    : Localization.T("DevicesStatusOffline"),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = secondaryBrush,
            };
            Grid.SetColumn(state, 2);

            var toggle = new ToggleSwitch
            {
                IsOn = device.Visible,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            Grid.SetColumn(toggle, 3);

            // current 是最近一次成功写入的状态：只有开关值真正变化时才写注册表，
            // 初始化以及失败后的回滚都不会误触发。
            bool current = device.Visible;
            toggle.Toggled += (_, _) =>
            {
                if (toggle.IsOn == current)
                {
                    return;
                }

                bool target = toggle.IsOn;
                if (UsbDeviceService.SetVisible(device.InstancePath, target, out string error))
                {
                    current = target;
                    statusText.Text = string.Empty;
                    return;
                }

                statusText.Text = string.Format(Localization.T("DevicesFailed"), error);

                // 写入失败：把开关拨回真实状态
                toggle.IsOn = current;
            };

            row.Children.Add(name);
            row.Children.Add(type);
            row.Children.Add(state);
            row.Children.Add(toggle);
            return row;
        }

        // ------------------------------------------------------------------
        // 激活 Windows
        // ------------------------------------------------------------------

        /// <summary>打开「激活 Windows」对话框：选择激活方式，后台执行并实时显示输出。</summary>
        private void ActivationOpenButton_Click(object sender, RoutedEventArgs e)
        {
            if (_activationDialog is not null)
            {
                return;
            }

            var secondaryBrush = new SolidColorBrush(Microsoft.UI.Colors.Gray);
            var errorBrush = new SolidColorBrush(Microsoft.UI.Colors.OrangeRed);
            var permanentBrush = new SolidColorBrush(Microsoft.UI.Colors.Green);
            var expiringBrush = new SolidColorBrush(Microsoft.UI.Colors.Goldenrod);
            var inactiveBrush = new SolidColorBrush(Microsoft.UI.Colors.Red);
            WindowsActivationService service = WindowsActivationService.Instance;
            string T(string key) => Localization.T(key);

            var methodCombo = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                MinWidth = 320,
            };
            foreach (var method in ActivationMethods)
            {
                methodCombo.Items.Add(T(method.LabelKey));
            }
            methodCombo.SelectedIndex = 0;

            var output = new TextBox
            {
                IsReadOnly = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 300,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                IsSpellCheckEnabled = false,
                IsTextPredictionEnabled = false,
                Text = service.Log,
            };

            var runStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };

            // 激活状态（slmgr /xpr）区域：状态文字 + 刷新按钮 + 原始输出
            var activationStateText = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var activationDetail = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = secondaryBrush,
                Visibility = Visibility.Collapsed,
            };
            var refreshButton = new Button
            {
                Content = T("ActivationStatusRefresh"),
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var statusRow = new Grid { ColumnSpacing = 8 };
            statusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            statusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            statusRow.Children.Add(activationStateText);
            Grid.SetColumn(refreshButton, 1);
            statusRow.Children.Add(refreshButton);

            var root = new StackPanel { Spacing = 10, Width = 500 };
            root.Children.Add(new TextBlock
            {
                Text = T("ActivationStatusLabel"),
                FontSize = 12,
                Foreground = secondaryBrush,
            });
            root.Children.Add(statusRow);
            root.Children.Add(activationDetail);
            root.Children.Add(new TextBlock
            {
                Text = T("ActivationMethodLabel"),
                FontSize = 12,
                Foreground = secondaryBrush,
            });
            root.Children.Add(methodCombo);
            root.Children.Add(new TextBlock
            {
                Text = T("ActivationOutputLabel"),
                FontSize = 12,
                Foreground = secondaryBrush,
            });
            root.Children.Add(output);
            root.Children.Add(runStatus);

            var dialog = new ContentDialog
            {
                Title = T("ActivationDialogTitle"),
                Content = root,
                PrimaryButtonText = T("ActivationStart"),
                CloseButtonText = T("Close"),
                DefaultButton = ContentDialogButton.Primary,
                RequestedTheme = AppSettings.Theme,
                XamlRoot = XamlRoot,
            };

            ScrollViewer? outputScroll = null;

            // 查询激活状态：永久=绿，有期限=黄，未激活=红
            async void RefreshStatusAsync()
            {
                refreshButton.IsEnabled = false;
                activationStateText.Foreground = secondaryBrush;
                activationStateText.Text = T("ActivationStatusChecking");

                ActivationStatus result = await service.CheckStatusAsync();

                activationStateText.Foreground = result.State switch
                {
                    ActivationState.Permanent => permanentBrush,
                    ActivationState.Expiring => expiringBrush,
                    ActivationState.Inactive => inactiveBrush,
                    _ => secondaryBrush,
                };
                activationStateText.Text = result.State switch
                {
                    ActivationState.Permanent => T("ActivationStatusPermanent"),
                    ActivationState.Expiring => T("ActivationStatusExpiring"),
                    ActivationState.Inactive => T("ActivationStatusInactive"),
                    _ => T("ActivationStatusUnknown"),
                };
                activationDetail.Text = result.Text;
                activationDetail.Visibility = string.IsNullOrWhiteSpace(result.Text)
                    ? Visibility.Collapsed
                    : Visibility.Visible;
                refreshButton.IsEnabled = true;
            }

            refreshButton.Click += (_, _) => RefreshStatusAsync();

            void ScrollToEnd()
            {
                // 文本更新后等一帧再滚，确保 ScrollableHeight 已刷新
                output.DispatcherQueue.TryEnqueue(
                    Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                    () =>
                    {
                        outputScroll ??= FindScrollViewer(output);
                        if (outputScroll is not null)
                        {
                            outputScroll.ChangeView(null, outputScroll.ScrollableHeight, null, true);
                        }
                        else
                        {
                            output.SelectionStart = output.Text.Length;
                        }
                    });
            }

            void OnLine(string line)
            {
                output.DispatcherQueue.TryEnqueue(() =>
                {
                    output.Text += line + Environment.NewLine;
                    ScrollToEnd();
                });
            }

            void OnCompleted(bool success)
            {
                output.DispatcherQueue.TryEnqueue(() =>
                {
                    dialog.IsPrimaryButtonEnabled = true;
                    runStatus.Foreground = success ? secondaryBrush : errorBrush;
                    runStatus.Text = T(success ? "ActivationSucceeded" : "ActivationFailed");
                    ScrollToEnd();

                    if (success)
                    {
                        // 激活成功后自动刷新上面的激活状态
                        RefreshStatusAsync();
                    }
                });
            }

            dialog.PrimaryButtonClick += (_, args) =>
            {
                args.Cancel = true;   // 保持对话框打开，输出就显示在这里

                int index = methodCombo.SelectedIndex;
                if (index < 0 || index >= ActivationMethods.Length)
                {
                    return;
                }

                service.ClearLog();
                output.Text = string.Empty;
                runStatus.Text = string.Empty;

                var method = ActivationMethods[index];
                if (!service.Start(method.BaseName, method.Arguments, out string error))
                {
                    runStatus.Foreground = errorBrush;
                    runStatus.Text = error;
                    return;
                }

                dialog.IsPrimaryButtonEnabled = false;
                runStatus.Foreground = secondaryBrush;
                runStatus.Text = T("ActivationRunning");
                ScrollToEnd();
            };

            service.LineAppended += OnLine;
            service.Completed += OnCompleted;
            dialog.Closed += (_, _) =>
            {
                service.LineAppended -= OnLine;
                service.Completed -= OnCompleted;
                _activationDialog = null;
            };

            if (service.IsRunning)
            {
                dialog.IsPrimaryButtonEnabled = false;
                runStatus.Text = T("ActivationRunning");
            }

            _activationDialog = dialog;
            _ = dialog.ShowAsync();
            RefreshStatusAsync();
        }

        // ------------------------------------------------------------------
        // PNG 转 ICO
        // ------------------------------------------------------------------

        /// <summary>打开「PNG 转 ICO」对话框：选择源图与透明方案，再另存为 ICO。</summary>
        private void PngIcoOpenButton_Click(object sender, RoutedEventArgs e)
        {
            if (_pngIcoDialog is not null)
            {
                return;
            }

            var secondaryBrush = new SolidColorBrush(Microsoft.UI.Colors.Gray);
            var errorBrush = new SolidColorBrush(Microsoft.UI.Colors.OrangeRed);
            string T(string key) => Localization.T(key);

            StorageFile? sourceFile = null;

            var sourceText = new TextBlock
            {
                Text = T("PngIcoNoFile"),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = secondaryBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var chooseButton = new Button { Content = T("PngIcoChoose"), MinWidth = 0 };

            var modeCombo = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                MinWidth = 320,
            };
            modeCombo.Items.Add(T("PngIcoModeWhite"));
            modeCombo.Items.Add(T("PngIcoModeBlack"));
            modeCombo.Items.Add(T("PngIcoModeWhiteBlack"));
            modeCombo.Items.Add(T("PngIcoModeNone"));
            modeCombo.SelectedIndex = 2;   // 默认：将白色与黑色置为透明

            var statusText = new TextBlock { TextWrapping = TextWrapping.Wrap };

            // 尺寸多选：默认全选
            var sizePanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
            var sizeBoxes = new List<(int Size, CheckBox Box)>();
            foreach (int size in new[] { 32, 64, 128, 256 })
            {
                var box = new CheckBox { Content = $"{size}×{size}", IsChecked = true };
                sizeBoxes.Add((size, box));
                sizePanel.Children.Add(box);
            }

            var sourceRow = new Grid { ColumnSpacing = 8 };
            sourceRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            sourceRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            sourceRow.Children.Add(sourceText);
            Grid.SetColumn(chooseButton, 1);
            sourceRow.Children.Add(chooseButton);

            var root = new StackPanel { Spacing = 10, Width = 460 };
            root.Children.Add(new TextBlock
            {
                Text = T("PngIcoSourceLabel"),
                FontSize = 12,
                Foreground = secondaryBrush,
            });
            root.Children.Add(sourceRow);
            root.Children.Add(new TextBlock
            {
                Text = T("PngIcoSizesLabel"),
                FontSize = 12,
                Foreground = secondaryBrush,
            });
            root.Children.Add(sizePanel);
            root.Children.Add(new TextBlock
            {
                Text = T("PngIcoTransparencyLabel"),
                FontSize = 12,
                Foreground = secondaryBrush,
            });
            root.Children.Add(modeCombo);
            root.Children.Add(statusText);

            var dialog = new ContentDialog
            {
                Title = T("PngIcoDialogTitle"),
                Content = root,
                PrimaryButtonText = T("PngIcoConvert"),
                CloseButtonText = T("Close"),
                DefaultButton = ContentDialogButton.Primary,
                RequestedTheme = AppSettings.Theme,
                XamlRoot = XamlRoot,
            };

            chooseButton.Click += async (_, _) =>
            {
                StorageFile? file;

                if (NativeFileDialog.IsWindows10)
                {
                    file = null;
                    foreach (string path in NativeFileDialog.OpenFiles(GetOwnerWindowHandle(), multiSelect: false, ".png"))
                    {
                        file = await NativeFileDialog.ToStorageFileAsync(path, createIfMissing: false);
                        break;
                    }
                }
                else
                {
                    var picker = new FileOpenPicker();
                    picker.FileTypeFilter.Add(".png");
                    AttachWindowForPicker(picker);
                    file = await picker.PickSingleFileAsync();
                }

                if (file is null)
                {
                    return;
                }

                sourceFile = file;
                sourceText.Text = string.IsNullOrEmpty(file.Path) ? file.Name : file.Path;
                statusText.Text = string.Empty;
            };

            dialog.PrimaryButtonClick += async (_, args) =>
            {
                args.Cancel = true;   // 保持对话框打开，转换完可继续换图

                if (sourceFile is null)
                {
                    statusText.Foreground = errorBrush;
                    statusText.Text = T("PngIcoNoFile");
                    return;
                }

                var selectedSizes = new List<int>();
                foreach (var (size, box) in sizeBoxes)
                {
                    if (box.IsChecked == true)
                    {
                        selectedSizes.Add(size);
                    }
                }
                if (selectedSizes.Count == 0)
                {
                    statusText.Foreground = errorBrush;
                    statusText.Text = T("PngIcoNoSize");
                    return;
                }

                StorageFile? targetFile;
                if (NativeFileDialog.IsWindows10)
                {
                    string? path = NativeFileDialog.SaveFile(
                        GetOwnerWindowHandle(),
                        Path.GetFileNameWithoutExtension(sourceFile.Name),
                        ".ico",
                        ".ico");
                    targetFile = path is null
                        ? null
                        : await NativeFileDialog.ToStorageFileAsync(path, createIfMissing: true);
                }
                else
                {
                    var savePicker = new FileSavePicker
                    {
                        SuggestedFileName = Path.GetFileNameWithoutExtension(sourceFile.Name),
                    };
                    savePicker.FileTypeChoices.Add("ICO", new List<string> { ".ico" });
                    AttachWindowForPicker(savePicker);

                    targetFile = await savePicker.PickSaveFileAsync();
                }

                if (targetFile is null)
                {
                    return;
                }

                var mode = modeCombo.SelectedIndex switch
                {
                    0 => IcoTransparency.White,
                    1 => IcoTransparency.Black,
                    2 => IcoTransparency.WhiteAndBlack,
                    _ => IcoTransparency.None,
                };

                dialog.IsPrimaryButtonEnabled = false;
                statusText.Foreground = secondaryBrush;
                statusText.Text = T("PngIcoConverting");

                try
                {
                    await PngToIcoConverter.ConvertAsync(sourceFile, targetFile, mode, selectedSizes);
                    statusText.Text = T("PngIcoSucceeded");
                }
                catch (Exception ex)
                {
                    statusText.Foreground = errorBrush;
                    statusText.Text = string.Format(T("PngIcoFailed"), ex.Message);
                }
                finally
                {
                    dialog.IsPrimaryButtonEnabled = true;
                }
            };

            dialog.Closed += (_, _) => _pngIcoDialog = null;

            _pngIcoDialog = dialog;
            _ = dialog.ShowAsync();
        }

        /// <summary>未打包应用必须给文件选择器指定宿主窗口，否则弹不出对话框。</summary>
        private static void AttachWindowForPicker(object picker)
        {
            if (App.MainWindow is { } window)
            {
                nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
                if (hwnd != 0)
                {
                    WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
                }
            }
        }

        /// <summary>主窗口句柄，供 Win32 文件对话框作为 owner。</summary>
        private static nint GetOwnerWindowHandle() =>
            App.MainWindow is { } window ? WinRT.Interop.WindowNative.GetWindowHandle(window) : 0;

        /// <summary>在可视化树中查找 TextBox 内部的 ScrollViewer，用于自动滚到底部。</summary>
        private static ScrollViewer? FindScrollViewer(DependencyObject root)
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                if (child is ScrollViewer viewer)
                {
                    return viewer;
                }

                ScrollViewer? nested = FindScrollViewer(child);
                if (nested is not null)
                {
                    return nested;
                }
            }

            return null;
        }
    }
}