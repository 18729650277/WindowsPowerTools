using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 「文件右键强制删除」：在 HKCU 下维护资源管理器右键菜单，
    /// 并通过 <c>--force-delete &lt;路径&gt;</c> 命令行执行内核级强制删除。
    /// </summary>
    internal static class FileContextMenuService
    {
        /// <summary>启动参数：强制删除指定文件。</summary>
        public const string ForceDeleteSwitch = "--force-delete";

        private const string ShellKeyPath = @"Software\Classes\*\shell\WindowsPowerToolsForceDelete";

        private static bool _applied;
        private static bool _lastEnabled;
        private static string? _lastText;

        // 多选时资源管理器会同时拉起多个进程，用互斥量选出协调者并把路径汇总到一个窗口
        private static Mutex? _forceDeleteCollectMutex;
        private static string CollectFolder =>
            Path.Combine(Path.GetTempPath(), "WindowsPowerTools.ForceDelete");

        /// <summary>按当前设置与语言同步右键菜单（幂等，可重复调用）。</summary>
        public static void Apply()
        {
            // 强制删除依赖内核驱动：只有高级模式 + 开关同时打开才注册右键菜单
            bool enabled = AppSettings.AdvancedMode && AppSettings.ForceDeleteContextMenuEnabled;
            string text = Localization.T("ForceDeleteMenuText");

            if (_applied && _lastEnabled == enabled && _lastText == text)
            {
                return;
            }

            try
            {
                if (!enabled)
                {
                    Registry.CurrentUser.DeleteSubKeyTree(ShellKeyPath, throwOnMissingSubKey: false);
                }
                else
                {
                    string exePath = Environment.ProcessPath
                        ?? Path.Combine(AppContext.BaseDirectory, "WindowsPowerTools.exe");

                    using RegistryKey key = Registry.CurrentUser.CreateSubKey(ShellKeyPath);
                    key.SetValue(null, text);
                    key.SetValue("MUIVerb", text);
                    key.SetValue("Icon", $"\"{exePath}\",0");
                    // Player：多选时把全部选中项放进同一条命令行，便于一次确认批量删除
                    key.SetValue("MultiSelectModel", "Player");

                    using RegistryKey command = key.CreateSubKey("command");
                    command.SetValue(null, $"\"{exePath}\" {ForceDeleteSwitch} \"%1\"");
                }

                _applied = true;
                _lastEnabled = enabled;
                _lastText = text;
            }
            catch (Exception exception)
            {
                AppLog.Error("更新文件右键菜单失败", exception);
            }
        }

        /// <summary>从命令行参数中取出 <c>--force-delete</c> 后面的全部目标路径。</summary>
        public static bool TryGetForceDeleteTargets(string[] args, out List<string> paths)
        {
            paths = new List<string>();

            for (int index = 0; index < args.Length; index++)
            {
                if (!string.Equals(args[index], ForceDeleteSwitch, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                for (int next = index + 1; next < args.Length; next++)
                {
                    if (string.IsNullOrWhiteSpace(args[next]))
                    {
                        continue;
                    }

                    paths.Add(args[next]);
                }

                break;
            }

            return paths.Count > 0;
        }

        /// <summary>
        /// 汇总本次多选强制删除的全部路径：同时启动的多个助手进程只保留一个协调者，
        /// 其余进程把路径写入临时目录后直接退出，协调者等待片刻后一次性读取。
        /// 返回 null 表示当前进程不是协调者，应立即退出。
        /// </summary>
        public static List<string>? CollectForceDeletePaths(IEnumerable<string> ownPaths)
        {
            var own = new List<string>(ownPaths);
            string folder = CollectFolder;

            try
            {
                Directory.CreateDirectory(folder);
                CleanupStaleCollectFiles(folder);
                string ownFile = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".txt");
                string tempFile = ownFile + ".tmp";
                File.WriteAllLines(tempFile, own);
                // 原子落盘，避免协调者读到写了一半的文件
                File.Move(tempFile, ownFile);
            }
            catch
            {
                // 临时目录不可用时退化为单独处理本进程的路径
                return own;
            }

            bool isCoordinator;
            try
            {
                _forceDeleteCollectMutex = new Mutex(
                    true, @"Local\WindowsPowerTools.ForceDelete", out isCoordinator);
            }
            catch
            {
                return own;
            }

            if (!isCoordinator)
            {
                return null;
            }

            // 收集窗口：持续收取其他进程写入的路径，连续 300ms 没有新文件即认为收集完成（最多 2 秒）
            var collected = new List<string>();
            long deadline = Environment.TickCount64 + 2000;
            long lastSeen = Environment.TickCount64;

            while (Environment.TickCount64 < deadline)
            {
                bool found = false;
                try
                {
                    foreach (string file in Directory.EnumerateFiles(folder, "*.txt"))
                    {
                        found = true;
                        try
                        {
                            collected.AddRange(File.ReadAllLines(file));
                        }
                        catch
                        {
                            // 忽略读取失败的文件
                        }

                        try
                        {
                            File.Delete(file);
                        }
                        catch
                        {
                            // 下次启动时清理
                        }
                    }
                }
                catch
                {
                    break;
                }

                long now = Environment.TickCount64;
                if (found)
                {
                    lastSeen = now;
                }
                else if (now - lastSeen >= 300)
                {
                    break;
                }

                Thread.Sleep(50);
            }

            var result = new List<string>();
            foreach (string path in collected)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                if (!result.Exists(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase)))
                {
                    result.Add(path);
                }
            }

            if (result.Count == 0)
            {
                result.AddRange(own);
            }

            return result;
        }

        /// <summary>清理两分钟前的汇总临时文件，避免上次异常退出遗留的路径混入。</summary>
        private static void CleanupStaleCollectFiles(string folder)
        {
            try
            {
                DateTime cutoff = DateTime.UtcNow.AddMinutes(-2);
                foreach (string file in Directory.EnumerateFiles(folder, "*.txt"))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < cutoff)
                        {
                            File.Delete(file);
                        }
                    }
                    catch
                    {
                        // 忽略单个文件清理失败
                    }
                }
            }
            catch
            {
                // 目录不可访问时忽略
            }
        }

        /// <summary>把 DOS 路径（C:\...）转换成文件对象里保存的 NT 路径（\Device\HarddiskVolumeX\...）。</summary>
        internal static string? TryGetNtPath(string fullPath)
        {
            string root = Path.GetPathRoot(fullPath) ?? string.Empty;
            if (root.Length < 2 || root[1] != ':')
            {
                // 网络路径 / 设备路径暂不转换
                return null;
            }

            var device = new StringBuilder(1024);
            if (QueryDosDeviceW(root.Substring(0, 2), device, (uint)device.Capacity) == 0)
            {
                return null;
            }

            return device + fullPath.Substring(2);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint QueryDosDeviceW(string deviceName, StringBuilder targetPath, uint maxChars);
    }
}
