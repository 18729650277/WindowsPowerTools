﻿﻿using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WindowsPowerTools.Controls;
using WindowsPowerTools.Services;
using WindowsPowerTools.Services.Programmer;

namespace WindowsPowerTools.Pages.Programmer
{
    /// <summary>
    /// 「程序员 · 进程」标签页：列出所有进程，支持搜索、排序、列宽 / 列顺序记忆，
    /// 右键菜单提供结束、挂起 / 恢复、关键进程、修改令牌、打开文件位置与属性。
    /// </summary>
    public sealed partial class ProcessExplorerView : UserControl
    {
        /// <summary>进程缓存：按 PID 复用对象，刷新时原地更新，选中与已打开的菜单不受影响。</summary>
        private readonly Dictionary<uint, ProcessInfo> _cache = new();

        private List<ProcessInfo> _all = new();

        private List<ProcessInfo> _items = new();

        /// <summary>上一次交给列表的 PID 顺序（没变化时不重建行）。</summary>
        private List<uint> _shownPids = new();

        /// <summary>驱动当前保护的 PID 集合（用于在进程名后显示锁图标）。</summary>
        private HashSet<uint> _protectedPids = new();

        /// <summary>是否正在刷新（同一时间只跑一次枚举）。</summary>
        private bool _loading;

        private DispatcherQueueTimer? _searchTimer;

        /// <summary>每秒自动刷新。</summary>
        private DispatcherQueueTimer? _refreshTimer;

        /// <summary>正在后台读取详情的 PID，避免同一进程重复排队。</summary>
        private readonly HashSet<uint> _detailLoading = new();

        /// <summary>已打开的右键菜单及其目标 PID（目标进程消失时关闭）。</summary>
        private MenuFlyout? _openMenu;
        private uint _menuProcessId;

        /// <summary>图标加载失败的最多尝试次数（无图标资源的文件也会尝试几次后放弃）。</summary>
        private const int IconFailureLimit = 3;

        /// <summary>STATUS_PROCESS_IS_TERMINATING：进程已在终止流程中，无法再次结束。</summary>
        private const int StatusProcessIsTerminating = unchecked((int)0xC000010A);

        private readonly Dictionary<string, ImageSource> _iconCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _iconLoading = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _iconFailures = new(StringComparer.OrdinalIgnoreCase);
        private bool _iconsLoading;
        private bool _iconsReloadPending;
        private bool _iconErrorLogged;

        private readonly List<ProcessDetailWindow> _detailWindows = new();
        private readonly List<ProcessHandleWindow> _handleWindows = new();

        public ProcessExplorerView()
        {
            InitializeComponent();

            DriverProtectionInfo.AttachProcesses(
                DriverProtectInfoButton,
                SelectProcess,
                path => ViewProtectedPathRequested?.Invoke(path),
                OnProcessProtectionChanged);

            ProcessTable.Initialize("process", new[]
            {
                new ColumnSpec { Key = "name", HeaderKey = "ProcessColumnName", DefaultWidth = 220, MinWidth = 120 },
                new ColumnSpec { Key = "pid", HeaderKey = "ProcessColumnPid", DefaultWidth = 80, MinWidth = 56 },
                new ColumnSpec { Key = "cpu", HeaderKey = "ProcessColumnCpu", DefaultWidth = 90, MinWidth = 64 },
                new ColumnSpec { Key = "memory", HeaderKey = "ProcessColumnMemory", DefaultWidth = 150, MinWidth = 96 },
                new ColumnSpec { Key = "publisher", HeaderKey = "ProcessColumnPublisher", DefaultWidth = 180, MinWidth = 80 },
                new ColumnSpec { Key = "command", HeaderKey = "ProcessColumnCommandLine", DefaultWidth = 300, MinWidth = 120 },
                new ColumnSpec { Key = "threads", HeaderKey = "ProcessColumnThreads", DefaultWidth = 80, MinWidth = 60 },
            });

            ProcessTable.CellFactory = CreateCell;
            ProcessTable.SortValueSelector = GetSortValue;
            ProcessTable.ItemDoubleTapped += (_, e) =>
            {
                if (e.Item is ProcessInfo info)
                {
                    ShowProperties(info, e.Position);
                }
            };
            ProcessTable.ItemRightTapped += (_, e) =>
            {
                if (e.Item is ProcessInfo info)
                {
                    ShowContextMenu(info, e.RelativePosition);
                }
            };

            // 视口变化（滚动 / 尺寸变化 / 列表重建）时按需补齐详情
            ProcessTable.VisibleItemsChanged += (_, _) => _ = UpdateVisibleDetailsAsync();

            // Delete 结束选中的进程；Ctrl+Delete 改用内核驱动结束
            ProcessTable.DeleteRequested += (_, e) => _ = DeleteSelectedAsync(e.UseDriver);

            Unloaded += (_, _) =>
            {
                _refreshTimer?.Stop();
                _searchTimer?.Stop();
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
                RefreshProcesses();
            }
            else
            {
                _refreshTimer?.Stop();
            }
        }

        /// <summary>按当前语言刷新静态文案（表头与行内容由列表重建）。</summary>
        public void ApplyLanguage()
        {
            RefreshText.Text = Localization.T("ProcessRefresh");
            SearchBox.PlaceholderText = Localization.T("ProcessSearchPlaceholder");
            EmptyText.Text = Localization.T("ProcessListEmpty");
            ToolTipService.SetToolTip(RefreshButton, Localization.T("ProcessRefresh"));
            ToolTipService.SetToolTip(
                DriverProtectInfoButton, Localization.T("DriverProtectInfoTooltip"));

            _searchTimer?.Stop();
            ProcessTable.ApplyLanguage();
        }

        // ------------------------------------------------------------------
        // 刷新与过滤
        // ------------------------------------------------------------------

        /// <summary>选中指定进程并滚动到可见位置（窗口页「在“进程”中打开」）。</summary>
        public void SelectProcess(uint processId)
        {
            ProcessInfo? target = _items.FirstOrDefault(
                process => process.ProcessId == processId);

            if (target is null && SearchBox.Text.Length > 0)
            {
                // 目标进程可能被搜索条件挡住：清空过滤后重新匹配
                _searchTimer?.Stop();
                SearchBox.Text = string.Empty;
                ApplyFilter();
                target = _items.FirstOrDefault(process => process.ProcessId == processId);
            }

            if (target is null)
            {
                return;
            }

            ProcessTable.SelectedItem = target;
            UpdateLayout();
            ProcessTable.CenterIntoView(target);
        }

        private async void RefreshProcesses()
        {
            if (_loading)
            {
                return;
            }

            _loading = true;
            try
            {
                RefreshButton.IsEnabled = false;

                // 第一阶段：只取 PID 与名称，先让列表出现
                List<ProcessBasic> basics = await ProcessQueryService.EnumerateBasicsAsync();

                var alive = new HashSet<uint>();
                var processes = new List<ProcessInfo>(basics.Count);

                foreach (ProcessBasic basic in basics)
                {
                    if (!alive.Add(basic.ProcessId))
                    {
                        continue;
                    }

                    if (_cache.TryGetValue(basic.ProcessId, out ProcessInfo? info))
                    {
                        info.Name = basic.Name;
                    }
                    else
                    {
                        info = new ProcessInfo { ProcessId = basic.ProcessId, Name = basic.Name };
                        _cache[basic.ProcessId] = info;
                    }

                    processes.Add(info);
                }

                if (_cache.Count != alive.Count)
                {
                    foreach (uint processId in _cache.Keys.Where(id => !alive.Contains(id)).ToList())
                    {
                        _cache.Remove(processId);
                    }
                }

                bool protectionChanged = await RefreshProtectedPidsAsync();
                _all = processes;
                ApplyFilter();
                if (protectionChanged)
                {
                    ProcessTable.RebuildRows();
                }

                CloseMenuIfTargetGone();

                // 第二阶段：只查询视口内进程的详细信息与图标
                await UpdateVisibleDetailsAsync();
            }
            catch (Exception ex)
            {
                AppLog.Error("刷新进程列表失败", ex);
            }
            finally
            {
                _loading = false;
                RefreshButton.IsEnabled = true;
            }
        }

        private void StartRefreshTimer()
        {
            if (_refreshTimer is null)
            {
                _refreshTimer = DispatcherQueue.CreateTimer();
                _refreshTimer.Interval = TimeSpan.FromSeconds(1);
                _refreshTimer.IsRepeating = true;
                _refreshTimer.Tick += (_, _) => RefreshProcesses();
            }

            _refreshTimer.Start();
        }

        /// <summary>在后台读取视口内进程的详情，回到 UI 线程原地更新（不重建行）。</summary>
        private async Task UpdateVisibleDetailsAsync()
        {
            var pending = new List<ProcessInfo>();
            foreach (object item in ProcessTable.GetVisibleItems())
            {
                if (item is ProcessInfo info && _detailLoading.Add(info.ProcessId))
                {
                    pending.Add(info);
                }
            }

            if (pending.Count == 0)
            {
                return;
            }

            List<(uint ProcessId, ProcessSnapshot Snapshot)> snapshots;
            try
            {
                snapshots = await ProcessQueryService.ReadSnapshotsAsync(
                    pending.Select(info => info.ProcessId).ToList());
            }
            catch (Exception ex)
            {
                AppLog.Error("读取进程详情失败", ex);
                foreach (ProcessInfo info in pending)
                {
                    _detailLoading.Remove(info.ProcessId);
                }

                return;
            }

            foreach ((uint processId, ProcessSnapshot snapshot) in snapshots)
            {
                _detailLoading.Remove(processId);

                if (!_cache.TryGetValue(processId, out ProcessInfo? info))
                {
                    continue;
                }

                ApplySnapshot(info, snapshot);
            }

            LoadIconsAsync();
        }

        private static void ApplySnapshot(ProcessInfo info, ProcessSnapshot snapshot)
        {
            if (snapshot.ExecutablePath.Length > 0)
            {
                // PID 被复用成另一个程序时旧图标不再适用
                if (info.ExecutablePath.Length > 0
                    && !string.Equals(
                        info.ExecutablePath, snapshot.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                {
                    info.Icon = null;
                }

                info.ExecutablePath = snapshot.ExecutablePath;
            }

            info.CommandLine = snapshot.CommandLine;
            info.CpuPercent = snapshot.CpuPercent;
            info.WorkingSetBytes = snapshot.WorkingSetBytes;
            info.Publisher = snapshot.Publisher;
            info.ThreadCount = snapshot.ThreadCount;
        }

        /// <summary>信息弹窗里取消进程保护后，同步主列表的锁图标。</summary>
        private async void OnProcessProtectionChanged()
        {
            await RefreshProtectedPidsAsync();
            ProcessTable.RebuildRows();
        }

        /// <summary>从驱动重新读取受保护进程集合（后台查询）；返回集合是否发生变化。</summary>
        private async Task<bool> RefreshProtectedPidsAsync()
        {
            HashSet<uint> previous = _protectedPids;

            (DriverCallState state, List<uint> pids) = await Task.Run(() =>
            {
                DriverCallState result = DriverClient.QueryProtectedProcesses(
                    out List<uint> list, out _);
                return (result, list);
            });

            _protectedPids = state == DriverCallState.Success
                ? new HashSet<uint>(pids)
                : new HashSet<uint>();

            return !previous.SetEquals(_protectedPids);
        }

        private void ApplyFilter()
        {
            uint selectedPid = (ProcessTable.SelectedItem as ProcessInfo)?.ProcessId ?? 0;

            string query = SearchBox.Text.Trim();
            _items = query.Length == 0
                ? new List<ProcessInfo>(_all)
                : _all.Where(process => Matches(process, query)).ToList();

            bool sameLayout = _items.Count == _shownPids.Count;
            if (sameLayout)
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    if (_items[i].ProcessId != _shownPids[i])
                    {
                        sameLayout = false;
                        break;
                    }
                }
            }

            // 进程集合没变化就不重建行：滚动位置、选中状态与已打开的菜单都保持原样
            if (!sameLayout)
            {
                _shownPids = _items.Select(process => process.ProcessId).ToList();
                ProcessTable.SetItems(_items.Select(process => (object)process).ToList());

                if (selectedPid != 0
                    && (ProcessTable.SelectedItem as ProcessInfo)?.ProcessId != selectedPid)
                {
                    ProcessTable.SelectedItem =
                        _items.FirstOrDefault(process => process.ProcessId == selectedPid);
                }
            }

            EmptyText.Visibility = _items.Count == 0 && _all.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private static bool Matches(ProcessInfo process, string query)
        {
            return process.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || process.ProcessId.ToString().Contains(query, StringComparison.Ordinal)
                || process.Publisher.Contains(query, StringComparison.OrdinalIgnoreCase)
                || process.CommandLine.Contains(query, StringComparison.OrdinalIgnoreCase)
                || process.ExecutablePath.Contains(query, StringComparison.OrdinalIgnoreCase);
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ScheduleFilter();

        /// <summary>搜索防抖：连续输入只在停顿后过滤一次。</summary>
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

        private void RefreshButton_Click(object sender, RoutedEventArgs e) => RefreshProcesses();

        // ------------------------------------------------------------------
        // 行内容
        // ------------------------------------------------------------------

        private FrameworkElement CreateCell(object item, string key)
        {
            if (item is not ProcessInfo process)
            {
                return new TextBlock();
            }

            switch (key)
            {
                case "name":
                {
                    var panel = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        VerticalAlignment = VerticalAlignment.Center,
                    };

                    var image = new Image { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
                    image.SetBinding(Image.SourceProperty, new Microsoft.UI.Xaml.Data.Binding
                    {
                        Path = new PropertyPath(nameof(ProcessInfo.Icon)),
                        Mode = Microsoft.UI.Xaml.Data.BindingMode.OneWay,
                        Source = process,
                    });
                    panel.Children.Add(image);
                    panel.Children.Add(CreateBoundText(process, nameof(ProcessInfo.Name)));

                    if (_protectedPids.Contains(process.ProcessId))
                    {
                        var lockIcon = new FontIcon
                        {
                            Glyph = "\uE72E",
                            FontSize = 11,
                            VerticalAlignment = VerticalAlignment.Center,
                            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                                Microsoft.UI.ColorHelper.FromArgb(0xFF, 0xE8, 0xA0, 0x30)),
                        };
                        ToolTipService.SetToolTip(lockIcon, Localization.T("ProcessProtectedBadge"));
                        panel.Children.Add(lockIcon);
                    }

                    ToolTipService.SetToolTip(panel, process.Name);
                    return panel;
                }

                case "pid":
                    return CreateText(process.PidText, rightAligned: true);

                case "cpu":
                    return CreateBoundText(process, nameof(ProcessInfo.CpuText), rightAligned: true);

                case "memory":
                    return CreateBoundText(process, nameof(ProcessInfo.MemoryText), rightAligned: true);

                case "publisher":
                {
                    TextBlock text = CreateBoundText(process, nameof(ProcessInfo.PublisherText));
                    ToolTipService.SetToolTip(text, process.PublisherText);
                    return text;
                }

                case "command":
                {
                    TextBlock text = CreateBoundText(process, nameof(ProcessInfo.CommandLine));
                    text.SetBinding(ToolTipService.ToolTipProperty, new Microsoft.UI.Xaml.Data.Binding
                    {
                        Path = new PropertyPath(nameof(ProcessInfo.CommandLine)),
                        Mode = Microsoft.UI.Xaml.Data.BindingMode.OneWay,
                        Source = process,
                    });
                    return text;
                }

                case "threads":
                    return CreateBoundText(process, nameof(ProcessInfo.ThreadText), rightAligned: true);

                default:
                    return new TextBlock();
            }
        }

        /// <summary>单元格文本绑定到进程属性：每秒刷新详情时原地更新，不重建行。</summary>
        private static TextBlock CreateBoundText(
            ProcessInfo process, string property, bool rightAligned = false)
        {
            var text = new TextBlock
            {
                FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = rightAligned ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            };

            text.SetBinding(TextBlock.TextProperty, new Microsoft.UI.Xaml.Data.Binding
            {
                Path = new PropertyPath(property),
                Mode = Microsoft.UI.Xaml.Data.BindingMode.OneWay,
                Source = process,
            });

            return text;
        }

        private static TextBlock CreateText(string value, bool rightAligned = false)
        {
            return new TextBlock
            {
                Text = value,
                FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = rightAligned ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            };
        }

        private static IComparable? GetSortValue(object item, string key)
        {
            if (item is not ProcessInfo process)
            {
                return null;
            }

            return key switch
            {
                "name" => process.Name,
                "pid" => process.ProcessId,
                "cpu" => process.CpuPercent,
                "memory" => process.WorkingSetBytes,
                "publisher" => process.Publisher,
                "command" => process.CommandLine,
                "threads" => process.ThreadCount,
                _ => null,
            };
        }

        // ------------------------------------------------------------------
        // 图标
        // ------------------------------------------------------------------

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
                // async void 中漏出的异常会让 XAML 直接 fail-fast，全部拦下
                AppLog.Error("加载进程图标失败", ex);
            }
            finally
            {
                _iconsLoading = false;
            }
        }

        /// <summary>后台取图标的像素（纯 Win32），UI 线程再转成图片源（同一路径只加载一次）。</summary>
        private async Task LoadIconsCoreAsync()
        {
            ApplyCachedIcons();

            var pending = new List<string>();
            foreach (object entry in ProcessTable.GetVisibleItems())
            {
                if (entry is not ProcessInfo item)
                {
                    continue;
                }

                string path = item.ExecutablePath;
                if (path.Length == 0 || item.Icon is not null)
                {
                    continue;
                }

                if (_iconCache.ContainsKey(path) || _iconLoading.Contains(path))
                {
                    continue;
                }

                // 失败过的路径允许重试几次，避免一次失败（进程刚启动 / 文件被占用）后永久没有图标
                if (_iconFailures.TryGetValue(path, out int failures) && failures >= IconFailureLimit)
                {
                    continue;
                }

                if (_iconLoading.Add(path))
                {
                    pending.Add(path);
                }
            }

            if (pending.Count == 0)
            {
                return;
            }

            AppLog.Debug($"进程图标：待加载 {pending.Count} 个，首个 {pending[0]}");

            var loaded = new List<(string Path, IconPixels Icon)>();
            try
            {
                loaded = await Task.Run(() =>
                {
                    var results = new List<(string, IconPixels)>(pending.Count);
                    foreach (string path in pending)
                    {
                        IconPixels? pixels = WindowIconLoader.ExtractFileIcon(path);
                        if (pixels is not null)
                        {
                            results.Add((path, pixels));
                        }
                    }

                    return results;
                });
            }
            catch (Exception ex)
            {
                LogIconError(ex);
            }

            AppLog.Debug($"进程图标：取到像素 {loaded.Count}/{pending.Count}");

            int created = 0;
            foreach ((string path, IconPixels pixels) in loaded)
            {
                _iconLoading.Remove(path);

                ImageSource? image = await WindowIconLoader.CreateSourceAsync(pixels);
                if (image is not null)
                {
                    _iconCache[path] = image;
                    _iconFailures.Remove(path);
                    created++;
                }
                else
                {
                    RegisterIconFailure(path);
                }
            }

            // 没有取到图标的（无图标资源 / 读取失败）计数后下轮再试，达到上限不再尝试
            foreach (string path in pending)
            {
                if (_iconLoading.Remove(path) && !_iconCache.ContainsKey(path))
                {
                    RegisterIconFailure(path);
                }
            }

            AppLog.Debug($"进程图标：新建 {created} 个，缓存 {_iconCache.Count} 个，失败 {_iconFailures.Count} 个");

            ApplyCachedIcons();
        }

        private void RegisterIconFailure(string path)
        {
            _iconFailures.TryGetValue(path, out int failures);
            _iconFailures[path] = failures + 1;
        }

        private void LogIconError(Exception exception)
        {
            if (_iconErrorLogged)
            {
                return;
            }

            _iconErrorLogged = true;
            AppLog.Error("加载进程图标失败", exception);
        }

        private void ApplyCachedIcons()
        {
            foreach (ProcessInfo item in _items)
            {
                if (item.Icon is null
                    && item.ExecutablePath.Length > 0
                    && _iconCache.TryGetValue(item.ExecutablePath, out ImageSource? source))
                {
                    item.Icon = source;
                }
            }
        }

        // ------------------------------------------------------------------
        // 右键菜单
        // ------------------------------------------------------------------

        /// <summary>「查看进程所有窗口」：请求父页面切到窗口标签并按进程名过滤。</summary>
        public event Action<string>? ShowProcessWindowsRequested;

        /// <summary>「查看线程」：请求父页面切到线程标签并按 PID 枚举。</summary>
        public event Action<uint>? ShowProcessThreadsRequested;

        /// <summary>「查看进程内存」：请求父页面切到内存标签并列出进程地址空间。</summary>
        public event Action<uint>? ShowProcessMemoryRequested;

        /// <summary>「搜索进程内存」：请求父页面切到内存标签并打开全进程搜索面板。</summary>
        public event Action<uint>? ShowProcessSearchRequested;

        /// <summary>「查看」受保护项：请求父页面切到文件标签并跳转到该路径。</summary>
        public event Action<string>? ViewProtectedPathRequested;

        /// <summary>驱动状态发生变化（例如使用内核功能时顺带加载了驱动）。</summary>
        public event Action? DriverStateChanged;

        private void ShowContextMenu(ProcessInfo process, Windows.Foundation.Point position)
        {
            // 多选：右键菜单只保留操作类，执行时作用于全部选中项
            List<ProcessInfo> selection = ProcessTable.SelectedItems.OfType<ProcessInfo>().ToList();
            if (selection.Count > 1)
            {
                ShowMultiContextMenu(selection, position);
                return;
            }

            var flyout = new MenuFlyout();

            flyout.Items.Add(CreateMenuItem("ProcessMenuKill", "\uE74D",
                () => _ = ConfirmKillAsync(process)));
            flyout.Items.Add(CreateMenuItem("ProcessMenuKillKernel", "\uE9F5",
                () => _ = ConfirmKernelKillAsync(process, ProcessKillMethod.ZwTerminateProcess)));

            var nativeKill = new MenuFlyoutSubItem
            {
                Text = Localization.T("ProcessMenuKillNative"),
                Icon = new FontIcon { Glyph = "\uE950", FontSize = 14 },
            };
            nativeKill.Items.Add(CreateMenuItem("ZwTerminateProcess", null,
                () => _ = ConfirmKernelKillAsync(process, ProcessKillMethod.ZwTerminateProcess)));
            nativeKill.Items.Add(CreateMenuItem("PsTerminateProcess", null,
                () => _ = ConfirmKernelKillAsync(process, ProcessKillMethod.PsTerminateProcess)));
            nativeKill.Items.Add(CreateMenuItem("PspTerminateProcess", null,
                () => _ = ConfirmKernelKillAsync(process, ProcessKillMethod.PspTerminateProcess)));
            flyout.Items.Add(nativeKill);

            var state = new MenuFlyoutSubItem
            {
                Text = Localization.T("ProcessMenuSetState"),
                Icon = new FontIcon { Glyph = "\uE769", FontSize = 14 },
            };
            state.Items.Add(CreateMenuItem("ProcessMenuSuspend", "\uE769", () => SetSuspended(process, true)));
            state.Items.Add(CreateMenuItem("ProcessMenuResume", "\uE768", () => SetSuspended(process, false)));
            state.Items.Add(CreateMenuItem("ProcessMenuFreeze", "\uE9D9",
                () => _ = SetFrozenKernelAsync(process, true)));
            state.Items.Add(CreateMenuItem("ProcessMenuThaw", "\uE945",
                () => _ = SetFrozenKernelAsync(process, false)));
            flyout.Items.Add(state);

            var critical = new MenuFlyoutSubItem
            {
                Text = Localization.T("ProcessMenuCritical"),
                Icon = new FontIcon { Glyph = "\uE72E", FontSize = 14 },
            };
            critical.Items.Add(CreateMenuItem("ProcessMenuCriticalSet", null, () => SetCritical(process, true)));
            critical.Items.Add(CreateMenuItem("ProcessMenuCriticalUnset", null, () => SetCritical(process, false)));
            flyout.Items.Add(critical);

            var protect = new MenuFlyoutSubItem
            {
                Text = Localization.T("ProcessMenuProtect"),
                Icon = new FontIcon { Glyph = "\uEA18", FontSize = 14 },
            };
            protect.Items.Add(CreateMenuItem("ProcessMenuProtectSet", null,
                () => _ = SetProtectedKernelAsync(process, true)));
            protect.Items.Add(CreateMenuItem("ProcessMenuProtectUnset", null,
                () => _ = SetProtectedKernelAsync(process, false)));
            flyout.Items.Add(protect);

            flyout.Items.Add(CreateMenuItem("ProcessMenuHandles", "\uE8B7",
                () => _ = ShowHandlesAsync(process)));
            flyout.Items.Add(CreateMenuItem("ProcessMenuThreads", "\uE8EF",
                () => ShowProcessThreadsRequested?.Invoke(process.ProcessId)));
            flyout.Items.Add(CreateMenuItem("ProcessMenuMemory", "\uE964",
                () => ShowProcessMemoryRequested?.Invoke(process.ProcessId)));
            flyout.Items.Add(CreateMenuItem("ProcessMenuSearch", "\uE721",
                () => ShowProcessSearchRequested?.Invoke(process.ProcessId)));

            flyout.Items.Add(new MenuFlyoutSeparator());
            flyout.Items.Add(CreateMenuItem("ProcessMenuOpenLocation", "\uE838",
                () => OpenLocation(process)));

            flyout.Items.Add(new MenuFlyoutSeparator());
            flyout.Items.Add(CreateMenuItem("ProcessMenuViewWindows", "\uE7C4",
                () => ShowProcessWindowsRequested?.Invoke(process.ProcessId.ToString())));
            flyout.Items.Add(CreateMenuItem("ProcessMenuProperties", "\uE946",
                () => ShowProperties(process, null)));

            flyout.Closed += (_, _) =>
            {
                if (ReferenceEquals(_openMenu, flyout))
                {
                    _openMenu = null;
                    _menuProcessId = 0;
                }
            };

            // 同一时间只保留一个菜单
            _openMenu?.Hide();
            _openMenu = flyout;
            _menuProcessId = process.ProcessId;

            // 锚在列表控件 + 鼠标位置：刷新重建行不会把菜单关掉
            flyout.ShowAt(ProcessTable, position);
        }

        /// <summary>多选时的右键菜单：只保留操作类，且全部作用于选中的进程。</summary>
        private void ShowMultiContextMenu(List<ProcessInfo> targets, Windows.Foundation.Point position)
        {
            var flyout = new MenuFlyout();

            flyout.Items.Add(CreateMenuItem("ProcessMenuKill", "\uE74D",
                () => _ = KillManyAsync(targets, useDriver: false)));
            flyout.Items.Add(CreateMenuItem("ProcessMenuKillKernel", "\uE9F5",
                () => _ = KillManyAsync(targets, useDriver: true)));

            var state = new MenuFlyoutSubItem
            {
                Text = Localization.T("ProcessMenuSetState"),
                Icon = new FontIcon { Glyph = "\uE769", FontSize = 14 },
            };
            state.Items.Add(CreateMenuItem("ProcessMenuSuspend", "\uE769",
                () => _ = SetSuspendedManyAsync(targets, true)));
            state.Items.Add(CreateMenuItem("ProcessMenuResume", "\uE768",
                () => _ = SetSuspendedManyAsync(targets, false)));
            state.Items.Add(CreateMenuItem("ProcessMenuFreeze", "\uE9D9",
                () => _ = SetFrozenManyAsync(targets, true)));
            state.Items.Add(CreateMenuItem("ProcessMenuThaw", "\uE945",
                () => _ = SetFrozenManyAsync(targets, false)));
            flyout.Items.Add(state);

            var critical = new MenuFlyoutSubItem
            {
                Text = Localization.T("ProcessMenuCritical"),
                Icon = new FontIcon { Glyph = "\uE72E", FontSize = 14 },
            };
            critical.Items.Add(CreateMenuItem("ProcessMenuCriticalSet", null,
                () => _ = SetCriticalManyAsync(targets, true)));
            critical.Items.Add(CreateMenuItem("ProcessMenuCriticalUnset", null,
                () => _ = SetCriticalManyAsync(targets, false)));
            flyout.Items.Add(critical);

            var protect = new MenuFlyoutSubItem
            {
                Text = Localization.T("ProcessMenuProtect"),
                Icon = new FontIcon { Glyph = "\uEA18", FontSize = 14 },
            };
            protect.Items.Add(CreateMenuItem("ProcessMenuProtectSet", null,
                () => _ = SetProtectedManyAsync(targets, true)));
            protect.Items.Add(CreateMenuItem("ProcessMenuProtectUnset", null,
                () => _ = SetProtectedManyAsync(targets, false)));
            flyout.Items.Add(protect);

            flyout.Closed += (_, _) =>
            {
                if (ReferenceEquals(_openMenu, flyout))
                {
                    _openMenu = null;
                    _menuProcessId = 0;
                }
            };

            _openMenu?.Hide();
            _openMenu = flyout;

            // 任选一个目标用于「进程消失时关闭菜单」的判断
            _menuProcessId = targets[0].ProcessId;
            flyout.ShowAt(ProcessTable, position);
        }

        /// <summary>目标进程已经消失时关闭菜单（进程还在就保持打开）。</summary>
        private void CloseMenuIfTargetGone()
        {
            if (_openMenu is not null && _menuProcessId != 0 && !_cache.ContainsKey(_menuProcessId))
            {
                CloseContextMenu();
            }
        }

        private void CloseContextMenu()
        {
            _openMenu?.Hide();
            _openMenu = null;
            _menuProcessId = 0;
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

        // ------------------------------------------------------------------
        // 菜单操作
        // ------------------------------------------------------------------

        /// <summary>Delete / Ctrl+Delete：结束选中的进程（Ctrl 使用内核驱动）。</summary>
        private async Task DeleteSelectedAsync(bool useDriver)
        {
            List<ProcessInfo> targets = ProcessTable.SelectedItems.OfType<ProcessInfo>().ToList();
            if (targets.Count == 0)
            {
                return;
            }

            if (!useDriver && targets.Count == 1)
            {
                await ConfirmKillAsync(targets[0]);
                return;
            }

            await KillManyAsync(targets, useDriver);
        }

        /// <summary>结束一批进程：统一确认后逐个执行，最后汇总结果。</summary>
        private async Task KillManyAsync(List<ProcessInfo> targets, bool useDriver)
        {
            if (targets.Count == 0)
            {
                return;
            }

            if (useDriver && !await EnsureKernelReadyAsync())
            {
                return;
            }

            List<ProcessInfo> protectedTargets = GetProtectedProcesses(targets);
            if (protectedTargets.Count > 0)
            {
                if (!await ConfirmProtectedKillAsync(protectedTargets))
                {
                    return;
                }
            }
            else
            {
                ContentDialog dialog = CreateDialog(
                    Localization.T(useDriver ? "ProcessKillForceTitle" : "ProcessKillConfirmTitle"),
                    string.Format(Localization.T("ProcessKillMultiConfirmMessage"), targets.Count),
                    Localization.T("ProcessKillConfirmPrimary"),
                    Localization.T("WindowCancel"));

                if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                {
                    return;
                }
            }

            int success = 0;
            int failed = 0;
            int terminating = 0;

            if (useDriver)
            {
                foreach (ProcessInfo process in targets)
                {
                    (DriverCallState state, int status) = await Task.Run(() =>
                    {
                        DriverCallState callState = DriverClient.TerminateProcess(
                            process.ProcessId, ProcessKillMethod.ZwTerminateProcess, out int result);
                        return (callState, result);
                    });

                    if (state == DriverCallState.Success)
                    {
                        success++;
                    }
                    else if (status == StatusProcessIsTerminating)
                    {
                        terminating++;
                        AppLog.Operation(
                            $"内核结束进程：{process.Name} ({process.ProcessId}) 已在终止中（0xC000010A）");
                    }
                    else
                    {
                        failed++;
                        AppLog.Error($"内核结束进程失败：{process.Name} ({process.ProcessId})，状态 0x{status:X8}");
                    }
                }
            }
            else
            {
                Dictionary<uint, string> names = targets.ToDictionary(
                    process => process.ProcessId, process => process.Name);

                List<(uint ProcessId, bool Success, int Error)> results =
                    await ProcessQueryService.TerminateManyAsync(
                        targets.Select(process => process.ProcessId).ToList());

                foreach ((uint processId, bool ok, int error) in results)
                {
                    if (ok)
                    {
                        success++;
                    }
                    else
                    {
                        failed++;
                        AppLog.Error(
                            $"结束进程失败：{names.GetValueOrDefault(processId)} ({processId})，错误码 {error}");
                    }
                }
            }

            AppLog.Operation(useDriver
                ? $"内核批量结束进程：成功 {success}，失败 {failed}，终止中 {terminating}"
                : $"批量结束进程：成功 {success}，失败 {failed}");
            ToastService.Show(terminating > 0
                ? string.Format(
                    Localization.T("ProcessKillMultiDoneTerminating"),
                    success, failed, terminating)
                : string.Format(Localization.T("ProcessKillMultiDone"), success, failed));
            RefreshProcesses();
        }

        /// <summary>批量暂停 / 恢复选中的进程（后台执行，避免逐个调用时卡住界面）。</summary>
        private async Task SetSuspendedManyAsync(List<ProcessInfo> targets, bool suspended)
        {
            int success = 0;
            int failed = 0;

            Dictionary<uint, string> names = targets.ToDictionary(
                process => process.ProcessId, process => process.Name);

            List<(uint ProcessId, bool Success, int Status)> results =
                await ProcessQueryService.SetSuspendedManyAsync(
                    targets.Select(process => process.ProcessId).ToList(), suspended);

            foreach ((uint processId, bool ok, int status) in results)
            {
                if (ok)
                {
                    success++;
                }
                else
                {
                    failed++;
                    AppLog.Error(
                        $"{(suspended ? "暂停" : "运行")}进程失败：{names.GetValueOrDefault(processId)} ({processId})，状态 0x{status:X8}");
                }
            }

            AppLog.Operation($"批量{(suspended ? "暂停" : "运行")}进程：成功 {success}，失败 {failed}");
            ToastService.Show(string.Format(
                Localization.T(suspended ? "ProcessSuspendMultiDone" : "ProcessResumeMultiDone"),
                success,
                failed));
        }

        /// <summary>批量冻结 / 解冻选中的进程（内核）。</summary>
        private async Task SetFrozenManyAsync(List<ProcessInfo> targets, bool freeze)
        {
            if (!await EnsureKernelReadyAsync())
            {
                return;
            }

            int success = 0;
            int failed = 0;

            foreach (ProcessInfo process in targets)
            {
                (DriverCallState state, int status) = await Task.Run(() =>
                {
                    DriverCallState callState = DriverClient.SetFrozen(process.ProcessId, freeze, out int result);
                    return (callState, result);
                });

                if (state == DriverCallState.Success)
                {
                    success++;
                }
                else
                {
                    failed++;
                    AppLog.Error($"{(freeze ? "冻结" : "解冻")}进程失败：{process.Name} ({process.ProcessId})，状态 0x{status:X8}");
                }
            }

            AppLog.Operation($"批量{(freeze ? "冻结" : "解冻")}进程：成功 {success}，失败 {failed}");
            ToastService.Show(string.Format(
                Localization.T(freeze ? "ProcessFreezeMultiDone" : "ProcessThawMultiDone"),
                success,
                failed));
        }

        /// <summary>批量设置 / 取消关键进程（后台执行）。</summary>
        private async Task SetCriticalManyAsync(List<ProcessInfo> targets, bool critical)
        {
            int success = 0;
            int failed = 0;

            Dictionary<uint, string> names = targets.ToDictionary(
                process => process.ProcessId, process => process.Name);

            List<(uint ProcessId, bool Success, int Status)> results =
                await ProcessQueryService.SetCriticalManyAsync(
                    targets.Select(process => process.ProcessId).ToList(), critical);

            foreach ((uint processId, bool ok, int status) in results)
            {
                if (ok)
                {
                    success++;
                }
                else
                {
                    failed++;
                    AppLog.Error(
                        $"{(critical ? "设置" : "取消")}关键进程失败：{names.GetValueOrDefault(processId)} ({processId})，状态 0x{status:X8}");
                }
            }

            AppLog.Operation($"批量{(critical ? "设置" : "取消")}关键进程：成功 {success}，失败 {failed}");
            ToastService.Show(string.Format(
                Localization.T(critical ? "ProcessCriticalSetMultiDone" : "ProcessCriticalUnsetMultiDone"),
                success,
                failed));
        }

        /// <summary>批量保护 / 取消保护选中的进程（内核 Ob 回调）。</summary>
        private async Task SetProtectedManyAsync(List<ProcessInfo> targets, bool protect)
        {
            if (!await EnsureKernelReadyAsync())
            {
                return;
            }

            int success = 0;
            int failed = 0;

            foreach (ProcessInfo process in targets)
            {
                (DriverCallState state, int status) = await Task.Run(() =>
                {
                    DriverCallState callState = DriverClient.SetProtected(process.ProcessId, protect, out int result);
                    return (callState, result);
                });

                if (state == DriverCallState.Success)
                {
                    success++;
                    if (protect)
                    {
                        _protectedPids.Add(process.ProcessId);
                    }
                    else
                    {
                        _protectedPids.Remove(process.ProcessId);
                    }
                }
                else
                {
                    failed++;
                    AppLog.Error($"{(protect ? "保护" : "取消保护")}进程失败：{process.Name} ({process.ProcessId})，状态 0x{status:X8}");
                }
            }

            if (success > 0)
            {
                ProcessTable.RebuildRows();
            }

            AppLog.Operation($"批量{(protect ? "保护" : "取消保护")}进程：成功 {success}，失败 {failed}");
            ToastService.Show(string.Format(
                Localization.T(protect ? "ProcessProtectMultiDone" : "ProcessUnprotectMultiDone"),
                success,
                failed));
        }


        /// <summary>查询选中进程里真正被驱动保护的那些进程。</summary>
        private static List<ProcessInfo> GetProtectedProcesses(List<ProcessInfo> targets)
        {
            if (DriverClient.QueryProtectedProcesses(out List<uint> protectedIds, out _) !=
                DriverCallState.Success)
            {
                return new List<ProcessInfo>();
            }

            var protectedSet = new HashSet<uint>(protectedIds);
            return targets
                .Where(process => protectedSet.Contains(process.ProcessId))
                .ToList();
        }

        /// <summary>
        /// 受保护进程的结束确认：确认后先取消这些进程的保护，再继续结束。
        /// 返回 true 表示可以继续（未受保护，或已成功取消保护）。
        /// </summary>
        private async Task<bool> ConfirmProtectedKillAsync(List<ProcessInfo> protectedTargets)
        {
            if (protectedTargets.Count == 0)
            {
                return true;
            }

            string list = string.Join(
                Environment.NewLine,
                protectedTargets.Take(8).Select(
                    process => $"• {process.Name} (PID {process.ProcessId})"));
            if (protectedTargets.Count > 8)
            {
                list += Environment.NewLine + "…";
            }

            var panel = new StackPanel { Spacing = 12 };
            panel.Children.Add(new TextBlock
            {
                Text = string.Format(
                    Localization.T("ProcessKillProtectedConfirm"), protectedTargets.Count),
                TextWrapping = TextWrapping.Wrap,
            });
            panel.Children.Add(new TextBlock
            {
                Text = list,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Opacity = 0.75,
            });

            ContentDialog dialog = CreateDialog(
                Localization.T("ProcessKillProtectedTitle"),
                panel,
                Localization.T("ProcessKillProtectedPrimary"),
                Localization.T("WindowCancel"));

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return false;
            }

            foreach (ProcessInfo process in protectedTargets)
            {
                (DriverCallState state, int status) = await Task.Run(() =>
                {
                    DriverCallState callState = DriverClient.SetProtected(
                        process.ProcessId, false, out int result);
                    return (callState, result);
                });

                if (state != DriverCallState.Success)
                {
                    await ShowMessageAsync(string.Format(
                        Localization.T("ProcessKillUnprotectFailed"),
                        Localization.FormatStatus(status)));
                    return false;
                }
            }

            AppLog.Operation($"结束进程前取消保护：{protectedTargets.Count} 个");
            return true;
        }

        private async Task ConfirmKillAsync(ProcessInfo process)
        {
            List<ProcessInfo> protectedTargets =
                GetProtectedProcesses(new List<ProcessInfo> { process });
            if (!await ConfirmProtectedKillAsync(protectedTargets))
            {
                return;
            }

            // 已通过受保护确认框确认时不再重复普通确认
            if (protectedTargets.Count == 0 && !AppSettings.KillConfirmDisabled)
            {
                var dontAsk = new CheckBox { Content = Localization.T("ProcessKillDontAskAgain") };
                var panel = new StackPanel { Spacing = 12 };
                panel.Children.Add(new TextBlock
                {
                    Text = string.Format(
                        Localization.T("ProcessKillConfirmMessage"), process.Name, process.ProcessId),
                    TextWrapping = TextWrapping.Wrap,
                });
                panel.Children.Add(dontAsk);

                ContentDialog dialog = CreateDialog(
                    Localization.T("ProcessKillConfirmTitle"),
                    panel,
                    Localization.T("ProcessKillConfirmPrimary"),
                    Localization.T("WindowCancel"));

                if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                {
                    return;
                }

                if (dontAsk.IsChecked == true)
                {
                    AppSettings.KillConfirmDisabled = true;
                    AppSettings.Save();
                }
            }

            (bool success, int error) = ProcessInfoService.Terminate(process.ProcessId);
            AppLog.Operation(success
                ? $"结束进程：{process.Name} ({process.ProcessId})"
                : $"结束进程失败：{process.Name} ({process.ProcessId})，错误码 {error}");

            if (!success)
            {
                await ShowMessageAsync(string.Format(
                    Localization.T("ProcessKillFailed"), Localization.FormatWin32Error(error)));
            }
            else
            {
                ToastService.Show(string.Format(
                    Localization.T("ProcessKillDone"), process.Name, process.ProcessId));
            }

            RefreshProcesses();
        }

        private void SetSuspended(ProcessInfo process, bool suspended)
        {
            (bool success, int status) = ProcessInfoService.SetSuspended(process.ProcessId, suspended);
            AppLog.Operation(success
                ? $"{(suspended ? "暂停" : "运行")}进程：{process.Name} ({process.ProcessId})"
                : $"{(suspended ? "暂停" : "运行")}进程失败：{process.Name} ({process.ProcessId})，状态 0x{status:X8}");

            if (!success)
            {
                _ = ShowMessageAsync(string.Format(
                    Localization.T(suspended ? "ProcessSuspendFailed" : "ProcessResumeFailed"),
                    Localization.FormatStatus(status)));
            }
            else
            {
                ToastService.Show(string.Format(
                    Localization.T(suspended ? "ProcessSuspendDone" : "ProcessResumeDone"),
                    process.Name,
                    process.ProcessId));
            }
        }

        private void SetCritical(ProcessInfo process, bool critical)
        {
            (bool success, int status) = ProcessInfoService.SetCritical(process.ProcessId, critical);
            AppLog.Operation(success
                ? $"{(critical ? "设置" : "取消")}关键进程：{process.Name} ({process.ProcessId})"
                : $"{(critical ? "设置" : "取消")}关键进程失败：{process.Name} ({process.ProcessId})，状态 0x{status:X8}");

            if (!success)
            {
                _ = ShowMessageAsync(string.Format(
                    Localization.T(critical ? "ProcessCriticalSetFailed" : "ProcessCriticalUnsetFailed"),
                    Localization.FormatStatus(status)));
            }
            else
            {
                ToastService.Show(string.Format(
                    Localization.T(critical ? "ProcessCriticalSetDone" : "ProcessCriticalUnsetDone"),
                    process.Name,
                    process.ProcessId));
            }
        }

        /// <summary>
        /// 使用内核接口结束进程：Win10 以下或驱动未加载时给出提示，
        /// 其余情况先确认再执行。
        /// </summary>
        private async Task ConfirmKernelKillAsync(ProcessInfo process, ProcessKillMethod method)
        {
            if (!await EnsureKernelReadyAsync())
            {
                return;
            }

            List<ProcessInfo> protectedTargets =
                GetProtectedProcesses(new List<ProcessInfo> { process });
            if (protectedTargets.Count > 0)
            {
                if (!await ConfirmProtectedKillAsync(protectedTargets))
                {
                    return;
                }
            }
            else
            {
                ContentDialog dialog = CreateDialog(
                    Localization.T("ProcessKillForceTitle"),
                    string.Format(
                        Localization.T("ProcessKillConfirmMessage"), process.Name, process.ProcessId),
                    Localization.T("ProcessKillConfirmPrimary"),
                    Localization.T("WindowCancel"));

                if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                {
                    return;
                }
            }

            (DriverCallState state, int status) = await Task.Run(() =>
            {
                DriverCallState callState =
                    DriverClient.TerminateProcess(process.ProcessId, method, out int result);
                return (callState, result);
            });

            if (state == DriverCallState.NotLoaded)
            {
                await ShowMessageAsync(Localization.T("KernelDriverNotLoaded"));
                return;
            }

            bool success = state == DriverCallState.Success;
            bool terminating = !success && status == StatusProcessIsTerminating;
            AppLog.Operation(success
                ? $"内核结束进程（{method}）：{process.Name} ({process.ProcessId})"
                : terminating
                    ? $"内核结束进程（{method}）：{process.Name} ({process.ProcessId}) 已在终止中（0xC000010A）"
                    : $"内核结束进程失败（{method}）：{process.Name} ({process.ProcessId})，状态 0x{status:X8}");

            if (terminating)
            {
                // 已在终止流程中：重复结束没有意义，给出原因与后续处理建议
                await ShowMessageAsync(string.Format(
                    Localization.T("ProcessKillTerminating"), process.Name, process.ProcessId));
            }
            else if (!success)
            {
                await ShowMessageAsync(string.Format(
                    Localization.T("ProcessKillFailed"), Localization.FormatStatus(status)));
            }
            else
            {
                ToastService.Show(string.Format(
                    Localization.T("ProcessKillDone"), process.Name, process.ProcessId));
            }

            RefreshProcesses();
        }

        /// <summary>冻结 / 解冻（PsFreezeProcess / PsThawProcess）。</summary>
        private async Task SetFrozenKernelAsync(ProcessInfo process, bool freeze)
        {
            if (!await EnsureKernelReadyAsync())
            {
                return;
            }

            (DriverCallState state, int status) = await Task.Run(() =>
            {
                DriverCallState callState =
                    DriverClient.SetFrozen(process.ProcessId, freeze, out int result);
                return (callState, result);
            });

            if (state == DriverCallState.NotLoaded)
            {
                await ShowMessageAsync(Localization.T("KernelDriverNotLoaded"));
                return;
            }

            bool success = state == DriverCallState.Success;
            AppLog.Operation(success
                ? $"{(freeze ? "冻结" : "解冻")}进程（内核）：{process.Name} ({process.ProcessId})"
                : $"{(freeze ? "冻结" : "解冻")}进程失败（内核）：{process.Name} ({process.ProcessId})，状态 0x{status:X8}");

            if (!success)
            {
                await ShowMessageAsync(string.Format(
                    Localization.T(freeze ? "ProcessFreezeFailed" : "ProcessThawFailed"),
                    Localization.FormatStatus(status)));
            }
            else
            {
                ToastService.Show(string.Format(
                    Localization.T(freeze ? "ProcessFreezeDone" : "ProcessThawDone"),
                    process.Name,
                    process.ProcessId));
            }
        }

        /// <summary>Ob 回调保护 / 取消保护。</summary>
        private async Task SetProtectedKernelAsync(ProcessInfo process, bool protect)
        {
            if (!await EnsureKernelReadyAsync())
            {
                return;
            }

            (DriverCallState state, int status) = await Task.Run(() =>
            {
                DriverCallState callState =
                    DriverClient.SetProtected(process.ProcessId, protect, out int result);
                return (callState, result);
            });

            if (state == DriverCallState.NotLoaded)
            {
                await ShowMessageAsync(Localization.T("KernelDriverNotLoaded"));
                return;
            }

            bool success = state == DriverCallState.Success;
            AppLog.Operation(success
                ? $"{(protect ? "保护" : "取消保护")}进程（Ob）：{process.Name} ({process.ProcessId})"
                : $"{(protect ? "保护" : "取消保护")}进程失败（Ob）：{process.Name} ({process.ProcessId})，状态 0x{status:X8}");

            if (!success)
            {
                await ShowMessageAsync(string.Format(
                    Localization.T(protect ? "ProcessProtectFailed" : "ProcessUnprotectFailed"),
                    Localization.FormatStatus(status)));
            }
            else
            {
                if (protect)
                {
                    _protectedPids.Add(process.ProcessId);
                }
                else
                {
                    _protectedPids.Remove(process.ProcessId);
                }

                ProcessTable.RebuildRows();
                ToastService.Show(string.Format(
                    Localization.T(protect ? "ProcessProtectDone" : "ProcessUnprotectDone"),
                    process.Name,
                    process.ProcessId));
            }
        }

        /// <summary>打开句柄子窗口（内核枚举，只读）。</summary>
        private async Task ShowHandlesAsync(ProcessInfo process)
        {
            if (!await EnsureKernelReadyAsync())
            {
                return;
            }

            try
            {
                var window = new ProcessHandleWindow(process.ProcessId, process.Name);
                window.Closed += (_, _) => _handleWindows.Remove(window);

                _handleWindows.Add(window);
                window.Activate();
                window.BringToForeground();
            }
            catch (Exception ex)
            {
                AppLog.Error("打开进程句柄窗口失败", ex);
            }
        }

        /// <summary>
        /// 内核功能的前置检查：系统版本与驱动状态。
        /// 驱动未加载时询问是否立即加载，用户确认后加载成功才继续。
        /// </summary>
        private async Task<bool> EnsureKernelReadyAsync()
        {
            bool ready = await EnsureKernelReadyAsync(XamlRoot);
            if (ready)
            {
                DriverStateChanged?.Invoke();
            }

            return ready;
        }

        /// <summary>
        /// 内核功能的前置检查（供其他页面复用）：系统版本与驱动状态。
        /// 驱动未加载时询问是否立即加载，用户确认后加载成功才继续。
        /// </summary>
        internal static async Task<bool> EnsureKernelReadyAsync(XamlRoot? xamlRoot)
        {
            if (!DriverClient.IsWindows10OrLater)
            {
                await ShowKernelMessageAsync(xamlRoot, Localization.T("KernelRequiresWindows10"));
                return false;
            }

            if (DriverClient.IsDriverRunning())
            {
                return true;
            }

            ContentDialog prompt = CreateKernelDialog(
                xamlRoot,
                Localization.T("DriverLoadPromptTitle"),
                Localization.T("DriverLoadPromptMessage"),
                Localization.T("DriverLoadPromptPrimary"),
                Localization.T("WindowCancel"));

            if (await prompt.ShowAsync() != ContentDialogResult.Primary)
            {
                return false;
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
                case DriverLoadService.LoadState.AlreadyRunning:
                    break;
                case DriverLoadService.LoadState.Unsupported:
                    await ShowKernelMessageAsync(xamlRoot, Localization.T("KernelRequiresWindows10"));
                    return false;
                case DriverLoadService.LoadState.StaleDriver:
                    AppLog.Error("驱动加载失败：检测到无法动态卸载的旧版驱动仍在运行");
                    await ShowKernelMessageAsync(xamlRoot, Localization.T("DriverStaleMessage"));
                    return false;
                case DriverLoadService.LoadState.NotBuilt:
                    await ShowKernelMessageAsync(xamlRoot, string.Format(
                        Localization.T("DriverLoadMissing"),
                        DriverLoadService.ExpectedDriverPath));
                    return false;
                default:
                    AppLog.Error($"驱动加载失败：Win32 {errorCode} {errorMessage}");

                    // 签名被系统拒绝：提供「自动设置」，避免用户卡在无法加载驱动这一步
                    if (IsDriverSignatureFailure(errorCode))
                    {
                        await OfferSignatureFixAsync(xamlRoot, errorCode, errorMessage);
                        return false;
                    }

                    string content = string.Format(
                        Localization.T("DriverLoadFailed"), errorCode, errorMessage);
                    if (errorCode == 577)
                    {
                        content += "\n\n" + Localization.T("DriverLoadUnsignedHint");
                    }

                    await ShowKernelMessageAsync(xamlRoot, content);
                    return false;
            }

            if (!DriverClient.TryOpenDevice(out int openError))
            {
                AppLog.Error($"驱动已启动，但设备无法打开（Win32 {openError}）");
                await ShowKernelMessageAsync(xamlRoot, string.Format(
                    Localization.T("KernelDeviceUnavailable"), openError));
                return false;
            }

            AppLog.Operation("驱动加载：已启动内核服务 WindowsPowerToolsDriver");

            // 驱动就绪后按设置恢复勒索病毒防护
            RansomwareGuardService.SyncWithSettings();
            return true;
        }

        /// <summary>驱动加载错误码是否属于「签名被系统拒绝」。</summary>
        internal static bool IsDriverSignatureFailure(int errorCode) =>
            errorCode is 577 or 1275;   // ERROR_INVALID_IMAGE_HASH / ERROR_DRIVER_BLOCKED

        /// <summary>
        /// 驱动因签名问题加载失败时提供「自动设置」：
        /// 开启测试签名（testsigning）并关闭完整性检查（nointegritychecks），需重启生效。
        /// </summary>
        internal static async Task OfferSignatureFixAsync(
            XamlRoot? xamlRoot, int errorCode, string errorMessage)
        {
            try
            {
                string content = string.Format(
                        Localization.T("DriverLoadFailed"), errorCode, errorMessage)
                    + "\n\n" + Localization.T("DriverSignatureFixHint");

                ContentDialog offer = CreateKernelDialog(
                    xamlRoot,
                    Localization.T("DriverSignatureFixTitle"),
                    new TextBlock { Text = content, TextWrapping = TextWrapping.Wrap },
                    Localization.T("DriverSignatureFixButton"),
                    Localization.T("Close"));

                if (await offer.ShowAsync() != ContentDialogResult.Primary)
                {
                    return;
                }

                ContentDialog confirm = CreateKernelDialog(
                    xamlRoot,
                    Localization.T("DriverSignatureFixConfirmTitle"),
                    new TextBlock
                    {
                        Text = Localization.T("DriverSignatureFixConfirmText"),
                        TextWrapping = TextWrapping.Wrap,
                    },
                    Localization.T("DriverSignatureFixConfirmPrimary"),
                    Localization.T("WindowCancel"));

                if (await confirm.ShowAsync() != ContentDialogResult.Primary)
                {
                    return;
                }

                List<string> failures = await BcdEditor.ApplyAsync(new[]
                {
                    new BcdChange { Entry = BcdEditor.EntryCurrent, Key = "testsigning", Value = "on" },
                    new BcdChange { Entry = BcdEditor.EntryCurrent, Key = "nointegritychecks", Value = "on" },
                });

                await ShowKernelMessageAsync(
                    xamlRoot,
                    failures.Count == 0
                        ? Localization.T("DriverSignatureFixDone")
                        : string.Format(
                            Localization.T("DriverSignatureFixFailed"),
                            string.Join("\n", failures)));
            }
            catch (Exception ex)
            {
                AppLog.Error("设置测试签名模式失败", ex);
            }
        }

        private static async Task ShowKernelMessageAsync(XamlRoot? xamlRoot, string message)
        {
            try
            {
                ContentDialog dialog = CreateKernelDialog(
                    xamlRoot,
                    Localization.T("ProcessMenuTitle"),
                    message,
                    string.Empty,
                    Localization.T("Close"));

                await dialog.ShowAsync();
            }
            catch (Exception ex)
            {
                AppLog.Error("显示提示失败", ex);
            }
        }

        private static ContentDialog CreateKernelDialog(
            XamlRoot? xamlRoot, string title, object content, string primary, string close)
        {
            return new ContentDialog
            {
                RequestedTheme = AppSettings.Theme,
                XamlRoot = xamlRoot,
                Title = title,
                Content = content,
                PrimaryButtonText = primary,
                CloseButtonText = close,
                DefaultButton = primary.Length > 0 ? ContentDialogButton.Primary : ContentDialogButton.Close,
            };
        }

        private void OpenLocation(ProcessInfo process)
        {
            if (process.ExecutablePath.Length == 0)
            {
                _ = ShowMessageAsync(Localization.T("ProcessNoPath"));
                return;
            }

            if (!ProcessInfoService.OpenFileLocation(process.ExecutablePath))
            {
                _ = ShowMessageAsync(Localization.T("ProcessOpenLocationFailed"));
            }
        }

        private void ShowProperties(ProcessInfo process, PointInt32? position)
        {
            try
            {
                var window = new ProcessDetailWindow(process.ProcessId, position);
                window.Closed += (_, _) =>
                {
                    _detailWindows.Remove(window);
                    RefreshProcesses();
                };

                _detailWindows.Add(window);
                window.Activate();
                window.BringToForeground();
            }
            catch (Exception ex)
            {
                AppLog.Error("打开进程属性失败", ex);
            }
        }

        private async Task ShowMessageAsync(string message, string? title = null)
        {
            try
            {
                ContentDialog dialog = CreateDialog(
                    title ?? Localization.T("ProcessMenuTitle"),
                    message,
                    string.Empty,
                    Localization.T("Close"));

                await dialog.ShowAsync();
            }
            catch (Exception ex)
            {
                AppLog.Error("显示提示失败", ex);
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
    }
}
