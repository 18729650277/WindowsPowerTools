using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;
using Windows.Storage.Streams;
using CSharpMath.SkiaSharp;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 用 CSharpMath 把 LaTeX 公式画成 PNG，再交给 XAML 的 Image 显示（无需 WebView / 浏览器内核）。
    /// </summary>
    internal static class LatexRenderer
    {
        /// <summary>超采样倍数：按高分辨率绘制再缩小显示，避免高 DPI 下模糊。</summary>
        private const double Supersample = 2;

        public static async Task ApplyAsync(
            Image target,
            string latex,
            double fontSize,
            bool dark,
            bool alignBaseline = false)
        {
            try
            {
                (ImageSource Source, double Width, double Height, double BaselineOffset)? rendered =
                    await RenderAsync(latex, fontSize, dark);
                if (rendered is { } result)
                {
                    target.Source = result.Source;

                    // RichTextBlock 的 InlineUIContainer 会按整行宽度排布子元素，
                    // 不限定尺寸时图片会被拉伸放大，这里固定为位图的逻辑尺寸。
                    target.Width = result.Width;
                    target.Height = result.Height;

                    // 行内图片的底边与文字基线对齐，公式自身的下伸部分会整体上移，
                    // 这里向下偏移一个下伸高度，让公式基线与正文基线重合。
                    if (alignBaseline && result.BaselineOffset > 0)
                    {
                        target.RenderTransform = new TranslateTransform
                        {
                            Y = result.BaselineOffset,
                        };
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Error($"LaTeX 渲染失败：{latex}", ex);
            }
        }

        private static async Task<(ImageSource Source, double Width, double Height, double BaselineOffset)?>
            RenderAsync(string latex, double fontSize, bool dark)
        {
            var painter = new MathPainter
            {
                LaTeX = latex,
                FontSize = (float)(fontSize * Supersample),
                TextColor = dark ? SKColors.White : SKColors.Black,

                // 语法错误时不渲染红色错误文本，直接忽略该公式
                DisplayErrorInline = false,
            };

            if (painter.ErrorMessage is not null)
            {
                return null;
            }

            var bounds = painter.Measure(float.PositiveInfinity);
            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                return null;
            }

            int width = (int)Math.Ceiling(bounds.Width) + 4;
            int height = (int)Math.Ceiling(bounds.Height) + 4;
            if (width > 4000 || height > 2000)
            {
                return null;
            }

            using var bitmap = new SKBitmap(width, height);
            using (var canvas = new SKCanvas(bitmap))
            {
                canvas.Clear(SKColors.Transparent);
                painter.Draw(canvas, 2 - bounds.Left, 2 - bounds.Top);
            }

            using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            byte[] png = data.ToArray();

            var stream = new InMemoryRandomAccessStream();
            var writer = new DataWriter(stream);
            writer.WriteBytes(png);
            await writer.StoreAsync();
            writer.DetachStream();
            writer.Dispose();
            stream.Seek(0);

            var image = new BitmapImage();
            await image.SetSourceAsync(stream);

            // 位图按超采样倍数绘制，显示时换算回逻辑尺寸；
            // 基线偏移为公式基线到位图底边（含 2px 底部留白）的距离。
            return (image,
                width / Supersample,
                height / Supersample,
                (bounds.Bottom + 2) / Supersample);
        }
    }
}
