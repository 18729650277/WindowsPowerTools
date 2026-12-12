using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WindowsPowerTools.Controls;
using WindowsPowerTools.Services;

namespace WindowsPowerTools.Pages.Programmer
{
    /// <summary>
    /// 进程句柄子窗口：两个标签页分别列出「该进程持有」与「该进程被持有」的句柄，
    /// 数据全部由内核驱动枚举（只读快照）。
    /// </summary>
    public sealed partial class ProcessHandleWindow : Window
    {
        private readonly uint _processId;
        private readonly string _processName;
        private bool _loading;

        // 两个标签页的完整数据，搜索时在其上过滤
        private (DriverCallState State, List<HandleRow> Rows) _held =
            (DriverCallState.Success, new List<HandleRow>());
        private (DriverCallState State, List<HandleRow> Rows) _holding =
            (DriverCallState.Success, new List<HandleRow>());

        public ProcessHandleWindow(uint processId, string processName)
        {
            InitializeComponent();

            _processId = processId;
            _processName = processName;

            HeldTable.CellFactory = CreateCell;
            HeldTable.SortValueSelector = GetSortValue;
            HeldTable.Initialize("processHandlesHeld", new[]
            {
                new ColumnSpec { Key = "type", HeaderKey = "HandleColumnType", DefaultWidth = 130, MinWidth = 80 },
                new ColumnSpec { Key = "access", HeaderKey = "HandleColumnAccess", DefaultWidth = 120, MinWidth = 80 },
                new ColumnSpec { Key = "object", HeaderKey = "HandleColumnObject", DefaultWidth = 520, MinWidth = 160 },
            });
            HeldTable.ItemRightTapped +=
                (_, e) => ShowHandleMenu(HeldTable, e, HeldStatusText);
            HeldTable.DeleteRequested += (_, _) => _ = RevokeSelectedAsync(HeldTable, HeldStatusText);

            HoldingTable.CellFactory = CreateCell;
            HoldingTable.SortValueSelector = GetSortValue;
            HoldingTable.Initialize("processHandlesHolding", new[]
            {
                new ColumnSpec { Key = "pid", HeaderKey = "HandleColumnHolderPid", DefaultWidth = 100, MinWidth = 70 },
                new ColumnSpec { Key = "type", HeaderKey = "HandleColumnType", DefaultWidth = 130, MinWidth = 80 },
                new ColumnSpec { Key = "access", HeaderKey = "HandleColumnAccess", DefaultWidth = 120, MinWidth = 80 },
                new ColumnSpec { Key = "name", HeaderKey = "HandleColumnHolderName", DefaultWidth = 240, MinWidth = 100 },
            });
            HoldingTable.ItemRightTapped +=
                (_, e) => ShowHandleMenu(HoldingTable, e, HoldingStatusText);
            HoldingTable.DeleteRequested += (_, _) => _ = RevokeSelectedAsync(HoldingTable, HoldingStatusText);

            ApplyLanguage();
            ConfigureWindow();
            _ = RefreshAsync();
        }

        private void ApplyLanguage()
        {
            string text = string.Format(
                Localization.T("HandleWindowTitle"), _processName, _processId);

            Title = text;
            HeaderText.Text = text;
            SubtitleText.Text = $"{_processName}  ·  PID {_processId}";
            RefreshText.Text = Localization.T("HandleRefresh");
            SearchBox.PlaceholderText = Localization.T("HandleSearchPlaceholder");

            HeldTab.Header = Localization.T("HandleTabHeld");
            HoldingTab.Header = Localization.T("HandleTabHolding");
            HeldEmptyText.Text = Localization.T("HandleEmpty");
            HoldingEmptyText.Text = Localization.T("HandleEmpty");

            HeldTable.ApplyLanguage();
            HoldingTable.ApplyLanguage();
        }

        private async void RefreshButton_Click(object sender, RoutedEventArgs e)
        {
            await RefreshAsync();
        }

        private async Task RefreshAsync()
        {
            if (_loading)
            {
                return;
            }

            _loading = true;
            RefreshButton.IsEnabled = false;

            try
            {
                // 驱动设备是独占 + 顺序队列，两次查询必须串行
                var held = await Task.Run(() => Query(true));
                var holding = await Task.Run(() => Query(false));

                ApplyResult(HeldTable, HeldStatusText, held);
                ApplyResult(HoldingTable, HoldingStatusText, holding);
            }
            catch (Exception ex)
            {
                AppLog.Error("读取进程句柄失败", ex);
                HeldStatusText.Text = string.Format(
                    Localization.T("HandleLoadFailed"), ex.Message);
                HoldingStatusText.Text = HeldStatusText.Text;
            }
            finally
            {
                _loading = false;
                RefreshButton.IsEnabled = true;
            }
        }

        private (DriverCallState State, List<ProcessHandleEntry> Items, uint Total, int Status) Query(
            bool heldByProcess)
        {
            DriverCallState state = DriverClient.QueryHandles(
                _processId, heldByProcess, out List<ProcessHandleEntry> items,
                out uint total, out int status);
            return (state, items, total, status);
        }

        private void ApplyResult(
            ColumnListView table,
            TextBlock statusText,
            (DriverCallState State, List<ProcessHandleEntry> Items, uint Total, int Status) result)
        {
            var rows = result.Items.Select(entry => new HandleRow(entry)).ToList();

            if (ReferenceEquals(table, HeldTable))
            {
                _held = (result.State, rows);
            }
            else
            {
                _holding = (result.State, rows);
            }

            switch (result.State)
            {
                case DriverCallState.NotLoaded:
                    statusText.Text = Localization.T("KernelDriverNotLoaded");
                    break;
                case DriverCallState.Failed:
                    statusText.Text = string.Format(
                        Localization.T("HandleLoadFailed"),
                        Localization.FormatStatus(result.Status));
                    break;
                default:
                    string text = string.Format(Localization.T("HandleTotalFormat"), result.Total);
                    if (rows.Count < result.Total)
                    {
                        text += string.Format(Localization.T("HandleTruncatedSuffix"), rows.Count);
                    }

                    statusText.Text = text;
                    break;
            }

            ApplyFilters();
        }

        // ------------------------------------------------------------------
        // 搜索：两个标签页共用一个搜索框
        // ------------------------------------------------------------------

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilters();

        private void ApplyFilters()
        {
            ApplyFilter(HeldTable, HeldEmptyText, _held);
            ApplyFilter(HoldingTable, HoldingEmptyText, _holding);
        }

        private void ApplyFilter(
            ColumnListView table,
            TextBlock emptyText,
            (DriverCallState State, List<HandleRow> Rows) data)
        {
            if (data.State != DriverCallState.Success)
            {
                table.SetItems(Array.Empty<object>());
                emptyText.Visibility = Visibility.Collapsed;
                return;
            }

            string query = SearchBox.Text.Trim();
            List<object> items = query.Length == 0
                ? data.Rows.Cast<object>().ToList()
                : data.Rows.Where(row => Matches(row, query)).Cast<object>().ToList();

            table.SetItems(items);
            emptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>匹配类型、对象、进程名、PID 或权限。</summary>
        private static bool Matches(HandleRow row, string query)
        {
            return Contains(row.TypeName)
                || Contains(row.ObjectText)
                || Contains(row.ProcessName)
                || Contains(row.ProcessId.ToString())
                || Contains($"0x{row.GrantedAccess:X8}");

            bool Contains(string value) =>
                value.Length > 0
                && value.Contains(query, StringComparison.OrdinalIgnoreCase);
        }

        private static FrameworkElement CreateCell(object item, string key)
        {
            if (item is not HandleRow row)
            {
                return new TextBlock();
            }

            string text = key switch
            {
                "pid" => row.ProcessId == 0 ? string.Empty : row.ProcessId.ToString(),
                "type" => row.TypeName,
                "access" => $"0x{row.GrantedAccess:X8}",
                "name" => row.ProcessName,
                // 「对象」列：进程显示 "PID, 进程名"，文件显示路径；不可显示的留空
                "object" => row.ObjectText,
                _ => string.Empty,
            };

            var block = new TextBlock
            {
                Text = text,
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };

            if (key is "pid" or "access")
            {
                block.FontFamily = new FontFamily("Consolas");
            }

            if (key is "object" or "name" && text.Length > 0)
            {
                ToolTipService.SetToolTip(block, text);
            }

            return block;
        }

        private static IComparable? GetSortValue(object item, string key)
        {
            if (item is not HandleRow row)
            {
                return null;
            }

            return key switch
            {
                "pid" => row.ProcessId,
                "type" => row.TypeName,
                "access" => row.GrantedAccess,
                "name" => row.ProcessName,
                "object" => row.ObjectText,
                _ => null,
            };
        }

        private sealed class HandleRow
        {
            public HandleRow(ProcessHandleEntry entry)
            {
                ProcessId = entry.ProcessId;
                GrantedAccess = entry.GrantedAccess;
                OwnerProcessId = entry.OwnerProcessId;
                HandleValue = entry.HandleValue;
                ProcessName = entry.ProcessName;
                TypeName = entry.TypeName;
                ObjectText = entry.ObjectText;
            }

            public uint ProcessId { get; }

            public uint GrantedAccess { get; }

            public uint OwnerProcessId { get; }

            public ulong HandleValue { get; }

            public string ProcessName { get; }

            public string TypeName { get; }

            public string ObjectText { get; }
        }

        // ------------------------------------------------------------------
        // 右键菜单：废除句柄
        // ------------------------------------------------------------------

        private void ShowHandleMenu(
            ColumnListView table, ColumnRowEventArgs args, TextBlock statusText)
        {
            if (args.Item is not HandleRow row || row.OwnerProcessId == 0 || row.HandleValue == 0)
            {
                return;
            }

            var revoke = new MenuFlyoutItem
            {
                Text = Localization.T("HandleMenuRevoke"),
                Icon = new FontIcon { Glyph = "\uE711" },
            };
            revoke.Click += async (_, _) => await RevokeHandleAsync(row, statusText);

            var flyout = new MenuFlyout();
            flyout.Items.Add(revoke);
            flyout.ShowAt(table, args.RelativePosition);
        }

        /// <summary>Delete：废除列表中选中的全部句柄。</summary>
        private async Task RevokeSelectedAsync(ColumnListView table, TextBlock statusText)
        {
            List<HandleRow> rows = table.SelectedItems
                .OfType<HandleRow>()
                .Where(row => row.OwnerProcessId != 0 && row.HandleValue != 0)
                .ToList();

            if (rows.Count == 0)
            {
                return;
            }

            statusText.Text = Localization.T("HandleRevoking");

            int success = 0;
            int failed = 0;
            foreach (HandleRow row in rows)
            {
                try
                {
                    DriverCallState state = await Task.Run(() =>
                    {
                        DriverCallState result = DriverClient.CloseHandle(
                            row.OwnerProcessId, row.HandleValue, out int _);
                        return result;
                    });

                    if (state == DriverCallState.Success)
                    {
                        success++;
                    }
                    else
                    {
                        failed++;
                        AppLog.Error($"废除句柄失败：PID {row.OwnerProcessId}，句柄 0x{row.HandleValue:X}，状态 {state}");
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    AppLog.Error($"废除句柄失败：PID {row.OwnerProcessId}，句柄 0x{row.HandleValue:X}", ex);
                }
            }

            if (success > 0)
            {
                await RefreshAsync();
            }

            statusText.Text = string.Format(Localization.T("HandleRevokeMultiDone"), success, failed);
            AppLog.Operation($"批量废除句柄：成功 {success}，失败 {failed}");
        }

        /// <summary>让驱动附加上句柄所属进程并调用 ObCloseHandle 关闭该句柄。</summary>
        private async Task RevokeHandleAsync(HandleRow row, TextBlock statusText)
        {
            statusText.Text = Localization.T("HandleRevoking");

            try
            {
                var result = await Task.Run(() =>
                {
                    DriverCallState state = DriverClient.CloseHandle(
                        row.OwnerProcessId, row.HandleValue, out int status);
                    return (State: state, Status: status);
                });

                if (result.State != DriverCallState.Success)
                {
                    statusText.Text = string.Format(
                        Localization.T("HandleRevokeFailed"),
                        result.State == DriverCallState.NotLoaded
                            ? Localization.T("KernelDriverNotLoaded")
                            : Localization.FormatStatus(result.Status));
                    return;
                }

                await RefreshAsync();
                statusText.Text = Localization.T("HandleRevokeDone");
            }
            catch (Exception ex)
            {
                AppLog.Error("废除句柄失败", ex);
                statusText.Text = string.Format(
                    Localization.T("HandleRevokeFailed"), ex.Message);
            }
        }

        // ------------------------------------------------------------------
        // 窗口外观
        // ------------------------------------------------------------------

        /// <summary>沿用主程序的明暗主题与 WinUI 现代边框，居中显示在主窗口内容区内。</summary>
        private void ConfigureWindow()
        {
            if (Content is FrameworkElement root)
            {
                root.RequestedTheme = AppSettings.Theme;
            }

            ExtendsContentIntoTitleBar = true;
            SetTitleBar(TitleBarArea);

            if (DesktopAcrylicController.IsSupported())
            {
                SystemBackdrop = new DesktopAcrylicBackdrop();
                RootGrid.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            }

            AttachToMainWindow();

            try
            {
                RectInt32 content = App.MainWindow?.GetContentAreaRect() ?? default;

                int width;
                int height;
                int x;
                int y;

                if (content.Width > 0 && content.Height > 0)
                {
                    // 默认宽度 1800（原默认值的两倍），受主窗口内容区宽度限制
                    width = Math.Min(1800, content.Width);
                    // 默认高度为主窗口内容区可容纳的高度，最多 1200（原默认值的两倍）
                    height = Math.Min(1200, content.Height);
                    x = content.X + Math.Max(0, (content.Width - width) / 2);
                    y = content.Y + Math.Max(0, (content.Height - height) / 2);
                }
                else
                {
                    DisplayArea area = DisplayArea.GetFromPoint(
                        new PointInt32(0, 0), DisplayAreaFallback.Primary);
                    RectInt32 work = area.WorkArea;

                    width = Math.Max(480, Math.Min(1800, work.Width - 80));
                    height = Math.Max(320, Math.Min(1200, work.Height - 80));
                    x = work.X + Math.Max(0, (work.Width - width) / 2);
                    y = work.Y + Math.Max(0, (work.Height - height) / 2);
                }

                AppWindow.MoveAndResize(new RectInt32(x, y, width, height));

                if (AppWindow.Presenter is OverlappedPresenter presenter)
                {
                    presenter.IsMaximizable = false;
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("进程句柄窗口定位失败", ex);
            }

            ApplyWindowChrome();
        }

        private void AttachToMainWindow()
        {
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (hwnd == 0 || App.MainWindow is null)
            {
                return;
            }

            nint owner = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            if (owner == 0)
            {
                return;
            }

            if (IntPtr.Size == 8)
            {
                SetWindowLongPtrW(hwnd, GwlpHwndParent, owner);
            }
            else
            {
                SetWindowLongW(hwnd, GwlpHwndParent, (int)owner);
            }
        }

        /// <summary>把窗口提到前台（部分场景下 Activate 不会把窗口带到最前）。</summary>
        internal void BringToForeground()
        {
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (hwnd == 0)
            {
                return;
            }

            try
            {
                AppWindow.Show();
            }
            catch
            {
                // 窗口已经显示时忽略
            }

            if (IsIconic(hwnd))
            {
                ShowWindow(hwnd, SwRestore);
            }

            SetForegroundWindow(hwnd);
        }

        private const int GwlpHwndParent = -8;
        private const int SwRestore = 9;

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern nint SetWindowLongPtrW(nint hwnd, int index, nint value);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
        private static extern int SetWindowLongW(nint hwnd, int index, int value);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(nint hwnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(nint hwnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(nint hwnd, int command);

        private const int DwmwaUseImmersiveDarkMode = 20;
        private const int DwmwaWindowCornerPreference = 33;
        private const int DwmwcpRound = 2;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(
            nint hwnd, int attribute, ref int value, int size);

        private void ApplyWindowChrome()
        {
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (hwnd == 0)
            {
                return;
            }

            int round = DwmwcpRound;
            DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));

            int immersiveDark =
                (Content as FrameworkElement)?.ActualTheme == ElementTheme.Dark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref immersiveDark, sizeof(int));
        }
    }
}
