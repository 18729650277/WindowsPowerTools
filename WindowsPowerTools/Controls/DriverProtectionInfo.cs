using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using WindowsPowerTools.Services;

namespace WindowsPowerTools.Controls
{
    /// <summary>
    /// 驱动保护内容信息按钮：悬停或点击时弹出受保护的文件 / 文件夹列表，
    /// 每一项右侧提供「取消保护」与「查看（跳转）」。
    /// </summary>
    internal static class DriverProtectionInfo
    {
        /// <summary>当前受保护的文件 / 文件夹路径（含过滤器与内核霸占两种方式）。</summary>
        private static string[] CurrentProtectedPaths() =>
            AppSettings.ProtectedFileRules.Select(rule => rule.Path).ToArray();

        /// <summary>把信息按钮接到弹窗上；<paramref name="viewPath"/> 负责跳转到指定路径。</summary>
        public static void Attach(Button anchor, Action<string> viewPath)
        {
            Flyout? flyout = null;

            // 取消保护后原地刷新列表内容（弹窗保持打开）
            void Refresh()
            {
                if (flyout is not null)
                {
                    flyout.Content = BuildContent(flyout, viewPath, Refresh);
                }
            }

            void Show()
            {
                flyout ??= new Flyout
                {
                    Placement = FlyoutPlacementMode.BottomEdgeAlignedRight,
                };

                flyout.Content = BuildContent(flyout, viewPath, Refresh);
                if (!flyout.IsOpen)
                {
                    flyout.ShowAt(anchor);
                }
            }

            anchor.PointerEntered += (_, _) => Show();
            anchor.Click += (_, _) => Show();
        }

        /// <summary>
        /// 进程页信息按钮：同时显示「受保护的进程」和「受保护的文件」两个列表。
        /// </summary>
        public static void AttachProcesses(
            Button anchor,
            Action<uint> viewProcess,
            Action<string> viewPath,
            Action? protectionChanged = null)
        {
            Flyout? flyout = null;

            void Refresh()
            {
                if (flyout is not null)
                {
                    flyout.Content = BuildCombinedContent(
                        flyout, viewProcess, viewPath, Refresh, protectionChanged);
                }
            }

            void Show()
            {
                flyout ??= new Flyout
                {
                    Placement = FlyoutPlacementMode.BottomEdgeAlignedRight,
                };

                flyout.Content = BuildCombinedContent(
                    flyout, viewProcess, viewPath, Refresh, protectionChanged);
                if (!flyout.IsOpen)
                {
                    flyout.ShowAt(anchor);
                }
            }

            anchor.PointerEntered += (_, _) => Show();
            anchor.Click += (_, _) => Show();
        }

        private static FrameworkElement BuildCombinedContent(
            Flyout flyout,
            Action<uint> viewProcess,
            Action<string> viewPath,
            Action refresh,
            Action? protectionChanged)
        {
            var panel = new StackPanel
            {
                Spacing = 10,
                MinWidth = 440,
                MaxWidth = 580,
            };

            DriverCallState state = DriverClient.QueryProtectedProcesses(
                out List<uint> pids, out _);
            string[] paths = CurrentProtectedPaths();

            // 两类都没有时才显示空状态：避免出现「进程有 1 个」同时又说「没有保护」
            if (pids.Count == 0 && paths.Length == 0)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = Localization.T(
                        state == DriverCallState.NotLoaded
                            ? "DriverProtectedProcessOffline"
                            : "DriverProtectInfoBothEmpty"),
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = new SolidColorBrush(
                        Microsoft.UI.ColorHelper.FromArgb(0xFF, 0x8A, 0x8A, 0x8A)),
                });
                return panel;
            }

            if (pids.Count > 0)
            {
                panel.Children.Add(BuildProcessSection(
                    flyout, viewProcess, refresh, protectionChanged, pids));
            }

            if (pids.Count > 0 && paths.Length > 0)
            {
                panel.Children.Add(new Border
                {
                    Height = 1,
                    Background = new SolidColorBrush(
                        Microsoft.UI.ColorHelper.FromArgb(0x30, 0x80, 0x80, 0x80)),
                });
            }

            if (paths.Length > 0)
            {
                panel.Children.Add(BuildContent(flyout, viewPath, refresh, paths));
            }

            return panel;
        }

        private static FrameworkElement BuildProcessSection(
            Flyout flyout,
            Action<uint> viewProcess,
            Action refresh,
            Action? protectionChanged,
            IReadOnlyList<uint> pids)
        {
            var panel = new StackPanel { Spacing = 8 };

            panel.Children.Add(new TextBlock
            {
                Text = string.Format(
                    Localization.T("DriverProtectedProcessTitle"), pids.Count),
                FontWeight = FontWeights.SemiBold,
            });

            var list = new StackPanel { Spacing = 6 };
            foreach (uint pid in pids)
            {
                list.Children.Add(
                    BuildProcessRow(flyout, pid, viewProcess, refresh, protectionChanged));
            }

            panel.Children.Add(new ScrollViewer
            {
                Content = list,
                MaxHeight = 200,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            });

            return panel;
        }

        private static FrameworkElement BuildProcessRow(
            Flyout flyout,
            uint pid,
            Action<uint> viewProcess,
            Action refresh,
            Action? protectionChanged)
        {
            string name = string.Empty;
            try
            {
                using Process process = Process.GetProcessById((int)pid);
                name = process.ProcessName;
            }
            catch
            {
                // 进程可能已退出或无权读取名称，退回 PID 显示
            }

            if (name.Length == 0)
            {
                name = $"PID {pid}";
            }

            var text = new StackPanel
            {
                Spacing = 1,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var nameRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
            };
            nameRow.Children.Add(new TextBlock
            {
                Text = name,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 300,
            });
            nameRow.Children.Add(new FontIcon
            {
                Glyph = "\uE72E",
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new SolidColorBrush(
                    Microsoft.UI.ColorHelper.FromArgb(0xFF, 0xE8, 0xA0, 0x30)),
            });
            text.Children.Add(nameRow);
            text.Children.Add(new TextBlock
            {
                Text = $"PID {pid}",
                FontSize = 11,
                Opacity = 0.6,
            });

            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var remove = new Button
            {
                Content = Localization.T("DriverProtectInfoRemove"),
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                FontSize = 12,
            };
            remove.Click += (_, _) =>
            {
                DriverCallState state = DriverClient.SetProtected(pid, false, out int status);
                if (state == DriverCallState.Success)
                {
                    AppLog.Operation($"取消保护进程：{name} ({pid})");
                    ToastService.Show(string.Format(
                        Localization.T("ProcessUnprotectDone"), name, pid));
                    refresh();
                    protectionChanged?.Invoke();
                }
                else
                {
                    ToastService.Show(string.Format(
                        Localization.T("ProcessUnprotectFailed"),
                        Localization.FormatStatus(status)));
                }
            };

            var view = new Button
            {
                Content = Localization.T("DriverProtectInfoView"),
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                FontSize = 12,
            };
            view.Click += (_, _) =>
            {
                flyout.Hide();
                viewProcess(pid);
            };

            actions.Children.Add(remove);
            actions.Children.Add(view);

            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(
                new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(text);
            Grid.SetColumn(actions, 1);
            row.Children.Add(actions);

            return new Border
            {
                Padding = new Thickness(10, 8, 10, 8),
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(
                    Microsoft.UI.ColorHelper.FromArgb(0x12, 0x80, 0x80, 0x80)),
                Child = row,
            };
        }

        private static FrameworkElement BuildContent(
            Flyout flyout,
            Action<string> viewPath,
            Action refresh,
            string[]? protectedPaths = null)
        {
            var panel = new StackPanel
            {
                Spacing = 8,
                MinWidth = 420,
                MaxWidth = 560,
            };

            string[] paths = protectedPaths ?? CurrentProtectedPaths();
            panel.Children.Add(new TextBlock
            {
                Text = string.Format(Localization.T("DriverProtectInfoTitle"), paths.Length),
                FontWeight = FontWeights.SemiBold,
            });

            if (paths.Length == 0)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = Localization.T("DriverProtectInfoEmpty"),
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = new SolidColorBrush(
                        Microsoft.UI.ColorHelper.FromArgb(0xFF, 0x8A, 0x8A, 0x8A)),
                });
                return panel;
            }

            var list = new StackPanel { Spacing = 6 };
            foreach (string path in paths)
            {
                list.Children.Add(BuildRow(flyout, path, viewPath, refresh));
            }

            panel.Children.Add(new ScrollViewer
            {
                Content = list,
                MaxHeight = 360,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            });

            return panel;
        }

        private static FrameworkElement BuildRow(
            Flyout flyout,
            string path,
            Action<string> viewPath,
            Action refresh)
        {
            string name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar));
            if (name.Length == 0)
            {
                name = path;
            }

            var text = new StackPanel
            {
                Spacing = 1,
                VerticalAlignment = VerticalAlignment.Center,
            };
            text.Children.Add(new TextBlock
            {
                Text = name,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 320,
            });
            text.Children.Add(new TextBlock
            {
                Text = path,
                FontSize = 11,
                Opacity = 0.6,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 320,
            });

            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var remove = new Button
            {
                Content = Localization.T("DriverProtectInfoRemove"),
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                FontSize = 12,
            };
            remove.Click += (_, _) =>
            {
                if (FileFilterService.UnprotectPath(path, out _, out string error))
                {
                    AppLog.Operation($"取消保护：{path}");
                    ToastService.Show(string.Format(Localization.T("DriverProtectInfoRemoved"), name));
                    refresh();
                }
                else
                {
                    ToastService.Show(string.Format(
                        Localization.T("DriverProtectInfoRemoveFailed"), error));
                }
            };

            var view = new Button
            {
                Content = Localization.T("DriverProtectInfoView"),
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                FontSize = 12,
            };
            view.Click += (_, _) =>
            {
                flyout.Hide();
                viewPath(path);
            };

            actions.Children.Add(remove);
            actions.Children.Add(view);

            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(
                new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(text);
            Grid.SetColumn(actions, 1);
            row.Children.Add(actions);

            return new Border
            {
                Padding = new Thickness(10, 8, 10, 8),
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(
                    Microsoft.UI.ColorHelper.FromArgb(0x12, 0x80, 0x80, 0x80)),
                Child = row,
            };
        }
    }
}
