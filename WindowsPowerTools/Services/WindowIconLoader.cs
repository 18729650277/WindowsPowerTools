using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Security.Cryptography;

namespace WindowsPowerTools.Services
{
    /// <summary>图标原始像素（BGRA，已按预乘 alpha 处理），可在后台线程生成。</summary>
    internal sealed class IconPixels
    {
        public IconPixels(byte[] pixels, int width, int height)
        {
            Pixels = pixels;
            Width = width;
            Height = height;
        }

        public byte[] Pixels { get; }

        public int Width { get; }

        public int Height { get; }
    }

    /// <summary>
    /// 窗口 / 文件图标加载：优先取窗口自己的图标（WM_GETICON、窗口类图标），
    /// 没有时回退到所属进程可执行文件的图标。
    /// 取图（纯 Win32）在后台线程执行；转成图片源必须在 UI 线程执行，
    /// 避免 WinRT 对象在线程间切换时整批失败。
    /// </summary>
    internal static class WindowIconLoader
    {
        private const uint WmGetIcon = 0x007F;

        private const nint IconSmall = 0;
        private const nint IconSmall2 = 2;
        private const nint IconBig = 1;

        private const int GclpHicon = -14;
        private const int GclpHiconsm = -34;

        private const uint SmtoBlock = 0x0001;
        private const uint SmtoAbortIfHung = 0x0002;

        private const uint ProcessQueryLimitedInformation = 0x1000;

        /// <summary>读取窗口图标的像素；窗口自身没有图标时使用所属进程的 exe 图标。</summary>
        public static IconPixels? ExtractWindowIcon(nint hwnd, uint processId)
        {
            nint icon = GetWindowIcon(hwnd);
            if (icon != 0)
            {
                IconPixels? pixels = ConvertIcon(icon);
                if (pixels is not null)
                {
                    return pixels;
                }
            }

            icon = GetClassIcon(hwnd);
            if (icon != 0)
            {
                IconPixels? pixels = ConvertIcon(icon);
                if (pixels is not null)
                {
                    return pixels;
                }
            }

            return ExtractProcessIcon(processId);
        }

        /// <summary>按可执行文件路径读取图标的像素。</summary>
        public static IconPixels? ExtractFileIcon(string path) => LoadFileIcon(path);

        /// <summary>
        /// 通过 Shell 读取文件 / 文件夹图标。
        /// useFileAttributes 为 true 时只按扩展名 / 属性匹配（不访问磁盘，适合大量普通文件）。
        /// 实际调用统一排到专用 STA 线程执行：Task.Run 的线程池线程没有初始化 COM，
        /// 直接调用 SHGetFileInfoW 可能返回 REGDB_E_CLASSNOTREG，甚至在本机代码里访问冲突。
        /// </summary>
        public static IconPixels? ExtractShellIcon(
            string path, uint fileAttributes, bool useFileAttributes)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            var request = new ShellIconRequest(path, fileAttributes, useFileAttributes);
            GetShellQueue().Add(request);

            // 调用方本身已在后台线程（Task.Run），这里阻塞等待专用线程返回即可
            return request.Completion.Task.GetAwaiter().GetResult();
        }

        /// <summary>Shell 图标请求：由专用 STA 线程串行处理，结果通过 TaskCompletionSource 返回。</summary>
        private sealed class ShellIconRequest
        {
            public ShellIconRequest(string path, uint fileAttributes, bool useFileAttributes)
            {
                Path = path;
                FileAttributes = fileAttributes;
                UseFileAttributes = useFileAttributes;
            }

            public string Path { get; }

            public uint FileAttributes { get; }

            public bool UseFileAttributes { get; }

            public TaskCompletionSource<IconPixels?> Completion { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private static readonly object ShellQueueSync = new();
        private static BlockingCollection<ShellIconRequest>? _shellQueue;

        /// <summary>惰性创建专用 STA 线程（Shell 图标 API 依赖已初始化的 COM 套间）。</summary>
        private static BlockingCollection<ShellIconRequest> GetShellQueue()
        {
            lock (ShellQueueSync)
            {
                if (_shellQueue is null)
                {
                    var queue = new BlockingCollection<ShellIconRequest>();
                    var thread = new Thread(() => ShellThreadMain(queue))
                    {
                        IsBackground = true,
                        Name = "WPT-ShellIcon",
                    };
                    thread.SetApartmentState(ApartmentState.STA);
                    thread.Start();
                    _shellQueue = queue;
                }

                return _shellQueue;
            }
        }

        private static void ShellThreadMain(BlockingCollection<ShellIconRequest> queue)
        {
            CoInitializeEx(0, 2 /* COINIT_APARTMENTTHREADED */);
            try
            {
                foreach (ShellIconRequest request in queue.GetConsumingEnumerable())
                {
                    try
                    {
                        request.Completion.TrySetResult(ExtractShellIconCore(
                            request.Path, request.FileAttributes, request.UseFileAttributes));
                    }
                    catch
                    {
                        request.Completion.TrySetResult(null);
                    }
                }
            }
            finally
            {
                CoUninitialize();
            }
        }

        private static IconPixels? ExtractShellIconCore(
            string path, uint fileAttributes, bool useFileAttributes)
        {
            uint flags = ShgfiIcon | ShgfiSmallIcon;
            if (useFileAttributes)
            {
                flags |= ShgfiUseFileAttributes;
            }

            var info = new ShFileInfo();
            nint result = SHGetFileInfoW(
                path, fileAttributes, ref info, (uint)Marshal.SizeOf<ShFileInfo>(), flags);
            if (result == 0 || info.Icon == 0)
            {
                return null;
            }

            try
            {
                return ConvertIcon(info.Icon);
            }
            finally
            {
                DestroyIcon(info.Icon);
            }
        }

        /// <summary>
        /// 把图标像素转成可绑定到 Image 的图片源。
        /// 必须在 UI 线程调用：SoftwareBitmap / SoftwareBitmapSource 都依赖 UI 线程的 COM 环境，
        /// 在后台线程或跨线程等待时创建会失败，导致整个列表没有图标。
        /// </summary>
        public static async Task<ImageSource?> CreateSourceAsync(IconPixels icon)
        {
            try
            {
                // 不释放 bitmap：SoftwareBitmapSource 可能继续引用它，交由 GC 回收
                SoftwareBitmap bitmap = SoftwareBitmap.CreateCopyFromBuffer(
                    CryptographicBuffer.CreateFromByteArray(icon.Pixels),
                    BitmapPixelFormat.Bgra8,
                    icon.Width,
                    icon.Height,
                    BitmapAlphaMode.Premultiplied);

                var source = new SoftwareBitmapSource();
                await source.SetBitmapAsync(bitmap);
                return source;
            }
            catch (Exception ex)
            {
                if (!_sourceErrorLogged)
                {
                    _sourceErrorLogged = true;
                    AppLog.Error("创建图标图片源失败", ex);
                }

                return null;
            }
        }

        private static bool _sourceErrorLogged;

        // ------------------------------------------------------------------
        // 图标来源
        // ------------------------------------------------------------------

        /// <summary>WM_GETICON：先大图标（缩放到列表尺寸更清晰），再小图标。</summary>
        private static nint GetWindowIcon(nint hwnd)
        {
            foreach (nint type in new[] { IconBig, IconSmall2, IconSmall })
            {
                try
                {
                    // 用带超时的发送方式，避免窗口无响应时卡住加载线程
                    SendMessageTimeoutW(
                        hwnd, WmGetIcon, type, 0,
                        SmtoAbortIfHung | SmtoBlock, 100, out nint result);

                    if (result != 0)
                    {
                        return result;
                    }
                }
                catch
                {
                    // 某些受保护窗口发送消息会失败，继续尝试其它来源
                }
            }

            return 0;
        }

        /// <summary>窗口类图标（GCLP_HICON / GCLP_HICONSM）。</summary>
        private static nint GetClassIcon(nint hwnd)
        {
            try
            {
                nint icon = GetClassLong(hwnd, GclpHicon);
                if (icon != 0)
                {
                    return icon;
                }

                return GetClassLong(hwnd, GclpHiconsm);
            }
            catch
            {
                return 0;
            }
        }

        private static nint GetClassLong(nint hwnd, int index) =>
            IntPtr.Size == 8 ? GetClassLongPtrW(hwnd, index) : (nint)GetClassLongW(hwnd, index);

        /// <summary>进程 exe 图标（ExtractIconEx）。</summary>
        private static IconPixels? ExtractProcessIcon(uint processId)
        {
            nint process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
            if (process == 0)
            {
                return null;
            }

            try
            {
                var buffer = new char[1024];
                uint length = (uint)buffer.Length;
                if (!QueryFullProcessImageNameW(process, 0, buffer, ref length) || length == 0)
                {
                    return null;
                }

                return LoadFileIcon(new string(buffer, 0, (int)length));
            }
            catch
            {
                return null;
            }
            finally
            {
                CloseHandle(process);
            }
        }

        /// <summary>可执行文件图标（ExtractIconEx）；取到的图标需要 DestroyIcon。</summary>
        private static IconPixels? LoadFileIcon(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            nint large = 0;
            nint small = 0;
            try
            {
                if (ExtractIconExW(path, 0, out large, out small, 1) == 0)
                {
                    return null;
                }

                // 小图标多为单色（转换会失败），失败后改用大图标
                if (small != 0)
                {
                    IconPixels? pixels = ConvertIcon(small);
                    if (pixels is not null)
                    {
                        return pixels;
                    }
                }

                return large != 0 ? ConvertIcon(large) : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (large != 0)
                {
                    DestroyIcon(large);
                }

                if (small != 0)
                {
                    DestroyIcon(small);
                }
            }
        }

        // ------------------------------------------------------------------
        // HICON → 像素
        // ------------------------------------------------------------------

        private static IconPixels? ConvertIcon(nint hIcon)
        {
            if (!GetIconInfo(hIcon, out IconInfo info))
            {
                return null;
            }

            try
            {
                // 单色图标没有彩色位图，直接交给后续来源兜底
                if (info.ColorBitmap == 0)
                {
                    return null;
                }

                if (GetObjectW(info.ColorBitmap, Marshal.SizeOf<IconBitmap>(), out IconBitmap bitmap) == 0)
                {
                    return null;
                }

                int width = bitmap.Width;
                int height = bitmap.Height;
                if (width <= 0 || height <= 0)
                {
                    return null;
                }

                var bmi = new BitmapInfo
                {
                    Header = new BitmapInfoHeader
                    {
                        Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                        Width = width,
                        Height = -height, // 负数表示自上而下，省去翻转
                        Planes = 1,
                        BitCount = 32,
                        Compression = 0,
                        SizeImage = (uint)(width * height * 4),
                    },
                };

                var pixels = new byte[width * height * 4];
                nint hdc = GetDC(0);
                if (hdc == 0)
                {
                    return null;
                }

                int scanLines;
                try
                {
                    scanLines = GetDIBits(hdc, info.ColorBitmap, 0, (uint)height, pixels, ref bmi, 0);
                }
                finally
                {
                    ReleaseDC(0, hdc);
                }

                if (scanLines == 0)
                {
                    return null;
                }

                PreparePixels(pixels);
                return new IconPixels(pixels, width, height);
            }
            catch
            {
                return null;
            }
            finally
            {
                if (info.ColorBitmap != 0)
                {
                    DeleteObject(info.ColorBitmap);
                }

                if (info.MaskBitmap != 0)
                {
                    DeleteObject(info.MaskBitmap);
                }
            }
        }

        /// <summary>
        /// GetDIBits 拿到的 BGRA 不是预乘 alpha：
        /// 全 0 的 alpha 说明图标没有透明通道，按不透明处理；否则按 alpha 预乘颜色。
        /// </summary>
        private static void PreparePixels(byte[] pixels)
        {
            bool hasAlpha = false;
            for (int i = 3; i < pixels.Length; i += 4)
            {
                if (pixels[i] != 0)
                {
                    hasAlpha = true;
                    break;
                }
            }

            if (!hasAlpha)
            {
                for (int i = 3; i < pixels.Length; i += 4)
                {
                    pixels[i] = 255;
                }

                return;
            }

            for (int i = 0; i < pixels.Length; i += 4)
            {
                int alpha = pixels[i + 3];
                if (alpha == 255)
                {
                    continue;
                }

                pixels[i] = (byte)(pixels[i] * alpha / 255);
                pixels[i + 1] = (byte)(pixels[i + 1] * alpha / 255);
                pixels[i + 2] = (byte)(pixels[i + 2] * alpha / 255);
            }
        }

        // ------------------------------------------------------------------
        // Win32 互操作
        // ------------------------------------------------------------------

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ShFileInfo
        {
            public nint Icon;
            public int IconIndex;
            public uint Attributes;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string DisplayName;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
            public string TypeName;
        }

        private const uint ShgfiIcon = 0x00000100;
        private const uint ShgfiSmallIcon = 0x00000001;
        private const uint ShgfiUseFileAttributes = 0x00000010;

        [DllImport("ole32.dll")]
        private static extern int CoInitializeEx(nint reserved, uint coInit);

        [DllImport("ole32.dll", EntryPoint = "CoUninitialize")]
        private static extern void CoUninitialize();

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHGetFileInfoW")]
        private static extern nint SHGetFileInfoW(
            string path,
            uint fileAttributes,
            ref ShFileInfo fileInfo,
            uint fileInfoSize,
            uint flags);

        [StructLayout(LayoutKind.Sequential)]
        private struct IconInfo
        {
            public int IsIcon;
            public int XHotspot;
            public int YHotspot;
            public nint MaskBitmap;
            public nint ColorBitmap;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IconBitmap
        {
            public int Type;
            public int Width;
            public int Height;
            public int WidthBytes;
            public ushort Planes;
            public ushort BitsPixel;
            public nint Bits;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapInfoHeader
        {
            public uint Size;
            public int Width;
            public int Height;
            public ushort Planes;
            public ushort BitCount;
            public uint Compression;
            public uint SizeImage;
            public int XPelsPerMeter;
            public int YPelsPerMeter;
            public uint ClrUsed;
            public uint ClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapInfo
        {
            public BitmapInfoHeader Header;
        }

        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
        private static extern nint SendMessageTimeoutW(
            nint hWnd, uint msg, nint wParam, nint lParam, uint flags, uint timeout, out nint result);

        [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")]
        private static extern nint GetClassLongPtrW(nint hWnd, int index);

        [DllImport("user32.dll", EntryPoint = "GetClassLongW")]
        private static extern uint GetClassLongW(nint hWnd, int index);

        [DllImport("user32.dll")]
        private static extern bool GetIconInfo(nint hIcon, out IconInfo info);

        [DllImport("user32.dll")]
        private static extern nint GetDC(nint hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(nint hWnd, nint hDC);

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(nint hIcon);

        [DllImport("gdi32.dll", EntryPoint = "GetObjectW")]
        private static extern int GetObjectW(nint handle, int size, out IconBitmap data);

        [DllImport("gdi32.dll")]
        private static extern int GetDIBits(
            nint hdc, nint hbm, uint startScan, uint lines, byte[] bits, ref BitmapInfo bmi, uint usage);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(nint handle);

        [DllImport("kernel32.dll")]
        private static extern nint OpenProcess(uint access, bool inheritHandle, uint processId);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(nint handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, EntryPoint = "QueryFullProcessImageNameW")]
        private static extern bool QueryFullProcessImageNameW(
            nint process, uint flags, char[] exeName, ref uint size);

        // 必须显式声明 Unicode：.NET 8 默认按 ANSI 封送字符串，
        // 调用 W 版本 API 时路径会变成空定位，ExtractIconEx 对任何文件都返回 -1。
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, EntryPoint = "ExtractIconExW")]
        private static extern uint ExtractIconExW(
            string file, int index, out nint largeIcon, out nint smallIcon, uint count);
    }
}
