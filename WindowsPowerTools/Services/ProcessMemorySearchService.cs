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

        /// <summary>因限制中断时的续搜区域索引（LimitReached 时有效）。</summary>
        public int ResumeRegionIndex { get; set; }

        /// <summary>因限制中断时的续搜地址（LimitReached 时有效）。</summary>
        public ulong ResumeAddress { get; set; }
    }

    /// <summary>一次搜索的参数：限制上限与断点续搜信息。</summary>
    internal sealed class MemorySearchOptions
    {
        /// <summary>总扫描字节上限（ulong.MaxValue 表示不限制）。</summary>
        public ulong MaxScanBytes { get; init; } = ProcessMemorySearchService.MaxTotalScanBytes;

        /// <summary>结果条数上限（int.MaxValue 表示不限制）。</summary>
        public int MaxResults { get; init; } = ProcessMemorySearchService.MaxResults;

        /// <summary>续搜起始的区域索引。</summary>
        public int ResumeRegionIndex { get; init; }

        /// <summary>续搜起始地址（小于区域基址时从区域开头开始）。</summary>
        public ulong ResumeAddress { get; init; }

        /// <summary>已经扫描过的字节数（续搜时继续累计进度与上限）。</summary>
        public ulong ScannedSoFar { get; init; }

        /// <summary>已存在的命中地址（续搜时用于去重）。</summary>
        public HashSet<ulong>? KnownAddresses { get; init; }
    }

    /// <summary>
    /// 整个进程内存搜索：枚举所有已提交且可读的区域，按 64 KB 分块通过驱动读取，
    /// 支持十六进制（?? 通配）、UTF-16 LE 文本、UTF-8 文本；可取消、可限制结果数量。
    /// </summary>
    internal static class ProcessMemorySearchService
    {
        public const int MaxResults = 10000;

        /// <summary>
        /// 单次搜索的总扫描字节上限。分块读取会为每个 64 KB 块分配托管缓冲，
        /// 并频繁打开/关闭驱动设备；扫描 GB 级进程（如 explorer）时累计分配可达数 GB、
        /// 驱动 IOCTL 上万次，是触发 CLR 内部崩溃（0x80131506）的高风险场景，
        /// 因此必须设置硬上限，超过后提前结束并标记 LimitReached。
        /// </summary>
        public const ulong MaxTotalScanBytes = 4UL * 1024 * 1024 * 1024;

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
            List<MemorySearchResult> results,
            MemorySearchOptions? options = null)
        {
            options ??= new MemorySearchOptions();
            var outcome = new MemorySearchOutcome { Scanned = options.ScannedSoFar };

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

            progress?.Report(new MemorySearchProgress(
                outcome.Scanned, outcome.Total, results.Count));

            HashSet<ulong> seen = options.KnownAddresses ?? new HashSet<ulong>();
            int startRegion = Math.Clamp(options.ResumeRegionIndex, 0, regions.Count);

            for (int index = startRegion; index < regions.Count; index++)
            {
                MemoryRegion region = regions[index];

                if (token.IsCancellationRequested)
                {
                    outcome.Cancelled = true;
                    break;
                }

                if (!IsReadable(region.Protect) || region.Size == 0)
                {
                    continue;
                }

                if (outcome.Scanned >= options.MaxScanBytes)
                {
                    outcome.LimitReached = true;
                    outcome.ResumeRegionIndex = index;
                    outcome.ResumeAddress = region.BaseAddress;
                    break;
                }

                // 续搜时从记录的位置继续，避免重复扫描整个区域
                ulong startAddress = index == startRegion
                        && options.ResumeAddress > region.BaseAddress
                    ? options.ResumeAddress
                    : region.BaseAddress;

                ScanRegion(
                    processId,
                    region,
                    index,
                    startAddress,
                    pattern,
                    wildcard,
                    outcome,
                    progress,
                    token,
                    results,
                    seen,
                    options.MaxScanBytes,
                    options.MaxResults);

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
            int regionIndex,
            ulong startAddress,
            byte[] pattern,
            bool[] wildcard,
            MemorySearchOutcome outcome,
            IProgress<MemorySearchProgress>? progress,
            CancellationToken token,
            List<MemorySearchResult> results,
            HashSet<ulong> seen,
            ulong maxScanBytes,
            int maxResults)
        {
            int matchLength = pattern.Length;
            int overlap = matchLength - 1;

            ulong position = startAddress;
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

                if (outcome.Scanned >= maxScanBytes)
                {
                    outcome.LimitReached = true;
                    outcome.ResumeRegionIndex = regionIndex;
                    outcome.ResumeAddress = position;
                    return;
                }

                // 驱动单次最多扫描 4 MB；边界处与下一块重叠，避免漏掉跨块匹配
                int chunkLength = (int)Math.Min((ulong)DriverClient.MaxScanLength, regionEnd - position);
                if (chunkLength < matchLength)
                {
                    break;
                }

                DriverCallState state = DriverClient.ScanMemory(
                    processId,
                    position,
                    chunkLength,
                    pattern,
                    wildcard,
                    out ulong[] hitAddresses,
                    out _,
                    out int scanned,
                    out _);

                if (state == DriverCallState.NotLoaded)
                {
                    outcome.DriverMissing = true;
                    return;
                }

                if (state == DriverCallState.Success)
                {
                    foreach (ulong hitAddress in hitAddresses)
                    {
                        if (!seen.Add(hitAddress))
                        {
                            continue;
                        }

                        results.Add(new MemorySearchResult(
                            hitAddress,
                            region.ModulePath,
                            BuildPreviewAt(processId, hitAddress, matchLength)));

                        if (results.Count >= maxResults)
                        {
                            outcome.LimitReached = true;

                            // 记录断点：下次从本块开头续扫（已有地址会去重）
                            outcome.ResumeRegionIndex = regionIndex;
                            outcome.ResumeAddress = position;
                            break;
                        }
                    }
                }

                outcome.Scanned = SaturatingAdd(
                    outcome.Scanned, (ulong)(scanned > 0 ? scanned : chunkLength));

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

        /// <summary>按命中地址读取周围字节生成预览；命中通常很少，开销可忽略。</summary>
        private static string BuildPreviewAt(uint processId, ulong address, int matchLength)
        {
            const int window = 32;
            ulong start = address > (ulong)window ? address - (ulong)window : 0;
            int total = window + matchLength + window;

            if (DriverClient.ReadMemory(processId, start, total, out byte[] buffer, out int read, out _)
                != DriverCallState.Success || read <= 0)
            {
                return string.Empty;
            }

            int offset = (int)(address - start);
            if (offset < 0 || offset >= buffer.Length)
            {
                return string.Empty;
            }

            return BuildPreview(buffer, offset, matchLength);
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
