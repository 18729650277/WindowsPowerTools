using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace WindowsPowerTools.Services
{
    /// <summary>本机账户操作：枚举启用中的账户、用 net user 改密码。</summary>
    internal static class LocalUsers
    {
        /// <summary>FILTER_NORMAL_ACCOUNT：只要普通用户账户，排除计算机账户等。</summary>
        private const int FilterNormalAccount = 0x0002;

        /// <summary>UF_ACCOUNTDISABLE：账户已被禁用。</summary>
        private const int AccountDisabledFlag = 0x0002;

        private const int NerrSuccess = 0;

        /// <summary>MAX_PREFERRED_LENGTH：一次取回全部条目。</summary>
        private const int MaxPreferredLength = -1;

        /// <summary>枚举本机存在且未被禁用的账户名。</summary>
        public static List<string> GetActiveAccountNames()
        {
            var names = new List<string>();
            nint buffer = 0;
            int resumeHandle = 0;

            try
            {
                do
                {
                    int result = NetUserEnum(null, 1, FilterNormalAccount, out buffer, MaxPreferredLength, out int entriesRead, out int totalEntries, ref resumeHandle);
                    if (result != NerrSuccess)
                    {
                        break;
                    }

                    int size = Marshal.SizeOf<UserInfo1>();
                    nint current = buffer;
                    for (int i = 0; i < entriesRead; i++, current += size)
                    {
                        var info = Marshal.PtrToStructure<UserInfo1>(current);

                        // 跳过已禁用的账户（内置 Guest 等）
                        if ((info.Flags & AccountDisabledFlag) != 0)
                        {
                            continue;
                        }

                        string? name = Marshal.PtrToStringUni(info.Name);
                        if (!string.IsNullOrEmpty(name) && !name.EndsWith('$'))
                        {
                            names.Add(name);
                        }
                    }

                    NetApiBufferFree(buffer);
                    buffer = 0;
                }
                while (resumeHandle != 0);
            }
            finally
            {
                if (buffer != 0)
                {
                    NetApiBufferFree(buffer);
                }
            }

            return names;
        }

        /// <summary>
        /// 用 net user 修改指定账户的密码，返回 net 的退出码（0 表示成功）。
        /// 密码为空时显式传一个空参数（net user 用户名 ""），否则 net 会进入交互式输入。
        /// </summary>
        public static async Task<int> SetPasswordAsync(string userName, string password)
        {
            var startInfo = new ProcessStartInfo("net")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add("user");
            startInfo.ArgumentList.Add(userName);
            startInfo.ArgumentList.Add(password);

            using Process? process = Process.Start(startInfo);
            if (process is null)
            {
                return -1;
            }

            // 兜底超时，避免 net 万一卡在等待输入时无限阻塞
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill();
                return -1;
            }

            return process.ExitCode;
        }

        /// <summary>USER_INFO_1：NetUserEnum 的 1 级结构。</summary>
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct UserInfo1
        {
            public nint Name;
            public nint Password;
            public uint PasswordAge;
            public uint Privilege;
            public nint HomeDir;
            public nint Comment;
            public uint Flags;
            public nint ScriptPath;
        }

        [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int NetUserEnum(
            string? servername,
            int level,
            int filter,
            out nint bufptr,
            int prefmaxlen,
            out int entriesread,
            out int totalentries,
            ref int resume_handle);

        [DllImport("netapi32.dll")]
        private static extern int NetApiBufferFree(nint buffer);
    }
}
