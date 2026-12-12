using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 文件保护：微过滤器已合并进主驱动 WindowsPowerToolsDriver，这里只负责通过主驱动的
    /// 控制设备（\\.\WindowsPowerTools）下发受保护路径（NT 设备路径），
    /// 由驱动拒绝删除 / 重命名 / 写入等操作。
    /// </summary>
    internal static class FileFilterService
    {
        /// <summary>主驱动控制设备（与进程管理共用）。</summary>
        private const string DevicePath = @"\\.\WindowsPowerTools";

        // CTL_CODE(FILE_DEVICE_UNKNOWN, 0x81x, METHOD_BUFFERED, FILE_ANY_ACCESS)
        private const uint IoctlAddPath = 0x00222040;      // 0x810
        private const uint IoctlRemovePath = 0x00222044;   // 0x811
        private const uint IoctlClearPaths = 0x00222048;   // 0x812
        private const uint IoctlQueryCount = 0x0022204C;   // 0x813
        private const uint IoctlOccupy = 0x002220A0;       // 0x828
        private const uint IoctlRelease = 0x002220A4;      // 0x829

        /// <summary>霸占请求里的「目标是目录」标记（与驱动 WPT_FILE_FLAG_DIRECTORY 一致）。</summary>
        private const uint FlagDirectory = 0x100;

        private const uint GenericRead = 0x80000000;
        private const uint GenericWrite = 0x40000000;
        private const uint FileShareReadWrite = 0x00000003;
        private const uint OpenExisting = 3;

        /// <summary>文件保护方式。</summary>
        public enum ProtectMode
        {
            /// <summary>过滤器：驱动在 I/O 回调里按权限位拒绝操作。</summary>
            Filter,

            /// <summary>内核霸占：驱动以受限共享模式常驻持有句柄。</summary>
            Occupy,
        }

        /// <summary>要拦截的操作（与驱动 WPT_FILE_PERM_* 一致）。</summary>
        [Flags]
        public enum ProtectPermissions
        {
            None = 0,
            Read = 0x1,
            Write = 0x2,
            Delete = 0x4,
            Rename = 0x8,

            /// <summary>默认：写、删除、重命名（允许读取）。</summary>
            Default = Write | Delete | Rename,
        }

        public enum LoadState
        {
            Success,
            AlreadyRunning,
            Unsupported,
            NotBuilt,
            DriverOutdated,
            Failed,
        }

        /// <summary>发布目录中的驱动路径（与主驱动相同）。</summary>
        public static string ExpectedDriverPath => DriverLoadService.ExpectedDriverPath;

        /// <summary>
        /// 文件保护是否可用：主驱动已加载且文件保护 IOCTL 可执行。
        /// 旧版驱动（微过滤器未合并）这里返回 false。
        /// </summary>
        public static bool IsRunning() =>
            Send(IoctlQueryCount, Array.Empty<byte>(), sizeof(uint), out _, out _);

        /// <summary>
        /// 按需加载文件保护：主驱动未运行时先加载主驱动，成功后把已保存的保护路径重新下发给驱动。
        /// </summary>
        public static LoadState EnsureLoaded(out int errorCode, out string errorMessage)
        {
            errorCode = 0;
            errorMessage = string.Empty;

            if (!DriverClient.IsWindows10OrLater)
            {
                return LoadState.Unsupported;
            }

            if (IsRunning())
            {
                ReapplySavedPaths();
                return LoadState.AlreadyRunning;
            }

            DriverLoadService.LoadState state = DriverLoadService.Load(
                out errorCode, out errorMessage);
            switch (state)
            {
                case DriverLoadService.LoadState.Success:
                case DriverLoadService.LoadState.AlreadyRunning:
                    break;

                case DriverLoadService.LoadState.Unsupported:
                    return LoadState.Unsupported;

                case DriverLoadService.LoadState.NotBuilt:
                    return LoadState.NotBuilt;

                default:
                    return LoadState.Failed;
            }

            // 主驱动已运行但文件保护 IOCTL 不可用：可能是旧版驱动（微过滤器未合并），
            // 也可能是本版本微过滤器注册失败。旧版驱动自动卸载后按当前版本重新加载一次。
            if (!IsRunning())
            {
                if (state == DriverLoadService.LoadState.AlreadyRunning &&
                    DriverLoadService.Stop(out _, out _) == DriverLoadService.StopState.Success)
                {
                    AppLog.Operation("文件保护：检测到旧版驱动，已自动卸载并重新加载");
                    state = DriverLoadService.Load(out errorCode, out errorMessage);

                    bool loaded = state is DriverLoadService.LoadState.Success
                        or DriverLoadService.LoadState.AlreadyRunning;
                    if (loaded && IsRunning())
                    {
                        ReapplySavedPaths();
                        return LoadState.Success;
                    }
                }

                AppLog.Error("文件保护：主驱动已运行但文件保护 IOCTL 不可用（旧驱动或微过滤器注册失败）");
                return LoadState.DriverOutdated;
            }

            ReapplySavedPaths();
            return LoadState.Success;
        }

        // ------------------------------------------------------------------
        // 保护路径
        // ------------------------------------------------------------------

        /// <summary>路径是否受保护（等于保护项或位于受保护文件夹之下）。</summary>
        public static bool IsPathProtected(string path)
        {
            string candidate = NormalizeUserPath(path);

            foreach (ProtectedPathRule rule in AppSettings.ProtectedFileRules)
            {
                string protectedPath = NormalizeUserPath(rule.Path);
                if (protectedPath.Length == 0)
                {
                    continue;
                }

                if (candidate.Equals(protectedPath, StringComparison.OrdinalIgnoreCase) ||
                    candidate.StartsWith(protectedPath + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 返回阻止该路径的最具体保护项（路径本身或最近的受保护祖先文件夹）；
        /// 未受保护时返回 null。
        /// </summary>
        public static string? FindProtectingPath(string path)
        {
            string candidate = NormalizeUserPath(path);
            string? best = null;
            int bestLength = -1;

            foreach (ProtectedPathRule rule in AppSettings.ProtectedFileRules)
            {
                string protectedPath = NormalizeUserPath(rule.Path);
                if (protectedPath.Length == 0)
                {
                    continue;
                }

                if (candidate.Equals(protectedPath, StringComparison.OrdinalIgnoreCase) ||
                    candidate.StartsWith(protectedPath + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    if (protectedPath.Length > bestLength)
                    {
                        best = rule.Path;
                        bestLength = protectedPath.Length;
                    }
                }
            }

            return best;
        }

        /// <summary>路径本身是否正好是保护项（用于判断能否单独取消保护）。</summary>
        public static bool IsExactProtectedPath(string path)
        {
            string normalized = NormalizeUserPath(path);
            return AppSettings.ProtectedFileRules.Any(
                rule => NormalizeUserPath(rule.Path).Equals(normalized, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>路径对应的保护规则；未登记时返回 null。</summary>
        public static ProtectedPathRule? FindRule(string path)
        {
            string normalized = NormalizeUserPath(path);
            return AppSettings.ProtectedFileRules.FirstOrDefault(
                rule => NormalizeUserPath(rule.Path).Equals(normalized, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// 保护一个文件或文件夹（过滤器或内核霸占），成功后写入设置持久化。
        /// 同一路径切换方式时先清掉另一种，避免残留过滤规则或霸占句柄。
        /// </summary>
        public static bool ProtectPath(
            string path,
            ProtectMode mode,
            ProtectPermissions permissions,
            out int errorCode,
            out string errorMessage)
        {
            errorCode = 0;
            errorMessage = string.Empty;

            int bits = (int)permissions & ProtectedPathRule.AllPermissions;
            if (bits == 0)
            {
                errorCode = 87;
                errorMessage = "至少需要选择一项要拦截的操作";
                return false;
            }

            string normalized = NormalizeUserPath(path);

            // 清理同一路径上另一种方式的残留（切模式 / 改权限都重新下发）
            RemoveFromDriver(normalized);

            bool ok = mode == ProtectMode.Occupy
                ? SendOccupyRequest(IoctlOccupy, normalized, (uint)bits, out errorCode, out errorMessage)
                : SendProtectPath(normalized, bits, out errorCode, out errorMessage);

            if (!ok)
            {
                return false;
            }

            AppSettings.SetProtectedFileRule(
                normalized,
                mode == ProtectMode.Occupy ? ProtectedPathRule.ModeOccupy : ProtectedPathRule.ModeFilter,
                bits);
            return true;
        }

        /// <summary>取消保护一个文件或文件夹（过滤器与霸占同时清理），成功后从设置中移除。</summary>
        public static bool UnprotectPath(string path, out int errorCode, out string errorMessage)
        {
            errorCode = 0;
            errorMessage = string.Empty;

            string normalized = NormalizeUserPath(path);
            if (!AppSettings.ProtectedFileRules.Any(
                    rule => NormalizeUserPath(rule.Path).Equals(normalized, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            RemoveFromDriver(normalized);
            AppSettings.RemoveProtectedFileRule(normalized);
            return true;
        }

        /// <summary>清除全部文件保护（过滤器规则 + 霸占句柄）。</summary>
        public static void ClearProtection()
        {
            if (IsRunning())
            {
                Send(IoctlClearPaths, Array.Empty<byte>(), 0, out _, out _);
            }

            AppSettings.ClearProtectedFileRules();
        }

        /// <summary>把设置中保存的保护规则重新下发给驱动（驱动重新加载后恢复保护）。</summary>
        public static void ReapplySavedPaths()
        {
            // 取快照：下发过程中界面可能同时增删保护项
            ProtectedPathRule[] rules = AppSettings.ProtectedFileRules.ToArray();
            foreach (ProtectedPathRule rule in rules)
            {
                if (rule.Mode == ProtectedPathRule.ModeOccupy)
                {
                    SendOccupyRequest(IoctlOccupy, rule.Path, (uint)rule.Permissions, out _, out _);
                }
                else
                {
                    SendProtectPath(rule.Path, rule.Permissions, out _, out _);
                }
            }
        }

        /// <summary>把同一路径从驱动的过滤器列表与霸占列表中都移除（驱动未加载时静默失败）。</summary>
        private static void RemoveFromDriver(string userPath)
        {
            SendPath(IoctlRemovePath, userPath, out _, out _);
            SendOccupyRequest(IoctlRelease, userPath, 0, out _, out _);
        }

        private static string NormalizeUserPath(string path)
        {
            try
            {
                return Path.GetFullPath(path).TrimEnd('\\');
            }
            catch
            {
                return path.TrimEnd('\\');
            }
        }

        /// <summary>把 Win32 路径转换成驱动使用的 NT 设备路径（C:\x → \Device\HarddiskVolumeN\x）。</summary>
        internal static bool TryToNtPath(string userPath, out string ntPath)
        {
            ntPath = string.Empty;

            string full;
            try
            {
                full = Path.GetFullPath(userPath);
            }
            catch
            {
                return false;
            }

            string? root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':')
            {
                return false;
            }

            var device = new StringBuilder(1024);
            if (QueryDosDeviceW(root[..2], device, device.Capacity) == 0)
            {
                return false;
            }

            ntPath = device + full.Substring(root.Length - 1);
            if (ntPath.Length > 1)
            {
                ntPath = ntPath.TrimEnd('\\');
            }

            return ntPath.Length > 0;
        }

        private static bool SendPath(
            uint ioctl, string userPath, out int errorCode, out string errorMessage)
        {
            errorCode = 0;
            errorMessage = string.Empty;

            if (!TryToNtPath(userPath, out string ntPath))
            {
                errorCode = 3;
                errorMessage = "无法解析路径对应的卷设备";
                return false;
            }

            byte[] pathBytes = Encoding.Unicode.GetBytes(ntPath);
            byte[] input = new byte[4 + pathBytes.Length + 2];
            BitConverter.TryWriteBytes(input.AsSpan(0, 4), (uint)ntPath.Length);
            Buffer.BlockCopy(pathBytes, 0, input, 4, pathBytes.Length);

            return Send(ioctl, input, 0, out errorCode, out errorMessage);
        }

        /// <summary>下发「添加保护路径 + 权限位」（PathChars + Permissions + 路径）。</summary>
        private static bool SendProtectPath(
            string userPath, int permissions, out int errorCode, out string errorMessage)
        {
            if (!TryToNtPath(userPath, out string ntPath))
            {
                errorCode = 3;
                errorMessage = "无法解析路径对应的卷设备";
                return false;
            }

            byte[] pathBytes = Encoding.Unicode.GetBytes(ntPath);
            byte[] input = new byte[8 + pathBytes.Length + 2];
            BitConverter.TryWriteBytes(input.AsSpan(0, 4), (uint)ntPath.Length);
            BitConverter.TryWriteBytes(
                input.AsSpan(4, 4), (uint)(permissions & ProtectedPathRule.AllPermissions));
            Buffer.BlockCopy(pathBytes, 0, input, 8, pathBytes.Length);

            return Send(IoctlAddPath, input, 0, out errorCode, out errorMessage);
        }

        /// <summary>下发内核霸占 / 释放（PathChars + Flags + 路径）。</summary>
        private static bool SendOccupyRequest(
            uint ioctl,
            string userPath,
            uint permissions,
            out int errorCode,
            out string errorMessage)
        {
            errorCode = 0;
            errorMessage = string.Empty;

            if (!TryToNtPath(userPath, out string ntPath))
            {
                errorCode = 3;
                errorMessage = "无法解析路径对应的卷设备";
                return false;
            }

            uint flags = permissions & (uint)ProtectedPathRule.AllPermissions;
            if (Directory.Exists(userPath))
            {
                flags |= FlagDirectory;
            }

            byte[] pathBytes = Encoding.Unicode.GetBytes(ntPath);
            byte[] input = new byte[8 + pathBytes.Length + 2];
            BitConverter.TryWriteBytes(input.AsSpan(0, 4), (uint)ntPath.Length);
            BitConverter.TryWriteBytes(input.AsSpan(4, 4), flags);
            Buffer.BlockCopy(pathBytes, 0, input, 8, pathBytes.Length);

            return Send(ioctl, input, 0, out errorCode, out errorMessage);
        }

        private static bool Send(
            uint ioctl,
            byte[] input,
            int outputSize,
            out int errorCode,
            out string errorMessage)
        {
            errorCode = 0;
            errorMessage = string.Empty;

            nint device = CreateFileW(
                DevicePath, GenericRead | GenericWrite, FileShareReadWrite, 0, OpenExisting, 0, 0);
            if (device == 0 || device == -1)
            {
                errorCode = Marshal.GetLastWin32Error();
                errorMessage = new Win32Exception(errorCode).Message;
                return false;
            }

            try
            {
                byte[] output = outputSize > 0 ? new byte[outputSize] : Array.Empty<byte>();
                bool ok = DeviceIoControl(
                    device,
                    ioctl,
                    input,
                    input.Length,
                    output,
                    output.Length,
                    out _,
                    IntPtr.Zero);
                if (!ok)
                {
                    errorCode = Marshal.GetLastWin32Error();
                    errorMessage = new Win32Exception(errorCode).Message;
                    return false;
                }

                return true;
            }
            finally
            {
                CloseHandle(device);
            }
        }

        // ------------------------------------------------------------------
        // Win32
        // ------------------------------------------------------------------

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint CreateFileW(
            string fileName,
            uint desiredAccess,
            uint shareMode,
            nint securityAttributes,
            uint creationDisposition,
            uint flagsAndAttributes,
            nint templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(
            nint device,
            uint ioControlCode,
            byte[]? inBuffer,
            int inBufferSize,
            byte[]? outBuffer,
            int outBufferSize,
            out int bytesReturned,
            nint overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(nint handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint QueryDosDeviceW(string deviceName, StringBuilder targetPath, int maxLength);
    }
}
