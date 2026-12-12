﻿﻿﻿using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 驱动加载：把驱动 .sys 注册为内核服务（按需启动）并拉起。
    /// 仅由设置中的「启动时自动加载驱动」（需开启高级模式）或用户确认后的按需加载调用。
    /// </summary>
    internal static class DriverLoadService
    {
        private const string ServiceName = "WindowsPowerToolsDriver";

        /// <summary>旧版本独立加载的文件保护微过滤器服务（已合并进主驱动，加载时顺手清理）。</summary>
        private const string LegacyFilterServiceName = "WindowsPowerToolsFilter";
        private const string FilterInstanceName = "WindowsPowerTools Instance";
        private const string FilterAltitude = "370039";

        /// <summary>本进程是否亲自启动过驱动服务（退出时据此判断这次驱动该不该由自己停）。</summary>
        public static bool StartedByThisProcess { get; private set; }

        /// <summary>退出停驱动只真正执行一次：窗口关闭、进程退出、看门狗可能重复调用。</summary>
        private static int _exitStopDone;

        private const uint ScManagerConnect = 0x0001;
        private const uint ScManagerCreateService = 0x0002;
        private const uint ServiceQueryStatus = 0x0004;
        private const uint ServiceStart = 0x0010;
        private const uint ServiceStop = 0x0020;
        private const uint ServiceChangeConfig = 0x0002;
        private const uint ServiceDelete = 0x00010000;
        private const uint ServiceNoChange = 0xFFFFFFFF;
        // 文件保护微过滤器与进程管理合并到同一个驱动：服务必须按文件系统驱动类型加载，
        // 过滤器管理器才会在 DriverEntry 中完成 FltRegisterFilter / FltStartFiltering
        private const uint ServiceFileSystemDriver = 0x00000002;
        private const uint ServiceDemandStart = 0x00000003;
        private const uint ServiceErrorNormal = 0x00000001;
        private const uint ServiceStopped = 0x00000001;
        private const uint ServiceRunning = 0x00000004;
        private const uint ServiceControlStop = 0x00000001;
        private const int ErrorServiceDoesNotExist = 1060;
        private const int ErrorServiceAlreadyRunning = 1056;
        private const int ErrorServiceNotActive = 1062;
        private const int ErrorServiceRequestTimeout = 1053;
        private const int ErrorInvalidServiceControl = 1052;

        public enum LoadState
        {
            Success,
            AlreadyRunning,
            Unsupported,
            NotBuilt,
            StaleDriver,
            Failed,
        }

        public enum StopState
        {
            Success,
            NotRunning,
            StaleDriver,
            Failed,
        }

        /// <summary>发布目录中的驱动路径（由项目发布时从驱动工程产物复制过来）。</summary>
        public static string ExpectedDriverPath =>
            Path.Combine(AppContext.BaseDirectory, "driver", "WindowsPowerToolsDriver.sys");

        /// <summary>
        /// 驱动可用时保护当前进程（程序自身），避免被任务管理器或其他程序结束。
        /// 仅在驱动加载后调用，用户主动取消保护后不会自动重复加回。
        /// </summary>
        public static void EnsureSelfProtection()
        {
            if (!DriverClient.IsDriverRunning())
            {
                return;
            }

            uint pid = (uint)Environment.ProcessId;
            if (DriverClient.QueryProcessProtected(pid, out bool isProtected, out _) ==
                DriverCallState.Success && isProtected)
            {
                return;
            }

            // 先确认看门狗已经拿到本进程句柄，再开启自我保护：
            // 否则驱动开启保护后，调试器 / 转储工具再也无法打开本进程。
            DriverWatchdog.WaitForTargetHandleOpened();

            int status = 0;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (DriverClient.SetProtected(pid, true, out status) ==
                    DriverCallState.Success)
                {
                    AppLog.Operation($"自我保护：已保护当前进程（PID {pid}）");
                    return;
                }

                // 驱动刚启动时设备可能尚未就绪，稍等重试
                Thread.Sleep(200);
            }

            AppLog.Error($"自我保护失败：PID {pid}，状态 0x{status:X8}");
        }

        /// <summary>尝试加载驱动；失败时返回 Win32 错误码与系统错误描述。</summary>
        public static LoadState Load(out int errorCode, out string errorMessage)
        {
            errorCode = 0;
            errorMessage = string.Empty;

            // Win10 以下直接返回加载错误（驱动内部也会拒绝加载）
            if (!DriverClient.IsWindows10OrLater)
            {
                return LoadState.Unsupported;
            }

            string driverPath = ExpectedDriverPath;
            if (!File.Exists(driverPath))
            {
                return LoadState.NotBuilt;
            }

            // 旧版本把文件保护放在独立服务里，合并后它不再需要；顺手停掉并删除，避免重复拦截
            RemoveLegacyFilterService();

            nint manager = OpenSCManagerW(null, null, ScManagerCreateService);
            if (manager == 0)
            {
                return Fail(Marshal.GetLastWin32Error(), out errorCode, out errorMessage);
            }

            nint service = 0;
            try
            {
                service = OpenServiceW(
                    manager,
                    ServiceName,
                    ServiceQueryStatus | ServiceStart | ServiceStop | ServiceChangeConfig);
                if (service == 0)
                {
                    int openError = Marshal.GetLastWin32Error();
                    if (openError != ErrorServiceDoesNotExist)
                    {
                        return Fail(openError, out errorCode, out errorMessage);
                    }

                    // 首次加载：注册内核服务（按需启动，不随系统自动加载）。
                    // 驱动路径不能加引号，否则加载时会报 Win32 123（文件名语法不正确）。
                    service = CreateServiceW(
                        manager,
                        ServiceName,
                        ServiceName,
                        ServiceQueryStatus | ServiceStart,
                        ServiceFileSystemDriver,
                        ServiceDemandStart,
                        ServiceErrorNormal,
                        driverPath,
                        null,
                        0,
                        null,
                        null,
                        null);

                    if (service == 0)
                    {
                        return Fail(Marshal.GetLastWin32Error(), out errorCode, out errorMessage);
                    }
                }
                else
                {
                    // 无论服务是否在运行，都先纠正启动类型与镜像路径：
                    // 避免旧版本遗留的启动类型（如随系统启动）或旧路径导致每次开机自动加载旧驱动；
                    // 服务类型同时纠正为文件系统驱动（旧版本是普通内核驱动，微过滤器无法工作）
                    if (!ChangeServiceConfigW(
                            service,
                            ServiceFileSystemDriver,
                            ServiceDemandStart,
                            ServiceNoChange,
                            driverPath,
                            null,
                            0,
                            null,
                            null,
                            null,
                            null))
                    {
                        return Fail(Marshal.GetLastWin32Error(), out errorCode, out errorMessage);
                    }

                    var existing = default(SERVICE_STATUS);
                    if (QueryServiceStatus(service, ref existing) &&
                        existing.dwCurrentState == ServiceRunning)
                    {
                        // 服务显示运行中且设备可打开：确实已加载
                        if (DriverClient.IsDriverRunning())
                        {
                            // 已由别的进程拉起（或上次异常退出遗留），本进程接手后同样安排看门狗
                            DriverWatchdog.EnsureStarted();
                            EnsureSelfProtection();
                            return LoadState.AlreadyRunning;
                        }

                        // 服务在运行但设备不可用（状态不一致）：先停止再重新启动
                        if (!StopRunningService(service, out int stopError))
                        {
                            // 1052：正在运行的驱动没有卸载例程，无法动态停止
                            if (stopError == ErrorInvalidServiceControl)
                            {
                                return LoadState.StaleDriver;
                            }

                            return Fail(stopError, out errorCode, out errorMessage);
                        }
                    }
                }

                // 微过滤器实例注册表必须在启动前写入：过滤器管理器只在驱动加载时读取，
                // 缺少 Instances / Altitude 时 FltRegisterFilter 会失败，文件保护不可用
                EnsureFilterInstanceRegistry();

                if (!StartServiceW(service, 0, null))
                {
                    int startError = Marshal.GetLastWin32Error();
                    if (startError == ErrorServiceAlreadyRunning)
                    {
                        DriverWatchdog.EnsureStarted();
                        EnsureSelfProtection();
                        return LoadState.AlreadyRunning;
                    }

                    return Fail(startError, out errorCode, out errorMessage);
                }

                // 本次真正拉起了驱动：记下来，退出时由本进程负责停掉
                StartedByThisProcess = true;
                DriverWatchdog.EnsureStarted();
                EnsureSelfProtection();
                return LoadState.Success;
            }
            finally
            {
                if (service != 0)
                {
                    CloseServiceHandle(service);
                }

                CloseServiceHandle(manager);
            }
        }

        private static LoadState Fail(int win32Error, out int errorCode, out string errorMessage)
        {
            errorCode = win32Error;
            errorMessage = new Win32Exception(win32Error).Message;
            return LoadState.Failed;
        }

        /// <summary>写入微过滤器实例注册表（高度 370039，随驱动加载自动挂载到所有卷）。</summary>
        private static void EnsureFilterInstanceRegistry()
        {
            try
            {
                using RegistryKey? serviceKey = Registry.LocalMachine.OpenSubKey(
                    $@"SYSTEM\CurrentControlSet\Services\{ServiceName}", writable: true);
                if (serviceKey is null)
                {
                    // 新建服务后注册表项由 SCM 创建，正常不会走到这里
                    AppLog.Error("驱动加载：找不到内核服务注册表项，无法写入微过滤器实例");
                    return;
                }

                using (RegistryKey instances = serviceKey.CreateSubKey("Instances"))
                using (RegistryKey instance = instances.CreateSubKey(FilterInstanceName))
                {
                    // 注意：DefaultInstance 必须写在 Instances 子键下（与 WDK 示例 INF 一致），
                    // 写到服务键根上时过滤器管理器找不到实例，FltRegisterFilter 会返回 0xC0000034
                    instances.SetValue("DefaultInstance", FilterInstanceName, RegistryValueKind.String);
                    instance.SetValue("Altitude", FilterAltitude, RegistryValueKind.String);
                    instance.SetValue("Flags", 0, RegistryValueKind.DWord);
                }

                // 与 WDK 微过滤器示例保持一致（支持的特性位）
                serviceKey.SetValue("SupportedFeatures", 3, RegistryValueKind.DWord);
            }
            catch (Exception ex)
            {
                // 写入失败不阻止主驱动加载：进程管理仍可用，只是文件保护不可用
                AppLog.Error("驱动加载：写入微过滤器实例注册表失败", ex);
            }
        }

        /// <summary>停掉并删除旧版本独立的文件保护服务（已合并进主驱动，不再需要）。</summary>
        private static void RemoveLegacyFilterService()
        {
            nint manager = OpenSCManagerW(null, null, ScManagerConnect);
            if (manager == 0)
            {
                return;
            }

            nint service = 0;
            try
            {
                service = OpenServiceW(
                    manager,
                    LegacyFilterServiceName,
                    ServiceQueryStatus | ServiceStop | ServiceDelete);
                if (service == 0)
                {
                    return;
                }

                StopRunningService(service, out _);
                DeleteService(service);
            }
            catch (Exception ex)
            {
                AppLog.Error("驱动加载：清理旧的独立文件保护服务失败", ex);
            }
            finally
            {
                if (service != 0)
                {
                    CloseServiceHandle(service);
                }

                CloseServiceHandle(manager);
            }
        }

        /// <summary>让运行中的服务停止并等待驱动卸载完成（用于修复异常状态）。</summary>
        private static bool StopRunningService(nint service, out int errorCode)
        {
            errorCode = 0;

            var status = default(SERVICE_STATUS);
            if (!QueryServiceStatus(service, ref status) ||
                status.dwCurrentState != ServiceRunning)
            {
                return true;
            }

            if (!ControlService(service, ServiceControlStop, ref status))
            {
                errorCode = Marshal.GetLastWin32Error();
                if (errorCode == ErrorServiceNotActive)
                {
                    errorCode = 0;
                    return true;
                }

                return false;
            }

            for (int attempt = 0; attempt < 25; attempt++)
            {
                if (QueryServiceStatus(service, ref status) &&
                    status.dwCurrentState == ServiceStopped)
                {
                    return true;
                }

                Thread.Sleep(200);
            }

            errorCode = ErrorServiceRequestTimeout;
            return false;
        }

        /// <summary>
        /// 驱动是否真正可用：以设备能否打开为准。
        /// 服务状态可能与实际设备不一致，因此按钮状态与内核功能统一使用该判断。
        /// </summary>
        public static bool IsRunning() => DriverClient.IsDriverRunning();

        /// <summary>
        /// 程序退出时检测并停止驱动：窗口关闭、进程退出、未处理异常、看门狗等多个入口共用。
        /// 只会真正执行一次；驱动本来没运行就直接返回，不会误报错误。
        /// </summary>
        public static void StopIfRunningOnExit(string reason)
        {
            if (Interlocked.Exchange(ref _exitStopDone, 1) != 0)
            {
                return;
            }

            try
            {
                if (!IsRunning())
                {
                    AppLog.Debug($"退出（{reason}）：驱动未运行，无需停止");
                    return;
                }

                StopState state = Stop(out int errorCode, out string errorMessage);
                if (state == StopState.Success)
                {
                    AppLog.Operation($"退出（{reason}）：已停止内核服务 {ServiceName}");
                }
                else if (state != StopState.NotRunning)
                {
                    AppLog.Error(
                        $"退出（{reason}）：停止驱动失败（{state}），Win32 {errorCode} {errorMessage}");
                }
            }
            catch (Exception ex)
            {
                AppLog.Error($"退出（{reason}）：停止驱动异常", ex);
            }
        }

        /// <summary>停止内核服务，让驱动完成卸载（注销 Ob 回调）。</summary>
        public static StopState Stop(out int errorCode, out string errorMessage)
        {
            errorCode = 0;
            errorMessage = string.Empty;

            nint manager = OpenSCManagerW(null, null, ScManagerConnect);
            if (manager == 0)
            {
                errorCode = Marshal.GetLastWin32Error();
                errorMessage = new Win32Exception(errorCode).Message;
                return StopState.Failed;
            }

            nint service = 0;
            try
            {
                service = OpenServiceW(manager, ServiceName, ServiceStop | ServiceQueryStatus);
                if (service == 0)
                {
                    int openError = Marshal.GetLastWin32Error();
                    if (openError == ErrorServiceDoesNotExist)
                    {
                        return StopState.NotRunning;
                    }

                    errorCode = openError;
                    errorMessage = new Win32Exception(openError).Message;
                    return StopState.Failed;
                }

                var status = default(SERVICE_STATUS);
                if (QueryServiceStatus(service, ref status) &&
                    status.dwCurrentState != ServiceRunning)
                {
                    return StopState.NotRunning;
                }

                if (!ControlService(service, ServiceControlStop, ref status))
                {
                    int stopError = Marshal.GetLastWin32Error();
                    if (stopError == ErrorServiceNotActive)
                    {
                        return StopState.NotRunning;
                    }

                    // 1052：正在运行的驱动没有卸载例程（旧版驱动），只能重启系统
                    if (stopError == ErrorInvalidServiceControl)
                    {
                        return StopState.StaleDriver;
                    }

                    errorCode = stopError;
                    errorMessage = new Win32Exception(stopError).Message;
                    return StopState.Failed;
                }

                // 等待驱动真正卸载，避免用户马上再次加载时设备仍被占用
                for (int attempt = 0; attempt < 25; attempt++)
                {
                    if (QueryServiceStatus(service, ref status) &&
                        status.dwCurrentState == ServiceStopped)
                    {
                        return StopState.Success;
                    }

                    Thread.Sleep(200);
                }

                errorCode = ErrorServiceRequestTimeout;
                errorMessage = new Win32Exception(ErrorServiceRequestTimeout).Message;
                return StopState.Failed;
            }
            finally
            {
                if (service != 0)
                {
                    CloseServiceHandle(service);
                }

                CloseServiceHandle(manager);
            }
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint OpenSCManagerW(
            string? machineName, string? databaseName, uint desiredAccess);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint CreateServiceW(
            nint serviceManager,
            string serviceName,
            string displayName,
            uint desiredAccess,
            uint serviceType,
            uint startType,
            uint errorControl,
            string binaryPathName,
            string? loadOrderGroup,
            uint tagId,
            string? dependencies,
            string? serviceStartName,
            string? password);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint OpenServiceW(
            nint serviceManager, string serviceName, uint desiredAccess);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ChangeServiceConfigW(
            nint service,
            uint serviceType,
            uint startType,
            uint errorControl,
            string? binaryPathName,
            string? loadOrderGroup,
            uint tagId,
            string? dependencies,
            string? serviceStartName,
            string? password,
            string? displayName);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool StartServiceW(
            nint service, uint argumentCount, string[]? arguments);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteService(nint service);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryServiceStatus(
            nint service, ref SERVICE_STATUS serviceStatus);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ControlService(
            nint service, uint control, ref SERVICE_STATUS serviceStatus);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseServiceHandle(nint serviceObject);

        [StructLayout(LayoutKind.Sequential)]
        private struct SERVICE_STATUS
        {
            public uint dwServiceType;
            public uint dwCurrentState;
            public uint dwControlsAccepted;
            public uint dwWin32ExitCode;
            public uint dwServiceSpecificExitCode;
            public uint dwCheckPoint;
            public uint dwWaitHint;
        }
    }
}
