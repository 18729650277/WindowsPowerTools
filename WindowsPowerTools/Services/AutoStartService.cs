using System;
using System.Diagnostics;
using Microsoft.Win32;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 开机自启动：注册计划任务（登录时触发、最高权限），而不是写 Run 项。
    /// Run 项在「管理员批准模式」下会弹 UAC 确认，无人点「是」导致自启动失败；
    /// 计划任务勾选「使用最高权限运行」后，管理员账号登录时会静默提升启动。
    /// </summary>
    internal static class AutoStartService
    {
        /// <summary>计划任务名称（任务计划程序里显示的名字）。</summary>
        private const string TaskName = "Windows Power Tools";

        /// <summary>旧版本写入的 Run 项，启用 / 停用时会一并清理。</summary>
        private const string RunKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

        private const string ValueName = "Windows Power Tools";

        /// <summary>计划任务是否存在。</summary>
        public static bool IsEnabled => TaskExists();

        /// <summary>
        /// 把旧版 Run 项迁移成计划任务：默认自启动开关不会自己重写，
        /// 由设置页加载时调用一次，避免老用户一直保留会弹 UAC 的 Run 项。
        /// </summary>
        public static void MigrateIfNeeded()
        {
            if (TaskExists() || !LegacyRunEntryExists())
            {
                return;
            }

            if (SetEnabled(true))
            {
                AppLog.Operation("开机自启动：已从 Run 项迁移为计划任务");
            }
        }

        /// <summary>启用 / 停用开机自启动。返回 false 表示注册失败（通常是缺少管理员权限）。</summary>
        public static bool SetEnabled(bool enabled)
        {
            try
            {
                if (enabled)
                {
                    string exePath = Environment.ProcessPath ?? string.Empty;
                    if (exePath.Length == 0)
                    {
                        return false;
                    }

                    bool registered = RunSchtasks(
                        "/Create",
                        "/F",
                        "/TN", TaskName,
                        "/TR", $"\"{exePath}\" --startup",
                        "/SC", "ONLOGON",
                        "/RL", "HIGHEST");

                    if (!registered)
                    {
                        AppLog.Error("设置开机自启动失败：计划任务注册被拒绝（需要管理员权限）");
                        return false;
                    }

                    // 迁移后不再需要 Run 项，否则登录时仍会弹 UAC
                    RemoveLegacyRunEntries();
                    return true;
                }

                bool removed = !TaskExists()
                               || RunSchtasks("/Delete", "/F", "/TN", TaskName);
                if (!removed)
                {
                    AppLog.Error("停用开机自启动失败：计划任务删除被拒绝");
                    return false;
                }

                RemoveLegacyRunEntries();
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Error($"设置开机自启动失败（{enabled}）：" + ex.Message);
                return false;
            }
        }

        private static bool TaskExists() =>
            RunSchtasks("/Query", "/TN", TaskName);

        private static bool RunSchtasks(params string[] arguments)
        {
            var startInfo = new ProcessStartInfo("schtasks.exe")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            };

            foreach (string argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            using Process? process = Process.Start(startInfo);
            if (process is null)
            {
                return false;
            }

            if (!process.WaitForExit(15000))
            {
                try
                {
                    process.Kill();
                }
                catch
                {
                    // 忽略：超时后尽力结束进程
                }

                return false;
            }

            return process.ExitCode == 0;
        }

        private static bool LegacyRunEntryExists() =>
            HasRunValue(Registry.LocalMachine) || HasRunValue(Registry.CurrentUser);

        private static bool HasRunValue(RegistryKey root)
        {
            try
            {
                using RegistryKey? key = root.OpenSubKey(RunKeyPath);
                return key?.GetValue(ValueName) is string value && value.Length > 0;
            }
            catch
            {
                return false;
            }
        }

        private static void RemoveLegacyRunEntries()
        {
            DeleteRunValue(Registry.LocalMachine);
            DeleteRunValue(Registry.CurrentUser);
        }

        private static void DeleteRunValue(RegistryKey root)
        {
            try
            {
                using RegistryKey? key = root.OpenSubKey(RunKeyPath, writable: true);
                key?.DeleteValue(ValueName, throwOnMissingValue: false);
            }
            catch
            {
                // 忽略：清理旧项失败不影响计划任务
            }
        }
    }
}
