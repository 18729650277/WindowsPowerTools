using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 崩溃捕获：注册未处理异常处理，在进程崩溃时用 MiniDumpWriteDump 写出 .dmp 内存转储，
    /// 并在同目录写出同名的 .txt 说明（异常堆栈），便于事后定位。
    /// 转储写入 <c>%USERPROFILE%\AppData\WindowsPowerTools\CrashDumps</c>。
    /// </summary>
    internal static class CrashReporter
    {
        /// <summary>转储文件所在目录。</summary>
        public static string DumpDirectory { get; } = Path.Combine(AppSettings.ConfigDirectory, "CrashDumps");

        /// <summary>转储类型：保留线程栈、句柄信息等，体积适中的一组标志。</summary>
        private const MiniDumpType DumpType =
            MiniDumpType.WithDataSegs
            | MiniDumpType.WithHandleData
            | MiniDumpType.WithUnloadedModules
            | MiniDumpType.WithProcessThreadData
            | MiniDumpType.WithThreadInfo
            | MiniDumpType.IgnoreInaccessibleMemory;

        private const int ExceptionExecuteHandler = 1;

        /// <summary>0=尚未写出、1=已写出。保证崩溃时只生成一个转储文件。</summary>
        private static int _dumping;

        /// <summary>0=尚未注册、1=已注册。</summary>
        private static int _registered;

        // 委托必须用字段持有，否则会被 GC 回收导致过滤器回调时崩溃
        private static UnhandledExceptionFilter? _nativeFilter;

        private delegate int UnhandledExceptionFilter(IntPtr exceptionPointers);

        [Flags]
        private enum MiniDumpType : uint
        {
            Normal = 0x00000000,
            WithDataSegs = 0x00000001,
            WithFullMemory = 0x00000002,
            WithHandleData = 0x00000004,
            WithUnloadedModules = 0x00000020,
            WithProcessThreadData = 0x00000100,
            WithThreadInfo = 0x00001000,
            IgnoreInaccessibleMemory = 0x00020000,
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MiniDumpExceptionInformation
        {
            public uint ThreadId;
            public IntPtr ExceptionPointers;
            [MarshalAs(UnmanagedType.Bool)]
            public bool ClientPointers;
        }

        [DllImport("dbghelp.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MiniDumpWriteDump(
            IntPtr hProcess,
            uint processId,
            SafeFileHandle hFile,
            MiniDumpType dumpType,
            IntPtr exceptionParam,
            IntPtr userStreamParam,
            IntPtr callbackParam);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentProcessId();

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("kernel32.dll")]
        private static extern IntPtr SetUnhandledExceptionFilter(IntPtr topLevelExceptionFilter);

        /// <summary>注册崩溃捕获。应在应用启动最早阶段调用一次。</summary>
        public static void Register()
        {
            if (Interlocked.Exchange(ref _registered, 1) != 0)
            {
                return;
            }

            // 托管未处理异常（含后台线程）
            AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;

            // 本机 SEH 未处理异常（访问冲突等），此处能拿到 EXCEPTION_POINTERS
            UnhandledExceptionFilter filter = OnNativeUnhandledException;
            _nativeFilter = filter;
            SetUnhandledExceptionFilter(Marshal.GetFunctionPointerForDelegate(filter));

            // WinUI 的 0xc000027b（stowed exception）由系统直接 fail-fast，
            // 进程内过滤器拿不到，只能让 WER 在崩溃时写出转储
            EnableWerLocalDumps();
        }

        /// <summary>
        /// 注册 WER 本地转储（LocalDumps\WindowsPowerTools.exe），用于捕获 fail-fast 类崩溃。
        /// 同时写 HKLM 与 HKCU：管理员写系统级，普通权限下用户级同样生效。
        /// </summary>
        private static void EnableWerLocalDumps()
        {
            const string keyPath =
                @"SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps\WindowsPowerTools.exe";

            try
            {
                Directory.CreateDirectory(DumpDirectory);
            }
            catch
            {
                // 目录创建失败时仍尝试注册，WER 会自行处理
            }

            WriteLocalDumpKey(Registry.LocalMachine, keyPath);
            WriteLocalDumpKey(Registry.CurrentUser, keyPath);
        }

        private static void WriteLocalDumpKey(RegistryKey root, string keyPath)
        {
            try
            {
                using RegistryKey? key = root.CreateSubKey(keyPath);
                if (key is null)
                {
                    return;
                }

                // DumpType=1：迷你转储（保留线程栈），体积可控
                key.SetValue("DumpType", 1, RegistryValueKind.DWord);
                key.SetValue("DumpCount", 10, RegistryValueKind.DWord);
                key.SetValue("DumpFolder", DumpDirectory, RegistryValueKind.ExpandString);
            }
            catch
            {
                // 权限不足或注册表不可写：不影响应用运行
            }
        }

        /// <summary>记录一个托管异常并写出转储（供 WinUI 的 UnhandledException 转发）。</summary>
        public static void Report(Exception? exception)
        {
            WriteDump(IntPtr.Zero, exception?.ToString() ?? "未知异常");
        }

        private static void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            string description = e.ExceptionObject is Exception ex
                ? ex.ToString()
                : e.ExceptionObject?.ToString() ?? "未知异常";
            AppLog.Error($"未处理异常（托管线程 {Environment.CurrentManagedThreadId}，原生线程 {GetCurrentThreadId()}）：{description}");
            WriteDump(IntPtr.Zero, description);
        }

        private static int OnNativeUnhandledException(IntPtr exceptionPointers)
        {
            WriteDump(exceptionPointers, "本机未处理异常（EXCEPTION_POINTERS 已写入转储）");
            // 让进程继续走系统默认终止流程，不吞掉异常
            return ExceptionExecuteHandler;
        }

        private static void WriteDump(IntPtr exceptionPointers, string description)
        {
            // 同一崩溃可能先后触发多个处理器，只写第一个
            if (Interlocked.Exchange(ref _dumping, 1) != 0)
            {
                return;
            }

            string dumpPath = Path.Combine(
                DumpDirectory,
                $"WPT_{DateTime.Now:yyyyMMdd_HHmmss}_{GetCurrentProcessId()}.dmp");

            bool ok = false;
            int error = 0;
            try
            {
                Directory.CreateDirectory(DumpDirectory);

                using SafeFileHandle file = File.OpenHandle(
                    dumpPath, FileMode.Create, FileAccess.Write, FileShare.None);

                IntPtr exceptionParam = IntPtr.Zero;
                try
                {
                    if (exceptionPointers != IntPtr.Zero)
                    {
                        var info = new MiniDumpExceptionInformation
                        {
                            ThreadId = GetCurrentThreadId(),
                            ExceptionPointers = exceptionPointers,
                            ClientPointers = false,
                        };
                        exceptionParam = Marshal.AllocHGlobal(Marshal.SizeOf<MiniDumpExceptionInformation>());
                        Marshal.StructureToPtr(info, exceptionParam, false);
                    }

                    ok = MiniDumpWriteDump(
                        GetCurrentProcess(),
                        GetCurrentProcessId(),
                        file,
                        DumpType,
                        exceptionParam,
                        IntPtr.Zero,
                        IntPtr.Zero);

                    if (!ok)
                    {
                        error = Marshal.GetLastWin32Error();
                    }
                }
                finally
                {
                    if (exceptionParam != IntPtr.Zero)
                    {
                        Marshal.FreeHGlobal(exceptionParam);
                    }
                }
            }
            catch
            {
                // 崩溃路径：写入失败也不能再抛出
            }

            WriteDescription(dumpPath, description);
            if (ok)
            {
                AppLog.Operation($"CrashReporter: 已写出崩溃转储 {dumpPath}");
            }
            else
            {
                AppLog.Error($"CrashReporter: 转储写入失败（Win32={error}）{dumpPath}");
            }
        }

        /// <summary>在转储旁写出同名 .txt，记录时间、进程信息与异常堆栈。</summary>
        private static void WriteDescription(string dumpPath, string description)
        {
            try
            {
                string header =
                    $"时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}" +
                    $"进程: {Environment.ProcessPath}{Environment.NewLine}" +
                    $"PID: {Environment.ProcessId}{Environment.NewLine}" +
                    $"托管线程: {Environment.CurrentManagedThreadId}{Environment.NewLine}" +
                    Environment.NewLine;

                File.WriteAllText(
                    Path.ChangeExtension(dumpPath, ".txt"),
                    header + description,
                    Encoding.UTF8);
            }
            catch
            {
                // 说明文件写入失败不影响转储本身
            }
        }
    }
}
