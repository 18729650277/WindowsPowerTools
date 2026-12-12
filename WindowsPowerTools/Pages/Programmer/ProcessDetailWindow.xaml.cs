﻿﻿using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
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
    /// 进程属性子窗口：展示 PID、父进程、命令行、会话、用户、启动时间、CPU 时间、
    /// 句柄 / 线程数、内存、是否 64 位（IsWow64Process2）与完整性级别。
    /// </summary>
    public sealed partial class ProcessDetailWindow : Window
    {
        private readonly uint _processId;

        public ProcessDetailWindow(uint processId, PointInt32? position)
        {
            InitializeComponent();

            _processId = processId;

            ApplyLanguage();
            ConfigureWindow(position);
            Refresh();
        }

        private void ApplyLanguage()
        {
            HeaderText.Text = string.Format(Localization.T("ProcessDetailTitle"), _processId);
            HintText.Text = Localization.T("WindowCopyHint");
        }

        /// <summary>读取并填充进程属性；进程已退出时只保留提示。</summary>
        private async void Refresh()
        {
            ProcessDetails details;
            try
            {
                details = await ProcessQueryService.GetDetailsAsync(_processId);
            }
            catch (Exception ex)
            {
                AppLog.Error("读取进程属性失败", ex);
                SubtitleText.Text = Localization.T("ProcessTargetClosed");
                return;
            }

            string name = details.Name.Length == 0
                ? Localization.T("WindowNone")
                : details.Name;

            SubtitleText.Text = $"{name}  ·  PID {details.ProcessId}";
            Title = $"{string.Format(Localization.T("ProcessDetailTitle"), details.ProcessId)}  ·  {name}";
            HeaderText.Text = $"{string.Format(Localization.T("ProcessDetailTitle"), details.ProcessId)}  ·  {name}";

            RebuildFields(details);
        }

        /// <summary>按字段顺序生成两列卡片，命令行占满一整行。</summary>
        private void RebuildFields(ProcessDetails details)
        {
            var fields = new List<(string Label, string Value, bool Wide)>
            {
                (Localization.T("ProcessFieldPid"), details.ProcessId.ToString(), false),
                (Localization.T("ProcessFieldParentPid"), details.ParentProcessId.ToString(), false),
                (Localization.T("ProcessFieldSessionId"), details.SessionId.ToString(), false),
                (Localization.T("ProcessFieldIs64Bit"), DescribeArchitecture(details), false),
                (Localization.T("ProcessFieldOwner"), DescribeValue(details.Owner), false),
                (Localization.T("ProcessFieldIntegrity"), DescribeValue(details.IntegrityLevel), false),
                (Localization.T("ProcessFieldCpuTime"), FormatCpuTime(details.CpuTime), false),
                (Localization.T("ProcessFieldStartTime"),
                    details.StartTime?.ToString("yyyy-MM-dd HH:mm:ss") ?? Localization.T("WindowNone"), false),
                (Localization.T("ProcessFieldHandleCount"), details.HandleCount.ToString(), false),
                (Localization.T("ProcessFieldThreadCount"), details.ThreadCount.ToString(), false),
                (Localization.T("ProcessFieldMemory"), DescribeMemory(details), false),
                (Localization.T("ProcessFieldCommandLine"), DescribeValue(details.CommandLine), true),
            };

            FieldsGrid.Children.Clear();
            FieldsGrid.RowDefinitions.Clear();

            int row = 0;
            int column = 0;
            foreach ((string label, string value, bool wide) in fields)
            {
                if (wide && column != 0)
                {
                    row++;
                    column = 0;
                }

                EnsureRow(row);

                Border card = CreateFieldCard(label, value, wide);
                Grid.SetRow(card, row);
                Grid.SetColumn(card, column);

                if (wide)
                {
                    Grid.SetColumnSpan(card, 2);
                    row++;
                    column = 0;
                }
                else
                {
                    column++;
                    if (column == 2)
                    {
                        column = 0;
                        row++;
                    }
                }

                FieldsGrid.Children.Add(card);
            }
        }

        private void EnsureRow(int row)
        {
            while (FieldsGrid.RowDefinitions.Count <= row)
            {
                FieldsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }
        }

        private static string DescribeValue(string value) =>
            string.IsNullOrEmpty(value) ? Localization.T("WindowNone") : value;

        private static string FormatCpuTime(TimeSpan time) =>
            $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}.{time.Milliseconds:000}";

        private string DescribeArchitecture(ProcessDetails details)
        {
            if (!details.ArchitectureKnown)
            {
                return Localization.T("WindowNone");
            }

            if (details.IsWow64)
            {
                return $"{Localization.T("WindowNo")} (WOW64)";
            }

            return Localization.T(details.Is64Bit ? "WindowYes" : "WindowNo");
        }

        private static string DescribeMemory(ProcessDetails details)
        {
            long total = ProcessInfoService.TotalPhysicalMemory;
            string percent = total > 0
                ? $"{details.WorkingSetBytes * 100.0 / total:0.0}%"
                : Localization.T("WindowNone");

            return string.Format(
                Localization.T("ProcessMemoryFormat"),
                details.WorkingSetBytes / 1048576.0,
                percent,
                details.PrivateBytes / 1048576.0);
        }

        /// <summary>单行字段卡片：提示文字、内容、复制按钮在同一行；命令行卡片允许换行。</summary>
        private Border CreateFieldCard(string label, string value, bool wrap)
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

            if (wrap)
            {
                valueBlock.TextWrapping = TextWrapping.Wrap;
                valueBlock.TextTrimming = TextTrimming.None;
                valueBlock.MaxLines = 4;
            }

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
                HintText.Text = Localization.T("WindowCopied");
            }
            catch (Exception ex)
            {
                AppLog.Error("复制进程属性失败", ex);
            }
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
                    height = Math.Min(620, content.Height);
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

                    width = Math.Max(320, Math.Min(760, work.Width - 80));
                    height = Math.Max(240, Math.Min(620, work.Height - 80));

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
                AppLog.Error("进程属性窗口定位失败", ex);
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
