using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Iced.Intel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using WindowsPowerTools.Services;
using WindowsPowerTools.Services.Programmer;

namespace WindowsPowerTools.Pages.Programmer
{
    /// <summary>
    /// 内存浏览：以列表形式按行显示进程内存（地址 / 十六进制 / 文本 / 反汇编）。
    /// 列表按已提交内存区域构建行索引，行内容在滚动到可见时才通过驱动读取，因此可以浏览整个进程内存；
    /// 每行地址是超链接，点击跳转到该地址，Ctrl+Alt+Z 撤销跳转。
    /// 支持切换每行字节数、拖动列宽、拖动框选整列内容后 Ctrl+C 复制，以及解锁后双击十六进制单元格写回内存。
    /// 不可读的字节由驱动填 0，界面不会访问非法地址。
    /// </summary>
    public sealed partial class MemoryView : UserControl
    {
        private const int DefaultRowLength = 16;
        private const int RowHeight = 22;
        private const int JumpHistoryLimit = 64;
        private const int MaxCopyRows = 2000;
        private const int PrefetchRows = 512;
        private const uint WmSysChar = 0x0106;
        private const nuint SysCharSubclassId = 0x4D45;

        private uint _processId;
        private bool _busy;
        private bool _initialized;

        // 每行显示字节数：16 / 32 / 64
        private int _rowLength = DefaultRowLength;

        // 行来源：已提交区域 + 后台按页读取的页缓存
        private List<MemoryRegion> _regions = new();
        private List<MemorySegment> _segments = new();
        private MemoryRowSource? _source;
        private MemoryPageReader _pages = new(0);

        // 预读状态：滚动时在后台补页，避免 UI 线程直接等驱动读取
        private bool _prefetching;
        private ulong _prefetchAnchor;

        // 列宽（表头与行共用，行通过绑定获取）
        private readonly ColumnLayout _layout = new();

        // 列框选：拖动超过阈值后只框选起始那一列（单击不选中整列）
        private bool _columnPending;
        private bool _columnSelecting;
        private int _columnIndex = -1;
        private int _columnAnchorRow = -1;
        private Windows.Foundation.Point _pressPoint;

        // 数值（字节）选择：start / end 为选中字节的地址（含端点）
        private bool _byteSelecting;
        private bool _hasByteSelection;
        private ulong _byteDragAnchor;
        private ulong _byteSelectStart;
        private ulong _byteSelectEnd;

        // 直接输入编辑：address → 待写入的字节值
        private readonly Dictionary<ulong, byte> _editBytes = new();
        private bool _editing;
        private ulong _editAddress;
        private int _editNibble = -1;

        // Alt+字符提示音修复：宿主窗口子类化
        private SubclassProc? _sysCharProc;
        private readonly List<nint> _sysCharWindows = new();

        // 跳转：记录跳转前的顶部地址，Ctrl+Alt+Z 回退
        private readonly List<ulong> _jumpHistory = new();
        private ulong _currentAnchor;
        private ScrollViewer? _tableScrollViewer;

        // 「解锁写」在本次运行期间一直保持，直到用户手动关闭（页面重建 / 切换标签都不重置）
        private static bool _writeUnlocked;

        // 全进程内存搜索
        private uint _searchProcessId;
        private bool _searching;
        private int _searchGeneration;
        private CancellationTokenSource? _searchCts;
        private List<SearchResultRow> _searchRows = new();

        /// <summary>
        /// 上次搜索因条数 / 扫描量上限中断时的续搜信息；
        /// 状态栏出现「全部搜索」超链接时非空，点击后据此从断点继续（不限上限）。
        /// </summary>
        private (byte[] Pattern, bool[] Wildcard, int RegionIndex, ulong Address, ulong Scanned,
            HashSet<ulong> Known)? _searchContinue;

        public MemoryView()
        {
            InitializeComponent();

            _initialized = true;
            ResetColumnWidths(_rowLength);
            HookTableInput();

            // 恢复本次运行中已经解锁的写状态
            WriteUnlockToggle.IsChecked = _writeUnlocked;

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;

            // 焦点在任意子控件时也能收到快捷键
            AddHandler(KeyDownEvent, new KeyEventHandler(OnRootKeyDown), true);
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            Localization.LanguageChanged -= ApplyLanguage;
            Localization.LanguageChanged += ApplyLanguage;
            ApplyLanguage();

            MemoryTable.Loaded -= OnMemoryTableLoaded;
            MemoryTable.Loaded += OnMemoryTableLoaded;
            HookTableScroll();
            HookAltCharBeepFix();
        }

        private void OnMemoryTableLoaded(object sender, RoutedEventArgs e)
        {
            HookTableScroll();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            Localization.LanguageChanged -= ApplyLanguage;
            UnhookAltCharBeepFix();
        }

        // ------------------------------------------------------------------
        // Alt+字符提示音修复
        // ------------------------------------------------------------------

        /// <summary>
        /// Alt+字符用于输入 ASCII，但 WinUI 会把未匹配的 Alt+字母当成无效菜单快捷键并响铃。
        /// 这里对宿主窗口做消息子类化，丢弃已经处理过的系统字符消息（WM_SYSCHAR），
        /// 输入逻辑本身不受影响，也不会再发出提示音。
        /// </summary>
        private void HookAltCharBeepFix()
        {
            if (_sysCharProc is not null)
            {
                return;
            }

            nint hwnd = GetHostWindow();
            if (hwnd == 0)
            {
                return;
            }

            _sysCharProc = SuppressAltCharBeep;
            _sysCharWindows.Clear();
            SubclassSysChar(hwnd);

            // 键盘消息实际落在 XAML 内容岛（子窗口）上，逐个挂上
            EnumChildWindows(hwnd, (child, _) =>
            {
                SubclassSysChar(child);
                return true;
            }, 0);
        }

        private void SubclassSysChar(nint hwnd)
        {
            if (hwnd == 0 || _sysCharProc is null)
            {
                return;
            }

            SetWindowSubclass(hwnd, _sysCharProc, SysCharSubclassId, 0);
            _sysCharWindows.Add(hwnd);
        }

        private void UnhookAltCharBeepFix()
        {
            if (_sysCharProc is null)
            {
                return;
            }

            foreach (nint hwnd in _sysCharWindows)
            {
                RemoveWindowSubclass(hwnd, _sysCharProc, SysCharSubclassId);
            }

            _sysCharWindows.Clear();
            _sysCharProc = null;
        }

        /// <summary>取当前页面所在窗口的句柄（优先用 XamlRoot，取不到时退回主窗口）。</summary>
        private nint GetHostWindow()
        {
            try
            {
                if (XamlRoot?.ContentIslandEnvironment?.AppWindowId is { } windowId)
                {
                    return Microsoft.UI.Win32Interop.GetWindowFromWindowId(windowId);
                }
            }
            catch
            {
                // 内容岛环境不可用时退回主窗口
            }

            return App.MainWindow is { } window
                ? WinRT.Interop.WindowNative.GetWindowHandle(window)
                : 0;
        }

        private nint SuppressAltCharBeep(
            nint hwnd, uint message, nint wParam, nint lParam, nuint id, nuint data)
        {
            // 字符消息到达时 Alt+字符的输入已经完成，直接吞掉即可消除响铃
            if (message == WmSysChar && ShouldSuppressAltChar((int)wParam))
            {
                return 0;
            }

            return DefSubclassProc(hwnd, message, wParam, lParam);
        }

        /// <summary>只吞掉可打印 ASCII 的 Alt 组合，F4 等系统快捷键不受影响。</summary>
        private bool ShouldSuppressAltChar(int character)
        {
            if (character is < 0x20 or > 0x7E)
            {
                return false;
            }

            return _hasByteSelection
                && SearchOverlay.Visibility != Visibility.Visible
                && !IsTextInputFocused();
        }

        private delegate nint SubclassProc(
            nint hwnd, uint message, nint wParam, nint lParam, nuint idSubclass, nuint refData);

        private delegate bool EnumChildProc(nint hwnd, nint lParam);

        [DllImport("comctl32.dll", SetLastError = true)]
        private static extern bool SetWindowSubclass(
            nint hwnd, SubclassProc callback, nuint id, nuint refData);

        [DllImport("comctl32.dll", SetLastError = true)]
        private static extern bool RemoveWindowSubclass(
            nint hwnd, SubclassProc callback, nuint id);

        [DllImport("comctl32.dll")]
        private static extern nint DefSubclassProc(
            nint hwnd, uint message, nint wParam, nint lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(
            nint parent, EnumChildProc callback, nint lParam);

        /// <summary>按当前语言刷新界面文案。</summary>
        public void ApplyLanguage()
        {
            StartLabel.Text = Localization.T("MemoryStartAddress");
            EndLabel.Text = Localization.T("MemoryEndAddress");
            ReadButton.Content = Localization.T("MemoryRead");
            PidBox.PlaceholderText = Localization.T("MemoryPidPlaceholder");
            BrowseProcessButton.Content = Localization.T("MemoryBrowseProcess");

            RowLengthLabel.Text = Localization.T("MemoryRowLength");
            WriteUnlockToggle.Content = Localization.T("MemoryUnlockWrite");
            MemoryHintText.Text = Localization.T("MemoryCopyHint");

            AddressHeader.Text = Localization.T("MemoryColumnAddress");
            HexHeader.Text = Localization.T("MemoryColumnHex");
            TextHeader.Text = Localization.T("MemoryColumnText");
            DisassemblyHeader.Text = Localization.T("MemoryColumnDisassembly");

            SearchQueryBox.PlaceholderText = Localization.T("MemorySearchPlaceholder");
            SearchPidBox.PlaceholderText = Localization.T("MemoryPidPlaceholder");
            SearchTypeHexItem.Content = Localization.T("MemorySearchTypeHex");
            SearchTypeUtf16Item.Content = Localization.T("MemorySearchTypeUtf16");
            SearchTypeUtf8Item.Content = Localization.T("MemorySearchTypeUtf8");
            SearchViewButton.Content = Localization.T("MemorySearchView");
            SearchCloseButton.Content = Localization.T("MemorySearchClose");
            SearchAddressHeader.Text = Localization.T("MemorySearchColumnAddress");
            SearchModuleHeader.Text = Localization.T("MemorySearchColumnModule");
            SearchPreviewHeader.Text = Localization.T("MemorySearchColumnPreview");
            UpdateSearchControls();

            if (SearchOverlay.Visibility == Visibility.Visible)
            {
                SearchTitle.Text = string.Format(
                    Localization.T("MemorySearchTitle"), _searchProcessId);
            }

            if (_source is null && !_busy)
            {
                StatusText.Text = Localization.T("MemoryIdleHint");
            }
        }

        // ------------------------------------------------------------------
        // 列宽：表头拖动手柄调整，行模板通过绑定同步
        // ------------------------------------------------------------------

        /// <summary>按每行字节数恢复默认列宽。</summary>
        private void ResetColumnWidths(int rowLength)
        {
            double hexChars = Math.Max(1, rowLength * 3 - 1);
            _layout.AddressWidth = new GridLength(150);
            _layout.HexWidth = new GridLength(Math.Round(hexChars * 7.4) + 24);
            _layout.TextWidth = new GridLength(Math.Round(rowLength * 7.4) + 24);
            ApplyColumnWidths();
        }

        private void ApplyColumnWidths()
        {
            if (!_initialized)
            {
                return;
            }

            AddressHeaderColumn.Width = _layout.AddressWidth;
            HexHeaderColumn.Width = _layout.HexWidth;
            TextHeaderColumn.Width = _layout.TextWidth;
        }

        private void ColumnResize_DragDelta(object sender, DragDeltaEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not string tag)
            {
                return;
            }

            switch (tag)
            {
                case "address":
                    _layout.AddressWidth = ClampWidth(_layout.AddressWidth.Value + e.HorizontalChange);
                    break;
                case "hex":
                    _layout.HexWidth = ClampWidth(_layout.HexWidth.Value + e.HorizontalChange);
                    break;
                case "text":
                    _layout.TextWidth = ClampWidth(_layout.TextWidth.Value + e.HorizontalChange);
                    break;
            }

            ApplyColumnWidths();
        }

        private static GridLength ClampWidth(double value) => new(Math.Max(60, value));

        // ------------------------------------------------------------------
        // 每行显示字节数
        // ------------------------------------------------------------------

        private void RowLengthBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            int length = RowLengthBox.SelectedIndex switch
            {
                1 => 32,
                2 => 64,
                _ => 16,
            };

            if (length == _rowLength)
            {
                return;
            }

            _rowLength = length;
            ResetColumnWidths(length);
            RebuildRowSource();
        }

        /// <summary>记录解锁写状态，页面重建后仍然有效，直到用户手动关闭。</summary>
        private void WriteUnlockToggle_Changed(object sender, RoutedEventArgs e)
        {
            _writeUnlocked = WriteUnlockToggle.IsChecked == true;
        }

        /// <summary>按新的每行字节数重建行索引，并停留在当前地址。</summary>
        private void RebuildRowSource()
        {
            if (_regions.Count == 0 || _processId == 0)
            {
                return;
            }

            ulong anchor = _currentAnchor;
            BuildSegments(_regions);
            if (_segments.Count == 0)
            {
                return;
            }

            _source = new MemoryRowSource(_segments, _rowLength, _layout, ReadBytes);
            ResetSelectionState();
            MemoryTable.ItemsSource = null;
            MemoryTable.ItemsSource = _source;

            int index = _source.GetRowIndex(anchor);
            if (index >= 0)
            {
                _ = PrefetchRowsAsync(index);
                ScrollToRow(index);
            }

            MemorySegment last = _segments[^1];
            SetStatus(string.Format(
                Localization.T("MemoryRowsLoaded"),
                _source.Count,
                _segments[0].BaseAddress.ToString("X16"),
                (last.BaseAddress + last.Size - 1).ToString("X16")));
        }

        // ------------------------------------------------------------------
        // 进程内存：按已提交区域建立全量行索引，行内容按需读取
        // ------------------------------------------------------------------

        private async void BrowseProcessButton_Click(object sender, RoutedEventArgs e)
        {
            if (!TryParsePid(PidBox.Text, out uint processId))
            {
                SetStatus(Localization.T("MemoryPidInvalid"));
                return;
            }

            await LoadProcessMemoryAsync(processId);
        }

        private async void ReadButton_Click(object sender, RoutedEventArgs e)
        {
            if (_processId == 0)
            {
                if (!TryParsePid(PidBox.Text, out uint processId))
                {
                    SetStatus(Localization.T("MemoryPidInvalid"));
                    return;
                }

                await LoadProcessMemoryAsync(processId);
                return;
            }

            await LoadProcessMemoryAsync(_processId);
        }

        /// <summary>
        /// 供进程页「查看进程内存」调用：枚举该进程全部已提交区域，
        /// 地址范围取实际的最小 / 最大区域（不同进程不再显示同一段固定范围）。
        /// </summary>
        public async Task LoadProcessMemoryAsync(uint processId)
        {
            if (_busy)
            {
                return;
            }

            _busy = true;
            ReadButton.IsEnabled = false;
            _processId = processId;
            PidBox.Text = processId.ToString(CultureInfo.InvariantCulture);
            SetStatus(Localization.T("MemoryRegionLoading"));

            try
            {
                (bool success, List<MemoryRegion> regions, int error) =
                    await MemoryQueryService.EnumerateRegionsAsync(processId);

                if (!success)
                {
                    _regions = new List<MemoryRegion>();
                    _segments = new List<MemorySegment>();
                    _source = null;
                    MemoryTable.ItemsSource = null;
                    StartAddressBox.Text = string.Empty;
                    EndAddressBox.Text = string.Empty;
                    SetStatus(string.Format(
                        Localization.T("MemoryRegionOpenFailed"),
                        processId,
                        Localization.FormatStatus(error)));
                    return;
                }

                _regions = regions;
                BuildSegments(regions);
                if (_segments.Count == 0)
                {
                    _source = null;
                    MemoryTable.ItemsSource = null;
                    SetStatus(Localization.T("MemoryEmpty"));
                    return;
                }

                ulong start = _segments[0].BaseAddress;
                MemorySegment last = _segments[^1];
                ulong end = last.BaseAddress + last.Size - 1;

                StartAddressBox.Text = start.ToString("X16");
                EndAddressBox.Text = end.ToString("X16");

                _pages = new MemoryPageReader(processId);
                _source = new MemoryRowSource(_segments, _rowLength, _layout, ReadBytes);
                ResetSelectionState();
                _currentAnchor = start;
                _jumpHistory.Clear();

                // 先把首屏要显示的行在后台读好，绑定时直接命中页缓存
                await PrefetchRowsAsync(0);

                MemoryTable.ItemsSource = null;
                MemoryTable.ItemsSource = _source;

                HookTableScroll();
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_source is { Count: > 0 })
                    {
                        MemoryTable.ScrollIntoView(_source[0], ScrollIntoViewAlignment.Leading);
                    }
                });

                SetStatus(string.Format(
                    Localization.T("MemoryRowsLoaded"),
                    _source.Count,
                    start.ToString("X16"),
                    end.ToString("X16")));
            }
            finally
            {
                _busy = false;
                ReadButton.IsEnabled = true;
            }
        }

        /// <summary>把区域列表转换成行索引（跳过 PAGE_GUARD，避免读取副作用）。</summary>
        private void BuildSegments(List<MemoryRegion> regions)
        {
            _segments = new List<MemorySegment>();
            int firstRow = 0;

            foreach (MemoryRegion region in regions.OrderBy(item => item.BaseAddress))
            {
                if (region.Size == 0 || (region.Protect & 0x100) != 0)
                {
                    continue;
                }

                long rows = ((long)region.Size + _rowLength - 1) / _rowLength;
                int rowCount = (int)Math.Min(rows, int.MaxValue - firstRow);
                if (rowCount <= 0)
                {
                    continue;
                }

                _segments.Add(new MemorySegment(region.BaseAddress, region.Size, firstRow, rowCount));
                firstRow += rowCount;
            }
        }

        /// <summary>按需读取一段字节：按 4 KB 对齐读取并缓存页面。</summary>
        private byte[] ReadBytes(ulong address, int count) => _pages.ReadBytes(address, count);

        /// <summary>
        /// 在后台预读以 topRow 为中心的若干行，滚动时尽量命中页缓存。
        /// 同一时间只跑一次预读：驱动 IOCTL 是顺序的，并发预读会把 UI 线程的取页请求堵在后面。
        /// </summary>
        private async Task PrefetchRowsAsync(int topRow, int rows = PrefetchRows)
        {
            MemoryRowSource? source = _source;
            if (source is null || _prefetching)
            {
                return;
            }

            int startRow = Math.Clamp(
                topRow - rows / 2, 0, Math.Max(0, source.Count - 1));
            ulong start = source.GetAddress(startRow);

            _prefetching = true;
            _prefetchAnchor = start;
            try
            {
                int count = Math.Min(rows, source.Count - startRow);
                await _pages.PrefetchAsync(start, count * _rowLength);
            }
            finally
            {
                _prefetching = false;
            }
        }

        /// <summary>写入后丢弃受影响的页缓存，保证下次读取拿到新内容。</summary>
        private void InvalidatePages(ulong address, int length) =>
            _pages.Invalidate(address, length);

        // ------------------------------------------------------------------
        // 数值选择与复制
        // ------------------------------------------------------------------

        /// <summary>
        /// 在列表上统一监听指针：即使行内控件（超链接等）处理了事件，
        /// 也能收到按下 / 移动 / 松开，保证框选始终生效。
        /// </summary>
        private void HookTableInput()
        {
            MemoryTable.AddHandler(
                UIElement.PointerPressedEvent, new PointerEventHandler(Table_PointerPressed), true);
            MemoryTable.AddHandler(
                UIElement.PointerMovedEvent, new PointerEventHandler(Table_PointerMoved), true);
            MemoryTable.AddHandler(
                UIElement.PointerReleasedEvent, new PointerEventHandler(Table_PointerReleased), true);
            MemoryTable.AddHandler(
                UIElement.PointerCanceledEvent, new PointerEventHandler(Table_PointerReleased), true);
            MemoryTable.AddHandler(
                UIElement.RightTappedEvent, new RightTappedEventHandler(Table_RightTapped), true);
        }

        private void Table_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (_source is null)
            {
                return;
            }

            (MemoryRow? row, int column, int byteIndex) = FindCell(e.OriginalSource);
            if (row is null || column < 0)
            {
                return;
            }

            CancelEdit();
            _pressPoint = e.GetCurrentPoint(MemoryTable).Position;

            // 十六进制列：按下即选中该数值，拖动扩展为多数值
            if (column == 1 && byteIndex >= 0 && byteIndex < row.ByteCount)
            {
                _columnPending = false;
                _columnSelecting = false;
                _byteSelecting = true;

                ulong address = row.Address + (ulong)byteIndex;
                _byteDragAnchor = address;
                SetByteSelection(address, address);
                return;
            }

            // 其它列：按下不选中，拖动超过阈值后才框选整列
            _byteSelecting = false;
            _columnPending = column is 0 or 2 or 3;
            _columnSelecting = false;
            _columnIndex = column;
            _columnAnchorRow = row.RowIndex;
        }

        private void Table_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (_source is null)
            {
                return;
            }

            Windows.Foundation.Point position = e.GetCurrentPoint(MemoryTable).Position;

            if (_byteSelecting)
            {
                (MemoryRow? row, int column, int byteIndex) = FindCell(e.OriginalSource);
                if (row is not null
                    && column == 1
                    && byteIndex >= 0
                    && byteIndex < row.ByteCount)
                {
                    SetByteSelection(row.Address + (ulong)byteIndex, _byteDragAnchor);
                }

                return;
            }

            if (_columnPending)
            {
                if (Math.Abs(position.X - _pressPoint.X) < 4
                    && Math.Abs(position.Y - _pressPoint.Y) < 4)
                {
                    return;
                }

                _columnPending = false;
                _columnSelecting = true;
                ClearByteSelection();
                _source.SetSelection(_columnIndex, _columnAnchorRow, _columnAnchorRow);
            }

            if (_columnSelecting)
            {
                _source.SetSelection(_columnIndex, _columnAnchorRow, GetRowIndexAtPointer(e));
            }
        }

        private void Table_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            _byteSelecting = false;
            _columnPending = false;
            _columnSelecting = false;
        }

        /// <summary>从指针事件源向上找出行、所在列与字节序号（字节由 Tag="bN" 标识）。</summary>
        private static (MemoryRow? Row, int Column, int ByteIndex) FindCell(object? source)
        {
            int column = -1;
            int byteIndex = -1;
            MemoryRow? row = null;
            DependencyObject? current = source as DependencyObject;

            while (current is not null)
            {
                if (current is FrameworkElement element)
                {
                    if (element.Tag is string tag)
                    {
                        if (tag.Length > 1 && tag[0] == 'b'
                            && int.TryParse(
                                tag[1..], NumberStyles.None, CultureInfo.InvariantCulture, out int index))
                        {
                            byteIndex = index;
                        }
                        else if (column < 0
                            && int.TryParse(
                                tag, NumberStyles.None, CultureInfo.InvariantCulture, out int value))
                        {
                            column = value;
                        }
                    }

                    row ??= element.DataContext as MemoryRow;
                    if (row is not null && column >= 0)
                    {
                        break;
                    }
                }

                current = VisualTreeHelper.GetParent(current);
            }

            return (row, column, byteIndex);
        }

        /// <summary>把指针纵坐标换算成行号（用于跨行拖动框选）。</summary>
        private int GetRowIndexAtPointer(PointerRoutedEventArgs e)
        {
            if (_source is null || _source.Count == 0)
            {
                return 0;
            }

            double offset = _tableScrollViewer?.VerticalOffset ?? 0;
            double y = e.GetCurrentPoint(MemoryTable).Position.Y + offset;
            int index = (int)(y / RowHeight);
            return Math.Clamp(index, 0, _source.Count - 1);
        }

        /// <summary>设置数值选区（自动归一化并同步到已显示的行）。</summary>
        private void SetByteSelection(ulong anchor, ulong other)
        {
            if (_source is null)
            {
                return;
            }

            ulong start = Math.Min(anchor, other);
            ulong end = Math.Max(anchor, other);

            _hasByteSelection = true;
            _byteSelectStart = start;
            _byteSelectEnd = end;

            _source.ClearColumnSelection();
            _source.SetByteSelection(start, end);
        }

        private void ClearByteSelection()
        {
            _hasByteSelection = false;
            _byteSelectStart = 0;
            _byteSelectEnd = 0;
            _source?.ClearByteSelection();
        }

        /// <summary>重建行来源时重置所有选择与输入状态。</summary>
        private void ResetSelectionState()
        {
            CancelEdit();
            _byteSelecting = false;
            _columnPending = false;
            _columnSelecting = false;
            ClearByteSelection();
        }

        /// <summary>复制选区文本：数值选区复制十六进制字节，列选区复制整列。</summary>
        private void CopySelection()
        {
            if (_source is null)
            {
                SetStatus(Localization.T("MemoryCopyEmpty"));
                return;
            }

            if (_source.HasByteSelection)
            {
                CopyByteSelection();
                return;
            }

            if (_source.SelectionColumn < 0)
            {
                SetStatus(Localization.T("MemoryCopyEmpty"));
                return;
            }

            int from = _source.SelectionFrom;
            int to = Math.Min(_source.SelectionTo, from + MaxCopyRows - 1);
            var builder = new StringBuilder();

            for (int index = from; index <= to; index++)
            {
                if (builder.Length > 0)
                {
                    builder.Append("\r\n");
                }

                builder.Append(_source.GetColumnText(index, _source.SelectionColumn));
            }

            var package = new DataPackage();
            package.SetText(builder.ToString());
            Clipboard.SetContent(package);

            SetStatus(string.Format(Localization.T("MemoryCopyDone"), to - from + 1));
        }

        /// <summary>复制选中的数值（按行换行，字节之间用空格分隔）。</summary>
        private void CopyByteSelection()
        {
            if (_source is null)
            {
                return;
            }

            ulong start = _source.ByteSelectionStart;
            ulong end = _source.ByteSelectionEnd;
            int firstRow = _source.GetRowIndex(start);
            int lastRow = _source.GetRowIndex(end);
            if (firstRow < 0 || lastRow < 0)
            {
                SetStatus(Localization.T("MemoryCopyEmpty"));
                return;
            }

            lastRow = Math.Min(lastRow, firstRow + MaxCopyRows - 1);
            var builder = new StringBuilder();

            for (int index = firstRow; index <= lastRow; index++)
            {
                if (_source[index] is not MemoryRow row)
                {
                    continue;
                }

                ulong rowStart = row.Address;
                ulong rowEnd = row.Address + (ulong)Math.Max(0, row.ByteCount - 1);
                ulong from = Math.Max(start, rowStart);
                ulong to = Math.Min(end, rowEnd);
                if (from > to)
                {
                    continue;
                }

                if (builder.Length > 0)
                {
                    builder.Append("\r\n");
                }

                for (ulong address = from; address <= to; address++)
                {
                    int offset = (int)(address - rowStart);
                    if (address > from)
                    {
                        builder.Append(' ');
                    }

                    builder.Append(row.Bytes[offset].ToString("X2"));
                }
            }

            var package = new DataPackage();
            package.SetText(builder.ToString());
            Clipboard.SetContent(package);

            SetStatus(string.Format(Localization.T("MemoryCopyDone"), lastRow - firstRow + 1));
        }

        // ------------------------------------------------------------------
        // 写入：解锁后选中数值直接输入十六进制，Enter 写回
        // ------------------------------------------------------------------

        private void Table_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            (MemoryRow? row, int column, _) = FindCell(e.OriginalSource);
            if (row is null || column < 0)
            {
                return;
            }

            e.Handled = true;
            _ = EditRowHexAsync(row);
        }

        private async Task EditRowHexAsync(MemoryRow row)
        {
            if (_source is null)
            {
                return;
            }

            if (WriteUnlockToggle.IsChecked != true)
            {
                SetStatus(Localization.T("MemoryWriteLocked"));
                return;
            }

            if (!DriverClient.IsDriverRunning())
            {
                SetStatus(Localization.T("MemoryDriverNotLoaded"));
                return;
            }

            var hint = new TextBlock
            {
                Text = Localization.T("MemoryWriteHint"),
                TextWrapping = TextWrapping.Wrap,
            };

            var input = new TextBox
            {
                Text = row.HexText,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 13,
            };

            var panel = new StackPanel { Spacing = 8, MinWidth = 520 };
            panel.Children.Add(hint);
            panel.Children.Add(input);

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = string.Format(
                    Localization.T("MemoryWriteTitle"), row.Address.ToString("X16")),
                Content = panel,
                PrimaryButtonText = Localization.T("MemoryExecute"),
                CloseButtonText = Localization.T("MemoryWriteCancel"),
                DefaultButton = ContentDialogButton.Primary,
            };

            ContentDialogResult result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary)
            {
                return;
            }

            if (!TryParseHex(input.Text, out byte[] data))
            {
                SetStatus(Localization.T("MemoryHexInvalid"));
                return;
            }

            if (data.Length != row.ByteCount)
            {
                SetStatus(string.Format(
                    Localization.T("MemoryHexLengthMismatch"), row.ByteCount, data.Length));
                return;
            }

            if (row.Bytes.AsSpan().SequenceEqual(data))
            {
                SetStatus(Localization.T("MemoryNoChange"));
                return;
            }

            DriverCallState state = DriverClient.WriteMemory(
                _processId, row.Address, data, out int written, out int status);

            if (state == DriverCallState.Success && written == data.Length)
            {
                InvalidatePages(row.Address, data.Length);
                _source.RefreshRow(row.RowIndex);
                SetStatus(string.Format(Localization.T("MemoryWriteSuccess"), written));
            }
            else if (state == DriverCallState.NotLoaded)
            {
                SetStatus(Localization.T("MemoryDriverNotLoaded"));
            }
            else
            {
                SetStatus(string.Format(
                    Localization.T("MemoryWriteFailed"),
                    written,
                    data.Length,
                    Localization.FormatStatus(status)));
            }
        }

        /// <summary>虚拟键转十六进制半字节；不是十六进制键时返回 -1。</summary>
        private static int GetHexNibble(VirtualKey key)
        {
            int value = (int)key;
            int zero = (int)VirtualKey.Number0;
            int letter = (int)VirtualKey.A;
            int padZero = (int)VirtualKey.NumberPad0;

            if (value >= zero && value <= zero + 9)
            {
                return value - zero;
            }

            if (value >= letter && value <= letter + 5)
            {
                return value - letter + 10;
            }

            if (value >= padZero && value <= padZero + 9)
            {
                return value - padZero;
            }

            return -1;
        }

        /// <summary>在选中的数值上直接输入十六进制：半字节依次填充，Enter 写回。</summary>
        private void TypeHexNibble(int nibble)
        {
            if (_source is null || !_hasByteSelection)
            {
                return;
            }

            if (WriteUnlockToggle.IsChecked != true)
            {
                SetStatus(Localization.T("MemoryWriteLocked"));
                return;
            }

            if (!DriverClient.IsDriverRunning())
            {
                SetStatus(Localization.T("MemoryDriverNotLoaded"));
                return;
            }

            if (!_editing)
            {
                _editing = true;
                _editBytes.Clear();
                _editAddress = _byteSelectStart;
                _editNibble = -1;
            }

            if (_editNibble < 0)
            {
                _editNibble = nibble;
                SetBytePreview(
                    _editAddress,
                    nibble.ToString("X1", CultureInfo.InvariantCulture) + "_");
                SetStatus(Localization.T("MemoryTypingHint"));
                return;
            }

            byte value = (byte)((_editNibble << 4) | nibble);
            _editNibble = -1;
            _editBytes[_editAddress] = value;
            SetBytePreview(_editAddress, value.ToString("X2", CultureInfo.InvariantCulture));

            AdvanceEditAddress();
            SetStatus(Localization.T("MemoryTypingHint"));
        }

        /// <summary>Alt+字符：把按键对应的 ASCII 字节写入当前编辑位置。</summary>
        private void TypeAsciiByte(byte value)
        {
            if (_source is null || !_hasByteSelection)
            {
                return;
            }

            if (WriteUnlockToggle.IsChecked != true)
            {
                SetStatus(Localization.T("MemoryWriteLocked"));
                return;
            }

            if (!DriverClient.IsDriverRunning())
            {
                SetStatus(Localization.T("MemoryDriverNotLoaded"));
                return;
            }

            if (!_editing)
            {
                _editing = true;
                _editBytes.Clear();
                _editAddress = _byteSelectStart;
            }

            // Alt 输入是完整字节，丢弃未完成的十六进制半字节
            _editNibble = -1;
            _editBytes[_editAddress] = value;
            SetBytePreview(_editAddress, value.ToString("X2", CultureInfo.InvariantCulture));

            AdvanceEditAddress();
            SetStatus(Localization.T("MemoryTypingHint"));
        }

        /// <summary>输入位置移动到选区内下一个字节，到末尾后回到起点。</summary>
        private void AdvanceEditAddress()
        {
            if (_source is null)
            {
                return;
            }

            ulong next = _editAddress + 1;
            if (next > _byteSelectEnd || !_source.IsAddressValid(next))
            {
                next = _byteSelectStart;
            }

            _editAddress = next;
        }

        /// <summary>把按键转换为 ASCII 字节（Alt 输入用）；无法转换时返回 false。</summary>
        private static bool TryGetAsciiByte(VirtualKey key, bool shift, out byte value)
        {
            value = 0;

            if (key >= VirtualKey.A && key <= VirtualKey.Z)
            {
                char letter = (char)('a' + ((int)key - (int)VirtualKey.A));
                value = (byte)(shift ? char.ToUpperInvariant(letter) : letter);
                return true;
            }

            if (key >= VirtualKey.Number0 && key <= VirtualKey.Number9)
            {
                int digit = (int)key - (int)VirtualKey.Number0;
                value = shift
                    ? (byte)")!@#$%^&*("[digit]
                    : (byte)('0' + digit);
                return true;
            }

            if (key >= VirtualKey.NumberPad0 && key <= VirtualKey.NumberPad9)
            {
                value = (byte)('0' + ((int)key - (int)VirtualKey.NumberPad0));
                return true;
            }

            // 标点符号使用 Win32 虚拟键码（VirtualKey 未提供 Oem* 名称）
            switch ((int)key)
            {
                case 0x20: // VK_SPACE
                    value = 0x20;
                    return true;
                case 0xBE: // VK_OEM_PERIOD
                    value = (byte)(shift ? '>' : '.');
                    return true;
                case 0xBC: // VK_OEM_COMMA
                    value = (byte)(shift ? '<' : ',');
                    return true;
                case 0xBD: // VK_OEM_MINUS
                    value = (byte)(shift ? '_' : '-');
                    return true;
                case 0xBB: // VK_OEM_PLUS
                    value = (byte)(shift ? '+' : '=');
                    return true;
                case 0xBF: // VK_OEM_2
                    value = (byte)(shift ? '?' : '/');
                    return true;
                case 0xBA: // VK_OEM_1
                    value = (byte)(shift ? ':' : ';');
                    return true;
                case 0xDE: // VK_OEM_7
                    value = (byte)(shift ? '"' : '\'');
                    return true;
                case 0xDB: // VK_OEM_4
                    value = (byte)(shift ? '{' : '[');
                    return true;
                case 0xDD: // VK_OEM_6
                    value = (byte)(shift ? '}' : ']');
                    return true;
                case 0xDC: // VK_OEM_5
                    value = (byte)(shift ? '|' : '\\');
                    return true;
                case 0xC0: // VK_OEM_3
                    value = (byte)(shift ? '~' : '`');
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>把输入预览显示在对应字节上（不改变行数据）。</summary>
        private void SetBytePreview(ulong address, string text)
        {
            if (_source is null)
            {
                return;
            }

            int index = _source.GetRowIndex(address);
            if (index < 0 || _source[index] is not MemoryRow row)
            {
                return;
            }

            int offset = (int)(address - row.Address);
            if (offset >= 0 && offset < row.ByteCount)
            {
                row.SetByteText(offset, text);
            }
        }

        /// <summary>提交输入：按连续地址分组写回，成功后刷新受影响的行。</summary>
        private void CommitEdit()
        {
            if (!_editing || _source is null)
            {
                return;
            }

            if (_editBytes.Count == 0)
            {
                CancelEdit();
                return;
            }

            List<ulong> addresses = _editBytes.Keys.OrderBy(value => value).ToList();
            int totalWritten = 0;
            string? failureText = null;
            int index = 0;

            while (index < addresses.Count && failureText is null)
            {
                int last = index;
                while (last + 1 < addresses.Count
                    && addresses[last + 1] == addresses[last] + 1)
                {
                    last++;
                }

                var data = new byte[last - index + 1];
                for (int offset = 0; offset < data.Length; offset++)
                {
                    data[offset] = _editBytes[addresses[index + offset]];
                }

                DriverCallState state = DriverClient.WriteMemory(
                    _processId,
                    addresses[index],
                    data,
                    out int written,
                    out int status);

                if (state == DriverCallState.Success && written == data.Length)
                {
                    totalWritten += written;
                    InvalidatePages(addresses[index], data.Length);
                }
                else if (state == DriverCallState.NotLoaded)
                {
                    failureText = Localization.T("MemoryDriverNotLoaded");
                }
                else
                {
                    failureText = string.Format(
                        Localization.T("MemoryWriteFailed"),
                        written,
                        data.Length,
                        Localization.FormatStatus(status));
                }

                index = last + 1;
            }

            var touchedRows = new SortedSet<int>();
            foreach (ulong address in addresses)
            {
                int rowIndex = _source.GetRowIndex(address);
                if (rowIndex >= 0)
                {
                    touchedRows.Add(rowIndex);
                }
            }

            _editing = false;
            _editBytes.Clear();
            _editNibble = -1;

            foreach (int rowIndex in touchedRows)
            {
                _source.RefreshRow(rowIndex);
            }

            SetStatus(failureText
                ?? string.Format(Localization.T("MemoryWriteSuccess"), totalWritten));
        }

        /// <summary>取消输入，恢复所有预览字节。</summary>
        private void CancelEdit()
        {
            if (!_editing)
            {
                return;
            }

            foreach (ulong address in _editBytes.Keys.ToList())
            {
                RestoreByteText(address);
            }

            if (_editNibble >= 0)
            {
                RestoreByteText(_editAddress);
            }

            _editing = false;
            _editBytes.Clear();
            _editNibble = -1;
        }

        private void RestoreByteText(ulong address)
        {
            if (_source is null)
            {
                return;
            }

            int index = _source.GetRowIndex(address);
            if (index < 0 || _source[index] is not MemoryRow row)
            {
                return;
            }

            int offset = (int)(address - row.Address);
            if (offset >= 0 && offset < row.ByteCount)
            {
                row.SetByteText(
                    offset, row.Bytes[offset].ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        /// <summary>单数值选中时用左右方向键移动选择。</summary>
        private void MoveByteSelection(int delta)
        {
            if (_source is null || !_hasByteSelection || _byteSelectStart != _byteSelectEnd)
            {
                return;
            }

            long target = (long)_byteSelectStart + delta;
            if (target <= 0)
            {
                return;
            }

            ulong address = (ulong)target;
            if (!_source.IsAddressValid(address))
            {
                return;
            }

            int index = _source.GetRowIndex(address);
            if (index < 0)
            {
                return;
            }

            SetByteSelection(address, address);
            if (_source[index] is MemoryRow row)
            {
                MemoryTable.ScrollIntoView(row);
            }
        }

        /// <summary>解析十六进制文本（允许空格、逗号、0x 前缀，位数必须为偶数）。</summary>
        private static bool TryParseHex(string? text, out byte[] bytes)
        {
            bytes = Array.Empty<byte>();
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            string cleaned = text
                .Replace("0x", string.Empty, StringComparison.OrdinalIgnoreCase)
                .Replace("0X", string.Empty, StringComparison.OrdinalIgnoreCase);
            var digits = new StringBuilder(cleaned.Length);

            foreach (char value in cleaned)
            {
                if (char.IsWhiteSpace(value) || value == ',' || value == '-')
                {
                    continue;
                }

                if (!Uri.IsHexDigit(value))
                {
                    return false;
                }

                digits.Append(value);
            }

            if (digits.Length == 0 || digits.Length % 2 != 0)
            {
                return false;
            }

            bytes = new byte[digits.Length / 2];
            for (int index = 0; index < bytes.Length; index++)
            {
                bytes[index] = Convert.ToByte(digits.ToString(index * 2, 2), 16);
            }

            return true;
        }

        // ------------------------------------------------------------------
        // 地址跳转（点击地址超链接）与撤销
        // ------------------------------------------------------------------

        private void Disassembly_AddressInvoked(object sender, AddressInvokedEventArgs e)
        {
            JumpToAddress(e.Address);
        }

        private void JumpToAddress(ulong address)
        {
            if (_source is null)
            {
                return;
            }

            int index = _source.GetRowIndex(address);
            if (index < 0)
            {
                SetStatus(string.Format(
                    Localization.T("MemoryJumpNotFound"), address.ToString("X16")));
                return;
            }

            _jumpHistory.Add(_currentAnchor);
            if (_jumpHistory.Count > JumpHistoryLimit)
            {
                _jumpHistory.RemoveAt(0);
            }

            ScrollToRow(index);
            _currentAnchor = address;
            SetStatus(string.Format(
                Localization.T("MemoryJumpResult"), address.ToString("X16")));
        }

        /// <summary>供线程页「跳转到内存」调用：在列表中定位到指定地址。</summary>
        public Task SetRangeAndReadAsync(ulong start, ulong end)
        {
            JumpToAddress(start);
            return Task.CompletedTask;
        }

        private void UndoJump()
        {
            if (_source is null || _jumpHistory.Count == 0)
            {
                SetStatus(Localization.T("MemoryJumpNoHistory"));
                return;
            }

            ulong address = _jumpHistory[^1];
            _jumpHistory.RemoveAt(_jumpHistory.Count - 1);

            int index = _source.GetRowIndex(address);
            if (index < 0)
            {
                return;
            }

            ScrollToRow(index);
            _currentAnchor = address;
            SetStatus(string.Format(
                Localization.T("MemoryJumpResult"), address.ToString("X16")));
        }

        private void ScrollToRow(int index)
        {
            if (_source is null || index < 0 || index >= _source.Count)
            {
                return;
            }

            MemoryTable.ScrollIntoView(_source[index], ScrollIntoViewAlignment.Leading);
        }

        private void HookTableScroll()
        {
            ScrollViewer? viewer = FindScrollViewer(MemoryTable);
            if (ReferenceEquals(viewer, _tableScrollViewer))
            {
                return;
            }

            if (_tableScrollViewer is not null)
            {
                _tableScrollViewer.ViewChanged -= TableScroll_ViewChanged;
            }

            _tableScrollViewer = viewer;
            if (_tableScrollViewer is not null)
            {
                _tableScrollViewer.ViewChanged += TableScroll_ViewChanged;
            }
        }

        private void TableScroll_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
        {
            if (_source is null || _tableScrollViewer is null)
            {
                return;
            }

            int top = (int)(_tableScrollViewer.VerticalOffset / RowHeight);
            top = Math.Clamp(top, 0, Math.Max(0, _source.Count - 1));
            _currentAnchor = _source.GetAddress(top);

            // 惯性滚动期间不预读，滚动停止后再补页：
            // 驱动 IOCTL 顺序执行，滚动中反复预读会把 UI 线程的取页请求堵在队列后面
            if (!e.IsIntermediate)
            {
                _ = PrefetchRowsAsync(top, PrefetchRows / 2);
            }
        }

        private static ScrollViewer? FindScrollViewer(DependencyObject root)
        {
            if (root is ScrollViewer viewer)
            {
                return viewer;
            }

            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int index = 0; index < count; index++)
            {
                ScrollViewer? found = FindScrollViewer(VisualTreeHelper.GetChild(root, index));
                if (found is not null)
                {
                    return found;
                }
            }

            return null;
        }

        // ------------------------------------------------------------------
        // 全进程内存搜索
        // ------------------------------------------------------------------

        /// <summary>供进程页「搜索进程内存」调用：打开搜索面板并填入 PID。</summary>
        public void OpenProcessSearch(uint processId)
        {
            _searchProcessId = processId;
            if (processId != 0)
            {
                PidBox.Text = processId.ToString(CultureInfo.InvariantCulture);
            }

            SearchPidBox.Text = processId == 0
                ? string.Empty
                : processId.ToString(CultureInfo.InvariantCulture);

            SearchOverlay.Visibility = Visibility.Visible;
            SearchTitle.Text = string.Format(
                Localization.T("MemorySearchTitle"), _searchProcessId);
            SetSearchStatus(Localization.T("MemorySearchHint"));

            _searchContinue = null;
            _searchRows = new List<SearchResultRow>();
            SearchResultList.ItemsSource = null;
            SearchProgressBar.Value = 0;
            UpdateSearchControls();

            SearchQueryBox.Focus(FocusState.Programmatic);
            SearchQueryBox.SelectAll();
        }

        private async void SearchStartButton_Click(object sender, RoutedEventArgs e)
        {
            if (_searching)
            {
                CancelSearch();
                return;
            }

            await StartSearchAsync();
        }

        private void SearchViewButton_Click(object sender, RoutedEventArgs e)
        {
            ViewSelectedSearchResult();
        }

        private void SearchCloseButton_Click(object sender, RoutedEventArgs e)
        {
            CloseSearchOverlay();
        }

        private void SearchResultList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            SearchViewButton.IsEnabled =
                !_searching && SearchResultList.SelectedItem is SearchResultRow;
        }

        private void SearchResultList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            ViewSelectedSearchResult();
        }

        /// <summary>跳转到搜索结果地址（在列表中定位并关闭搜索面板）。</summary>
        private void ViewSelectedSearchResult()
        {
            if (SearchResultList.SelectedItem is not SearchResultRow row)
            {
                return;
            }

            SearchOverlay.Visibility = Visibility.Collapsed;
            JumpToAddress(row.Result.Address);
        }

        /// <summary>
        /// 执行搜索。<paramref name="resumePattern"/> 与 <paramref name="options"/> 非空时表示
        /// 从上次断点继续（保留已有结果、不重置进度）。
        /// </summary>
        private async Task StartSearchAsync(
            byte[]? resumePattern = null,
            bool[]? resumeWildcard = null,
            MemorySearchOptions? options = null)
        {
            if (_searching)
            {
                return;
            }

            if (_searchProcessId == 0 && !TryParsePid(SearchPidBox.Text, out _searchProcessId))
            {
                SetSearchStatus(Localization.T("MemoryPidInvalid"));
                return;
            }

            SearchTitle.Text = string.Format(
                Localization.T("MemorySearchTitle"), _searchProcessId);

            byte[] pattern;
            bool[] wildcard;

            if (resumePattern is not null)
            {
                pattern = resumePattern;
                wildcard = resumeWildcard ?? Array.Empty<bool>();
            }
            else
            {
                MemorySearchType type = SearchTypeBox.SelectedIndex switch
                {
                    1 => MemorySearchType.Utf16,
                    2 => MemorySearchType.Utf8,
                    _ => MemorySearchType.Hex,
                };

                if (!ProcessMemorySearchService.TryBuildPattern(
                        SearchQueryBox.Text, type, out pattern, out wildcard))
                {
                    SetSearchStatus(Localization.T("MemorySearchPatternInvalid"));
                    return;
                }
            }

            // 搜索依赖驱动读取内存，未加载时直接失败，避免整轮扫描都拿到填充 00
            if (!DriverClient.IsDriverRunning())
            {
                SetSearchStatus(Localization.T("MemoryDriverNotLoaded"));
                return;
            }

            bool resuming = options is not null;
            _searchContinue = null;

            int generation = ++_searchGeneration;
            var cts = new CancellationTokenSource();
            _searchCts = cts;
            _searching = true;

            if (!resuming)
            {
                _searchRows = new List<SearchResultRow>();
                SearchResultList.ItemsSource = null;
                SearchProgressBar.Value = 0;
            }

            UpdateSearchControls();
            SetSearchStatus(Localization.T("MemorySearchPreparing"));

            var progress = new Progress<MemorySearchProgress>(value =>
            {
                if (generation != _searchGeneration)
                {
                    return;
                }

                SearchProgressBar.Value = value.Total == 0
                    ? 0
                    : Math.Min(1.0, (double)value.Scanned / value.Total);
                SetSearchStatus(string.Format(
                    Localization.T("MemorySearchProgress"),
                    FormatSize(value.Scanned),
                    FormatSize(value.Total),
                    value.Found));
            });

            uint processId = _searchProcessId;
            var results = resuming
                ? _searchRows.Select(row => row.Result).ToList()
                : new List<MemorySearchResult>();
            MemorySearchOutcome? outcome = null;

            try
            {
                outcome = await Task.Run(() => ProcessMemorySearchService.Search(
                    processId, pattern, wildcard, progress, cts.Token, results, options));
            }
            catch (OperationCanceledException)
            {
                // 取消由下面的状态判断处理
            }
            finally
            {
                if (generation == _searchGeneration)
                {
                    _searching = false;
                    _searchCts = null;
                    UpdateSearchControls();
                }
            }

            if (generation != _searchGeneration || outcome is null)
            {
                return;
            }

            _searchRows = results.Select(result => new SearchResultRow(result)).ToList();
            SearchResultList.ItemsSource = _searchRows;
            SearchProgressBar.Value = outcome.Cancelled ? SearchProgressBar.Value : 1;

            if (outcome.DriverMissing)
            {
                SetSearchStatus(Localization.T("MemoryDriverNotLoaded"));
            }
            else if (outcome.OpenFailed)
            {
                SetSearchStatus(string.Format(
                    Localization.T("MemoryRegionOpenFailed"),
                    processId,
                    Localization.FormatStatus(outcome.OpenError)));
            }
            else if (outcome.LimitReached)
            {
                // 保留断点：状态栏给出「全部搜索」超链接，点击后解除上限并从断点继续
                _searchContinue = (
                    pattern,
                    wildcard,
                    outcome.ResumeRegionIndex,
                    outcome.ResumeAddress,
                    outcome.Scanned,
                    new HashSet<ulong>(results.Select(result => result.Address)));

                SetSearchStatusWithContinue(string.Format(
                    Localization.T("MemorySearchLimit"),
                    results.Count,
                    FormatSize(outcome.Scanned)));
            }
            else if (outcome.Cancelled || cts.IsCancellationRequested)
            {
                SetSearchStatus(string.Format(
                    Localization.T("MemorySearchCancelled"), results.Count));
            }
            else if (results.Count == 0)
            {
                SetSearchStatus(string.Format(
                    Localization.T("MemorySearchNoResult"), FormatSize(outcome.Scanned)));
            }
            else
            {
                SetSearchStatus(string.Format(
                    Localization.T("MemorySearchDone"),
                    results.Count,
                    FormatSize(outcome.Scanned)));
            }
        }

        /// <summary>取消进行中的搜索（不改变结果列表与面板可见性）。</summary>
        private void CancelSearch()
        {
            _searchGeneration++;
            _searchCts?.Cancel();
            _searchCts = null;
            _searching = false;
            _searchContinue = null;

            if (SearchOverlay.Visibility == Visibility.Visible)
            {
                SetSearchStatus(Localization.T("MemorySearchStopped"));
            }

            UpdateSearchControls();
        }

        private void CloseSearchOverlay()
        {
            CancelSearch();
            SearchOverlay.Visibility = Visibility.Collapsed;
        }

        private void UpdateSearchControls()
        {
            SearchStartButton.Content = Localization.T(
                _searching ? "MemorySearchStop" : "MemorySearchStart");
            SearchQueryBox.IsEnabled = !_searching;
            SearchTypeBox.IsEnabled = !_searching;
            SearchViewButton.IsEnabled =
                !_searching && SearchResultList.SelectedItem is SearchResultRow;
        }

        private void SetSearchStatus(string text)
        {
            SearchStatusText.Text = text;
        }

        /// <summary>
        /// 状态栏显示「…；点击 全部搜索 继续查找」，其中「全部搜索」是超链接，
        /// 点击后解除条数 / 扫描量上限，从上次中断的断点继续搜索。
        /// </summary>
        private void SetSearchStatusWithContinue(string text)
        {
            SearchStatusText.Inlines.Clear();
            SearchStatusText.Inlines.Add(new Run { Text = text });

            var link = new Hyperlink();
            link.Inlines.Add(new Run { Text = Localization.T("MemorySearchSearchAll") });
            link.Click += (_, _) => _ = ContinueSearchAllAsync();
            SearchStatusText.Inlines.Add(link);

            SearchStatusText.Inlines.Add(new Run
            {
                Text = Localization.T("MemorySearchContinueSuffix"),
            });
        }

        /// <summary>「全部搜索」：不限制结果条数与扫描量，从断点继续搜索。</summary>
        private async Task ContinueSearchAllAsync()
        {
            if (_searching || _searchContinue is not { } resume)
            {
                return;
            }

            var options = new MemorySearchOptions
            {
                MaxScanBytes = ulong.MaxValue,
                MaxResults = int.MaxValue,
                ResumeRegionIndex = resume.RegionIndex,
                ResumeAddress = resume.Address,
                ScannedSoFar = resume.Scanned,
                KnownAddresses = resume.Known,
            };

            await StartSearchAsync(resume.Pattern, resume.Wildcard, options);
        }

        /// <summary>搜索结果列表中的一行。</summary>
        private sealed class SearchResultRow
        {
            public SearchResultRow(MemorySearchResult result)
            {
                Result = result;
            }

            public MemorySearchResult Result { get; }

            public string AddressText => $"0x{Result.Address:X16}";

            public string ModuleText => Result.ModulePath;

            public string PreviewText => Result.Preview;
        }

        // ------------------------------------------------------------------
        // 快捷键
        // ------------------------------------------------------------------

        private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
        {
            // Ctrl+F：任何时候都能打开进程内存搜索（不受焦点控件是否已处理按键影响）
            if (e.Key == VirtualKey.F && IsKeyDown(VirtualKey.Control))
            {
                e.Handled = true;

                uint processId = _processId != 0 ? _processId : _searchProcessId;
                if (processId == 0 && TryParsePid(PidBox.Text, out uint parsed))
                {
                    processId = parsed;
                }

                OpenProcessSearch(processId);
                return;
            }

            bool control = IsKeyDown(VirtualKey.Control);
            bool menu = IsKeyDown(VirtualKey.Menu);
            bool shift = IsKeyDown(VirtualKey.Shift);
            bool searchOpen = SearchOverlay.Visibility == Visibility.Visible;

            // Enter / Esc / 直接输入必须放在「已处理按键」判断之前：
            // ListView 会先把 Enter 吃掉（表现为选中整行），否则写回永远不会执行。
            if (!searchOpen && !IsTextInputFocused() && _source is not null)
            {
                if (e.Key == VirtualKey.Enter && _editing)
                {
                    e.Handled = true;
                    CommitEdit();
                    MemoryTable.SelectedIndex = -1;
                    return;
                }

                if (e.Key == VirtualKey.Escape && _editing)
                {
                    e.Handled = true;
                    CancelEdit();
                    return;
                }

                // 按住 Alt 输入：按键转换为 ASCII 字节写入
                if (menu
                    && !control
                    && _hasByteSelection
                    && TryGetAsciiByte(e.Key, shift, out byte ascii))
                {
                    e.Handled = true;
                    TypeAsciiByte(ascii);
                    return;
                }

                // 选中数值后直接输入十六进制
                int nibble = GetHexNibble(e.Key);
                if (nibble >= 0 && !control && !menu && _hasByteSelection)
                {
                    e.Handled = true;
                    TypeHexNibble(nibble);
                    return;
                }
            }

            // 文本输入框已处理（例如复制文本框内容）时不再拦截
            if (e.Handled)
            {
                return;
            }

            // Ctrl+Alt+Z：撤销上一次地址跳转
            if (e.Key == VirtualKey.Z && control && menu)
            {
                e.Handled = true;
                UndoJump();
                return;
            }

            // Ctrl+C：复制选区（数值或整列）
            if (e.Key == VirtualKey.C && control)
            {
                e.Handled = true;
                CopySelection();
                return;
            }

            // 单选时左右方向键移动选择
            if (!searchOpen
                && !control
                && !menu
                && !_editing
                && _hasByteSelection
                && _byteSelectStart == _byteSelectEnd)
            {
                if (e.Key == VirtualKey.Left)
                {
                    e.Handled = true;
                    MoveByteSelection(-1);
                    return;
                }

                if (e.Key == VirtualKey.Right)
                {
                    e.Handled = true;
                    MoveByteSelection(1);
                    return;
                }
            }

            if (e.Key == VirtualKey.Escape && searchOpen)
            {
                e.Handled = true;
                CloseSearchOverlay();
            }
        }

        /// <summary>当前焦点是否在可输入文本的控件里（避免劫持输入框按键）。</summary>
        private bool IsTextInputFocused()
        {
            object? focused = FocusManager.GetFocusedElement(XamlRoot);
            return focused is TextBox or PasswordBox or RichEditBox or ComboBox or AutoSuggestBox;
        }

        private static bool IsKeyDown(VirtualKey key)
        {
            Windows.UI.Core.CoreVirtualKeyStates state =
                Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key);
            return (state & Windows.UI.Core.CoreVirtualKeyStates.Down)
                == Windows.UI.Core.CoreVirtualKeyStates.Down;
        }

        // ------------------------------------------------------------------
        // 列宽共享对象
        // ------------------------------------------------------------------

        /// <summary>表头与所有行共用的列宽（行模板通过绑定同步）。</summary>
        private sealed class ColumnLayout : INotifyPropertyChanged
        {
            private GridLength _addressWidth = new(150);
            private GridLength _hexWidth = new(430);
            private GridLength _textWidth = new(150);

            public event PropertyChangedEventHandler? PropertyChanged;

            public GridLength AddressWidth
            {
                get => _addressWidth;
                set => SetField(ref _addressWidth, value, nameof(AddressWidth));
            }

            public GridLength HexWidth
            {
                get => _hexWidth;
                set => SetField(ref _hexWidth, value, nameof(HexWidth));
            }

            public GridLength TextWidth
            {
                get => _textWidth;
                set => SetField(ref _textWidth, value, nameof(TextWidth));
            }

            private void SetField(ref GridLength field, GridLength value, string name)
            {
                if (field.Equals(value))
                {
                    return;
                }

                field = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            }
        }

        // ------------------------------------------------------------------
        // 行数据
        // ------------------------------------------------------------------

        /// <summary>一段已提交内存及其行索引。</summary>
        private sealed class MemorySegment
        {
            public MemorySegment(ulong baseAddress, ulong size, int firstRow, int rowCount)
            {
                BaseAddress = baseAddress;
                Size = size;
                FirstRow = firstRow;
                RowCount = rowCount;
            }

            public ulong BaseAddress { get; }

            public ulong Size { get; }

            public int FirstRow { get; }

            public int RowCount { get; }
        }

        /// <summary>表格中的一行：地址 / 十六进制 / 文本 / 反汇编。</summary>
        private sealed class MemoryRow : INotifyPropertyChanged, IAddressValidator
        {
            private static readonly Brush TransparentBrush =
                new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));

            private static readonly Brush SelectionBrush =
                new SolidColorBrush(Windows.UI.Color.FromArgb(0x45, 0x00, 0x78, 0xD4));

            private int _selectedColumn = -1;
            private string _hexText = string.Empty;
            private string _textText = string.Empty;
            private string _disassemblyText = string.Empty;
            private List<HexByteView> _hexBytes = new();
            private List<TextCharView> _textChars = new();

            private readonly Func<ulong, bool> _isValidAddress;

            public MemoryRow(
                int rowIndex,
                ulong address,
                ColumnLayout columns,
                byte[] bytes,
                Func<ulong, bool> isValidAddress)
            {
                RowIndex = rowIndex;
                Address = address;
                Columns = columns;
                Bytes = bytes;
                _isValidAddress = isValidAddress;
                Update(bytes);
            }

            public event PropertyChangedEventHandler? PropertyChanged;

            public int RowIndex { get; }

            public ulong Address { get; }

            public ColumnLayout Columns { get; }

            public byte[] Bytes { get; private set; }

            public int ByteCount => Bytes.Length;

            public string AddressText => $"0x{Address:X16}";

            /// <summary>该地址是否落在当前进程的已提交内存区域内（反汇编超链接判定）。</summary>
            public bool IsValidAddress(ulong address) => _isValidAddress(address);

            public string HexText => _hexText;

            /// <summary>十六进制列的逐字节视图（用于数值选中与就地输入）。</summary>
            public List<HexByteView> HexBytes => _hexBytes;

            /// <summary>文本列的逐字符视图（与十六进制列的数值选中同步高亮）。</summary>
            public List<TextCharView> TextChars => _textChars;

            public string TextText => _textText;

            public string DisassemblyText => _disassemblyText;

            public Brush AddressBackground => GetBackground(0);

            public Brush HexBackground => GetBackground(1);

            public Brush TextBackground => GetBackground(2);

            public Brush DisassemblyBackground => GetBackground(3);

            /// <summary>当前选中的列（0~3），-1 表示未选中。</summary>
            public int SelectedColumn
            {
                get => _selectedColumn;
                set
                {
                    if (_selectedColumn == value)
                    {
                        return;
                    }

                    _selectedColumn = value;
                    Raise(nameof(AddressBackground));
                    Raise(nameof(HexBackground));
                    Raise(nameof(TextBackground));
                    Raise(nameof(DisassemblyBackground));
                }
            }

            /// <summary>写入成功后或刷新时更新行内容。</summary>
            public void Update(byte[] bytes)
            {
                Bytes = bytes;
                _hexText = FormatHex(bytes);
                _textText = FormatText(bytes);
                _disassemblyText = DisassembleRow(bytes, Address);
                _hexBytes = bytes
                    .Select((value, index) => new HexByteView(index, value))
                    .ToList();
                _textChars = bytes
                    .Select(value => new TextCharView(value))
                    .ToList();

                Raise(nameof(HexText));
                Raise(nameof(HexBytes));
                Raise(nameof(TextChars));
                Raise(nameof(TextText));
                Raise(nameof(DisassemblyText));
            }

            /// <summary>就地显示输入预览 / 恢复某个字节的文本。</summary>
            public void SetByteText(int index, string text)
            {
                if (index < 0 || index >= _hexBytes.Count)
                {
                    return;
                }

                _hexBytes[index].Text = text;
            }

            /// <summary>按本行内的字节区间设置数值选中状态（含端点），文本列同步高亮。</summary>
            public void ApplyByteSelection(int from, int to)
            {
                if (from > to)
                {
                    (from, to) = (to, from);
                }

                for (int index = 0; index < _hexBytes.Count; index++)
                {
                    bool selected = index >= from && index <= to;
                    _hexBytes[index].IsSelected = selected;

                    if (index < _textChars.Count)
                    {
                        _textChars[index].IsSelected = selected;
                    }
                }
            }

            private Brush GetBackground(int column) =>
                _selectedColumn == column ? SelectionBrush : TransparentBrush;

            private void Raise(string name) =>
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        /// <summary>
        /// 十六进制单元格里的一个字节：文本可在输入时临时替换，
        /// 选中状态用背景色表示（不使用下划线或链接样式）。
        /// </summary>
        private sealed class HexByteView : INotifyPropertyChanged
        {
            private static readonly Brush TransparentBrush =
                new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));

            private static readonly Brush SelectionBrush =
                new SolidColorBrush(Windows.UI.Color.FromArgb(0x60, 0x00, 0x78, 0xD4));

            private string _text;
            private bool _isSelected;

            public HexByteView(int index, byte value)
            {
                Index = index;
                _text = value.ToString("X2", CultureInfo.InvariantCulture);
            }

            public event PropertyChangedEventHandler? PropertyChanged;

            public int Index { get; }

            /// <summary>指针命中时用来识别字节序号（FindCell 解析 Tag="bN"）。</summary>
            public string Tag => "b" + Index.ToString(CultureInfo.InvariantCulture);

            public string Text
            {
                get => _text;
                set
                {
                    if (_text == value)
                    {
                        return;
                    }

                    _text = value;
                    Raise(nameof(Text));
                }
            }

            public bool IsSelected
            {
                set
                {
                    if (_isSelected == value)
                    {
                        return;
                    }

                    _isSelected = value;
                    Raise(nameof(Background));
                }
            }

            public Brush Background => _isSelected ? SelectionBrush : TransparentBrush;

            private void Raise(string name) =>
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        /// <summary>
        /// 文本列里的一个字符：与十六进制列的对应字节共享选中状态，
        /// 选中时用同样的背景色高亮。
        /// </summary>
        private sealed class TextCharView : INotifyPropertyChanged
        {
            private static readonly Brush TransparentBrush =
                new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));

            private static readonly Brush SelectionBrush =
                new SolidColorBrush(Windows.UI.Color.FromArgb(0x60, 0x00, 0x78, 0xD4));

            private bool _isSelected;

            public TextCharView(byte value)
            {
                // 空格用不换行空格显示，保证等宽对齐
                Text = value == 0x20
                    ? "\u00A0"
                    : value is > 0x20 and <= 0x7E
                        ? ((char)value).ToString()
                        : ".";
            }

            public event PropertyChangedEventHandler? PropertyChanged;

            public string Text { get; }

            public bool IsSelected
            {
                set
                {
                    if (_isSelected == value)
                    {
                        return;
                    }

                    _isSelected = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Background)));
                }
            }

            public Brush Background => _isSelected ? SelectionBrush : TransparentBrush;
        }

        /// <summary>
        /// 虚拟行列表：只给 ListView 提供行数与按索引取行，行内容在真正显示时才读取，
        /// 因此「全量」浏览整个进程内存不会一次性占用大量内存。
        /// </summary>
        private sealed class MemoryRowSource : IList
        {
            private readonly List<MemorySegment> _segments;
            private readonly Func<ulong, int, byte[]> _readBytes;
            private readonly Dictionary<int, MemoryRow> _cache = new();
            private readonly int _count;
            private readonly int _rowLength;
            private readonly ColumnLayout _columns;

            private int _selectionColumn = -1;
            private int _selectionFrom = -1;
            private int _selectionTo = -1;

            private bool _hasByteSelection;
            private ulong _byteSelectionStart;
            private ulong _byteSelectionEnd;

            public MemoryRowSource(
                List<MemorySegment> segments,
                int rowLength,
                ColumnLayout columns,
                Func<ulong, int, byte[]> readBytes)
            {
                _segments = segments;
                _rowLength = rowLength;
                _columns = columns;
                _readBytes = readBytes;

                MemorySegment last = segments[^1];
                long total = (long)last.FirstRow + last.RowCount;
                _count = (int)Math.Min(total, int.MaxValue);
            }

            public int Count => _count;

            public bool IsFixedSize => true;

            public bool IsReadOnly => true;

            public bool IsSynchronized => false;

            public object SyncRoot => this;

            public int SelectionColumn => _selectionColumn;

            public int SelectionFrom => _selectionFrom;

            public int SelectionTo => _selectionTo;

            /// <summary>是否存在数值（字节）选区。</summary>
            public bool HasByteSelection => _hasByteSelection;

            public ulong ByteSelectionStart => _byteSelectionStart;

            public ulong ByteSelectionEnd => _byteSelectionEnd;

            public object? this[int index]
            {
                get
                {
                    if (_cache.TryGetValue(index, out MemoryRow? cached))
                    {
                        return cached;
                    }

                    MemoryRow row = BuildRow(index);
                    if (_cache.Count >= 4096)
                    {
                        _cache.Clear();
                    }

                    _cache[index] = row;
                    return row;
                }
                set => throw new NotSupportedException();
            }

            int IList.Add(object? value) => throw new NotSupportedException();

            void IList.Clear() => throw new NotSupportedException();

            void IList.Insert(int index, object? value) => throw new NotSupportedException();

            void IList.Remove(object? value) => throw new NotSupportedException();

            void IList.RemoveAt(int index) => throw new NotSupportedException();

            public ulong GetAddress(int index)
            {
                MemorySegment segment = FindSegment(index);
                long local = (long)index - segment.FirstRow;
                return segment.BaseAddress + (ulong)local * (ulong)_rowLength;
            }

            public int GetRowIndex(ulong address)
            {
                foreach (MemorySegment segment in _segments)
                {
                    if (address >= segment.BaseAddress
                        && address < segment.BaseAddress + segment.Size)
                    {
                        long offset = (long)(address - segment.BaseAddress);
                        int row = segment.FirstRow + (int)(offset / _rowLength);
                        return row < segment.FirstRow + segment.RowCount ? row : -1;
                    }
                }

                return -1;
            }

            /// <summary>地址是否落在某个已提交区域内（反汇编超链接的有效性判定）。</summary>
            public bool IsAddressValid(ulong address)
            {
                foreach (MemorySegment segment in _segments)
                {
                    if (address >= segment.BaseAddress
                        && address < segment.BaseAddress + segment.Size)
                    {
                        return true;
                    }
                }

                return false;
            }

            public int IndexOf(object? value) =>
                value is MemoryRow row ? row.RowIndex : -1;

            public bool Contains(object? value) => value is MemoryRow;

            public void CopyTo(Array array, int index)
            {
                for (int row = 0; row < _count && index + row < array.Length; row++)
                {
                    array.SetValue(this[row], index + row);
                }
            }

            public IEnumerator GetEnumerator()
            {
                for (int index = 0; index < _count; index++)
                {
                    yield return this[index];
                }
            }

            /// <summary>框选某一列（跨行时只框这一列）；同时清除数值选区。</summary>
            public void SetSelection(int column, int from, int to)
            {
                if (from > to)
                {
                    (from, to) = (to, from);
                }

                if (column == _selectionColumn && from == _selectionFrom && to == _selectionTo)
                {
                    return;
                }

                ClearByteSelection();
                ClearSelectionRange(_selectionFrom, _selectionTo);

                _selectionColumn = column < 0 ? -1 : column;
                _selectionFrom = column < 0 ? -1 : from;
                _selectionTo = column < 0 ? -1 : to;

                if (_selectionColumn >= 0)
                {
                    int start = Math.Max(0, _selectionFrom);
                    int end = Math.Min(_count - 1, _selectionTo);

                    for (int index = start; index <= end; index++)
                    {
                        if (_cache.TryGetValue(index, out MemoryRow? row))
                        {
                            row.SelectedColumn = _selectionColumn;
                        }
                    }
                }
            }

            /// <summary>清除整列框选（保留数值选区状态由调用方管理）。</summary>
            public void ClearColumnSelection()
            {
                ClearSelectionRange(_selectionFrom, _selectionTo);
                _selectionColumn = -1;
                _selectionFrom = -1;
                _selectionTo = -1;
            }

            /// <summary>设置数值（字节）选区：start / end 为字节地址（含端点）。</summary>
            public void SetByteSelection(ulong start, ulong end)
            {
                if (start > end)
                {
                    (start, end) = (end, start);
                }

                _hasByteSelection = true;
                _byteSelectionStart = start;
                _byteSelectionEnd = end;

                ClearColumnSelection();

                foreach (MemoryRow row in _cache.Values)
                {
                    ApplyByteSelection(row);
                }
            }

            /// <summary>清除数值选区。</summary>
            public void ClearByteSelection()
            {
                if (!_hasByteSelection)
                {
                    return;
                }

                _hasByteSelection = false;
                _byteSelectionStart = 0;
                _byteSelectionEnd = 0;

                foreach (MemoryRow row in _cache.Values)
                {
                    row.ApplyByteSelection(-1, -1);
                }
            }

            /// <summary>按行地址范围把数值选区映射到行内字节区间。</summary>
            private void ApplyByteSelection(MemoryRow row)
            {
                if (!_hasByteSelection || row.ByteCount == 0)
                {
                    row.ApplyByteSelection(-1, -1);
                    return;
                }

                ulong rowStart = row.Address;
                ulong rowEnd = row.Address + (ulong)(row.ByteCount - 1);
                if (_byteSelectionEnd < rowStart || _byteSelectionStart > rowEnd)
                {
                    row.ApplyByteSelection(-1, -1);
                    return;
                }

                int from = (int)(Math.Max(rowStart, _byteSelectionStart) - rowStart);
                int to = (int)(Math.Min(rowEnd, _byteSelectionEnd) - rowStart);
                row.ApplyByteSelection(from, to);
            }

            /// <summary>取某行某列的文本（复制用）。</summary>
            public string GetColumnText(int index, int column)
            {
                if (index < 0 || index >= _count || this[index] is not MemoryRow row)
                {
                    return string.Empty;
                }

                return column switch
                {
                    0 => row.AddressText,
                    1 => row.HexText,
                    2 => row.TextText,
                    _ => row.DisassemblyText,
                };
            }

            /// <summary>重新读取并刷新已显示的行（写入成功后调用）。</summary>
            public void RefreshRow(int index)
            {
                if (!_cache.TryGetValue(index, out MemoryRow? row))
                {
                    return;
                }

                MemorySegment segment = FindSegment(index);
                long local = (long)index - segment.FirstRow;
                ulong address = segment.BaseAddress + (ulong)local * (ulong)_rowLength;
                ulong remain = segment.BaseAddress + segment.Size - address;
                int count = (int)Math.Min((ulong)_rowLength, remain);

                row.Update(_readBytes(address, count));
                ApplyByteSelection(row);
            }

            private void ClearSelectionRange(int from, int to)
            {
                if (from < 0 || to < 0)
                {
                    return;
                }

                int start = Math.Max(0, from);
                int end = Math.Min(_count - 1, to);

                for (int index = start; index <= end; index++)
                {
                    if (_cache.TryGetValue(index, out MemoryRow? row))
                    {
                        row.SelectedColumn = -1;
                    }
                }
            }

            private MemoryRow BuildRow(int index)
            {
                MemorySegment segment = FindSegment(index);
                long local = (long)index - segment.FirstRow;
                ulong address = segment.BaseAddress + (ulong)local * (ulong)_rowLength;
                ulong remain = segment.BaseAddress + segment.Size - address;
                int count = (int)Math.Min((ulong)_rowLength, remain);

                byte[] bytes = _readBytes(address, count);
                var row = new MemoryRow(index, address, _columns, bytes, IsAddressValid)
                {
                    SelectedColumn = index >= _selectionFrom
                        && index <= _selectionTo
                        && _selectionColumn >= 0
                            ? _selectionColumn
                            : -1,
                };

                ApplyByteSelection(row);
                return row;
            }

            private MemorySegment FindSegment(int index)
            {
                int low = 0;
                int high = _segments.Count - 1;

                while (low <= high)
                {
                    int middle = (low + high) / 2;
                    MemorySegment segment = _segments[middle];

                    if (index < segment.FirstRow)
                    {
                        high = middle - 1;
                    }
                    else if (index >= segment.FirstRow + segment.RowCount)
                    {
                        low = middle + 1;
                    }
                    else
                    {
                        return segment;
                    }
                }

                return _segments[^1];
            }
        }

        // ------------------------------------------------------------------
        // 格式化
        // ------------------------------------------------------------------

        private static string FormatHex(byte[] bytes)
        {
            var builder = new StringBuilder(bytes.Length * 3);
            for (int index = 0; index < bytes.Length; index++)
            {
                if (index > 0)
                {
                    builder.Append(' ');
                }

                builder.Append(bytes[index].ToString("X2"));
            }

            return builder.ToString();
        }

        private static string FormatText(byte[] bytes)
        {
            var builder = new StringBuilder(bytes.Length);
            foreach (byte value in bytes)
            {
                builder.Append(value is >= 0x20 and <= 0x7E ? (char)value : '.');
            }

            return builder.ToString();
        }

        /// <summary>反汇编一行的字节（行内多条指令用「 ; 」连接）。</summary>
        private static string DisassembleRow(byte[] bytes, ulong address)
        {
            if (bytes.Length == 0)
            {
                return string.Empty;
            }

            var reader = new ByteArrayCodeReader(bytes);
            Iced.Intel.Decoder decoder = Iced.Intel.Decoder.Create(64, reader);
            decoder.IP = address;

            var formatter = new IntelFormatter();
            formatter.Options.UppercaseHex = true;
            var output = new StringOutput();
            var builder = new StringBuilder();

            ulong end = address + (ulong)bytes.Length;
            while (decoder.IP < end)
            {
                decoder.Decode(out Instruction instruction);
                if (instruction.Length == 0)
                {
                    break;
                }

                formatter.Format(instruction, output);
                if (builder.Length > 0)
                {
                    builder.Append(" ; ");
                }

                builder.Append(output.ToStringAndReset());
            }

            return builder.ToString();
        }

        /// <summary>把字节数换算成便于阅读的单位（B / KB / MB / GB）。</summary>
        private static string FormatSize(ulong bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double value = bytes;
            int unit = 0;

            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }

            return unit == 0
                ? $"{bytes} B"
                : string.Format(CultureInfo.InvariantCulture, "{0:0.#} {1}", value, units[unit]);
        }

        private static bool TryParsePid(string? text, out uint processId) =>
            uint.TryParse(
                text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out processId)
            && processId != 0;

        private void SetStatus(string text)
        {
            StatusText.Text = text;
        }
    }
}
