using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Security.Cryptography;
using Windows.Storage;
using Windows.Storage.Streams;

namespace WindowsPowerTools.Services
{
    /// <summary>ICO 转换时的透明处理方式。</summary>
    internal enum IcoTransparency
    {
        /// <summary>不做处理。</summary>
        None,

        /// <summary>把白色置为透明。</summary>
        White,

        /// <summary>把黑色置为透明。</summary>
        Black,

        /// <summary>把白色与黑色都置为透明。</summary>
        WhiteAndBlack,
    }

    /// <summary>
    /// 把 PNG 图片转换为 ICO 图标：各尺寸先缩放，再按需把白 / 黑像素置为透明，
    /// 最后以 PNG 数据内嵌进 ICO 容器（Windows Vista 及以上支持）。
    /// </summary>
    internal static class PngToIcoConverter
    {
        /// <summary>视为纯白 / 纯黑的阈值，留一点余量以吃掉压缩噪点。</summary>
        private const byte WhiteThreshold = 245;
        private const byte BlackThreshold = 10;

        /// <summary>
        /// 把 <paramref name="source"/> 转换为 ICO 并写入 <paramref name="target"/>；
        /// <paramref name="sizes"/> 为要生成的尺寸（正方形边长），会保持源图宽高比。
        /// </summary>
        public static async Task ConvertAsync(
            StorageFile source,
            StorageFile target,
            IcoTransparency transparency,
            IReadOnlyList<int> sizes)
        {
            if (sizes is null || sizes.Count == 0)
            {
                throw new ArgumentException("至少需要选择一个尺寸。", nameof(sizes));
            }

            using IRandomAccessStream input = await source.OpenReadAsync();
            BitmapDecoder decoder = await BitmapDecoder.CreateAsync(input);

            uint sourceWidth = decoder.PixelWidth;
            uint sourceHeight = decoder.PixelHeight;
            if (sourceWidth == 0 || sourceHeight == 0)
            {
                throw new InvalidOperationException("图片尺寸无效。");
            }

            int maxSide = (int)Math.Max(sourceWidth, sourceHeight);

            // 去重并按从小到大生成，ICO 目录项顺序更规整
            var orderedSizes = new List<int>(sizes);
            orderedSizes.Sort();

            var images = new List<(int Width, int Height, byte[] Data)>();
            foreach (int size in orderedSizes)
            {
                double scale = (double)size / maxSide;
                int width = Math.Max(1, (int)Math.Round(sourceWidth * scale));
                int height = Math.Max(1, (int)Math.Round(sourceHeight * scale));

                var transform = new BitmapTransform
                {
                    ScaledWidth = (uint)width,
                    ScaledHeight = (uint)height,
                    InterpolationMode = BitmapInterpolationMode.Fant,
                };

                using SoftwareBitmap decoded = await decoder.GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Straight,
                    transform,
                    ExifOrientationMode.IgnoreExifOrientation,
                    ColorManagementMode.DoNotColorManage);

                using SoftwareBitmap processed = ApplyTransparency(decoded, transparency);

                // PNG 编码器对预乘 alpha 支持最稳，编码前转换一次
                using SoftwareBitmap premultiplied =
                    SoftwareBitmap.Convert(processed, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);

                images.Add((width, height, await EncodePngAsync(premultiplied)));
            }

            byte[] bytes = BuildIco(images);

            using IRandomAccessStream output = await target.OpenAsync(FileAccessMode.ReadWrite);
            output.Size = 0;
            using var writer = new DataWriter(output);
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }

        /// <summary>按透明方案处理像素：命中白 / 黑的像素 alpha 置 0，返回新的位图。</summary>
        private static SoftwareBitmap ApplyTransparency(SoftwareBitmap source, IcoTransparency transparency)
        {
            int width = (int)source.PixelWidth;
            int height = (int)source.PixelHeight;
            uint length = (uint)(width * height * 4);

            var buffer = new Windows.Storage.Streams.Buffer(length) { Length = length };
            source.CopyToBuffer(buffer);
            CryptographicBuffer.CopyToByteArray(buffer, out byte[] pixels);

            if (transparency != IcoTransparency.None)
            {
                for (int i = 0; i + 3 < pixels.Length; i += 4)
                {
                    byte blue = pixels[i];
                    byte green = pixels[i + 1];
                    byte red = pixels[i + 2];

                    bool isWhite = blue >= WhiteThreshold && green >= WhiteThreshold && red >= WhiteThreshold;
                    bool isBlack = blue <= BlackThreshold && green <= BlackThreshold && red <= BlackThreshold;

                    bool clear = transparency switch
                    {
                        IcoTransparency.White => isWhite,
                        IcoTransparency.Black => isBlack,
                        IcoTransparency.WhiteAndBlack => isWhite || isBlack,
                        _ => false,
                    };

                    if (clear)
                    {
                        pixels[i + 3] = 0;
                    }
                }
            }

            var result = new SoftwareBitmap(BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Straight);
            result.CopyFromBuffer(CryptographicBuffer.CreateFromByteArray(pixels));
            return result;
        }

        /// <summary>把位图编码成 PNG 字节。</summary>
        private static async Task<byte[]> EncodePngAsync(SoftwareBitmap bitmap)
        {
            using var stream = new InMemoryRandomAccessStream();
            BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetSoftwareBitmap(bitmap);
            await encoder.FlushAsync();

            int size = (int)stream.Size;
            if (size == 0)
            {
                throw new InvalidOperationException("PNG 编码失败。");
            }

            var bytes = new byte[size];
            using var reader = new DataReader(stream.GetInputStreamAt(0));
            await reader.LoadAsync((uint)size);
            reader.ReadBytes(bytes);
            return bytes;
        }

        /// <summary>拼装 ICO 文件：文件头 + 每个尺寸的目录项 + 各尺寸 PNG 数据。</summary>
        private static byte[] BuildIco(List<(int Width, int Height, byte[] Data)> images)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);

            writer.Write((ushort)0);              // 保留字段
            writer.Write((ushort)1);              // 类型：1 = 图标
            writer.Write((ushort)images.Count);   // 图像数量

            int offset = 6 + 16 * images.Count;
            foreach (var image in images)
            {
                writer.Write((byte)(image.Width >= 256 ? 0 : image.Width));   // 0 表示 256
                writer.Write((byte)(image.Height >= 256 ? 0 : image.Height));
                writer.Write((byte)0);            // 调色板颜色数（真彩色为 0）
                writer.Write((byte)0);            // 保留字段
                writer.Write((ushort)1);          // 色彩平面数
                writer.Write((ushort)32);         // 每像素位数
                writer.Write(image.Data.Length);  // 数据长度
                writer.Write(offset);             // 数据偏移
                offset += image.Data.Length;
            }

            foreach (var image in images)
            {
                writer.Write(image.Data);
            }

            writer.Flush();
            return stream.ToArray();
        }
    }
}
