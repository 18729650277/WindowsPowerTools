﻿﻿using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WindowsPowerTools.Controls;
using WindowsPowerTools.Services;
using WindowsPowerTools.Services.Programmer;

namespace WindowsPowerTools.Pages.Programmer
{
    /// <summary>
    /// 「程序员 · 窗口」标签页：列出所有顶层窗口，支持过滤、搜索、置顶锚定与列自定义；
    /// 窗口操作全部放在右键菜单里，双击 / 右键「属性」打开详情子窗口。
    /// </summary>
    public sealed partial class WindowExplorerView : UserControl
    {
        /// <summary>「发送信号」下拉里可选的窗口消息。</summary>
        private static readonly (string Name, uint Message)[] Signals =
        {
            ("WM_NULL", 0x0000),
            ("WM_CLOSE", 0x0010),
            ("WM_QUIT", 0x0012),
            ("WM_DESTROY", 0x0002),
            ("WM_SHOWWINDOW", 0x0018),
            ("WM_SETFOCUS", 0x0007),
            ("WM_KILLFOCUS", 0x0008),
            ("WM_ENABLE", 0x000A),
            ("WM_PAINT", 0x000F),
            ("WM_SYSCOMMAND", 0x0112),
        };

        /// <summary>请求切换到「进程」标签并选中指定 PID（由 ProgrammerPage 处理）。</summary>
        public event Action<uint>? OpenProcessRequested;

        /// <summary>当前显示的窗口列表（过滤结果）。</summary>
        private List<WindowInfo> _items = new();

        private List<WindowInfo> _all = new();

        /// <summary>按句柄复用对象，刷新时原地更新，选中与已打开的菜单不受影响。</summary>
        private readonly Dictionary<nint, WindowInfo> _cache = new();

        /// <summary>上一次交给列表的句柄顺序（没变化时不重建行）。</summary>
        private List<nint> _shownHandles = new();

        /// <summary>每秒自动刷新。</summary>
        private DispatcherQueueTimer? _refreshTimer;

        /// <summary>是否正在刷新（枚举在后台线程，同一时间只跑一次）。</summary>
        private bool _refreshing;

        /// <summary>已打开的右键菜单及其目标句柄（窗口消失时关闭）。</summary>
        private MenuFlyout? _openMenu;
        private nint _menuHandle;

        /// <summary>搜索框防抖定时器：连续输入只在停顿后过滤一次。</summary>
        private DispatcherQueueTimer? _searchTimer;

        /// <summary>是否正在加载图标（同一时间只跑一批）。</summary>
        private bool _iconsLoading;

        /// <summary>图标加载期间列表又刷新了，完成后再补一轮。</summary>
        private bool _iconsReloadPending;

        /// <summary>被「锚定」的窗口句柄（置顶显示在列表最前）。</summary>
        private readonly HashSet<nint> _anchored = new();

        /// <summary>全局 Alt 监听（用于选择锚定目标窗口）。</summary>
        private GlobalAltWatcher? _altWatcher;
        private WindowPickerService? _picker;

        /// <summary>「特殊窗口」模式是否处于开启状态（按钮点亮中）。</summary>
        private bool _specialWindowActive;

        /// <summary>是否正在等待用户按 Alt 选择目标窗口。</summary>
        private bool _targetCaptureArmed;

        /// <summary>已打开的详情子窗口（持有引用，避免被回收）。</summary>
        private readonly List<WindowDetailWindow> _details = new();

        /// <summary>图标加载失败的最多尝试次数（无图标资源的窗口也会尝试几次后放弃）。</summary>
        private const int IconFailureLimit = 3;

        /// <summary>窗口图标缓存（按句柄 + 进程缓存，手动刷新时清空）。</summary>
        private readonly Dictionary<(nint Handle, uint ProcessId), ImageSource> _iconCache = new();

        /// <summary>正在后台加载图标的窗口。</summary>
        private readonly HashSet<(nint Handle, uint ProcessId)> _iconLoading = new();

        /// <summary>图标加载失败次数（避免一次失败后永久没有图标，也避免无限重试）。</summary>
        private readonly Dictionary<(nint Handle, uint ProcessId), int> _iconFailures = new();

        /// <summary>图标加载异常只记录一次，避免每秒刷新时刷屏。</summary>
        private bool _iconErrorLogged;

        public WindowExplorerView()
        {
            InitializeComponent();

            WindowTable.Initialize("window", new[]
            {
                new ColumnSpec { Key = "handle", HeaderKey = "WindowColumnHandle", DefaultWidth = 110, MinWidth = 80 },
                new ColumnSpec { Key = "title", HeaderKey = "WindowColumnTitle", DefaultWidth = 300, MinWidth = 120 },
                new ColumnSpec { Key = "class", HeaderKey = "WindowColumnClass", DefaultWidth = 190, MinWidth = 80 },
                new ColumnSpec { Key = "process", HeaderKey = "WindowColumnProcess", DefaultWidth = 190, MinWidth = 90 },
                new ColumnSpec { Key = "zband", HeaderKey = "WindowColumnZBand", DefaultWidth = 200, MinWidth = 100 },
                new ColumnSpec { Key = "visible", HeaderKey = "WindowColumnVisible", DefaultWidth = 70, MinWidth = 60 },
            });

            WindowTable.CellFactory = CreateCell;
            WindowTable.SortValueSelector = GetSortValue;
            WindowTable.PinGroupSelector = item =>
                item is WindowInfo window && _anchored.Contains(window.Handle) ? 0 : 1;

            WindowTable.ItemDoubleTapped += (_, e) =>
            {
                if (e.Item is WindowInfo window)
                {
                    ShowDetail(window, null);
                }
            };

            WindowTable.ItemRightTapped += (_, e) =>
            {
                if (e.Item is WindowInfo window)
                {
                    ShowWindowMenu(window, e.Position, e.RelativePosition);
                }
            };

            // Delete 关闭选中的窗口；Ctrl+Delete 用内核结束窗口所属进程
            WindowTable.DeleteRequested += (_, e) => _ = DeleteSelectedWindowsAsync(e.UseDriver);

            Unloaded += (_, _) =>
            {
                _refreshTimer?.Stop();
                CancelTargetCapture();
                StopSpecialWindowPicker();

                _searchTimer?.Stop();

                _altWatcher?.Dispose();
                _altWatcher = null;

                CloseContextMenu();
            };
        }

        /// <summary>
        /// 标签页切换时启用 / 暂停每秒刷新：隐藏的标签不枚举、不更新列表，
        /// 避免后台遍历与界面重建持续占用 UI 线程。
        /// </summary>
        public void SetActive(bool active)
        {
            if (active)
            {
                StartRefreshTimer();
                RefreshWindows();
            }
            else
            {
                _refreshTimer?.Stop();
            }
        }

        /// <summary>按当前语言刷新静态文案（列表项文案随重建一起刷新）。</summary>
        public void ApplyLanguage()
        {
            RefreshText.Text = Localization.T("WindowRefresh");
            ShowUntitledButton.Content = Localization.T("WindowShowUntitled");
            OnlyVisibleButton.Content = Localization.T("WindowOnlyVisible");
            SearchBox.PlaceholderText = Localization.T("WindowSearchPlaceholder");
            AnchorText.Text = Localization.T("WindowAnchor");
            SpecialWindowMenuItem.Text = Localization.T("WindowSpecialWindowMenu");
            ToolTipService.SetToolTip(
                AnchorButton,
                Localization.T(_targetCaptureArmed ? "WindowAnchorArmedTooltip" : "WindowAnchorTooltip"));
            ToolTipService.SetToolTip(RefreshButton, Localization.T("WindowRefresh"));
            EmptyText.Text = Localization.T("WindowListEmpty");

            // 立即刷新时取消尚未触发的搜索防抖
            _searchTimer?.Stop();
            WindowTable.ApplyLanguage();
            ApplyFilter();
        }

        private void StartRefreshTimer()
        {
            if (_refreshTimer is null)
            {
                _refreshTimer = DispatcherQueue.CreateTimer();
                _refreshTimer.Interval = TimeSpan.FromSeconds(1);
                _refreshTimer.IsRepeating = true;
                _refreshTimer.Tick += (_, _) => RefreshWindows();
            }

            _refreshTimer.Start();
        }

        /// <summary>
        /// 重新枚举所有顶层窗口，并按当前过滤条件刷新列表。
        /// 自动刷新时按句柄复用对象、保留图标缓存；手动刷新会重新读取图标。
        /// 枚举在后台线程完成，避免每秒遍历上百个窗口时卡住界面。
        /// </summary>
        private void RefreshWindows(bool manual = false) => _ = RefreshWindowsAsync(manual);

        private async Task RefreshWindowsAsync(bool manual)
        {
            if (_refreshing)
            {
                return;
            }

            _refreshing = true;
            try
            {
                List<WindowInfo> fresh = await WindowQueryService.EnumerateAsync();
                ApplyWindows(fresh, manual);
            }
            catch (Exception ex)
            {
                AppLog.Error("刷新窗口列表失败", ex);
            }
            finally
            {
                _refreshing = false;
            }
        }

        private void ApplyWindows(List<WindowInfo> fresh, bool manual)
        {
            var windows = new List<WindowInfo>(fresh.Count);
            var alive = new HashSet<nint>();

            foreach (WindowInfo window in fresh)
            {
                if (!alive.Add(window.Handle))
                {
                    continue;
                }

                if (_cache.TryGetValue(window.Handle, out WindowInfo? existing))
                {
                    existing.Update(window);
                    windows.Add(existing);
                }
                else
                {
                    _cache[window.Handle] = window;
                    windows.Add(window);
                }
            }

            if (_cache.Count != alive.Count)
            {
                foreach (nint handle in _cache.Keys.Where(h => !alive.Contains(h)).ToList())
                {
                    _cache.Remove(handle);
                }
            }

            // 已消失的窗口不再保留它们的图标失败计数
            foreach ((nint Handle, uint ProcessId) key in _iconFailures.Keys.Where(
                key => !alive.Contains(key.Handle)).ToList())
            {
                _iconFailures.Remove(key);
            }

            _all = windows;

            // 已经消失的窗口不再保留锚定状态
            _anchored.RemoveWhere(handle => !alive.Contains(handle));

            // 手动刷新时重新读取图标（窗口图标可能在运行期间变化）
            if (manual)
            {
                _iconCache.Clear();
                _iconFailures.Clear();
            }

            ApplyFilter();
            CloseMenuIfTargetGone();
        }

        /// <summary>供进程页「查看进程所有窗口」调用：按进程名写入搜索框并立即过滤。</summary>
        public void FilterByProcess(string processName)
        {
            SearchBox.Text = processName;
            _searchTimer?.Stop();
            ApplyFilter();
        }

        private void ApplyFilter()
        {
            nint selected = (WindowTable.SelectedItem as WindowInfo)?.Handle ?? 0;

            string query = SearchBox.Text.Trim();
            bool showUntitled = ShowUntitledButton.IsChecked == true;
            bool onlyVisible = OnlyVisibleButton.IsChecked == true;

            // 锚定的窗口不受过滤条件影响，始终固定在最前（捕获后一定能看到）
            IEnumerable<WindowInfo> filtered = _all.Where(window =>
                _anchored.Contains(window.Handle)
                || PassesFilters(window, onlyVisible, showUntitled, query));

            _items = filtered.ToList();

            bool sameLayout = _items.Count == _shownHandles.Count;
            if (sameLayout)
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    if (_items[i].Handle != _shownHandles[i])
                    {
                        sameLayout = false;
                        break;
                    }
                }
            }

            // 窗口集合没变化就不重建行：滚动位置、选中状态与已打开的菜单都保持原样
            if (!sameLayout)
            {
                _shownHandles = _items.Select(window => window.Handle).ToList();
                WindowTable.SetItems(_items.Select(window => (object)window).ToList());

                if (selected != 0 && (WindowTable.SelectedItem as WindowInfo)?.Handle != selected)
                {
                    SelectHandle(selected);
                }
            }

            EmptyText.Visibility = _items.Count == 0 && _all.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;

            UpdateAnchorButtonState();

            // 图标加载推迟到下一次调度：等列表布局稳定后再取图 / 解码
            DispatcherQueue.TryEnqueue(LoadIconsAsync);
        }

        // ------------------------------------------------------------------
        // 行内容
        // ------------------------------------------------------------------

        private FrameworkElement CreateCell(object item, string key)
        {
            if (item is not WindowInfo window)
            {
                return new TextBlock();
            }

            switch (key)
            {
                case "title":
                {
                    var panel = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        VerticalAlignment = VerticalAlignment.Center,
                    };

                    var iconHost = new Grid { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };

                    var image = new Image { Width = 16, Height = 16 };
                    image.SetBinding(Image.SourceProperty, new Microsoft.UI.Xaml.Data.Binding
                    {
                        Path = new PropertyPath(nameof(WindowInfo.Icon)),
                        Mode = Microsoft.UI.Xaml.Data.BindingMode.OneWay,
                        Source = window,
                    });
                    image.SetBinding(VisibilityProperty, new Microsoft.UI.Xaml.Data.Binding
                    {
                        Path = new PropertyPath(nameof(WindowInfo.IconVisibility)),
                        Mode = Microsoft.UI.Xaml.Data.BindingMode.OneWay,
                        Source = window,
                    });

                    var placeholder = new FontIcon
                    {
                        Glyph = "\uE737",
                        FontSize = 13,
                        Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0x99, 0x80, 0x80, 0x80)),
                    };
                    placeholder.SetBinding(VisibilityProperty, new Microsoft.UI.Xaml.Data.Binding
                    {
                        Path = new PropertyPath(nameof(WindowInfo.IconPlaceholderVisibility)),
                        Mode = Microsoft.UI.Xaml.Data.BindingMode.OneWay,
                        Source = window,
                    });

                    iconHost.Children.Add(image);
                    iconHost.Children.Add(placeholder);
                    panel.Children.Add(iconHost);
                    panel.Children.Add(CreateBoundText(window, nameof(WindowInfo.TitleText)));

                    ToolTipService.SetToolTip(panel, window.TitleText);
                    return panel;
                }

                case "handle":
                {
                    TextBlock text = CreateText(window.HandleText);
                    text.FontFamily = new FontFamily("Consolas");
                    return text;
                }

                case "class":
                {
                    TextBlock text = CreateBoundText(window, nameof(WindowInfo.ClassName));
                    ToolTipService.SetToolTip(text, window.ClassName);
                    return text;
                }

                case "process":
                {
                    TextBlock text = CreateBoundText(window, nameof(WindowInfo.ProcessText));
                    ToolTipService.SetToolTip(text, window.ProcessText);
                    return text;
                }

                case "visible":
                    return CreateBoundText(window, nameof(WindowInfo.VisibleText));

                case "zband":
                {
                    TextBlock text = CreateBoundText(window, nameof(WindowInfo.BandText));
                    ToolTipService.SetToolTip(text, window.BandText);
                    return text;
                }

                default:
                    return new TextBlock();
            }
        }

        /// <summary>单元格文本绑定到窗口属性：每秒刷新时原地更新，不重建行。</summary>
        private static TextBlock CreateBoundText(WindowInfo window, string property)
        {
            var text = new TextBlock
            {
                FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };

            text.SetBinding(TextBlock.TextProperty, new Microsoft.UI.Xaml.Data.Binding
            {
                Path = new PropertyPath(property),
                Mode = Microsoft.UI.Xaml.Data.BindingMode.OneWay,
                Source = window,
            });

            return text;
        }

        private static TextBlock CreateText(string value)
        {
            return new TextBlock
            {
                Text = value,
                FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }

        private static IComparable? GetSortValue(object item, string key)
        {
            if (item is not WindowInfo window)
            {
                return null;
            }

            return key switch
            {
                "handle" => window.Handle.ToInt64(),
                "title" => window.Title,
                "class" => window.ClassName,
                "process" => window.ProcessText,
                "zband" => window.Band,
                "visible" => window.IsVisible ? 1 : 0,
                _ => null,
            };
        }

        // ------------------------------------------------------------------
        // 列表项图标
        // ------------------------------------------------------------------

        /// <summary>
        /// 先套用缓存，再在后台加载缺失的窗口图标。
        /// 同一时间只跑一批：加载期间列表刷新只记一个标记，完成后补一轮，
        /// 避免多批并发解码在 XAML 内部产生竞争。
        /// </summary>
        private async void LoadIconsAsync()
        {
            if (_iconsLoading)
            {
                _iconsReloadPending = true;
                return;
            }

            _iconsLoading = true;
            try
            {
                do
                {
                    _iconsReloadPending = false;
                    await LoadIconsCoreAsync();
                }
                while (_iconsReloadPending);
            }
            catch (Exception ex)
            {
                // async void 中漏出的异常会让 XAML 直接 fail-fast（0xc000027b），全部拦下
                AppLog.Error("加载窗口图标失败", ex);
            }
            finally
            {
                _iconsLoading = false;
            }
        }

        /// <summary>加载一轮缺失的图标：后台取像素（纯 Win32），UI 线程转成图片源。</summary>
        private async Task LoadIconsCoreAsync()
        {
            ApplyCachedIcons();

            var pending = new List<(nint Handle, uint ProcessId)>();
            foreach (WindowInfo item in _items)
            {
                if (item.Icon is not null)
                {
                    continue;
                }

                var key = (item.Handle, item.ProcessId);
                if (_iconCache.ContainsKey(key) || _iconLoading.Contains(key))
                {
                    continue;
                }

                // 失败过的窗口允许重试几次，避免一次失败后永久没有图标
                if (_iconFailures.TryGetValue(key, out int failures) && failures >= IconFailureLimit)
                {
                    continue;
                }

                if (_iconLoading.Add(key))
                {
                    pending.Add(key);
                }
            }

            if (pending.Count == 0)
            {
                return;
            }

            AppLog.Debug($"窗口图标：待加载 {pending.Count} 个，首个 0x{pending[0].Handle:X}");

            var loaded = new List<((nint Handle, uint ProcessId) Key, IconPixels Icon)>();
            try
            {
                loaded = await Task.Run(() =>
                {
                    var results = new List<((nint, uint) Key, IconPixels)>(pending.Count);
                    foreach (var key in pending)
                    {
                        IconPixels? pixels = WindowIconLoader.ExtractWindowIcon(key.Handle, key.ProcessId);
                        if (pixels is not null)
                        {
                            results.Add((key, pixels));
                        }
                    }

                    return results;
                });
            }
            catch (Exception ex)
            {
                LogIconError(ex);
            }

            AppLog.Debug($"窗口图标：取到像素 {loaded.Count}/{pending.Count}");

            int created = 0;
            foreach (var (key, pixels) in loaded)
            {
                _iconLoading.Remove(key);

                ImageSource? image = await WindowIconLoader.CreateSourceAsync(pixels);
                if (image is not null)
                {
                    _iconCache[key] = image;
                    _iconFailures.Remove(key);
                    created++;
                }
                else
                {
                    RegisterIconFailure(key);
                }
            }

            // 后台线程没有产出图标的窗口，计数后下轮再试，达到上限不再尝试
            foreach (var key in pending)
            {
                if (_iconLoading.Remove(key) && !_iconCache.ContainsKey(key))
                {
                    RegisterIconFailure(key);
                }
            }

            AppLog.Debug($"窗口图标：新建 {created} 个，缓存 {_iconCache.Count} 个，失败 {_iconFailures.Count} 个");

            ApplyCachedIcons();
        }

        private void RegisterIconFailure((nint Handle, uint ProcessId) key)
        {
            _iconFailures.TryGetValue(key, out int failures);
            _iconFailures[key] = failures + 1;
        }

        private void LogIconError(Exception exception)
        {
            if (_iconErrorLogged)
            {
                return;
            }

            _iconErrorLogged = true;
            AppLog.Error("加载窗口图标失败", exception);
        }

        /// <summary>把缓存中的图标赋给当前列表项（列表刷新后 WindowInfo 是新对象）。</summary>
        private void ApplyCachedIcons()
        {
            foreach (WindowInfo item in _items)
            {
                if (item.Icon is null
                    && _iconCache.TryGetValue((item.Handle, item.ProcessId), out ImageSource? source))
                {
                    item.Icon = source;
                }
            }
        }

        private void SelectHandle(nint handle)
        {
            foreach (WindowInfo item in _items)
            {
                if (item.Handle == handle)
                {
                    WindowTable.SelectedItem = item;
                    return;
                }
            }
        }

        private static bool Matches(WindowInfo window, string query)
        {
            return window.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || window.ClassName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || window.ProcessName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || window.HandleText.Contains(query, StringComparison.OrdinalIgnoreCase)
                || window.ProcessId.ToString().Contains(query, StringComparison.Ordinal);
        }

        private static bool PassesFilters(
            WindowInfo window, bool onlyVisible, bool showUntitled, string query)
        {
            if (onlyVisible && !window.IsVisible)
            {
                return false;
            }

            if (!showUntitled && window.Title.Length == 0)
            {
                return false;
            }

            return query.Length == 0 || Matches(window, query);
        }

        // ------------------------------------------------------------------
        // 顶部按钮
        // ------------------------------------------------------------------

        private void RefreshButton_Click(object sender, RoutedEventArgs e) => RefreshWindows(manual: true);

        private void FilterToggle_Click(object sender, RoutedEventArgs e)
        {
            if (sender is ToggleButton toggle)
            {
                toggle.Style = (Style)Resources[toggle.IsChecked == true
                    ? "FilterToggleOnStyle"
                    : "FilterToggleOffStyle"];
            }

            ApplyFilter();
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ScheduleFilter();

        /// <summary>搜索防抖：连续输入 / 删除合并为一次过滤，避免列表被反复重建。</summary>
        private void ScheduleFilter()
        {
            if (_searchTimer is null)
            {
                _searchTimer = DispatcherQueue.CreateTimer();
                _searchTimer.Interval = TimeSpan.FromMilliseconds(200);
                _searchTimer.IsRepeating = false;
                _searchTimer.Tick += (_, _) => ApplyFilter();
            }

            _searchTimer.Stop();
            _searchTimer.Start();
        }

        /// <summary>
        /// 锚定目标：点击后按钮变蓝，等待用户在目标窗口上单独按一下 Alt；
        /// 再次点击按钮取消本次操作。
        /// </summary>
        private void AnchorButton_Click(object sender, RoutedEventArgs e)
        {
            // 特殊窗口模式开启时，点按钮等于关掉它
            if (_specialWindowActive)
            {
                StopSpecialWindowPicker();
                return;
            }

            if (_targetCaptureArmed)
            {
                CancelTargetCapture();
                return;
            }

            BeginTargetCapture();
        }

        private void BeginTargetCapture()
        {
            if (_altWatcher is null)
            {
                var watcher = new GlobalAltWatcher();
                watcher.AltTapped += OnAltTapped;
                _altWatcher = watcher;
            }

            if (!_altWatcher.IsAvailable)
            {
                AppLog.Error("锚定窗口：全局 Alt 监听不可用");
                return;
            }

            _targetCaptureArmed = true;
            _altWatcher.Start();
            UpdateAnchorButtonState();
            ToolTipService.SetToolTip(AnchorButton, Localization.T("WindowAnchorArmedTooltip"));
            AppLog.Operation("锚定窗口：等待按 Alt 选择目标窗口");
        }

        private void CancelTargetCapture()
        {
            if (!_targetCaptureArmed)
            {
                return;
            }

            _targetCaptureArmed = false;
            _altWatcher?.Stop();
            UpdateAnchorButtonState();
            ToolTipService.SetToolTip(AnchorButton, Localization.T("WindowAnchorTooltip"));
        }

        private void OnAltTapped()
        {
            if (!_targetCaptureArmed)
            {
                return;
            }

            CancelTargetCapture();
            CaptureForegroundWindow();
        }

        /// <summary>取当前前台窗口作为锚定目标，并在列表中选中它。</summary>
        private void CaptureForegroundWindow()
        {
            AnchorWindow(WindowInfoService.GetForegroundWindowHandle());
        }

        // ------------------------------------------------------------------
        // 特殊窗口：右键「锚定窗口」→ 菜单项；绿色框跟随鼠标，Ctrl 切换，Alt 确认
        // ------------------------------------------------------------------

        private void SpecialWindowMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (_specialWindowActive)
            {
                StopSpecialWindowPicker();
            }
            else
            {
                StartSpecialWindowPicker();
            }
        }

        private void StartSpecialWindowPicker()
        {
            CancelTargetCapture();
            _picker?.Dispose();
            _picker = null;

            var picker = new WindowPickerService(
                DispatcherQueue,
                handle =>
                {
                    _specialWindowActive = false;
                    _picker = null;
                    UpdateAnchorButtonState();
                    AnchorWindow(handle);
                },
                () =>
                {
                    _specialWindowActive = false;
                    _picker = null;
                    UpdateAnchorButtonState();
                });

            if (!picker.Start())
            {
                picker.Dispose();
                _specialWindowActive = false;
                UpdateAnchorButtonState();
                AppLog.Error("特殊窗口拾取：启动失败");
                return;
            }

            _picker = picker;
            _specialWindowActive = true;
            UpdateAnchorButtonState();
            AppLog.Operation("特殊窗口拾取：已开启（Ctrl 切换，Alt 确认，再次点击按钮取消）");
        }

        /// <summary>关闭「特殊窗口」模式：按钮恢复、绿框移除。</summary>
        private void StopSpecialWindowPicker()
        {
            _specialWindowActive = false;
            _picker?.Dispose();
            _picker = null;
            UpdateAnchorButtonState();
            AppLog.Operation("特殊窗口拾取：已取消");
        }

        /// <summary>把指定窗口置顶并选中（锚定的实际动作）。</summary>
        private void AnchorWindow(nint handle)
        {
            if (!WindowInfoService.IsWindow(handle))
            {
                return;
            }

            // 忽略本程序自己的窗口
            if (WindowInfoService.GetWindowProcessId(handle) == (uint)Environment.ProcessId)
            {
                return;
            }

            RefreshWindows();

            WindowInfo? target = _all.FirstOrDefault(window => window.Handle == handle);

            // 锚点只保留一个：先解除旧的置顶，再置顶新目标
            foreach (nint old in _anchored)
            {
                if (old != handle)
                {
                    WindowInfoService.SetTopMost(old, false);
                }
            }

            _anchored.Clear();
            _anchored.Add(handle);
            bool topMost = WindowInfoService.SetTopMost(handle, true);

            if (AppSettings.PinSoundEnabled)
            {
                SoundService.Play(
                    topMost ? "lineAdd.wav" : "error.wav",
                    topMost ? 70u : 400u);
            }

            ApplyFilter();

            if (target is not null)
            {
                WindowTable.SelectedItem = target;
                WindowTable.ScrollIntoView(target);
            }

            AppLog.Operation(topMost
                ? $"锚定窗口：0x{handle.ToInt64():X8}（{target?.TitleText ?? string.Empty}）"
                : $"锚定窗口：0x{handle.ToInt64():X8} 置顶失败，仅在列表中置顶");

            // 把主界面拉回前台，方便查看选中结果
            App.MainWindow?.ShowFromOtherInstance();
        }

        private void UpdateAnchorButtonState()
        {
            Style style = (Style)Resources[
                _targetCaptureArmed || _specialWindowActive
                    ? "AnchorButtonOnStyle"
                    : "AnchorButtonOffStyle"];

            // 避免重复套用模板：选择变化很频繁，重复赋 Style 会触发多余的布局
            if (!ReferenceEquals(AnchorButton.Style, style))
            {
                AnchorButton.Style = style;
            }
        }

        // ------------------------------------------------------------------
        // 右键菜单：窗口操作 + 属性
        // ------------------------------------------------------------------

        private void ShowWindowMenu(
            WindowInfo window, PointInt32 screenPosition, Windows.Foundation.Point menuPosition)
        {
            // 多选：右键菜单只保留操作类，执行时作用于全部选中项
            List<WindowInfo> selection = WindowTable.SelectedItems.OfType<WindowInfo>().ToList();
            if (selection.Count > 1)
            {
                ShowMultiWindowMenu(selection, menuPosition);
                return;
            }

            var flyout = new MenuFlyout();

            var state = new MenuFlyoutSubItem
            {
                Text = Localization.T("WindowSetState"),
                Icon = new FontIcon { Glyph = "\uE7F4", FontSize = 14 },
            };
            state.Items.Add(CreateMenuItem("WindowStateShow", "\uE7B4",
                () => ApplyState(window, WindowShowState.Show, "WindowStateShow")));
            state.Items.Add(CreateMenuItem("WindowStateHide", "\uE7B3",
                () => ApplyState(window, WindowShowState.Hide, "WindowStateHide")));
            state.Items.Add(CreateMenuItem("WindowStateMaximize", "\uE740",
                () => ApplyState(window, WindowShowState.Maximize, "WindowStateMaximize")));
            state.Items.Add(CreateMenuItem("WindowStateMinimize", "\uE921",
                () => ApplyState(window, WindowShowState.Minimize, "WindowStateMinimize")));
            flyout.Items.Add(state);

            flyout.Items.Add(CreateMenuItem("WindowZOrder", "\uE8CB",
                () => _ = ShowBandDialogAsync(new List<WindowInfo> { window })));
            flyout.Items.Add(CreateMenuItem("WindowSendSignal", "\uE8BD",
                () => _ = ShowSignalDialogAsync(window)));
            flyout.Items.Add(CreateMenuItem("WindowSendCloseEvent", "\uE711",
                () => SendClose(window)));
            flyout.Items.Add(CreateMenuItem("WindowFlash", "\uE7E7",
                () => Flash(window)));
            flyout.Items.Add(new MenuFlyoutSeparator());
            flyout.Items.Add(CreateMenuItem("WindowOpenInProcess", null,
                () => OpenProcessRequested?.Invoke(window.ProcessId)));
            flyout.Items.Add(new MenuFlyoutSeparator());
            flyout.Items.Add(CreateMenuItem("WindowMenuItemProperties", "\uE946",
                () => ShowDetail(window, screenPosition)));

            flyout.Closed += (_, _) =>
            {
                if (ReferenceEquals(_openMenu, flyout))
                {
                    _openMenu = null;
                    _menuHandle = 0;
                }
            };

            // 同一时间只保留一个菜单
            _openMenu?.Hide();
            _openMenu = flyout;
            _menuHandle = window.Handle;

            // 锚在列表控件 + 鼠标位置：刷新重建行不会把菜单关掉
            flyout.ShowAt(WindowTable, menuPosition);
        }

        /// <summary>多选时的右键菜单：只保留操作类，且全部作用于选中的窗口。</summary>
        private void ShowMultiWindowMenu(List<WindowInfo> targets, Windows.Foundation.Point menuPosition)
        {
            var flyout = new MenuFlyout();

            var state = new MenuFlyoutSubItem
            {
                Text = Localization.T("WindowSetState"),
                Icon = new FontIcon { Glyph = "\uE7F4", FontSize = 14 },
            };
            state.Items.Add(CreateMenuItem("WindowStateShow", "\uE7B4",
                () => ApplyStateMany(targets, WindowShowState.Show, "WindowStateShow")));
            state.Items.Add(CreateMenuItem("WindowStateHide", "\uE7B3",
                () => ApplyStateMany(targets, WindowShowState.Hide, "WindowStateHide")));
            state.Items.Add(CreateMenuItem("WindowStateMaximize", "\uE740",
                () => ApplyStateMany(targets, WindowShowState.Maximize, "WindowStateMaximize")));
            state.Items.Add(CreateMenuItem("WindowStateMinimize", "\uE921",
                () => ApplyStateMany(targets, WindowShowState.Minimize, "WindowStateMinimize")));
            flyout.Items.Add(state);

            flyout.Items.Add(CreateMenuItem("WindowZOrder", "\uE8CB",
                () => _ = ShowBandDialogAsync(targets)));
            flyout.Items.Add(CreateMenuItem("WindowSendSignal", "\uE8BD",
                () => _ = ShowSignalDialogAsync(targets)));
            flyout.Items.Add(CreateMenuItem("WindowFlash", "\uE7E7",
                () => FlashMany(targets)));

            flyout.Closed += (_, _) =>
            {
                if (ReferenceEquals(_openMenu, flyout))
                {
                    _openMenu = null;
                    _menuHandle = 0;
                }
            };

            _openMenu?.Hide();
            _openMenu = flyout;

            // 任选一个目标用于「窗口消失时关闭菜单」的判断
            _menuHandle = targets[0].Handle;
            flyout.ShowAt(WindowTable, menuPosition);
        }

        /// <summary>目标窗口已经消失时关闭菜单（窗口还在就保持打开）。</summary>
        private void CloseMenuIfTargetGone()
        {
            if (_openMenu is not null && _menuHandle != 0 && !_cache.ContainsKey(_menuHandle))
            {
                CloseContextMenu();
            }
        }

        private void CloseContextMenu()
        {
            _openMenu?.Hide();
            _openMenu = null;
            _menuHandle = 0;
        }

        private static MenuFlyoutItem CreateMenuItem(string textKey, string? glyph, Action action)
        {
            var item = new MenuFlyoutItem { Text = Localization.T(textKey) };
            if (glyph is not null)
            {
                item.Icon = new FontIcon { Glyph = glyph, FontSize = 14 };
            }

            item.Click += (_, _) => action();
            return item;
        }

        private void ApplyState(WindowInfo window, WindowShowState state, string stateKey)
        {
            WindowInfoService.SetWindowState(window.Handle, state);
            AppLog.Operation($"窗口状态：0x{window.Handle.ToInt64():X8} → {Localization.T(stateKey)}");
            ToastService.Show(string.Format(Localization.T("WindowStateChanged"), Localization.T(stateKey)));
            RefreshWindows();
        }

        /// <summary>对选中的全部窗口设置同一个状态。</summary>
        private void ApplyStateMany(List<WindowInfo> windows, WindowShowState state, string stateKey)
        {
            int success = 0;
            int failed = 0;

            foreach (WindowInfo window in windows)
            {
                if (WindowInfoService.SetWindowState(window.Handle, state))
                {
                    success++;
                }
                else
                {
                    failed++;
                    AppLog.Error($"设置窗口状态失败：0x{window.Handle.ToInt64():X8}");
                }
            }

            AppLog.Operation($"批量窗口状态（{Localization.T(stateKey)}）：成功 {success}，失败 {failed}");
            ToastService.Show(string.Format(
                Localization.T("WindowStateMultiDone"),
                success,
                Localization.T(stateKey),
                failed));
            RefreshWindows();
        }

        /// <summary>“修改 Z 序”弹窗：选择 ZBID 层级后由内核驱动应用到窗口。</summary>
        private async Task ShowBandDialogAsync(List<WindowInfo> windows)
        {
            if (windows.Count == 0)
            {
                return;
            }

            try
            {
                uint currentBand = windows[0].Band;

                var combo = new ComboBox
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    MinWidth = 300,
                };

                foreach ((uint id, string name) in WindowBands.All)
                {
                    combo.Items.Add(new ComboBoxItem
                    {
                        Content = $"{name} ({id})",
                        Tag = id,
                        IsSelected = id == currentBand,
                    });
                }

                if (combo.SelectedIndex < 0)
                {
                    combo.SelectedIndex = 0;
                }

                var panel = new StackPanel { Spacing = 8 };
                panel.Children.Add(new TextBlock
                {
                    Text = string.Format(
                        Localization.T("WindowZBandCurrent"), WindowBands.GetName(currentBand)),
                    FontSize = 12,
                    Opacity = 0.7,
                });
                panel.Children.Add(combo);
                panel.Children.Add(new TextBlock
                {
                    Text = Localization.T("WindowZBandHint"),
                    FontSize = 12,
                    Opacity = 0.7,
                    TextWrapping = TextWrapping.Wrap,
                });

                ContentDialog dialog = CreateDialog(
                    Localization.T("WindowZOrder"),
                    panel,
                    Localization.T("WindowZBandApply"),
                    Localization.T("Close"));

                ContentDialogResult result = await dialog.ShowAsync();
                if (result != ContentDialogResult.Primary
                    || combo.SelectedItem is not ComboBoxItem selected
                    || selected.Tag is not uint band)
                {
                    return;
                }

                ApplyBand(windows, band);
            }
            catch (Exception ex)
            {
                AppLog.Error("打开 Z 序修改弹窗失败", ex);
            }
        }

        /// <summary>通过驱动把选中的窗口切换到指定 ZBID 层级。</summary>
        private void ApplyBand(List<WindowInfo> windows, uint band)
        {
            if (!DriverClient.IsDriverRunning())
            {
                ToastService.Show(Localization.T("WindowZBandDriverRequired"));
                return;
            }

            int success = 0;
            int failed = 0;
            int lastStatus = 0;
            uint lastStage = 0;

            foreach (WindowInfo window in windows)
            {
                DriverCallState state = DriverClient.SetWindowBand(
                    window.Handle, band, out int status, out uint stage, out ulong detail);

                if (state == DriverCallState.Success && status == 0)
                {
                    success++;
                }
                else
                {
                    failed++;
                    lastStatus = status;
                    lastStage = stage;
                    AppLog.Error(
                        $"修改窗口 Z 序失败：0x{window.Handle.ToInt64():X8}，驱动状态 0x{status:X8}，" +
                        $"阶段 {stage}，细节 0x{detail:X}");
                }
            }

            string bandName = WindowBands.GetName(band);
            AppLog.Operation($"修改窗口 Z 序（{bandName}）：成功 {success}，失败 {failed}");

            if (windows.Count == 1)
            {
                if (success == 1)
                {
                    ToastService.Show(string.Format(
                        Localization.T("WindowZBandDone"), bandName));
                }
                else if (lastStatus == unchecked((int)0xC000007A)   // STATUS_PROCEDURE_NOT_FOUND
                    || lastStatus == unchecked((int)0xC0000034))    // STATUS_OBJECT_NAME_NOT_FOUND
                {
                    ToastService.Show(string.Format(
                        Localization.T("WindowZBandUnsupported"), lastStage));
                }
                else
                {
                    ToastService.Show(string.Format(
                        Localization.T("WindowZBandFailed"), $"0x{lastStatus:X8}", lastStage));
                }
            }
            else
            {
                ToastService.Show(string.Format(
                    Localization.T("WindowZBandMultiDone"), success, failed));
            }

            RefreshWindows();
        }

        private void SendClose(WindowInfo window)
        {
            (bool sent, int error) = WindowInfoService.PostWindowMessage(window.Handle, 0x0010);
            AppLog.Operation(sent
                ? $"发送关闭事件：0x{window.Handle.ToInt64():X8}"
                : $"发送关闭事件失败：0x{window.Handle.ToInt64():X8}，错误码 {error}");

            if (sent)
            {
                ToastService.Show(Localization.T("WindowCloseEventSent"));
            }

            RefreshWindows();
        }

        /// <summary>Delete / Ctrl+Delete：关闭选中的窗口（Ctrl 用内核结束所属进程）。</summary>
        private async Task DeleteSelectedWindowsAsync(bool useDriver)
        {
            List<WindowInfo> windows = WindowTable.SelectedItems.OfType<WindowInfo>().ToList();
            if (windows.Count == 0)
            {
                return;
            }

            if (!useDriver)
            {
                int closed = 0;
                int failed = 0;
                foreach (WindowInfo window in windows)
                {
                    (bool sent, int error) = WindowInfoService.PostWindowMessage(window.Handle, 0x0010);
                    if (sent)
                    {
                        closed++;
                    }
                    else
                    {
                        failed++;
                        AppLog.Error($"发送关闭事件失败：0x{window.Handle.ToInt64():X8}，错误码 {error}");
                    }
                }

                AppLog.Operation($"批量关闭窗口：成功 {closed}，失败 {failed}");
                ToastService.Show(string.Format(Localization.T("WindowCloseMultiDone"), closed, failed));
                RefreshWindows();
                return;
            }

            // Ctrl+Delete：用内核驱动结束这些窗口所属的进程
            List<uint> processIds = windows
                .Select(window => window.ProcessId)
                .Where(processId => processId != 0)
                .Distinct()
                .ToList();

            if (processIds.Count == 0)
            {
                return;
            }

            if (!await ProcessExplorerView.EnsureKernelReadyAsync(XamlRoot))
            {
                return;
            }

            ContentDialog dialog = CreateDialog(
                Localization.T("ProcessKillConfirmTitle"),
                string.Format(Localization.T("WindowKillMultiConfirmMessage"), processIds.Count),
                Localization.T("ProcessKillConfirmPrimary"),
                Localization.T("WindowCancel"));

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            int success = 0;
            int failure = 0;
            foreach (uint processId in processIds)
            {
                (DriverCallState state, int status) = await Task.Run(() =>
                {
                    DriverCallState callState = DriverClient.TerminateProcess(
                        processId, ProcessKillMethod.ZwTerminateProcess, out int result);
                    return (callState, result);
                });

                if (state == DriverCallState.Success)
                {
                    success++;
                }
                else
                {
                    failure++;
                    AppLog.Error($"内核结束进程失败：PID {processId}，状态 0x{status:X8}");
                }
            }

            AppLog.Operation($"内核批量结束窗口所属进程：成功 {success}，失败 {failure}");
            ToastService.Show(string.Format(Localization.T("ProcessKillMultiDone"), success, failure));
            RefreshWindows();
        }

        private void Flash(WindowInfo window)
        {
            WindowInfoService.FlashWindow(window.Handle);
            AppLog.Operation($"任务栏闪烁：0x{window.Handle.ToInt64():X8}");
            ToastService.Show(Localization.T("WindowFlashSent"));
        }

        /// <summary>对选中的全部窗口触发任务栏闪烁。</summary>
        private void FlashMany(List<WindowInfo> windows)
        {
            foreach (WindowInfo window in windows)
            {
                WindowInfoService.FlashWindow(window.Handle);
            }

            AppLog.Operation($"批量任务栏闪烁：{windows.Count} 个窗口");
            ToastService.Show(string.Format(Localization.T("WindowFlashMultiDone"), windows.Count));
        }

        private async Task ShowSignalDialogAsync(WindowInfo window) =>
            await ShowSignalDialogAsync(new List<WindowInfo> { window });

        /// <summary>选择一条窗口消息，发送给选中的全部窗口。</summary>
        private async Task ShowSignalDialogAsync(List<WindowInfo> windows)
        {
            try
            {
                var combo = new ComboBox { MinWidth = 280, SelectedIndex = 1 };
                foreach ((string label, uint value) in Signals)
                {
                    combo.Items.Add($"{label}  (0x{value:X4})");
                }

                var panel = new StackPanel { Spacing = 8 };
                panel.Children.Add(new TextBlock { Text = Localization.T("WindowSignalLabel") });
                panel.Children.Add(combo);

                ContentDialog dialog = CreateDialog(
                    Localization.T("WindowSignalDialogTitle"),
                    panel,
                    Localization.T("WindowSend"),
                    Localization.T("WindowCancel"));

                if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                {
                    return;
                }

                int index = combo.SelectedIndex;
                if (index < 0 || index >= Signals.Length)
                {
                    return;
                }

                (string name, uint message) = Signals[index];
                int sentCount = 0;
                int failedCount = 0;
                int lastError = 0;

                foreach (WindowInfo window in windows)
                {
                    (bool sent, int error) = WindowInfoService.PostWindowMessage(window.Handle, message);
                    AppLog.Operation(sent
                        ? $"发送窗口消息：0x{window.Handle.ToInt64():X8} ← {name} (0x{message:X4})"
                        : $"发送窗口消息失败：0x{window.Handle.ToInt64():X8}，错误码 {error}");

                    if (sent)
                    {
                        sentCount++;
                    }
                    else
                    {
                        failedCount++;
                        lastError = error;
                    }
                }

                if (windows.Count == 1 && failedCount > 0)
                {
                    await ShowMessageAsync(string.Format(
                        Localization.T("WindowSignalFailed"), Localization.FormatWin32Error(lastError)));
                }
                else if (failedCount > 0)
                {
                    ToastService.Show(string.Format(
                        Localization.T("WindowSignalMultiDone"), sentCount, name, failedCount));
                }
                else
                {
                    ToastService.Show(windows.Count == 1
                        ? string.Format(Localization.T("WindowSignalSent"), name)
                        : string.Format(Localization.T("WindowSignalMultiDone"), sentCount, name, 0));
                }

                RefreshWindows();
            }
            catch (Exception ex)
            {
                AppLog.Error("发送窗口消息失败", ex);
            }
        }

        private async Task ShowMessageAsync(string message)
        {
            try
            {
                ContentDialog dialog = CreateDialog(
                    Localization.T("WindowSignalDialogTitle"),
                    message,
                    string.Empty,
                    Localization.T("Close"));

                await dialog.ShowAsync();
            }
            catch (Exception ex)
            {
                AppLog.Error("显示提示对话框失败", ex);
            }
        }

        private ContentDialog CreateDialog(string title, object content, string primary, string close)
        {
            return new ContentDialog
            {
                // ContentDialog 是独立弹层，不会继承页面根元素的 RequestedTheme
                RequestedTheme = AppSettings.Theme,
                XamlRoot = XamlRoot,
                Title = title,
                Content = content,
                PrimaryButtonText = primary,
                CloseButtonText = close,
                DefaultButton = primary.Length > 0 ? ContentDialogButton.Primary : ContentDialogButton.Close,
            };
        }

        // ------------------------------------------------------------------
        // 详情子窗口
        // ------------------------------------------------------------------

        private void ShowDetail(WindowInfo item, PointInt32? position)
        {
            try
            {
                var window = new WindowDetailWindow(item.Handle, position);
                window.Closed += (_, _) =>
                {
                    _details.Remove(window);

                    // 详情窗口里可能改过窗口状态，关闭后顺手刷新一次列表
                    RefreshWindows();
                };

                _details.Add(window);
                window.Activate();
                window.BringToForeground();
            }
            catch (Exception ex)
            {
                AppLog.Error("打开窗口详情失败", ex);
            }
        }
    }
}
