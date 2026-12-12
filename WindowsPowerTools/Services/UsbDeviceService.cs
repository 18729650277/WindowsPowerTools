using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace WindowsPowerTools.Services
{
    /// <summary>USB 设备信息（来自 HKLM\SYSTEM\CurrentControlSet\Enum\USB）。</summary>
    internal sealed class UsbDeviceInfo
    {
        /// <summary>设备实例键在注册表中的完整路径（相对 HKEY_LOCAL_MACHINE）。</summary>
        public string InstancePath { get; init; } = string.Empty;

        /// <summary>设备名称（优先 FriendlyName，其次 DeviceDesc、HardwareID）。</summary>
        public string Name { get; init; } = string.Empty;

        /// <summary>设备类型（按设备类 GUID 归类）。</summary>
        public string Type { get; init; } = string.Empty;

        /// <summary>是否可见（Capabilities 不为 0x60）。</summary>
        public bool Visible { get; init; }

        /// <summary>是否在线（设备当前是否在位，否则为脱机）。</summary>
        public bool Online { get; init; }
    }

    /// <summary>
    /// 隐藏 / 显示 USB 设备：把设备实例键下的 Capabilities 改为 0x60（隐藏）或恢复原值（显示），
    /// 使其不再出现在任务栏「安全删除硬件」的列表中。
    /// </summary>
    internal static class UsbDeviceService
    {
        private const string UsbEnumRoot = @"SYSTEM\CurrentControlSet\Enum\USB";
        private const string CapabilitiesValue = "Capabilities";

        /// <summary>隐藏前原 Capabilities 的备份值名，用于恢复。</summary>
        private const string BackupValue = "VisibleCapabilities";

        private const int HiddenCapabilities = 0x60;
        private const int DefaultVisibleCapabilities = 0x80;

        /// <summary>设备安装类 GUID → 本地化类型文案。</summary>
        private static readonly Dictionary<string, string> TypeKeysByClassGuid = new(StringComparer.OrdinalIgnoreCase)
        {
            ["{36fc9e60-c465-11cf-8056-444553540000}"] = "DeviceTypeUsb",
            ["{745a17a0-74d3-11d0-b6fe-00a0c90f57da}"] = "DeviceTypeHid",
            ["{4d36e96b-e325-11ce-bfc1-08002be10318}"] = "DeviceTypeKeyboard",
            ["{4d36e96f-e325-11ce-bfc1-08002be10318}"] = "DeviceTypeMouse",
            ["{4d36e967-e325-11ce-bfc1-08002be10318}"] = "DeviceTypeDisk",
            ["{4d36e978-e325-11ce-bfc1-08002be10318}"] = "DeviceTypePorts",
            ["{6bdd1fc6-810f-11d0-bec7-08002be2092f}"] = "DeviceTypeImage",
            ["{ca3e7ab9-b4c3-4ae6-8251-579ef933890f}"] = "DeviceTypeCamera",
            ["{e0cbf06c-cd8b-4647-bb8a-263b43f0f974}"] = "DeviceTypeBluetooth",
            ["{4d36e979-e325-11ce-bfc1-08002be10318}"] = "DeviceTypePrinter",
            ["{88bae032-5a81-49f0-bc3d-a4ff138216d6}"] = "DeviceTypeWinUsb",
            ["{4d36e97b-e325-11ce-bfc1-08002be10318}"] = "DeviceTypeStorageController",
            ["{71a27cdd-812a-11d0-bec7-08002be2092f}"] = "DeviceTypeVolume",
        };

        /// <summary>扫描 Enum\USB 下的全部设备实例，按名称排序返回。</summary>
        public static IReadOnlyList<UsbDeviceInfo> Enumerate()
        {
            var devices = new List<UsbDeviceInfo>();
            HashSet<string> presentIds = GetPresentInstanceIds();

            using RegistryKey? root = Registry.LocalMachine.OpenSubKey(UsbEnumRoot);
            if (root is null)
            {
                return devices;
            }

            foreach (string deviceKeyName in root.GetSubKeyNames())
            {
                using RegistryKey? deviceKey = root.OpenSubKey(deviceKeyName);
                if (deviceKey is null)
                {
                    continue;
                }

                foreach (string instanceName in deviceKey.GetSubKeyNames())
                {
                    using RegistryKey? instance = deviceKey.OpenSubKey(instanceName);
                    if (instance is null)
                    {
                        continue;
                    }

                    string instanceId = $"USB\\{deviceKeyName}\\{instanceName}";

                    devices.Add(new UsbDeviceInfo
                    {
                        InstancePath = $"{UsbEnumRoot}\\{deviceKeyName}\\{instanceName}",
                        Name = ReadName(instance, instanceName),
                        Type = ReadType(instance),
                        Visible = ReadCapabilities(instance) != HiddenCapabilities,
                        Online = presentIds.Contains(instanceId),
                    });
                }
            }

            return devices
                .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        /// <summary>用 SetupAPI 枚举当前在位的全部设备实例 ID（含设备枚举器前缀）。</summary>
        private static HashSet<string> GetPresentInstanceIds()
        {
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            IntPtr deviceInfoSet = SetupDiGetClassDevsW(
                IntPtr.Zero, null, IntPtr.Zero, DigcfPresent | DigcfAllClasses);
            if (deviceInfoSet == IntPtr.Zero || deviceInfoSet == InvalidHandleValue)
            {
                return ids;
            }

            try
            {
                var data = new SpDevinfoData { cbSize = Marshal.SizeOf<SpDevinfoData>() };
                for (uint index = 0; SetupDiEnumDeviceInfo(deviceInfoSet, index, ref data); index++)
                {
                    var buffer = new StringBuilder(512);
                    if (SetupDiGetDeviceInstanceIdW(
                            deviceInfoSet, ref data, buffer, buffer.Capacity, out _))
                    {
                        ids.Add(buffer.ToString());
                    }
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(deviceInfoSet);
            }

            return ids;
        }

        /// <summary>
        /// 设置设备是否可见：隐藏时把 Capabilities 改为 0x60，显示时恢复隐藏前的原值。
        /// 成功返回 true；失败返回 false，并通过 <paramref name="error"/> 给出原因。
        /// </summary>
        public static bool SetVisible(string instancePath, bool visible, out string error)
        {
            error = string.Empty;

            try
            {
                using RegistryKey? instance = Registry.LocalMachine.OpenSubKey(instancePath, writable: true);
                if (instance is null)
                {
                    error = Localization.T("DevicesOpenKeyFailed");
                    return false;
                }

                if (visible)
                {
                    // 恢复隐藏前的原值；没有备份时用默认的可见值
                    int restore = instance.GetValue(BackupValue) is int backup
                        ? backup
                        : DefaultVisibleCapabilities;

                    instance.SetValue(CapabilitiesValue, restore, RegistryValueKind.DWord);
                    instance.DeleteValue(BackupValue, throwOnMissingValue: false);
                }
                else
                {
                    int current = ReadCapabilities(instance);
                    if (current != HiddenCapabilities)
                    {
                        // 先记住原值，供「显示」时精确恢复
                        instance.SetValue(BackupValue, current, RegistryValueKind.DWord);
                    }

                    instance.SetValue(CapabilitiesValue, HiddenCapabilities, RegistryValueKind.DWord);
                }

                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static int ReadCapabilities(RegistryKey instance) =>
            instance.GetValue(CapabilitiesValue) is int value ? value : DefaultVisibleCapabilities;

        private static string ReadName(RegistryKey instance, string instanceName)
        {
            string? name =
                ResolveDisplayString(instance.GetValue("FriendlyName")) ??
                ResolveDisplayString(instance.GetValue("DeviceDesc"));

            if (name is null && instance.GetValue("HardwareID") is string[] { Length: > 0 } ids)
            {
                name = ids[0];
            }

            return name ?? instanceName;
        }

        /// <summary>
        /// 解析注册表里的设备描述：可能是间接字符串（@xxx.inf,%key%;显示文本），
        /// 取分号后的显示文本；无法解析时返回 null。
        /// </summary>
        private static string? ResolveDisplayString(object? value)
        {
            if (value is not string raw)
            {
                return null;
            }

            raw = raw.Trim();
            if (raw.Length == 0)
            {
                return null;
            }

            if (raw.StartsWith('@'))
            {
                int separator = raw.LastIndexOf(';');
                if (separator < 0)
                {
                    return null;
                }

                raw = raw[(separator + 1)..].Trim();
            }

            return raw.Length == 0 ? null : raw;
        }

        private static string ReadType(RegistryKey instance)
        {
            if (instance.GetValue("ClassGUID") is string classGuid &&
                TypeKeysByClassGuid.TryGetValue(classGuid, out string? key))
            {
                return Localization.T(key);
            }

            if (instance.GetValue("Service") is string { Length: > 0 } service)
            {
                return service;
            }

            return Localization.T("DeviceTypeOther");
        }

        // ---- SetupAPI：枚举当前在位的设备实例 ID ----

        private const uint DigcfPresent = 0x00000002;
        private const uint DigcfAllClasses = 0x00000004;
        private static readonly IntPtr InvalidHandleValue = new(-1);

        [StructLayout(LayoutKind.Sequential)]
        private struct SpDevinfoData
        {
            public int cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevsW(
            IntPtr classGuid, string? enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInfo(
            IntPtr deviceInfoSet, uint memberIndex, ref SpDevinfoData deviceInfoData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceInstanceIdW(
            IntPtr deviceInfoSet, ref SpDevinfoData deviceInfoData,
            StringBuilder deviceInstanceId, int deviceInstanceIdSize, out int requiredSize);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);
    }
}
