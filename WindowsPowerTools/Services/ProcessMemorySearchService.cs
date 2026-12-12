using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace WindowsPowerTools.Services
{
    /// <summary>内存搜索的类型。</summary>
    internal enum MemorySearchType
    {
        /// <summary>十六进制字节，支持 ?? 通配。</summary>
        Hex,

        /// <summary>文本，UTF-16 LE 编码。</summary>
        Utf16,

        /// <summary>文本，UTF-8 编码。</summary>
        Utf8,
    }

    /// <summary>一条搜索命中。</summary>
    internal readonly record struct MemorySearchResult(
        ulong Address, string ModulePath, string Preview);

    /// <summary>搜索进度（已扫描字节、总字节、当前命中数）。</summary>
    internal readonly record struct MemorySearchProgress(
        ulong Scanned, ulong Total, int Found);

    /// <summary>一次全进程内存搜索的结果概况。</summary>
    internal sealed class MemorySearchOutcome
    {
        public bool OpenFailed { get; set; }

        public int OpenError { get; set; }

        public bool DriverMissing { get; set; }

        public ulong Scanned { get; set; }

        public ulong Total { get; set; }

        public bool LimitReached { get; set; }

        public bool Cancelled { get; set; }
    }

    /// <summary>
    /// 整个进程内存搜索：枚举所有已提交且可读的区域，按 64 KB 分块通过驱动读取，
    /// 支持十六进制（?? 通配）、UTF-16 LE 文本、UTF-8 文本；可取消、可限制结果数量。
    /// </summary>
    internal static class ProcessMemorySearchService
    {
        public const int MaxResults = 10000;

        private const int MaxPatternLength = 4096;
        private const int ChunkSize = 0x10000;

        /// <summary>把搜索框内容编译成字节模式；十六进制支持 ?? 通配。</summary>
        public static bool TryBuildPattern(
            string? query, MemorySearchType type, out byte[] pattern, out bool[] wildcard)
        {
            pattern = Array.Empty<byte>();
            wildcard = Array.Empty<bool>();

            if (string.IsNullOrEmpty(query))
            {
                return false;
            }

            if (type == MemorySearchType.Hex)
            {
                return TryParseHexPattern(query, out pattern, out wildcard);
            }

            if (query.Length > MaxPatternLength / 2)
            {
                return false;
            }

            pattern = type == MemorySearchType.Utf16
                ? Encoding.Unicode.GetBytes(query)
                : Encoding.UTF8.GetBytes(query);

            if (pattern.Length == 0 || pattern.Length > MaxPatternLength)
            {
                return false;
            }

            wildcard = new bool[pattern.Length];
            return true;
        }

        /// <summary>在后台线程执行搜索；结果追加到 results。</summary>
        public static MemorySearchOutcome Search(
            uint processId,
            byte[] pattern,
            bool[] wildcard,
            IProgress<MemorySearchProgress>? progress,
            CancellationToken token,
            List<MemorySearchResult> results)
        {
            var outcome = new MemorySearchOutcome();

            if (!ProcessMemoryService.Enumerate(
                    processId, out List<MemoryRegion> regions, out int error))
            {
                outcome.OpenFailed = true;
                outcome.OpenError = error;
                return outcome;
            }

            foreach (MemoryRegion region in regions)
            {
                if (IsReadable(region.Protect) && region.Size > 0)
                {
                    outcome.Total = SaturatingAdd(outcome.Total, region.Size);
                }
            }

            progress?.Report(new MemorySearchProgress(0, outcome.Total, 0));

            foreach (MemoryRegion region in regions)
            {
                if (token.IsCancellationRequested)
                {
                    outcome.Cancelled = true;
                    break;
                }

                if (!IsReadable(region.Protect) || region.Size == 0)
                {
                    continue;
                }

                ScanRegion(processId, region, pattern, wildcard, outcome, progress, token, results);

                if (outcome.DriverMissing || outcome.LimitReached)
                {
                    break;
                }

                progress?.Report(new MemorySearchProgress(
                    outcome.Scanned, outcome.Total, results.Count));
            }

            if (token.IsCancellationRequested && !outcome.LimitReached)
            {
                outcome.Cancelled = true;
            }

            progress?.Report(new MemorySearchProgress(
                outcome.Scanned, outcome.Total, results.Count));

            return outcome;
        }

        private static void ScanRegion(
            uint processId,
            MemoryRegion region,
            byte[] pattern,
            bool[] wildcard,
            MemorySearchOutcome outcome,
            IProgress<MemorySearchProgress>? progress,
            CancellationToken token,
            List<MemorySearchResult> results)
        {
            int matchLength = pattern.Length;
            int overlap = matchLength - 1;

            ulong position = region.BaseAddress;
            ulong regionEnd = region.Size > ulong.MaxValue - region.BaseAddress
                ? ulong.MaxValue
                : region.BaseAddress + region.Size;
            ulong lastReport = outcome.Scanned;

            while (position < regionEnd)
            {
                if (token.IsCancellationRequested)
                {
                    outcome.Cancelled = true;
                    return;
                }

                int chunkLength = (int)Math.Min((ulong)ChunkSize, regionEnd - position);
                if (chunkLength < matchLength)
                {
                    break;
                }

                DriverCallState state = DriverClient.ReadMemory(
                    processId, position, chunkLength, out byte[] buffer, out int read, out _);

                if (state == DriverCallState.NotLoaded)
                {
                    outcome.DriverMissing = true;
                    return;
                }

                // 只有整块读取成功才扫描，避免把不可读页面的填充 00 当成命中
                if (state == DriverCallState.Success && read == chunkLength)
                {
                    int limit = chunkLength - matchLength;
                    for (int index = 0; index <= limit; index++)
                    {
                        if (Matches(buffer, index, pattern, wildcard))
                        {
                            results.Add(new MemorySearchResult(
                                position + (ulong)index,
                                region.ModulePath,
                                BuildPreview(buffer, index, matchLength)));

                            if (results.Count >= MaxResults)
                            {
                                outcome.LimitReached = true;
                                break;
                            }
                        }

                        if ((index & 0xFFF) == 0xFFF && token.IsCancellationRequested)
                        {
                            outcome.Cancelled = true;
                            return;
                        }
                    }
                }

                outcome.Scanned = SaturatingAdd(outcome.Scanned, (ulong)chunkLength);

                if (outcome.LimitReached)
                {
                    return;
                }

                if (outcome.Scanned - lastReport >= 4UL * 1024 * 1024)
                {
                    lastReport = outcome.Scanned;
                    progress?.Report(new MemorySearchProgress(
                        outcome.Scanned, outcome.Total, results.Count));
                }

                // 下一块与当前块重叠 patternLength-1 字节，保证跨块匹配不被漏掉
                int advance = chunkLength - overlap;
                if (advance <= 0)
                {
                    break;
                }

                position += (ulong)advance;
            }
        }

        private static bool Matches(byte[] data, int offset, byte[] pattern, bool[] wildcard)
        {
            for (int index = 0; index < pattern.Length; index++)
            {
                if ((wildcard.Length == 0 || !wildcard[index])
                    && data[offset + index] != pattern[index])
                {
                    return false;
                }
            }

            return true;
        }

        private static string BuildPreview(byte[] data, int offset, int matchLength)
        {
            int matchPreview = Math.Min(matchLength, 32);
            int start = Math.Max(0, offset - 8);
            int end = Math.Min(data.Length, offset + matchPreview + 8);

            var builder = new StringBuilder((end - start) * 3);
            for (int index = start; index < end; index++)
            {
                if (builder.Length > 0)
                {
                    builder.Append(' ');
                }

                builder.Append(data[index].ToString("X2"));
            }

            return builder.ToString();
        }

        private static bool IsReadable(uint protect)
        {
            if (protect == 0)
            {
                return false;
            }

            // PAGE_GUARD 访问会触发异常，跳过
            if ((protect & 0x100) != 0)
            {
                return false;
            }

            // PAGE_NOACCESS
            return (protect & 0xFF) != 0x01;
        }

        private static ulong SaturatingAdd(ulong left, ulong right) =>
            ulong.MaxValue - left < right ? ulong.MaxValue : left + right;

        private static bool TryParseHexPattern(
            string text, out byte[] pattern, out bool[] wildcard)
        {
            pattern = Array.Empty<byte>();
            wildcard = Array.Empty<bool>();

            string trimmed = text.Trim();
            if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[2..];
            }

            var values = new List<byte>();
            var wilds = new List<bool>();

            int nibbleCount = 0;
            int value = 0;
            bool hasWildcard = false;

            foreach (char ch in trimmed)
            {
                if (char.IsWhiteSpace(ch) || ch == ',' || ch == '_')
                {
                    continue;
                }

                int nibble;
                bool isWildcard = false;

                if (ch == '?')
                {
                    nibble = 0;
                    isWildcard = true;
                }
                else
                {
                    nibble = HexValue(ch);
                    if (nibble < 0)
                    {
                        return false;
                    }
                }

                value = (value << 4) | nibble;
                hasWildcard |= isWildcard;
                nibbleCount++;

                if (nibbleCount == 2)
                {
                    values.Add((byte)value);
                    wilds.Add(hasWildcard);

                    nibbleCount = 0;
                    value = 0;
                    hasWildcard = false;
                }
            }

            if (nibbleCount != 0 || values.Count == 0 || values.Count > MaxPatternLength)
            {
                return false;
            }

            pattern = values.ToArray();
            wildcard = wilds.ToArray();
            return true;
        }

        private static int HexValue(char ch) => ch switch
        {
            >= '0' and <= '9' => ch - '0',
            >= 'a' and <= 'f' => ch - 'a' + 10,
            >= 'A' and <= 'F' => ch - 'A' + 10,
            _ => -1,
        };
    }
}
