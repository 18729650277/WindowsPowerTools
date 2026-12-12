using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace WindowsPowerTools.Services
{
    /// <summary>进程中的一个已提交内存区域。</summary>
    internal readonly record struct MemoryRegion(
        ulong BaseAddress,
        ulong Size,
        uint Protect,
        uint Type,
        string ModulePath);

    /// <summary>
    /// 枚举指定进程的整个用户地址空间（只取已提交区域），
    /// 供内存页「进程内存」列表使用；不依赖内核驱动。
    /// </summary>
    internal static class ProcessMemoryService
    {
        private const uint ProcessQueryInformation = 0x0400;
        private const uint ProcessVmRead = 0x0010;

        private const uint MemCommit = 0x1000;
        private const uint MemPrivate = 0x00020000;

        /// <summary>区域数量上限，避免异常进程拖垮界面。</summary>
        private const int MaxRegions = 500000;

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryBasicInformation
        {
            public nint BaseAddress;
            public nint AllocationBase;
            public uint AllocationProtect;
            public ushort PartitionId;
            public ushort Reserved;
            public nint RegionSize;
            public uint State;
            public uint Protect;
            public uint Type;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint OpenProcess(
            uint desiredAccess, bool inheritHandle, uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(nint handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint VirtualQueryEx(
            nint process, nint address, out MemoryBasicInformation information, nint length);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint K32GetMappedFileNameW(
            nint process, nint address, StringBuilder name, uint size);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint QueryDosDeviceW(
            string deviceName, StringBuilder targetPath, uint max);

        /// <summary>设备路径（\Device\HarddiskVolume3）→ 盘符（C:）。</summary>
        private static readonly Dictionary<string, string> DeviceMap = BuildDeviceMap();

        /// <summary>
        /// 枚举进程的已提交区域。失败时返回 false，error 为 Win32 错误码
        /// （最常见的是 5：拒绝访问，通常来自受保护或系统进程）。
        /// </summary>
        public static bool Enumerate(
            uint processId, out List<MemoryRegion> regions, out int error)
        {
            regions = new List<MemoryRegion>();
            error = 0;

            nint process = OpenProcess(
                ProcessQueryInformation | ProcessVmRead, false, processId);
            if (process == 0)
            {
                error = Marshal.GetLastWin32Error();
                return false;
            }

            try
            {
                nint infoSize = Marshal.SizeOf<MemoryBasicInformation>();
                ulong address = 0;

                while (regions.Count < MaxRegions)
                {
                    if (VirtualQueryEx(process, (nint)(long)address, out MemoryBasicInformation info, infoSize) == 0)
                    {
                        break;
                    }

                    ulong baseAddress = (ulong)(long)info.BaseAddress;
                    ulong regionSize = (ulong)(long)info.RegionSize;
                    if (regionSize == 0)
                    {
                        break;
                    }

                    if (info.State == MemCommit)
                    {
                        string module = info.Type == MemPrivate
                            ? string.Empty
                            : GetModulePath(process, baseAddress);
                        regions.Add(new MemoryRegion(
                            baseAddress, regionSize, info.Protect, info.Type, module));
                    }

                    ulong next = baseAddress + regionSize;
                    if (next <= address)
                    {
                        break;
                    }

                    address = next;
                }

                return true;
            }
            finally
            {
                CloseHandle(process);
            }
        }

        private static string GetModulePath(nint process, ulong address)
        {
            var buffer = new StringBuilder(1024);
            uint length = K32GetMappedFileNameW(
                process, (nint)(long)address, buffer, (uint)buffer.Capacity);
            return length == 0 ? string.Empty : NormalizeDevicePath(buffer.ToString());
        }

        /// <summary>把 NT 设备路径转换成常见的盘符路径；无法转换时原样返回。</summary>
        private static string NormalizeDevicePath(string path)
        {
            foreach (KeyValuePair<string, string> pair in DeviceMap)
            {
                if (path.StartsWith(pair.Key, StringComparison.OrdinalIgnoreCase))
                {
                    return pair.Value + path[pair.Key.Length..];
                }
            }

            return path;
        }

        private static Dictionary<string, string> BuildDeviceMap()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                foreach (DriveInfo drive in DriveInfo.GetDrives())
                {
                    string name = drive.Name.TrimEnd('\\');
                    var target = new StringBuilder(1024);
                    if (QueryDosDeviceW(name, target, (uint)target.Capacity) != 0)
                    {
                        map[target.ToString()] = name;
                    }
                }
            }
            catch
            {
                // 枚举驱动器失败时只显示 NT 设备路径
            }

            return map;
        }
    }
}
