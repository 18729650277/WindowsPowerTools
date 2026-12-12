using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;
using WindowsPowerTools.Services;

namespace WindowsPowerTools.Controls
{
    /// <summary>列表列定义。</summary>
    public sealed class ColumnSpec
    {
        /// <summary>列唯一标识（行单元格与排序都按它取值）。</summary>
        public string Key { get; init; } = string.Empty;

        /// <summary>表头文案的本地化 Key。</summary>
        public string HeaderKey { get; init; } = string.Empty;

        /// <summary>默认列宽（px）。</summary>
        public double DefaultWidth { get; init; } = 120;

        /// <summary>最小列宽（px）。</summary>
        public double MinWidth { get; init; } = 56;

        /// <summary>是否允许点击排序。</summary>
        public bool CanSort { get; init; } = true;
    }

    /// <summary>Delete 键事件参数：<see cref="UseDriver"/> 表示按下了 Ctrl（改用内核驱动操作）。</summary>
    public sealed class ColumnDeleteEventArgs : EventArgs
    {
        public bool UseDriver { get; init; }
    }

    /// <summary>行事件参数：命中的行数据、行元素（用于定位右键菜单）、鼠标位置。</summary>
    public sealed class ColumnRowEventArgs : EventArgs
    {
        public object Item { get; init; } = null!;

        public FrameworkElement? Anchor { get; init; }

        /// <summary>鼠标屏幕坐标。</summary>
        public PointInt32 Position { get; init; }

        /// <summary>鼠标相对列表控件的坐标（用于把菜单弹在鼠标位置）。</summary>
        public Windows.Foundation.Point RelativePosition { get; init; }
    }

    /// <summary>
    /// 通用列式列表：表头支持点击排序（升序 / 降序 / 取消）、拖动调整列顺序、
    /// 拖动右缘调整列宽，并把列顺序 / 宽度 / 排序状态持久化到设置文件。
    /// 行内容由调用方通过 <see cref="CellFactory"/> 生成。
    /// </summary>
    public sealed class ColumnListView : UserControl
    {
        private const double RowHeight = 34;
        private const double HeaderHeight = 30;
        private const double DragThreshold = 10;

        private sealed class ColumnState
        {
            public ColumnSpec Spec { get; init; } = null!;

            public double Width { get; set; }

            public Grid? HeaderCell { get; set; }

            public string Key => Spec.Key;

            public double MinWidth => Spec.MinWidth;
        }

        private sealed class SortComparer : IComparer<IComparable?>
        {
            public static readonly SortComparer Instance = new();

            public int Compare(IComparable? x, IComparable? y)
            {
                if (x is null && y is null)
                {
                    return 0;
                }

                if (x is null)
                {
                    return 1;
                }

                if (y is null)
                {
                    return -1;
                }

                try
                {
                    return Comparer<object>.Default.Compare(x, y);
                }
                catch
                {
                    return 0;
                }
            }
        }

        private sealed class RowFactory : IElementFactory
        {
            private readonly ColumnListView _owner;

            public RowFactory(ColumnListView owner) => _owner = owner;

            public UIElement GetElement(ElementFactoryGetArgs args) => _owner.CreateRow(args.Data);

            public void RecycleElement(ElementFactoryRecycleArgs args)
            {
                // 行元素不复用：重建行时直接丢弃，避免残留旧数据
            }
        }

        private static Brush? _dividerBrush;
        private static Brush? _indicatorBrush;
        private static InputSystemCursor? _resizeCursor;

        private static Brush DividerBrush => _dividerBrush ??= new SolidColorBrush(
            Microsoft.UI.ColorHelper.FromArgb(0x30, 0x80, 0x80, 0x80));

        private static Brush IndicatorBrush => _indicatorBrush ??= new SolidColorBrush(
            Microsoft.UI.ColorHelper.FromArgb(0xFF, 0x00, 0x78, 0xD4));

        /// <summary>左右箭头光标（缓存实例，避免每次移动都创建）。</summary>
        private static InputSystemCursor? ResizeCursor
        {
            get
            {
                if (_resizeCursor is null)
                {
                    try
                    {
                        _resizeCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
                    }
                    catch
                    {
                        // 某些系统上光标不可用，不影响拖动调整列宽
                    }
                }

                return _resizeCursor;
            }
        }

        private static Brush? _hoverBrush;
        private static Brush? _selectedBrush;

        private static Brush HoverBrush => _hoverBrush ??= new SolidColorBrush(
            Microsoft.UI.ColorHelper.FromArgb(0x18, 0x80, 0x80, 0x80));

        private static Brush SelectedBrush => _selectedBrush ??= new SolidColorBrush(
            Microsoft.UI.ColorHelper.FromArgb(0x45, 0x00, 0x78, 0xD4));

        private static Brush TransparentBrush { get; } = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        private readonly Grid _headerHost;
        private readonly StackPanel _headerPanel;
        private readonly TranslateTransform _headerOffset = new();
        private readonly Border _dropIndicator;
        private readonly ScrollViewer _listScroll;
        private readonly ItemsRepeater _repeater;
        private readonly Border _marqueeBorder;
        private readonly List<ColumnState> _columns = new();
        private readonly List<Border> _realizedRows = new();

        private List<object> _source = new();
        private List<object> _sorted = new();
        private string _sortKey = string.Empty;
        private bool _sortDescending;
        private object? _selected;

        /// <summary>当前多选项（SelectedItem 是其中最后点击的那一项）。</summary>
        private readonly HashSet<object> _selectedItems = new();

        /// <summary>Shift 连选的起点。</summary>
        private object? _selectionAnchor;

        /// <summary>重建前选中行相对视口顶部的距离（NaN 表示无需保持位置）。</summary>
        private double _selectedAnchor = double.NaN;
        private string _preferenceKey = string.Empty;

        // 表头拖拽状态：按下的列、是否在调宽 / 调序、按下时的表头内容坐标
        private ColumnState? _pressColumn;
        private bool _headerResizing;
        private bool _headerDragging;
        private double _pressContentX;
        private double _resizeStartWidth;
        private int _dropIndex = -1;

        // 选框状态：起点 / 当前点、是否已越过阈值、是否抑制本次行点击
        private Windows.Foundation.Point _marqueeStart;
        private Windows.Foundation.Point _marqueeCurrent;
        private bool _marqueeArmed;
        private bool _marqueeActive;
        private bool _suppressTap;

        /// <summary>上次通知过的可见区间（起点 / 终点索引），避免滚动时重复通知。</summary>
        private int _visibleStart = -1;
        private int _visibleEnd = -1;

        /// <summary>已请求滚动到某一行：重建行后的滚动位置恢复要让位给这个请求。</summary>
        private bool _bringIntoViewPending;

        public ColumnListView()
        {
            // 可以被聚焦：点击行后 Ctrl+A / Delete 等按键才能落到列表上
            IsTabStop = true;
            AddHandler(KeyDownEvent, new KeyEventHandler(OnListKeyDown), true);

            _headerPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                RenderTransform = _headerOffset,
            };

            _dropIndicator = new Border
            {
                Width = 2,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Stretch,
                Background = IndicatorBrush,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed,
            };

            // 表头不再放在 ScrollViewer 里：避免滚动容器抢走指针捕获导致列宽拖不动，
            // 改为用一个裁剪容器 + 平移变换跟随列表水平滚动
            _headerHost = new Grid
            {
                Height = HeaderHeight,
                Background = TransparentBrush,
            };
            _headerHost.Children.Add(_headerPanel);
            _headerHost.Children.Add(_dropIndicator);
            _headerHost.SizeChanged += (_, e) =>
            {
                _headerHost.Clip = new RectangleGeometry
                {
                    Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height),
                };
            };

            // 指针事件挂在控件自身并启用 handledEventsToo：不依赖表头容器的命中测试，
            // 也不会被行元素 / 滚动容器提前吞掉事件
            AddHandler(PointerPressedEvent, new PointerEventHandler(OnHeaderPointerPressed), true);
            AddHandler(PointerMovedEvent, new PointerEventHandler(OnHeaderPointerMoved), true);
            AddHandler(PointerReleasedEvent, new PointerEventHandler(OnHeaderPointerReleased), true);
            AddHandler(PointerCaptureLostEvent, new PointerEventHandler((_, _) =>
            {
                EndHeaderInteraction();
                EndMarquee();
            }), true);
            AddHandler(PointerExitedEvent, new PointerEventHandler((_, _) =>
            {
                if (!_headerResizing && !_headerDragging)
                {
                    ProtectedCursor = null;
                }
            }), true);

            _repeater = new ItemsRepeater
            {
                Layout = new StackLayout(),
                ItemTemplate = new RowFactory(this),
                HorizontalAlignment = HorizontalAlignment.Left,
            };

            _listScroll = new ScrollViewer
            {
                Content = _repeater,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollMode = ScrollMode.Enabled,
                VerticalScrollMode = ScrollMode.Enabled,
            };

            // 表头跟随列表水平滚动
            _listScroll.ViewChanged += (_, _) =>
            {
                double offset = _listScroll.HorizontalOffset;
                if (Math.Abs(_headerOffset.X + offset) > 0.5)
                {
                    _headerOffset.X = -offset;
                }

                NotifyVisibleItemsChanged();

                // 滚轮滚动时选框位置不变，但框住的行会变化，需要重新计算选中
                if (_marqueeActive)
                {
                    ApplyMarqueeFrame();
                }
            };

            // 窗口尺寸变化（如切换标签页、最大化）也会改变可见范围
            _listScroll.SizeChanged += (_, _) => NotifyVisibleItemsChanged();

            // 选框视觉：淡蓝色半透明填充 + 蓝色边框，覆盖在列表上方但不参与命中测试
            _marqueeBorder = new Border
            {
                Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0x33, 0x33, 0x99, 0xFF)),
                BorderBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0xCC, 0x33, 0x99, 0xFF)),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed,
            };

            var root = new Grid { RowSpacing = 2 };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.Children.Add(_headerHost);
            Grid.SetRow(_listScroll, 1);
            root.Children.Add(_listScroll);
            Grid.SetRow(_marqueeBorder, 1);
            root.Children.Add(_marqueeBorder);
            Content = root;
        }

        /// <summary>由行内容生成单元格（按列 Key 区分）。</summary>
        public Func<object, string, FrameworkElement>? CellFactory { get; set; }

        /// <summary>排序取值：返回该行在指定列上的可比较值（null 排最后）。</summary>
        public Func<object, string, IComparable?>? SortValueSelector { get; set; }

        /// <summary>固定分组（返回值小的排前面，如置顶窗口）。</summary>
        public Func<object, int>? PinGroupSelector { get; set; }

        /// <summary>当前选中行（多选时为最后点击的那一项）。</summary>
        public object? SelectedItem
        {
            get => _selected;
            set => SetSingleSelection(value);
        }

        /// <summary>当前全部选中行（按选中顺序无关；调用方通常只关心集合内容）。</summary>
        public IReadOnlyList<object> SelectedItems => _selectedItems.ToList();

        /// <summary>选中项数量。</summary>
        public int SelectedCount => _selectedItems.Count;

        /// <summary>全选当前显示的所有行（Ctrl+A）。</summary>
        public void SelectAll()
        {
            if (_sorted.Count == 0)
            {
                return;
            }

            _selectedItems.Clear();
            foreach (object item in _sorted)
            {
                _selectedItems.Add(item);
            }

            _selected = _sorted[^1];
            _selectionAnchor ??= _sorted[0];
            UpdateSelectionVisuals();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>当前显示的行（已排序）。</summary>
        public IReadOnlyList<object> Items => _sorted;

        public event EventHandler? SelectionChanged;

        /// <summary>按下了 Delete（<see cref="ColumnDeleteEventArgs.UseDriver"/> 为 true 表示 Ctrl+Delete）。</summary>
        public event EventHandler<ColumnDeleteEventArgs>? DeleteRequested;

        public event EventHandler<ColumnRowEventArgs>? ItemDoubleTapped;

        public event EventHandler<ColumnRowEventArgs>? ItemRightTapped;

        /// <summary>可见区间发生变化（滚动 / 尺寸变化 / 数据重建后），用于按需加载视口内数据。</summary>
        public event EventHandler? VisibleItemsChanged;

        /// <summary>
        /// 初始化列：套用持久化的列顺序 / 宽度 / 排序状态。
        /// 必须在设置 <see cref="CellFactory"/> 与 <see cref="SortValueSelector"/> 之后、
        /// 第一次 <see cref="SetItems"/> 之前调用。
        /// </summary>
        public void Initialize(string preferenceKey, IReadOnlyList<ColumnSpec> columns)
        {
            _preferenceKey = preferenceKey;

            _columns.Clear();
            foreach (ColumnSpec spec in columns)
            {
                _columns.Add(new ColumnState { Spec = spec, Width = Math.Max(spec.MinWidth, spec.DefaultWidth) });
            }

            LoadPreferences();
            RebuildHeader();
        }

        /// <summary>整体替换数据源（排序后重建行）。</summary>
        public void SetItems(IReadOnlyList<object> items)
        {
            _source = items as List<object> ?? items.ToList();

            SortAndApply();

            // 已消失的行从选中集合里剔除；选中项全部消失时清空
            int removed = _selectedItems.RemoveWhere(item => !_sorted.Contains(item));
            if (removed > 0)
            {
                if (_selected is not null && !_selectedItems.Contains(_selected))
                {
                    _selected = _selectedItems.LastOrDefault();
                }

                if (_selected is null)
                {
                    _selectionAnchor = null;
                }

                UpdateSelectionVisuals();
                SelectionChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>按当前排序重新生成所有行（外部数据变化，如图标 / 语言切换后调用）。</summary>
        public void RebuildRows() => RefreshRows();

        /// <summary>语言切换后刷新表头文案。</summary>
        public void ApplyLanguage()
        {
            RebuildHeader();
            RefreshRows();
        }

        /// <summary>把指定行滚动到可见区域。</summary>
        public void ScrollIntoView(object item)
        {
            int index = _sorted.IndexOf(item);
            if (index < 0)
            {
                return;
            }

            try
            {
                _bringIntoViewPending = true;
                _repeater.GetOrCreateElement(index)?.StartBringIntoView();
            }
            catch
            {
                // 列表尚未完成布局时忽略
            }
        }

        /// <summary>把指定行滚动到视口垂直居中（用于从其他页面跳转定位）。</summary>
        public void CenterIntoView(object item)
        {
            if (_sorted.IndexOf(item) < 0)
            {
                return;
            }

            // 刚切换页面时列表可能还没测量，等本轮布局完成后再按行高计算居中位置
            _bringIntoViewPending = true;
            DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    _listScroll.UpdateLayout();

                    int index = _sorted.IndexOf(item);
                    if (index < 0)
                    {
                        return;
                    }

                    double viewport = _listScroll.ViewportHeight;
                    if (viewport <= 0)
                    {
                        return;
                    }

                    double target = index * RowHeight - Math.Max(0, (viewport - RowHeight) / 2);
                    double maxOffset = Math.Max(0, _listScroll.ScrollableHeight);
                    _listScroll.ChangeView(null, Math.Clamp(target, 0, maxOffset), null, true);
                }
                catch
                {
                    // 列表尚未完成布局时忽略
                }
                finally
                {
                    _bringIntoViewPending = false;
                }
            });
        }

        /// <summary>
        /// 当前视口内的行（上下各多带两行做缓冲）。布局尚未完成时返回开头的一小批，
        /// 等 <see cref="VisibleItemsChanged"/> 触发后会再取一次。
        /// </summary>
        public IReadOnlyList<object> GetVisibleItems()
        {
            if (_sorted.Count == 0)
            {
                return Array.Empty<object>();
            }

            double viewport = _listScroll.ViewportHeight;
            if (viewport <= 0)
            {
                viewport = ActualHeight - HeaderHeight;
            }

            if (viewport <= 0)
            {
                return _sorted.Take(Math.Min(_sorted.Count, 40)).ToList();
            }

            double offset = _listScroll.VerticalOffset;
            int start = Math.Max(0, (int)(offset / RowHeight) - 2);
            int end = Math.Min(_sorted.Count - 1, (int)Math.Ceiling((offset + viewport) / RowHeight) + 2);

            var result = new List<object>(end - start + 1);
            for (int i = start; i <= end; i++)
            {
                result.Add(_sorted[i]);
            }

            return result;
        }

        private void NotifyVisibleItemsChanged()
        {
            if (_sorted.Count == 0)
            {
                _visibleStart = -1;
                _visibleEnd = -1;
                return;
            }

            double viewport = _listScroll.ViewportHeight;
            if (viewport <= 0)
            {
                return;
            }

            double offset = _listScroll.VerticalOffset;
            int start = Math.Max(0, (int)(offset / RowHeight) - 2);
            int end = Math.Min(_sorted.Count - 1, (int)Math.Ceiling((offset + viewport) / RowHeight) + 2);

            if (start == _visibleStart && end == _visibleEnd)
            {
                return;
            }

            _visibleStart = start;
            _visibleEnd = end;
            VisibleItemsChanged?.Invoke(this, EventArgs.Empty);
        }

        // ------------------------------------------------------------------
        // 表头
        // ------------------------------------------------------------------

        private void RebuildHeader()
        {
            _headerPanel.Children.Clear();

            foreach (ColumnState column in _columns)
            {
                var cell = new Grid
                {
                    Width = column.Width,
                    Height = HeaderHeight,
                    Background = TransparentBrush,
                };
                column.HeaderCell = cell;

                if (column.Spec.CanSort)
                {
                    cell.Children.Add(new TextBlock
                    {
                        Text = _sortKey != column.Key ? string.Empty : (_sortDescending ? "\u25BC" : "\u25B2"),
                        FontSize = 8,
                        Opacity = 0.8,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 8, 0),
                        IsHitTestVisible = false,
                    });
                }

                cell.Children.Add(new TextBlock
                {
                    Text = Localization.T(
                        column.Spec.HeaderKey.Length == 0 ? column.Spec.Key : column.Spec.HeaderKey),
                    FontSize = 12,
                    Opacity = 0.72,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 20, 0),
                    IsHitTestVisible = false,
                });

                // 最右缘的 1px 分隔线，提示这里可以拖动调整列宽
                cell.Children.Add(new Border
                {
                    Width = 1,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Background = DividerBrush,
                    IsHitTestVisible = false,
                });

                ToolTipService.SetToolTip(cell, Localization.T("ColumnHeaderTooltip"));
                _headerPanel.Children.Add(cell);
            }
        }

        // ------------------------------------------------------------------
        // 表头拖拽：右缘调宽，其余区域拖动调整列顺序
        // ------------------------------------------------------------------

        private const double ResizeZone = 8;

        /// <summary>把控件坐标换算成表头内容坐标（抵消水平滚动）。</summary>
        private double GetHeaderContentX(Windows.Foundation.Point position)
            => position.X - _headerOffset.X;

        private ColumnState? HitTestColumn(double contentX, out double rightEdge)
        {
            double left = 0;
            foreach (ColumnState column in _columns)
            {
                double right = left + column.Width;
                if (contentX >= left && contentX < right)
                {
                    rightEdge = right;
                    return column;
                }

                left = right;
            }

            rightEdge = left;
            return null;
        }

        private void OnHeaderPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var point = e.GetCurrentPoint(this);

            // 列表区域：任意位置按下左键即准备绘制选框（滚动条区域除外）
            if (point.Position.Y > HeaderHeight)
            {
                if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse &&
                    point.Properties.IsLeftButtonPressed &&
                    TryGetListViewport(out Windows.Foundation.Rect viewport) &&
                    viewport.Contains(point.Position))
                {
                    _suppressTap = false;
                    _marqueeStart = point.Position;
                    _marqueeCurrent = point.Position;
                    _marqueeArmed = true;
                    _marqueeActive = false;
                }

                return;
            }

            if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse
                && !point.Properties.IsLeftButtonPressed)
            {
                return;
            }

            double contentX = GetHeaderContentX(point.Position);
            ColumnState? column = HitTestColumn(contentX, out double rightEdge);
            if (column is null)
            {
                return;
            }

            _pressColumn = column;
            _pressContentX = contentX;
            _resizeStartWidth = column.Width;
            _headerResizing = contentX >= rightEdge - ResizeZone;
            _headerDragging = false;
            _dropIndex = -1;
            CapturePointer(e.Pointer);
            e.Handled = true;
        }

        private void OnHeaderPointerMoved(object sender, PointerRoutedEventArgs e)
        {
            var point = e.GetCurrentPoint(this);
            double contentX = GetHeaderContentX(point.Position);

            if (_pressColumn is null)
            {
                if (_marqueeArmed || _marqueeActive)
                {
                    if (!point.Properties.IsLeftButtonPressed)
                    {
                        EndMarquee();
                    }
                    else
                    {
                        UpdateMarquee(e, point);
                    }

                    // 仅框选进行中才拦截事件；尚未越过阈值时保持普通点击行为
                    e.Handled = _marqueeActive;
                    return;
                }

                if (point.Position.Y > HeaderHeight)
                {
                    ProtectedCursor = null;
                    return;
                }

                // 悬停在列右缘时显示左右箭头光标，便于发现可以拖宽
                ColumnState? hover = HitTestColumn(contentX, out double rightEdge);
                ProtectedCursor =
                    hover is not null && contentX >= rightEdge - ResizeZone ? ResizeCursor : null;
                return;
            }

            if (_headerResizing)
            {
                ResizeColumn(_pressColumn, _resizeStartWidth + (contentX - _pressContentX));
                e.Handled = true;
                return;
            }

            if (!_headerDragging && Math.Abs(contentX - _pressContentX) < 4)
            {
                return;
            }

            if (!_headerDragging)
            {
                _headerDragging = true;
                if (_pressColumn.HeaderCell is not null)
                {
                    _pressColumn.HeaderCell.Opacity = 0.45;
                }
            }

            UpdateDropIndicator(contentX);
            e.Handled = true;
        }

        /// <summary>按列中点计算插入位置，并在该位置显示一条竖向指示线。</summary>
        private void UpdateDropIndicator(double contentX)
        {
            double left = 0;
            int index = _columns.Count;
            for (int i = 0; i < _columns.Count; i++)
            {
                double right = left + _columns[i].Width;
                if (contentX < left + (right - left) / 2)
                {
                    index = i;
                    break;
                }

                left = right;
            }

            // 落在源列自身的两个间隙时不必显示指示线
            int source = _pressColumn is null ? -1 : _columns.IndexOf(_pressColumn);
            if (source >= 0 && (index == source || index == source + 1))
            {
                _dropIndicator.Visibility = Visibility.Collapsed;
                _dropIndex = -1;
                return;
            }

            double boundary = 0;
            for (int i = 0; i < index; i++)
            {
                boundary += _columns[i].Width;
            }

            _dropIndicator.Margin = new Thickness(boundary + _headerOffset.X, 0, 0, 0);
            _dropIndicator.Visibility = Visibility.Visible;
            _dropIndex = index;
        }

        private void OnHeaderPointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (_marqueeActive)
            {
                // 松开时按最终位置再框一次，避免最后一小段移动没有计入
                _marqueeCurrent = e.GetCurrentPoint(this).Position;
                ApplyMarqueeFrame();
                EndMarquee();
                ReleasePointerCapture(e.Pointer);
                e.Handled = true;
            }
            else if (_marqueeArmed)
            {
                // 没有越过阈值：当作普通点击，不拦截事件，让行点击正常生效
                _marqueeArmed = false;
            }

            if (_pressColumn is null)
            {
                return;
            }

            ColumnState column = _pressColumn;
            int dropIndex = _dropIndex;
            bool dragging = _headerDragging;
            bool resizing = _headerResizing;

            EndHeaderInteraction();
            ReleasePointerCapture(e.Pointer);

            if (dragging)
            {
                if (dropIndex >= 0)
                {
                    MoveColumnToIndex(_columns.IndexOf(column), dropIndex);
                }
            }
            else if (resizing)
            {
                SavePreferences();
            }
            else if (column.Spec.CanSort)
            {
                CycleSort(column);
            }

            e.Handled = true;
        }

        /// <summary>结束拖拽并恢复表头视觉状态。</summary>
        private void EndHeaderInteraction()
        {
            if (_pressColumn?.HeaderCell is not null)
            {
                _pressColumn.HeaderCell.Opacity = 1;
            }

            _pressColumn = null;
            _headerResizing = false;
            _headerDragging = false;
            _dropIndex = -1;
            _dropIndicator.Visibility = Visibility.Collapsed;
            ProtectedCursor = null;
        }

        private void CycleSort(ColumnState column)
        {
            if (_sortKey != column.Key)
            {
                _sortKey = column.Key;
                _sortDescending = false;
            }
            else if (!_sortDescending)
            {
                _sortDescending = true;
            }
            else
            {
                _sortKey = string.Empty;
                _sortDescending = false;
            }

            SortAndApply();
            RebuildHeader();
            SavePreferences();
        }

        private void MoveColumnToIndex(int from, int to)
        {
            if (from < 0 || from >= _columns.Count || to < 0 || to > _columns.Count)
            {
                return;
            }

            // to 是插入点（在原列表中的间隙编号），移除源列后索引要相应前移
            if (to > from)
            {
                to--;
            }

            if (to == from)
            {
                return;
            }

            ColumnState moved = _columns[from];
            _columns.RemoveAt(from);
            _columns.Insert(Math.Min(to, _columns.Count), moved);

            RebuildHeader();
            RefreshRows();
            SavePreferences();
        }

        private void ResizeColumn(ColumnState column, double width)
        {
            column.Width = Math.Max(column.MinWidth, width);

            if (column.HeaderCell is not null)
            {
                column.HeaderCell.Width = column.Width;
            }

            int index = _columns.IndexOf(column);
            if (index < 0)
            {
                return;
            }

            foreach (Border row in _realizedRows)
            {
                if (row.Child is Grid grid && index < grid.ColumnDefinitions.Count)
                {
                    grid.ColumnDefinitions[index].Width = new GridLength(column.Width);
                }
            }
        }

        // ------------------------------------------------------------------
        // 排序与行
        // ------------------------------------------------------------------

        private void SortAndApply()
        {
            // 排序会改变行序：先记下选中行在视口中的位置，重建后放回原处
            _selectedAnchor = CaptureSelectedAnchor();

            IEnumerable<object> query = _source;

            if (PinGroupSelector is not null)
            {
                query = query.OrderBy(PinGroupSelector);
            }

            if (_sortKey.Length > 0 && SortValueSelector is not null)
            {
                Func<object, IComparable?> selector = item => SortValueSelector(item, _sortKey);
                query = _sortDescending
                    ? query.OrderByDescending(selector, SortComparer.Instance)
                    : query.OrderBy(selector, SortComparer.Instance);
            }

            _sorted = query.ToList();
            RefreshRows();
        }

        /// <summary>选中行当前相对视口顶部的位置；不在视口内时返回 NaN。</summary>
        private double CaptureSelectedAnchor()
        {
            if (_selected is null)
            {
                return double.NaN;
            }

            int index = _sorted.IndexOf(_selected);
            if (index < 0)
            {
                return double.NaN;
            }

            double viewport = _listScroll.ViewportHeight;
            double offset = _listScroll.VerticalOffset;
            double top = index * RowHeight;
            if (viewport <= 0 || top + RowHeight <= offset || top >= offset + viewport)
            {
                return double.NaN;
            }

            return top - offset;
        }

        private void RefreshRows()
        {
            _realizedRows.Clear();

            // 重建行会让滚动位置回到顶部：先记下来，布局完成后恢复
            double offset = _listScroll.VerticalOffset;
            double selectedAnchor = _selectedAnchor;
            _selectedAnchor = double.NaN;

            _repeater.ItemsSource = null;
            _repeater.ItemsSource = _sorted;

            _visibleStart = -1;
            _visibleEnd = -1;

            // 行元素在布局后才创建，选择高亮 / 滚动恢复 / 可见区间延后一轮处理
            DispatcherQueue.TryEnqueue(() =>
            {
                // 如果这次重建后紧接着要滚动到某一行，就不要恢复旧位置，否则会把目标行顶掉
                bool bringIntoView = _bringIntoViewPending;
                _bringIntoViewPending = false;

                if (!bringIntoView)
                {
                    int selectedIndex = _selected is null ? -1 : _sorted.IndexOf(_selected);
                    if (!double.IsNaN(selectedAnchor) && selectedIndex >= 0)
                    {
                        // 选中行保持原来的屏幕位置（行序变化 / 上方增删行时补偿滚动）
                        _listScroll.UpdateLayout();
                        double target = selectedIndex * RowHeight - selectedAnchor;
                        double maxOffset = Math.Max(0, _listScroll.ScrollableHeight);
                        _listScroll.ChangeView(null, Math.Clamp(target, 0, maxOffset), null, true);
                    }
                    else if (offset > 0.5)
                    {
                        // 强制完成一轮布局，否则 ChangeView 可能被尚未更新的内容高度裁回 0
                        _listScroll.UpdateLayout();
                        _listScroll.ChangeView(null, offset, null, true);
                    }
                }

                UpdateSelectionVisuals();
                NotifyVisibleItemsChanged();
            });
        }

        private UIElement CreateRow(object? data)
        {
            var row = new Border
            {
                Height = RowHeight,
                CornerRadius = new CornerRadius(4),
                Background = TransparentBrush,
                Tag = data,
            };

            var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
            for (int i = 0; i < _columns.Count; i++)
            {
                ColumnState column = _columns[i];
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(column.Width) });

                if (CellFactory is null || data is null)
                {
                    continue;
                }

                try
                {
                    FrameworkElement cell = CellFactory(data, column.Key);
                    cell.Margin = new Thickness(8, 0, 8, 0);
                    cell.VerticalAlignment = VerticalAlignment.Center;
                    Grid.SetColumn(cell, i);
                    grid.Children.Add(cell);
                }
                catch
                {
                    // 单行单元格生成失败不影响整张列表
                }
            }

            row.Child = grid;

            // 行元素是延迟创建的：创建时套用当前选中状态，滚动到选中行时才不会缺少高亮
            if (IsItemSelected(data))
            {
                row.Background = SelectedBrush;
            }

            row.PointerEntered += (_, _) =>
            {
                if (!IsItemSelected(row.Tag))
                {
                    row.Background = HoverBrush;
                }
            };
            row.PointerExited += (_, _) =>
            {
                if (!IsItemSelected(row.Tag))
                {
                    row.Background = TransparentBrush;
                }
            };
            row.Tapped += (_, e) =>
            {
                // 刚结束框选：抑制松手补发的点击，避免覆盖框选结果
                if (_suppressTap)
                {
                    _suppressTap = false;
                    e.Handled = true;
                    return;
                }

                if (row.Tag is not null)
                {
                    // Ctrl 切换单项，Shift 连选一段，普通点击单选
                    if (IsShiftDown() && _selectionAnchor is not null)
                    {
                        SelectRange(_selectionAnchor, row.Tag);
                    }
                    else if (IsControlDown())
                    {
                        ToggleSelection(row.Tag);
                    }
                    else
                    {
                        SetSingleSelection(row.Tag);
                    }

                    // 把焦点交给列表，之后 Ctrl+A / Delete 才有响应
                    Focus(FocusState.Pointer);
                }

                e.Handled = false;
            };
            row.DoubleTapped += (_, e) =>
            {
                if (row.Tag is not null)
                {
                    if (!IsItemSelected(row.Tag))
                    {
                        SetSingleSelection(row.Tag);
                    }
                    else
                    {
                        _selected = row.Tag;
                    }

                    ItemDoubleTapped?.Invoke(this, new ColumnRowEventArgs
                    {
                        Item = row.Tag,
                        Anchor = row,
                        Position = GetCursorPosition(),
                        RelativePosition = e.GetPosition(this),
                    });
                }

                e.Handled = true;
            };
            row.RightTapped += (_, e) =>
            {
                if (row.Tag is not null)
                {
                    // 右键点在未选中的行上时先单选中它；点在已选中的行上保持多选
                    if (!IsItemSelected(row.Tag))
                    {
                        SetSingleSelection(row.Tag);
                    }
                    else
                    {
                        _selected = row.Tag;
                    }

                    ItemRightTapped?.Invoke(this, new ColumnRowEventArgs
                    {
                        Item = row.Tag,
                        Anchor = row,
                        Position = GetCursorPosition(),
                        RelativePosition = e.GetPosition(this),
                    });
                }

                e.Handled = true;
            };

            _realizedRows.Add(row);
            return row;
        }

        // ------------------------------------------------------------------
        // 选择
        // ------------------------------------------------------------------

        private bool IsItemSelected(object? item) => item is not null && _selectedItems.Contains(item);

        /// <summary>单选：清空其他选中项。</summary>
        private void SetSingleSelection(object? item)
        {
            bool changed = _selectedItems.Count != (item is null ? 0 : 1)
                || (item is not null && !_selectedItems.Contains(item));

            _selectedItems.Clear();
            if (item is not null)
            {
                _selectedItems.Add(item);
            }

            _selected = item;
            _selectionAnchor = item;

            if (changed)
            {
                UpdateSelectionVisuals();
                SelectionChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>Ctrl+点击：切换单项的选中状态。</summary>
        private void ToggleSelection(object item)
        {
            if (_selectedItems.Add(item))
            {
                _selected = item;
            }
            else
            {
                _selectedItems.Remove(item);
                if (ReferenceEquals(_selected, item))
                {
                    _selected = _selectedItems.LastOrDefault();
                }
            }

            _selectionAnchor = item;
            UpdateSelectionVisuals();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Shift+点击：选中起点到终点之间的所有行。</summary>
        private void SelectRange(object from, object to)
        {
            int start = _sorted.IndexOf(from);
            int end = _sorted.IndexOf(to);
            if (start < 0 || end < 0)
            {
                SetSingleSelection(to);
                return;
            }

            if (start > end)
            {
                (start, end) = (end, start);
            }

            _selectedItems.Clear();
            for (int i = start; i <= end; i++)
            {
                _selectedItems.Add(_sorted[i]);
            }

            _selected = to;
            UpdateSelectionVisuals();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>列表按键：Ctrl+A 全选，Delete 结束 / 关闭 / 废除，Ctrl+Delete 改用驱动。</summary>
        private void OnListKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.A && IsControlDown())
            {
                SelectAll();
                e.Handled = true;
                return;
            }

            if (e.Key == VirtualKey.Delete)
            {
                if (_selectedItems.Count == 0)
                {
                    return;
                }

                DeleteRequested?.Invoke(this, new ColumnDeleteEventArgs { UseDriver = IsControlDown() });
                e.Handled = true;
            }
        }

        private static bool IsControlDown() =>
            (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
                & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;

        private static bool IsShiftDown() =>
            (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;

        private void UpdateSelectionVisuals()
        {
            foreach (Border row in _realizedRows)
            {
                row.Background = IsItemSelected(row.Tag) ? SelectedBrush : TransparentBrush;
            }
        }

        // ------------------------------------------------------------------
        // 偏好读写
        // ------------------------------------------------------------------

        private void LoadPreferences()
        {
            if (string.IsNullOrEmpty(_preferenceKey))
            {
                return;
            }

            ColumnLayoutPreference preference = AppSettings.GetColumnLayout(_preferenceKey);
            if (preference.Columns.Count == 0)
            {
                return;
            }

            var ordered = new List<ColumnState>();
            foreach (ColumnPreference entry in preference.Columns)
            {
                ColumnState? column = _columns.FirstOrDefault(
                    c => string.Equals(c.Key, entry.Key, StringComparison.OrdinalIgnoreCase));
                if (column is null || ordered.Contains(column))
                {
                    continue;
                }

                column.Width = Math.Max(column.MinWidth, entry.Width);
                ordered.Add(column);
            }

            foreach (ColumnState column in _columns)
            {
                if (!ordered.Contains(column))
                {
                    ordered.Add(column);
                }
            }

            _columns.Clear();
            _columns.AddRange(ordered);

            if (!string.IsNullOrEmpty(preference.SortKey)
                && _columns.Any(c => c.Key == preference.SortKey && c.Spec.CanSort))
            {
                _sortKey = preference.SortKey;
                _sortDescending = preference.SortDescending;
            }
        }

        private void SavePreferences()
        {
            if (string.IsNullOrEmpty(_preferenceKey))
            {
                return;
            }

            var preference = new ColumnLayoutPreference
            {
                SortKey = _sortKey,
                SortDescending = _sortDescending,
            };

            foreach (ColumnState column in _columns)
            {
                preference.Columns.Add(new ColumnPreference { Key = column.Key, Width = column.Width });
            }

            AppSettings.SetColumnLayout(_preferenceKey, preference);
        }

        // ------------------------------------------------------------------
        // 鼠标位置
        // ------------------------------------------------------------------

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out NativePoint point);

        private static PointInt32 GetCursorPosition()
        {
            return GetCursorPos(out NativePoint point)
                ? new PointInt32(point.X, point.Y)
                : new PointInt32(0, 0);
        }

        // ------------------------------------------------------------------
        // 拖框多选
        // ------------------------------------------------------------------

        /// <summary>列表内容视口（不含滚动条）在控件坐标系中的位置。</summary>
        private bool TryGetListViewport(out Windows.Foundation.Rect viewport)
        {
            viewport = default;
            if (_listScroll.ActualWidth <= 0 || _listScroll.ActualHeight <= 0)
            {
                return false;
            }

            double width = _listScroll.ViewportWidth;
            double height = _listScroll.ViewportHeight;
            if (width <= 0 || height <= 0)
            {
                return false;
            }

            try
            {
                Windows.Foundation.Point origin = _listScroll.TransformToVisual(this)
                    .TransformPoint(new Windows.Foundation.Point(0, 0));
                viewport = new Windows.Foundation.Rect(origin.X, origin.Y, width, height);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>按下后移动超过阈值才真正进入框选，避免普通点击出现小框。</summary>
        private void UpdateMarquee(PointerRoutedEventArgs e, PointerPoint point)
        {
            if (!_marqueeActive)
            {
                double dx = point.Position.X - _marqueeStart.X;
                double dy = point.Position.Y - _marqueeStart.Y;
                if (dx * dx + dy * dy < DragThreshold * DragThreshold)
                {
                    return;
                }

                _marqueeArmed = false;
                _marqueeActive = true;
                _suppressTap = true;
                CapturePointer(e.Pointer);
            }

            _marqueeCurrent = point.Position;
            ApplyMarqueeFrame();
        }

        /// <summary>按起点 / 当前点更新选框视觉，并同步选中被框住的行。</summary>
        private void ApplyMarqueeFrame()
        {
            if (!TryGetListViewport(out Windows.Foundation.Rect viewport))
            {
                return;
            }

            double x1 = Math.Clamp(_marqueeStart.X, viewport.Left, viewport.Right);
            double x2 = Math.Clamp(_marqueeCurrent.X, viewport.Left, viewport.Right);
            double y1 = Math.Clamp(_marqueeStart.Y, viewport.Top, viewport.Bottom);
            double y2 = Math.Clamp(_marqueeCurrent.Y, viewport.Top, viewport.Bottom);

            var rect = new Windows.Foundation.Rect(
                Math.Min(x1, x2),
                Math.Min(y1, y2),
                Math.Abs(x2 - x1),
                Math.Abs(y2 - y1));

            _marqueeBorder.Width = rect.Width;
            _marqueeBorder.Height = rect.Height;
            // 控件根 Grid 的第 1 行就是列表视口，Margin 以该行左上角为起点
            _marqueeBorder.Margin = new Thickness(rect.X - viewport.X, rect.Y - viewport.Y, 0, 0);
            _marqueeBorder.Visibility = Visibility.Visible;

            ApplyMarqueeSelection(rect, viewport);
        }

        /// <summary>把与选框纵向相交的行全部设为选中，取代原有选择。</summary>
        private void ApplyMarqueeSelection(
            Windows.Foundation.Rect rect,
            Windows.Foundation.Rect viewport)
        {
            var hits = new List<object>();
            if (rect.Width > 0 && rect.Height > 0 && _sorted.Count > 0)
            {
                double offset = _listScroll.VerticalOffset;
                double contentTop = rect.Top - viewport.Top + offset;
                double contentBottom = rect.Bottom - viewport.Top + offset;

                int first = Math.Max(0, (int)Math.Floor(contentTop / RowHeight));
                int last = Math.Min(_sorted.Count - 1, (int)Math.Floor((contentBottom - 0.01) / RowHeight));
                for (int i = first; i <= last; i++)
                {
                    double rowTop = i * RowHeight;
                    if (contentBottom <= rowTop || contentTop >= rowTop + RowHeight)
                    {
                        continue;
                    }

                    hits.Add(_sorted[i]);
                }
            }

            bool same = hits.Count == _selectedItems.Count && hits.TrueForAll(_selectedItems.Contains);
            if (same)
            {
                return;
            }

            _selectedItems.Clear();
            foreach (object item in hits)
            {
                _selectedItems.Add(item);
            }

            _selected = hits.Count > 0 ? hits[^1] : null;
            _selectionAnchor = hits.Count > 0 ? hits[0] : null;
            UpdateSelectionVisuals();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        private void EndMarquee()
        {
            if (!_marqueeArmed && !_marqueeActive)
            {
                return;
            }

            _marqueeArmed = false;
            _marqueeActive = false;
            _marqueeBorder.Visibility = Visibility.Collapsed;
        }
    }
}
