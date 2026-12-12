using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace WindowsPowerTools.Controls
{
    /// <summary>
    /// 按可用宽度自动换行的面板（WinUI 没有内置 WrapPanel）。
    /// 用于窗口变窄时把一行按钮折成多行，适配各种窗口大小。
    /// </summary>
    public sealed class WrapPanel : Panel
    {
        public static readonly DependencyProperty ItemSpacingProperty = DependencyProperty.Register(
            nameof(ItemSpacing),
            typeof(double),
            typeof(WrapPanel),
            new PropertyMetadata(8d, OnLayoutPropertyChanged));

        public static readonly DependencyProperty LineSpacingProperty = DependencyProperty.Register(
            nameof(LineSpacing),
            typeof(double),
            typeof(WrapPanel),
            new PropertyMetadata(8d, OnLayoutPropertyChanged));

        /// <summary>同一行内各项之间的水平间距。</summary>
        public double ItemSpacing
        {
            get => (double)GetValue(ItemSpacingProperty);
            set => SetValue(ItemSpacingProperty, value);
        }

        /// <summary>行与行之间的垂直间距。</summary>
        public double LineSpacing
        {
            get => (double)GetValue(LineSpacingProperty);
            set => SetValue(LineSpacingProperty, value);
        }

        private static void OnLayoutPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
            ((WrapPanel)d).InvalidateMeasure();

        protected override Size MeasureOverride(Size availableSize)
        {
            double maxWidth = double.IsInfinity(availableSize.Width)
                ? (ActualWidth > 0 ? ActualWidth : double.PositiveInfinity)
                : availableSize.Width;

            double lineWidth = 0;
            double lineHeight = 0;
            double totalWidth = 0;
            double totalHeight = 0;

            foreach (UIElement child in Children)
            {
                child.Measure(new Size(maxWidth, double.PositiveInfinity));
                Size desired = child.DesiredSize;

                if (lineWidth > 0 && lineWidth + ItemSpacing + desired.Width > maxWidth)
                {
                    totalWidth = Math.Max(totalWidth, lineWidth);
                    totalHeight += lineHeight + LineSpacing;
                    lineWidth = 0;
                    lineHeight = 0;
                }

                lineWidth += (lineWidth > 0 ? ItemSpacing : 0) + desired.Width;
                lineHeight = Math.Max(lineHeight, desired.Height);
            }

            totalWidth = Math.Max(totalWidth, lineWidth);
            totalHeight += lineHeight;

            return new Size(
                double.IsInfinity(maxWidth) ? totalWidth : Math.Min(totalWidth, maxWidth),
                totalHeight);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            double x = 0;
            double y = 0;
            double lineHeight = 0;

            foreach (UIElement child in Children)
            {
                Size desired = child.DesiredSize;

                if (x > 0 && x + ItemSpacing + desired.Width > finalSize.Width)
                {
                    x = 0;
                    y += lineHeight + LineSpacing;
                    lineHeight = 0;
                }

                child.Arrange(new Rect(x, y, desired.Width, desired.Height));
                x += desired.Width + ItemSpacing;
                lineHeight = Math.Max(lineHeight, desired.Height);
            }

            return finalSize;
        }
    }
}
