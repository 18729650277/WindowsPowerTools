using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using WindowsPowerTools.Controls;
using WindowsPowerTools.Services;

namespace WindowsPowerTools.Pages.Programmer
{
    /// <summary>
    /// 「程序员 · 线程」标签页：按 PID 枚举线程，使用与其他标签页相同的列式列表，
    /// 支持排序、右键菜单、多选、框选与 Delete 结束；线程信息包含基础信息、亲和性、
    /// TEB、每个线程独有的栈范围，以及进程全局的用户地址空间范围。
    /// </summary>
    public sealed partial class ThreadExplorerView : UserControl
    {
        private const uint ThreadTerminateAccess = 0x0001;
        private const uint ProcessQueryInformation = 0x0400;
        private const uint ProcessVmRead = 0x0010;

        private readonly List<ThreadRow> _rows = new();

        private uint _processId;

        private bool _busy;

        private MenuFlyout? _openMenu;

        /// <summary>请求父页面切到内存标签并读取指定范围（起始 / 终止，均含）。</summary>
        public event Action<uint, ulong, ulong>? JumpToMemoryRequested;

        public ThreadExplorerView()
        {
            InitializeComponent();

            ThreadTable.CellFactory = CreateCell;
            ThreadTable.SortValueSelector = GetSortValue;
            ThreadTable.ItemDoubleTapped += (_, e) =>
            {
                if (e.Item is ThreadRow row)
                {
                    _ = ShowInfoAsync(row);
                }
            };
            ThreadTable.ItemRightTapped += (_, e) =>
            {
                if (e.Item is ThreadRow row)
                {
                    ShowContextMenu(row, e.RelativePosition);
                }
            };
            ThreadTable.SelectionChanged += (_, _) => UpdateButtons();
            ThreadTable.DeleteRequested += (_, e) => _ = TerminateRowsAsync(SelectedRows(), e.UseDriver);

            ThreadTable.Initialize("thread", new[]
            {
                new ColumnSpec { Key = "tid", HeaderKey = "ThreadColumnId", DefaultWidth = 90, MinWidth = 60 },
                new ColumnSpec { Key = "state", HeaderKey = "ThreadColumnState", DefaultWidth = 100, MinWidth = 70 },
                new ColumnSpec { Key = "wait", HeaderKey = "ThreadColumnWait", DefaultWidth = 150, MinWidth = 90 },
                new ColumnSpec { Key = "priority", HeaderKey = "ThreadColumnPriority", DefaultWidth = 150, MinWidth = 110 },
                new ColumnSpec { Key = "start", HeaderKey = "ThreadColumnStart", DefaultWidth = 180, MinWidth = 140 },
                new ColumnSpec { Key = "affinity", HeaderKey = "ThreadColumnAffinity", DefaultWidth = 140, MinWidth = 100 },
                new ColumnSpec { Key = "protected", HeaderKey = "ThreadColumnProtected", DefaultWidth = 80, MinWidth = 60 },
            });

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            // 页面可能被缓存，重复进入时避免重复订阅
            Localization.LanguageChanged -= ApplyLanguage;
            Localization.LanguageChanged += ApplyLanguage;
            ApplyLanguage();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            Localization.LanguageChanged -= ApplyLanguage;
            _openMenu?.Hide();
            _openMenu = null;
        }

        /// <summary>按当前语言刷新界面文案（行内容按新语言重算）。</summary>
        public void ApplyLanguage()
        {
            PidLabel.Text = Localization.T("ThreadPid");
            EnumerateButton.Content = Localization.T("ThreadEnumerate");
            InfoButton.Content = Localization.T("ThreadInfo");
            TerminateButton.Content = Localization.T("ThreadTerminate");
            KernelTerminateButton.Content = Localization.T("ThreadKernelTerminate");
            EmptyText.Text = Localization.T("ThreadNone");

            foreach (ThreadRow row in _rows)
            {
                row.Refresh();
            }

            ThreadTable.ApplyLanguage();
            UpdateButtons();
        }

        /// <summary>外部（进程页右键「查看线程」）指定 PID 并立即枚举。</summary>
        public void LoadProcess(uint processId)
        {
            _processId = processId;
            PidBox.Text = processId.ToString(CultureInfo.InvariantCulture);
            _ = EnumerateAsync();
        }

        // ------------------------------------------------------------------
        // 枚举与选择
        // ------------------------------------------------------------------

        private async void EnumerateButton_Click(object sender, RoutedEventArgs e)
        {
            await EnumerateAsync();
        }

        private async Task EnumerateAsync()
        {
            if (_busy)
            {
                return;
            }

            if (!TryParsePid(PidBox.Text, out uint processId))
            {
                SetStatus(Localization.T("ThreadPidInvalid"));
                return;
            }

            _busy = true;
            EnumerateButton.IsEnabled = false;
            SetStatus(Localization.T("ThreadEnumerating"));

            try
            {
                (DriverCallState state, List<ThreadEntry> threads, int total, int status) =
                    await Task.Run(() =>
                    {
                        DriverCallState result = DriverClient.EnumerateThreads(
                            processId, out List<ThreadEntry> list, out int count, out int code);
                        return (result, list, count, code);
                    });

                if (state == DriverCallState.NotLoaded)
                {
                    SetStatus(Localization.T("ThreadDriverNotLoaded"));
                    return;
                }

                if (state != DriverCallState.Success)
                {
                    SetStatus(string.Format(
                        Localization.T("ThreadEnumerateFailed"),
                        Localization.FormatStatus(status)));
                    return;
                }

                _processId = processId;
                _rows.Clear();
                foreach (ThreadEntry entry in threads)
                {
                    _rows.Add(new ThreadRow(entry));
                }

                RefreshTable();

                SetStatus(_rows.Count == 0
                    ? Localization.T("ThreadNone")
                    : string.Format(Localization.T("ThreadEnumerateResult"), _rows.Count, total));
            }
            finally
            {
                _busy = false;
                EnumerateButton.IsEnabled = true;
                UpdateButtons();
            }
        }

        /// <summary>把当前行交给列表并同步空状态。</summary>
        private void RefreshTable()
        {
            ThreadTable.SetItems(_rows.Select(row => (object)row).ToList());
            EmptyText.Text = Localization.T("ThreadNone");
            EmptyText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateButtons();
        }

        private List<ThreadRow> SelectedRows() =>
            ThreadTable.SelectedItems.OfType<ThreadRow>().ToList();

        /// <summary>选中变化时更新按钮可用性与「保护 / 取消保护」文案。</summary>
        private void UpdateButtons()
        {
            if (_busy)
            {
                return;
            }

            int count = ThreadTable.SelectedCount;
            bool hasSelection = count > 0;

            InfoButton.IsEnabled = count == 1;
            ProtectButton.IsEnabled = hasSelection;
            TerminateButton.IsEnabled = hasSelection;
            KernelTerminateButton.IsEnabled = hasSelection;

            UpdateProtectButtonText();
        }

        private void UpdateProtectButtonText()
        {
            List<ThreadRow> rows = SelectedRows();
            bool allProtected = rows.Count > 0 && rows.All(row => row.Protected);
            ProtectButton.Content = Localization.T(
                allProtected ? "ThreadUnprotect" : "ThreadProtect");
        }

        private void SetButtonsEnabled(bool enabled)
        {
            EnumerateButton.IsEnabled = enabled;

            if (!enabled)
            {
                InfoButton.IsEnabled = false;
                ProtectButton.IsEnabled = false;
                TerminateButton.IsEnabled = false;
                KernelTerminateButton.IsEnabled = false;
            }
            else
            {
                UpdateButtons();
            }
        }

        // ------------------------------------------------------------------
        // 行内容
        // ------------------------------------------------------------------

        private static FrameworkElement CreateCell(object item, string key)
        {
            if (item is not ThreadRow row)
            {
                return new TextBlock();
            }

            return key switch
            {
                "tid" => CreateText(row, nameof(ThreadRow.IdText), rightAligned: true),
                "state" => CreateText(row, nameof(ThreadRow.StateText)),
                "wait" => CreateText(row, nameof(ThreadRow.WaitText)),
                "priority" => CreateText(row, nameof(ThreadRow.PriorityText), rightAligned: true),
                "start" => CreateText(row, nameof(ThreadRow.StartText), mono: true),
                "affinity" => CreateText(row, nameof(ThreadRow.AffinityText), mono: true),
                "protected" => CreateText(row, nameof(ThreadRow.ProtectedText)),
                _ => new TextBlock(),
            };
        }

        private static TextBlock CreateText(
            ThreadRow row, string property, bool rightAligned = false, bool mono = false)
        {
            var text = new TextBlock
            {
                FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = rightAligned ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            };

            if (mono)
            {
                text.FontFamily = new FontFamily("Consolas");
            }

            text.SetBinding(TextBlock.TextProperty, new Binding
            {
                Path = new PropertyPath(property),
                Mode = BindingMode.OneWay,
                Source = row,
            });

            return text;
        }

        private static IComparable? GetSortValue(object item, string key)
        {
            if (item is not ThreadRow row)
            {
                return null;
            }

            return key switch
            {
                "tid" => row.Entry.ThreadId,
                "state" => row.StateText,
                "wait" => row.WaitText,
                "priority" => row.Entry.Priority,
                "start" => row.Entry.StartAddress,
                "affinity" => row.Entry.AffinityMask,
                "protected" => row.Protected ? 1 : 0,
                _ => null,
            };
        }

        // ------------------------------------------------------------------
        // 右键菜单
        // ------------------------------------------------------------------

        private void ShowContextMenu(ThreadRow row, Windows.Foundation.Point position)
        {
            List<ThreadRow> selection = SelectedRows();
            if (selection.Count == 0)
            {
                selection.Add(row);
            }

            var flyout = new MenuFlyout();

            MenuFlyoutItem info = CreateMenuItem("ThreadMenuInfo", "\uE946",
                () => _ = ShowInfoAsync(row));
            info.IsEnabled = selection.Count == 1;
            flyout.Items.Add(info);

            MenuFlyoutItem jump = CreateMenuItem("ThreadMenuJumpMemory", "\uE964",
                () => _ = JumpToMemoryAsync(row.Entry));
            jump.IsEnabled = selection.Count == 1;
            flyout.Items.Add(jump);

            flyout.Items.Add(new MenuFlyoutSeparator());
            flyout.Items.Add(CreateMenuItem("ThreadMenuProtect", "\uE72E",
                () => _ = SetProtectionAsync(selection, true)));
            flyout.Items.Add(CreateMenuItem("ThreadMenuUnprotect", "\uEA18",
                () => _ = SetProtectionAsync(selection, false)));

            flyout.Items.Add(new MenuFlyoutSeparator());
            flyout.Items.Add(CreateMenuItem("ThreadMenuTerminate", "\uE74D",
                () => _ = TerminateRowsAsync(selection, useKernel: false)));
            flyout.Items.Add(CreateMenuItem("ThreadMenuKernelTerminate", "\uE9F5",
                () => _ = TerminateRowsAsync(selection, useKernel: true)));

            flyout.Closed += (_, _) =>
            {
                if (ReferenceEquals(_openMenu, flyout))
                {
                    _openMenu = null;
                }
            };

            _openMenu?.Hide();
            _openMenu = flyout;
            flyout.ShowAt(ThreadTable, position);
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
        // 查看信息（含每个线程独有的栈范围）
        // ------------------------------------------------------------------

        private async void InfoButton_Click(object sender, RoutedEventArgs e)
        {
            if (ThreadTable.SelectedItem is ThreadRow row)
            {
                await ShowInfoAsync(row);
            }
        }

        private async Task ShowInfoAsync(ThreadRow row)
        {
            ThreadEntry entry = row.Entry;

            (ulong stackLimit, ulong stackBase) = await Task.Run(
                () => TryGetThreadStack(_processId, entry.TebBaseAddress));
            bool hasStack = stackBase > stackLimit && stackLimit >= 0x10000;

            var panel = new StackPanel { Spacing = 8 };
            AddInfoRow(panel, "ThreadInfoId", entry.ThreadId.ToString(CultureInfo.InvariantCulture));
            AddInfoRow(panel, "ThreadInfoProcess", _processId.ToString(CultureInfo.InvariantCulture));
            AddInfoRow(panel, "ThreadInfoState", ThreadText.StateName(entry.State));
            AddInfoRow(panel, "ThreadInfoWait",
                entry.State == 5 ? ThreadText.WaitReasonName(entry.WaitReason) : "-");
            AddInfoRow(panel, "ThreadInfoPriority", $"{entry.Priority} / {entry.BasePriority}");
            AddInfoRow(panel, "ThreadInfoExec", ThreadText.ExecName(entry));
            AddInfoRow(panel, "ThreadInfoStart", $"0x{entry.StartAddress:X16}");
            AddInfoRow(panel, "ThreadInfoAffinity", $"0x{entry.AffinityMask:X}");
            AddInfoRow(panel, "ThreadInfoTeb", $"0x{entry.TebBaseAddress:X16}");
            AddInfoRow(panel, "ThreadInfoStackStart",
                hasStack ? $"0x{stackLimit:X16}" : "—");
            AddInfoRow(panel, "ThreadInfoStackEnd",
                hasStack ? $"0x{stackBase:X16}" : "—");
            AddInfoRow(panel, "ThreadInfoMemoryStart", $"0x{entry.MemoryStart:X16}");
            AddInfoRow(panel, "ThreadInfoMemoryEnd", $"0x{entry.MemoryEnd:X16}");
            AddInfoRow(panel, "ThreadInfoProtected",
                Localization.T(row.Protected ? "ThreadYes" : "ThreadNo"));

            var dialog = new ContentDialog
            {
                Title = string.Format(Localization.T("ThreadInfoTitle"), entry.ThreadId),
                Content = new ScrollViewer
                {
                    Content = panel,
                    MaxHeight = 460,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                },
                PrimaryButtonText = Localization.T("ThreadJumpMemory"),
                CloseButtonText = Localization.T("Close"),
                DefaultButton = ContentDialogButton.Close,
                RequestedTheme = AppSettings.Theme,
                XamlRoot = XamlRoot,
            };

            ContentDialogResult result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary)
            {
                (ulong start, ulong end) = ComputeJumpRange(entry, stackLimit, stackBase);
                JumpToMemoryRequested?.Invoke(_processId, start, end);
            }
        }

        private static void AddInfoRow(StackPanel panel, string labelKey, string value)
        {
            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var label = new TextBlock
            {
                Text = Localization.T(labelKey),
                VerticalAlignment = VerticalAlignment.Top,
                Opacity = 0.7,
            };

            var text = new TextBlock
            {
                Text = value,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                FontFamily = new FontFamily("Consolas"),
            };

            Grid.SetColumn(text, 1);
            grid.Children.Add(label);
            grid.Children.Add(text);
            panel.Children.Add(grid);
        }

        private async Task JumpToMemoryAsync(ThreadEntry entry)
        {
            (ulong limit, ulong based) = await Task.Run(
                () => TryGetThreadStack(_processId, entry.TebBaseAddress));
            (ulong start, ulong end) = ComputeJumpRange(entry, limit, based);
            JumpToMemoryRequested?.Invoke(_processId, start, end);
        }

        /// <summary>优先打开线程栈；读不到栈时退回进程用户地址空间开头。</summary>
        private static (ulong Start, ulong End) ComputeJumpRange(
            ThreadEntry entry, ulong stackLimit, ulong stackBase)
        {
            if (stackBase > stackLimit && stackLimit >= 0x10000)
            {
                ulong end = stackLimit + 0xFFFF;
                if (end < stackLimit || end >= stackBase)
                {
                    end = stackBase - 1;
                }

                return (stackLimit, end);
            }

            ulong start = entry.MemoryStart;
            ulong processEnd = entry.MemoryEnd;
            if (processEnd < start)
            {
                processEnd = start;
            }

            ulong viewEnd = start + 0xFF;
            if (viewEnd < start || viewEnd > processEnd)
            {
                viewEnd = processEnd;
            }

            return (start, viewEnd);
        }

        /// <summary>从 TEB 读取线程栈的 StackBase / StackLimit（NT_TIB 偏移 0x08 / 0x10）。</summary>
        private static (ulong StackLimit, ulong StackBase) TryGetThreadStack(
            uint processId, ulong teb)
        {
            if (teb < 0x10000)
            {
                return (0, 0);
            }

            nint process = OpenProcess(
                ProcessQueryInformation | ProcessVmRead, false, processId);
            if (process == 0)
            {
                return (0, 0);
            }

            try
            {
                if (!ReadProcessMemory(
                        process, (nint)(long)(teb + 0x08), out ulong stackBase, 8, out _))
                {
                    return (0, 0);
                }

                if (!ReadProcessMemory(
                        process, (nint)(long)(teb + 0x10), out ulong stackLimit, 8, out _))
                {
                    return (0, 0);
                }

                // 合法性检查：栈限制低于栈基址，且大小不超过 64 MB
                if (stackLimit < 0x10000 || stackBase <= stackLimit
                    || stackBase - stackLimit > 0x4000000)
                {
                    return (0, 0);
                }

                return (stackLimit, stackBase);
            }
            finally
            {
                CloseHandle(process);
            }
        }

        // ------------------------------------------------------------------
        // 普通结束 / 内核结束
        // ------------------------------------------------------------------

        private void TerminateButton_Click(object sender, RoutedEventArgs e)
        {
            _ = TerminateRowsAsync(SelectedRows(), useKernel: false);
        }

        private void KernelTerminateButton_Click(object sender, RoutedEventArgs e)
        {
            _ = TerminateRowsAsync(SelectedRows(), useKernel: true);
        }

        private async Task TerminateRowsAsync(List<ThreadRow> rows, bool useKernel)
        {
            if (_busy || rows.Count == 0)
            {
                return;
            }

            string message = rows.Count == 1
                ? string.Format(
                    Localization.T("ThreadTerminateConfirmMessage"),
                    rows[0].Entry.ThreadId,
                    _processId)
                : string.Format(Localization.T("ThreadTerminateManyMessage"), rows.Count);

            var confirm = new ContentDialog
            {
                Title = Localization.T("ThreadTerminateConfirmTitle"),
                Content = new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = Localization.T("ThreadTerminateConfirmPrimary"),
                CloseButtonText = Localization.T("WindowCancel"),
                DefaultButton = ContentDialogButton.Close,
                RequestedTheme = AppSettings.Theme,
                XamlRoot = XamlRoot,
            };

            if (await confirm.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            _busy = true;
            SetButtonsEnabled(false);

            try
            {
                var ended = new List<uint>();
                int failed = 0;
                int lastStatus = 0;
                bool driverMissing = false;

                foreach (ThreadRow row in rows)
                {
                    bool wasProtected = false;

                    if (useKernel)
                    {
                        // 先由驱动解除本驱动对该线程的保护，再由用户态结束
                        (DriverCallState state, bool before, int status) = await Task.Run(() =>
                        {
                            DriverCallState result = DriverClient.PrepareThreadTerminate(
                                _processId, row.Entry.ThreadId, out bool protectedBefore, out int code);
                            return (result, protectedBefore, code);
                        });

                        if (state == DriverCallState.NotLoaded)
                        {
                            driverMissing = true;
                            break;
                        }

                        if (state != DriverCallState.Success)
                        {
                            failed++;
                            lastStatus = status;
                            continue;
                        }

                        wasProtected = before;
                    }

                    (bool terminated, int error) = await Task.Run(
                        () => TerminateNative(row.Entry.ThreadId));

                    if (!terminated && useKernel && wasProtected)
                    {
                        // 结束失败时恢复原来的保护状态
                        await Task.Run(() =>
                            DriverClient.SetThreadProtected(_processId, row.Entry.ThreadId, true, out _));
                    }

                    if (terminated)
                    {
                        ended.Add(row.Entry.ThreadId);
                    }
                    else
                    {
                        failed++;
                        lastStatus = error;
                    }
                }

                if (ended.Count > 0)
                {
                    _rows.RemoveAll(row => ended.Contains(row.Entry.ThreadId));
                    RefreshTable();
                }

                UpdateButtons();

                if (driverMissing)
                {
                    SetStatus(Localization.T("ThreadDriverNotLoaded"));
                    return;
                }

                if (rows.Count == 1)
                {
                    SetStatus(ended.Count == 1
                        ? string.Format(
                            Localization.T(useKernel
                                ? "ThreadKernelTerminateDone"
                                : "ThreadTerminateDone"),
                            rows[0].Entry.ThreadId)
                        : string.Format(
                            Localization.T("ThreadTerminateFailed"),
                            Localization.FormatStatus(lastStatus)));
                    return;
                }

                SetStatus(failed == 0
                    ? string.Format(
                        Localization.T(useKernel
                            ? "ThreadKernelTerminateManyDone"
                            : "ThreadTerminateManyDone"),
                        ended.Count)
                    : string.Format(
                        Localization.T(useKernel
                            ? "ThreadKernelTerminateManyFailed"
                            : "ThreadTerminateManyFailed"),
                        ended.Count,
                        failed,
                        Localization.FormatStatus(lastStatus)));
            }
            finally
            {
                _busy = false;
                SetButtonsEnabled(true);
            }
        }

        /// <summary>用户态结束线程；成功返回 true，失败返回 Win32 错误码。</summary>
        private static (bool Terminated, int Error) TerminateNative(uint threadId)
        {
            nint handle = OpenThread(ThreadTerminateAccess, false, threadId);
            if (handle == 0)
            {
                return (false, Marshal.GetLastWin32Error());
            }

            try
            {
                if (!TerminateThread(handle, 0))
                {
                    return (false, Marshal.GetLastWin32Error());
                }

                return (true, 0);
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        // ------------------------------------------------------------------
        // 保护 / 取消保护
        // ------------------------------------------------------------------

        private void ProtectButton_Click(object sender, RoutedEventArgs e)
        {
            List<ThreadRow> rows = SelectedRows();
            if (rows.Count == 0)
            {
                return;
            }

            bool protect = !rows.All(row => row.Protected);
            _ = SetProtectionAsync(rows, protect);
        }

        private async Task SetProtectionAsync(List<ThreadRow> rows, bool protect)
        {
            if (_busy || rows.Count == 0)
            {
                return;
            }

            _busy = true;
            SetButtonsEnabled(false);

            try
            {
                (DriverCallState state, List<uint> applied, int failed, int lastStatus) =
                    await Task.Run(() =>
                    {
                        var appliedIds = new List<uint>();
                        int failures = 0;
                        int lastCode = 0;
                        DriverCallState result = DriverCallState.Success;

                        foreach (ThreadRow row in rows)
                        {
                            result = DriverClient.SetThreadProtected(
                                _processId, row.Entry.ThreadId, protect, out int status);

                            if (result == DriverCallState.Success)
                            {
                                appliedIds.Add(row.Entry.ThreadId);
                            }
                            else
                            {
                                failures++;
                                lastCode = status;

                                if (result == DriverCallState.NotLoaded)
                                {
                                    break;
                                }
                            }
                        }

                        return (result, appliedIds, failures, lastCode);
                    });

                if (state == DriverCallState.NotLoaded && applied.Count == 0)
                {
                    SetStatus(Localization.T("ThreadDriverNotLoaded"));
                    return;
                }

                if (applied.Count > 0)
                {
                    foreach (ThreadRow row in rows)
                    {
                        if (applied.Contains(row.Entry.ThreadId))
                        {
                            row.Protected = protect;
                            row.Refresh();
                        }
                    }

                    ThreadTable.RebuildRows();
                }

                if (rows.Count == 1)
                {
                    SetStatus(failed == 0
                        ? string.Format(
                            Localization.T(protect ? "ThreadProtectDone" : "ThreadUnprotectDone"),
                            rows[0].Entry.ThreadId)
                        : string.Format(
                            Localization.T("ThreadProtectFailed"),
                            Localization.FormatStatus(lastStatus)));
                }
                else
                {
                    SetStatus(failed == 0
                        ? string.Format(
                            Localization.T(protect
                                ? "ThreadProtectManyDone"
                                : "ThreadUnprotectManyDone"),
                            applied.Count)
                        : string.Format(
                            Localization.T("ThreadProtectManyFailed"),
                            applied.Count,
                            failed,
                            Localization.FormatStatus(lastStatus)));
                }
            }
            finally
            {
                _busy = false;
                SetButtonsEnabled(true);
            }
        }

        private void SetStatus(string text)
        {
            StatusText.Text = text;
        }

        private static bool TryParsePid(string? text, out uint processId) =>
            uint.TryParse(
                text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out processId)
            && processId != 0;

        // ------------------------------------------------------------------
        // Win32
        // ------------------------------------------------------------------

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint OpenThread(uint desiredAccess, bool inheritHandle, uint threadId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateThread(nint threadHandle, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint OpenProcess(
            uint desiredAccess, bool inheritHandle, uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(
            nint process, nint baseAddress, out ulong buffer, nint size, out nint bytesRead);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(nint handle);

        // ------------------------------------------------------------------
        // 行数据
        // ------------------------------------------------------------------

        /// <summary>列表一行：状态 / 等待原因 / 保护标记都随语言切换重新计算。</summary>
        private sealed class ThreadRow : INotifyPropertyChanged
        {
            public ThreadRow(ThreadEntry entry)
            {
                Entry = entry;
                Protected = entry.Protected;
            }

            public event PropertyChangedEventHandler? PropertyChanged;

            public ThreadEntry Entry { get; }

            public bool Protected { get; set; }

            public string IdText => Entry.ThreadId.ToString(CultureInfo.InvariantCulture);

            public string StateText => ThreadText.StateName(Entry.State);

            public string WaitText =>
                Entry.State == 5 ? ThreadText.WaitReasonName(Entry.WaitReason) : "-";

            public string PriorityText => $"{Entry.Priority} / {Entry.BasePriority}";

            public string StartText => $"0x{Entry.StartAddress:X16}";

            public string AffinityText => $"0x{Entry.AffinityMask:X}";

            public string ProtectedText => Localization.T(Protected ? "ThreadYes" : "ThreadNo");

            public void Refresh()
            {
                Raise(nameof(StateText));
                Raise(nameof(WaitText));
                Raise(nameof(PriorityText));
                Raise(nameof(StartText));
                Raise(nameof(AffinityText));
                Raise(nameof(ProtectedText));
            }

            private void Raise([CallerMemberName] string? name = null) =>
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        /// <summary>线程状态 / 等待原因 / 执行状态的本地化文本。</summary>
        private static class ThreadText
        {
            public static string StateName(uint state) => state <= 8
                ? Localization.T($"ThreadState{state}")
                : $"{Localization.T("ThreadStateUnknown")} ({state})";

            public static string WaitReasonName(uint reason) => reason <= 35
                ? Localization.T($"ThreadWait{reason}")
                : $"{Localization.T("ThreadWaitUnknown")} ({reason})";

            public static string ExecName(ThreadEntry entry)
            {
                if (entry.State == 2)
                {
                    return Localization.T("ThreadInfoExecRunning");
                }

                if (entry.State == 5)
                {
                    return string.Format(
                        Localization.T("ThreadInfoExecWaiting"), WaitReasonName(entry.WaitReason));
                }

                return StateName(entry.State);
            }
        }
    }
}
