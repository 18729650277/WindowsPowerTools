using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace WindowsPowerTools.Services.Programmer
{
    /// <summary>目录枚举得到的一行基础信息（与界面无关的纯数据）。</summary>
    internal readonly record struct FileEntry(
        string FullPath,
        string Name,
        bool IsDirectory,
        long Size,
        DateTime Modified);

    /// <summary>
    /// 「程序员 · 文件」数据查询：目录遍历在后台线程完成，
    /// 界面只负责把结果套用到列表上，避免大目录遍历时卡住主界面。
    /// </summary>
    internal static class FileQueryService
    {
        /// <summary>后台枚举目录下的直接子项（文件夹在前，再按名称排序）。</summary>
        public static Task<List<FileEntry>> EnumerateAsync(string path) =>
            Task.Run(() => Enumerate(path));

        private static List<FileEntry> Enumerate(string path)
        {
            var entries = new List<FileEntry>();
            var directory = new DirectoryInfo(path);

            foreach (FileSystemInfo info in directory.EnumerateFileSystemInfos())
            {
                try
                {
                    bool isDirectory =
                        (info.Attributes & System.IO.FileAttributes.Directory) != 0;
                    long size = 0;
                    if (!isDirectory && info is FileInfo file)
                    {
                        size = file.Length;
                    }

                    entries.Add(new FileEntry(
                        info.FullName, info.Name, isDirectory, size, info.LastWriteTime));
                }
                catch (Exception ex) when (
                    ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    // 单个项目读取失败（权限 / 路径失效）时跳过，不影响其他项目
                }
            }

            entries.Sort((left, right) =>
            {
                if (left.IsDirectory != right.IsDirectory)
                {
                    return left.IsDirectory ? -1 : 1;
                }

                return string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
            });

            return entries;
        }
    }
}
