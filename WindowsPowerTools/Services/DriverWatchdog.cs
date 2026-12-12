using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 驱动看门狗：主程序被强杀（任务管理器结束进程、崩溃等）时进程内代码没有机会执行，
    /// 由这个独立进程在主程序退出后检测并停止内核服务，保证「任何时候退出都停驱动」。
    ///
    /// 只在主实例真正拉起 / 接管驱动后启动；正常退出时主程序已先停好驱动，
    /// 看门狗醒来检测到驱动未运行，直接退出，不会干扰下一次启动。
    /// </summary>
    internal static class DriverWatchdog
    {
        private const string WatchArgument = "--driver-watchdog";

        private static int _started;

        /// <summary>
        /// 是否允许启动看门狗：只有主实例才设置。
        /// 强制删除助手等临时进程不设，避免它退出时误停主程序正在使用的驱动。
        /// </summary>
        public static bool Enabled { get; set; }

        /// <summary>本次启动是否是看门狗模式；是则返回要监视的进程 PID。</summary>
        public static bool TryGetTargetPid(string[] arguments, out int pid)
        {
            pid = 0;
            for (int i = 0; i < arguments.Length - 1; i++)
            {
                if (string.Equals(arguments[i], WatchArgument, StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(arguments[i + 1], out int value))
                {
                    pid = value;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 看门狗主流程：持续抓取主程序各线程的句柄（线程结束后仍能读取退出码），
        /// 等目标进程退出后记录各线程退出码，再检测并停止驱动。
        /// 放在独立进程里做，主程序被强杀 / 崩溃时也能拿到退出码。
        /// </summary>
        public static void Run(int targetPid)
        {
            var sampler = new ThreadExitSampler();
            bool debuggerAttached = TryAttachDebugger(targetPid);

            try
            {
                using Process target = Process.GetProcessById(targetPid);

                if (debuggerAttached)
                {
                    // 作为调试器运行：崩溃瞬间把现场写成转储，再走退出码记录
                    RunDebugLoop(target);
                }
                else
                {
                    sampler.Capture(target);

                    while (!target.WaitForExit(300))
                    {
                        sampler.Capture(target);
                    }
                }
            }
            catch (ArgumentException)
            {
                // 目标进程已经退出，直接进入停止流程
            }
            catch (Exception ex)
            {
                AppLog.Error("驱动看门狗：等待主程序退出异常", ex);
            }

            // 目标进程退出后，已保存句柄的线程都能读到最终退出码
            sampler.Flush();

            // 主程序退出后如果马上又启动了新实例，驱动归新实例使用，这里不能停
            if (!IsAnotherInstanceRunning())
            {
                DriverLoadService.StopIfRunningOnExit("主程序已退出（看门狗）");
            }
        }

        // ------------------------------------------------------------------
        // 崩溃转储：以调试器方式附加到主程序，在崩溃瞬间写出转储
        // ------------------------------------------------------------------

        private const uint ExceptionDebugEvent = 1;
        private const uint ExitProcessDebugEvent = 5;

        private const uint DbgContinue = 0x00010002;
        private const uint DbgExceptionNotHandled = 0x80010001;

        /// <summary>ContinueDebugEvent 失败日志上限，避免刷屏。</summary>
        private const int MaxContinueFailureLogs = 20;

        private static int _continueFailures;

        private const uint ProcessAllAccess = 0x001F0FFF;

        // 触发时无论第几次机会都立即转储的致命异常：FailFast / 栈溢出 / 缓冲区溢出
        private static readonly uint[] FatalExceptionCodes =
        {
            0xC0000602, // STATUS_FAIL_FAST_EXCEPTION
            0xC0000409, // STATUS_STACK_BUFFER_OVERRUN
            0xC00000FD, // STATUS_STACK_OVERFLOW
        };

        [StructLayout(LayoutKind.Explicit, Size = 176)]
        private struct DebugEvent
        {
            [FieldOffset(0)]
            public uint DebugEventCode;

            [FieldOffset(4)]
            public uint ProcessId;

            [FieldOffset(8)]
            public uint ThreadId;

            // EXCEPTION_DEBUG_INFO.ExceptionRecord.ExceptionCode
            [FieldOffset(16)]
            public uint ExceptionCode;

            // EXIT_PROCESS_DEBUG_INFO.dwExitCode（与 ExceptionRecord 共用联合体起始位置）
            [FieldOffset(16)]
            public uint ExitCode;

            // EXCEPTION_DEBUG_INFO.dwFirstChance（EXCEPTION_RECORD 为 152 字节）
            [FieldOffset(16 + 152)]
            public uint FirstChance;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CheckRemoteDebuggerPresent(
            nint processHandle, [MarshalAs(UnmanagedType.Bool)] out bool isDebuggerPresent);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DebugActiveProcess(uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DebugSetProcessKillOnExit(
            [MarshalAs(UnmanagedType.Bool)] bool killOnExit);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(nint handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WaitForDebugEvent(out DebugEvent debugEvent, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ContinueDebugEvent(uint processId, uint threadId, uint continueStatus);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint OpenProcess(
            uint desiredAccess,
            [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
            uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(nint handle);

        [DllImport("dbghelp.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MiniDumpWriteDump(
            nint process,
            uint processId,
            SafeFileHandle file,
            uint dumpType,
            nint exceptionParam,
            nint userStreamParam,
            nint callbackParam);

        /// <summary>尝试以调试器附加到主程序；失败时退回只记录退出码。</summary>
        private static bool TryAttachDebugger(int targetPid)
        {
            try
            {
                // 目标被终止时不要把看门狗一起带走
                DebugSetProcessKillOnExit(false);

                // 附加其他进程需要调试权限；提权进程默认已具备但处于禁用状态
                EnableDebugPrivilege();

                // 目标已经被别的调试器（VS / WinDbg）附加时不要再附加：
                // 双重调试会导致附加失败，甚至让 CLR 进入致命错误
                if (IsDebuggerAttached(targetPid))
                {
                    AppLog.Operation(
                        "驱动看门狗：目标进程已被其他调试器附加，跳过调试器附加（仅记录退出码）");
                    return false;
                }

                // 只用 Win32 的 DebugActiveProcess / WaitForDebugEvent：
                // NtDebugActiveProcess 配套的 NtWaitForDebugEvent 输出结构是
                // DBGUI_WAIT_STATE_CHANGE（不是 DEBUG_EVENT），参数错位会让
                // NtDebugContinue 一直失败、目标线程永久挂起（表现为启动后白屏）。
                if (DebugActiveProcess((uint)targetPid))
                {
                    AppLog.Operation($"驱动看门狗：已附加为调试器（PID {targetPid}），崩溃时将写出转储");
                    return true;
                }

                AppLog.Operation(
                    $"驱动看门狗：附加调试器失败（错误码 {Marshal.GetLastWin32Error()}），仅记录退出码");
            }
            catch (Exception ex)
            {
                AppLog.Error("驱动看门狗：附加调试器异常", ex);
            }

            return false;
        }

        /// <summary>目标进程是否已被其他调试器附加（临时打开句柄查询后立即关闭）。</summary>
        private static bool IsDebuggerAttached(int targetPid)
        {
            nint process = OpenProcess(ProcessAllAccess, false, (uint)targetPid);
            if (process == 0)
            {
                return false;
            }

            try
            {
                return CheckRemoteDebuggerPresent(process, out bool attached) && attached;
            }
            finally
            {
                CloseHandle(process);
            }
        }

        /// <summary>启用当前进程令牌中的 SeDebugPrivilege（已启用/不存在时静默返回）。</summary>
        private static void EnableDebugPrivilege()
        {
            const uint tokenAdjustPrivileges = 0x0020;
            const uint tokenQuery = 0x0008;
            const uint sePrivilegeEnabled = 0x0002;

            nint token = 0;
            if (!OpenProcessToken(GetCurrentProcess(), tokenAdjustPrivileges | tokenQuery, out token))
            {
                return;
            }

            try
            {
                if (!LookupPrivilegeValueW(null, "SeDebugPrivilege", out Luid luid))
                {
                    return;
                }

                var privileges = new TokenPrivileges
                {
                    PrivilegeCount = 1,
                    Luid = luid,
                    Attributes = sePrivilegeEnabled,
                };

                AdjustTokenPrivileges(
                    token,
                    false,
                    ref privileges,
                    (uint)Marshal.SizeOf<TokenPrivileges>(),
                    0,
                    0);
            }
            finally
            {
                CloseHandle(token);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Luid
        {
            public uint LowPart;

            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TokenPrivileges
        {
            public uint PrivilegeCount;

            public Luid Luid;

            public uint Attributes;
        }

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenProcessToken(nint process, uint desiredAccess, out nint token);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool LookupPrivilegeValueW(
            string? systemName,
            string name,
            out Luid luid);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AdjustTokenPrivileges(
            nint token,
            [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges,
            ref TokenPrivileges newState,
            uint bufferLength,
            nint previousState,
            nint returnLength);

        [DllImport("kernel32.dll")]
        private static extern nint GetCurrentProcess();

        /// <summary>调试事件循环：放过正常异常，致命异常时写出完整转储，进程退出后返回。</summary>
        private static void RunDebugLoop(Process target)
        {
            int exitCode = 0;
            bool dumped = false;
            const int ErrorSemTimeout = 121; // ERROR_SEM_TIMEOUT

            AppLog.Operation("看门狗：调试循环启动");

            while (true)
            {
                if (!WaitForDebugEvent(out DebugEvent debugEvent, 500))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == ErrorSemTimeout)
                    {
                        continue;
                    }

                    AppLog.Operation($"看门狗：WaitForDebugEvent 失败（错误码 {err}），调试循环退出");
                    break;
                }

                uint status = DbgContinue;

                switch (debugEvent.DebugEventCode)
                {
                    case ExceptionDebugEvent:
                    {
                        bool fatal = debugEvent.FirstChance == 0 ||
                            Array.IndexOf(FatalExceptionCodes, debugEvent.ExceptionCode) >= 0;

                        if (fatal)
                        {
                            AppLog.Operation(
                                $"看门狗：捕获致命异常 0x{debugEvent.ExceptionCode:X8}" +
                                $"（线程 {debugEvent.ThreadId} 0x{debugEvent.ThreadId:X}）");
                            WriteCrashDump(target.Id, debugEvent.ThreadId);
                            dumped = true;
                        }

                        // 始终交还给程序自身的异常处理，保持原有行为
                        status = DbgExceptionNotHandled;
                        break;
                    }

                    case ExitProcessDebugEvent:
                        exitCode = (int)debugEvent.ExitCode;

                        // CLR 内部致命错误（如 0x80131506 / COR_E_EXECUTIONENGINE）不会以
                        // 可捕获的异常形式抛出，而是由运行时直接调用 TerminateProcess，
                        // 调试器收不到任何异常事件。此时进程被调试器暂停在退出事件上，
                        // 是唯一还能读到完整内存现场的时机，必须在放行退出前补写转储。
                        if (exitCode != 0 && !dumped)
                        {
                            AppLog.Operation(
                                $"看门狗：主程序以 0x{exitCode:X8} 退出且未收到异常事件，在退出前补写崩溃转储");
                            WriteCrashDump(target.Id, debugEvent.ThreadId);
                            dumped = true;
                        }

                        break;
                }

                if (!ContinueDebugEvent(debugEvent.ProcessId, debugEvent.ThreadId, status)
                    && _continueFailures < MaxContinueFailureLogs)
                {
                    // 继续失败会导致该线程一直挂起（表现为界面卡死），必须记录下来
                    _continueFailures++;
                    AppLog.Error(
                        $"看门狗：ContinueDebugEvent 失败（错误码 {Marshal.GetLastWin32Error()}），" +
                        $"线程 {debugEvent.ThreadId} 可能保持挂起");
                }

                if (debugEvent.DebugEventCode == ExitProcessDebugEvent)
                {
                    break;
                }
            }

            AppLog.Operation($"看门狗：主程序退出码 0x{exitCode:X8}（{exitCode}），HasExited={target.HasExited}");

            if (exitCode != 0 && !dumped)
            {
                AppLog.Operation(
                    "看门狗：主程序异常退出但没有收到致命异常事件（进程可能被直接终止），本次无法生成转储");
            }
        }

        /// <summary>把目标进程当前现场写成完整内存转储，供事后分析崩溃线程。</summary>
        private static void WriteCrashDump(int processId, uint threadId)
        {
            const uint processAllAccess = 0x1F0FFF;
            const uint fullDump =
                0x00000002 | // MiniDumpWithFullMemory
                0x00001000 | // MiniDumpWithThreadInfo
                0x00020000;  // MiniDumpIgnoreInaccessibleMemory

            try
            {
                Directory.CreateDirectory(CrashReporter.DumpDirectory);

                string path = Path.Combine(
                    CrashReporter.DumpDirectory,
                    $"watchdog-{DateTime.Now:yyyyMMdd-HHmmss}-{processId}.dmp");

                nint process = OpenProcess(processAllAccess, false, (uint)processId);
                bool ownsHandle = process != 0;

                if (process == 0)
                {
                    AppLog.Error($"看门狗：无法打开主程序进程写转储（{Marshal.GetLastWin32Error()}）");
                    return;
                }

                try
                {
                    using FileStream stream = new(path, FileMode.Create, FileAccess.Write, FileShare.None);
                    bool written = MiniDumpWriteDump(
                        process,
                        (uint)processId,
                        stream.SafeFileHandle,
                        fullDump,
                        0,
                        0,
                        0);

                    if (written)
                    {
                        AppLog.Operation($"看门狗：已写出崩溃转储 {path}（崩溃线程 {threadId}）");
                    }
                    else
                    {
                        AppLog.Error($"看门狗：写崩溃转储失败（{Marshal.GetLastWin32Error()}）");
                    }
                }
                finally
                {
                    if (ownsHandle)
                    {
                        CloseHandle(process);
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("看门狗：写崩溃转储异常", ex);
            }
        }

        /// <summary>
        /// 线程退出码采样器：定期打开目标进程各线程的句柄并保留，
        /// 线程结束后用 GetExitCodeThread 读取退出码（退出后再打开句柄通常拿不到）。
        /// </summary>
        private sealed class ThreadExitSampler
        {
            private const uint ThreadQueryInformation = 0x0040;
            private const uint ThreadQueryLimitedInformation = 0x0800;
            private const uint Synchronize = 0x00100000;
            private const uint StillActive = 0xFFFFFFFF;

            private readonly Dictionary<uint, SafeWaitHandle> _threads = new();

            /// <summary>抓取目标进程当前线程，新线程打开句柄；线程结束后立即记录并释放。</summary>
            public void Capture(Process target)
            {
                try
                {
                    foreach (ProcessThread thread in target.Threads)
                    {
                        uint id = (uint)thread.Id;
                        if (_threads.ContainsKey(id))
                        {
                            continue;
                        }

                        nint handle = OpenThread(ThreadQueryInformation | Synchronize, false, id);
                        if (handle == 0)
                        {
                            handle = OpenThread(ThreadQueryLimitedInformation | Synchronize, false, id);
                        }

                        if (handle != 0)
                        {
                            _threads[id] = new SafeWaitHandle(handle, ownsHandle: true);
                        }
                    }
                }
                catch
                {
                    // 目标正在退出时枚举可能失败，下一轮继续
                }

                CollectTerminated();
            }

            /// <summary>进程退出前最后记录一次，并释放所有句柄。</summary>
            public void Flush()
            {
                CollectTerminated();

                foreach (var pair in _threads)
                {
                    if (WaitForSingleObject(pair.Value, 0) == 0 &&
                        GetExitCodeThread(pair.Value, out uint exitCode) &&
                        exitCode != StillActive)
                    {
                        LogExit(pair.Key, exitCode);
                    }
                    else
                    {
                        AppLog.Debug($"看门狗：进程退出时线程仍在运行：0x{pair.Key:X}（{pair.Key}）");
                    }
                }

                foreach (var pair in _threads)
                {
                    pair.Value.Dispose();
                }

                _threads.Clear();
            }

            private void CollectTerminated()
            {
                List<uint> ended = new();

                foreach (var pair in _threads)
                {
                    if (WaitForSingleObject(pair.Value, 0) != 0)
                    {
                        continue;
                    }

                    if (GetExitCodeThread(pair.Value, out uint exitCode) && exitCode != StillActive)
                    {
                        LogExit(pair.Key, exitCode);
                    }

                    ended.Add(pair.Key);
                }

                foreach (uint id in ended)
                {
                    if (_threads.Remove(id, out SafeWaitHandle? handle))
                    {
                        handle.Dispose();
                    }
                }
            }

            private static void LogExit(uint id, uint exitCode)
            {
                string line = $"线程退出（看门狗）：0x{id:X}（{id}）返回 0x{exitCode:X8}（{exitCode}）";
                if (exitCode == 0)
                {
                    AppLog.Debug(line);
                }
                else
                {
                    AppLog.Operation(line);
                }
            }

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern nint OpenThread(
                uint desiredAccess,
                [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
                uint threadId);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);

            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool GetExitCodeThread(SafeWaitHandle handle, out uint exitCode);
        }

        /// <summary>是否还有本程序的其他实例在运行（不含自身）。</summary>
        private static bool IsAnotherInstanceRunning()
        {
            try
            {
                string? processName = Path.GetFileNameWithoutExtension(Environment.ProcessPath);
                if (string.IsNullOrEmpty(processName))
                {
                    return false;
                }

                foreach (Process process in Process.GetProcessesByName(processName))
                {
                    try
                    {
                        if (process.Id != Environment.ProcessId)
                        {
                            return true;
                        }
                    }
                    finally
                    {
                        process.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("驱动看门狗：检查其他实例失败", ex);
            }

            return false;
        }

        /// <summary>启动看门狗，每个进程只启动一次。</summary>
        public static void EnsureStarted()
        {
            if (!Enabled || Interlocked.Exchange(ref _started, 1) != 0)
            {
                return;
            }

            try
            {
                string exePath = Environment.ProcessPath
                    ?? throw new InvalidOperationException("无法获取当前程序路径");

                var startInfo = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = $"{WatchArgument} {Environment.ProcessId}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                };

                Process.Start(startInfo);
                AppLog.Debug($"驱动看门狗：已启动（监视 PID {Environment.ProcessId}）");
            }
            catch (Exception ex)
            {
                AppLog.Error("驱动看门狗：启动失败", ex);
            }
        }
    }
}
