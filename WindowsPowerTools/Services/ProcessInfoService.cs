using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.UI.Xaml.Media;

namespace WindowsPowerTools.Services
{
    /// <summary>进程列表中的一项（PID 与名称先出现，其余信息在进入视口后补齐）。</summary>
    public sealed class ProcessInfo : INotifyPropertyChanged
    {
        private ImageSource? _icon;
        private string _name = string.Empty;
        private string _executablePath = string.Empty;
        private double _cpuPercent;
        private long _workingSetBytes;
        private string _publisher = string.Empty;
        private string _commandLine = string.Empty;
        private int _threadCount;

        public uint ProcessId { get; init; }

        /// <summary>显示名（优先使用可执行文件名，含扩展名）。</summary>
        public string Name
        {
            get => _name;
            set
            {
                if (string.Equals(_name, value, StringComparison.Ordinal))
                {
                    return;
                }

                _name = value;
                OnPropertyChanged(nameof(Name));
            }
        }

        public string ExecutablePath
        {
            get => _executablePath;
            set
            {
                if (string.Equals(_executablePath, value, StringComparison.Ordinal))
                {
                    return;
                }

                _executablePath = value;
                OnPropertyChanged(nameof(ExecutablePath));
            }
        }

        /// <summary>CPU 占用（已按逻辑处理器数量归一化，0-100）。</summary>
        public double CpuPercent
        {
            get => _cpuPercent;
            set
            {
                if (Math.Abs(_cpuPercent - value) < 0.0005)
                {
                    return;
                }

                _cpuPercent = value;
                OnPropertyChanged(nameof(CpuPercent));
                OnPropertyChanged(nameof(CpuText));
            }
        }

        public long WorkingSetBytes
        {
            get => _workingSetBytes;
            set
            {
                if (_workingSetBytes == value)
                {
                    return;
                }

                _workingSetBytes = value;
                OnPropertyChanged(nameof(WorkingSetBytes));
                OnPropertyChanged(nameof(MemoryText));
                OnPropertyChanged(nameof(MemoryPercentText));
            }
        }

        public string Publisher
        {
            get => _publisher;
            set
            {
                if (string.Equals(_publisher, value, StringComparison.Ordinal))
                {
                    return;
                }

                _publisher = value;
                OnPropertyChanged(nameof(Publisher));
                OnPropertyChanged(nameof(PublisherText));
            }
        }

        public string CommandLine
        {
            get => _commandLine;
            set
            {
                if (string.Equals(_commandLine, value, StringComparison.Ordinal))
                {
                    return;
                }

                _commandLine = value;
                OnPropertyChanged(nameof(CommandLine));
            }
        }

        public int ThreadCount
        {
            get => _threadCount;
            set
            {
                if (_threadCount == value)
                {
                    return;
                }

                _threadCount = value;
                OnPropertyChanged(nameof(ThreadCount));
                OnPropertyChanged(nameof(ThreadText));
            }
        }

        public string CpuText => CpuPercent < 0.05 ? "0%" : $"{CpuPercent:0.0}%";

        public string MemoryText => $"{WorkingSetBytes / 1048576.0:0.0} MB ({MemoryPercentText})";

        public string MemoryPercentText
        {
            get
            {
                long total = ProcessInfoService.TotalPhysicalMemory;
                return total > 0 ? $"{WorkingSetBytes * 100.0 / total:0.0}%" : "-";
            }
        }

        public string PublisherText => Publisher.Length == 0 ? Localization.T("WindowNone") : Publisher;

        public string ThreadText => ThreadCount.ToString();

        public string PidText => ProcessId.ToString();

        /// <summary>进程图标（异步加载，加载前为 null）。</summary>
        public ImageSource? Icon
        {
            get => _icon;
            set
            {
                if (ReferenceEquals(_icon, value))
                {
                    return;
                }

                _icon = value;
                OnPropertyChanged(nameof(Icon));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged(string name) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>轻量枚举结果：只有 PID 与名称。</summary>
    public readonly record struct ProcessBasic(uint ProcessId, string Name);

    /// <summary>按需读取的进程详情快照（在后台线程生成，回到 UI 线程套用）。</summary>
    public readonly record struct ProcessSnapshot(
        string ExecutablePath,
        string CommandLine,
        double CpuPercent,
        long WorkingSetBytes,
        string Publisher,
        int ThreadCount);

    /// <summary>进程属性子窗口所需的完整信息。</summary>
    public sealed class ProcessDetails
    {
        public uint ProcessId { get; init; }

        public string Name { get; init; } = string.Empty;

        public string ExecutablePath { get; init; } = string.Empty;

        public uint ParentProcessId { get; init; }

        public string CommandLine { get; init; } = string.Empty;

        public int SessionId { get; init; }

        public string Owner { get; init; } = string.Empty;

        public DateTime? StartTime { get; init; }

        public TimeSpan CpuTime { get; init; }

        public int HandleCount { get; init; }

        public int ThreadCount { get; init; }

        public long WorkingSetBytes { get; init; }

        public long PrivateBytes { get; init; }

        /// <summary>是否 64 位进程（IsWow64Process2 判定）。</summary>
        public bool Is64Bit { get; init; }

        /// <summary>是否为 WOW64（32 位进程运行在 64 位系统上）。</summary>
        public bool IsWow64 { get; init; }

        /// <summary>是否成功读取到架构信息（受保护进程可能读不到）。</summary>
        public bool ArchitectureKnown { get; init; }

        /// <summary>完整性级别（已本地化）。</summary>
        public string IntegrityLevel { get; init; } = string.Empty;
    }

    /// <summary>
    /// 进程工具：枚举进程并采样 CPU / 内存，读取进程属性，
    /// 以及结束、挂起 / 恢复、设置关键进程、复制令牌等原生操作。
    /// </summary>
    public static class ProcessInfoService
    {
        private const uint ProcessTerminate = 0x0001;
        private const uint ProcessSetInformation = 0x0200;
        private const uint ProcessQueryInformation = 0x0400;
        private const uint ProcessQueryLimitedInformation = 0x1000;
        private const uint ProcessSuspendResume = 0x0800;

        private const uint TokenQuery = 0x0008;

        private const int TokenUserClass = 1;
        private const int TokenIntegrityLevelClass = 25;

        private const int ProcessBasicInformationClass = 0;
        private const int ProcessCommandLineInformationClass = 60;
        private const int ProcessBreakOnTerminationClass = 29;

        private const ushort ImageFileMachineUnknown = 0;

        /// <summary>物理内存总量（字节），用于计算内存百分比。</summary>
        public static long TotalPhysicalMemory { get; private set; }

        private static readonly object SampleSync = new();

        /// <summary>各进程上次的 CPU 采样（按 PID），用于计算两次采样之间的占用率。</summary>
        private static Dictionary<uint, (DateTime Time, TimeSpan Cpu)> _cpuSamples = new();

        private static long _lastSamplePrune;

        private static readonly ConcurrentDictionary<string, string> PublisherCache =
            new(StringComparer.OrdinalIgnoreCase);

        // ------------------------------------------------------------------
        // 枚举
        // ------------------------------------------------------------------

        /// <summary>轻量枚举：只取 PID 与名称，不打开进程（刷新列表的第一阶段）。</summary>
        public static List<ProcessBasic> EnumerateBasics()
        {
            TotalPhysicalMemory = ReadTotalPhysicalMemory();

            Process[] processes;
            try
            {
                processes = Process.GetProcesses();
            }
            catch
            {
                return new List<ProcessBasic>();
            }

            var result = new List<ProcessBasic>(processes.Length);

            foreach (Process process in processes)
            {
                try
                {
                    uint processId = (uint)process.Id;
                    string name = SafeProcessName(process);
                    result.Add(new ProcessBasic(
                        processId,
                        name.Length > 0 ? name : $"PID {processId}"));
                }
                catch
                {
                    // 进程在枚举过程中退出
                }
                finally
                {
                    process.Dispose();
                }
            }

            PruneCpuSamples();
            return result;
        }

        /// <summary>在后台线程读取单个进程的详情快照（CPU / 内存 / 发布者 / 命令行 / 线程数）。</summary>
        public static ProcessSnapshot ReadSnapshot(uint processId)
        {
            nint handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
            string path = string.Empty;
            string commandLine = string.Empty;
            if (handle != 0)
            {
                try
                {
                    path = QueryImagePath(handle);
                    commandLine = ReadCommandLine(handle);
                }
                finally
                {
                    CloseHandle(handle);
                }
            }

            long workingSet = 0;
            int threadCount = 0;
            double cpuPercent = 0;

            try
            {
                using Process process = Process.GetProcessById((int)processId);

                try
                {
                    workingSet = process.WorkingSet64;
                }
                catch
                {
                    // 受保护进程无法读取内存
                }

                try
                {
                    threadCount = process.Threads.Count;
                }
                catch
                {
                    // 忽略
                }

                try
                {
                    cpuPercent = UpdateCpuSample(processId, process.TotalProcessorTime);
                }
                catch
                {
                    // 进程已退出或无权访问
                }
            }
            catch
            {
                // 进程可能已经退出
            }

            return new ProcessSnapshot(
                path, commandLine, cpuPercent, workingSet, ReadPublisher(path), threadCount);
        }

        /// <summary>记录本次 CPU 采样并返回与上次采样之间的占用率（按逻辑处理器归一化）。</summary>
        private static double UpdateCpuSample(uint processId, TimeSpan cpu)
        {
            DateTime now = DateTime.UtcNow;

            lock (SampleSync)
            {
                double percent = 0;

                if (_cpuSamples.TryGetValue(processId, out (DateTime Time, TimeSpan Cpu) last))
                {
                    double elapsedMs = (now - last.Time).TotalMilliseconds;
                    if (elapsedMs >= 200)
                    {
                        double usedMs = (cpu - last.Cpu).TotalMilliseconds;
                        percent = Math.Clamp(
                            usedMs / (elapsedMs * Environment.ProcessorCount) * 100.0, 0, 100);
                    }
                }

                _cpuSamples[processId] = (now, cpu);
                return percent;
            }
        }

        /// <summary>偶尔清理已经退出的进程的 CPU 采样，避免字典无限增长。</summary>
        private static void PruneCpuSamples()
        {
            long now = Environment.TickCount64;
            if (now - _lastSamplePrune < 30000)
            {
                return;
            }

            _lastSamplePrune = now;

            lock (SampleSync)
            {
                DateTime cutoff = DateTime.UtcNow.AddSeconds(-30);
                var stale = new List<uint>();
                foreach (KeyValuePair<uint, (DateTime Time, TimeSpan Cpu)> entry in _cpuSamples)
                {
                    if (entry.Value.Time < cutoff)
                    {
                        stale.Add(entry.Key);
                    }
                }

                foreach (uint processId in stale)
                {
                    _cpuSamples.Remove(processId);
                }
            }
        }

        /// <summary>读取单个进程的完整属性。</summary>
        public static ProcessDetails GetDetails(uint processId)
        {
            nint handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
            try
            {
                string path = handle != 0 ? QueryImagePath(handle) : string.Empty;
                string commandLine = handle != 0 ? ReadCommandLine(handle) : string.Empty;
                uint parentId = handle != 0 ? ReadParentProcessId(handle) : 0;

                int sessionId = 0;
                DateTime? startTime = null;
                TimeSpan cpuTime = TimeSpan.Zero;
                int handleCount = 0;
                int threadCount = 0;
                long workingSet = 0;
                long privateBytes = 0;

                try
                {
                    using Process process = Process.GetProcessById((int)processId);
                    sessionId = process.SessionId;
                    handleCount = process.HandleCount;
                    threadCount = process.Threads.Count;
                    workingSet = process.WorkingSet64;
                    privateBytes = process.PrivateMemorySize64;
                    cpuTime = process.TotalProcessorTime;

                    try
                    {
                        startTime = process.StartTime;
                    }
                    catch
                    {
                        // 受保护进程拿不到启动时间
                    }
                }
                catch
                {
                    // 进程可能已经退出
                }

                string owner = handle != 0 ? ReadOwner(handle) : string.Empty;
                string integrity = handle != 0 ? ReadIntegrityLevel(handle) : string.Empty;

                bool architectureKnown = false;
                bool is64Bit = false;
                bool isWow64 = false;
                if (handle != 0 && IsWow64Process2Native(handle, out ushort processMachine, out _))
                {
                    architectureKnown = true;
                    isWow64 = processMachine != ImageFileMachineUnknown;
                    is64Bit = !isWow64;
                }

                return new ProcessDetails
                {
                    ProcessId = processId,
                    Name = path.Length > 0 ? Path.GetFileName(path) : string.Empty,
                    ExecutablePath = path,
                    ParentProcessId = parentId,
                    CommandLine = commandLine,
                    SessionId = sessionId,
                    Owner = owner,
                    StartTime = startTime,
                    CpuTime = cpuTime,
                    HandleCount = handleCount,
                    ThreadCount = threadCount,
                    WorkingSetBytes = workingSet,
                    PrivateBytes = privateBytes,
                    Is64Bit = is64Bit,
                    IsWow64 = isWow64,
                    ArchitectureKnown = architectureKnown,
                    IntegrityLevel = integrity,
                };
            }
            finally
            {
                if (handle != 0)
                {
                    CloseHandle(handle);
                }
            }
        }

        // ------------------------------------------------------------------
        // 进程操作
        // ------------------------------------------------------------------

        /// <summary>结束进程；返回是否成功与错误码。</summary>
        public static (bool Success, int Error) Terminate(uint processId)
        {
            nint handle = OpenProcess(ProcessTerminate, false, processId);
            if (handle == 0)
            {
                return (false, Marshal.GetLastWin32Error());
            }

            try
            {
                bool ok = TerminateProcess(handle, 1);
                return (ok, ok ? 0 : Marshal.GetLastWin32Error());
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        /// <summary>挂起 / 恢复进程（NtSuspendProcess / NtResumeProcess）。</summary>
        public static (bool Success, int Status) SetSuspended(uint processId, bool suspended)
        {
            nint handle = OpenProcess(ProcessSuspendResume, false, processId);
            if (handle == 0)
            {
                return (false, Marshal.GetLastWin32Error());
            }

            try
            {
                int status = suspended ? NtSuspendProcess(handle) : NtResumeProcess(handle);
                return (status >= 0, status);
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        /// <summary>设置 / 取消关键进程（ProcessBreakOnTermination）。</summary>
        public static (bool Success, int Status) SetCritical(uint processId, bool critical)
        {
            nint handle = OpenProcess(
                ProcessQueryInformation | ProcessSetInformation, false, processId);
            if (handle == 0)
            {
                return (false, Marshal.GetLastWin32Error());
            }

            try
            {
                int value = critical ? 1 : 0;
                int status = NtSetBreakOnTermination(handle, ProcessBreakOnTerminationClass, ref value, sizeof(int));
                return (status >= 0, status);
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        /// <summary>在资源管理器中定位可执行文件。</summary>
        public static bool OpenFileLocation(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return false;
            }

            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
                {
                    UseShellExecute = true,
                });
                return true;
            }
            catch
            {
                return false;
            }
        }

        // ------------------------------------------------------------------
        // 读取辅助
        // ------------------------------------------------------------------

        private static string SafeProcessName(Process process)
        {
            try
            {
                string name = process.ProcessName;
                return name.Length == 0 ? string.Empty : $"{name}.exe";
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string QueryImagePath(nint process)
        {
            var buffer = new char[1024];
            uint length = (uint)buffer.Length;
            if (QueryFullProcessImageNameW(process, 0, buffer, ref length) && length > 0)
            {
                return new string(buffer, 0, (int)length);
            }

            return string.Empty;
        }

        /// <summary>读取命令行（ProcessCommandLineInformation，Windows 8.1+）。</summary>
        private static string ReadCommandLine(nint process)
        {
            try
            {
                int status = NtQueryInformationProcess(
                    process, ProcessCommandLineInformationClass, IntPtr.Zero, 0, out int size);
                if (status >= 0 || size <= 0)
                {
                    return string.Empty;
                }

                nint buffer = Marshal.AllocHGlobal(size);
                try
                {
                    status = NtQueryInformationProcess(process, ProcessCommandLineInformationClass, buffer, size, out _);
                    if (status < 0)
                    {
                        return string.Empty;
                    }

                    // UNICODE_STRING：Length(2) + MaximumLength(2) + 对齐 + Buffer
                    ushort length = (ushort)Marshal.ReadInt16(buffer);
                    nint text = Marshal.ReadIntPtr(buffer, IntPtr.Size == 8 ? 8 : 4);
                    if (length == 0 || text == 0)
                    {
                        return string.Empty;
                    }

                    return Marshal.PtrToStringUni(text, length / 2) ?? string.Empty;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            catch
            {
                return string.Empty;
            }
        }

        /// <summary>读取父进程 PID（ProcessBasicInformation.InheritedFromUniqueProcessId）。</summary>
        private static uint ReadParentProcessId(nint process)
        {
            try
            {
                int size = Marshal.SizeOf<ProcessBasicInformation>();
                nint buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (NtQueryInformationProcess(
                            process, ProcessBasicInformationClass, buffer, size, out _) < 0)
                    {
                        return 0;
                    }

                    var info = Marshal.PtrToStructure<ProcessBasicInformation>(buffer);
                    return (uint)info.InheritedFromUniqueProcessId.ToInt64();
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>读取进程令牌的所有者（用户）。</summary>
        private static string ReadOwner(nint process)
        {
            if (!OpenProcessToken(process, TokenQuery, out nint token))
            {
                return string.Empty;
            }

            try
            {
                GetTokenInformation(token, TokenUserClass, IntPtr.Zero, 0, out int size);
                if (size <= 0)
                {
                    return string.Empty;
                }

                nint buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (!GetTokenInformation(token, TokenUserClass, buffer, size, out _))
                    {
                        return string.Empty;
                    }

                    nint sid = Marshal.ReadIntPtr(buffer);
                    if (sid == 0)
                    {
                        return string.Empty;
                    }

                    var identifier = new SecurityIdentifier(sid);
                    try
                    {
                        return identifier.Translate(typeof(NTAccount)).Value;
                    }
                    catch
                    {
                        // 无法解析成账户名时退回 SID
                        return identifier.Value;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            catch
            {
                return string.Empty;
            }
            finally
            {
                CloseHandle(token);
            }
        }

        /// <summary>读取令牌完整性级别。</summary>
        private static string ReadIntegrityLevel(nint process)
        {
            if (!OpenProcessToken(process, TokenQuery, out nint token))
            {
                return Localization.T("ProcessIntegrityUnknown");
            }

            try
            {
                GetTokenInformation(token, TokenIntegrityLevelClass, IntPtr.Zero, 0, out int size);
                if (size <= 0)
                {
                    return Localization.T("ProcessIntegrityUnknown");
                }

                nint buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (!GetTokenInformation(token, TokenIntegrityLevelClass, buffer, size, out _))
                    {
                        return Localization.T("ProcessIntegrityUnknown");
                    }

                    // TOKEN_MANDATORY_LABEL 首字段是 SID 指针
                    nint sid = Marshal.ReadIntPtr(buffer);
                    if (sid == 0)
                    {
                        return Localization.T("ProcessIntegrityUnknown");
                    }

                    nint countPtr = GetSidSubAuthorityCount(sid);
                    if (countPtr == 0)
                    {
                        return Localization.T("ProcessIntegrityUnknown");
                    }

                    byte count = Marshal.ReadByte(countPtr);
                    if (count == 0)
                    {
                        return Localization.T("ProcessIntegrityUnknown");
                    }

                    nint ridPtr = GetSidSubAuthority(sid, (uint)(count - 1));
                    if (ridPtr == 0)
                    {
                        return Localization.T("ProcessIntegrityUnknown");
                    }

                    uint rid = (uint)Marshal.ReadInt32(ridPtr);
                    string key = rid switch
                    {
                        >= 0x5000 => "ProcessIntegrityProtected",
                        >= 0x4000 => "ProcessIntegritySystem",
                        >= 0x3000 => "ProcessIntegrityHigh",
                        >= 0x2000 => "ProcessIntegrityMedium",
                        _ => "ProcessIntegrityLow",
                    };

                    return Localization.T(key);
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            catch
            {
                return Localization.T("ProcessIntegrityUnknown");
            }
            finally
            {
                CloseHandle(token);
            }
        }

        private static string ReadPublisher(string path)
        {
            if (path.Length == 0)
            {
                return string.Empty;
            }

            if (PublisherCache.TryGetValue(path, out string? cached))
            {
                return cached;
            }

            string publisher = string.Empty;
            try
            {
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
                publisher = info.CompanyName ?? string.Empty;
                if (publisher.Length == 0)
                {
                    publisher = info.FileDescription ?? string.Empty;
                }
            }
            catch
            {
                // 无版本信息时留空
            }

            PublisherCache[path] = publisher;
            return publisher;
        }

        private static long ReadTotalPhysicalMemory()
        {
            try
            {
                var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
                return GlobalMemoryStatusEx(ref status) ? (long)status.TotalPhys : 0;
            }
            catch
            {
                return 0;
            }
        }

        // ------------------------------------------------------------------
        // Win32 互操作
        // ------------------------------------------------------------------

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessBasicInformation
        {
            public nint ExitStatus;
            public nint PebBaseAddress;
            public nint AffinityMask;
            public nint BasePriority;
            public nint UniqueProcessId;
            public nint InheritedFromUniqueProcessId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatusEx
        {
            public uint Length;
            public uint MemoryLoad;
            public ulong TotalPhys;
            public ulong AvailPhys;
            public ulong TotalPageFile;
            public ulong AvailPageFile;
            public ulong TotalVirtual;
            public ulong AvailVirtual;
            public ulong AvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint OpenProcess(uint access, bool inheritHandle, uint processId);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(nint handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(nint process, uint exitCode);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageNameW(
            nint process, uint flags, char[] exeName, ref uint size);

        [DllImport("kernel32.dll", EntryPoint = "IsWow64Process2", SetLastError = true)]
        private static extern bool IsWow64Process2Native(
            nint process, out ushort processMachine, out ushort nativeMachine);

        [DllImport("kernel32.dll")]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx status);

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(
            nint process, int infoClass, nint buffer, int bufferSize, out int returnLength);

        [DllImport("ntdll.dll")]
        private static extern int NtSuspendProcess(nint process);

        [DllImport("ntdll.dll")]
        private static extern int NtResumeProcess(nint process);

        [DllImport("ntdll.dll", EntryPoint = "NtSetInformationProcess")]
        private static extern int NtSetBreakOnTermination(
            nint process, int infoClass, ref int value, int length);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(nint process, uint access, out nint token);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(
            nint token, int infoClass, nint buffer, int bufferSize, out int returnLength);

        [DllImport("advapi32.dll")]
        private static extern nint GetSidSubAuthorityCount(nint sid);

        [DllImport("advapi32.dll")]
        private static extern nint GetSidSubAuthority(nint sid, uint index);
    }
}
