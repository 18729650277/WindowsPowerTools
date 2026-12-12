using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading.Tasks;

namespace WindowsPowerTools.Services
{
    /// <summary>Windows 激活状态。</summary>
    internal enum ActivationState
    {
        /// <summary>无法判断。</summary>
        Unknown,

        /// <summary>未激活。</summary>
        Inactive,

        /// <summary>已激活，但有到期时间。</summary>
        Expiring,

        /// <summary>永久激活。</summary>
        Permanent,
    }

    /// <summary>一次激活状态查询的结果：状态 + 展示用详情文本。</summary>
    internal readonly record struct ActivationStatus(ActivationState State, string Text);

    /// <summary>
    /// 调用 data\active 压缩包内的激活脚本：先解压到本地数据目录，
    /// 再用隐藏的 PowerShell 进程后台执行，实时回传标准输出 / 错误输出；
    /// 同一时间只允许一个任务运行。
    /// </summary>
    internal sealed class WindowsActivationService
    {
        public static WindowsActivationService Instance { get; } = new();

        private readonly object _gate = new();
        private readonly StringBuilder _log = new();
        private Process? _process;

        /// <summary>新增一行输出（可能来自后台线程，订阅方需自行切回 UI 线程）。</summary>
        public event Action<string>? LineAppended;

        /// <summary>进程结束；参数表示是否成功（退出码为 0）。</summary>
        public event Action<bool>? Completed;

        /// <summary>是否有激活任务正在运行。</summary>
        public bool IsRunning
        {
            get
            {
                lock (_gate)
                {
                    return _process is { HasExited: false };
                }
            }
        }

        /// <summary>已累积的完整输出，供新打开的窗口回放。</summary>
        public string Log
        {
            get
            {
                lock (_gate)
                {
                    return _log.ToString();
                }
            }
        }

        public void ClearLog()
        {
            lock (_gate)
            {
                _log.Clear();
            }
        }

        /// <summary>
        /// 启动激活脚本。<paramref name="baseName"/> 不含扩展名，
        /// 依次在 include 下查找同名 .cmd / .ps1；<paramref name="arguments"/> 为脚本参数。
        /// </summary>
        public bool Start(string baseName, string arguments, out string error)
        {
            error = string.Empty;

            if (IsRunning)
            {
                error = Localization.T("ActivationRunning");
                return false;
            }

            string? scriptPath = ResolveScriptPath(baseName);
            if (scriptPath is null)
            {
                error = string.Format(Localization.T("ActivationScriptMissing"), baseName);
                return false;
            }

            try
            {
                var startInfo = new ProcessStartInfo("powershell.exe")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    WorkingDirectory = Path.GetDirectoryName(scriptPath) ?? AppContext.BaseDirectory,
                };

                string escapedPath = scriptPath.Replace("'", "''");
                string escapedArguments = arguments.Replace("'", "''");
                string command =
                    "try{[Console]::OutputEncoding=[System.Text.Encoding]::UTF8}catch{}; " +
                    "$OutputEncoding=[System.Text.Encoding]::UTF8; " +
                    $"& '{escapedPath}'" +
                    (string.IsNullOrEmpty(escapedArguments) ? string.Empty : $" '{escapedArguments}'");

                // 用 ArgumentList 交由运行时转义，避免路径 / 参数中的引号被破坏
                startInfo.ArgumentList.Add("-NoProfile");
                startInfo.ArgumentList.Add("-ExecutionPolicy");
                startInfo.ArgumentList.Add("Bypass");
                startInfo.ArgumentList.Add("-Command");
                startInfo.ArgumentList.Add(command);

                var process = new Process
                {
                    StartInfo = startInfo,
                    EnableRaisingEvents = true,
                };

                process.OutputDataReceived += (_, e) => AppendLine(e.Data);
                process.ErrorDataReceived += (_, e) => AppendLine(e.Data);
                process.Exited += (_, _) => OnProcessExited(process);

                lock (_gate)
                {
                    _process = process;
                }

                if (!process.Start())
                {
                    lock (_gate)
                    {
                        _process = null;
                    }

                    error = string.Format(Localization.T("ActivationStartFailed"), "Process.Start 返回 false");
                    return false;
                }

                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                // 关闭标准输入：脚本若等待按键 / 输入，会立即读到 EOF 而不会挂起
                process.StandardInput.Close();
                return true;
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    _process = null;
                }

                error = string.Format(Localization.T("ActivationStartFailed"), ex.Message);
                return false;
            }
        }

        private void AppendLine(string? line)
        {
            if (string.IsNullOrEmpty(line))
            {
                return;
            }

            lock (_gate)
            {
                _log.AppendLine(line);
            }

            LineAppended?.Invoke(line);
        }

        private void OnProcessExited(Process process)
        {
            bool success;
            try
            {
                // 进程已退出：确保异步输出全部读完
                process.WaitForExit();
                success = process.ExitCode == 0;
            }
            catch
            {
                success = false;
            }
            finally
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_process, process))
                    {
                        _process = null;
                    }
                }

                process.Dispose();
            }

            Completed?.Invoke(success);
        }

        /// <summary>
        /// 查询当前 Windows 的激活状态（在后台线程执行，不阻塞 UI）。
        /// 通过 WMI 的 SoftwareLicensingProduct 读取，不调用 slmgr.vbs，避免触发系统的 VBScript 弃用提示。
        /// </summary>
        public Task<ActivationStatus> CheckStatusAsync() => Task.Run(CheckStatus);

        private static ActivationStatus CheckStatus()
        {
            string text;
            string errorText;
            try
            {
                var startInfo = new ProcessStartInfo("powershell.exe")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };

                // LicenseStatus：0=未授权，1=已授权，2~6=宽限期/通知状态
                // GracePeriodRemaining：已授权且为 0 表示永久激活，大于 0 表示剩余分钟数（如 KMS）
                string script =
                    "$app='55c92734-d682-4d71-983e-d6ec3f16059f'; " +
                    "$all=Get-CimInstance -ClassName SoftwareLicensingProduct -Filter \"PartialProductKey is not null\"; " +
                    "$all=$all | Where-Object { \"$($_.ApplicationId)\" -eq $app }; " +
                    "$p=$all | Where-Object { $_.LicenseStatus -eq 1 } | Select-Object -First 1; " +
                    "if(-not $p){$p=$all | Select-Object -First 1}; " +
                    "if($p){ '{0}|{1}|{2}' -f $p.LicenseStatus,[int64]$p.GracePeriodRemaining,$p.Name } else { 'NONE|0|' }";

                startInfo.ArgumentList.Add("-NoProfile");
                startInfo.ArgumentList.Add("-ExecutionPolicy");
                startInfo.ArgumentList.Add("Bypass");
                startInfo.ArgumentList.Add("-Command");
                startInfo.ArgumentList.Add(script);

                using var process = new Process { StartInfo = startInfo };
                process.Start();

                Task<string> outputTask = process.StandardOutput.ReadToEndAsync();
                Task<string> errorTask = process.StandardError.ReadToEndAsync();
                process.WaitForExit();

                text = outputTask.Result.Trim();
                errorText = errorTask.Result.Trim();
            }
            catch (Exception ex)
            {
                return new ActivationStatus(ActivationState.Unknown, ex.Message);
            }

            string[] parts = text.Split(new[] { '|' }, 3);
            if (parts.Length < 3 || !int.TryParse(parts[0], out int licenseStatus))
            {
                return new ActivationStatus(ActivationState.Unknown, parts[0] == "NONE" ? string.Empty : errorText);
            }

            long graceMinutes = long.TryParse(parts[1], out long minutes) ? minutes : 0;
            string name = parts[2].Trim();

            ActivationState state;
            if (licenseStatus != 1)
            {
                state = ActivationState.Inactive;
            }
            else if (graceMinutes > 0)
            {
                state = ActivationState.Expiring;
            }
            else
            {
                state = ActivationState.Permanent;
            }

            string detail = name;
            if (state == ActivationState.Expiring)
            {
                long days = (graceMinutes + 1439) / 1440;
                string remaining = string.Format(Localization.T("ActivationRemainingDays"), days);
                detail = string.IsNullOrEmpty(name) ? remaining : $"{name} · {remaining}";
            }

            return new ActivationStatus(state, detail);
        }

        /// <summary>脚本解压目录缓存；null 表示尚未成功解压。</summary>
        private static readonly object ScriptGate = new();
        private static string? _scriptsDirectory;

        private static string? ResolveScriptPath(string baseName)
        {
            string? directory = EnsureScriptDirectory();
            if (directory is null)
            {
                return null;
            }

            string cmd = Path.Combine(directory, baseName + ".cmd");
            if (File.Exists(cmd))
            {
                return cmd;
            }

            string ps1 = Path.Combine(directory, baseName + ".ps1");
            if (File.Exists(ps1))
            {
                return ps1;
            }

            return null;
        }

        /// <summary>
        /// 把随程序分发的 data\active（无密码 ZIP）解压到
        /// %LOCALAPPDATA%\WindowsPowerTools\active，并返回脚本目录。
        /// 压缩包大小 / 修改时间变化时重新解压。
        /// </summary>
        private static string? EnsureScriptDirectory()
        {
            lock (ScriptGate)
            {
                if (_scriptsDirectory is not null)
                {
                    return _scriptsDirectory;
                }

                try
                {
                    string archive = Path.Combine(AppContext.BaseDirectory, "data", "active");
                    if (!File.Exists(archive))
                    {
                        AppLog.Error($"激活脚本压缩包不存在：{archive}");
                        return _scriptsDirectory = null;
                    }

                    string target = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "WindowsPowerTools",
                        "active");

                    var info = new FileInfo(archive);
                    string stamp = $"{info.Length}|{info.LastWriteTimeUtc.Ticks}";
                    string stampFile = Path.Combine(target, ".stamp");
                    bool current = Directory.Exists(target) &&
                                   File.Exists(stampFile) &&
                                   File.ReadAllText(stampFile) == stamp;
                    if (!current)
                    {
                        if (Directory.Exists(target))
                        {
                            Directory.Delete(target, recursive: true);
                        }

                        Directory.CreateDirectory(target);
                        ZipFile.ExtractToDirectory(archive, target);
                        File.WriteAllText(stampFile, stamp);
                    }

                    return _scriptsDirectory = target;
                }
                catch (Exception ex)
                {
                    AppLog.Error("解压激活脚本失败", ex);
                    return null;
                }
            }
        }
    }
}
