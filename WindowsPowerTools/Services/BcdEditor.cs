using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace WindowsPowerTools.Services
{
    /// <summary>一条 BCD（启动配置数据）设置项。</summary>
    internal sealed class BcdSetting
    {
        /// <summary>原文：bcdedit 中的键名，如 <c>bootmenupolicy</c>。</summary>
        public string Key { get; set; } = string.Empty;

        /// <summary>中文名。</summary>
        public string Zh { get; set; } = string.Empty;

        /// <summary>未查到现有值时默认写入的条目。</summary>
        public string DefaultEntry { get; set; } = BcdEditor.EntryCurrent;

        /// <summary>可选值列表；为 null 表示该值只能手动输入（名称、路径等）。</summary>
        public IReadOnlyList<string>? Values { get; set; }

        /// <summary>是否允许在可选值之外自行输入（即可编辑下拉）。</summary>
        public bool AllowCustom { get; set; }

        /// <summary>显示名：中文模式为「中文（原文）」，英文模式仅原文。</summary>
        public string DisplayName => Localization.Current == Localization.English
            ? Key
            : $"{Zh}（{Key}）";
    }

    /// <summary>某项 BCD 设置的当前值及其所在条目。</summary>
    internal sealed class BcdSettingValue
    {
        public string Entry { get; set; } = string.Empty;

        public string Value { get; set; } = string.Empty;
    }

    /// <summary>一次待写入的 BCD 改动。</summary>
    internal sealed class BcdChange
    {
        public string Entry { get; set; } = string.Empty;

        public string Key { get; set; } = string.Empty;

        /// <summary>新值；为空表示删除该项（恢复默认）。</summary>
        public string Value { get; set; } = string.Empty;
    }

    /// <summary>
    /// BCD 的查询与写入：调用系统自带的 <c>bcdedit</c>。
    /// 读取用 <c>/enum all</c> 解析全部条目，写入用 <c>/set</c> 或 <c>/deletevalue</c>。
    /// </summary>
    internal static class BcdEditor
    {
        public const string EntryCurrent = "{current}";

        public const string EntryBootManager = "{bootmgr}";

        /// <summary>布尔型可选值：开 / 关。</summary>
        private static readonly string[] OnOff = { "on", "off" };

        /// <summary>布尔型可选值：是 / 否。</summary>
        private static readonly string[] YesNo = { "yes", "no" };

        /// <summary>支持的设置项（顺序即界面显示顺序）。</summary>
        public static IReadOnlyList<BcdSetting> Settings { get; } = new List<BcdSetting>
        {
            // 名称 / 路径 / 标识符：只能手动输入
            new() { Key = "description", Zh = "描述" },
            new() { Key = "resumeobject", Zh = "休眠恢复对象" },
            new() { Key = "hal", Zh = "HAL 文件" },
            new() { Key = "kernel", Zh = "内核文件" },

            // 启动设置
            new() { Key = "bootmenupolicy", Zh = "启动菜单策略", DefaultEntry = EntryBootManager, Values = new[] { "Standard", "Legacy" } },
            new() { Key = "quietboot", Zh = "静默启动", DefaultEntry = EntryBootManager, Values = OnOff },
            new() { Key = "bootlog", Zh = "启动日志", Values = YesNo },
            new() { Key = "bootstatuspolicy", Zh = "启动失败处理策略", DefaultEntry = EntryBootManager, Values = new[] { "DisplayAllFailures", "IgnoreAllFailures", "IgnoreShutdownFailures", "IgnoreBootFailures", "IgnoreCheckpointFailures", "DisplayShutdownFailures", "DisplayBootFailures", "DisplayCheckpointFailures" } },
            new() { Key = "onetimeadvancedoptions", Zh = "一次性高级选项", DefaultEntry = EntryBootManager, Values = OnOff },
            new() { Key = "sos", Zh = "显示驱动加载信息", Values = OnOff },
            new() { Key = "lastknowngood", Zh = "最近一次的正确配置", Values = OnOff },
            new() { Key = "nocrashautoreboot", Zh = "崩溃后不自动重启", Values = OnOff },
            new() { Key = "safebootalternateshell", Zh = "安全模式使用备用外壳", Values = OnOff },
            new() { Key = "winpe", Zh = "Windows PE", Values = OnOff },

            // 显示设置
            new() { Key = "bootuxdisabled", Zh = "禁用启动界面", Values = OnOff },
            new() { Key = "graphicsmodedisabled", Zh = "禁用图形模式", Values = OnOff },
            new() { Key = "graphicsresolution", Zh = "图形分辨率", AllowCustom = true, Values = new[] { "640x480", "800x600", "1024x600", "1024x768", "1280x1024", "1600x1200", "1920x1080", "2560x1440", "max" } },
            new() { Key = "highestmode", Zh = "使用最高可用分辨率", Values = OnOff },

            // 调试设置
            new() { Key = "bootdebug", Zh = "启动调试", Values = OnOff },
            new() { Key = "debug", Zh = "内核调试", Values = OnOff },
            new() { Key = "halbreakpoint", Zh = "HAL 断点", Values = YesNo },

            // 平台 / 处理器 / 验证 / 内存
            new() { Key = "useplatformclock", Zh = "使用平台时钟", Values = YesNo },
            new() { Key = "forcelegacyplatform", Zh = "强制传统平台", Values = YesNo },
            new() { Key = "tscsyncpolicy", Zh = "TSC 同步策略", Values = new[] { "Default", "Legacy", "Enhanced" } },
            new() { Key = "testsigning", Zh = "测试签名", Values = OnOff },
            new() { Key = "nointegritychecks", Zh = "禁用完整性检查", Values = OnOff },
            new() { Key = "disableelamdrivers", Zh = "禁用 ELAM 驱动", Values = YesNo },
            new() { Key = "nx", Zh = "数据执行保护（NX）", Values = new[] { "OptIn", "OptOut", "AlwaysOn", "AlwaysOff" } },
            new() { Key = "groupsize", Zh = "分组大小", Values = new[] { "1", "2", "4", "8", "16", "32", "64" } },
            new() { Key = "badmemoryaccess", Zh = "允许访问坏内存", Values = YesNo },
        };

        private static readonly HashSet<string> KnownKeys = BuildKnownKeys();

        private static HashSet<string> BuildKnownKeys()
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (BcdSetting setting in Settings)
            {
                keys.Add(setting.Key);
            }

            return keys;
        }

        /// <summary>读取全部 BCD 条目，返回每项设置的当前值与所在条目。</summary>
        public static async Task<Dictionary<string, BcdSettingValue>> QueryAsync()
        {
            (int code, string output, string error) = await RunBcdEditAsync("/enum all");
            if (code != 0)
            {
                throw new InvalidOperationException(
                    (string.IsNullOrWhiteSpace(error) ? output : error).Trim());
            }

            return Parse(output);
        }

        /// <summary>逐条写入改动，返回失败明细（为空表示全部成功）。</summary>
        public static async Task<List<string>> ApplyAsync(IReadOnlyList<BcdChange> changes)
        {
            var failures = new List<string>();
            foreach (BcdChange change in changes)
            {
                string arguments = change.Value.Length == 0
                    ? $"/deletevalue {change.Entry} {change.Key}"
                    : $"/set {change.Entry} {change.Key} {Quote(change.Value)}";

                (int code, string output, string error) = await RunBcdEditAsync(arguments);
                if (code != 0)
                {
                    string detail = (string.IsNullOrWhiteSpace(error) ? output : error).Trim();
                    failures.Add($"{change.Key}: {detail}");
                }
            }

            return failures;
        }

        /// <summary>把 /enum all 的输出解析为「条目 → 键 → 值」。</summary>
        private static Dictionary<string, BcdSettingValue> Parse(string output)
        {
            // 每个条目一张键值表
            var entries = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            string current = string.Empty;
            bool expectIdentifier = false;

            foreach (string rawLine in output.Replace("\r\n", "\n").Split('\n'))
            {
                string line = rawLine.TrimEnd();
                if (line.Length == 0)
                {
                    continue;
                }

                // 分隔线（----）后面紧跟的就是「标识符 {xxx}」行
                if (Regex.IsMatch(line, @"^-{3,}$"))
                {
                    expectIdentifier = true;
                    continue;
                }

                Match match = Regex.Match(line, @"^(\S+)\s+(\S.*?)\s*$");
                if (!match.Success)
                {
                    continue;
                }

                string name = match.Groups[1].Value;
                string value = match.Groups[2].Value;
                bool looksLikeEntry = value.StartsWith('{') && value.EndsWith('}') && !value.Contains(' ');

                if (!KnownKeys.Contains(name) && looksLikeEntry
                    && (expectIdentifier || name is "标识符" or "Identifier"))
                {
                    current = value;
                    expectIdentifier = false;
                    if (!entries.ContainsKey(current))
                    {
                        entries[current] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    }

                    continue;
                }

                if (current.Length > 0 && KnownKeys.Contains(name) && !entries[current].ContainsKey(name))
                {
                    entries[current][name] = value;
                }
            }

            // 按设置的默认条目优先取值，其次 {current}、{bootmgr}，最后任意条目
            var result = new Dictionary<string, BcdSettingValue>(StringComparer.OrdinalIgnoreCase);
            foreach (BcdSetting setting in Settings)
            {
                var value = new BcdSettingValue { Entry = setting.DefaultEntry, Value = string.Empty };
                foreach (string candidate in CandidateOrder(setting.DefaultEntry, entries))
                {
                    if (entries.TryGetValue(candidate, out Dictionary<string, string>? map)
                        && map.TryGetValue(setting.Key, out string? found))
                    {
                        value.Entry = candidate;
                        value.Value = found;
                        break;
                    }
                }

                result[setting.Key] = value;
            }

            return result;
        }

        private static IEnumerable<string> CandidateOrder(
            string preferred,
            Dictionary<string, Dictionary<string, string>> entries)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string entry in new[] { preferred, EntryCurrent, EntryBootManager })
            {
                if (seen.Add(entry))
                {
                    yield return entry;
                }
            }

            foreach (string entry in entries.Keys)
            {
                if (seen.Add(entry))
                {
                    yield return entry;
                }
            }
        }

        /// <summary>bcdedit 的值若含空格需要加引号。</summary>
        private static string Quote(string value) => "\"" + value.Trim('"') + "\"";

        /// <summary>
        /// 调用 bcdedit。用 cmd 先切到 UTF-8 代码页再执行，避免中文系统下输出乱码。
        /// </summary>
        private static async Task<(int Code, string Output, string Error)> RunBcdEditAsync(string arguments)
        {
            var startInfo = new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                // 直接拼接命令行：用 ArgumentList 时 .NET 会把整串再加引号并把内部 "
                // 转义成 \"，而 cmd.exe 不识别这种转义，导致含空格的取值被拆坏。
                Arguments = $"/c chcp 65001>nul & bcdedit {arguments}",
            };

            using Process? process = Process.Start(startInfo);
            if (process is null)
            {
                return (-1, string.Empty, "bcdedit 启动失败");
            }

            Task<string> outputTask = process.StandardOutput.ReadToEndAsync();
            Task<string> errorTask = process.StandardError.ReadToEndAsync();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill();
                }
                catch
                {
                    // 进程可能已退出
                }

                return (-1, string.Empty, "bcdedit 执行超时");
            }

            return (process.ExitCode, await outputTask, await errorTask);
        }
    }
}
