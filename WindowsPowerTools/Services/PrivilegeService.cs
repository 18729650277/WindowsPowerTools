using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 管理员身份检测与特权提升：检查当前进程是否以管理员（提升）身份运行；
    /// 若是，则启用进程令牌中的全部特权，并统计成功启用的数量。
    /// </summary>
    internal static class PrivilegeService
    {
        /// <summary>当前进程是否以管理员（提升）身份运行。</summary>
        public static bool IsElevated { get; private set; }

        /// <summary>令牌中的特权总数。</summary>
        public static int TotalCount { get; private set; }

        /// <summary>成功启用的特权数。</summary>
        public static int EnabledCount { get; private set; }

        /// <summary>成功启用的特权名称（如 SeDebugPrivilege），用于写入日志。</summary>
        public static List<string> EnabledNames { get; } = new();

        private const uint TokenQuery = 0x0008;
        private const uint TokenAdjustPrivileges = 0x0020;
        private const int TokenElevationTypeClass = 18;
        private const int TokenElevationClass = 20;
        private const int TokenPrivilegesClass = 3;
        private const uint SePrivilegeEnabled = 0x00000002;
        private const int ErrorSuccess = 0;
        private const int WellKnownAdministratorsSid = 26;   // WinBuiltinAdministratorsSid
        private const int SecurityMaxSidSize = 68;           // SECURITY_MAX_SID_SIZE

        /// <summary>提权重启后追加的命令行标记，避免提升失败时反复重启。</summary>
        private const string ElevateRetryMarker = "--elevate-retry";

        /// <summary>本进程是否已由「自动提升」重启过一次（命令行带标记）。</summary>
        public static bool IsElevateRetry =>
            Array.Exists(
                Environment.GetCommandLineArgs(),
                argument => string.Equals(argument, ElevateRetryMarker, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// 令牌提升类型（TOKEN_ELEVATION_TYPE）：
        /// Full=已提升的管理员；Limited=受 UAC 限制的普通权限；Default=UAC 关闭或标准用户。
        /// </summary>
        private enum TokenElevationType
        {
            Default = 1,
            Full = 2,
            Limited = 3,
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Luid
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LuidAndAttributes
        {
            public Luid Luid;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TokenPrivileges
        {
            public uint PrivilegeCount;

            // 后面紧跟 PrivilegeCount 个 LUID_AND_ATTRIBUTES，这里只声明首个元素
            public LuidAndAttributes Privileges;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TokenElevation
        {
            public uint TokenIsElevated;
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        private static extern void SetLastError(uint errorCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(
            IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation, int tokenInformationLength, out int returnLength);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AdjustTokenPrivileges(
            IntPtr tokenHandle, bool disableAllPrivileges, ref TokenPrivileges newState, int bufferLength, IntPtr previousState, IntPtr returnLength);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool CreateWellKnownSid(int wellKnownSidType, IntPtr domainSid, IntPtr sid, ref int cbSid);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool CheckTokenMembership(IntPtr tokenHandle, IntPtr sidToCheck, out bool isMember);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool LookupPrivilegeNameW(string? lpSystemName, ref Luid lpLuid, char[] lpName, ref int cchName);

        /// <summary>
        /// 检测管理员身份；若是管理员，则启用令牌中的全部特权。
        /// 应在界面显示前调用一次。
        /// </summary>
        public static void Initialize()
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenQuery | TokenAdjustPrivileges, out IntPtr token))
            {
                return;
            }

            try
            {
                IsElevated = ReadElevation(token);
                if (IsElevated)
                {
                    EnableAllPrivileges(token);
                }

                // 调整后再读一次令牌：只统计真正处于「已启用」状态的特权，
                // 避免 AdjustTokenPrivileges 返回 TRUE 但实际未分配（部分成功）时虚报数量
                ReadPrivilegeState(token);
            }
            finally
            {
                CloseHandle(token);
            }
        }

        /// <summary>
        /// 判定当前进程是否具备真正的管理员权限：先用 TokenElevationType 归类——Full 即已提升，
        /// Limited 即受 UAC 限制的普通权限；Default（UAC 关闭或标准用户）再用 TokenElevation 兜底。
        /// 最后必须确认令牌里「Administrators」组是启用状态：
        /// runas /trustlevel、SAFER 等受限令牌会继承提升标志（TokenElevationType 仍为 Full、
        /// TokenIsElevated 仍为 1），但管理员组被降为 deny-only，实际并无管理员权限。
        /// </summary>
        private static bool ReadElevation(IntPtr token)
        {
            bool elevated = ReadElevationType(token) switch
            {
                TokenElevationType.Full => true,
                TokenElevationType.Limited => false,
                _ => ReadElevatedFlag(token),
            };

            return elevated && IsAdministratorsEnabled();
        }

        /// <summary>令牌中「Administrators」组（S-1-5-32-544）是否为启用成员。</summary>
        private static bool IsAdministratorsEnabled()
        {
            IntPtr sid = Marshal.AllocHGlobal(SecurityMaxSidSize);
            try
            {
                int size = SecurityMaxSidSize;
                if (!CreateWellKnownSid(WellKnownAdministratorsSid, IntPtr.Zero, sid, ref size))
                {
                    return false;
                }

                // CheckTokenMembership 对非 NULL 句柄要求是「模拟令牌」，主令牌会报
                // ERROR_NO_IMPERSONATION_TOKEN(1309)；传 NULL 即检查当前线程令牌
                // （本进程不做模拟，等价于进程令牌），它只把已启用（非 deny-only）的组算作成员。
                return CheckTokenMembership(IntPtr.Zero, sid, out bool isMember) && isMember;
            }
            finally
            {
                Marshal.FreeHGlobal(sid);
            }
        }

        private static TokenElevationType ReadElevationType(IntPtr token)
        {
            IntPtr buffer = Marshal.AllocHGlobal(sizeof(int));
            try
            {
                if (!GetTokenInformation(token, TokenElevationTypeClass, buffer, sizeof(int), out _))
                {
                    return TokenElevationType.Default;
                }

                return (TokenElevationType)Marshal.ReadInt32(buffer);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private static bool ReadElevatedFlag(IntPtr token)
        {
            int size = Marshal.SizeOf<TokenElevation>();
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                return GetTokenInformation(token, TokenElevationClass, buffer, size, out _)
                    && Marshal.PtrToStructure<TokenElevation>(buffer).TokenIsElevated != 0;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        /// <summary>遍历令牌中的全部特权并逐一启用。</summary>
        private static void EnableAllPrivileges(IntPtr token)
        {
            // 先取所需缓冲区大小（此调用必然失败并回填 returnLength）
            GetTokenInformation(token, TokenPrivilegesClass, IntPtr.Zero, 0, out int size);
            if (size <= 0)
            {
                return;
            }

            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(token, TokenPrivilegesClass, buffer, size, out _))
                {
                    return;
                }

                uint count = (uint)Marshal.ReadInt32(buffer);

                // TOKEN_PRIVILEGES 布局：PrivilegeCount（4 字节）+ LUID_AND_ATTRIBUTES 数组（每项 12 字节）
                int itemSize = Marshal.SizeOf<LuidAndAttributes>();
                for (uint i = 0; i < count; i++)
                {
                    IntPtr itemPtr = IntPtr.Add(buffer, 4 + (int)i * itemSize);
                    var item = Marshal.PtrToStructure<LuidAndAttributes>(itemPtr);
                    TryEnable(token, item.Luid);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        /// <summary>读取令牌当前的特权状态，只把真正启用的特权计入 EnabledCount。</summary>
        private static void ReadPrivilegeState(IntPtr token)
        {
            EnabledCount = 0;
            EnabledNames.Clear();

            GetTokenInformation(token, TokenPrivilegesClass, IntPtr.Zero, 0, out int size);
            if (size <= 0)
            {
                return;
            }

            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(token, TokenPrivilegesClass, buffer, size, out _))
                {
                    return;
                }

                uint count = (uint)Marshal.ReadInt32(buffer);
                TotalCount = (int)count;

                int itemSize = Marshal.SizeOf<LuidAndAttributes>();
                for (uint i = 0; i < count; i++)
                {
                    IntPtr itemPtr = IntPtr.Add(buffer, 4 + (int)i * itemSize);
                    var item = Marshal.PtrToStructure<LuidAndAttributes>(itemPtr);
                    if ((item.Attributes & SePrivilegeEnabled) != 0)
                    {
                        EnabledCount++;
                        EnabledNames.Add(ReadPrivilegeName(item.Luid));
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        /// <summary>把 LUID 转成特权名称（如 SeDebugPrivilege），失败时返回 LUID 数值。</summary>
        private static string ReadPrivilegeName(Luid luid)
        {
            var buffer = new char[256];
            int size = buffer.Length;
            if (LookupPrivilegeNameW(null, ref luid, buffer, ref size))
            {
                return new string(buffer, 0, size);
            }

            return $"{luid.HighPart:X8}{luid.LowPart:X8}";
        }

        private static bool TryEnable(IntPtr token, Luid luid)
        {
            var state = new TokenPrivileges
            {
                PrivilegeCount = 1,
                Privileges = new LuidAndAttributes { Luid = luid, Attributes = SePrivilegeEnabled },
            };

            // AdjustTokenPrivileges 成功时不一定清空 LastError，先手动清零再判断「部分成功」
            SetLastError(ErrorSuccess);
            bool ok = AdjustTokenPrivileges(
                token, false, ref state, Marshal.SizeOf<TokenPrivileges>(), IntPtr.Zero, IntPtr.Zero);

            return ok && Marshal.GetLastWin32Error() == ErrorSuccess;
        }

        /// <summary>
        /// 以完整管理员权限重新启动自身（ShellExecute 的 runas 动词）。
        /// 保留原命令行参数（如 <c>--startup</c>），并追加防循环标记。
        /// 成功拉起新进程返回 true；用户取消 UAC 或启动失败返回 false。
        /// </summary>
        public static bool TryRelaunchElevated()
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath))
            {
                return false;
            }

            var arguments = new StringBuilder();
            string[] commandLine = Environment.GetCommandLineArgs();
            for (int index = 1; index < commandLine.Length; index++)
            {
                if (arguments.Length > 0)
                {
                    arguments.Append(' ');
                }

                arguments.Append('"').Append(commandLine[index].Replace("\"", "\\\"")).Append('"');
            }

            if (arguments.Length > 0)
            {
                arguments.Append(' ');
            }

            arguments.Append(ElevateRetryMarker);

            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = arguments.ToString(),
                    WorkingDirectory = AppContext.BaseDirectory,
                    UseShellExecute = true,
                    Verb = "runas",
                };

                using Process? process = Process.Start(startInfo);
                return process is not null;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
