using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Foundation;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 首页快捷栏的右键菜单：在功能卡片上右键可加入快捷栏，在快捷栏项目上右键可移除。
    /// 两个页面共用同一套菜单文案与持久化逻辑。
    /// </summary>
    internal static class QuickBarMenus
    {
        /// <summary>功能卡片右键菜单：加入快捷栏（已在快捷栏时置灰）。</summary>
        public static void ShowAddMenu(FrameworkElement target, string featureId, Point position, Action? onChanged = null)
        {
            var flyout = new MenuFlyout();
            var item = new MenuFlyoutItem();

            if (AppSettings.IsInQuickBar(featureId))
            {
                item.Text = Localization.T("QuickBarAlreadyAdded");
                item.IsEnabled = false;
            }
            else
            {
                item.Text = Localization.T("QuickBarAdd");
                item.Icon = new FontIcon { Glyph = "\uE710" }; // Add
                item.Click += (_, _) =>
                {
                    AppSettings.AddToQuickBar(featureId);
                    onChanged?.Invoke();
                };
            }

            flyout.Items.Add(item);
            flyout.ShowAt(target, new FlyoutShowOptions { Position = position });
        }

        /// <summary>快捷栏项目右键菜单：从快捷栏移除。</summary>
        public static void ShowRemoveMenu(FrameworkElement target, string featureId, Point position, Action? onChanged = null)
        {
            var flyout = new MenuFlyout();
            var item = new MenuFlyoutItem
            {
                Text = Localization.T("QuickBarRemove"),
                Icon = new FontIcon { Glyph = "\uE74D" }, // Delete
            };

            item.Click += (_, _) =>
            {
                AppSettings.RemoveFromQuickBar(featureId);
                onChanged?.Invoke();
            };

            flyout.Items.Add(item);
            flyout.ShowAt(target, new FlyoutShowOptions { Position = position });
        }
    }
}
