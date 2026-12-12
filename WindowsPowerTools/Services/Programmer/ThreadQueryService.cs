using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace WindowsPowerTools.Services.Programmer
{
    /// <summary>
    /// 「程序员 · 线程」数据查询与操作：枚举线程、读取线程栈范围、结束线程、设置内核保护。
    /// 全部在后台线程执行（Win32 / 驱动调用本身是同步的），界面只 await 结果。
    /// </summary>
    internal static class ThreadQueryService
    {
        private const uint ThreadTerminateAccess = 0x0001;
        private const uint ProcessQueryInformation = 0x0400;
        private const uint ProcessVmRead = 0x0010;

        /// <summary>后台枚举指定进程的全部线程。</summary>
        public static Task<(DriverCallState State, List<ThreadEntry> Threads, int Total, int Status)>
            EnumerateAsync(uint processId) =>
            Task.Run(() =>
            {
                DriverCallState state = DriverClient.EnumerateThreads(
                    processId, out List<ThreadEntry> threads, out int total, out int status);
                return (state, threads, total, status);
            });

        /// <summary>从 TEB 读取线程栈的 StackLimit / StackBase（后台）。</summary>
        public static Task<(ulong StackLimit, ulong StackBase)> GetStackRangeAsync(
            uint processId, ulong teb) =>
            Task.Run(() => TryGetThreadStack(processId, teb));

        /// <summary>内核结束线程前由驱动解除本驱动对该线程的保护（后台）。</summary>
        public static Task<(DriverCallState State, bool ProtectedBefore, int Status)>
            PrepareTerminateAsync(uint processId, uint threadId) =>
            Task.Run(() =>
            {
                DriverCallState state = DriverClient.PrepareThreadTerminate(
                    processId, threadId, out bool protectedBefore, out int status);
                return (state, protectedBefore, status);
            });

        /// <summary>用户态结束线程；成功返回 true，失败返回 Win32 错误码（后台）。</summary>
        public static Task<(bool Terminated, int Error)> TerminateAsync(uint threadId) =>
            Task.Run(() =>
            {
                nint handle = OpenThread(ThreadTerminateAccess, false, threadId);
                if (handle == 0)
                {
                    return (false, Marshal.GetLastWin32Error());
                }

                try
                {
                    return TerminateThread(handle, 0)
                        ? (true, 0)
                        : (false, Marshal.GetLastWin32Error());
                }
                finally
                {
                    CloseHandle(handle);
                }
            });

        /// <summary>设置 / 取消线程的内核保护（后台）。</summary>
        public static Task<(DriverCallState State, int Status)> SetProtectedAsync(
            uint processId, uint threadId, bool protect) =>
            Task.Run(() =>
            {
                DriverCallState state = DriverClient.SetThreadProtected(
                    processId, threadId, protect, out int status);
                return (state, status);
            });

        /// <summary>批量设置线程保护，返回成功应用的线程 ID、失败数量与最后一个状态码。</summary>
        public static Task<(DriverCallState State, List<uint> Applied, int Failed, int LastStatus)>
            SetProtectedManyAsync(uint processId, IReadOnlyList<uint> threadIds, bool protect) =>
            Task.Run(() =>
            {
                var applied = new List<uint>(threadIds.Count);
                int failed = 0;
                int lastStatus = 0;
                DriverCallState result = DriverCallState.Success;

                foreach (uint threadId in threadIds)
                {
                    result = DriverClient.SetThreadProtected(
                        processId, threadId, protect, out int status);

                    if (result == DriverCallState.Success)
                    {
                        applied.Add(threadId);
                    }
                    else
                    {
                        failed++;
                        lastStatus = status;

                        if (result == DriverCallState.NotLoaded)
                        {
                            break;
                        }
                    }
                }

                return (result, applied, failed, lastStatus);
            });

        /// <summary>从 TEB 读取线程栈的 StackBase / StackLimit（NT_TIB 偏移 0x08 / 0x10）。</summary>
        private static (ulong StackLimit, ulong StackBase) TryGetThreadStack(
            uint processId, ulong teb)
        {
            if (teb < 0x10000)
            {
                return (0, 0);
            }

            nint process = OpenProcess(
                ProcessQueryInformation | ProcessVmRead, false, processId);
            if (process == 0)
            {
                return (0, 0);
            }

            try
            {
                if (!ReadProcessMemory(
                        process, (nint)(long)(teb + 0x08), out ulong stackBase, 8, out _))
                {
                    return (0, 0);
                }

                if (!ReadProcessMemory(
                        process, (nint)(long)(teb + 0x10), out ulong stackLimit, 8, out _))
                {
                    return (0, 0);
                }

                // 合法性检查：栈限制低于栈基址，且大小不超过 64 MB
                if (stackLimit < 0x10000 || stackBase <= stackLimit
                    || stackBase - stackLimit > 0x4000000)
                {
                    return (0, 0);
                }

                return (stackLimit, stackBase);
            }
            finally
            {
                CloseHandle(process);
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint OpenThread(uint desiredAccess, bool inheritHandle, uint threadId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateThread(nint threadHandle, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint OpenProcess(
            uint desiredAccess, bool inheritHandle, uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(
            nint process, nint baseAddress, out ulong buffer, nint size, out nint bytesRead);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(nint handle);
    }
}
