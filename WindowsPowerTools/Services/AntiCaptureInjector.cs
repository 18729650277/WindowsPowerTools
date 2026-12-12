using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 把「窗口反捕获」DLL 注入目标进程，并在目标进程内调用
    /// <c>SetWindowDisplayAffinity</c>。
    ///
    /// <c>SetWindowDisplayAffinity</c> 只能由窗口所属进程调用，所以：
    /// 1) 目标就是本程序 —— 直接调用；
    /// 2) 目标是别的进程 —— 用 CreateRemoteThread + LoadLibraryW 注入
    ///    随程序分发的 <c>include\AntiCapture.dll</c>；
    /// 3) DLL 载入后会创建一个消息专用窗口，之后靠给它发消息来开 / 关反捕获，
    ///    同一个目标进程只需要注入一次。
    /// </summary>
    internal static class AntiCaptureInjector
    {
        private const string DllFileName = "AntiCapture.dll";
        private const string HostClassName = "WPTAntiCaptureHost";

        /// <summary>与 AntiCapture.cpp 中的 <c>WM_APP + 0x51</c> 保持一致。</summary>
        private const int MessageAntiCapture = 0x8000 + 0x51;

        private const uint WdaNone = 0x00000000;
        private const uint WdaExcludeFromCapture = 0x00000011;

        private static readonly nint HwndMessage = new(-3);

        private const uint SmtoBlock = 0x0001;
        private const uint SmtoAbortIfHung = 0x0002;

        /// <summary>WaitForSingleObject 的超时返回值。</summary>
        private const uint WaitTimeout = 0x00000102;

        /// <summary>只查询信息的进程访问权限（取映像路径用）。</summary>
        private const uint ProcessQueryLimitedInformation = 0x1000;

        /// <summary>随程序分发的 DLL 路径。</summary>
        public static string DllPath => Path.Combine(AppContext.BaseDirectory, "libs", DllFileName);

        /// <summary>
        /// 给指定窗口开启 / 关闭「捕获时排除」；返回是否成功。
        /// </summary>
        public static bool SetDisplayAffinity(nint window, bool exclude)
        {
            if (window == 0 || !IsWindow(window))
            {
                AppLog.Error($"反捕获失败：步骤=校验目标窗口，句柄无效（0x{window:X}）");
                return false;
            }

            GetWindowThreadProcessId(window, out uint processId);

            // 本程序的窗口不需要注入，直接设置
            if (processId == (uint)Environment.ProcessId)
            {
                if (SetWindowDisplayAffinity(window, exclude ? WdaExcludeFromCapture : WdaNone))
                {
                    return true;
                }

                AppLog.Error($"反捕获失败：步骤=本进程 SetWindowDisplayAffinity，错误码 {Marshal.GetLastWin32Error()}");
                return false;
            }

            string dllPath = DllPath;
            if (!File.Exists(dllPath))
            {
                AppLog.Error($"反捕获失败：步骤=定位注入 DLL，文件不存在（{dllPath}）");
                return false;
            }

            nint host = FindHostWindow(processId);
            if (host == 0)
            {
                if (!InjectLibrary(processId, dllPath))
                {
                    // 具体失败步骤与错误码已在 InjectLibrary 内记录
                    return false;
                }

                host = WaitForHostWindow(processId, 2000);
                if (host == 0)
                {
                    AppLog.Error($"反捕获失败：步骤=等待 DLL 通信窗口，等待 2000ms 超时，{DescribeTarget(processId)}");
                    return false;
                }
            }

            // 目标进程如果卡死，不让界面跟着卡死
            nint sent = SendMessageTimeout(
                host,
                MessageAntiCapture,
                exclude ? 1 : 0,
                0,
                SmtoBlock | SmtoAbortIfHung,
                1500,
                out nint result);

            if (sent == 0)
            {
                AppLog.Error($"反捕获失败：步骤=发送反捕获消息，错误码 {Marshal.GetLastWin32Error()}，{DescribeTarget(processId)}");
                return false;
            }

            long code = (long)result;
            if (code == 1)
            {
                return true;
            }

            if (code == 0)
            {
                AppLog.Error($"反捕获失败：步骤=目标进程内设置显示亲和性，未找到可处理的顶层窗口，{DescribeTarget(processId)}");
            }
            else
            {
                AppLog.Error($"反捕获失败：步骤=目标进程内 SetWindowDisplayAffinity，错误码 {code}，{DescribeTarget(processId)}");
            }

            return false;
        }

        /// <summary>在目标进程中查找 DLL 创建的消息专用窗口。</summary>
        private static nint FindHostWindow(uint processId)
        {
            nint found = 0;
            while ((found = FindWindowEx(HwndMessage, found, HostClassName, null)) != 0)
            {
                GetWindowThreadProcessId(found, out uint owner);
                if (owner == processId)
                {
                    return found;
                }
            }

            return 0;
        }

        private static nint WaitForHostWindow(uint processId, int timeoutMilliseconds)
        {
            int waited = 0;
            while (waited < timeoutMilliseconds)
            {
                nint host = FindHostWindow(processId);
                if (host != 0)
                {
                    return host;
                }

                Thread.Sleep(30);
                waited += 30;
            }

            return 0;
        }

        /// <summary>CreateRemoteThread + LoadLibraryW 注入 DLL。</summary>
        private static bool InjectLibrary(uint processId, string dllPath)
        {
            const uint access =
                0x0002 | // PROCESS_CREATE_THREAD
                0x0008 | // PROCESS_VM_OPERATION
                0x0010 | // PROCESS_VM_READ
                0x0020 | // PROCESS_VM_WRITE
                0x0400;  // PROCESS_QUERY_INFORMATION

            nint process = OpenProcess(access, false, processId);
            if (process == 0)
            {
                AppLog.Error($"反捕获失败：步骤=OpenProcess，错误码 {Marshal.GetLastWin32Error()}，{DescribeTarget(processId)}");
                return false;
            }

            nint remotePath = 0;
            nint localPath = 0;
            nint thread = 0;

            try
            {
                int size = (dllPath.Length + 1) * sizeof(char);

                remotePath = VirtualAllocEx(process, 0, (nuint)size, 0x1000 | 0x2000, 0x04);
                if (remotePath == 0)
                {
                    AppLog.Error($"反捕获失败：步骤=VirtualAllocEx（分配 DLL 路径内存），错误码 {Marshal.GetLastWin32Error()}，{DescribeTarget(processId)}");
                    return false;
                }

                localPath = Marshal.StringToHGlobalUni(dllPath);
                if (!WriteProcessMemory(process, remotePath, localPath, (nuint)size, out _))
                {
                    AppLog.Error($"反捕获失败：步骤=WriteProcessMemory（写入 DLL 路径），错误码 {Marshal.GetLastWin32Error()}，{DescribeTarget(processId)}");
                    return false;
                }

                // kernel32 在同类进程中映射到同一地址，可以直接用本地取到的函数地址
                nint kernel32 = GetModuleHandle("kernel32.dll");
                if (kernel32 == 0)
                {
                    AppLog.Error($"反捕获失败：步骤=GetModuleHandle(kernel32.dll)，错误码 {Marshal.GetLastWin32Error()}");
                    return false;
                }

                nint loadLibrary = GetProcAddress(kernel32, "LoadLibraryW");
                if (loadLibrary == 0)
                {
                    AppLog.Error($"反捕获失败：步骤=GetProcAddress(LoadLibraryW)，错误码 {Marshal.GetLastWin32Error()}");
                    return false;
                }

                thread = CreateRemoteThread(process, 0, 0, loadLibrary, remotePath, 0, out _);
                if (thread == 0)
                {
                    AppLog.Error($"反捕获失败：步骤=CreateRemoteThread，错误码 {Marshal.GetLastWin32Error()}，{DescribeTarget(processId)}");
                    return false;
                }

                // 必须等远程线程结束才能释放远程内存
                if (WaitForSingleObject(thread, 5000) == WaitTimeout)
                {
                    AppLog.Error($"反捕获失败：步骤=等待远程线程结束，等待 5000ms 超时，{DescribeTarget(processId)}");
                    return false;
                }

                if (!GetExitCodeThread(thread, out uint module))
                {
                    AppLog.Error($"反捕获失败：步骤=GetExitCodeThread，错误码 {Marshal.GetLastWin32Error()}，{DescribeTarget(processId)}");
                    return false;
                }

                if (module == 0)
                {
                    // LoadLibraryW 返回 0：DLL 位数与目标进程不一致，或被安全软件拦截
                    AppLog.Error($"反捕获失败：步骤=LoadLibraryW（远程线程返回 0，常见原因：位数不匹配或被安全软件拦截），{DescribeTarget(processId)}");
                    return false;
                }

                return true;
            }
            finally
            {
                if (thread != 0)
                {
                    CloseHandle(thread);
                }

                if (localPath != 0)
                {
                    Marshal.FreeHGlobal(localPath);
                }

                if (remotePath != 0)
                {
                    VirtualFreeEx(process, remotePath, 0, 0x8000);
                }

                CloseHandle(process);
            }
        }

        /// <summary>窗口所属进程的描述（PID / 进程名 / 映像名称），供日志使用。</summary>
        public static string DescribeWindow(nint window)
        {
            GetWindowThreadProcessId(window, out uint processId);
            return DescribeTarget(processId);
        }

        // ------------------------------------------------------------------
        // 目标进程信息
        // ------------------------------------------------------------------

        /// <summary>目标进程描述：PID、进程名与映像名称（含全路径，取不到时退化为进程名）。</summary>
        private static string DescribeTarget(uint processId)
        {
            string processName = "未知";
            string imageName = "未知映像";
            string? imagePath = null;

            try
            {
                using System.Diagnostics.Process process = System.Diagnostics.Process.GetProcessById((int)processId);
                processName = process.ProcessName;
                imageName = processName + ".exe";
            }
            catch
            {
                // 进程已退出或无权访问：继续尝试用映像路径取名
            }

            nint handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
            if (handle != 0)
            {
                try
                {
                    var buffer = new char[1024];
                    uint size = (uint)buffer.Length;
                    if (QueryFullProcessImageNameW(handle, 0, buffer, ref size))
                    {
                        imagePath = new string(buffer, 0, (int)size);
                        imageName = Path.GetFileName(imagePath);
                    }
                }
                finally
                {
                    CloseHandle(handle);
                }
            }

            return imagePath is null
                ? $"PID {processId}（进程 {processName}，映像 {imageName}）"
                : $"PID {processId}（进程 {processName}，映像 {imageName}，路径 {imagePath}）";
        }

        // ------------------------------------------------------------------
        // Win32 互操作
        // ------------------------------------------------------------------

        [DllImport("user32.dll")]
        private static extern bool IsWindow(nint hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowDisplayAffinity(nint hWnd, uint dwAffinity);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint FindWindowEx(nint hWndParent, nint hWndChildAfter, string lpszClass, string? lpszWindow);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint SendMessageTimeout(
            nint hWnd, uint msg, nint wParam, nint lParam, uint fuFlags, uint uTimeout, out nint lpdwResult);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint VirtualAllocEx(nint hProcess, nint lpAddress, nuint dwSize, uint flAllocationType, uint flProtect);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool VirtualFreeEx(nint hProcess, nint lpAddress, nuint dwSize, uint dwFreeType);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteProcessMemory(
            nint hProcess, nint lpBaseAddress, nint lpBuffer, nuint nSize, out nuint lpNumberOfBytesWritten);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint CreateRemoteThread(
            nint hProcess, nint lpThreadAttributes, nuint dwStackSize, nint lpStartAddress, nint lpParameter,
            uint dwCreationFlags, out uint lpThreadId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeThread(nint hThread, out uint lpExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(nint hObject);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, char[] lpExeName, ref uint lpdwSize);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint GetModuleHandle(string lpModuleName);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern nint GetProcAddress(nint hModule, string lpProcName);
    }
}
