﻿﻿﻿using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;
using WindowsPowerTools.Controls;
using WindowsPowerTools.Services;
using WindowsPowerTools.Services.Programmer;

namespace WindowsPowerTools.Pages.Programmer
{
    /// <summary>
    /// 「程序员 · 文件」标签页：文件夹遍历、复制 / 剪切 / 粘贴（移动或复制+删除）、删除，
    /// 并可通过内核驱动内置的文件保护微过滤器保护选中的文件 / 文件夹。
    /// </summary>
    public sealed partial class FileExplorerView : UserControl
    {
        /// <summary>列表行：一次目录枚举的结果。</summary>
        private sealed class FileRecord
        {
            public FileRecord(string fullPath, string name, bool isDirectory, long size, DateTime modified)
            {
                FullPath = fullPath;
                Name = name;
                IsDirectory = isDirectory;
                Size = size;
                Modified = modified;
            }

            public string FullPath { get; }

            public string Name { get; }

            public bool IsDirectory { get; }

            public long Size { get; }

            public DateTime Modified { get; }

            /// <summary>压缩包内部列出的数据流原始名称（如「:Zone.Identifier:$DATA」）。</summary>
            public string? AdsStreamRaw { get; init; }

            /// <summary>自定义类型文案（数据流等虚拟项目使用）。</summary>
            public string? TypeOverride { get; init; }

            public string SizeText => IsDirectory ? string.Empty : FormatSize(Size);

            public string TypeText
            {
                get
                {
                    if (TypeOverride is not null)
                    {
                        return TypeOverride;
                    }

                    if (IsDirectory)
                    {
                        return Localization.T("FileTypeFolder");
                    }

                    string extension = Path.GetExtension(Name);
                    return extension.Length <= 1
                        ? Localization.T("FileTypeFile")
                        : string.Format(
                            Localization.T("FileTypeExtension"),
                            extension.TrimStart('.').ToUpperInvariant());
                }
            }

            public string ModifiedText => Modified == DateTime.MinValue
                ? string.Empty
                : Modified.ToString("yyyy/MM/dd HH:mm");
        }

        private readonly record struct PasteResult(
            int Ok, int Failed, List<string> CompletedSources, string? FirstError, bool Cancelled);

        /// <summary>粘贴进度：Indeterminate 为统计 / 移动阶段，否则按字节百分比推进。</summary>
        private readonly record struct PasteProgress(
            bool Indeterminate, double Percent, string Message);

        private readonly List<FileRecord> _records = new();

        /// <summary>当前文件夹的完整枚举结果；搜索时从中筛选出 _records。</summary>
        private readonly List<FileRecord> _allRecords = new();

        private readonly List<string> _history = new();
        private int _historyIndex = -1;

        /// <summary>输入定位缓冲：连续输入的字符组成文件名前缀。</summary>
        private readonly StringBuilder _typeAhead = new();
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _typeAheadTimer;

        /// <summary>应用内剪贴板（不写入系统剪贴板，避免与资源管理器互相干扰）。</summary>
        private readonly List<string> _clipboardPaths = new();
        private bool _clipboardIsCut;

        /// <summary>剪贴方式：0 = 直接移动，1 = 复制后删除源。</summary>
        private int _cutStrategy;

        private string _currentPath = string.Empty;
        private bool _initialized;

        /// <summary>正在浏览备用数据流的宿主文件；null 表示普通目录 / 压缩包视图。</summary>
        private string? _adsHostFile;

        /// <summary>正在浏览的压缩包路径；null 表示非压缩包视图。</summary>
        private string? _archivePath;

        /// <summary>压缩包内部当前目录（'\' 分隔，根为空）。</summary>
        private string _archivePrefix = string.Empty;

        /// <summary>地址栏输入文件路径后，导航完成时需要定位并选中的文件。</summary>
        private string? _pendingSelectPath;

        /// <summary>Shell 文件图标缓存：按扩展名 / 完整路径 / 「&lt;dir&gt;」缓存。</summary>
        private static readonly ConcurrentDictionary<string, ImageSource> FileIconCache = new();

        private bool IsAdsView => _adsHostFile is not null;

        private bool IsArchiveView => _archivePath is not null;

        private bool IsSpecialView => IsAdsView || IsArchiveView;

        /// <summary>地址栏显示的路径（ADS 带结尾冒号，压缩包带内部路径）。</summary>
        private string DisplayPath
        {
            get
            {
                if (_adsHostFile is not null)
                {
                    return _adsHostFile + ":";
                }

                if (_archivePath is not null)
                {
                    return _archivePrefix.Length == 0
                        ? _archivePath + "\\"
                        : _archivePath + "\\" + _archivePrefix;
                }

                return _currentPath;
            }
        }

        /// <summary>缓存微过滤器是否已加载（避免每次创建行都打开设备查询）。</summary>
        private bool _filterRunning;

        /// <summary>目录加载版本：快速连续导航时只接受最后一次结果。</summary>
        private int _loadVersion;

        /// <summary>程序内修改搜索框（清空）时抑制 TextChanged。</summary>
        private bool _suppressSearch;

        /// <summary>当前文件操作（复制 / 移动 / 删除）的取消来源；空闲时为 null。</summary>
        private CancellationTokenSource? _operationCts;
        private bool _busy;

        /// <summary>轮询 Ctrl 状态，用于显示删除按钮右上角的「内核」角标。</summary>
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _modifierTimer;

        /// <summary>窗口根元素上的按键兜底（焦点不在列表时也能响应 Ctrl+C/X/V）。</summary>
        private UIElement? _rootElement;
        private bool _rootKeyHooked;

        /// <summary>是否已订阅全局 RawInput 键盘和弦（窗口未持有 XAML 焦点时也能收到 Ctrl+C/X/V）。</summary>
        private bool _rawChordHooked;

        /// <summary>同一个和弦可能同时从 KeyDown 与 RawInput 到达，短时间去抖。</summary>
        private long _lastChordTick;
        private uint _lastChordKey;

        public FileExplorerView()
        {
            InitializeComponent();

            FileTable.Initialize("file", new[]
            {
                new ColumnSpec { Key = "name", HeaderKey = "FileColumnName", DefaultWidth = 320, MinWidth = 140 },
                new ColumnSpec { Key = "size", HeaderKey = "FileColumnSize", DefaultWidth = 100, MinWidth = 70 },
                new ColumnSpec { Key = "type", HeaderKey = "FileColumnType", DefaultWidth = 140, MinWidth = 70 },
                new ColumnSpec { Key = "modified", HeaderKey = "FileColumnModified", DefaultWidth = 160, MinWidth = 110 },
            });

            FileTable.CellFactory = CreateCell;
            FileTable.SortValueSelector = GetSortValue;
            FileTable.PinGroupSelector = item => item is FileRecord record && record.IsDirectory ? 0 : 1;

            FileTable.ItemDoubleTapped += (_, e) =>
            {
                if (e.Item is FileRecord record)
                {
                    OpenRecord(record);
                }
            };

            FileTable.ItemRightTapped += (_, e) =>
            {
                if (e.Item is FileRecord record)
                {
                    ShowFileMenu(record, e.RelativePosition);
                }
            };

            DriverProtectionInfo.Attach(
                DriverProtectInfoButton,
                path => _ = NavigateToPathAsync(path));

            // Delete 普通删除；Ctrl+Delete 走内核强制删除（R3 进程通过驱动完成）
            FileTable.DeleteRequested += (_, e) => _ = DeleteSelectedAsync(e.UseDriver);
            FileTable.SelectionChanged += (_, _) => UpdateStatus();

            // Ctrl+C / Ctrl+X / Ctrl+V / Ctrl+F、输入文件名前缀定位（焦点在文本框时交给文本框自己处理）
            AddHandler(KeyDownEvent, new KeyEventHandler(OnViewKeyDown), true);

            _typeAheadTimer = DispatcherQueue.CreateTimer();
            _typeAheadTimer.Interval = TimeSpan.FromMilliseconds(900);
            _typeAheadTimer.IsRepeating = false;
            _typeAheadTimer.Tick += (_, _) => _typeAhead.Clear();

            // 轮询 Ctrl 键状态：按住 Ctrl 时在删除按钮右上角显示「内核」角标
            _modifierTimer = DispatcherQueue.CreateTimer();
            _modifierTimer.Interval = TimeSpan.FromMilliseconds(150);
            _modifierTimer.IsRepeating = true;
            _modifierTimer.Tick += (_, _) => UpdateKernelBadge();

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        /// <summary>按当前语言刷新静态文案（行内容中的类型 / 大小随重建一起刷新）。</summary>
        public void ApplyLanguage()
        {
            GoButton.Content = Localization.T("FileGo");
            CopyText.Text = Localization.T("FileCopy");
            CutText.Text = Localization.T("FileCut");
            PasteText.Text = Localization.T("FilePaste");
            DeleteText.Text = Localization.T("FileDelete");
            ProtectText.Text = Localization.T("FileProtect");
            NewText.Text = Localization.T("FileNew");
            NewFolderItem.Text = Localization.T("FileNewFolder");
            NewFileItem.Text = Localization.T("FileNewFile");
            DeleteKernelBadgeText.Text = Localization.T("FileKernelBadge");
            CopyKernelBadgeText.Text = Localization.T("FileKernelBadge");
            CutKernelBadgeText.Text = Localization.T("FileKernelBadge");
            PasteKernelBadgeText.Text = Localization.T("FileKernelBadge");
            NewKernelBadgeText.Text = Localization.T("FileKernelBadge");
            ProtectFilterItem.Text = Localization.T("FileProtectFilterMenu");
            ProtectOccupyItem.Text = Localization.T("FileProtectOccupyMenu");
            UnprotectSelectedItem.Text = Localization.T("FileUnprotectMenu");
            ClearProtectionItem.Text = Localization.T("FileProtectClear");
            CutModeLabel.Text = Localization.T("FileCutModeLabel");
            CutModeMoveItem.Content = Localization.T("FileCutModeMove");
            CutModeCopyDeleteItem.Content = Localization.T("FileCutModeCopyDelete");
            PathBox.PlaceholderText = Localization.T("FilePathPlaceholder");
            SearchBox.PlaceholderText = Localization.T("FileSearchPlaceholder");

            ToolTipService.SetToolTip(BackButton, Localization.T("FileBackTooltip"));
            ToolTipService.SetToolTip(UpButton, Localization.T("FileUpTooltip"));
            ToolTipService.SetToolTip(RefreshButton, Localization.T("FileRefresh"));
            ToolTipService.SetToolTip(
                DriverProtectInfoButton, Localization.T("DriverProtectInfoTooltip"));
            ToolTipService.SetToolTip(PasteButton, Localization.T("FilePasteKernelTooltip"));
            ToolTipService.SetToolTip(CopyButton, Localization.T("FileCopyKernelTooltip"));
            ToolTipService.SetToolTip(CutButton, Localization.T("FileCutKernelTooltip"));
            ToolTipService.SetToolTip(DeleteButton, Localization.T("FileDeleteKernelTooltip"));
            ToolTipService.SetToolTip(ProtectButton, Localization.T("FileProtectTooltip"));
            ToolTipService.SetToolTip(NewButton, Localization.T("FileNewTooltip"));

            if (CutModeCombo.SelectedIndex != _cutStrategy)
            {
                CutModeCombo.SelectedIndex = _cutStrategy;
            }

            FileTable.ApplyLanguage();
            ApplyFilter();
            UpdateClipboardUi();
        }

        /// <summary>切到「文件」标签时把焦点交给列表，保证键入定位 / Ctrl 快捷键可直接使用。</summary>
        public void FocusList()
        {
            FileTable.Focus(FocusState.Programmatic);
        }

        /// <summary>从其他页面跳转到指定文件 / 文件夹（文件会打开所在目录并定位）。</summary>
        public Task NavigateToPathAsync(string path) => NavigateAsync(path);

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            ApplyLanguage();
            _filterRunning = FileFilterService.IsRunning();

            HookRootKeys();
            HookRawKeyboard();
            _modifierTimer?.Start();

            if (!_initialized)
            {
                _initialized = true;
                string start = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (string.IsNullOrEmpty(start) || !Directory.Exists(start))
                {
                    start = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
                }

                _ = NavigateAsync(start);
            }
            else
            {
                // 驱动可能在其他页面或外部被加载：重新下发一次保存的保护路径
                if (FileFilterService.IsRunning() && AppSettings.ProtectedFileRules.Count > 0)
                {
                    _ = Task.Run(FileFilterService.ReapplySavedPaths);
                }
            }
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _modifierTimer?.Stop();
            _typeAheadTimer?.Stop();
            UnhookRootKeys();
            UnhookRawKeyboard();
        }

        /// <summary>
        /// 订阅窗口级的键盘原始输入（由 MouseButtonSink 统一注册）。
        /// KeyDown 只覆盖「焦点在本页内」的情况；焦点丢失（甚至没有任何元素持有焦点）时
        /// WinUI 收不到按键，只能靠 RawInput。
        /// </summary>
        private void HookRawKeyboard()
        {
            if (_rawChordHooked)
            {
                return;
            }

            MouseButtonSink.ControlChordPressed += OnRawChordPressed;
            _rawChordHooked = true;
        }

        private void UnhookRawKeyboard()
        {
            if (!_rawChordHooked)
            {
                return;
            }

            MouseButtonSink.ControlChordPressed -= OnRawChordPressed;
            _rawChordHooked = false;
        }

        /// <summary>RawInput 回调在接收线程上触发，切回 UI 线程后再处理。</summary>
        private void OnRawChordPressed(ushort virtualKey, bool shift) =>
            DispatcherQueue.TryEnqueue(() => HandleRawChord(virtualKey, shift));

        /// <summary>处理 RawInput 送来的 Ctrl+A / C / F / X / V（已由服务确认前台窗口是本程序）。</summary>
        private void HandleRawChord(ushort virtualKey, bool shift)
        {
            AppLog.Debug($"文件快捷键：收到 RawInput VK=0x{virtualKey:X2} shift={shift}");

            if (!IsLoaded || Visibility != Visibility.Visible || XamlRoot is null)
            {
                AppLog.Debug(
                    $"文件快捷键：忽略（loaded={IsLoaded} visibility={Visibility} " +
                    $"xamlRoot={(XamlRoot is null ? "null" : "ok")}）");
                return;
            }

            VirtualKey key = virtualKey switch
            {
                0x41 => VirtualKey.A,
                0x43 => VirtualKey.C,
                0x46 => VirtualKey.F,
                0x58 => VirtualKey.X,
                0x56 => VirtualKey.V,
                _ => VirtualKey.None,
            };
            if (key == VirtualKey.None)
            {
                return;
            }

            bool textInputFocused =
                FocusManager.GetFocusedElement(XamlRoot) is TextBox or ComboBox;
            if (textInputFocused)
            {
                // 文本框内 Ctrl+F 同样打开搜索并全选
                if (key == VirtualKey.F && TryBeginChord(key))
                {
                    ShowSearch();
                    return;
                }

                // 文本框内保留文本粘贴：只有系统剪贴板没有文本、且有文件待粘贴时才接管 Ctrl+V
                if (key == VirtualKey.V &&
                    _clipboardPaths.Count > 0 &&
                    _currentPath.Length > 0 &&
                    !ClipboardHasText() &&
                    TryBeginChord(key))
                {
                    AppLog.Debug("文件快捷键：焦点在文本框，改为处理文件粘贴");
                    _ = PasteAsync(forceKernel: shift);
                }
                else
                {
                    AppLog.Debug("文件快捷键：焦点在文本框/下拉框，交给控件处理");
                }

                return;
            }

            // 只有焦点确实位于打开中的对话框 / 弹出菜单里才忽略；
            // 导航栏、标题栏、列表等窗口内焦点一律响应（此前严格追溯内容根会误判）
            if (IsFocusInOpenPopup())
            {
                AppLog.Debug($"文件快捷键：焦点在弹出层/对话框，忽略（{FocusedElementName()}）");
                return;
            }

            switch (key)
            {
                case VirtualKey.A when FileTable.Items.Count > 0 && TryBeginChord(key):
                    AppLog.Debug($"文件快捷键：Ctrl+A 全选 {FileTable.Items.Count} 项");
                    FileTable.SelectAll();
                    break;

                case VirtualKey.F when TryBeginChord(key):
                    AppLog.Debug("文件快捷键：Ctrl+F 打开搜索");
                    ShowSearch();
                    break;

                case VirtualKey.C when shift && FileTable.SelectedCount > 0 && TryBeginChord(key):
                    AppLog.Debug($"文件快捷键：Ctrl+Shift+C 复制路径 {FileTable.SelectedCount} 项");
                    CopySelectedPaths();
                    break;

                case VirtualKey.C when FileTable.SelectedCount > 0 && TryBeginChord(key):
                    AppLog.Debug($"文件快捷键：Ctrl+C 复制 {FileTable.SelectedCount} 项");
                    SetClipboard(cut: false);
                    break;

                case VirtualKey.X when FileTable.SelectedCount > 0 && TryBeginChord(key):
                    AppLog.Debug($"文件快捷键：Ctrl+X 剪切 {FileTable.SelectedCount} 项");
                    SetClipboard(cut: true);
                    break;

                case VirtualKey.V when _clipboardPaths.Count > 0 &&
                                      _currentPath.Length > 0 &&
                                      TryBeginChord(key):
                    AppLog.Debug(
                        $"文件快捷键：Ctrl+{(shift ? "Shift+" : "")}V 粘贴 {_clipboardPaths.Count} 项 → {_currentPath}");
                    _ = PasteAsync(forceKernel: shift);
                    break;
            }
        }

        /// <summary>同一次按键可能同时经 KeyDown 与 RawInput 到达，300ms 内只处理第一次。</summary>
        private bool TryBeginChord(VirtualKey key)
        {
            long now = Environment.TickCount64;
            if (_lastChordKey == (uint)key && now - _lastChordTick < 300)
            {
                return false;
            }

            _lastChordKey = (uint)key;
            _lastChordTick = now;
            return true;
        }

        /// <summary>
        /// 把 Ctrl+A/C/F/X/V 挂到窗口根元素：焦点在标签按钮、工具栏或路径框时也能响应，
        /// 不再要求先在列表里选中一项（根元素收到的是所有子元素冒泡上来的按键）。
        /// </summary>
        private void HookRootKeys()
        {
            if (_rootKeyHooked || XamlRoot?.Content is not UIElement root)
            {
                return;
            }

            _rootElement = root;
            root.AddHandler(KeyDownEvent, new KeyEventHandler(OnRootKeyDown), true);
            _rootKeyHooked = true;
        }

        private void UnhookRootKeys()
        {
            if (!_rootKeyHooked || _rootElement is null)
            {
                return;
            }

            _rootElement.RemoveHandler(KeyDownEvent, new KeyEventHandler(OnRootKeyDown));
            _rootElement = null;
            _rootKeyHooked = false;
        }

        private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
        {
            // 视图内已经处理过的按键不再重复处理
            if (e.Handled || !IsLoaded || Visibility != Visibility.Visible)
            {
                return;
            }

            if (!IsKeyDown(VirtualKey.Control) ||
                e.Key is not (VirtualKey.A or VirtualKey.C or VirtualKey.F or
                              VirtualKey.X or VirtualKey.V))
            {
                return;
            }

            bool textFocused =
                FocusManager.GetFocusedElement(XamlRoot) is TextBox or ComboBox;
            if (textFocused)
            {
                // 文本框内 Ctrl+F 同样打开搜索并全选
                if (e.Key == VirtualKey.F && TryBeginChord(e.Key))
                {
                    e.Handled = true;
                    ShowSearch();
                    return;
                }

                // 文本框内保留文本粘贴：只有系统剪贴板没有文本、且有文件待粘贴时才接管 Ctrl+V
                if (e.Key == VirtualKey.V &&
                    _clipboardPaths.Count > 0 &&
                    _currentPath.Length > 0 &&
                    !ClipboardHasText() &&
                    TryBeginChord(e.Key))
                {
                    e.Handled = true;
                    _ = PasteAsync(forceKernel: IsKeyDown(VirtualKey.Shift));
                }

                return;
            }

            if (!IsFocusInSamePageOrNone())
            {
                return;
            }

            switch (e.Key)
            {
                case VirtualKey.A when FileTable.Items.Count > 0 && TryBeginChord(e.Key):
                    FileTable.SelectAll();
                    e.Handled = true;
                    break;

                case VirtualKey.F when TryBeginChord(e.Key):
                    ShowSearch();
                    e.Handled = true;
                    break;

                case VirtualKey.C when IsKeyDown(VirtualKey.Shift) &&
                                      FileTable.SelectedCount > 0 &&
                                      TryBeginChord(e.Key):
                    e.Handled = true;
                    CopySelectedPaths();
                    break;

                case VirtualKey.C when FileTable.SelectedCount > 0 && TryBeginChord(e.Key):
                    SetClipboard(cut: false);
                    e.Handled = true;
                    break;

                case VirtualKey.X when FileTable.SelectedCount > 0 && TryBeginChord(e.Key):
                    SetClipboard(cut: true);
                    e.Handled = true;
                    break;

                case VirtualKey.V when _clipboardPaths.Count > 0 &&
                                      _currentPath.Length > 0 &&
                                      TryBeginChord(e.Key):
                    e.Handled = true;
                    _ = PasteAsync(forceKernel: IsKeyDown(VirtualKey.Shift));
                    break;
            }
        }

        private static bool ClipboardHasText()
        {
            try
            {
                return Clipboard.GetContent().Contains(StandardDataFormats.Text);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>按住 Ctrl 时在操作按钮右上角显示「内核」角标（提示会用驱动完成操作）。</summary>
        private void UpdateKernelBadge()
        {
            bool show = IsLoaded
                && Visibility == Visibility.Visible
                && !_busy
                && !IsSpecialView
                && IsKeyDown(VirtualKey.Control);
            Visibility visibility = show ? Visibility.Visible : Visibility.Collapsed;

            // 复制 / 剪切只有逻辑动作，不涉及内核，始终不显示内核角标
            CopyKernelBadge.Visibility = Visibility.Collapsed;
            CutKernelBadge.Visibility = Visibility.Collapsed;
            PasteKernelBadge.Visibility = visibility;
            DeleteKernelBadge.Visibility = visibility;
            NewKernelBadge.Visibility = visibility;
        }

        private void HideKernelBadges()
        {
            CopyKernelBadge.Visibility = Visibility.Collapsed;
            CutKernelBadge.Visibility = Visibility.Collapsed;
            PasteKernelBadge.Visibility = Visibility.Collapsed;
            DeleteKernelBadge.Visibility = Visibility.Collapsed;
            NewKernelBadge.Visibility = Visibility.Collapsed;
        }

        // ------------------------------------------------------------------
        // 操作忙碌状态与停止
        // ------------------------------------------------------------------

        private CancellationToken BeginOperation()
        {
            _operationCts?.Dispose();
            _operationCts = new CancellationTokenSource();
            _busy = true;
            HideKernelBadges();
            UpdateActionButtons();
            return _operationCts.Token;
        }

        private void EndOperation()
        {
            _busy = false;
            _operationCts?.Dispose();
            _operationCts = null;
            UpdateActionButtons();
            UpdateKernelBadge();
        }

        private void UpdateActionButtons()
        {
            bool archiveView = IsArchiveView;
            bool operableView = !archiveView;
            CopyButton.IsEnabled = !_busy && operableView;
            CutButton.IsEnabled = !_busy && operableView;
            DeleteButton.IsEnabled = !_busy && operableView;
            PasteButton.IsEnabled = !_busy && operableView && _clipboardPaths.Count > 0;
            ProtectButton.IsEnabled = !_busy && operableView;
            NewButton.IsEnabled = !_busy && operableView;
            NewFolderItem.IsEnabled = !IsAdsView;
        }

        /// <summary>气泡里「停止」按钮的回调：取消当前文件操作（按钮状态由 ToastService 维护）。</summary>
        private void CancelCurrentOperation()
        {
            if (_operationCts is { IsCancellationRequested: false })
            {
                _operationCts.Cancel();
            }
        }


        // ------------------------------------------------------------------
        // 导航
        // ------------------------------------------------------------------

        /// <summary>
        /// 导航到指定位置；支持普通目录、文件（打开所在目录并定位）、
        /// 数据流（file: / file:stream）与压缩包内部路径（archive\内部路径）。
        /// 返回是否实际进入了新视图。
        /// </summary>
        private async Task<bool> NavigateAsync(string path, bool addHistory = true)
        {
            string input = (path ?? string.Empty).Trim().Trim('"');
            if (input.Length == 0)
            {
                ToastService.Show(string.Format(Localization.T("FileNavigateMissing"), input));
                return false;
            }

            // 备用数据流：<file>:（列出全部流）或 <file>:<stream>（查看指定流）
            if (TryParseAdsPath(input, out string adsFile, out string adsStream))
            {
                if (adsStream.Length > 0)
                {
                    await ShowAdsStreamContentAsync(adsFile, adsStream, updatePathBox: true);
                    return true;
                }

                return await NavigateAdsAsync(adsFile, addHistory);
            }

            // 压缩包内部路径（带内部路径或以反斜杠结尾时才进入压缩包视图）
            if (TrySplitArchivePath(input, out string archiveFile, out string archivePrefix))
            {
                return await NavigateArchiveAsync(archiveFile, archivePrefix, addHistory);
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(input);
            }
            catch (Exception ex)
            {
                ToastService.Show(string.Format(Localization.T("FileNavigateFailed"), ex.Message));
                return false;
            }

            // 地址栏粘贴文件路径：打开所在目录并定位选中该文件
            if (!Directory.Exists(fullPath) && File.Exists(fullPath))
            {
                string? parent = Path.GetDirectoryName(fullPath);
                if (string.IsNullOrEmpty(parent))
                {
                    ToastService.Show(string.Format(Localization.T("FileNavigateMissing"), fullPath));
                    return false;
                }

                _pendingSelectPath = fullPath;
                bool located = await NavigateAsync(parent, addHistory);
                if (!located)
                {
                    _pendingSelectPath = null;
                }

                return located;
            }

            if (!Directory.Exists(fullPath))
            {
                ToastService.Show(string.Format(Localization.T("FileNavigateMissing"), fullPath));
                return false;
            }

            int version = ++_loadVersion;
            List<FileRecord> records;
            try
            {
                // 目录遍历在后台完成，界面只把结果转成行数据
                List<FileEntry> entries = await FileQueryService.EnumerateAsync(fullPath);
                records = entries.ConvertAll(entry => new FileRecord(
                    entry.FullPath, entry.Name, entry.IsDirectory, entry.Size, entry.Modified));
            }
            catch (Exception ex)
            {
                AppLog.Error($"文件遍历失败：{fullPath}", ex);
                ToastService.Show(string.Format(Localization.T("FileNavigateFailed"), ex.Message));
                return false;
            }

            if (version != _loadVersion)
            {
                return false;
            }

            bool directoryChanged =
                !string.Equals(_currentPath, fullPath, StringComparison.OrdinalIgnoreCase);

            // 退出数据流 / 压缩包视图
            _adsHostFile = null;
            _archivePath = null;
            _archivePrefix = string.Empty;

            _currentPath = fullPath;
            _allRecords.Clear();
            _allRecords.AddRange(records);
            _typeAhead.Clear();

            // 进入新文件夹时退出搜索状态；刷新当前文件夹则保留搜索条件
            if (directoryChanged)
            {
                ClearSearchForNewView();
            }

            PathBox.Text = fullPath;
            ApplyFilter();
            ApplyPendingSelection();

            if (addHistory)
            {
                // 从历史中间位置重新导航时丢弃「前进」记录
                if (_historyIndex < _history.Count - 1)
                {
                    _history.RemoveRange(_historyIndex + 1, _history.Count - _historyIndex - 1);
                }

                if (_history.Count == 0 ||
                    !string.Equals(_history[^1], fullPath, StringComparison.OrdinalIgnoreCase))
                {
                    _history.Add(fullPath);
                }

                _historyIndex = _history.Count - 1;
            }

            UpdateNavigationState();
            return true;
        }

        /// <summary>进入文件的备用数据流列表（地址栏显示 file:）。</summary>
        private async Task<bool> NavigateAdsAsync(string file, bool addHistory = true)
        {
            if (!File.Exists(file))
            {
                ToastService.Show(string.Format(Localization.T("FileNavigateMissing"), file));
                return false;
            }

            int version = ++_loadVersion;
            List<NtfsStreamInfo> streams;
            DateTime modified;
            try
            {
                modified = File.GetLastWriteTime(file);
                streams = await Task.Run(() => NtfsStreamService.Enumerate(file));
            }
            catch (Exception ex)
            {
                AppLog.Error($"枚举数据流失败：{file}", ex);
                ToastService.Show(string.Format(Localization.T("FileAdsOpenFailed"), ex.Message));
                return false;
            }

            if (version != _loadVersion)
            {
                return false;
            }

            _adsHostFile = file;
            _archivePath = null;
            _archivePrefix = string.Empty;
            _currentPath = file;
            _pendingSelectPath = null;
            _typeAhead.Clear();

            _allRecords.Clear();
            foreach (NtfsStreamInfo stream in streams)
            {
                _allRecords.Add(new FileRecord(
                    file + ":" + stream.RawName.TrimStart(':'),
                    stream.Name,
                    isDirectory: false,
                    stream.Size,
                    modified)
                {
                    AdsStreamRaw = stream.RawName,
                    TypeOverride = Localization.T("FileTypeStream"),
                });
            }

            ClearSearchForNewView();
            PathBox.Text = DisplayPath;
            ApplyFilter();

            if (addHistory)
            {
                AddHistory(PathBox.Text);
            }

            UpdateNavigationState();
            return true;
        }

        /// <summary>进入压缩包内部目录（地址栏显示 archive\内部路径）。</summary>
        private async Task<bool> NavigateArchiveAsync(string archive, string prefix, bool addHistory = true)
        {
            if (!File.Exists(archive))
            {
                ToastService.Show(string.Format(Localization.T("FileNavigateMissing"), archive));
                return false;
            }

            string normalizedPrefix = ArchiveService.NormalizePrefix(prefix);
            int version = ++_loadVersion;
            List<ArchiveEntryInfo> entries;
            try
            {
                entries = await Task.Run(() => ArchiveService.ListDirectory(archive, normalizedPrefix));
            }
            catch (Exception ex)
            {
                AppLog.Error($"读取压缩包失败：{archive}", ex);
                ToastService.Show(string.Format(Localization.T("FileArchiveOpenFailed"), ex.Message));
                return false;
            }

            if (version != _loadVersion)
            {
                return false;
            }

            _adsHostFile = null;
            _archivePath = archive;
            _archivePrefix = normalizedPrefix;
            _currentPath = archive;
            _pendingSelectPath = null;
            _typeAhead.Clear();

            _allRecords.Clear();
            foreach (ArchiveEntryInfo entry in entries)
            {
                string fullName = normalizedPrefix.Length == 0
                    ? entry.Name
                    : normalizedPrefix + "\\" + entry.Name;
                _allRecords.Add(new FileRecord(
                    archive + "\\" + fullName,
                    entry.Name,
                    entry.IsDirectory,
                    entry.Size,
                    entry.Modified));
            }

            ClearSearchForNewView();
            PathBox.Text = DisplayPath;
            ApplyFilter();

            if (addHistory)
            {
                AddHistory(PathBox.Text);
            }

            UpdateNavigationState();
            return true;
        }

        private void AddHistory(string displayPath)
        {
            if (_historyIndex < _history.Count - 1)
            {
                _history.RemoveRange(_historyIndex + 1, _history.Count - _historyIndex - 1);
            }

            if (_history.Count == 0 ||
                !string.Equals(_history[^1], displayPath, StringComparison.OrdinalIgnoreCase))
            {
                _history.Add(displayPath);
            }

            _historyIndex = _history.Count - 1;
        }

        private void ClearSearchForNewView()
        {
            if (SearchBox.Text.Length > 0)
            {
                _suppressSearch = true;
                SearchBox.Text = string.Empty;
                _suppressSearch = false;
            }

            SearchBox.Visibility = Visibility.Collapsed;
        }

        /// <summary>在刷新后的列表中定位并选中地址栏指定的文件。</summary>
        private void ApplyPendingSelection()
        {
            if (_pendingSelectPath is null)
            {
                return;
            }

            string target = _pendingSelectPath;
            _pendingSelectPath = null;
            FileRecord? match = _records.FirstOrDefault(
                record => string.Equals(record.FullPath, target, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                return;
            }

            FileTable.SelectedItem = match;
            FileTable.ScrollIntoView(match);
        }

        /// <summary>解析「文件:流名」；仅当冒号前的部分确实是一个文件时成立。</summary>
        private static bool TryParseAdsPath(string text, out string file, out string stream)
        {
            file = string.Empty;
            stream = string.Empty;
            if (text.Length < 3)
            {
                return false;
            }

            int colon = text.IndexOf(':', 2);
            if (colon <= 2)
            {
                return false;
            }

            string candidate = text.Substring(0, colon);
            if (!File.Exists(candidate))
            {
                return false;
            }

            file = candidate;
            stream = text.Substring(colon + 1).TrimStart(':').Trim();
            return true;
        }

        /// <summary>
        /// 解析压缩包内部路径：从完整路径向前找第一个存在且为压缩包的文件。
        /// 裸压缩包文件（不以反斜杠结尾且无内部路径）不进入压缩包视图，
        /// 以便地址栏粘贴压缩包路径时仍定位到文件本身。
        /// </summary>
        private static bool TrySplitArchivePath(string text, out string archive, out string prefix)
        {
            archive = string.Empty;
            prefix = string.Empty;

            string trimmed = text.TrimEnd('\\');
            if (trimmed.Length < 3)
            {
                return false;
            }

            int position = trimmed.Length;
            while (position > 2)
            {
                string candidate = trimmed.Substring(0, position);
                if (File.Exists(candidate) && ArchiveService.IsArchiveFile(candidate))
                {
                    string remainder = text.Length > candidate.Length
                        ? text.Substring(candidate.Length).Trim('\\')
                        : string.Empty;
                    if (remainder.Length == 0 && !text.EndsWith("\\", StringComparison.Ordinal))
                    {
                        return false;
                    }

                    archive = candidate;
                    prefix = remainder;
                    return true;
                }

                int slash = trimmed.LastIndexOf('\\', position - 1);
                if (slash <= 2)
                {
                    return false;
                }

                position = slash;
            }

            return false;
        }

        /// <summary>按搜索框内容筛选当前文件夹并刷新列表。</summary>
        private void ApplyFilter()
        {
            string query = SearchBox.Text.Trim();

            _records.Clear();
            if (query.Length == 0)
            {
                _records.AddRange(_allRecords);
            }
            else
            {
                _records.AddRange(_allRecords.Where(
                    record => record.Name.Contains(query, StringComparison.OrdinalIgnoreCase)));
            }

            FileTable.SetItems(_records.Cast<object>().ToList());

            string emptyKey = query.Length > 0
                ? "FileNoMatches"
                : _adsHostFile is not null
                    ? "FileAdsEmpty"
                    : _archivePath is not null
                        ? "FileArchiveEmpty"
                        : "FileEmpty";
            EmptyText.Text = Localization.T(emptyKey);
            EmptyText.Visibility = _records.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            UpdateStatus();
        }

        private void UpdateNavigationState()
        {
            BackButton.IsEnabled = _historyIndex > 0;

            bool canGoUp;
            if (_adsHostFile is not null)
            {
                canGoUp = Path.GetDirectoryName(_adsHostFile) is not null;
            }
            else if (_archivePath is not null)
            {
                canGoUp = _archivePrefix.Length > 0 ||
                          Path.GetDirectoryName(_archivePath) is not null;
            }
            else
            {
                canGoUp = _currentPath.Length > 0 &&
                          Path.GetDirectoryName(_currentPath.TrimEnd('\\')) is not null;
            }

            UpButton.IsEnabled = canGoUp;
            PathBox.Text = DisplayPath;
            UpdateActionButtons();
        }

        private void UpdateStatus()
        {
            int selected = FileTable.SelectedCount;
            StatusText.Text = selected > 0
                ? string.Format(Localization.T("FileStatusSelected"), selected, _records.Count)
                : string.Format(Localization.T("FileStatusItems"), _records.Count);
        }

        private void BackButton_Click(object sender, RoutedEventArgs e)
        {
            if (_historyIndex <= 0)
            {
                return;
            }

            _historyIndex--;
            _ = NavigateAsync(_history[_historyIndex], addHistory: false);
        }

        private void UpButton_Click(object sender, RoutedEventArgs e)
        {
            if (_adsHostFile is not null)
            {
                string? adsParent = Path.GetDirectoryName(_adsHostFile);
                if (!string.IsNullOrEmpty(adsParent))
                {
                    _ = NavigateAsync(adsParent);
                }

                return;
            }

            if (_archivePath is not null)
            {
                if (_archivePrefix.Length > 0)
                {
                    _ = NavigateArchiveAsync(
                        _archivePath, ArchiveService.GetParentPrefix(_archivePrefix));
                }
                else
                {
                    string? archiveParent = Path.GetDirectoryName(_archivePath);
                    if (!string.IsNullOrEmpty(archiveParent))
                    {
                        _ = NavigateAsync(archiveParent);
                    }
                }

                return;
            }

            if (_currentPath.Length == 0)
            {
                return;
            }

            string? parent = Path.GetDirectoryName(_currentPath.TrimEnd('\\'));
            if (!string.IsNullOrEmpty(parent))
            {
                _ = NavigateAsync(parent);
            }
        }

        private void RefreshButton_Click(object sender, RoutedEventArgs e)
        {
            if (_currentPath.Length > 0)
            {
                _ = NavigateAsync(DisplayPath, addHistory: false);
            }
        }

        private async void GoButton_Click(object sender, RoutedEventArgs e)
        {
            if (await NavigateAsync(PathBox.Text))
            {
                // 导航成功后把焦点交给列表：随后的 Ctrl+A / Ctrl+V / 键入定位直接生效
                FileTable.Focus(FocusState.Programmatic);
            }
            else
            {
                PathBox.Text = DisplayPath;
            }
        }

        private async void PathBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                if (await NavigateAsync(PathBox.Text))
                {
                    FileTable.Focus(FocusState.Programmatic);
                }
                else
                {
                    PathBox.Text = DisplayPath;
                }
            }
        }

        private void OnViewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            bool control = IsKeyDown(VirtualKey.Control);
            bool alt = IsKeyDown(VirtualKey.Menu);
            bool textInputFocused =
                FocusManager.GetFocusedElement(XamlRoot) is TextBox or ComboBox;

            if (control)
            {
                switch (e.Key)
                {
                    case VirtualKey.F when TryBeginChord(e.Key):
                        ShowSearch();
                        e.Handled = true;
                        break;
                    case VirtualKey.A when !textInputFocused && TryBeginChord(e.Key):
                        // 列表自己已处理 Ctrl+A 时（e.Handled）只记录去抖，避免重复全选
                        if (!e.Handled)
                        {
                            FileTable.SelectAll();
                        }

                        e.Handled = true;
                        break;
                    case VirtualKey.C when !textInputFocused && TryBeginChord(e.Key):
                        if (IsKeyDown(VirtualKey.Shift))
                        {
                            CopySelectedPaths();
                        }
                        else
                        {
                            SetClipboard(cut: false);
                        }

                        e.Handled = true;
                        break;
                    case VirtualKey.X when !textInputFocused && TryBeginChord(e.Key):
                        SetClipboard(cut: true);
                        e.Handled = true;
                        break;
                    case VirtualKey.V when !textInputFocused && TryBeginChord(e.Key):
                        _ = PasteAsync(forceKernel: IsKeyDown(VirtualKey.Shift));
                        e.Handled = true;
                        break;
                }

                return;
            }

            if (alt || textInputFocused)
            {
                return;
            }

            // F2：重命名当前选中项
            if (e.Key == VirtualKey.F2)
            {
                _ = RenameSelectedAsync();
                e.Handled = true;
                return;
            }

            // 直接输入文件名开头自动定位（与资源管理器一致的键入定位）
            char? typed = GetTypeAheadChar(e.Key);
            if (typed is null)
            {
                return;
            }

            _typeAhead.Append(typed.Value);
            if (!SelectByPrefix(_typeAhead.ToString()) && _typeAhead.Length > 1)
            {
                // 多字符前缀无匹配时，用最后一个字符重新开始定位
                _typeAhead.Clear();
                _typeAhead.Append(typed.Value);
                SelectByPrefix(_typeAhead.ToString());
            }

            _typeAheadTimer?.Stop();
            _typeAheadTimer?.Start();
            e.Handled = true;
        }

        /// <summary>当前焦点是否在本页内（含顶部标签按钮）；没有焦点也算。</summary>
        private bool IsFocusInSamePageOrNone()
        {
            object? focused = FocusManager.GetFocusedElement(XamlRoot);
            if (focused is null)
            {
                return true;
            }

            DependencyObject? page = this;
            while (page is not null and not Page)
            {
                page = VisualTreeHelper.GetParent(page);
            }

            if (page is null || focused is not DependencyObject element)
            {
                return false;
            }

            while (element is not null)
            {
                if (ReferenceEquals(element, page))
                {
                    return true;
                }

                element = VisualTreeHelper.GetParent(element);
            }

            return false;
        }

        /// <summary>
        /// 焦点是否位于当前 XamlRoot 中「已打开」的 Popup（对话框、菜单、下拉框等）内。
        /// 弹层在独立视觉树中，键盘交给它处理；窗口正常内容（含导航栏、标题栏、列表）都返回 false。
        /// </summary>
        private bool IsFocusInOpenPopup()
        {
            if (XamlRoot is null)
            {
                return false;
            }

            object? focused = FocusManager.GetFocusedElement(XamlRoot);
            if (focused is not DependencyObject element)
            {
                return false;
            }

            foreach (Popup popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot))
            {
                if (popup.Child is not DependencyObject child)
                {
                    continue;
                }

                for (DependencyObject? current = element; current is not null;
                     current = VisualTreeHelper.GetParent(current))
                {
                    if (ReferenceEquals(current, child))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>当前焦点元素类型名（诊断日志用）。</summary>
        private string FocusedElementName() =>
            XamlRoot is null
                ? "null"
                : FocusManager.GetFocusedElement(XamlRoot)?.GetType().Name ?? "null";

        private static bool IsKeyDown(VirtualKey key)
        {
            return (InputKeyboardSource.GetKeyStateForCurrentThread(key)
                & CoreVirtualKeyStates.Down) != 0;
        }

        private static char? GetTypeAheadChar(VirtualKey key)
        {
            if (key >= VirtualKey.A && key <= VirtualKey.Z)
            {
                return (char)('a' + ((int)key - (int)VirtualKey.A));
            }

            if (key >= VirtualKey.Number0 && key <= VirtualKey.Number9)
            {
                return (char)('0' + ((int)key - (int)VirtualKey.Number0));
            }

            if (key >= VirtualKey.NumberPad0 && key <= VirtualKey.NumberPad9)
            {
                return (char)('0' + ((int)key - (int)VirtualKey.NumberPad0));
            }

            return key == VirtualKey.Space ? ' ' : null;
        }

        /// <summary>选中并滚动到第一个以指定前缀开头的项目。</summary>
        private bool SelectByPrefix(string prefix)
        {
            if (prefix.Length == 0)
            {
                return false;
            }

            FileRecord? match = _records.FirstOrDefault(
                record => record.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                return false;
            }

            FileTable.SelectedItem = match;
            FileTable.ScrollIntoView(match);
            return true;
        }

        private void ShowSearch()
        {
            SearchBox.Visibility = Visibility.Visible;
            SearchBox.Focus(FocusState.Programmatic);
            SearchBox.SelectAll();
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_suppressSearch)
            {
                return;
            }

            ApplyFilter();
        }

        private void SearchBox_LostFocus(object sender, RoutedEventArgs e)
        {
            // 失焦且内容为空：收起搜索框
            if (SearchBox.Text.Length == 0)
            {
                SearchBox.Visibility = Visibility.Collapsed;
            }
        }

        private void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                ClearSearch();
                FileTable.Focus(FocusState.Programmatic);
            }
            else if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                FileTable.Focus(FocusState.Programmatic);
            }
        }

        private void ClearSearch()
        {
            _suppressSearch = true;
            SearchBox.Text = string.Empty;
            _suppressSearch = false;
            SearchBox.Visibility = Visibility.Collapsed;
            ApplyFilter();
        }

        // ------------------------------------------------------------------
        // 行内容
        // ------------------------------------------------------------------

        private FrameworkElement CreateCell(object item, string key)
        {
            if (item is not FileRecord record)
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

                    panel.Children.Add(CreateFileIcon(record));

                    var text = new TextBlock
                    {
                        Text = record.Name,
                        FontSize = 13,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    panel.Children.Add(text);

                    if (_filterRunning && FileFilterService.IsPathProtected(GetProtectionPath(record)))
                    {
                        var lockIcon = new FontIcon
                        {
                            Glyph = "\uE72E",
                            FontSize = 11,
                            VerticalAlignment = VerticalAlignment.Center,
                            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                                Microsoft.UI.ColorHelper.FromArgb(0xFF, 0xE8, 0xA0, 0x30)),
                        };
                        ToolTipService.SetToolTip(lockIcon, Localization.T("FileProtectedBadge"));
                        panel.Children.Add(lockIcon);
                    }

                    ToolTipService.SetToolTip(panel, record.FullPath);
                    return panel;
                }

                case "size":
                {
                    var text = new TextBlock
                    {
                        Text = record.SizeText,
                        FontSize = 13,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    return text;
                }

                case "type":
                {
                    var text = new TextBlock
                    {
                        Text = record.TypeText,
                        FontSize = 13,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    return text;
                }

                case "modified":
                {
                    var text = new TextBlock
                    {
                        Text = record.ModifiedText,
                        FontSize = 13,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    return text;
                }

                default:
                    return new TextBlock();
            }
        }

        /// <summary>行首图标：先显示通用字形，Shell 图标异步加载成功后替换。</summary>
        private FrameworkElement CreateFileIcon(FileRecord record)
        {
            var host = new Grid
            {
                Width = 16,
                Height = 16,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var fallback = new FontIcon
            {
                Glyph = record.IsDirectory ? "\uE8B7" : "\uE7C3",
                FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            var image = new Image
            {
                Width = 16,
                Height = 16,
                Stretch = Stretch.Uniform,
            };

            host.Children.Add(fallback);
            host.Children.Add(image);
            _ = SetFileIconAsync(record, image, fallback);
            return host;
        }

        private async Task SetFileIconAsync(FileRecord record, Image image, FontIcon fallback)
        {
            // 虚拟视图（数据流 / 压缩包）没有真实文件，保留通用图标
            if (IsSpecialView)
            {
                return;
            }

            string key = GetIconCacheKey(record);
            if (FileIconCache.TryGetValue(key, out ImageSource? cached))
            {
                image.Source = cached;
                fallback.Visibility = Visibility.Collapsed;
                return;
            }

            IconPixels? pixels = await Task.Run(() => ExtractShellIconPixels(record));
            if (pixels is null)
            {
                return;
            }

            ImageSource? source = await WindowIconLoader.CreateSourceAsync(pixels);
            if (source is null)
            {
                return;
            }

            FileIconCache.TryAdd(key, source);
            image.Source = source;
            fallback.Visibility = Visibility.Collapsed;
        }

        private static string GetIconCacheKey(FileRecord record)
        {
            if (record.IsDirectory)
            {
                return "<dir>";
            }

            string extension = Path.GetExtension(record.Name).ToLowerInvariant();
            return extension is ".exe" or ".ico" or ".lnk" or ".url" or ".msi"
                or ".scr" or ".com" or ".cpl" or ".appref-ms"
                ? "path:" + record.FullPath
                : "ext:" + extension;
        }

        private static IconPixels? ExtractShellIconPixels(FileRecord record)
        {
            try
            {
                // 一律使用 SHGFI_USEFILEATTRIBUTES：仅按名称与属性取通用图标，
                // 不让 shell 加载第三方图标/属性处理程序（那会在本进程内崩溃）。
                uint attributes = record.IsDirectory
                    ? 0x10u  // FILE_ATTRIBUTE_DIRECTORY
                    : 0x80u; // FILE_ATTRIBUTE_NORMAL
                return WindowIconLoader.ExtractShellIcon(
                    record.Name, attributes, useFileAttributes: true);
            }
            catch
            {
                return null;
            }
        }

        private static IComparable? GetSortValue(object item, string key)
        {
            if (item is not FileRecord record)
            {
                return null;
            }

            return key switch
            {
                "name" => record.Name,
                "size" => record.Size,
                "type" => record.IsDirectory ? 0 : 1,
                "modified" => record.Modified,
                _ => null,
            };
        }

        private static string FormatSize(long size)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double value = size;
            int unit = 0;
            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }

            return unit == 0
                ? $"{size} {units[unit]}"
                : $"{value:0.#} {units[unit]}";
        }

        // ------------------------------------------------------------------
        // 右键菜单
        // ------------------------------------------------------------------

        private void ShowFileMenu(FileRecord clicked, Windows.Foundation.Point position)
        {
            List<FileRecord> selection = FileTable.SelectedItems.OfType<FileRecord>().ToList();
            var flyout = new MenuFlyout();

            if (IsArchiveView)
            {
                AddArchiveMenu(flyout, clicked, selection);
            }
            else
            {
                AddNormalMenu(flyout, clicked, selection);
            }

            flyout.ShowAt(FileTable, position);
        }

        private void AddArchiveMenu(MenuFlyout flyout, FileRecord clicked, List<FileRecord> selection)
        {
            var open = CreateMenuItem("FileOpen", "\uE8E5", () => OpenRecord(clicked));
            open.IsEnabled = selection.Count <= 1;
            flyout.Items.Add(open);
            flyout.Items.Add(new MenuFlyoutSeparator());

            flyout.Items.Add(CreateMenuItem(
                "FileArchiveExtractHere", "\uE896", () => _ = ExtractArchiveAsync(toSubfolder: false)));
            flyout.Items.Add(CreateMenuItem(
                "FileArchiveExtractTo", "\uE8B7", () => _ = ExtractArchiveAsync(toSubfolder: true)));
        }

        private void AddNormalMenu(MenuFlyout flyout, FileRecord clicked, List<FileRecord> selection)
        {
            var open = CreateMenuItem("FileOpen", "\uE8E5", () => OpenRecord(clicked));
            open.IsEnabled = selection.Count <= 1;
            flyout.Items.Add(open);

            var rename = CreateMenuItem("FileRename", "\uE8AC", () => _ = RenameSelectedAsync());
            rename.IsEnabled = selection.Count == 1;
            rename.KeyboardAcceleratorTextOverride = "F2";
            flyout.Items.Add(rename);

            // 查看文件交换数据流（仅普通视图、文件、仅单选项）
            if (!IsAdsView)
            {
                var ads = CreateMenuItem(
                    "FileAdsView", "\uE8A5", () => _ = NavigateAdsAsync(clicked.FullPath, addHistory: true));
                ads.IsEnabled = !clicked.IsDirectory && selection.Count <= 1;
                flyout.Items.Add(ads);
            }

            flyout.Items.Add(new MenuFlyoutSeparator());

            var copyPath = CreateMenuItem("FileCopyPath", "\uE8C8", CopySelectedPaths);
            copyPath.IsEnabled = selection.Count > 0;
            copyPath.KeyboardAcceleratorTextOverride = "Ctrl+Shift+C";
            flyout.Items.Add(copyPath);

            bool kernel = IsKeyDown(VirtualKey.Control);
            flyout.Items.Add(CreateMenuItem(
                "FileCopy", "\uE8C8", () => SetClipboard(cut: false)));
            flyout.Items.Add(CreateMenuItem(
                "FileCut", "\uE8C6", () => SetClipboard(cut: true)));

            var paste = CreateMenuItem(
                "FilePaste", "\uE77F", () => _ = PasteAsync(forceKernel: kernel));
            paste.IsEnabled = _clipboardPaths.Count > 0;
            flyout.Items.Add(paste);
            flyout.Items.Add(new MenuFlyoutSeparator());

            var compress = new MenuFlyoutSubItem
            {
                Text = Localization.T("FileCompress"),
                Icon = new FontIcon { Glyph = "\uE8B7", FontSize = 14 },
                IsEnabled = selection.Count > 0,
            };
            compress.Items.Add(CreateMenuItem(
                "FileCompress7z",
                "\uE7C3",
                () => _ = ShowCompressDialogAsync(
                    ArchiveCompressionService.ArchiveKind.SevenZip, selection)));
            compress.Items.Add(CreateMenuItem(
                "FileCompressZip",
                "\uE7C3",
                () => _ = ShowCompressDialogAsync(
                    ArchiveCompressionService.ArchiveKind.Zip, selection)));
            flyout.Items.Add(compress);
            flyout.Items.Add(new MenuFlyoutSeparator());

            if (!IsSpecialView)
            {
                var unlock = CreateMenuItem(
                    "FileUnlockMenu", "\uE785", () => _ = UnlockSelectedAsync());
                unlock.IsEnabled = selection.Count > 0;
                flyout.Items.Add(unlock);
                flyout.Items.Add(new MenuFlyoutSeparator());
            }

            flyout.Items.Add(CreateMenuItem("FileDelete", "\uE74D", () => _ = DeleteSelectedAsync(useDriver: false)));
            flyout.Items.Add(new MenuFlyoutSeparator());
            flyout.Items.Add(CreateMenuItem(
                "FileProtectFilterMenu",
                "\uE72E",
                () => _ = ProtectSelectedAsync(FileFilterService.ProtectMode.Filter)));
            flyout.Items.Add(CreateMenuItem(
                "FileProtectOccupyMenu",
                "\uE72E",
                () => _ = ProtectSelectedAsync(FileFilterService.ProtectMode.Occupy)));
            flyout.Items.Add(CreateMenuItem("FileUnprotectMenu", "\uE785", () => _ = UnprotectSelectedAsync()));
        }

        private static MenuFlyoutItem CreateMenuItem(string textKey, string glyph, Action action)
        {
            var item = new MenuFlyoutItem
            {
                Text = Localization.T(textKey),
                Icon = new FontIcon { Glyph = glyph, FontSize = 14 },
            };
            item.Click += (_, _) => action();
            return item;
        }

        private static async Task OpenFileAsync(string path)
        {
            try
            {
                if (!File.Exists(path))
                {
                    ToastService.Show(string.Format(
                        Localization.T("FileOpenFailed"),
                        Localization.T("FileOpenMissing")));
                    return;
                }

                StorageFile storageFile = await StorageFile.GetFileFromPathAsync(path);
                bool launched = await Launcher.LaunchFileAsync(storageFile);
                if (launched)
                {
                    AppLog.Operation($"打开文件：{path}");
                }
                else
                {
                    AppLog.Error($"打开文件失败：{path}（Launcher 未启动关联程序）");
                    ToastService.Show(string.Format(
                        Localization.T("FileOpenFailed"),
                        Localization.T("FileOpenMissing")));
                }
            }
            catch (Exception ex)
            {
                AppLog.Error($"打开文件失败：{path}", ex);
                ToastService.Show(string.Format(Localization.T("FileOpenFailed"), ex.Message));
            }
        }

        /// <summary>双击 / 回车打开列表项（按当前视图区分数据流、压缩包与普通文件）。</summary>
        private void OpenRecord(FileRecord record)
        {
            if (_adsHostFile is not null)
            {
                _ = ShowAdsStreamContentAsync(
                    _adsHostFile,
                    record.AdsStreamRaw ?? record.Name,
                    updatePathBox: true);
                return;
            }

            if (_archivePath is not null)
            {
                if (record.IsDirectory)
                {
                    _ = NavigateArchiveAsync(
                        _archivePath,
                        CombineArchivePrefix(_archivePrefix, record.Name));
                }
                else
                {
                    _ = OpenArchiveEntryAsync(record.Name);
                }

                return;
            }

            if (record.IsDirectory)
            {
                _ = NavigateAsync(record.FullPath);
            }
            else if (ArchiveService.IsArchiveFile(record.FullPath))
            {
                // 压缩包在文件列表内浏览（地址栏显示 压缩包\内部路径）
                _ = NavigateArchiveAsync(record.FullPath, string.Empty);
            }
            else
            {
                _ = OpenFileAsync(record.FullPath);
            }
        }

        private static string CombineArchivePrefix(string prefix, string name) =>
            prefix.Length == 0 ? name : prefix + "\\" + name;

        /// <summary>把压缩包内的文件解压到临时目录后用默认程序打开。</summary>
        private async Task OpenArchiveEntryAsync(string entryName)
        {
            if (_archivePath is null)
            {
                return;
            }

            string archive = _archivePath;
            string internalName = CombineArchivePrefix(_archivePrefix, entryName);
            string tempRoot = Path.Combine(
                Path.GetTempPath(),
                "WindowsPowerTools",
                "archive",
                ArchiveService.GetStableKey(archive));
            string destination = Path.GetFullPath(Path.Combine(tempRoot, internalName));
            string rootWithSeparator = Path.GetFullPath(tempRoot).TrimEnd('\\') + "\\";
            if (!destination.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
            {
                ToastService.Show(string.Format(
                    Localization.T("FileArchiveInvalidPath"), internalName));
                return;
            }

            try
            {
                await Task.Run(() => ArchiveService.ExtractEntry(archive, internalName, destination));
                await OpenFileAsync(destination);
            }
            catch (Exception ex)
            {
                AppLog.Error($"打开压缩包内文件失败：{archive}!{internalName}", ex);
                ToastService.Show(string.Format(
                    Localization.T("FileArchiveEntryOpenFailed"), ex.Message));
            }
        }

        /// <summary>解压整个压缩包到压缩包所在目录，或解压到以其名命名的新文件夹。</summary>
        private async Task ExtractArchiveAsync(bool toSubfolder)
        {
            if (_busy || _archivePath is null)
            {
                return;
            }

            string archive = _archivePath;
            string? parent = Path.GetDirectoryName(archive);
            if (string.IsNullOrEmpty(parent))
            {
                ToastService.Show(string.Format(
                    Localization.T("FileArchiveExtractFailed"),
                    Localization.T("FileUnknownError")));
                return;
            }

            string destination = toSubfolder
                ? GetUniqueDirectoryPath(Path.Combine(
                    parent, Path.GetFileNameWithoutExtension(archive)))
                : parent;

            CancellationToken token = BeginOperation();
            ToastService.ShowProgress(
                Localization.T("FileArchiveExtracting"),
                indeterminate: true,
                onStop: CancelCurrentOperation);

            bool ok = false;
            string? error = null;
            try
            {
                await Task.Run(
                    () => ArchiveService.ExtractAll(archive, destination, token), token);
                ok = true;
            }
            catch (OperationCanceledException)
            {
                // 由下方统一提示已停止
            }
            catch (Exception ex)
            {
                error = ex.Message;
                AppLog.Error($"解压失败：{archive} → {destination}", ex);
            }
            finally
            {
                EndOperation();
            }

            if (error is not null)
            {
                ToastService.Show(string.Format(Localization.T("FileArchiveExtractFailed"), error));
            }
            else if (ok)
            {
                ToastService.Show(string.Format(Localization.T("FileArchiveExtractDone"), destination));
            }
            else
            {
                ToastService.Show(string.Format(Localization.T("FileStoppedWithCount"), 0));
            }
        }

        private static string GetUniqueDirectoryPath(string path)
        {
            if (!Directory.Exists(path) && !File.Exists(path))
            {
                return path;
            }

            string? parent = Path.GetDirectoryName(path);
            string name = Path.GetFileName(path);
            for (int index = 2; index < 1000; index++)
            {
                string candidate = Path.Combine(parent ?? string.Empty, $"{name} ({index})");
                if (!Directory.Exists(candidate) && !File.Exists(candidate))
                {
                    return candidate;
                }
            }

            return Path.Combine(parent ?? string.Empty, $"{name} ({Environment.TickCount64})");
        }

        private const int MaxAdsBytes = 1024 * 1024;

        /// <summary>查看指定备用数据流：地址栏临时显示 file:stream，内容在只读对话框中展示。</summary>
        private async Task ShowAdsStreamContentAsync(
            string file, string streamName, bool updatePathBox)
        {
            string streamPath = streamName.StartsWith(":", StringComparison.Ordinal)
                ? file + streamName
                : file + ":" + streamName;
            string displayName = streamName.TrimStart(':');
            int dataSuffix = displayName.LastIndexOf(":$DATA", StringComparison.OrdinalIgnoreCase);
            if (dataSuffix >= 0)
            {
                displayName = displayName.Substring(0, dataSuffix);
            }

            string previousPath = PathBox.Text;
            if (updatePathBox)
            {
                PathBox.Text = file + ":" + displayName;
            }

            byte[] data = Array.Empty<byte>();
            bool truncated = false;
            string? error = null;
            try
            {
                (data, truncated) = await Task.Run(
                    () => NtfsStreamService.Read(streamPath, MaxAdsBytes));
            }
            catch (Exception ex)
            {
                error = ex.Message;
                AppLog.Error($"读取数据流失败：{streamPath}", ex);
            }

            if (updatePathBox)
            {
                PathBox.Text = previousPath;
            }

            if (error is not null)
            {
                await ShowMessageAsync(
                    Localization.T("FileAdsView"),
                    string.Format(Localization.T("FileAdsReadFailed"), error));
                return;
            }

            var panel = new StackPanel { Spacing = 8 };
            if (truncated)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = Localization.T("FileAdsTruncated"),
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = new SolidColorBrush(
                        Microsoft.UI.ColorHelper.FromArgb(0xFF, 0xE8, 0xA0, 0x30)),
                });
            }

            panel.Children.Add(new TextBox
            {
                Text = FormatStreamContent(data, out _),
                IsReadOnly = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.NoWrap,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                MinWidth = 640,
                MinHeight = 320,
                MaxHeight = 460,
            });

            var dialog = new ContentDialog
            {
                RequestedTheme = AppSettings.Theme,
                XamlRoot = XamlRoot,
                Title = string.Format(Localization.T("FileAdsTitle"), displayName),
                Content = new ScrollViewer
                {
                    Content = panel,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                },
                CloseButtonText = Localization.T("Close"),
                DefaultButton = ContentDialogButton.Close,
            };
            await dialog.ShowAsync();
        }

        /// <summary>文本流直接显示；二进制流以十六进制 + ASCII 预览显示。</summary>
        private static string FormatStreamContent(byte[] data, out bool binary)
        {
            if (data.Length == 0)
            {
                binary = false;
                return string.Empty;
            }

            int printable = 0;
            for (int index = 0; index < data.Length; index++)
            {
                byte value = data[index];
                if (value == 0 && index < 512)
                {
                    printable = -1;
                    break;
                }

                if (value is >= 0x20 or 9 or 10 or 13)
                {
                    printable++;
                }
            }

            binary = printable < 0 || printable * 100 / data.Length < 85;
            if (!binary)
            {
                try
                {
                    return new UTF8Encoding(false, true).GetString(data);
                }
                catch (DecoderFallbackException)
                {
                    // 不是 UTF-8：按十六进制展示
                }
            }

            binary = true;
            var builder = new StringBuilder(data.Length * 3);
            int rows = Math.Min(data.Length, 64 * 1024);
            for (int offset = 0; offset < rows; offset += 16)
            {
                builder.Append(offset.ToString("X8")).Append("  ");
                int count = Math.Min(16, rows - offset);
                for (int index = 0; index < 16; index++)
                {
                    builder.Append(index < count
                        ? data[offset + index].ToString("X2")
                        : "  ").Append(index == 7 ? "  " : " ");
                }

                builder.Append(' ');
                for (int index = 0; index < count; index++)
                {
                    byte value = data[offset + index];
                    builder.Append(value is >= 0x20 and < 0x7F ? (char)value : '.');
                }

                builder.AppendLine();
            }

            return builder.ToString();
        }

        // ------------------------------------------------------------------
        // 新建文件 / 文件夹
        // ------------------------------------------------------------------

        private async void NewFolder_Click(object sender, RoutedEventArgs e) =>
            await CreateNewItemAsync(isDirectory: true);

        private async void NewFile_Click(object sender, RoutedEventArgs e) =>
            await CreateNewItemAsync(isDirectory: false);

        /// <summary>
        /// 在当前文件夹新建文件 / 文件夹；按住 Ctrl 点击使用内核驱动（R0），
        /// 否则使用普通用户态 API。
        /// </summary>
        private async Task CreateNewItemAsync(bool isDirectory)
        {
            if (_busy)
            {
                return;
            }

            if (IsAdsView)
            {
                await CreateNewStreamAsync(isDirectory);
                return;
            }

            if (IsArchiveView || _currentPath.Length == 0)
            {
                ToastService.Show(Localization.T("FileSpecialViewUnsupported"));
                return;
            }

            bool useKernel = IsKeyDown(VirtualKey.Control);
            if (useKernel && !DriverClient.IsDriverRunning())
            {
                if (!await ProcessExplorerView.EnsureKernelReadyAsync(XamlRoot))
                {
                    useKernel = false;
                }
            }

            string baseName = Localization.T(isDirectory ? "FileNewFolderName" : "FileNewFileName");
            string extension = isDirectory ? string.Empty : ".txt";
            string target = GetUniqueNewPath(_currentPath, baseName, extension);
            string name = Path.GetFileName(target);

            try
            {
                if (useKernel)
                {
                    string? ntPath = TryGetNtPath(target);
                    if (ntPath is null)
                    {
                        throw new IOException(Localization.T("FilePathResolveFailed"));
                    }

                    int status;
                    DriverCallState state = isDirectory
                        ? DriverClient.KernelCreateDirectory(ntPath, out status)
                        : DriverClient.KernelCreateFile(ntPath, out status);
                    if (state != DriverCallState.Success)
                    {
                        throw new IOException(string.Format(
                            Localization.T("FileKernelCreateFailed"), FormatKernelStatus(status)));
                    }
                }
                else
                {
                    try
                    {
                        if (isDirectory)
                        {
                            Directory.CreateDirectory(target);
                        }
                        else
                        {
                            using (File.Create(target))
                            {
                                // 仅创建空文件
                            }
                        }
                    }
                    catch (Exception normalError)
                    {
                        // 统一策略：普通模式失败时询问用户，不自动升级到内核模式
                        if (!await ConfirmKernelRetryAsync(
                                Localization.T("FileOperationCreate"), 1))
                        {
                            AppLog.Operation($"新建：普通模式失败，用户取消内核重试：{target}");
                            throw;
                        }

                        if (!await EnsureKernelRetryReadyAsync())
                        {
                            throw;
                        }

                        string? ntPath = TryGetNtPath(target);
                        if (ntPath is null)
                        {
                            throw;
                        }

                        try
                        {
                            if (File.Exists(target))
                            {
                                File.Delete(target);
                            }
                        }
                        catch
                        {
                            // 残留的空文件删不掉时交给内核 FILE_OPEN_IF 处理
                        }

                        int status;
                        DriverCallState state = isDirectory
                            ? DriverClient.KernelCreateDirectory(ntPath, out status)
                            : DriverClient.KernelCreateFile(ntPath, out status);
                        if (state != DriverCallState.Success)
                        {
                            throw new IOException(
                                string.Format(
                                    Localization.T("FileKernelCreateFailed"),
                                    FormatKernelStatus(status)),
                                normalError);
                        }

                        useKernel = true;
                        AppLog.Operation(
                            $"新建：普通模式失败，已按用户确认改用内核 API：{target}");
                    }
                }

                AppLog.Operation(
                    $"新建{(isDirectory ? "文件夹" : "文件")}：{target}" +
                    $"（{(useKernel ? "内核 API" : "普通 API")}）");
                ToastService.Show(string.Format(Localization.T("FileNewDone"), name));
            }
            catch (Exception ex)
            {
                AppLog.Error($"新建失败：{target}", ex);
                ToastService.Show(string.Format(Localization.T("FileNewFailed"), ex.Message));
                return;
            }

            await NavigateAsync(_currentPath, addHistory: false);
            _pendingSelectPath = target;
            ApplyPendingSelection();
        }

        /// <summary>数据流视图中的“新建文件”：在宿主文件上创建一个空数据流。</summary>
        private async Task CreateNewStreamAsync(bool isDirectory)
        {
            if (_adsHostFile is null)
            {
                return;
            }

            if (isDirectory)
            {
                ToastService.Show(Localization.T("FileAdsFolderUnsupported"));
                return;
            }

            string host = _adsHostFile;
            string name = NtfsStreamService.GetUniqueStreamName(
                host, Localization.T("FileNewFileName"));

            try
            {
                using (File.Create(host + ":" + name))
                {
                    // 仅创建空数据流
                }

                AppLog.Operation($"新建数据流：{host}:{name}");
                ToastService.Show(string.Format(Localization.T("FileNewDone"), name));
            }
            catch (Exception ex)
            {
                AppLog.Error($"新建数据流失败：{host}:{name}", ex);
                ToastService.Show(string.Format(Localization.T("FileNewFailed"), ex.Message));
                return;
            }

            await NavigateAsync(DisplayPath, addHistory: false);
            _pendingSelectPath = host + ":" + name + ":$DATA";
            ApplyPendingSelection();
        }

        // ------------------------------------------------------------------
        // 重命名
        // ------------------------------------------------------------------

        private async Task RenameSelectedAsync()
        {
            if (_busy)
            {
                return;
            }

            if (IsArchiveView)
            {
                ToastService.Show(Localization.T("FileSpecialViewUnsupported"));
                return;
            }

            List<FileRecord> selected = FileTable.SelectedItems.OfType<FileRecord>().ToList();
            if (selected.Count != 1)
            {
                return;
            }

            FileRecord record = selected[0];
            var nameBox = new TextBox
            {
                Text = record.Name,
                MinWidth = 360,
                MaxLength = 255,
            };
            nameBox.SelectAll();

            var dialog = new ContentDialog
            {
                RequestedTheme = AppSettings.Theme,
                XamlRoot = XamlRoot,
                Title = Localization.T("FileRenameTitle"),
                Content = new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new TextBlock { Text = Localization.T("FileRenameLabel") },
                        nameBox,
                    },
                },
                PrimaryButtonText = Localization.T("FileRenamePrimary"),
                CloseButtonText = Localization.T("WindowCancel"),
                DefaultButton = ContentDialogButton.Primary,
            };

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            string newName = nameBox.Text.Trim();
            if (!TryValidateNewName(newName, out string validationError))
            {
                ToastService.Show(Localization.T(validationError));
                return;
            }

            bool ads = IsAdsView && _adsHostFile is not null;
            string host = _adsHostFile ?? string.Empty;

            if (ads)
            {
                if (string.Equals(newName, record.Name, StringComparison.Ordinal))
                {
                    return;
                }

                if (NtfsStreamService.StreamExists(host, newName))
                {
                    ToastService.Show(Localization.T("FileRenameExists"));
                    return;
                }

                CancellationToken token = BeginOperation();
                try
                {
                    string targetStream = host + ":" + newName;
                    await Task.Run(() =>
                    {
                        NtfsStreamService.CopyTo(record.FullPath, targetStream, token);
                        File.Delete(record.FullPath);
                    }, token);

                    AppLog.Operation($"重命名数据流：{record.FullPath} → {targetStream}");
                    ToastService.Show(string.Format(Localization.T("FileRenameDone"), newName));
                }
                catch (OperationCanceledException)
                {
                    ToastService.Show(string.Format(Localization.T("FileStoppedWithCount"), 0));
                    return;
                }
                catch (Exception ex)
                {
                    AppLog.Error($"重命名数据流失败：{record.FullPath}", ex);
                    ToastService.Show(string.Format(Localization.T("FileRenameFailed"), ex.Message));
                    return;
                }
                finally
                {
                    EndOperation();
                }

                await NavigateAsync(DisplayPath, addHistory: false);
                _pendingSelectPath = host + ":" + newName + ":$DATA";
                ApplyPendingSelection();
                return;
            }

            string? parent = Path.GetDirectoryName(record.FullPath);
            if (string.IsNullOrEmpty(parent))
            {
                return;
            }

            string target = Path.Combine(parent, newName);
            if (string.Equals(target, record.FullPath, StringComparison.Ordinal))
            {
                return;
            }

            if (File.Exists(target) || Directory.Exists(target))
            {
                ToastService.Show(Localization.T("FileRenameExists"));
                return;
            }

            CancellationToken renameToken = BeginOperation();
            try
            {
                await Task.Run(() =>
                {
                    renameToken.ThrowIfCancellationRequested();
                    if (record.IsDirectory)
                    {
                        Directory.Move(record.FullPath, target);
                    }
                    else
                    {
                        File.Move(record.FullPath, target);
                    }
                }, renameToken);

                AppLog.Operation($"重命名：{record.FullPath} → {target}");
                ToastService.Show(string.Format(Localization.T("FileRenameDone"), newName));
            }
            catch (OperationCanceledException)
            {
                ToastService.Show(string.Format(Localization.T("FileStoppedWithCount"), 0));
                return;
            }
            catch (Exception ex)
            {
                AppLog.Error($"重命名失败：{record.FullPath}", ex);
                ToastService.Show(string.Format(Localization.T("FileRenameFailed"), ex.Message));
                return;
            }
            finally
            {
                EndOperation();
            }

            await NavigateAsync(_currentPath, addHistory: false);
            _pendingSelectPath = target;
            ApplyPendingSelection();
        }

        /// <summary>校验文件名（数据流名称额外禁止冒号）。返回文案 Key 以外的错误信息通过 errorKey。</summary>
        private static bool TryValidateNewName(string name, out string errorKey)
        {
            errorKey = string.Empty;
            if (string.IsNullOrWhiteSpace(name))
            {
                errorKey = "FileRenameEmpty";
                return false;
            }

            if (name is "." or ".." ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                name.Contains(':'))
            {
                errorKey = "FileRenameInvalid";
                return false;
            }

            return true;
        }

        // ------------------------------------------------------------------
        // 压缩为压缩包（仅 R3）
        // ------------------------------------------------------------------

        private async Task ShowCompressDialogAsync(
            ArchiveCompressionService.ArchiveKind kind, List<FileRecord> selection)
        {
            if (_busy || selection.Count == 0 || IsArchiveView)
            {
                return;
            }

            bool ads = IsAdsView;
            if (ads && _adsHostFile is null)
            {
                return;
            }

            string formatName = kind == ArchiveCompressionService.ArchiveKind.Zip ? "ZIP" : "7z";
            string extension = kind == ArchiveCompressionService.ArchiveKind.Zip ? ".zip" : ".7z";

            var nameBox = new TextBox
            {
                Text = GetCompressDefaultName(selection),
                MinWidth = 360,
                MaxLength = 200,
            };
            nameBox.SelectAll();

            var levelCombo = new ComboBox
            {
                MinWidth = 120,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            for (int level = 0; level <= 9; level++)
            {
                levelCombo.Items.Add(level.ToString());
            }

            levelCombo.SelectedIndex = 5;

            var methodCombo = new ComboBox
            {
                MinWidth = 200,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            foreach (string key in ArchiveCompressionService.GetMethodKeys(kind))
            {
                methodCombo.Items.Add(new ComboBoxItem
                {
                    Content = GetCompressMethodLabel(key),
                    Tag = key,
                });
            }

            methodCombo.SelectedIndex = 0;

            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock { Text = Localization.T("FileCompressNameLabel") });
            panel.Children.Add(nameBox);
            panel.Children.Add(new TextBlock
            {
                Text = Localization.T("FileCompressFormatLabel") + "：" + formatName,
            });
            panel.Children.Add(new TextBlock { Text = Localization.T("FileCompressLevelLabel") });
            panel.Children.Add(levelCombo);
            panel.Children.Add(new TextBlock { Text = Localization.T("FileCompressMethodLabel") });
            panel.Children.Add(methodCombo);
            panel.Children.Add(new TextBlock
            {
                Text = Localization.T("FileCompressR3Hint"),
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(
                    Microsoft.UI.ColorHelper.FromArgb(0xFF, 0x8A, 0x8A, 0x8A)),
            });

            var dialog = new ContentDialog
            {
                RequestedTheme = AppSettings.Theme,
                XamlRoot = XamlRoot,
                Title = Localization.T("FileCompressTitle"),
                Content = panel,
                PrimaryButtonText = Localization.T("FileCompressPrimary"),
                CloseButtonText = Localization.T("WindowCancel"),
                DefaultButton = ContentDialogButton.Primary,
            };

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            string entered = nameBox.Text.Trim();
            if (entered.Length == 0 ||
                entered.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                entered.Contains('\\') ||
                entered.Contains('/'))
            {
                ToastService.Show(Localization.T("FileCompressInvalidName"));
                return;
            }

            string baseName = entered;
            if (baseName.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                baseName = baseName.Substring(0, baseName.Length - extension.Length);
            }

            if (baseName.Length == 0)
            {
                ToastService.Show(Localization.T("FileCompressInvalidName"));
                return;
            }

            string? directory = ads ? Path.GetDirectoryName(_adsHostFile!) : _currentPath;
            if (string.IsNullOrEmpty(directory))
            {
                ToastService.Show(Localization.T("FileCompressFailed"));
                return;
            }

            string archivePath = GetUniqueNewPath(directory, baseName, extension);
            string methodKey = (methodCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "default";
            await CompressSelectionAsync(
                kind, archivePath, selection.ToList(), ads, levelCombo.SelectedIndex, methodKey);
        }

        private string GetCompressDefaultName(List<FileRecord> selection)
        {
            string name;
            if (IsAdsView && _adsHostFile is not null)
            {
                name = Path.GetFileNameWithoutExtension(_adsHostFile);
            }
            else if (selection.Count == 1)
            {
                name = selection[0].IsDirectory
                    ? selection[0].Name
                    : Path.GetFileNameWithoutExtension(selection[0].Name);
            }
            else
            {
                name = Path.GetFileName(_currentPath.TrimEnd('\\'));
            }

            return string.IsNullOrWhiteSpace(name) ? "archive" : name;
        }

        private static string GetCompressMethodLabel(string key) => key switch
        {
            "default" => Localization.T("FileCompressMethodDefault"),
            "copy" => Localization.T("FileCompressMethodCopy"),
            "lzma2" => "LZMA2",
            "lzma" => "LZMA",
            "ppmd" => "PPMd",
            "bzip2" => "BZip2",
            "deflate" => "Deflate",
            _ => key,
        };

        private async Task CompressSelectionAsync(
            ArchiveCompressionService.ArchiveKind kind,
            string archivePath,
            List<FileRecord> selection,
            bool ads,
            int level,
            string methodKey)
        {
            CancellationToken token = BeginOperation();
            ToastService.ShowProgress(
                Localization.T("FileCompressProgress"), indeterminate: true);

            var progress = new Progress<int>(
                percent => ToastService.UpdateProgress(
                    percent, Localization.T("FileCompressProgress")));

            bool ok = false;
            string? error = null;
            try
            {
                if (ads)
                {
                    List<(string EntryName, string StreamPath)> items = selection
                        .Select(record => (record.Name, record.FullPath))
                        .ToList();
                    await Task.Run(
                        () => ArchiveCompressionService.CompressStreams(
                            archivePath, items, kind, level, methodKey, token, progress),
                        token);
                }
                else
                {
                    List<string> paths = selection.Select(record => record.FullPath).ToList();
                    await Task.Run(
                        () => ArchiveCompressionService.CompressPaths(
                            archivePath, paths, kind, level, methodKey, token, progress),
                        token);
                }

                ok = true;
            }
            catch (OperationCanceledException)
            {
                // 下方统一提示
            }
            catch (Exception ex)
            {
                error = ex.Message;
                AppLog.Error($"压缩失败：{archivePath}", ex);
            }
            finally
            {
                EndOperation();
            }

            if (!ok && File.Exists(archivePath))
            {
                try
                {
                    File.Delete(archivePath);
                }
                catch
                {
                    // 清理失败不影响提示
                }
            }

            if (error is not null)
            {
                ToastService.Show(string.Format(Localization.T("FileCompressFailed"), error));
                return;
            }

            if (!ok)
            {
                ToastService.Show(string.Format(Localization.T("FileStoppedWithCount"), 0));
                return;
            }

            AppLog.Operation($"创建压缩包：{archivePath}（R3）");
            ToastService.Show(string.Format(Localization.T("FileCompressDone"), archivePath));

            if (!ads)
            {
                await NavigateAsync(_currentPath, addHistory: false);
                _pendingSelectPath = archivePath;
                ApplyPendingSelection();
            }
        }

        /// <summary>生成不重名的「新建文件夹 / 新建文本文档 (n).txt」路径。</summary>
        private static string GetUniqueNewPath(string directory, string baseName, string extension)
        {
            string candidate = Path.Combine(directory, baseName + extension);
            for (int index = 2; index < 1000; index++)
            {
                if (!File.Exists(candidate) && !Directory.Exists(candidate))
                {
                    return candidate;
                }

                candidate = Path.Combine(directory, $"{baseName} ({index}){extension}");
            }

            return candidate;
        }

        // ------------------------------------------------------------------
        // 复制 / 剪切 / 粘贴
        // ------------------------------------------------------------------

        private void CopyButton_Click(object sender, RoutedEventArgs e) =>
            SetClipboard(cut: false);

        private void CutButton_Click(object sender, RoutedEventArgs e) =>
            SetClipboard(cut: true);

        /// <summary>
        /// 复制 / 剪切只做逻辑标记（填充应用内剪贴板），不触发任何文件 I/O。
        /// 是否使用内核模式只由「粘贴时」的方式决定（Ctrl+V 为 R3，Ctrl+Shift+V / Ctrl+点击为 R0）。
        /// </summary>
        private void SetClipboard(bool cut)
        {
            if (IsArchiveView)
            {
                ToastService.Show(Localization.T("FileSpecialViewUnsupported"));
                return;
            }

            List<FileRecord> selected = FileTable.SelectedItems.OfType<FileRecord>().ToList();
            if (selected.Count == 0)
            {
                return;
            }

            _clipboardPaths.Clear();
            _clipboardPaths.AddRange(selected.Select(record => record.FullPath));
            _clipboardIsCut = cut;
            UpdateClipboardUi();

            ToastService.Show(string.Format(
                Localization.T(cut ? "FileCutDone" : "FileCopyDone"), selected.Count));
        }

        /// <summary>复制选中项（含数据流）的完整路径到系统剪贴板。</summary>
        private void CopySelectedPaths()
        {
            if (IsArchiveView)
            {
                ToastService.Show(Localization.T("FileSpecialViewUnsupported"));
                return;
            }

            List<FileRecord> selected = FileTable.SelectedItems.OfType<FileRecord>().ToList();
            if (selected.Count == 0)
            {
                return;
            }

            var builder = new StringBuilder();
            foreach (FileRecord record in selected)
            {
                if (builder.Length > 0)
                {
                    builder.AppendLine();
                }

                builder.Append(GetRecordPath(record));
            }

            try
            {
                var package = new DataPackage();
                package.SetText(builder.ToString());
                Clipboard.SetContent(package);
                ToastService.Show(string.Format(Localization.T("FileCopyPathDone"), selected.Count));
            }
            catch (Exception ex)
            {
                AppLog.Error("复制文件路径失败", ex);
            }
        }

        /// <summary>列表项的完整路径（数据流去掉 :$DATA 后缀，保持可读）。</summary>
        private string GetRecordPath(FileRecord record)
        {
            if (record.AdsStreamRaw is not null && _adsHostFile is not null)
            {
                return _adsHostFile + ":" + record.Name;
            }

            return record.FullPath;
        }

        private void UpdateClipboardUi()
        {
            UpdateActionButtons();
        }

        private async void PasteButton_Click(object sender, RoutedEventArgs e) =>
            await PasteAsync(IsKeyDown(VirtualKey.Control));

        private async Task PasteAsync(bool forceKernel = false)
        {
            if (_busy)
            {
                return;
            }

            if (IsArchiveView)
            {
                ToastService.Show(Localization.T("FileSpecialViewUnsupported"));
                return;
            }

            if (_clipboardPaths.Count == 0)
            {
                ToastService.Show(Localization.T("FilePasteNothing"));
                return;
            }

            List<string> sources = _clipboardPaths.ToList();
            bool cut = _clipboardIsCut;

            // 数据流视图：把剪贴板内容写成宿主文件的数据流（仅 R3）
            if (IsAdsView)
            {
                await PasteIntoAdsAsync(sources, cut);
                return;
            }

            if (_currentPath.Length == 0)
            {
                ToastService.Show(Localization.T("FilePasteNothing"));
                return;
            }

            // 剪贴板含数据流：普通文件部分走原有逻辑，数据流部分按用户态复制
            if (sources.Any(source => NtfsStreamService.TryParseStreamPath(source, out _, out _)))
            {
                await PasteFromStreamsAsync(sources, _currentPath, cut);
                return;
            }

            string target = _currentPath;
            bool copyDelete = _cutStrategy == 1;
            bool directMove = cut && !copyDelete;
            bool hasDirectory = sources.Any(source => Directory.Exists(source));

            // 仅当本次粘贴被指定为内核模式（Ctrl+Shift+V / Ctrl+点击 / 右键 Ctrl）时才走 R0
            bool useKernel = forceKernel;
            bool kernelFallback = false;
            if (useKernel && !DriverClient.IsDriverRunning())
            {
                // 使用内核操作但驱动未加载：询问用户是否加载；取消则退回普通模式
                if (!await ProcessExplorerView.EnsureKernelReadyAsync(XamlRoot))
                {
                    useKernel = false;
                    kernelFallback = true;
                    AppLog.Error("内核粘贴：驱动未加载（用户取消），已改用普通模式");
                }
            }

            // 旧版驱动没有内核复制 IOCTL：退回普通模式（最终提示中说明）
            bool kernelUnsupported = false;
            if (useKernel && !DriverClient.IsKernelCopySupported())
            {
                useKernel = false;
                kernelUnsupported = true;
                AppLog.Error("内核粘贴：当前驱动不支持内核复制，已退回普通模式");
            }

            CancellationToken token = BeginOperation();
            PasteResult result;

            try
            {
                // 初始气泡：文件夹复制先显示统计（假进度），文件复制直接进真实进度；移动显示不确定进度
                if (useKernel)
                {
                    ToastService.ShowProgress(
                        Localization.T(cut ? "FileProgressKernelMoving" : "FileProgressKernelCopying"),
                        indeterminate: hasDirectory,
                        onStop: CancelCurrentOperation);
                }
                else if (directMove)
                {
                    ToastService.ShowProgress(
                        Localization.T("FileProgressMoving"),
                        indeterminate: true,
                        onStop: CancelCurrentOperation);
                }
                else
                {
                    ToastService.ShowProgress(
                        Localization.T(hasDirectory ? "FileProgressCounting" : "FileProgressCopying"),
                        indeterminate: hasDirectory,
                        onStop: CancelCurrentOperation);
                }

                var progress = new Progress<PasteProgress>(report =>
                {
                    if (report.Indeterminate)
                    {
                        ToastService.ShowProgress(report.Message, indeterminate: true);
                    }
                    else
                    {
                        ToastService.UpdateProgress(report.Percent, report.Message);
                    }
                });

                result = await Task.Run(
                    () => useKernel
                        ? PasteKernelCore(sources, target, cut, directMove, progress, token)
                        : PasteCore(sources, target, cut, copyDelete, progress, token),
                    token);

                // 内核复制整体失败（一个都没成功）：改用普通模式重试一次，
                // 避免按键已经被消费、用户却看不到任何结果。
                if (useKernel && !result.Cancelled && result.Ok == 0 && result.Failed > 0)
                {
                    AppLog.Error(
                        $"内核粘贴全部失败（{result.FirstError}），改用普通模式重试");
                    useKernel = false;
                    kernelFallback = true;
                    ToastService.ShowProgress(
                        Localization.T(hasDirectory ? "FileProgressCounting" : "FileProgressCopying"),
                        indeterminate: hasDirectory,
                        onStop: CancelCurrentOperation);
                    result = await Task.Run(
                        () => PasteCore(sources, target, cut, copyDelete, progress, token), token);
                }

                // 统一策略：普通粘贴整体失败时询问用户是否改用内核模式，
                // 不自动升级。仅整体失败时询问，避免已成功的项目被重复复制。
                if (!useKernel && !kernelFallback && !result.Cancelled
                    && result.Ok == 0 && result.Failed > 0
                    && DriverClient.IsKernelCopySupported())
                {
                    if (!await ConfirmKernelRetryAsync(
                            Localization.T("FileOperationPaste"), result.Failed))
                    {
                        AppLog.Operation("粘贴：普通模式失败，用户取消内核重试");
                    }
                    else if (!await EnsureKernelRetryReadyAsync())
                    {
                        AppLog.Operation("粘贴：普通模式失败，内核模式不可用");
                    }
                    else
                    {
                        AppLog.Operation(
                            $"粘贴：普通模式全部失败（{result.FirstError}），" +
                            "已按用户确认改用内核 API");
                        useKernel = true;
                        ToastService.ShowProgress(
                            Localization.T(cut
                                ? "FileProgressKernelMoving"
                                : "FileProgressKernelCopying"),
                            indeterminate: hasDirectory,
                            onStop: CancelCurrentOperation);
                        result = await Task.Run(
                            () => PasteKernelCore(
                                sources, target, cut, directMove, progress, token),
                            token);
                    }
                }

                if (cut && result.CompletedSources.Count > 0)
                {
                    foreach (string source in result.CompletedSources)
                    {
                        _clipboardPaths.Remove(source);
                    }

                    if (_clipboardPaths.Count == 0)
                    {
                        _clipboardIsCut = false;
                    }
                }

                UpdateClipboardUi();
            }
            catch (OperationCanceledException)
            {
                // 任务在开始前就被停止
                result = new PasteResult(0, 0, new List<string>(), null, true);
            }
            finally
            {
                EndOperation();
            }

            await NavigateAsync(_currentPath, addHistory: false);

            AppLog.Operation(
                $"粘贴{(cut ? "（剪切）" : string.Empty)}：成功 {result.Ok}，" +
                $"失败 {result.Failed}，取消 {(result.Cancelled ? "是" : "否")}" +
                $"（{(useKernel ? "内核 API" : "普通 API")}）");

            string modeSuffix = useKernel
                ? Localization.T("FileKernelModeSuffix")
                : kernelUnsupported
                    ? Localization.T("FileKernelOutdatedSuffix")
                    : kernelFallback
                        ? Localization.T("FileKernelFallbackSuffix")
                        : string.Empty;

            if (result.Cancelled)
            {
                ToastService.Show(string.Format(Localization.T("FileStoppedWithCount"), result.Ok));
                return;
            }

            if (result.Failed == 0)
            {
                ToastService.Show(string.Format(Localization.T("FilePasteDone"), result.Ok) + modeSuffix);
            }
            else if (result.Ok == 0)
            {
                ToastService.Show(string.Format(
                    Localization.T("FilePasteFailed"),
                    result.FirstError ?? Localization.T("FileUnknownError")) + modeSuffix);
            }
            else
            {
                ToastService.Show(string.Format(
                    Localization.T("FilePastePartial"), result.Ok, result.Failed) + modeSuffix);
            }
        }

        /// <summary>
        /// 剪贴板含数据流时的普通文件夹粘贴：数据流写入为同名文件，其它来源走原有粘贴逻辑。
        /// 仅使用用户态（R3）。
        /// </summary>
        private async Task PasteFromStreamsAsync(List<string> sources, string target, bool cut)
        {
            List<string> streamSources = sources
                .Where(source => NtfsStreamService.TryParseStreamPath(source, out _, out _))
                .ToList();
            List<string> normalSources = sources.Except(streamSources).ToList();

            int ok = 0;
            int failed = 0;
            string? firstError = null;
            var completed = new List<string>();
            bool cancelled = false;
            CancellationToken token = BeginOperation();
            ToastService.ShowProgress(
                Localization.T("FileProgressCopying"),
                indeterminate: true,
                onStop: CancelCurrentOperation);

            try
            {
                await Task.Run(() =>
                {
                    foreach (string source in streamSources)
                    {
                        if (token.IsCancellationRequested)
                        {
                            return;
                        }

                        try
                        {
                            NtfsStreamService.TryParseStreamPath(source, out _, out string rawStream);
                            string name = NtfsStreamService.GetDisplayName(rawStream);
                            if (name.Length == 0)
                            {
                                throw new IOException(Localization.T("FileRenameInvalid"));
                            }

                            string destination = GetUniqueDestination(
                                Path.Combine(target, name), isDirectory: false);
                            NtfsStreamService.CopyTo(source, destination, token);

                            if (cut)
                            {
                                File.Delete(source);
                            }

                            completed.Add(source);
                            ok++;
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            failed++;
                            firstError ??= ex.Message;
                            AppLog.Error($"从数据流复制失败：{source}", ex);
                        }
                    }
                }, token);

                if (token.IsCancellationRequested)
                {
                    cancelled = true;
                }
                else if (normalSources.Count > 0)
                {
                    PasteResult normalResult = await Task.Run(
                        () => PasteCore(
                            normalSources, target, cut, _cutStrategy == 1, null, token),
                        token);
                    ok += normalResult.Ok;
                    failed += normalResult.Failed;
                    firstError ??= normalResult.FirstError;
                    cancelled = normalResult.Cancelled;
                    if (cut)
                    {
                        completed.AddRange(normalResult.CompletedSources);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
            finally
            {
                EndOperation();
            }

            if (cut)
            {
                foreach (string source in completed)
                {
                    _clipboardPaths.Remove(source);
                }

                if (_clipboardPaths.Count == 0)
                {
                    _clipboardIsCut = false;
                }
            }

            UpdateClipboardUi();
            await NavigateAsync(_currentPath, addHistory: false);

            if (cancelled)
            {
                ToastService.Show(string.Format(Localization.T("FileStoppedWithCount"), ok));
            }
            else if (failed == 0)
            {
                ToastService.Show(string.Format(Localization.T("FilePasteDone"), ok));
            }
            else if (ok == 0)
            {
                ToastService.Show(string.Format(
                    Localization.T("FilePasteFailed"),
                    firstError ?? Localization.T("FileUnknownError")));
            }
            else
            {
                ToastService.Show(string.Format(
                    Localization.T("FilePastePartial"), ok, failed));
            }
        }

        /// <summary>把剪贴板内容粘贴成当前宿主文件的数据流（仅 R3）。</summary>
        private async Task PasteIntoAdsAsync(List<string> sources, bool cut)
        {
            if (_adsHostFile is null)
            {
                return;
            }

            string host = _adsHostFile;
            int ok = 0;
            int failed = 0;
            string? firstError = null;
            bool cancelled = false;
            var completed = new List<string>();
            CancellationToken token = BeginOperation();
            ToastService.ShowProgress(
                Localization.T("FileProgressCopying"),
                indeterminate: true,
                onStop: CancelCurrentOperation);

            try
            {
                await Task.Run(() =>
                {
                    foreach (string source in sources)
                    {
                        if (token.IsCancellationRequested)
                        {
                            return;
                        }

                        bool isStream = NtfsStreamService.TryParseStreamPath(
                            source, out _, out string rawStream);

                        try
                        {
                            string name;
                            if (isStream)
                            {
                                name = NtfsStreamService.GetDisplayName(rawStream);
                            }
                            else if (File.Exists(source))
                            {
                                name = Path.GetFileName(source);
                            }
                            else if (Directory.Exists(source))
                            {
                                throw new IOException(Localization.T("FileAdsFolderUnsupported"));
                            }
                            else
                            {
                                throw new FileNotFoundException(source);
                            }

                            if (name.Length == 0)
                            {
                                throw new IOException(Localization.T("FileRenameInvalid"));
                            }

                            name = NtfsStreamService.GetUniqueStreamName(host, name);
                            NtfsStreamService.CopyTo(source, host + ":" + name, token);

                            if (cut && (isStream || !IsSamePath(source, host)))
                            {
                                File.Delete(source);
                                completed.Add(source);
                            }

                            ok++;
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            failed++;
                            firstError ??= ex.Message;
                            AppLog.Error($"写入数据流失败：{source}", ex);
                        }
                    }
                }, token);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
            finally
            {
                EndOperation();
            }

            if (cut && completed.Count > 0)
            {
                foreach (string source in completed)
                {
                    _clipboardPaths.Remove(source);
                }

                if (_clipboardPaths.Count == 0)
                {
                    _clipboardIsCut = false;
                }
            }

            UpdateClipboardUi();
            await NavigateAsync(DisplayPath, addHistory: false);

            if (cancelled)
            {
                ToastService.Show(string.Format(Localization.T("FileStoppedWithCount"), ok));
            }
            else if (failed == 0)
            {
                ToastService.Show(string.Format(Localization.T("FileAdsPasteDone"), ok));
            }
            else if (ok == 0)
            {
                ToastService.Show(string.Format(
                    Localization.T("FileAdsPasteFailed"),
                    firstError ?? Localization.T("FileUnknownError")));
            }
            else
            {
                ToastService.Show(string.Format(
                    Localization.T("FileAdsPastePartial"), ok, failed));
            }
        }

        private static bool IsSamePath(string left, string right)
        {
            try
            {
                return string.Equals(
                    Path.GetFullPath(left), Path.GetFullPath(right),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static PasteResult PasteCore(
            List<string> sources, string target, bool cut, bool copyDelete,
            IProgress<PasteProgress>? progress, CancellationToken token)
        {
            int ok = 0;
            int failed = 0;
            string? firstError = null;
            var completed = new List<string>();
            bool directMove = cut && !copyDelete;
            bool cancelled = false;

            // 复制前先统计总字节数：文件夹递归统计（此阶段为不确定进度）
            long totalBytes = 0;
            long copiedBytes = 0;
            long lastReportTick = 0;

            if (!directMove)
            {
                bool hasDirectory = sources.Any(source => Directory.Exists(source));
                if (hasDirectory)
                {
                    progress?.Report(new PasteProgress(
                        true, 0, Localization.T("FileProgressCounting")));
                }

                foreach (string source in sources)
                {
                    if (token.IsCancellationRequested)
                    {
                        cancelled = true;
                        break;
                    }

                    try
                    {
                        if (Directory.Exists(source))
                        {
                            if (!IsSameOrSubPath(target, source))
                            {
                                totalBytes += CountDirectoryBytes(source);
                            }
                        }
                        else if (File.Exists(source))
                        {
                            totalBytes += new FileInfo(source).Length;
                        }
                    }
                    catch
                    {
                        // 统计失败不影响后续复制，进度按已统计部分推进
                    }
                }

                if (cancelled)
                {
                    return new PasteResult(0, 0, completed, null, true);
                }

                progress?.Report(new PasteProgress(
                    totalBytes <= 0,
                    0,
                    totalBytes > 0
                        ? string.Format(Localization.T("FileProgressPercent"), 0)
                        : Localization.T("FileProgressCopying")));
            }
            else
            {
                progress?.Report(new PasteProgress(
                    true, 0, Localization.T("FileProgressMoving")));
            }

            foreach (string source in sources)
            {
                if (token.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                try
                {
                    bool isDirectory = Directory.Exists(source);
                    if (!isDirectory && !File.Exists(source))
                    {
                        failed++;
                        firstError ??= Localization.T("FileSourceMissing");
                        continue;
                    }

                    // 不能把文件夹粘贴到它自身或它的子文件夹中
                    if (isDirectory && IsSameOrSubPath(target, source))
                    {
                        failed++;
                        firstError ??= Localization.T("FilePasteSelf");
                        continue;
                    }

                    string name = Path.GetFileName(source.TrimEnd('\\'));
                    string destination = Path.Combine(target, name);
                    bool move = cut && !copyDelete;

                    if (move)
                    {
                        if (File.Exists(destination) || Directory.Exists(destination))
                        {
                            failed++;
                            firstError ??= Localization.T("FileDestinationExists");
                            continue;
                        }

                        if (isDirectory)
                        {
                            MoveDirectory(source, destination);
                        }
                        else
                        {
                            File.Move(source, destination);
                        }
                    }
                    else
                    {
                        destination = GetUniqueDestination(destination, isDirectory);
                        if (isDirectory)
                        {
                            // 文件夹内单个文件失败（占用 / 权限）时继续复制其余文件，
                            // 全部结束后按「部分失败」统计，避免整棵树中途放弃
                            int copyErrors = CopyDirectoryWithProgress(
                                source,
                                destination,
                                ref copiedBytes,
                                totalBytes,
                                ref lastReportTick,
                                progress,
                                token,
                                ref firstError);

                            if (copyErrors > 0)
                            {
                                failed++;
                                continue;
                            }
                        }
                        else
                        {
                            CopyFileWithProgress(
                                source,
                                destination,
                                ref copiedBytes,
                                totalBytes,
                                ref lastReportTick,
                                progress,
                                token);
                        }

                        if (cut)
                        {
                            // 剪贴方式二：复制成功后删除源
                            if (isDirectory)
                            {
                                Directory.Delete(source, recursive: true);
                            }
                            else
                            {
                                File.Delete(source);
                            }
                        }
                    }

                    ok++;
                    completed.Add(source);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    break;
                }
                catch (Exception ex)
                {
                    failed++;
                    firstError ??= ex.Message;
                    AppLog.Error($"粘贴失败：{source} → {target}", ex);
                }
            }

            if (!cancelled && !directMove && totalBytes > 0)
            {
                progress?.Report(new PasteProgress(
                    false, 100, string.Format(Localization.T("FileProgressPercent"), 100)));
            }

            return new PasteResult(ok, failed, completed, firstError, cancelled);
        }

        /// <summary>
        /// 内核模式粘贴：文件复制、目录创建、剪贴的源删除全部通过驱动完成，
        /// 文件夹由用户态逐项下发，因此保持真实进度与停止能力。
        /// </summary>
        private static PasteResult PasteKernelCore(
            List<string> sources,
            string target,
            bool cut,
            bool directMove,
            IProgress<PasteProgress>? progress,
            CancellationToken token)
        {
            int ok = 0;
            int failed = 0;
            string? firstError = null;
            var completed = new List<string>();
            bool cancelled = false;

            long totalBytes = 0;
            long copiedBytes = 0;
            long lastReportTick = 0;

            progress?.Report(new PasteProgress(
                true, 0, Localization.T(cut ? "FileProgressKernelMoving" : "FileProgressKernelCopying")));

            foreach (string source in sources)
            {
                if (token.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                try
                {
                    totalBytes += Directory.Exists(source)
                        ? CountDirectoryBytes(source)
                        : new FileInfo(source).Length;
                }
                catch
                {
                }
            }

            if (cancelled)
            {
                return new PasteResult(0, 0, completed, null, true);
            }

            progress?.Report(new PasteProgress(
                totalBytes <= 0,
                0,
                string.Format(Localization.T("FileProgressPercent"), 0)));

            foreach (string source in sources)
            {
                if (token.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                try
                {
                    bool isDirectory = Directory.Exists(source);
                    if (!isDirectory && !File.Exists(source))
                    {
                        failed++;
                        firstError ??= Localization.T("FileSourceMissing");
                        continue;
                    }

                    if (isDirectory && IsSameOrSubPath(target, source))
                    {
                        failed++;
                        firstError ??= Localization.T("FilePasteSelf");
                        continue;
                    }

                    string name = Path.GetFileName(source.TrimEnd('\\'));
                    string destination = Path.Combine(target, name);

                    if (directMove)
                    {
                        if (File.Exists(destination) || Directory.Exists(destination))
                        {
                            failed++;
                            firstError ??= Localization.T("FileDestinationExists");
                            continue;
                        }
                    }
                    else
                    {
                        destination = GetUniqueDestination(destination, isDirectory);
                    }

                    int errors = isDirectory
                        ? KernelCopyDirectory(
                            source, destination, ref copiedBytes, totalBytes,
                            ref lastReportTick, progress, token, ref firstError)
                        : (KernelCopyFile(
                            source, destination, ref copiedBytes, totalBytes,
                            ref lastReportTick, progress, token, ref firstError) ? 0 : 1);

                    if (errors > 0)
                    {
                        failed++;
                        continue;
                    }

                    // 剪贴：复制成功后用驱动删除源（文件强制删除 + 自底向上删空目录）
                    if (cut && !KernelDeleteTree(source, isDirectory, token, ref firstError))
                    {
                        failed++;
                        continue;
                    }

                    ok++;
                    completed.Add(source);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    break;
                }
                catch (Exception ex)
                {
                    failed++;
                    firstError ??= ex.Message;
                    AppLog.Error($"内核粘贴失败：{source} → {target}", ex);
                }
            }

            if (!cancelled && totalBytes > 0)
            {
                progress?.Report(new PasteProgress(
                    false, 100, string.Format(Localization.T("FileProgressPercent"), 100)));
            }

            return new PasteResult(ok, failed, completed, firstError, cancelled);
        }

        private static int KernelCopyDirectory(
            string source,
            string destination,
            ref long copiedBytes,
            long totalBytes,
            ref long lastReportTick,
            IProgress<PasteProgress>? progress,
            CancellationToken token,
            ref string? firstError)
        {
            token.ThrowIfCancellationRequested();

            string? ntDestination = TryGetNtPath(destination);
            if (ntDestination is null)
            {
                firstError ??= Localization.T("FilePathResolveFailed");
                return 1;
            }

            if (DriverClient.KernelCreateDirectory(ntDestination, out int directoryStatus) !=
                DriverCallState.Success)
            {
                firstError ??= string.Format(
                    Localization.T("FileKernelDirFailed"), FormatKernelStatus(directoryStatus));
                return 1;
            }

            int errors = 0;

            foreach (string file in Directory.EnumerateFiles(source))
            {
                if (token.IsCancellationRequested)
                {
                    throw new OperationCanceledException(token);
                }

                if (!KernelCopyFile(
                        file,
                        Path.Combine(destination, Path.GetFileName(file)),
                        ref copiedBytes,
                        totalBytes,
                        ref lastReportTick,
                        progress,
                        token,
                        ref firstError))
                {
                    errors++;
                }
            }

            foreach (string directory in Directory.EnumerateDirectories(source))
            {
                if (token.IsCancellationRequested)
                {
                    throw new OperationCanceledException(token);
                }

                try
                {
                    errors += KernelCopyDirectory(
                        directory,
                        Path.Combine(destination, Path.GetFileName(directory)),
                        ref copiedBytes,
                        totalBytes,
                        ref lastReportTick,
                        progress,
                        token,
                        ref firstError);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    errors++;
                    firstError ??= ex.Message;
                }
            }

            return errors;
        }

        private static bool KernelCopyFile(
            string source,
            string destination,
            ref long copiedBytes,
            long totalBytes,
            ref long lastReportTick,
            IProgress<PasteProgress>? progress,
            CancellationToken token,
            ref string? firstError)
        {
            token.ThrowIfCancellationRequested();

            long size = 0;
            try
            {
                size = new FileInfo(source).Length;
            }
            catch
            {
            }

            string? ntSource = TryGetNtPath(source);
            string? ntDestination = TryGetNtPath(destination);
            if (ntSource is null || ntDestination is null)
            {
                firstError ??= Localization.T("FilePathResolveFailed");
                return false;
            }

            DriverCallState state = DriverClient.KernelCopyFile(
                ntSource, ntDestination, out int status);
            if (state != DriverCallState.Success)
            {
                firstError ??= string.Format(
                    Localization.T("FileKernelCopyFailed"), FormatKernelStatus(status));
                return false;
            }

            copiedBytes += size;
            ReportCopyProgress(copiedBytes, totalBytes, ref lastReportTick, progress);
            return true;
        }

        /// <summary>剪贴模式下删除源：文件走强制删除，目录自底向上删除。</summary>
        private static bool KernelDeleteTree(
            string source,
            bool isDirectory,
            CancellationToken token,
            ref string? firstError)
        {
            token.ThrowIfCancellationRequested();

            if (!isDirectory)
            {
                return KernelForceDeleteFile(source, ref firstError);
            }

            bool ok = true;

            foreach (string file in Directory.EnumerateFiles(source))
            {
                if (token.IsCancellationRequested)
                {
                    throw new OperationCanceledException(token);
                }

                if (!KernelForceDeleteFile(file, ref firstError))
                {
                    ok = false;
                }
            }

            foreach (string directory in Directory.EnumerateDirectories(source))
            {
                if (token.IsCancellationRequested)
                {
                    throw new OperationCanceledException(token);
                }

                if (!KernelDeleteTree(directory, true, token, ref firstError))
                {
                    ok = false;
                }
            }

            string? ntDirectory = TryGetNtPath(source);
            if (ntDirectory is null)
            {
                firstError ??= Localization.T("FilePathResolveFailed");
                return false;
            }

            if (DriverClient.KernelDeleteDirectory(ntDirectory, out int status) !=
                DriverCallState.Success)
            {
                firstError ??= string.Format(
                    Localization.T("FileKernelDeleteFailed"), FormatKernelStatus(status));
                return false;
            }

            return ok;
        }

        private static bool KernelForceDeleteFile(string path, ref string? firstError)
        {
            string? ntPath = TryGetNtPath(path);
            if (ntPath is null)
            {
                firstError ??= Localization.T("FilePathResolveFailed");
                return false;
            }

            if (DriverClient.ForceDeleteFile(ntPath, out _, out int status, out _, out _) !=
                DriverCallState.Success)
            {
                firstError ??= string.Format(
                    Localization.T("FileKernelDeleteFailed"), FormatKernelStatus(status));
                return false;
            }

            return true;
        }

        /// <summary>把内核 NTSTATUS 映射成常见 Win32 错误描述，未知状态显示十六进制。</summary>
        private static string FormatKernelStatus(int status)
        {
            int win32 = status switch
            {
                unchecked((int)0xC0000022) => 5,     // STATUS_ACCESS_DENIED
                unchecked((int)0xC0000034) => 2,     // STATUS_OBJECT_NAME_NOT_FOUND
                unchecked((int)0xC0000035) => 183,   // STATUS_OBJECT_NAME_COLLISION
                unchecked((int)0xC0000043) => 32,    // STATUS_SHARING_VIOLATION
                unchecked((int)0xC000007F) => 112,   // STATUS_DISK_FULL
                unchecked((int)0xC0000061) => 1314,  // STATUS_PRIVILEGE_NOT_HELD
                unchecked((int)0xC000000D) => 87,    // STATUS_INVALID_PARAMETER
                unchecked((int)0xC00000BB) => 50,    // STATUS_NOT_SUPPORTED
                unchecked((int)0xC0000103) => 1,     // STATUS_NOT_SAME_DEVICE
                _ => 0,
            };

            return win32 != 0
                ? Localization.FormatWin32Error(win32)
                : $"0x{status:X8}";
        }

        /// <summary>递归统计文件夹内所有文件的字节数（复制前的统计阶段）。</summary>
        private static long CountDirectoryBytes(string path)
        {
            long total = 0;

            try
            {
                foreach (string file in Directory.EnumerateFiles(path))
                {
                    try
                    {
                        total += new FileInfo(file).Length;
                    }
                    catch
                    {
                        // 单个文件无法读取时不计入总量
                    }
                }

                foreach (string directory in Directory.EnumerateDirectories(path))
                {
                    total += CountDirectoryBytes(directory);
                }
            }
            catch
            {
                // 无权限的子目录按 0 计入，复制阶段会照常报错
            }

            return total;
        }

        private static void CopyFileWithProgress(
            string source,
            string destination,
            ref long copiedBytes,
            long totalBytes,
            ref long lastReportTick,
            IProgress<PasteProgress>? progress,
            CancellationToken token)
        {
            const int bufferSize = 1024 * 1024;
            byte[] buffer = new byte[bufferSize];

            try
            {
                using (var input = new FileStream(
                    source,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize,
                    FileOptions.SequentialScan))
                using (var output = new FileStream(
                    destination,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize,
                    FileOptions.SequentialScan))
                {
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        output.Write(buffer, 0, read);
                        copiedBytes += read;
                        ReportCopyProgress(copiedBytes, totalBytes, ref lastReportTick, progress);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 中途停止：删掉写了一半的目标文件
                TryDeleteFile(destination);
                throw;
            }

            try
            {
                File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source));
            }
            catch
            {
                // 时间戳设置失败不影响复制结果
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // 清理失败不影响停止操作
            }
        }

        /// <summary>
        /// 递归复制文件夹：单个文件 / 子目录失败时继续复制其余内容，返回失败数量。
        /// 之前整棵树遇到第一个错误就放弃，导致「文件夹只复制了一部分」。
        /// </summary>
        private static int CopyDirectoryWithProgress(
            string source,
            string destination,
            ref long copiedBytes,
            long totalBytes,
            ref long lastReportTick,
            IProgress<PasteProgress>? progress,
            CancellationToken token,
            ref string? firstError)
        {
            int errors = 0;
            Directory.CreateDirectory(destination);

            foreach (string file in Directory.EnumerateFiles(source))
            {
                token.ThrowIfCancellationRequested();

                try
                {
                    CopyFileWithProgress(
                        file,
                        Path.Combine(destination, Path.GetFileName(file)),
                        ref copiedBytes,
                        totalBytes,
                        ref lastReportTick,
                        progress,
                        token);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    errors++;
                    firstError ??= ex.Message;
                    AppLog.Error($"复制文件失败：{file}", ex);
                }
            }

            foreach (string directory in Directory.EnumerateDirectories(source))
            {
                token.ThrowIfCancellationRequested();

                try
                {
                    errors += CopyDirectoryWithProgress(
                        directory,
                        Path.Combine(destination, Path.GetFileName(directory)),
                        ref copiedBytes,
                        totalBytes,
                        ref lastReportTick,
                        progress,
                        token,
                        ref firstError);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    errors++;
                    firstError ??= ex.Message;
                    AppLog.Error($"复制文件夹失败：{directory}", ex);
                }
            }

            try
            {
                File.SetLastWriteTimeUtc(destination, Directory.GetLastWriteTimeUtc(source));
            }
            catch
            {
            }

            return errors;
        }

        /// <summary>节流上报复制进度（约 80ms 一次，完成时必定上报）。</summary>
        private static void ReportCopyProgress(
            long copiedBytes,
            long totalBytes,
            ref long lastReportTick,
            IProgress<PasteProgress>? progress)
        {
            if (progress is null || totalBytes <= 0)
            {
                return;
            }

            long now = Environment.TickCount64;
            double percent = Math.Min(100, copiedBytes * 100.0 / totalBytes);

            if (percent >= 100 || now - lastReportTick >= 80)
            {
                lastReportTick = now;
                progress.Report(new PasteProgress(
                    false,
                    percent,
                    string.Format(Localization.T("FileProgressPercent"), percent)));
            }
        }

        private static void MoveDirectory(string source, string destination)
        {
            try
            {
                Directory.Move(source, destination);
            }
            catch (IOException)
            {
                // 跨卷移动：先完整复制，再删除源目录；复制有失败时保留源目录
                string? firstError = null;
                int errors = CopyDirectory(source, destination, ref firstError);
                if (errors > 0)
                {
                    throw new IOException(firstError ?? "复制文件夹失败");
                }

                Directory.Delete(source, recursive: true);
            }
        }

        /// <summary>递归复制文件夹（移动的跨卷回退）：单文件失败继续，返回失败数量。</summary>
        private static int CopyDirectory(string source, string destination, ref string? firstError)
        {
            int errors = 0;
            Directory.CreateDirectory(destination);

            foreach (string file in Directory.EnumerateFiles(source))
            {
                try
                {
                    File.Copy(
                        file,
                        Path.Combine(destination, Path.GetFileName(file)),
                        overwrite: false);
                }
                catch (Exception ex)
                {
                    errors++;
                    firstError ??= ex.Message;
                }
            }

            foreach (string directory in Directory.EnumerateDirectories(source))
            {
                try
                {
                    errors += CopyDirectory(
                        directory,
                        Path.Combine(destination, Path.GetFileName(directory)),
                        ref firstError);
                }
                catch (Exception ex)
                {
                    errors++;
                    firstError ??= ex.Message;
                }
            }

            return errors;
        }

        private static string GetUniqueDestination(string path, bool isDirectory)
        {
            if (!File.Exists(path) && !Directory.Exists(path))
            {
                return path;
            }

            string? directory = Path.GetDirectoryName(path);
            string name = Path.GetFileName(path);
            string extension = isDirectory ? string.Empty : Path.GetExtension(name);
            string stem = isDirectory ? name : Path.GetFileNameWithoutExtension(name);

            for (int index = 2; index < 1000; index++)
            {
                string candidate = Path.Combine(directory ?? string.Empty, $"{stem} ({index}){extension}");
                if (!File.Exists(candidate) && !Directory.Exists(candidate))
                {
                    return candidate;
                }
            }

            throw new IOException("无法生成不重名的目标路径");
        }

        private static bool IsSameOrSubPath(string path, string parent)
        {
            string candidate = Path.GetFullPath(path).TrimEnd('\\');
            string root = Path.GetFullPath(parent).TrimEnd('\\');

            return candidate.Equals(root, StringComparison.OrdinalIgnoreCase)
                || candidate.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
        }

        private void CutModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            _cutStrategy = Math.Max(0, CutModeCombo.SelectedIndex);
        }

        // ------------------------------------------------------------------
        // 删除（移入回收站）
        // ------------------------------------------------------------------

        private async void DeleteButton_Click(object sender, RoutedEventArgs e)
        {
            // 按住 Ctrl 点击删除：与 Ctrl+Delete 相同，由内核驱动强制删除
            await DeleteSelectedAsync(useDriver: IsKeyDown(VirtualKey.Control));
        }

        private async Task DeleteSelectedAsync(bool useDriver)
        {
            if (_busy)
            {
                return;
            }

            List<FileRecord> selected = FileTable.SelectedItems.OfType<FileRecord>().ToList();
            if (selected.Count == 0)
            {
                return;
            }

            // 数据流视图：直接删除选中的数据流（用户态）
            if (IsAdsView)
            {
                await DeleteAdsStreamsAsync(selected);
                return;
            }

            if (IsArchiveView)
            {
                ToastService.Show(Localization.T("FileSpecialViewUnsupported"));
                return;
            }

            if (useDriver)
            {
                await ForceDeleteSelectedAsync(selected);
                return;
            }

            // 普通删除确认：可勾选「下次不再询问」，勾选后以后直接删除
            if (!AppSettings.FileDeleteConfirmDisabled)
            {
                var dontAsk = new CheckBox { Content = Localization.T("FileDeleteDontAskAgain") };
                var panel = new StackPanel { Spacing = 12 };
                panel.Children.Add(new TextBlock
                {
                    Text = string.Format(Localization.T("FileDeleteConfirm"), selected.Count),
                    TextWrapping = TextWrapping.Wrap,
                });
                panel.Children.Add(dontAsk);

                var confirm = new ContentDialog
                {
                    RequestedTheme = AppSettings.Theme,
                    XamlRoot = XamlRoot,
                    Title = Localization.T("FileDeleteTitle"),
                    Content = panel,
                    PrimaryButtonText = Localization.T("FileDeletePrimary"),
                    CloseButtonText = Localization.T("WindowCancel"),
                    DefaultButton = ContentDialogButton.Primary,
                };

                if (await confirm.ShowAsync() != ContentDialogResult.Primary)
                {
                    return;
                }

                if (dontAsk.IsChecked == true)
                {
                    AppSettings.FileDeleteConfirmDisabled = true;
                    AppSettings.Save();
                }
            }

            // 删除：右下角显示不确定进度（左右移动的进度条），可随时停止
            ToastService.ShowProgress(
                Localization.T("FileProgressDeleting"),
                indeterminate: true,
                onStop: CancelCurrentOperation);

            List<string> paths = selected.Select(record => record.FullPath).ToList();
            CancellationToken token = BeginOperation();
            (int Ok, int Failed, int Error, bool Cancelled) result;

            try
            {
                result = await Task.Run(() => DeleteCore(paths, token), token);
            }
            catch (OperationCanceledException)
            {
                result = (0, 0, 0, true);
            }
            finally
            {
                EndOperation();
            }

            if (result.Cancelled)
            {
                await NavigateAsync(_currentPath, addHistory: false);
                ToastService.Show(string.Format(Localization.T("FileStoppedWithCount"), result.Ok));
                return;
            }

            // 统一策略：普通删除有失败项时询问是否改用内核模式，不自动升级。
            // 只重试仍然存在且是文件的项；文件夹的内核强制删除暂不支持。
            List<FileRecord> failedFiles = selected
                .Where(record => !record.IsDirectory
                    && File.Exists(record.FullPath))
                .ToList();
            if (result.Failed > 0 && failedFiles.Count > 0
                && await ConfirmKernelRetryAsync(
                    Localization.T("FileOperationDelete"), result.Failed))
            {
                if (await EnsureKernelRetryReadyAsync())
                {
                    await ForceDeleteSelectedAsync(failedFiles, initialConfirmed: true);
                    return;
                }

                AppLog.Operation("删除：普通模式失败，内核模式不可用");
            }

            if (result.Failed == 0)
            {
                AppLog.Operation($"删除文件：{result.Ok} 项（普通 API）");
                ToastService.Show(string.Format(Localization.T("FileDeleteDone"), result.Ok));
            }
            else if (result.Ok == 0)
            {
                AppLog.Error(
                    $"删除文件失败：{result.Failed} 项，错误码 {result.Error}（普通 API）");
                ToastService.Show(string.Format(
                    Localization.T("FileDeleteFailed"),
                    result.Error != 0 ? Localization.FormatWin32Error(result.Error) : Localization.T("FileDeleteProtectedHint")));
            }
            else
            {
                AppLog.Operation(
                    $"删除文件：成功 {result.Ok}，失败 {result.Failed}（普通 API）");
                ToastService.Show(string.Format(
                    Localization.T("FileDeletePartial"), result.Ok, result.Failed));
            }

            await NavigateAsync(_currentPath, addHistory: false);
        }

        /// <summary>删除选中的数据流（仅用户态，不进回收站）。</summary>
        private async Task DeleteAdsStreamsAsync(List<FileRecord> selected)
        {
            ContentDialog confirm = CreateDialog(
                Localization.T("FileAdsDeleteTitle"),
                string.Format(Localization.T("FileAdsDeleteConfirm"), selected.Count),
                Localization.T("FileDeletePrimary"),
                Localization.T("WindowCancel"));

            if (await confirm.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            ToastService.ShowProgress(
                Localization.T("FileProgressDeleting"),
                indeterminate: true,
                onStop: CancelCurrentOperation);

            List<string> paths = selected.Select(record => record.FullPath).ToList();
            CancellationToken token = BeginOperation();
            (int Ok, int Failed, bool Cancelled) result;

            try
            {
                result = await Task.Run(() => DeleteAdsCore(paths, token), token);
            }
            catch (OperationCanceledException)
            {
                result = (0, 0, true);
            }
            finally
            {
                EndOperation();
            }

            await NavigateAsync(DisplayPath, addHistory: false);

            if (result.Cancelled)
            {
                ToastService.Show(string.Format(Localization.T("FileStoppedWithCount"), result.Ok));
            }
            else if (result.Failed == 0)
            {
                AppLog.Operation($"删除数据流：{result.Ok} 项");
                ToastService.Show(string.Format(Localization.T("FileDeleteDone"), result.Ok));
            }
            else if (result.Ok == 0)
            {
                ToastService.Show(string.Format(
                    Localization.T("FileDeleteFailed"),
                    Localization.T("FileAdsDeleteFailedHint")));
            }
            else
            {
                ToastService.Show(string.Format(
                    Localization.T("FileDeletePartial"), result.Ok, result.Failed));
            }
        }

        private static (int Ok, int Failed, bool Cancelled) DeleteAdsCore(
            List<string> paths, CancellationToken token)
        {
            int ok = 0;
            int failed = 0;

            foreach (string path in paths)
            {
                if (token.IsCancellationRequested)
                {
                    return (ok, failed, true);
                }

                try
                {
                    File.Delete(path);
                    ok++;
                }
                catch
                {
                    failed++;
                }
            }

            return (ok, failed, false);
        }

        /// <summary>逐项移入回收站（每项之间可停止）；返回成功 / 失败 / 取消状态。</summary>
        private static (int Ok, int Failed, int Error, bool Cancelled) DeleteCore(
            List<string> paths, CancellationToken token)
        {
            int ok = 0;
            int failed = 0;
            int error = 0;

            foreach (string path in paths)
            {
                if (token.IsCancellationRequested)
                {
                    return (ok, failed, error, true);
                }

                var operation = new SHFILEOPSTRUCTW
                {
                    wFunc = FoxDelete,
                    pFrom = path + "\0\0",
                    fFlags = FofAllowUndo | FofNoConfirmation | FofSilent | FofNoErrorUi,
                };

                int result = SHFileOperationW(ref operation);

                // 受保护 / 权限不足的项目会保留在原处，按是否还存在统计结果
                if (File.Exists(path) || Directory.Exists(path))
                {
                    failed++;
                    if (error == 0)
                    {
                        error = result;
                    }
                }
                else
                {
                    ok++;
                }
            }

            return (ok, failed, error, false);
        }

        // ------------------------------------------------------------------
        // 强制删除（Ctrl+Delete）：由 R3 程序通过内核驱动完成
        // ------------------------------------------------------------------

        private async Task ForceDeleteSelectedAsync(
            List<FileRecord> selected, bool initialConfirmed = false)
        {
            List<FileRecord> files = selected.Where(record => !record.IsDirectory).ToList();
            int skippedFolders = selected.Count - files.Count;

            if (files.Count == 0)
            {
                ToastService.Show(Localization.T("FileForceDeleteOnlyFiles"));
                return;
            }

            // 保护优先：驱动级删除前先找出这些文件对应的保护项
            // （文件本身，或包含它的受保护文件夹），确认后取消保护再删除。
            var protectingPaths = new List<string>();
            int protectedFiles = 0;
            foreach (FileRecord file in files)
            {
                string? protecting = FileFilterService.FindProtectingPath(file.FullPath);
                if (protecting is null)
                {
                    continue;
                }

                protectedFiles++;
                if (!protectingPaths.Contains(protecting, StringComparer.OrdinalIgnoreCase))
                {
                    protectingPaths.Add(protecting);
                }
            }

            ContentDialog? confirm = null;
            if (protectingPaths.Count > 0)
            {
                string list = string.Join(
                    Environment.NewLine,
                    protectingPaths.Take(8).Select(path => "• " + path));
                if (protectingPaths.Count > 8)
                {
                    list += Environment.NewLine + "…";
                }

                confirm = CreateDialog(
                    Localization.T("FileForceDeleteProtectedTitle"),
                    string.Format(
                        Localization.T("FileForceDeleteProtectedConfirm"), protectedFiles, list),
                    Localization.T("FileForceDeleteProtectedPrimary"),
                    Localization.T("WindowCancel"));
            }
            else if (!initialConfirmed)
            {
                confirm = CreateDialog(
                    Localization.T("FileForceDeleteTitle"),
                    string.Format(Localization.T("FileForceDeleteConfirm"), files.Count),
                    Localization.T("FileForceDeletePrimary"),
                    Localization.T("WindowCancel"));
            }

            // 受保护项目仍需单独确认取消保护；普通项目在统一重试询问中已确认
            if (confirm is not null
                && await confirm.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            foreach (string protecting in protectingPaths)
            {
                if (!FileFilterService.UnprotectPath(
                        protecting, out _, out string unprotectError))
                {
                    ToastService.Show(string.Format(
                        Localization.T("DriverProtectInfoRemoveFailed"), unprotectError));
                    return;
                }

                AppLog.Operation($"强制删除前取消保护：{protecting}");
            }

            // 复用进程页的内核前置检查：系统版本 + 驱动状态，未加载时询问是否加载
            if (!await ProcessExplorerView.EnsureKernelReadyAsync(XamlRoot))
            {
                // 统一重试路径下不再回到普通删除，避免递归询问
                if (initialConfirmed)
                {
                    ToastService.Show(Localization.T("FileKernelUnavailable"));
                    return;
                }

                // 驱动不可用时不能吞掉 Ctrl+Delete：改为普通删除（回收站），避免完全无反应
                ToastService.Show(Localization.T("FileKernelFallbackDelete"));
                await DeleteSelectedAsync(useDriver: false);
                return;
            }

            ToastService.ShowProgress(
                Localization.T("FileProgressDeleting"),
                indeterminate: true,
                onStop: CancelCurrentOperation);

            CancellationToken token = BeginOperation();
            (int Ok, int Failed, int Status, bool Cancelled) result;

            try
            {
                result = await Task.Run(() =>
                {
                    int success = 0;
                    int failure = 0;
                    int status = 0;

                    foreach (FileRecord file in files)
                    {
                        if (token.IsCancellationRequested)
                        {
                            return (success, failure, status, true);
                        }

                        string? ntPath = TryGetNtPath(file.FullPath);
                        if (ntPath is null)
                        {
                            failure++;
                            status = 87; // ERROR_INVALID_PARAMETER
                            continue;
                        }

                        DriverCallState callState = DriverClient.ForceDeleteFile(
                            ntPath, out _, out int ioStatus, out _, out _);
                        if (callState == DriverCallState.Success)
                        {
                            success++;
                        }
                        else
                        {
                            failure++;
                            status = ioStatus;
                        }
                    }

                    return (success, failure, status, false);
                }, token);
            }
            catch (OperationCanceledException)
            {
                result = (0, 0, 0, true);
            }
            finally
            {
                EndOperation();
            }

            AppLog.Operation(
                $"强制删除文件：成功 {result.Ok}，失败 {result.Failed}，" +
                $"跳过文件夹 {skippedFolders}（内核 API）");

            if (result.Cancelled)
            {
                await NavigateAsync(_currentPath, addHistory: false);
                ToastService.Show(string.Format(Localization.T("FileStoppedWithCount"), result.Ok));
                return;
            }

            if (result.Failed == 0)
            {
                ToastService.Show(skippedFolders > 0
                    ? string.Format(Localization.T("FileForceDeleteDoneSkipped"), result.Ok, skippedFolders)
                    : string.Format(Localization.T("FileForceDeleteDone"), result.Ok));
            }
            else if (result.Ok == 0)
            {
                ToastService.Show(string.Format(
                    Localization.T("FileForceDeleteFailed"), result.Status));
            }
            else
            {
                ToastService.Show(string.Format(
                    Localization.T("FileForceDeletePartial"), result.Ok, result.Failed, result.Status));
            }

            await NavigateAsync(_currentPath, addHistory: false);
        }

        // ------------------------------------------------------------------
        // 解除文件占用
        // ------------------------------------------------------------------

        /// <summary>查找并关闭占用所选项目的所有用户态句柄（系统句柄只统计、不关闭）。</summary>
        private async Task UnlockSelectedAsync()
        {
            if (IsSpecialView)
            {
                return;
            }

            List<FileRecord> selected = FileTable.SelectedItems.OfType<FileRecord>().ToList();
            if (selected.Count == 0)
            {
                return;
            }

            ContentDialog dialog = CreateDialog(
                Localization.T("FileUnlockTitle"),
                string.Format(Localization.T("FileUnlockConfirm"), selected.Count),
                Localization.T("FileUnlockPrimary"),
                Localization.T("WindowCancel"));

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            if (!await ProcessExplorerView.EnsureKernelReadyAsync(XamlRoot))
            {
                return;
            }

            ToastService.ShowProgress(
                Localization.T("FileUnlockProgress"), indeterminate: true);

            int total = 0;
            int closed = 0;
            int skipped = 0;
            int failed = 0;
            int lastStatus = 0;

            foreach (FileRecord record in selected)
            {
                string? ntPath = TryGetNtPath(record.FullPath);
                if (ntPath is null)
                {
                    failed++;
                    lastStatus = 87; // ERROR_INVALID_PARAMETER
                    continue;
                }

                (DriverCallState state, int totalHandles, int closedHandles,
                    int skippedHandles, int status) = await Task.Run(() =>
                {
                    DriverCallState callState = DriverClient.UnlockFile(
                        ntPath,
                        out int handles,
                        out int closedCount,
                        out int skippedCount,
                        out int result);
                    return (callState, handles, closedCount, skippedCount, result);
                });

                if (state == DriverCallState.Success)
                {
                    total += totalHandles;
                    closed += closedHandles;
                    skipped += skippedHandles;
                }
                else
                {
                    failed++;
                    lastStatus = status;
                }
            }

            AppLog.Operation(
                $"解除文件占用：项目 {selected.Count}，匹配 {total}，关闭 {closed}，" +
                $"系统跳过 {skipped}，失败 {failed}");

            if (failed == 0 && closed == 0 && skipped == 0)
            {
                ToastService.Show(Localization.T("FileUnlockNone"));
            }
            else if (failed == 0)
            {
                ToastService.Show(skipped > 0
                    ? string.Format(Localization.T("FileUnlockDoneSkipped"), closed, skipped)
                    : string.Format(Localization.T("FileUnlockDone"), closed));
            }
            else if (closed == 0 && skipped == 0)
            {
                ToastService.Show(string.Format(
                    Localization.T("FileUnlockFailed"), failed, FormatKernelStatus(lastStatus)));
            }
            else
            {
                ToastService.Show(string.Format(
                    Localization.T("FileUnlockPartial"),
                    closed,
                    failed,
                    FormatKernelStatus(lastStatus)));
            }
        }

        /// <summary>把 DOS 路径转换成文件对象中的 NT 路径（\Device\HarddiskVolumeX\...）。</summary>
        private static string? TryGetNtPath(string fullPath)
        {
            string root = Path.GetPathRoot(fullPath) ?? string.Empty;
            if (root.Length < 2 || root[1] != ':')
            {
                return null;
            }

            var device = new StringBuilder(1024);
            if (QueryDosDeviceW(root.Substring(0, 2), device, device.Capacity) == 0)
            {
                return null;
            }

            return device + fullPath.Substring(2);
        }

        // ------------------------------------------------------------------
        // 文件保护（微过滤器）
        // ------------------------------------------------------------------

        private async void ProtectFilter_Click(object sender, RoutedEventArgs e) =>
            await ProtectSelectedAsync(FileFilterService.ProtectMode.Filter);

        private async void ProtectOccupy_Click(object sender, RoutedEventArgs e) =>
            await ProtectSelectedAsync(FileFilterService.ProtectMode.Occupy);

        /// <summary>保护操作实际作用的路径：数据流视图统一指向宿主文件。</summary>
        private string GetProtectionPath(FileRecord record) =>
            IsAdsView && _adsHostFile is not null ? _adsHostFile : record.FullPath;

        private async Task ProtectSelectedAsync(FileFilterService.ProtectMode mode)
        {
            if (IsArchiveView)
            {
                ToastService.Show(Localization.T("FileSpecialViewUnsupported"));
                return;
            }

            List<FileRecord> selected = FileTable.SelectedItems.OfType<FileRecord>().ToList();
            if (selected.Count == 0)
            {
                return;
            }

            if (!await EnsureFilterLoadedAsync())
            {
                return;
            }

            // 两种方式都先询问要拦截哪些操作（默认允许读取）
            (bool confirmed, FileFilterService.ProtectPermissions permissions) =
                await AskProtectPermissionsAsync(mode);
            if (!confirmed)
            {
                return;
            }

            // 数据流视图：保护宿主文件（过滤器按文件路径生效）
            List<string> paths = selected
                .Select(GetProtectionPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            (int ok, int failed, string? firstError) = await Task.Run(() =>
            {
                int success = 0;
                int failure = 0;
                string? error = null;
                foreach (string path in paths)
                {
                    if (FileFilterService.ProtectPath(path, mode, permissions, out _, out string message))
                    {
                        success++;
                    }
                    else
                    {
                        failure++;
                        error ??= message;
                    }
                }

                return (success, failure, error);
            });

            AppLog.Operation(
                $"文件保护（{(mode == FileFilterService.ProtectMode.Occupy ? "内核霸占" : "过滤器")}）：成功 {ok}，失败 {failed}");
            FileTable.RebuildRows();

            if (failed == 0)
            {
                ToastService.Show(string.Format(
                    Localization.T(mode == FileFilterService.ProtectMode.Occupy
                        ? "FileOccupyDone"
                        : "FileProtectDone"),
                    ok));
            }
            else
            {
                ToastService.Show(string.Format(
                    Localization.T("FileProtectPartial"),
                    ok,
                    failed,
                    firstError ?? Localization.T("FileUnknownError")));
            }
        }

        /// <summary>
        /// 询问要拦截哪些操作：
        /// 过滤器 = 禁止读 / 禁止写 / 禁止删除 / 禁止重命名（默认只关掉「禁止读」）；
        /// 内核霸占 = 禁止读 / 禁止写 / 禁止删除&amp;禁止重命名。
        /// </summary>
        private async Task<(bool Confirmed, FileFilterService.ProtectPermissions Permissions)>
            AskProtectPermissionsAsync(FileFilterService.ProtectMode mode)
        {
            bool occupy = mode == FileFilterService.ProtectMode.Occupy;

            var readBox = new CheckBox
            {
                Content = Localization.T("FileProtectPermRead"),
                IsChecked = false,
            };
            var writeBox = new CheckBox
            {
                Content = Localization.T("FileProtectPermWrite"),
                IsChecked = true,
            };
            var deleteBox = new CheckBox
            {
                Content = Localization.T(occupy
                    ? "FileProtectPermDeleteRename"
                    : "FileProtectPermDelete"),
                IsChecked = true,
            };

            // 霸占只能按共享模式整体控制，删除与重命名合并为一个选项
            CheckBox? renameBox = occupy
                ? null
                : new CheckBox
                {
                    Content = Localization.T("FileProtectPermRename"),
                    IsChecked = true,
                };

            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock
            {
                Text = Localization.T(occupy ? "FileProtectOccupyHint" : "FileProtectFilterHint"),
                TextWrapping = TextWrapping.Wrap,
            });
            panel.Children.Add(readBox);
            panel.Children.Add(writeBox);
            panel.Children.Add(deleteBox);
            if (renameBox is not null)
            {
                panel.Children.Add(renameBox);
            }

            var dialog = new ContentDialog
            {
                RequestedTheme = AppSettings.Theme,
                XamlRoot = XamlRoot,
                Title = Localization.T(occupy ? "FileProtectOccupyTitle" : "FileProtectFilterTitle"),
                Content = new ScrollViewer { Content = panel, MaxHeight = 420 },
                PrimaryButtonText = Localization.T("FileProtectApply"),
                CloseButtonText = Localization.T("WindowCancel"),
                DefaultButton = ContentDialogButton.Primary,
            };

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return (false, FileFilterService.ProtectPermissions.None);
            }

            bool rename = renameBox is null
                ? deleteBox.IsChecked == true
                : renameBox.IsChecked == true;

            FileFilterService.ProtectPermissions permissions = FileFilterService.ProtectPermissions.None;
            if (readBox.IsChecked == true)
            {
                permissions |= FileFilterService.ProtectPermissions.Read;
            }

            if (writeBox.IsChecked == true)
            {
                permissions |= FileFilterService.ProtectPermissions.Write;
            }

            if (deleteBox.IsChecked == true)
            {
                permissions |= FileFilterService.ProtectPermissions.Delete;
            }

            if (rename)
            {
                permissions |= FileFilterService.ProtectPermissions.Rename;
            }

            if (permissions == FileFilterService.ProtectPermissions.None)
            {
                await ShowMessageAsync(
                    Localization.T("FileProtectFilterTitle"),
                    Localization.T("FileProtectNeedPermission"));
                return (false, FileFilterService.ProtectPermissions.None);
            }

            return (true, permissions);
        }

        private async void UnprotectSelected_Click(object sender, RoutedEventArgs e) => await UnprotectSelectedAsync();

        private async Task UnprotectSelectedAsync()
        {
            if (IsArchiveView)
            {
                ToastService.Show(Localization.T("FileSpecialViewUnsupported"));
                return;
            }

            List<FileRecord> selected = FileTable.SelectedItems.OfType<FileRecord>().ToList();
            if (selected.Count == 0)
            {
                return;
            }

            List<string> paths = selected
                .Select(GetProtectionPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            (int ok, int failed, bool parentProtected) = await Task.Run(() =>
            {
                int success = 0;
                int failure = 0;
                bool parentOnly = false;

                foreach (string path in paths)
                {
                    if (FileFilterService.IsExactProtectedPath(path))
                    {
                        if (FileFilterService.UnprotectPath(path, out _, out _))
                        {
                            success++;
                        }
                        else
                        {
                            failure++;
                        }
                    }
                    else if (FileFilterService.IsPathProtected(path))
                    {
                        // 受父文件夹保护：需要先取消父文件夹，不能单独取消子项
                        parentOnly = true;
                        failure++;
                    }
                }

                return (success, failure, parentOnly);
            });

            AppLog.Operation($"取消文件保护：成功 {ok}，失败 {failed}");
            FileTable.RebuildRows();

            if (failed == 0)
            {
                ToastService.Show(string.Format(Localization.T("FileProtectRemoved"), ok));
            }
            else if (ok == 0 && parentProtected)
            {
                ToastService.Show(Localization.T("FileUnprotectParentHint"));
            }
            else
            {
                ToastService.Show(string.Format(Localization.T("FileProtectRemovePartial"), ok, failed));
            }
        }

        private async void ClearProtection_Click(object sender, RoutedEventArgs e)
        {
            ContentDialog confirm = CreateDialog(
                Localization.T("FileProtectClearTitle"),
                Localization.T("FileProtectClearConfirm"),
                Localization.T("FileProtectClearPrimary"),
                Localization.T("WindowCancel"));

            if (await confirm.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            await Task.Run(FileFilterService.ClearProtection);
            AppLog.Operation("文件保护：已清除全部保护路径");
            FileTable.RebuildRows();
            ToastService.Show(Localization.T("FileProtectCleared"));
        }

        /// <summary>确保微过滤器已加载；未加载时先征得用户同意。</summary>
        private async Task<bool> EnsureFilterLoadedAsync()
        {
            if (FileFilterService.IsRunning())
            {
                _filterRunning = true;
                return true;
            }

            ContentDialog confirm = CreateDialog(
                Localization.T("FileProtectLoadTitle"),
                Localization.T("FileProtectLoadMessage"),
                Localization.T("FileProtectLoadPrimary"),
                Localization.T("WindowCancel"));

            if (await confirm.ShowAsync() != ContentDialogResult.Primary)
            {
                return false;
            }

            (FileFilterService.LoadState state, int errorCode, string errorMessage) = await Task.Run(() =>
            {
                FileFilterService.LoadState result =
                    FileFilterService.EnsureLoaded(out int code, out string message);
                return (result, code, message);
            });

            switch (state)
            {
                case FileFilterService.LoadState.Success:
                    _filterRunning = true;
                    AppLog.Operation("文件保护：微过滤器已在主驱动 WindowsPowerToolsDriver 中启用");
                    ToastService.Show(Localization.T("FileProtectLoaded"));
                    return true;

                case FileFilterService.LoadState.AlreadyRunning:
                    _filterRunning = true;
                    return true;

                case FileFilterService.LoadState.DriverOutdated:
                    await ShowMessageAsync(
                        Localization.T("FileProtectLoadTitle"),
                        Localization.T("FileProtectDriverOutdated"));
                    return false;

                case FileFilterService.LoadState.Unsupported:
                    await ShowMessageAsync(
                        Localization.T("FileProtectLoadTitle"),
                        Localization.T("KernelRequiresWindows10"));
                    return false;

                case FileFilterService.LoadState.NotBuilt:
                    await ShowMessageAsync(
                        Localization.T("FileProtectLoadTitle"),
                        string.Format(
                            Localization.T("FileProtectMissing"),
                            FileFilterService.ExpectedDriverPath));
                    return false;

                default:
                {
                    AppLog.Error($"文件保护驱动加载失败：Win32 {errorCode} {errorMessage}");
                    string message = string.Format(
                        Localization.T("FileProtectLoadFailed"),
                        Localization.FormatWin32Error(errorCode));
                    if (errorCode == 577)
                    {
                        message += "\n\n" + Localization.T("DriverLoadUnsignedHint");
                    }

                    await ShowMessageAsync(Localization.T("FileProtectLoadTitle"), message);
                    return false;
                }
            }
        }

        private async Task ShowMessageAsync(string title, string message)
        {
            try
            {
                ContentDialog dialog = CreateDialog(
                    title, message, string.Empty, Localization.T("Close"));
                await dialog.ShowAsync();
            }
            catch (Exception ex)
            {
                AppLog.Error("显示提示对话框失败", ex);
            }
        }

        private ContentDialog CreateDialog(string title, string content, string primary, string close)
        {
            return new ContentDialog
            {
                RequestedTheme = AppSettings.Theme,
                XamlRoot = XamlRoot,
                Title = title,
                Content = new TextBlock { Text = content, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = primary,
                CloseButtonText = close,
                DefaultButton = primary.Length > 0 ? ContentDialogButton.Primary : ContentDialogButton.Close,
            };
        }

        /// <summary>
        /// 统一询问：普通模式失败后是否改用内核模式。
        /// 用户取消时返回 false，由调用方保留普通模式的失败结果。
        /// </summary>
        private async Task<bool> ConfirmKernelRetryAsync(string operation, int failedCount)
        {
            ContentDialog dialog = CreateDialog(
                Localization.T("FileKernelRetryTitle"),
                string.Format(
                    Localization.T("FileKernelRetryMessage"), operation, failedCount),
                Localization.T("FileKernelRetryPrimary"),
                Localization.T("WindowCancel"));

            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }

        /// <summary>内核模式重试前确认驱动可用；未加载时走统一的加载确认流程。</summary>
        private async Task<bool> EnsureKernelRetryReadyAsync()
        {
            return DriverClient.IsDriverRunning()
                || await ProcessExplorerView.EnsureKernelReadyAsync(XamlRoot);
        }

        // ------------------------------------------------------------------
        // Win32：回收站删除
        // ------------------------------------------------------------------

        private const uint FoxDelete = 0x0003;
        private const ushort FofSilent = 0x0004;
        private const ushort FofNoConfirmation = 0x0010;
        private const ushort FofAllowUndo = 0x0040;
        private const ushort FofNoErrorUi = 0x0400;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEOPSTRUCTW
        {
            public nint hwnd;
            public uint wFunc;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string pFrom;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string? pTo;
            public ushort fFlags;
            [MarshalAs(UnmanagedType.Bool)]
            public bool fAnyOperationsAborted;
            public nint hNameMappings;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string? lpszProgressTitle;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW fileOperation);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint QueryDosDeviceW(
            string deviceName, StringBuilder targetPath, int maxLength);
    }
}
