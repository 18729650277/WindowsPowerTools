using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using SevenZipExtractor;

namespace WindowsPowerTools.Services
{
    /// <summary>压缩包内的一行（文件或目录）。</summary>
    internal sealed class ArchiveEntryInfo
    {
        public ArchiveEntryInfo(string name, bool isDirectory, long size, DateTime modified)
        {
            Name = name;
            IsDirectory = isDirectory;
            Size = size;
            Modified = modified;
        }

        public string Name { get; }

        public bool IsDirectory { get; }

        public long Size { get; }

        public DateTime Modified { get; }
    }

    /// <summary>
    /// 压缩包浏览 / 解压：完全在用户态通过 7z.dll 完成，不经过内核驱动。
    /// 原生库随程序发布在 x64\7z.dll（SevenZipExtractor 的查找位置）。
    /// </summary>
    internal static class ArchiveService
    {
        private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".7z", ".zip", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".tbz2", ".xz", ".txz",
            ".cab", ".iso", ".img", ".wim", ".swm", ".lzma", ".z", ".arj", ".lzh",
            ".lha", ".cpio", ".rpm", ".deb",
        };

        public static bool IsArchiveFile(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            string extension = Path.GetExtension(path);
            return extension.Length > 1 && ArchiveExtensions.Contains(extension);
        }

        /// <summary>规范化内部目录：去掉首尾分隔符，统一为反斜杠（根返回空串）。</summary>
        public static string NormalizePrefix(string prefix)
        {
            if (string.IsNullOrEmpty(prefix))
            {
                return string.Empty;
            }

            return prefix.Replace('/', '\\').Trim('\\');
        }

        public static string GetParentPrefix(string prefix)
        {
            string normalized = NormalizePrefix(prefix);
            int separator = normalized.LastIndexOf('\\');
            return separator < 0 ? string.Empty : normalized.Substring(0, separator);
        }

        /// <summary>列出压缩包内指定目录的直接子项。</summary>
        public static List<ArchiveEntryInfo> ListDirectory(string archivePath, string prefix)
        {
            string normalizedPrefix = NormalizePrefix(prefix);
            string matchPrefix = normalizedPrefix.Length == 0
                ? string.Empty
                : normalizedPrefix + "\\";

            var items = new Dictionary<string, ArchiveEntryInfo>(StringComparer.OrdinalIgnoreCase);

            using var archive = new ArchiveFile(archivePath);
            foreach (Entry entry in archive.Entries)
            {
                string name = NormalizeEntryName(entry.FileName);
                if (name.Length == 0 ||
                    !name.StartsWith(matchPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string remainder = name.Substring(matchPrefix.Length);
                if (remainder.Length == 0)
                {
                    continue;
                }

                int separator = remainder.IndexOf('\\');
                if (separator >= 0)
                {
                    string directoryName = remainder.Substring(0, separator);
                    if (directoryName.Length > 0)
                    {
                        items.TryAdd(
                            directoryName,
                            new ArchiveEntryInfo(directoryName, true, 0, DateTime.MinValue));
                    }

                    continue;
                }

                if (entry.IsFolder)
                {
                    items.TryAdd(
                        remainder,
                        new ArchiveEntryInfo(remainder, true, 0, DateTime.MinValue));
                }
                else
                {
                    long size = entry.Size > long.MaxValue ? long.MaxValue : (long)entry.Size;
                    items[remainder] = new ArchiveEntryInfo(
                        remainder, false, size, entry.LastWriteTime);
                }
            }

            return items.Values
                .OrderBy(item => item.IsDirectory ? 0 : 1)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>把压缩包内指定文件解压到目标路径（目标已存在时覆盖）。</summary>
        public static void ExtractEntry(string archivePath, string entryName, string destination)
        {
            string normalized = NormalizeEntryName(entryName);

            using var archive = new ArchiveFile(archivePath);
            foreach (Entry entry in archive.Entries)
            {
                if (entry.IsFolder ||
                    !string.Equals(
                        NormalizeEntryName(entry.FileName),
                        normalized,
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string? directory = Path.GetDirectoryName(destination);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                entry.Extract(destination);
                return;
            }

            throw new FileNotFoundException(
                string.Format(Localization.T("FileArchiveEntryMissing"), entryName));
        }

        /// <summary>解压全部内容到目标目录；逐项检查取消，阻止路径穿越。</summary>
        public static void ExtractAll(string archivePath, string destination, CancellationToken token)
        {
            Directory.CreateDirectory(destination);
            string root = Path.GetFullPath(destination).TrimEnd('\\') + "\\";

            using var archive = new ArchiveFile(archivePath);
            foreach (Entry entry in archive.Entries)
            {
                token.ThrowIfCancellationRequested();

                string name = NormalizeEntryName(entry.FileName);
                if (name.Length == 0)
                {
                    continue;
                }

                string target = Path.GetFullPath(Path.Combine(destination, name));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException(string.Format(
                        Localization.T("FileArchiveInvalidPath"), entry.FileName));
                }

                if (entry.IsFolder)
                {
                    Directory.CreateDirectory(target);
                    continue;
                }

                string? directory = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                // Entry.Extract 没有覆盖参数：先删除旧文件，保证解压结果是最新的
                if (File.Exists(target))
                {
                    File.Delete(target);
                }

                entry.Extract(target);
            }
        }

        /// <summary>压缩包稳定短标识（用于临时解压目录）。</summary>
        public static string GetStableKey(string archivePath)
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(archivePath.ToLowerInvariant()));
            return Convert.ToHexString(hash.AsSpan(0, 8));
        }

        internal static string NormalizeEntryName(string name) =>
            name.Replace('/', '\\').TrimStart('\\');
    }
}
