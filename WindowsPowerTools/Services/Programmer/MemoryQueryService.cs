using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace WindowsPowerTools.Services.Programmer
{
    /// <summary>
    /// 「程序员 · 内存」数据查询：后台枚举已提交区域，按页读取并缓存内存内容。
    /// 界面只负责展示；读取动作放在后台线程完成，滚动时不会阻塞主界面。
    /// </summary>
    internal static class MemoryQueryService
    {
        /// <summary>后台枚举指定进程的已提交内存区域。</summary>
        public static Task<(bool Success, List<MemoryRegion> Regions, int Error)> EnumerateRegionsAsync(
            uint processId) =>
            Task.Run(() =>
            {
                bool ok = ProcessMemoryService.Enumerate(
                    processId, out List<MemoryRegion> regions, out int error);
                return (ok, regions, error);
            });
    }

    /// <summary>
    /// 进程内存的按页读取器：4 KB 对齐读取并缓存，供虚拟化列表按需取用。
    /// 读页是同步的驱动调用，调用方应通过 <see cref="PrefetchAsync"/> 在后台预热页面，
    /// 让 UI 线程取页时基本都命中缓存。
    /// </summary>
    internal sealed class MemoryPageReader
    {
        private const int PageSize = 0x1000;
        private const int CacheLimit = 512;

        private readonly uint _processId;
        private readonly ConcurrentDictionary<ulong, byte[]> _cache = new();

        public MemoryPageReader(uint processId)
        {
            _processId = processId;
        }

        /// <summary>读取一段字节：按 4 KB 对齐读取并缓存页面。</summary>
        public byte[] ReadBytes(ulong address, int count)
        {
            var result = new byte[count];
            int done = 0;

            while (done < count)
            {
                ulong current = address + (ulong)done;
                byte[] page = ReadPage(current);
                int offset = (int)(current & (PageSize - 1));
                int copy = Math.Min(PageSize - offset, count - done);
                Array.Copy(page, offset, result, done, copy);
                done += copy;
            }

            return result;
        }

        /// <summary>读取地址所在的 4 KB 页面（命中缓存时立即返回）。</summary>
        public byte[] ReadPage(ulong address)
        {
            ulong pageBase = address & ~((ulong)PageSize - 1);
            if (_cache.TryGetValue(pageBase, out byte[]? cached))
            {
                return cached;
            }

            byte[] page = ReadPageCore(pageBase);
            Store(pageBase, page);
            return page;
        }

        /// <summary>在后台预读一段地址范围涉及的页面，避免滚动时由 UI 线程读取。</summary>
        public Task PrefetchAsync(ulong address, int length) =>
            Task.Run(() =>
            {
                if (length <= 0)
                {
                    return;
                }

                ulong end = address + (ulong)length;
                for (ulong page = address & ~((ulong)PageSize - 1);
                     page < end;
                     page += PageSize)
                {
                    if (!_cache.ContainsKey(page))
                    {
                        Store(page, ReadPageCore(page));
                    }
                }
            });

        /// <summary>写入后丢弃受影响的页缓存，保证下次读取拿到新内容。</summary>
        public void Invalidate(ulong address, int length)
        {
            ulong end = address + (ulong)length;
            for (ulong page = address & ~((ulong)PageSize - 1); page < end; page += PageSize)
            {
                _cache.TryRemove(page, out _);
            }
        }

        public void Clear() => _cache.Clear();

        private byte[] ReadPageCore(ulong pageBase)
        {
            DriverCallState state = DriverClient.ReadMemory(
                _processId, pageBase, PageSize, out byte[] buffer, out int read, out _);

            var page = new byte[PageSize];
            if (state == DriverCallState.Success && read > 0 && buffer.Length > 0)
            {
                Array.Copy(buffer, page, Math.Min(read, PageSize));
            }

            return page;
        }

        private void Store(ulong pageBase, byte[] page)
        {
            if (_cache.Count >= CacheLimit)
            {
                _cache.Clear();
            }

            _cache[pageBase] = page;
        }
    }
}
