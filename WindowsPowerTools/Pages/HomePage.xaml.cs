using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WindowsPowerTools.Services;

namespace WindowsPowerTools.Pages
{
    public sealed partial class HomePage : Page
    {
        /// <summary>快捷栏项目（ListView 直接绑定它，拖动排序会自动改动这个集合）。</summary>
        private readonly ObservableCollection<SearchKeyword> _quickBarItems = new();

        public HomePage()
        {
            InitializeComponent();

            QuickBarList.ItemsSource = _quickBarItems;

            ApplyLanguage();

            // 页面在可视期间才订阅语言变更，离开时退订，避免静态事件长期持有页面实例
            Loaded += (_, _) => Localization.LanguageChanged += ApplyLanguage;
            Unloaded += (_, _) => Localization.LanguageChanged -= ApplyLanguage;
        }

        private void ApplyLanguage()
        {
            TitleText.Text = Localization.T("HomeTitle");
            DescriptionText.Text = PrivilegeService.IsElevated
                ? string.Format(
                    Localization.T("HomePrivileges"),
                    Environment.UserName,
                    PrivilegeService.EnabledCount,
                    PrivilegeService.TotalCount)
                : string.Format(
                    Localization.T("HomePrivilegesLimited"),
                    Environment.UserName,
                    PrivilegeService.EnabledCount,
                    PrivilegeService.TotalCount);
            StartupCardTitle.Text = Localization.T("StartupCardTitle");
            StartupCardDescription.Text = Localization.T("StartupCardDescription");
            StartupOpenButton.Content = Localization.T("Open");
            AccountCardTitle.Text = Localization.T("AccountCardTitle");
            AccountCardDescription.Text = Localization.T("AccountCardDescription");
            AccountOpenButton.Content = Localization.T("Open");
            BcdCardTitle.Text = Localization.T("BcdCardTitle");
            BcdCardDescription.Text = Localization.T("BcdCardDescription");
            BcdOpenButton.Content = Localization.T("Open");

            QuickBarTitle.Text = Localization.T("QuickBarTitle");
            RefreshQuickBar();
        }

        /// <summary>按设置里的功能 Id 重建快捷栏（保持添加顺序）；为空时整块隐藏。</summary>
        private void RefreshQuickBar()
        {
            var items = new List<SearchKeyword>();
            foreach (string id in AppSettings.QuickBarIds)
            {
                SearchKeyword? feature = AppSettings.FindFeature(id);
                if (feature is not null)
                {
                    items.Add(feature);
                }
            }

            _quickBarItems.Clear();
            foreach (SearchKeyword item in items)
            {
                _quickBarItems.Add(item);
            }

            QuickBarSection.Visibility = _quickBarItems.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            AppLog.Debug($"快捷栏刷新：{_quickBarItems.Count} 项（{string.Join(",", AppSettings.QuickBarIds)}）");
        }

        /// <summary>每次导航回首页都重建一次，确保在其他页面添加的项目能立即显示。</summary>
        protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            RefreshQuickBar();
        }

        /// <summary>点击快捷栏项目：跳到功能所在页面并直接执行该功能。</summary>
        private void QuickBarTile_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is not SearchKeyword feature)
            {
                return;
            }

            AppLog.Debug($"快捷栏点击：{feature.Id}");
            App.MainWindow?.OpenFeature(feature.Id);
        }

        /// <summary>拖动排序结束后，把新顺序写回设置。</summary>
        private void QuickBarList_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
        {
            var order = _quickBarItems.Select(item => item.Id).ToList();
            AppSettings.SetQuickBarOrder(order);
            AppLog.Operation($"快捷栏：拖动排序 → {string.Join(",", order)}");
        }

        /// <summary>右键快捷栏项目：从快捷栏移除。</summary>
        private void QuickBarTile_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            if (sender is not FrameworkElement element || element.Tag is not string featureId || featureId.Length == 0)
            {
                return;
            }

            QuickBarMenus.ShowRemoveMenu(element, featureId, e.GetPosition(element), RefreshQuickBar);
            e.Handled = true;
            AppLog.Debug($"快捷栏：右键项目 {featureId}");
        }

        /// <summary>右键功能卡片：加入快捷栏（置顶与窗口反捕获没有 Id，不会弹出菜单）。</summary>
        private void FeatureCard_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            if (sender is not FrameworkElement element || element.Tag is not string featureId)
            {
                return;
            }

            QuickBarMenus.ShowAddMenu(element, featureId, e.GetPosition(element), RefreshQuickBar);
            e.Handled = true;
            AppLog.Debug($"快捷栏：右键卡片 {featureId}");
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
                case "startup":
                    StartupOpenButton_Click(this, new RoutedEventArgs());
                    break;
                case "account":
                    AccountOpenButton_Click(this, new RoutedEventArgs());
                    break;
                case "bcd":
                    BcdOpenButton_Click(this, new RoutedEventArgs());
                    break;
            }
        }

        /// <summary>打开任务管理器的「启动」页：taskmgr.exe /0 /Startup。</summary>
        private void StartupOpenButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32\taskmgr.exe"),
                    Arguments = "/0 /Startup",
                    UseShellExecute = true,
                });
            }
            catch (Exception ex)
            {
                _ = ShowMessageAsync(string.Format(Localization.T("LaunchFailed"), ex.Message));
            }
        }

        /// <summary>设置账户密码：选账户 + 输入两次新密码，用 net user 修改。</summary>
        private void AccountOpenButton_Click(object sender, RoutedEventArgs e)
        {
            string currentUser = Environment.UserName;

            // 当前账户排在最前并默认选中，其余按名称排序
            var ordered = new List<string>();
            foreach (string name in LocalUsers.GetActiveAccountNames())
            {
                if (string.Equals(name, currentUser, StringComparison.OrdinalIgnoreCase))
                {
                    ordered.Insert(0, name);
                }
                else
                {
                    ordered.Add(name);
                }
            }

            if (ordered.Count > 1)
            {
                ordered.Sort(1, ordered.Count - 1, StringComparer.CurrentCultureIgnoreCase);
            }

            var userBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (string name in ordered)
            {
                bool isCurrent = string.Equals(name, currentUser, StringComparison.OrdinalIgnoreCase);
                userBox.Items.Add(isCurrent ? name + Localization.T("AccountCurrentSuffix") : name);
            }

            userBox.SelectedIndex = ordered.Count > 0 ? 0 : -1;

            var newPasswordBox = new PasswordBox();
            var repeatPasswordBox = new PasswordBox();
            var statusText = new TextBlock { TextWrapping = TextWrapping.Wrap };

            var form = new StackPanel { Spacing = 8, Width = 320 };
            form.Children.Add(new TextBlock { Text = Localization.T("AccountUserLabel") });
            form.Children.Add(userBox);
            form.Children.Add(new TextBlock { Text = Localization.T("AccountNewPasswordLabel") });
            form.Children.Add(newPasswordBox);
            form.Children.Add(new TextBlock { Text = Localization.T("AccountRepeatPasswordLabel") });
            form.Children.Add(repeatPasswordBox);
            form.Children.Add(statusText);

            var dialog = new ContentDialog
            {
                Title = Localization.T("AccountDialogTitle"),
                Content = form,
                PrimaryButtonText = Localization.T("AccountContinue"),
                CloseButtonText = Localization.T("AccountClose"),
                DefaultButton = ContentDialogButton.Primary,
                RequestedTheme = AppSettings.Theme,
                XamlRoot = XamlRoot,
            };

            dialog.PrimaryButtonClick += async (sender, args) =>
            {
                // 保持对话框打开，把执行结果显示在里面
                args.Cancel = true;
                statusText.Text = string.Empty;

                int index = userBox.SelectedIndex;
                if (index < 0 || index >= ordered.Count)
                {
                    statusText.Text = Localization.T("AccountNoUser");
                    return;
                }

                if (newPasswordBox.Password != repeatPasswordBox.Password)
                {
                    statusText.Text = Localization.T("AccountPasswordMismatch");
                    return;
                }

                dialog.IsPrimaryButtonEnabled = false;
                try
                {
                    int exitCode = await LocalUsers.SetPasswordAsync(ordered[index], newPasswordBox.Password);
                    if (exitCode == 0)
                    {
                        statusText.Text = Localization.T("AccountPasswordSet");
                        newPasswordBox.Password = string.Empty;
                        repeatPasswordBox.Password = string.Empty;
                    }
                    else
                    {
                        statusText.Text = string.Format(Localization.T("AccountPasswordFailed"), exitCode);
                    }
                }
                finally
                {
                    dialog.IsPrimaryButtonEnabled = true;
                }
            };

            _ = dialog.ShowAsync();
        }

        /// <summary>
        /// BCD 设置（高级）：打开时用 bcdedit 查询现有配置，逐项填入控件；
        /// 有固定取值的项用下拉框（分辨率可自定义），名称/路径类才用输入框；
        /// 点「确认」把有改动的项写回，「取消」直接关闭。
        /// </summary>
        private async void BcdOpenButton_Click(object sender, RoutedEventArgs e)
        {
            // 每项的「读取当前值」与「写入界面」委托，统一处理下拉框与输入框
            var readers = new Dictionary<string, Func<string>>(StringComparer.OrdinalIgnoreCase);
            var setters = new Dictionary<string, Action<string>>(StringComparer.OrdinalIgnoreCase);
            var labels = new Dictionary<string, TextBlock>(StringComparer.OrdinalIgnoreCase);
            var displayText = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            // 查询到的原始值（未查到时为空串），用于判断某项是否被修改
            var originals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            // 有固定取值的项按忽略大小写比较（bcdedit 输出的 Yes/No 大小写不一定与预设一致）
            var ignoreCase = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            string unset = Localization.T("BcdUnset");
            var modifiedBrush = new SolidColorBrush(Microsoft.UI.Colors.Red);

            // 标题前缀红色 * 表示该项已被修改
            void SetLabel(TextBlock label, string text, bool modified)
            {
                label.Inlines.Clear();
                if (modified)
                {
                    label.Inlines.Add(new Run { Text = "* ", Foreground = modifiedBrush });
                }

                label.Inlines.Add(new Run { Text = text });
            }

            // 重新判断某项当前值是否与读取值不一致，刷新红 * 标记
            void UpdateMarker(string key)
            {
                string current = readers[key]();
                originals.TryGetValue(key, out string? original);
                original ??= string.Empty;
                bool modified = !string.Equals(
                    current,
                    original,
                    ignoreCase[key] ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
                SetLabel(labels[key], displayText[key], modified);
            }

            void RefreshAll()
            {
                foreach (BcdSetting setting in BcdEditor.Settings)
                {
                    UpdateMarker(setting.Key);
                }
            }

            var rows = new StackPanel { Spacing = 8 };

            foreach (BcdSetting setting in BcdEditor.Settings)
            {
                originals[setting.Key] = string.Empty;
                displayText[setting.Key] = setting.DisplayName;
                ignoreCase[setting.Key] = setting.Values is not null;

                var label = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Width = 360,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                SetLabel(label, setting.DisplayName, false);
                labels[setting.Key] = label;

                FrameworkElement control;

                if (setting.Values is null)
                {
                    // 名称 / 路径 / 标识符：只能手动输入
                    var box = new TextBox { HorizontalAlignment = HorizontalAlignment.Stretch };
                    control = box;
                    readers[setting.Key] = () => box.Text.Trim();
                    setters[setting.Key] = value => box.Text = value;
                    box.TextChanged += (_, _) => UpdateMarker(setting.Key);
                }
                else
                {
                    var combo = new ComboBox
                    {
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        // 分辨率这类允许自定义的项用可编辑下拉，其余为只选下拉
                        IsEditable = setting.AllowCustom,
                    };
                    control = combo;

                    // 第一项为空值，表示删除该项（恢复默认）
                    combo.Items.Add(new ComboBoxItem { Content = unset, Tag = string.Empty });
                    foreach (string option in setting.Values)
                    {
                        combo.Items.Add(new ComboBoxItem { Content = option, Tag = option });
                    }

                    combo.SelectedIndex = 0;

                    if (setting.AllowCustom)
                    {
                        readers[setting.Key] = () =>
                        {
                            string text = (combo.Text ?? string.Empty).Trim();
                            return text == unset ? string.Empty : text;
                        };

                        // 可编辑下拉：输入自定义值后回车或失焦时刷新标记
                        combo.TextSubmitted += (_, _) => UpdateMarker(setting.Key);
                        combo.LostFocus += (_, _) => UpdateMarker(setting.Key);
                    }
                    else
                    {
                        readers[setting.Key] =
                            () => (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty;
                    }

                    setters[setting.Key] = value =>
                    {
                        if (string.IsNullOrEmpty(value))
                        {
                            combo.SelectedIndex = 0;
                            return;
                        }

                        foreach (object item in combo.Items)
                        {
                            if (item is ComboBoxItem candidate
                                && string.Equals(candidate.Tag as string, value, StringComparison.OrdinalIgnoreCase))
                            {
                                combo.SelectedItem = candidate;
                                return;
                            }
                        }

                        // 现有值不在预设列表里：可编辑下拉直接填文本，只选下拉补一项
                        if (setting.AllowCustom)
                        {
                            combo.Text = value;
                        }
                        else
                        {
                            var extra = new ComboBoxItem { Content = value, Tag = value };
                            combo.Items.Add(extra);
                            combo.SelectedItem = extra;
                        }
                    };

                    combo.SelectionChanged += (_, _) => UpdateMarker(setting.Key);
                }

                Grid.SetColumn(control, 1);

                var row = new Grid { ColumnSpacing = 12 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.Children.Add(label);
                row.Children.Add(control);

                rows.Children.Add(row);
            }

            var statusText = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var hintText = new TextBlock
            {
                Text = Localization.T("BcdHint"),
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.7,
            };
            var scroll = new ScrollViewer
            {
                Height = 360,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = rows,
            };

            var content = new StackPanel { Spacing = 8, Width = 760 };
            content.Children.Add(statusText);
            content.Children.Add(hintText);
            content.Children.Add(scroll);

            var dialog = new ContentDialog
            {
                Title = Localization.T("BcdDialogTitle"),
                Content = content,
                PrimaryButtonText = Localization.T("BcdConfirm"),
                CloseButtonText = Localization.T("BcdCancel"),
                DefaultButton = ContentDialogButton.Primary,
                IsPrimaryButtonEnabled = false,
                RequestedTheme = AppSettings.Theme,
                XamlRoot = XamlRoot,
            };

            // 覆盖对话框默认最大宽度（ContentDialogMaxWidth = 548），让每行内容横向容纳
            dialog.Resources["ContentDialogMaxWidth"] = 820d;

            // 各项所在条目，用于决定写入哪个条目
            var entryOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            dialog.PrimaryButtonClick += async (sender, args) =>
            {
                // 保持对话框打开，把执行结果显示在里面
                args.Cancel = true;

                var changes = new List<BcdChange>();
                foreach (BcdSetting setting in BcdEditor.Settings)
                {
                    string text = readers[setting.Key]();
                    originals.TryGetValue(setting.Key, out string? original);
                    original ??= string.Empty;

                    if (string.Equals(
                        text,
                        original,
                        ignoreCase[setting.Key] ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    {
                        continue;
                    }

                    entryOf.TryGetValue(setting.Key, out string? entry);
                    changes.Add(new BcdChange
                    {
                        Entry = string.IsNullOrEmpty(entry) ? setting.DefaultEntry : entry,
                        Key = setting.Key,
                        Value = text,
                    });
                }

                if (changes.Count == 0)
                {
                    statusText.Text = Localization.T("BcdNoChanges");
                    return;
                }

                dialog.IsPrimaryButtonEnabled = false;
                statusText.Text = Localization.T("BcdApplying");
                try
                {
                    List<string> failures = await BcdEditor.ApplyAsync(changes);
                    if (failures.Count == 0)
                    {
                        // 写入成功后把这些值记为新的原始值，红 * 标记随之清除
                        foreach (BcdChange change in changes)
                        {
                            originals[change.Key] = change.Value;
                        }

                        RefreshAll();
                        statusText.Text = string.Format(Localization.T("BcdApplied"), changes.Count);
                    }
                    else
                    {
                        statusText.Text = string.Format(
                            Localization.T("BcdApplyFailed"), string.Join(" / ", failures));
                    }
                }
                finally
                {
                    dialog.IsPrimaryButtonEnabled = true;
                }
            };

            _ = dialog.ShowAsync();

            // 打开即查询现有配置
            statusText.Text = Localization.T("BcdLoading");
            try
            {
                Dictionary<string, BcdSettingValue> values = await BcdEditor.QueryAsync();
                foreach (BcdSetting setting in BcdEditor.Settings)
                {
                    if (values.TryGetValue(setting.Key, out BcdSettingValue? value))
                    {
                        // 先记录原始值再写入控件，避免触发红 * 标记
                        originals[setting.Key] = value.Value;
                        entryOf[setting.Key] = value.Entry;
                        setters[setting.Key](value.Value);
                    }
                }

                RefreshAll();
                statusText.Text = string.Empty;
                dialog.IsPrimaryButtonEnabled = true;
            }
            catch (Exception ex)
            {
                statusText.Text = string.Format(Localization.T("BcdLoadFailed"), ex.Message);
            }
        }

        private async System.Threading.Tasks.Task ShowMessageAsync(string message)
        {
            var dialog = new ContentDialog
            {
                Content = message,
                CloseButtonText = Localization.T("AccountClose"),
                RequestedTheme = AppSettings.Theme,
                XamlRoot = XamlRoot,
            };

            await dialog.ShowAsync();
        }
    }
}
