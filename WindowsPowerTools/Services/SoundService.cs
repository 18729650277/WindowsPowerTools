using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 提示音播放：优先 WASAPI 轮询模式（不需要音频引擎对客户端进程的 PROCESS_DUP_HANDLE，
    /// 驱动 Ob 自我保护开启时也能出声），失败再回退 winmm PlaySound，最后回退低频 Beep。
    /// 播放统一放到后台线程，串行执行，避免阻塞界面。
    /// </summary>
    internal static class SoundService
    {
        private static readonly object PlayLock = new();

        /// <summary>播放 audio 目录下的提示音。</summary>
        public static void Play(string fileName, uint fallbackFrequency = 70)
        {
            string path = Path.Combine(AppContext.BaseDirectory, "audio", fileName);

            _ = Task.Run(() =>
            {
                try
                {
                    PlayCore(path, fallbackFrequency);
                }
                catch (Exception ex)
                {
                    AppLog.Error($"提示音播放异常：{ex.Message}");
                }
            });
        }

        private static void PlayCore(string path, uint fallbackFrequency)
        {
            if (!File.Exists(path))
            {
                AppLog.Error($"提示音不存在：{path}");
                FallbackBeep(fallbackFrequency);
                return;
            }

            // 串行播放，避免多段提示音相互打断
            lock (PlayLock)
            {
                if (WasapiSoundPlayer.TryPlay(path))
                {
                    AppLog.Debug($"提示音：{Path.GetFileName(path)}（WASAPI）");
                    return;
                }

                // 自我保护会阻止音频引擎访问本进程，改由不受保护的 rundll32 进程播放
                if (TryHelperProcess(path))
                {
                    AppLog.Debug($"提示音：{Path.GetFileName(path)}（辅助进程）");
                    return;
                }

                if (TryLegacy(path))
                {
                    AppLog.Debug($"提示音：{Path.GetFileName(path)}（winmm）");
                    return;
                }
            }

            FallbackBeep(fallbackFrequency);
        }

        /// <summary>
        /// 用 rundll32 在独立进程里加载 AntiCapture.dll 播放提示音：
        /// 该进程不受驱动自我保护限制，音画正常且不依赖 PROCESS_DUP_HANDLE。
        /// </summary>
        private static bool TryHelperProcess(string path)
        {
            try
            {
                string dll = Path.Combine(AppContext.BaseDirectory, "libs", "AntiCapture.dll");
                if (!File.Exists(dll))
                {
                    return false;
                }

                var startInfo = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, "rundll32.exe"),
                    Arguments = $"\"{dll}\",WptPlaySoundW \"{path}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };

                using Process? process = Process.Start(startInfo);
                return process is not null;
            }
            catch (Exception ex)
            {
                AppLog.Error($"提示音播放失败（辅助进程）：{ex.Message}");
                return false;
            }
        }

        private static bool TryLegacy(string path)
        {
            try
            {
                bool played = PlaySound(path, IntPtr.Zero, SndAsync | SndFilename | SndNoDefault);
                if (!played)
                {
                    AppLog.Error($"提示音播放失败（winmm）：{path}");
                }

                return played;
            }
            catch (Exception ex)
            {
                AppLog.Error($"提示音播放失败（winmm 异常）：{ex.Message}");
                return false;
            }
        }

        private static void FallbackBeep(uint frequency)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    Beep(frequency, 220);
                }
                catch
                {
                    // 没有可用音频设备时忽略
                }
            });
        }

        private const uint SndAsync = 0x0001;
        private const uint SndNoDefault = 0x0002;
        private const uint SndFilename = 0x00020000;

        [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
        private static extern bool PlaySound(string pszSound, IntPtr hmod, uint fdwSound);

        [DllImport("kernel32.dll")]
        private static extern bool Beep(uint dwFreq, uint dwDuration);
    }
}
