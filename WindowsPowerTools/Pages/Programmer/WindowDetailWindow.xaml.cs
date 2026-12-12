﻿﻿using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using WindowsPowerTools.Services;
using WindowsPowerTools.Services.Programmer;

namespace WindowsPowerTools.Pages.Programmer
{
    /// <summary>
    /// 单个窗口的详情子窗口：展示句柄、父子窗口、进程/线程、标题、类名、样式、
    /// 位置大小、Z 序与状态。窗口操作在列表右键菜单中，本窗口失去焦点时自动关闭。
    /// </summary>
    public sealed partial class WindowDetailWindow : Window
    {
        private readonly nint _handle;

        private bool _hasBeenActive;

        private DateTime _activatedAt;

        public WindowDetailWindow(nint handle, PointInt32? position)
        {
            InitializeComponent();

            _handle = handle;

            ApplyLanguage();
            ConfigureWindow(position);
            Refresh();

            // 子窗口失去焦点后自动关闭（仍可通过双击列表打开）
            Activated += OnActivated;
        }

        private void OnActivated(object sender, WindowActivatedEventArgs args)
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated)
            {
                _hasBeenActive = true;
                _activatedAt = DateTime.UtcNow;
                return;
            }

            // 打开瞬间焦点可能被主窗口抢回：从未激活过或刚激活就失焦时不关闭
            if (!_hasBeenActive || (DateTime.UtcNow - _activatedAt).TotalMilliseconds < 400)
            {
                return;
            }

            try
            {
                Close();
            }
            catch
            {
                // 窗口已关闭时忽略
            }
        }

        /// <summary>按当前语言刷新静态文案与状态标签。</summary>
        private void ApplyLanguage()
        {
            string handleText = $"0x{_handle.ToInt64():X8}";
            Title = $"{Localization.T("WindowDetailTitle")} {handleText}";
            HeaderText.Text = $"{Localization.T("WindowDetailTitle")}  ·  {handleText}";

            StatusVisibleLabel.Text = Localization.T("WindowStatusVisible");
            StatusMinimizedLabel.Text = Localization.T("WindowStatusMinimized");
            StatusMaximizedLabel.Text = Localization.T("WindowStatusMaximized");
            StatusEnabledLabel.Text = Localization.T("WindowStatusEnabled");
            StatusZBandLabel.Text = Localization.T("WindowColumnZBand");
        }

        /// <summary>重新读取目标窗口信息；窗口已关闭时只保留提示。</summary>
        private async void Refresh()
        {
            if (!WindowInfoService.IsWindow(_handle))
            {
                SubtitleText.Text = Localization.T("WindowTargetClosed");
                FieldsGrid.Children.Clear();
                FieldsGrid.RowDefinitions.Clear();
                SetStatus(null);
                return;
            }

            WindowDetails details = await WindowQueryService.GetDetailsAsync(_handle);
            SubtitleText.Text = BuildSubtitle(details);
            RebuildFields(details);
            SetStatus(details);
        }

        private static string BuildSubtitle(WindowDetails details)
        {
            string process = details.ProcessName.Length == 0
                ? $"PID {details.ProcessId}"
                : $"{details.ProcessName} ({details.ProcessId})";

            string className = details.ClassName.Length == 0
                ? Localization.T("WindowNone")
                : details.ClassName;

            return $"0x{details.Handle.ToInt64():X8}  ·  {process}  ·  {className}";
        }

        /// <summary>按字段顺序生成两列卡片，每张卡片单行显示「提示：内容 复制」。</summary>
        private void RebuildFields(WindowDetails details)
        {
            var fields = new List<(string Label, string Value)>();

            fields.Add((Localization.T("WindowFieldHandle"), $"0x{details.Handle.ToInt64():X8}"));

            if (details.Parent != 0)
            {
                fields.Add((Localization.T("WindowFieldParent"), DescribeWindow(details.Parent)));
            }

            if (details.Children.Count > 0)
            {
                fields.Add((Localization.T("WindowFieldChildren"),
                    string.Join("   ", details.Children.Select(DescribeWindow))));
            }

            string process = details.ProcessName.Length == 0
                ? $"PID {details.ProcessId}"
                : $"{details.ProcessName} ({details.ProcessId})";
            fields.Add((Localization.T("WindowFieldProcessThread"), $"{process}  ·  TID {details.ThreadId}"));

            fields.Add((Localization.T("WindowFieldTitle"),
                details.Title.Length == 0 ? Localization.T("WindowUntitled") : details.Title));

            fields.Add((Localization.T("WindowFieldClass"),
                details.ClassName.Length == 0 ? Localization.T("WindowNone") : details.ClassName));

            fields.Add((Localization.T("WindowFieldStyle"), $"0x{(uint)details.Style:X8}"));
            fields.Add((Localization.T("WindowFieldExStyle"), $"0x{(uint)details.ExStyle:X8}"));

            fields.Add((Localization.T("WindowFieldWindowRect"),
                $"({details.WindowX}, {details.WindowY})  {details.WindowWidth} × {details.WindowHeight}"));

            fields.Add((Localization.T("WindowFieldClientRect"),
                $"{details.ClientWidth} × {details.ClientHeight} @ ({details.ClientX}, {details.ClientY})"));

            fields.Add((Localization.T("WindowFieldZPrevious"), DescribeHandle(details.ZPrevious)));
            fields.Add((Localization.T("WindowFieldZNext"), DescribeHandle(details.ZNext)));

            FieldsGrid.Children.Clear();
            FieldsGrid.RowDefinitions.Clear();

            for (int i = 0; i < fields.Count; i++)
            {
                if (i % 2 == 0)
                {
                    FieldsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                }

                Border card = CreateFieldCard(fields[i].Label, fields[i].Value);
                Grid.SetRow(card, i / 2);
                Grid.SetColumn(card, i % 2);
                FieldsGrid.Children.Add(card);
            }
        }

        private static string DescribeWindow(nint hwnd)
        {
            string name = WindowInfoService.GetWindowTitle(hwnd);
            if (name.Length == 0)
            {
                name = WindowInfoService.GetWindowClassName(hwnd);
            }

            return name.Length == 0 ? $"0x{hwnd.ToInt64():X8}" : $"0x{hwnd.ToInt64():X8} ({name})";
        }

        private static string DescribeHandle(nint hwnd) =>
            hwnd == 0 ? Localization.T("WindowNone") : $"0x{hwnd.ToInt64():X8}";

        /// <summary>单行字段卡片：提示文字、内容、复制按钮在同一行。</summary>
        private Border CreateFieldCard(string label, string value)
        {
            var card = new Border { Style = (Style)RootGrid.Resources["FieldCardStyle"] };

            var grid = new Grid { ColumnSpacing = 6 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var labelBlock = new TextBlock
            {
                Text = string.Format(Localization.T("WindowFieldLabelFormat"), label),
                Style = (Style)RootGrid.Resources["FieldLabelStyle"],
            };

            var valueBlock = new TextBlock
            {
                Text = value,
                Style = (Style)RootGrid.Resources["FieldValueStyle"],
            };
            ToolTipService.SetToolTip(valueBlock, value);

            var copyButton = new Button
            {
                Style = (Style)RootGrid.Resources["CopyButtonStyle"],
                Content = new FontIcon { Glyph = "\uE8C8", FontSize = 12 },
            };
            ToolTipService.SetToolTip(copyButton, Localization.T("WindowCopy"));
            copyButton.Click += (_, _) => CopyValue(value, copyButton);

            Grid.SetColumn(labelBlock, 0);
            Grid.SetColumn(valueBlock, 1);
            Grid.SetColumn(copyButton, 2);
            grid.Children.Add(labelBlock);
            grid.Children.Add(valueBlock);
            grid.Children.Add(copyButton);

            card.Child = grid;
            return card;
        }

        private void CopyValue(string value, Button button)
        {
            try
            {
                var package = new DataPackage();
                package.SetText(value);
                Clipboard.SetContent(package);

                ToolTipService.SetToolTip(button, Localization.T("WindowCopied"));
                _ = ResetCopyToolTipAsync(button);
                HintText.Text = Localization.T("WindowCopied");
            }
            catch (Exception ex)
            {
                AppLog.Error("复制窗口信息失败", ex);
            }
        }

        private static async Task ResetCopyToolTipAsync(Button button)
        {
            await Task.Delay(1200);
            ToolTipService.SetToolTip(button, Localization.T("WindowCopy"));
        }

        private void SetStatus(WindowDetails? details)
        {
            StatusVisibleValue.Text = DescribeBool(details?.Visible);
            StatusMinimizedValue.Text = DescribeBool(details?.Minimized);
            StatusMaximizedValue.Text = DescribeBool(details?.Maximized);
            StatusEnabledValue.Text = DescribeBool(details?.Enabled);
            StatusZBandValue.Text = details is null
                ? Localization.T("WindowNone")
                : details.BandText;
        }

        private static string DescribeBool(bool? value)
        {
            if (value is null)
            {
                return Localization.T("WindowNone");
            }

            return Localization.T(value.Value ? "WindowYes" : "WindowNo");
        }

        // ------------------------------------------------------------------
        // 窗口外观
        // ------------------------------------------------------------------

        /// <summary>居中显示（或显示在右键位置），并沿用主程序的明暗主题与 WinUI 现代边框。</summary>
        private void ConfigureWindow(PointInt32? position)
        {
            if (Content is FrameworkElement root)
            {
                root.RequestedTheme = AppSettings.Theme;
            }

            // 现代窗口外观：内容延伸进标题栏（自绘拖动区域），背景使用亚克力
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(TitleBarArea);

            if (DesktopAcrylicController.IsSupported())
            {
                SystemBackdrop = new DesktopAcrylicBackdrop();
                RootGrid.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            }

            // 挂到主窗口下：子窗口始终位于主窗口之上，不会被主窗口覆盖
            AttachToMainWindow();

            try
            {
                PointInt32 anchor = position ?? GetCursorPosition();
                RectInt32 content = App.MainWindow?.GetContentAreaRect() ?? default;

                int width;
                int height;
                int x;
                int y;

                if (content.Width > 0 && content.Height > 0)
                {
                    // 宽度取主窗口页面区域（窗口宽度减去左侧导航栏），x 与页面区域左缘对齐
                    width = content.Width;
                    height = Math.Min(700, content.Height);
                    x = content.X;

                    // y 跟随鼠标；底部会超出主窗口时向上收，保证整个窗口落在窗口内
                    int maxY = Math.Max(content.Y, content.Y + content.Height - height);
                    y = position is { } point
                        ? Math.Clamp(point.Y, content.Y, maxY)
                        : content.Y + Math.Max(0, (content.Height - height) / 2);
                }
                else
                {
                    // 主窗口不可用时退回鼠标所在显示器的工作区
                    DisplayArea area = DisplayArea.GetFromPoint(anchor, DisplayAreaFallback.Primary);
                    RectInt32 work = area.WorkArea;

                    width = Math.Max(320, Math.Min(980, work.Width - 80));
                    height = Math.Max(240, Math.Min(700, work.Height - 80));

                    // 小屏幕上兜底，避免窗口比工作区还大
                    width = Math.Min(width, work.Width);
                    height = Math.Min(height, work.Height);

                    if (position is { } point)
                    {
                        x = Math.Clamp(point.X, work.X, work.X + work.Width - width);
                        y = Math.Clamp(point.Y, work.Y, work.Y + work.Height - height);
                    }
                    else
                    {
                        x = work.X + Math.Max(0, (work.Width - width) / 2);
                        y = work.Y + Math.Max(0, (work.Height - height) / 2);
                    }
                }

                AppWindow.MoveAndResize(new RectInt32(x, y, width, height));

                if (AppWindow.Presenter is OverlappedPresenter presenter)
                {
                    presenter.IsMaximizable = false;
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("窗口详情定位失败", ex);
            }

            ApplyWindowChrome();
        }

        /// <summary>把详情窗口挂到主窗口下（owner），确保其位于主窗口上层。</summary>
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

        /// <summary>把详情窗口提到前台（部分场景下 Activate 不会把窗口带到最前）。</summary>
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

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;
            public int Y;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out NativePoint point);

        private static PointInt32 GetCursorPosition()
        {
            return GetCursorPos(out NativePoint point)
                ? new PointInt32(point.X, point.Y)
                : new PointInt32(0, 0);
        }

        /// <summary>窗口圆角交给 DWM 的 DWMWCP_ROUND，深色主题下用深色边框。</summary>
        private void ApplyWindowChrome()
        {
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (hwnd == 0)
            {
                return;
            }

            int round = DwmwcpRound;
            DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));

            int immersiveDark = (Content as FrameworkElement)?.ActualTheme == ElementTheme.Dark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref immersiveDark, sizeof(int));
        }
    }
}
