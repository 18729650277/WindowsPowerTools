using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// WASAPI 共享模式播放（轮询方式）：
    /// 不使用事件回调，因此不会把客户端事件句柄交给音频引擎，
    /// 不需要音频引擎对客户端进程拥有 PROCESS_DUP_HANDLE 权限——
    /// 不需要音频引擎对客户端进程拥有 PROCESS_DUP_HANDLE 权限，兼容性更好。
    /// 通过 AUTOCONVERTPCM 让引擎自行把文件格式转换成混音格式。
    /// </summary>
    internal static class WasapiSoundPlayer
    {
        private const int ClsCtxAll = 23;
        private const int StreamFlagsAutoConvert = unchecked((int)0x80000000); // AUTOCONVERTPCM
        private const int StreamFlagsSrcDefault = 0x08000000;                  // SRC_DEFAULT_QUALITY
        private const long BufferDuration = 2_000_000;                          // 200ms（100ns 单位）
        private const uint CoinitMultithreaded = 0x0;
        private static readonly object Gate = new();
        private static bool _unavailable;

        /// <summary>播放 WAV；成功返回 true。阻塞到播放结束，调用方应放到后台线程。</summary>
        public static bool TryPlay(string path)
        {
            if (_unavailable)
            {
                return false;
            }

            lock (Gate)
            {
                try
                {
                    return PlayCore(path);
                }
                catch (Exception ex)
                {
                    _unavailable = true;
                    AppLog.Error($"提示音播放失败（WASAPI）：{ex.Message}");
                    return false;
                }
            }
        }

        private static bool PlayCore(string path)
        {
            if (!TryReadWave(path, out short formatTag, out short channels, out int sampleRate,
                    out short bitsPerSample, out byte[] pcm))
            {
                return false;
            }

            int hr = CoInitializeEx(IntPtr.Zero, CoinitMultithreaded);
            bool initialized = hr >= 0;
            int blockAlign = channels * bitsPerSample / 8;
            if (blockAlign <= 0)
            {
                return false;
            }

            int totalFrames = pcm.Length / blockAlign;

            try
            {
                object enumeratorObject = new MMDeviceEnumerator();
                var enumerator = (IMMDeviceEnumerator)enumeratorObject;

                if (enumerator.GetDefaultAudioEndpoint(0, 0, out IMMDevice device) != 0)
                {
                    return false;
                }

                Guid iidAudioClient = typeof(IAudioClient).GUID;
                if (device.Activate(ref iidAudioClient, ClsCtxAll, IntPtr.Zero, out object clientObject) != 0)
                {
                    return false;
                }

                var client = (IAudioClient)clientObject;

                IntPtr format = BuildFormat(formatTag, channels, sampleRate, bitsPerSample, blockAlign);
                try
                {
                    int flags = StreamFlagsAutoConvert | StreamFlagsSrcDefault;
                    if (client.Initialize(0, flags, BufferDuration, 0, format, IntPtr.Zero) != 0)
                    {
                        return false;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(format);
                }

                if (client.GetBufferSize(out uint bufferFrames) != 0)
                {
                    return false;
                }

                Guid iidRender = typeof(IAudioRenderClient).GUID;
                if (client.GetService(ref iidRender, out object renderObject) != 0)
                {
                    return false;
                }

                var render = (IAudioRenderClient)renderObject;

                if (client.Start() != 0)
                {
                    return false;
                }

                int writtenFrames = 0;
                while (writtenFrames < totalFrames)
                {
                    if (client.GetCurrentPadding(out uint padding) != 0)
                    {
                        break;
                    }

                    uint available = bufferFrames - padding;
                    if (available == 0)
                    {
                        Thread.Sleep(5);
                        continue;
                    }

                    uint want = (uint)Math.Min(available, (uint)(totalFrames - writtenFrames));
                    if (render.GetBuffer(want, out IntPtr buffer) != 0 || buffer == IntPtr.Zero)
                    {
                        break;
                    }

                    Marshal.Copy(pcm, writtenFrames * blockAlign, buffer, (int)(want * blockAlign));
                    render.ReleaseBuffer(want, 0);
                    writtenFrames += (int)want;

                    // 控制缓冲填充速度，避免一次写满后长时间等待
                    if (available <= want)
                    {
                        Thread.Sleep(5);
                    }
                }

                // 等待剩余数据播完
                for (int wait = 0; wait < 100; wait++)
                {
                    if (client.GetCurrentPadding(out uint padding) != 0 || padding == 0)
                    {
                        break;
                    }

                    Thread.Sleep(10);
                }

                client.Stop();
                return true;
            }
            finally
            {
                if (initialized)
                {
                    CoUninitialize();
                }
            }
        }

        private static IntPtr BuildFormat(
            short formatTag, short channels, int sampleRate, short bitsPerSample, int blockAlign)
        {
            IntPtr format = Marshal.AllocHGlobal(18);
            Marshal.WriteInt16(format, 0, formatTag);
            Marshal.WriteInt16(format, 2, channels);
            Marshal.WriteInt32(format, 4, sampleRate);
            Marshal.WriteInt32(format, 8, sampleRate * blockAlign);
            Marshal.WriteInt16(format, 12, (short)blockAlign);
            Marshal.WriteInt16(format, 14, bitsPerSample);
            Marshal.WriteInt16(format, 16, 0);
            return format;
        }

        /// <summary>读取 PCM WAV 的格式与采样数据。</summary>
        private static bool TryReadWave(
            string path,
            out short formatTag,
            out short channels,
            out int sampleRate,
            out short bitsPerSample,
            out byte[] pcm)
        {
            formatTag = 0;
            channels = 0;
            sampleRate = 0;
            bitsPerSample = 0;
            pcm = Array.Empty<byte>();

            if (!File.Exists(path))
            {
                return false;
            }

            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length < 44
                || System.Text.Encoding.ASCII.GetString(bytes, 0, 4) != "RIFF"
                || System.Text.Encoding.ASCII.GetString(bytes, 8, 4) != "WAVE")
            {
                return false;
            }

            bool hasFormat = false;
            bool hasData = false;
            int position = 12;

            while (position + 8 <= bytes.Length)
            {
                string id = System.Text.Encoding.ASCII.GetString(bytes, position, 4);
                int size = BitConverter.ToInt32(bytes, position + 4);
                if (size < 0 || position + 8 + size > bytes.Length)
                {
                    break;
                }

                if (id == "fmt ")
                {
                    formatTag = BitConverter.ToInt16(bytes, position + 8);
                    channels = BitConverter.ToInt16(bytes, position + 10);
                    sampleRate = BitConverter.ToInt32(bytes, position + 12);
                    bitsPerSample = BitConverter.ToInt16(bytes, position + 22);
                    hasFormat = true;
                }
                else if (id == "data")
                {
                    pcm = new byte[size];
                    Array.Copy(bytes, position + 8, pcm, 0, size);
                    hasData = true;
                }

                position += 8 + size;
                if ((size & 1) != 0)
                {
                    position++;
                }
            }

            return hasFormat && hasData && formatTag == 1 && bitsPerSample is 8 or 16
                && channels > 0 && sampleRate > 0;
        }

        [DllImport("ole32.dll")]
        private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

        [DllImport("ole32.dll")]
        private static extern void CoUninitialize();

        [ComImport]
        [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumerator
        {
        }

        [ComImport]
        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);

            int GetDefaultAudioEndpoint(
                int dataFlow, int role, out IMMDevice endpoint);
        }

        [ComImport]
        [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            int Activate(
                ref Guid iid,
                int clsCtx,
                IntPtr activationParams,
                [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        }

        [ComImport]
        [Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioClient
        {
            int Initialize(
                int shareMode,
                int streamFlags,
                long bufferDuration,
                long periodicity,
                IntPtr format,
                IntPtr audioSessionGuid);

            int GetBufferSize(out uint bufferFrameCount);

            int GetStreamLatency(out long latency);

            int GetCurrentPadding(out uint padding);

            int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);

            int GetMixFormat(out IntPtr deviceFormat);

            int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);

            int Start();

            int Stop();

            int Reset();

            int SetEventHandle(IntPtr eventHandle);

            int GetService(
                ref Guid iid,
                [MarshalAs(UnmanagedType.IUnknown)] out object service);
        }

        [ComImport]
        [Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioRenderClient
        {
            int GetBuffer(uint numFramesRequested, out IntPtr data);

            int ReleaseBuffer(uint numFramesWritten, uint flags);
        }
    }
}
