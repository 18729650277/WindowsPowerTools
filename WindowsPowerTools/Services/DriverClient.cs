﻿﻿﻿﻿﻿using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace WindowsPowerTools.Services
{
    /// <summary>内核结束进程的方式（与驱动 WPT_KILL_* 一一对应）。</summary>
    internal enum ProcessKillMethod
    {
        ZwTerminateProcess = 0,
        PsTerminateProcess = 1,
        PspTerminateProcess = 2,
    }

    /// <summary>调用内核驱动的结果。</summary>
    internal enum DriverCallState
    {
        /// <summary>调用完成且驱动返回成功。</summary>
        Success,

        /// <summary>设备打不开：驱动未加载（或服务已停止）。</summary>
        NotLoaded,

        /// <summary>调用失败，状态码见输出参数（NTSTATUS 或 Win32 错误码）。</summary>
        Failed,
    }

    /// <summary>句柄列表中的一行。</summary>
    internal readonly record struct ProcessHandleEntry(
        uint ProcessId,
        uint GrantedAccess,
        uint OwnerProcessId,
        ulong HandleValue,
        string ProcessName,
        string TypeName,
        string ObjectText);

    /// <summary>勒索病毒防护告警（与驱动 WPT_RW_ALERT 一一对应）。</summary>
    internal readonly record struct RansomwareAlert(
        uint ProcessId,
        uint EventCount,
        long FirstTick,
        long LastTick);

    /// <summary>线程列表中的一行（与驱动 WPT_THREAD_ENTRY 一一对应）。</summary>
    internal readonly record struct ThreadEntry(
        uint ThreadId,
        uint State,
        uint WaitReason,
        bool Protected,
        int Priority,
        int BasePriority,
        ulong StartAddress,
        ulong AffinityMask,
        ulong TebBaseAddress,
        ulong MemoryStart,
        ulong MemoryEnd);

    /// <summary>
    /// 内核驱动通信：所有方法都按需打开设备，调用完立即关闭，
    /// 这样「卸载驱动」时不会被本进程的句柄挡住。
    /// </summary>
    internal static class DriverClient
    {
        private const string DevicePath = @"\\.\WindowsPowerTools";

        // CTL_CODE(FILE_DEVICE_UNKNOWN, 0x800 + n, METHOD_BUFFERED, FILE_ANY_ACCESS)
        private const uint IoctlTerminate = 0x00222008;      // 0x802
        private const uint IoctlSetFrozen = 0x0022200C;      // 0x803
        private const uint IoctlSetProtected = 0x00222010;   // 0x804
        private const uint IoctlQueryHandles = 0x00222014;   // 0x805
        private const uint IoctlCloseHandle = 0x00222018;    // 0x806
        private const uint IoctlForceDeleteFile = 0x0022201C; // 0x807
        private const uint IoctlUnlockFile = 0x0022206C; // 0x81B
        private const uint IoctlFileCopy = 0x00222050;        // 0x814
        private const uint IoctlFileCreateDir = 0x00222054;   // 0x815
        private const uint IoctlFileDeleteDir = 0x00222058;   // 0x816
        private const uint IoctlFileCreateFile = 0x00222060;  // 0x818
        private const uint IoctlQueryProtected = 0x00222064; // 0x819
        private const uint IoctlQueryProtectedList = 0x00222068; // 0x81A
        private const uint IoctlSetWindowBand = 0x00222070;  // 0x81C
        private const uint IoctlReadMemory = 0x00222074;     // 0x81D
        private const uint IoctlWriteMemory = 0x00222078;    // 0x81E
        private const uint IoctlEnumThreads = 0x0022207C;    // 0x81F
        private const uint IoctlTerminateThread = 0x00222080; // 0x820
        private const uint IoctlProtectThread = 0x00222084;  // 0x821
        private const uint IoctlRansomwareEnabled = 0x00222088; // 0x822
        private const uint IoctlRansomwareAddBait = 0x0022208C; // 0x823
        private const uint IoctlRansomwareClearBaits = 0x00222090; // 0x824
        private const uint IoctlRansomwarePoll = 0x00222094; // 0x825
        private const uint IoctlRansomwareRelease = 0x00222098; // 0x826
        private const uint IoctlScanMemory = 0x0022209C; // 0x827

        // 与驱动 WPT_MEMORY_MAX_LENGTH 一致：单次读写最多 64KB
        internal const int MaxMemoryLength = 0x10000;

        internal const int MaxScanLength = 0x400000;   // 4 MB / 次，与驱动 WPT_SCAN_MAX_LENGTH 一致
        internal const int MaxScanPattern = 4096;
        internal const int MaxScanHits = 512;

        // WPT_MEMORY_REQUEST / WPT_MEMORY_READ_RESPONSE 头部长度
        private const int MemoryRequestSize = 16;
        private const int MemoryReadHeaderSize = 16;
        private const int MemoryWriteResponseSize = 8;

        // 与驱动 WPT_HANDLE_ENTRY 保持一致：4 + 4 + 4 + 4 + 8 + 16*2 + 32*2 + 260*2 = 640 字节
        private const int HandleEntrySize = 640;

        // 响应头：Status + Total + Returned + Reserved = 16 字节
        // （驱动的 Entries 按 8 字节对齐，必须显式跳过 Reserved，否则所有字段错位 4 字节）
        private const int HandleHeaderSize = 16;
        private const int HandleBufferSize = 16 * 1024 * 1024;

        private const uint GenericRead = 0x80000000;
        private const uint GenericWrite = 0x40000000;
        // 进程查询与文件保护共用同一个控制设备，允许并发打开（驱动内部串行处理 IOCTL）
        private const uint FileShareReadWrite = 0x00000003;
        private const uint OpenExisting = 3;

        /// <summary>Win10 以下不显示驱动按钮，也不允许调用内核功能。</summary>
        public static bool IsWindows10OrLater => Environment.OSVersion.Version.Major >= 10;

        // 结束 / 冻结自身进程会让主程序无提示退出或卡死，统一拒绝
        private const int StatusAccessDenied = unchecked((int)0xC0000022);

        /// <summary>内核操作留痕：进程被静默终止后，app.log 最后一行即最后执行的驱动操作。</summary>
        private static readonly object DeviceLock = new();
        private static nint _cachedDevice;

        /// <summary>
        /// 复用驱动设备句柄。高频内存扫描时每 64 KB 都 CreateFile/CloseHandle
        /// 会产生上万次设备开关并让驱动反复创建/清理对象，是崩溃（0x80131506）
        /// 与性能问题的重要来源；这里缓存句柄，失效时自动重建。
        /// </summary>
        private static nint GetDevice()
        {
            lock (DeviceLock)
            {
                if (_cachedDevice != 0 && _cachedDevice != -1)
                {
                    return _cachedDevice;
                }

                nint device = CreateFileW(
                    DevicePath, GenericRead | GenericWrite, FileShareReadWrite, 0,
                    OpenExisting, 0, 0);
                if (device == 0 || device == -1)
                {
                    return 0;
                }

                _cachedDevice = device;
                return device;
            }
        }

        /// <summary>驱动重启/卸载后丢弃失效的缓存句柄。</summary>
        internal static void InvalidateDevice()
        {
            lock (DeviceLock)
            {
                if (_cachedDevice != 0 && _cachedDevice != -1)
                {
                    CloseHandle(_cachedDevice);
                }

                _cachedDevice = 0;
            }
        }

        private static void Trace(string action) => AppLog.Operation("驱动：" + action);

        private static bool IsSelfProcess(uint processId) =>
            processId == (uint)Environment.ProcessId;

        /// <summary>把 IOCTL 转成可读名称，便于日志定位。</summary>
        private static string IoctlName(uint ioctl) => ioctl switch
        {
            IoctlFileCreateDir => "创建目录",
            IoctlFileDeleteDir => "删除目录",
            IoctlFileCreateFile => "创建文件",
            IoctlFileCopy => "复制文件",
            IoctlForceDeleteFile => "强制删除文件",
            IoctlUnlockFile => "解锁文件",
            _ => $"IOCTL 0x{ioctl:X8}",
        };

        /// <summary>设备当前是否可打开（驱动已加载且服务在运行）。</summary>
        public static bool IsDriverRunning() => TryOpenDevice(out _);

        /// <summary>尝试打开设备；失败时返回 Win32 错误码，便于诊断。</summary>
        public static bool TryOpenDevice(out int win32Error)
        {
            nint device = CreateFileW(
                DevicePath, GenericRead | GenericWrite, FileShareReadWrite, 0, OpenExisting, 0, 0);
            if (device == 0 || device == -1)
            {
                win32Error = Marshal.GetLastWin32Error();
                return false;
            }

            win32Error = 0;
            CloseHandle(device);
            return true;
        }

        public static DriverCallState TerminateProcess(
            uint processId, ProcessKillMethod method, out int status)
        {
            if (IsSelfProcess(processId))
            {
                status = StatusAccessDenied;
                AppLog.Operation("驱动：已拒绝结束当前程序自身进程");
                return DriverCallState.Failed;
            }

            Trace($"结束进程 PID={processId} 方式={method}");
            byte[] input = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(0, 4), processId);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(4, 4), (uint)method);

            return SendSimple(IoctlTerminate, input, out status);
        }

        public static DriverCallState SetFrozen(uint processId, bool freeze, out int status)
        {
            if (IsSelfProcess(processId))
            {
                status = StatusAccessDenied;
                AppLog.Operation("驱动：已拒绝冻结当前程序自身进程");
                return DriverCallState.Failed;
            }

            Trace($"{(freeze ? "冻结" : "解冻")}进程 PID={processId}");
            byte[] input = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(0, 4), processId);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(4, 4), freeze ? 1u : 0u);

            return SendSimple(IoctlSetFrozen, input, out status);
        }

        public static DriverCallState SetProtected(uint processId, bool protect, out int status)
        {
            Trace($"{(protect ? "保护" : "取消保护")}进程 PID={processId}");
            byte[] input = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(0, 4), processId);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(4, 4), protect ? 1u : 0u);

            return SendSimple(IoctlSetProtected, input, out status);
        }

        /// <summary>查询进程是否在驱动的保护列表中。</summary>
        public static DriverCallState QueryProcessProtected(
            uint processId, out bool isProtected, out int status)
        {
            isProtected = false;
            status = 0;

            byte[] input = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(0, 4), processId);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(4, 4), 0u);

            nint device = CreateFileW(
                DevicePath, GenericRead | GenericWrite, FileShareReadWrite, 0, OpenExisting, 0, 0);
            if (device == 0 || device == -1)
            {
                status = Marshal.GetLastWin32Error();
                return DriverCallState.NotLoaded;
            }

            try
            {
                byte[] output = new byte[8];
                if (!DeviceIoControl(
                        device,
                        IoctlQueryProtected,
                        input,
                        (uint)input.Length,
                        output,
                        (uint)output.Length,
                        out _,
                        0))
                {
                    status = Marshal.GetLastWin32Error();
                    return DriverCallState.Failed;
                }

                status = BitConverter.ToInt32(output, 0);
                if (status < 0)
                {
                    return DriverCallState.Failed;
                }

                isProtected = BitConverter.ToUInt32(output, 4) != 0;
                return DriverCallState.Success;
            }
            finally
            {
                CloseHandle(device);
            }
        }

        /// <summary>枚举驱动当前保护的所有进程 PID。</summary>
        public static DriverCallState QueryProtectedProcesses(
            out List<uint> processIds, out int status)
        {
            const int headerSize = 12;
            const int capacity = 4096;

            processIds = new List<uint>();
            status = 0;

            nint device = CreateFileW(
                DevicePath, GenericRead | GenericWrite, FileShareReadWrite, 0, OpenExisting, 0, 0);
            if (device == 0 || device == -1)
            {
                status = Marshal.GetLastWin32Error();
                return DriverCallState.NotLoaded;
            }

            try
            {
                byte[] output = new byte[headerSize + capacity * sizeof(uint)];
                if (!DeviceIoControl(
                        device,
                        IoctlQueryProtectedList,
                        Array.Empty<byte>(),
                        0,
                        output,
                        (uint)output.Length,
                        out _,
                        0))
                {
                    status = Marshal.GetLastWin32Error();
                    return DriverCallState.Failed;
                }

                status = BitConverter.ToInt32(output, 0);
                if (status < 0)
                {
                    return DriverCallState.Failed;
                }

                uint returned = BitConverter.ToUInt32(output, 8);
                int max = (output.Length - headerSize) / sizeof(uint);
                if (returned > (uint)max)
                {
                    returned = (uint)max;
                }

                processIds.Capacity = (int)returned;
                for (int index = 0; index < returned; index++)
                {
                    processIds.Add(BitConverter.ToUInt32(
                        output, headerSize + index * sizeof(uint)));
                }

                return DriverCallState.Success;
            }
            finally
            {
                CloseHandle(device);
            }
        }

        /// <summary>
        /// 枚举进程句柄。heldByProcess 为 true 时返回该进程持有的句柄，
        /// 为 false 时返回其他进程指向该进程的句柄。
        /// </summary>
        public static DriverCallState QueryHandles(
            uint processId,
            bool heldByProcess,
            out List<ProcessHandleEntry> entries,
            out uint total,
            out int status)
        {
            entries = new List<ProcessHandleEntry>();
            total = 0;
            status = 0;

            byte[] input = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(0, 4), processId);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(4, 4), heldByProcess ? 0u : 1u);

            nint device = CreateFileW(
                DevicePath, GenericRead | GenericWrite, FileShareReadWrite, 0, OpenExisting, 0, 0);
            if (device == 0 || device == -1)
            {
                status = Marshal.GetLastWin32Error();
                return DriverCallState.NotLoaded;
            }

            try
            {
                byte[] output = new byte[HandleBufferSize];
                if (!DeviceIoControl(
                        device,
                        IoctlQueryHandles,
                        input,
                        (uint)input.Length,
                        output,
                        (uint)output.Length,
                        out _,
                        0))
                {
                    status = Marshal.GetLastWin32Error();
                    return DriverCallState.Failed;
                }

                status = BitConverter.ToInt32(output, 0);
                if (status < 0)
                {
                    return DriverCallState.Failed;
                }

                total = BitConverter.ToUInt32(output, 4);
                uint returned = BitConverter.ToUInt32(output, 8);
                int capacity = (output.Length - HandleHeaderSize) / HandleEntrySize;
                if (returned > capacity)
                {
                    returned = (uint)capacity;
                }

                entries.Capacity = (int)returned;
                for (int index = 0; index < returned; index++)
                {
                    int offset = HandleHeaderSize + index * HandleEntrySize;
                    entries.Add(new ProcessHandleEntry(
                        BitConverter.ToUInt32(output, offset),
                        BitConverter.ToUInt32(output, offset + 4),
                        BitConverter.ToUInt32(output, offset + 8),
                        BitConverter.ToUInt64(output, offset + 16),
                        ReadUnicode(output, offset + 24, 16),
                        ReadUnicode(output, offset + 56, 32),
                        ReadUnicode(output, offset + 120, 260)));
                }

                return DriverCallState.Success;
            }
            finally
            {
                CloseHandle(device);
            }
        }

        /// <summary>废除（关闭）指定进程内的一个句柄。</summary>
        public static DriverCallState CloseHandle(
            uint processId, ulong handleValue, out int status)
        {
            Trace($"关闭句柄 PID={processId} 句柄=0x{handleValue:X}");
            byte[] input = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(0, 4), processId);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(4, 4), 0);
            BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(8, 8), handleValue);

            return SendSimple(IoctlCloseHandle, input, out status);
        }

        /// <summary>
        /// 强制删除文件：内核先关闭所有指向该文件的句柄，再以文件系统卷设备为
        /// 设备提示打开（绕过 Minifilter）并直接下发删除请求。
        /// </summary>
        public static DriverCallState ForceDeleteFile(
            string ntPath, out int closedHandles, out int status, out int stage, out int openMode)
        {
            closedHandles = 0;
            status = 0;
            stage = 0;
            openMode = 0;

            if (string.IsNullOrEmpty(ntPath))
            {
                status = 87; // ERROR_INVALID_PARAMETER
                return DriverCallState.Failed;
            }

            Trace($"强制删除文件 {ntPath}");
            byte[] pathBytes = Encoding.Unicode.GetBytes(ntPath + "\0");
            byte[] input = new byte[8 + pathBytes.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(0, 4), (uint)ntPath.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(4, 4), 0);
            pathBytes.CopyTo(input, 8);

            nint device = CreateFileW(
                DevicePath, GenericRead | GenericWrite, FileShareReadWrite, 0, OpenExisting, 0, 0);
            if (device == 0 || device == -1)
            {
                status = Marshal.GetLastWin32Error();
                return DriverCallState.NotLoaded;
            }

            try
            {
                byte[] output = new byte[16];
                if (!DeviceIoControl(
                        device,
                        IoctlForceDeleteFile,
                        input,
                        (uint)input.Length,
                        output,
                        (uint)output.Length,
                        out _,
                        0))
                {
                    status = Marshal.GetLastWin32Error();
                    return DriverCallState.Failed;
                }

                status = BitConverter.ToInt32(output, 0);
                closedHandles = (int)BitConverter.ToUInt32(output, 4);
                stage = (int)BitConverter.ToUInt32(output, 8);
                openMode = (int)BitConverter.ToUInt32(output, 12);
                return status >= 0 ? DriverCallState.Success : DriverCallState.Failed;
            }
            finally
            {
                CloseHandle(device);
            }
        }

        /// <summary>
        /// 解除文件占用：关闭所有指向该文件的用户态句柄（系统进程句柄只统计、不关闭）。
        /// </summary>
        public static DriverCallState UnlockFile(
            string ntPath,
            out int totalHandles,
            out int closedHandles,
            out int skippedHandles,
            out int status)
        {
            totalHandles = 0;
            closedHandles = 0;
            skippedHandles = 0;
            status = 0;

            if (string.IsNullOrEmpty(ntPath))
            {
                status = 87; // ERROR_INVALID_PARAMETER
                return DriverCallState.Failed;
            }

            Trace($"解锁文件 {ntPath}");
            byte[] pathBytes = Encoding.Unicode.GetBytes(ntPath + "\0");
            byte[] input = new byte[8 + pathBytes.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(0, 4), (uint)ntPath.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(4, 4), 0);
            pathBytes.CopyTo(input, 8);

            nint device = CreateFileW(
                DevicePath, GenericRead | GenericWrite, FileShareReadWrite, 0, OpenExisting, 0, 0);
            if (device == 0 || device == -1)
            {
                status = Marshal.GetLastWin32Error();
                return DriverCallState.NotLoaded;
            }

            try
            {
                byte[] output = new byte[16];
                if (!DeviceIoControl(
                        device,
                        IoctlUnlockFile,
                        input,
                        (uint)input.Length,
                        output,
                        (uint)output.Length,
                        out _,
                        0))
                {
                    status = Marshal.GetLastWin32Error();
                    return DriverCallState.Failed;
                }

                status = BitConverter.ToInt32(output, 0);
                totalHandles = (int)BitConverter.ToUInt32(output, 4);
                closedHandles = (int)BitConverter.ToUInt32(output, 8);
                skippedHandles = (int)BitConverter.ToUInt32(output, 12);
                return status >= 0 ? DriverCallState.Success : DriverCallState.Failed;
            }
            finally
            {
                CloseHandle(device);
            }
        }

        /// <summary>内核复制单个文件（源 / 目标均为 NT 设备路径，目标必须不存在）。</summary>
        public static DriverCallState KernelCopyFile(
            string ntSource, string ntDestination, out int status)
        {
            status = 0;
            if (string.IsNullOrEmpty(ntSource) || string.IsNullOrEmpty(ntDestination))
            {
                status = unchecked((int)0xC000000D); // STATUS_INVALID_PARAMETER
                return DriverCallState.Failed;
            }

            Trace($"内核复制 {ntSource} → {ntDestination}");
            byte[] sourceBytes = Encoding.Unicode.GetBytes(ntSource);
            byte[] destinationBytes = Encoding.Unicode.GetBytes(ntDestination);
            byte[] input = new byte[8 + sourceBytes.Length + 2 + destinationBytes.Length + 2];
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(0, 4), (uint)ntSource.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(4, 4), (uint)ntDestination.Length);
            sourceBytes.CopyTo(input, 8);
            destinationBytes.CopyTo(input, 8 + sourceBytes.Length + 2);

            return SendSimple(IoctlFileCopy, input, out status);
        }

        /// <summary>当前运行的内核驱动是否支持内核复制（旧版驱动没有 0x814）。</summary>
        public static bool IsKernelCopySupported()
        {
            nint device = CreateFileW(
                DevicePath, GenericRead | GenericWrite, FileShareReadWrite, 0, OpenExisting, 0, 0);
            if (device == 0 || device == -1)
            {
                return false;
            }

            try
            {
                // 空请求：新驱动会返回 STATUS_INVALID_PARAMETER，旧驱动直接不支持该 IOCTL
                byte[] input = new byte[8];
                byte[] output = new byte[4];
                bool ok = DeviceIoControl(
                    device,
                    IoctlFileCopy,
                    input,
                    (uint)input.Length,
                    output,
                    (uint)output.Length,
                    out _,
                    IntPtr.Zero);
                if (!ok)
                {
                    return false;
                }

                int status = BinaryPrimitives.ReadInt32LittleEndian(output);
                return status == unchecked((int)0xC000000D);
            }
            finally
            {
                CloseHandle(device);
            }
        }

        /// <summary>内核创建目录（已存在视为成功）。</summary>
        public static DriverCallState KernelCreateDirectory(string ntPath, out int status) =>
            SendPathIoctl(IoctlFileCreateDir, ntPath, out status);

        /// <summary>内核删除空目录（用于剪贴完成后自底向上清理源目录）。</summary>
        public static DriverCallState KernelDeleteDirectory(string ntPath, out int status) =>
            SendPathIoctl(IoctlFileDeleteDir, ntPath, out status);

        /// <summary>内核创建空文件（已存在视为成功）。</summary>
        public static DriverCallState KernelCreateFile(string ntPath, out int status) =>
            SendPathIoctl(IoctlFileCreateFile, ntPath, out status);

        /// <summary>
        /// 设置窗口的 Z 序层级（ZBID）；由驱动直调 win32kfull 内部函数完成。
        /// stage 为驱动报告的失败环节，detail 为诊断细节（模块内偏移或指针值）。
        /// </summary>
        public static DriverCallState SetWindowBand(
            nint hwnd, uint band, out int status, out uint stage, out ulong detail)
        {
            status = 0;
            stage = 0;
            detail = 0;

            Trace($"设置窗口层级 句柄=0x{hwnd:X} Band={band}");

            // WPT_WINDOW_BAND_REQUEST：8 字节 HWND + 4 字节 Band + 4 字节保留
            byte[] input = new byte[16];
            BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(0, 8), hwnd.ToInt64());
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(8, 4), band);

            nint device = CreateFileW(
                DevicePath, GenericRead | GenericWrite, FileShareReadWrite, 0, OpenExisting, 0, 0);
            if (device == 0 || device == -1)
            {
                status = Marshal.GetLastWin32Error();
                return DriverCallState.NotLoaded;
            }

            try
            {
                // WPT_WINDOW_BAND_RESPONSE：4 字节结果 + 4 字节阶段 + 8 字节细节
                byte[] output = new byte[16];
                if (!DeviceIoControl(
                        device,
                        IoctlSetWindowBand,
                        input,
                        (uint)input.Length,
                        output,
                        (uint)output.Length,
                        out _,
                        0))
                {
                    status = Marshal.GetLastWin32Error();
                    return DriverCallState.Failed;
                }

                status = BinaryPrimitives.ReadInt32LittleEndian(output.AsSpan(0, 4));
                stage = BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(4, 4));
                detail = BinaryPrimitives.ReadUInt64LittleEndian(output.AsSpan(8, 8));
                return status >= 0 ? DriverCallState.Success : DriverCallState.Failed;
            }
            finally
            {
                CloseHandle(device);
            }
        }

        /// <summary>
        /// 读取目标进程的一段虚拟内存。驱动在目标进程上下文中读取，不可读的字节填 0；
        /// buffer 始终为请求的完整长度，read 为实际成功读取的字节数。
        /// processId 为 0 时读取当前进程（调用方）。
        /// </summary>
        public static DriverCallState ReadMemory(
            uint processId,
            ulong address,
            int length,
            out byte[] buffer,
            out int read,
            out int status)
        {
            buffer = Array.Empty<byte>();
            read = 0;
            status = 0;

            if (length <= 0 || length > MaxMemoryLength)
            {
                status = unchecked((int)0xC000000D); // STATUS_INVALID_PARAMETER
                return DriverCallState.Failed;
            }

            // WPT_MEMORY_REQUEST：8 字节地址 + 4 字节长度 + 4 字节进程 ID
            byte[] input = new byte[MemoryRequestSize];
            BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(0, 8), address);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(8, 4), (uint)length);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(12, 4), processId);

            nint device = GetDevice();
            if (device == 0)
            {
                status = Marshal.GetLastWin32Error();
                return DriverCallState.NotLoaded;
            }

            try
            {
                byte[] output = new byte[MemoryReadHeaderSize + length];
                if (!DeviceIoControl(
                        device,
                        IoctlReadMemory,
                        input,
                        (uint)input.Length,
                        output,
                        (uint)output.Length,
                        out _,
                        0))
                {
                    status = Marshal.GetLastWin32Error();
                    if (status == 6) // ERROR_INVALID_HANDLE：驱动被重载，丢弃缓存句柄
                    {
                        InvalidateDevice();
                    }

                    return DriverCallState.Failed;
                }

                status = BinaryPrimitives.ReadInt32LittleEndian(output.AsSpan(0, 4));
                read = BinaryPrimitives.ReadInt32LittleEndian(output.AsSpan(4, 4));
                if (status < 0)
                {
                    return DriverCallState.Failed;
                }

                if (read < 0 || read > length)
                {
                    read = 0;
                }

                buffer = new byte[length];
                Array.Copy(output, MemoryReadHeaderSize, buffer, 0, length);
                return DriverCallState.Success;
            }
            catch
            {
                InvalidateDevice();
                throw;
            }
        }

        /// <summary>
        /// 在目标进程 [address, address+length) 内扫描 pattern，由驱动完成逐块读取与匹配。
        /// 用户态不再分配 64 KB 缓冲、也不再每块一次 IOCTL。hits 返回命中地址；
        /// truncated 表示命中数超过上限被截断。需驱动支持 IOCTL 0x827。
        /// </summary>
        public static DriverCallState ScanMemory(
            uint processId,
            ulong address,
            int length,
            byte[] pattern,
            bool[] wildcard,
            out ulong[] hits,
            out bool truncated,
            out int scanned,
            out int status)
        {
            hits = Array.Empty<ulong>();
            truncated = false;
            scanned = 0;
            status = 0;

            if (pattern == null || pattern.Length == 0 || pattern.Length > MaxScanPattern)
            {
                status = unchecked((int)0xC000000D); // STATUS_INVALID_PARAMETER
                return DriverCallState.Failed;
            }

            if (wildcard == null || wildcard.Length != pattern.Length)
            {
                status = unchecked((int)0xC000000D);
                return DriverCallState.Failed;
            }

            if (length <= 0 || length > MaxScanLength)
            {
                status = unchecked((int)0xC000000D);
                return DriverCallState.Failed;
            }

            int wildcardBytes = (pattern.Length + 7) / 8;
            byte[] input = new byte[24 + pattern.Length + wildcardBytes];
            BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(0, 8), address);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(8, 4), (uint)length);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(12, 4), processId);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(16, 4), (uint)pattern.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(20, 4), MaxScanHits);
            pattern.CopyTo(input, 24);

            for (int i = 0; i < pattern.Length; i++)
            {
                if (wildcard[i])
                {
                    input[24 + pattern.Length + (i >> 3)] |= (byte)(1 << (i & 7));
                }
            }

            byte[] output = new byte[16 + MaxScanHits * 8];

            nint device = GetDevice();
            if (device == 0)
            {
                status = Marshal.GetLastWin32Error();
                return DriverCallState.NotLoaded;
            }

            if (!DeviceIoControl(
                    device,
                    IoctlScanMemory,
                    input,
                    (uint)input.Length,
                    output,
                    (uint)output.Length,
                    out _,
                    0))
            {
                status = Marshal.GetLastWin32Error();
                if (status == 6)
                {
                    InvalidateDevice();
                }

                return DriverCallState.Failed;
            }

            status = BinaryPrimitives.ReadInt32LittleEndian(output.AsSpan(0, 4));
            scanned = BinaryPrimitives.ReadInt32LittleEndian(output.AsSpan(4, 4));
            int hitCount = BinaryPrimitives.ReadInt32LittleEndian(output.AsSpan(8, 4));
            truncated = BinaryPrimitives.ReadInt32LittleEndian(output.AsSpan(12, 4)) != 0;

            if (status < 0)
            {
                return DriverCallState.Failed;
            }

            if (hitCount < 0 || hitCount > MaxScanHits)
            {
                hitCount = 0;
            }

            hits = new ulong[hitCount];
            for (int i = 0; i < hitCount; i++)
            {
                hits[i] = BinaryPrimitives.ReadUInt64LittleEndian(output.AsSpan(16 + i * 8, 8));
            }

            return DriverCallState.Success;
        }

        /// <summary>
        /// 写入目标进程的一段虚拟内存。驱动写入前会校验目标内存可读可写，
        /// 验证失败则不写入任何字节；written 为实际写入的字节数。
        /// processId 为 0 时写入当前进程（调用方）。
        /// </summary>
        public static DriverCallState WriteMemory(
            uint processId,
            ulong address,
            byte[] data,
            out int written,
            out int status)
        {
            written = 0;
            status = 0;

            if (data == null || data.Length == 0 || data.Length > MaxMemoryLength)
            {
                status = unchecked((int)0xC000000D);
                return DriverCallState.Failed;
            }

            Trace($"写入内存 PID={processId} 地址=0x{address:X16} 长度={data.Length}");

            // 输入 = WPT_MEMORY_REQUEST + 待写入字节
            byte[] input = new byte[MemoryRequestSize + data.Length];
            BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(0, 8), address);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(8, 4), (uint)data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(12, 4), processId);
            data.CopyTo(input, MemoryRequestSize);

            nint device = GetDevice();
            if (device == 0)
            {
                status = Marshal.GetLastWin32Error();
                return DriverCallState.NotLoaded;
            }

            try
            {
                byte[] output = new byte[MemoryWriteResponseSize];
                if (!DeviceIoControl(
                        device,
                        IoctlWriteMemory,
                        input,
                        (uint)input.Length,
                        output,
                        (uint)output.Length,
                        out _,
                        0))
                {
                    status = Marshal.GetLastWin32Error();
                    return DriverCallState.Failed;
                }

                status = BinaryPrimitives.ReadInt32LittleEndian(output.AsSpan(0, 4));
                written = BinaryPrimitives.ReadInt32LittleEndian(output.AsSpan(4, 4));
                return status >= 0 ? DriverCallState.Success : DriverCallState.Failed;
            }
            catch
            {
                InvalidateDevice();
                throw;
            }
        }

        /// <summary>
        /// 枚举指定进程的线程。threads 最多返回 1024 条，total 为进程实际线程总数。
        /// </summary>
        public static DriverCallState EnumerateThreads(
            uint processId, out List<ThreadEntry> threads, out int total, out int status)
        {
            const int entrySize = 72;
            const int headerSize = 16;
            const int capacity = 1024;

            threads = new List<ThreadEntry>();
            total = 0;
            status = 0;

            byte[] input = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(0, 4), processId);

            nint device = CreateFileW(
                DevicePath, GenericRead | GenericWrite, FileShareReadWrite, 0, OpenExisting, 0, 0);
            if (device == 0 || device == -1)
            {
                status = Marshal.GetLastWin32Error();
                return DriverCallState.NotLoaded;
            }

            try
            {
                byte[] output = new byte[headerSize + entrySize * capacity];
                if (!DeviceIoControl(
                        device,
                        IoctlEnumThreads,
                        input,
                        (uint)input.Length,
                        output,
                        (uint)output.Length,
                        out uint returned,
                        0))
                {
                    status = Marshal.GetLastWin32Error();
                    return DriverCallState.Failed;
                }

                status = BinaryPrimitives.ReadInt32LittleEndian(output.AsSpan(0, 4));
                total = (int)BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(4, 4));
                int count = (int)BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(8, 4));

                if (status < 0)
                {
                    return DriverCallState.Failed;
                }

                // 以实际返回字节数为准，避免读取超出有效数据
                int available = returned > (uint)output.Length ? output.Length : (int)returned;
                int maxByBuffer = available >= headerSize
                    ? Math.Min(count, (available - headerSize) / entrySize)
                    : 0;

                for (int index = 0; index < maxByBuffer; index++)
                {
                    var span = output.AsSpan(headerSize + index * entrySize, entrySize);
                    threads.Add(new ThreadEntry(
                        BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(0, 4)),
                        BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(4, 4)),
                        BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(8, 4)),
                        BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(12, 4)) != 0,
                        BinaryPrimitives.ReadInt32LittleEndian(span.Slice(16, 4)),
                        BinaryPrimitives.ReadInt32LittleEndian(span.Slice(20, 4)),
                        BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(32, 8)),
                        BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(40, 8)),
                        BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(48, 8)),
                        BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(56, 8)),
                        BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(64, 8))));
                }

                return DriverCallState.Success;
            }
            finally
            {
                CloseHandle(device);
            }
        }

        /// <summary>
        /// 内核方式结束线程的第一步：校验线程归属并临时解除本驱动的保护。
        /// wasProtected 为 true 表示结束失败时需要恢复保护。
        /// </summary>
        public static DriverCallState PrepareThreadTerminate(
            uint processId, uint threadId, out bool wasProtected, out int status)
        {
            wasProtected = false;
            status = 0;

            if (IsSelfProcess(processId))
            {
                status = StatusAccessDenied;
                AppLog.Operation("驱动：已拒绝结束当前程序自身的线程");
                return DriverCallState.Failed;
            }

            Trace($"准备结束线程 PID={processId} TID={threadId}");

            byte[] input = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(0, 4), processId);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(4, 4), threadId);

            nint device = CreateFileW(
                DevicePath, GenericRead | GenericWrite, FileShareReadWrite, 0, OpenExisting, 0, 0);
            if (device == 0 || device == -1)
            {
                status = Marshal.GetLastWin32Error();
                return DriverCallState.NotLoaded;
            }

            try
            {
                byte[] output = new byte[8];
                if (!DeviceIoControl(
                        device,
                        IoctlTerminateThread,
                        input,
                        (uint)input.Length,
                        output,
                        (uint)output.Length,
                        out _,
                        0))
                {
                    status = Marshal.GetLastWin32Error();
                    return DriverCallState.Failed;
                }

                status = BinaryPrimitives.ReadInt32LittleEndian(output.AsSpan(0, 4));
                wasProtected = BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(4, 4)) != 0;
                return status >= 0 ? DriverCallState.Success : DriverCallState.Failed;
            }
            finally
            {
                CloseHandle(device);
            }
        }

        /// <summary>保护 / 取消保护单个线程（由驱动的 Ob 回调剥离危险权限）。</summary>
        public static DriverCallState SetThreadProtected(
            uint processId, uint threadId, bool protect, out int status)
        {
            status = 0;

            Trace($"{(protect ? "保护" : "取消保护")}线程 PID={processId} TID={threadId}");
            byte[] input = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(0, 4), processId);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(4, 4), threadId);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(8, 4), protect ? 1u : 0u);

            nint device = CreateFileW(
                DevicePath, GenericRead | GenericWrite, FileShareReadWrite, 0, OpenExisting, 0, 0);
            if (device == 0 || device == -1)
            {
                status = Marshal.GetLastWin32Error();
                return DriverCallState.NotLoaded;
            }

            try
            {
                byte[] output = new byte[4];
                if (!DeviceIoControl(
                        device,
                        IoctlProtectThread,
                        input,
                        (uint)input.Length,
                        output,
                        (uint)output.Length,
                        out _,
                        0))
                {
                    status = Marshal.GetLastWin32Error();
                    return DriverCallState.Failed;
                }

                status = BinaryPrimitives.ReadInt32LittleEndian(output.AsSpan(0, 4));
                return status >= 0 ? DriverCallState.Success : DriverCallState.Failed;
            }
            finally
            {
                CloseHandle(device);
            }
        }

        private static DriverCallState SendPathIoctl(uint ioctl, string ntPath, out int status)
        {
            Trace($"{IoctlName(ioctl)} 路径={ntPath}");
            status = 0;
            if (string.IsNullOrEmpty(ntPath))
            {
                status = unchecked((int)0xC000000D);
                return DriverCallState.Failed;
            }

            // WPT_FILE_PATH_REQUEST：4 字节 PathChars + 以 '\0' 结尾的路径
            byte[] pathBytes = Encoding.Unicode.GetBytes(ntPath + "\0");
            byte[] input = new byte[4 + pathBytes.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(0, 4), (uint)ntPath.Length);
            pathBytes.CopyTo(input, 4);

            return SendSimple(ioctl, input, out status);
        }

        // ------------------------------------------------------------------
        // 勒索病毒防护（诱饵文件监控）
        // ------------------------------------------------------------------

        /// <summary>开启 / 关闭诱饵监控；IgnoreProcessId 为本程序 PID（自身写入不计入）。</summary>
        public static DriverCallState SetRansomwareEnabled(
            bool enabled, uint ignoreProcessId, out int status)
        {
            byte[] input = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(0, 4), enabled ? 1u : 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(4, 4), ignoreProcessId);
            return SendSimple(IoctlRansomwareEnabled, input, out status);
        }

        /// <summary>登记一个诱饵文件（NT 设备路径）。</summary>
        public static DriverCallState AddRansomwareBait(string ntPath, out int status)
        {
            if (string.IsNullOrEmpty(ntPath))
            {
                status = 87; // ERROR_INVALID_PARAMETER
                return DriverCallState.Failed;
            }

            // 与驱动 WPT_FILE_PATH_REQUEST 一致：PathChars(4) 后直接跟以 '\0' 结尾的路径
            byte[] pathBytes = Encoding.Unicode.GetBytes(ntPath + "\0");
            byte[] input = new byte[4 + pathBytes.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(0, 4), (uint)ntPath.Length);
            pathBytes.CopyTo(input, 4);

            return SendSimple(IoctlRansomwareAddBait, input, out status);
        }

        /// <summary>清空所有已登记的诱饵文件与事件统计。</summary>
        public static DriverCallState ClearRansomwareBaits(out int status) =>
            SendSimple(IoctlRansomwareClearBaits, Array.Empty<byte>(), out status);

        /// <summary>读取一条待处理告警；没有告警时返回 false。</summary>
        public static bool TryPollRansomwareAlert(out RansomwareAlert alert)
        {
            alert = default;

            nint device = CreateFileW(
                DevicePath, GenericRead | GenericWrite, FileShareReadWrite, 0, OpenExisting, 0, 0);
            if (device == 0 || device == -1)
            {
                return false;
            }

            try
            {
                byte[] output = new byte[32];
                if (!DeviceIoControl(
                        device,
                        IoctlRansomwarePoll,
                        Array.Empty<byte>(),
                        0,
                        output,
                        (uint)output.Length,
                        out _,
                        0))
                {
                    return false;
                }

                if (BitConverter.ToUInt32(output, 0) == 0)
                {
                    return false;
                }

                alert = new RansomwareAlert(
                    BitConverter.ToUInt32(output, 4),
                    BitConverter.ToUInt32(output, 8),
                    BitConverter.ToInt64(output, 16),
                    BitConverter.ToInt64(output, 24));
                return true;
            }
            finally
            {
                CloseHandle(device);
            }
        }

        /// <summary>清除指定进程的统计与告警（放行 / 拦截后调用）。</summary>
        public static DriverCallState ReleaseRansomware(uint processId, out int status)
        {
            byte[] input = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(0, 4), processId);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(4, 4), 0u);
            return SendSimple(IoctlRansomwareRelease, input, out status);
        }

        private static DriverCallState SendSimple(uint ioctl, byte[] input, out int status)
        {
            status = 0;

            nint device = CreateFileW(
                DevicePath, GenericRead | GenericWrite, FileShareReadWrite, 0, OpenExisting, 0, 0);
            if (device == 0 || device == -1)
            {
                status = Marshal.GetLastWin32Error();
                return DriverCallState.NotLoaded;
            }

            try
            {
                byte[] output = new byte[4];
                if (!DeviceIoControl(
                        device,
                        ioctl,
                        input,
                        (uint)input.Length,
                        output,
                        (uint)output.Length,
                        out _,
                        0))
                {
                    status = Marshal.GetLastWin32Error();
                    return DriverCallState.Failed;
                }

                status = BitConverter.ToInt32(output, 0);
                return status >= 0 ? DriverCallState.Success : DriverCallState.Failed;
            }
            finally
            {
                CloseHandle(device);
            }
        }

        private static string ReadUnicode(byte[] buffer, int offset, int charCount)
        {
            int length = 0;
            while (length < charCount && BitConverter.ToUInt16(buffer, offset + length * 2) != 0)
            {
                length++;
            }

            return length == 0
                ? string.Empty
                : Encoding.Unicode.GetString(buffer, offset, length * 2);
        }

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
            byte[] inputBuffer,
            uint inputBufferSize,
            byte[] outputBuffer,
            uint outputBufferSize,
            out uint bytesReturned,
            nint overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(nint handle);
    }
}
