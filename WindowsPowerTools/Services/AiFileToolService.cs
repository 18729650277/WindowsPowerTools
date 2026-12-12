using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 供 AI Agent 调用的文件操作。普通模式与内核模式严格分离：
    /// 调用方通过 useKernel 显式选择，普通模式失败时不会自动切换到内核模式。
    /// </summary>
    internal static class AiFileToolService
    {
        private const int MaxListEntries = 200;

        public static string List(string path)
        {
            string full = Path.GetFullPath(path);
            if (!Directory.Exists(full))
            {
                return $"目录不存在：{full}";
            }

            var builder = new StringBuilder();
            builder.AppendLine($"目录 {full}：");

            var entries = new List<(string Name, bool Directory, long Size, DateTime Modified)>();
            foreach (string dir in Directory.EnumerateDirectories(full))
            {
                var info = new DirectoryInfo(dir);
                entries.Add((info.Name + "\\", true, 0, info.LastWriteTime));
            }

            foreach (string file in Directory.EnumerateFiles(full))
            {
                var info = new FileInfo(file);
                entries.Add((info.Name, false, info.Length, info.LastWriteTime));
            }

            foreach (var entry in entries
                .OrderBy(item => item.Directory ? 0 : 1)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .Take(MaxListEntries))
            {
                builder.AppendLine(
                    $"{entry.Name} | {(entry.Directory ? "<目录>" : FormatSize(entry.Size))} | " +
                    entry.Modified.ToString("yyyy-MM-dd HH:mm"));
            }

            if (entries.Count > MaxListEntries)
            {
                builder.AppendLine($"…（共 {entries.Count} 项，仅显示前 {MaxListEntries} 项）");
            }

            return builder.ToString().TrimEnd();
        }

        public static string Create(string path, bool directory, bool useKernel)
        {
            string full = Path.GetFullPath(path);
            if (File.Exists(full) || Directory.Exists(full))
            {
                return $"目标已存在：{full}";
            }

            if (useKernel)
            {
                if (!DriverClient.IsDriverRunning())
                {
                    return "内核驱动未运行，无法使用内核模式";
                }

                if (!FileFilterService.TryToNtPath(full, out string ntPath))
                {
                    return $"无法转换为 NT 路径：{full}";
                }

                int status;
                DriverCallState state = directory
                    ? DriverClient.KernelCreateDirectory(ntPath, out status)
                    : DriverClient.KernelCreateFile(ntPath, out status);
                return state == DriverCallState.Success
                    ? $"已创建（内核 API）：{full}"
                    : $"创建失败（内核 API）：0x{status:X8}";
            }

            string? parent = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            if (directory)
            {
                Directory.CreateDirectory(full);
            }
            else
            {
                using (File.Create(full))
                {
                    // 仅创建空文件
                }
            }

            return $"已创建（普通 API）：{full}";
        }

        public static string Copy(
            IReadOnlyList<string> sources,
            string destination,
            bool move,
            bool overwrite,
            bool useKernel)
        {
            if (sources.Count == 0)
            {
                return "没有要复制的源路径";
            }

            string destinationRoot = Path.GetFullPath(destination);
            if (!EnsureDirectory(destinationRoot, useKernel, out string directoryError))
            {
                return directoryError;
            }

            int ok = 0;
            int failed = 0;
            string? firstError = null;

            foreach (string source in sources)
            {
                string fullSource = Path.GetFullPath(source);
                if (!File.Exists(fullSource) && !Directory.Exists(fullSource))
                {
                    failed++;
                    firstError ??= $"源不存在：{fullSource}";
                    continue;
                }

                string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(fullSource));
                string target = Path.Combine(destinationRoot, name);
                if (File.Exists(target) || Directory.Exists(target))
                {
                    if (!overwrite)
                    {
                        target = GetUniquePath(target);
                    }
                }

                try
                {
                    CopyOne(fullSource, target, useKernel, overwrite);

                    if (move)
                    {
                        if (Directory.Exists(fullSource))
                        {
                            Directory.Delete(fullSource, recursive: true);
                        }
                        else
                        {
                            File.Delete(fullSource);
                        }
                    }

                    ok++;
                }
                catch (Exception ex)
                {
                    failed++;
                    firstError ??= ex.Message;
                }
            }

            string api = useKernel ? "内核 API" : "普通 API";
            string action = move ? "移动" : "复制";
            string summary = $"{action}完成（{api}）：成功 {ok}，失败 {failed}";
            return failed > 0 ? $"{summary}；首个错误：{firstError}" : summary;
        }

        public static string Delete(IReadOnlyList<string> paths, bool useKernel)
        {
            int ok = 0;
            int failed = 0;
            string? firstError = null;

            foreach (string path in paths)
            {
                string full = Path.GetFullPath(path);
                try
                {
                    if (useKernel)
                    {
                        if (Directory.Exists(full))
                        {
                            failed++;
                            firstError ??= $"内核模式暂不支持删除目录：{full}";
                            continue;
                        }

                        if (!File.Exists(full))
                        {
                            failed++;
                            firstError ??= $"文件不存在：{full}";
                            continue;
                        }

                        if (!DriverClient.IsDriverRunning())
                        {
                            return "内核驱动未运行，无法使用内核模式";
                        }

                        if (!FileFilterService.TryToNtPath(full, out string ntPath))
                        {
                            failed++;
                            firstError ??= $"无法转换为 NT 路径：{full}";
                            continue;
                        }

                        DriverCallState state = DriverClient.ForceDeleteFile(
                            ntPath, out _, out int status, out _, out _);
                        if (state == DriverCallState.Success)
                        {
                            ok++;
                        }
                        else
                        {
                            failed++;
                            firstError ??= $"0x{status:X8}";
                        }
                    }
                    else if (Directory.Exists(full))
                    {
                        Directory.Delete(full, recursive: true);
                        ok++;
                    }
                    else if (File.Exists(full))
                    {
                        File.Delete(full);
                        ok++;
                    }
                    else
                    {
                        failed++;
                        firstError ??= $"路径不存在：{full}";
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    firstError ??= ex.Message;
                }
            }

            string api = useKernel ? "内核 API" : "普通 API";
            string summary = $"删除完成（{api}）：成功 {ok}，失败 {failed}";
            return failed > 0 ? $"{summary}；首个错误：{firstError}" : summary;
        }

        public static string Rename(string path, string newName)
        {
            string full = Path.GetFullPath(path);
            if (!File.Exists(full) && !Directory.Exists(full))
            {
                return $"路径不存在：{full}";
            }

            newName = (newName ?? string.Empty).Trim();
            if (newName.Length == 0 || newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || newName.Contains('\\') || newName.Contains('/'))
            {
                return "新名称非法";
            }

            string? directory = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(directory))
            {
                return "无法确定目标目录";
            }

            string target = Path.Combine(directory, newName);
            if (File.Exists(target) || Directory.Exists(target))
            {
                return $"目标已存在：{target}";
            }

            if (Directory.Exists(full))
            {
                Directory.Move(full, target);
            }
            else
            {
                File.Move(full, target);
            }

            return $"重命名完成（普通 API）：{full} → {target}";
        }

        public static string Compress(
            IReadOnlyList<string> sources,
            string archivePath,
            string format,
            int level,
            string method)
        {
            if (sources.Count == 0)
            {
                return "没有要压缩的源路径";
            }

            foreach (string source in sources)
            {
                if (!File.Exists(source) && !Directory.Exists(source))
                {
                    return $"源不存在：{source}";
                }
            }

            string fullArchive = Path.GetFullPath(archivePath);
            if (File.Exists(fullArchive) || Directory.Exists(fullArchive))
            {
                return $"压缩包已存在：{fullArchive}";
            }

            string? directory = Path.GetDirectoryName(fullArchive);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            ArchiveCompressionService.ArchiveKind kind =
                string.Equals(format, "zip", StringComparison.OrdinalIgnoreCase)
                    ? ArchiveCompressionService.ArchiveKind.Zip
                    : ArchiveCompressionService.ArchiveKind.SevenZip;

            ArchiveCompressionService.CompressPaths(
                fullArchive,
                sources,
                kind,
                Math.Clamp(level, 0, 9),
                string.IsNullOrWhiteSpace(method) ? "default" : method,
                System.Threading.CancellationToken.None,
                null);

            return $"压缩完成（普通 API）：{fullArchive}";
        }

        public static string Extract(string archivePath, string destination)
        {
            string fullArchive = Path.GetFullPath(archivePath);
            if (!File.Exists(fullArchive))
            {
                return $"压缩包不存在：{fullArchive}";
            }

            string fullDestination = Path.GetFullPath(destination);
            Directory.CreateDirectory(fullDestination);
            ArchiveService.ExtractAll(
                fullArchive, fullDestination, System.Threading.CancellationToken.None);
            return $"解压完成（普通 API）：{fullArchive} → {fullDestination}";
        }

        public static string Unlock(string path)
        {
            if (!DriverClient.IsDriverRunning())
            {
                return "内核驱动未运行";
            }

            string full = Path.GetFullPath(path);
            if (!File.Exists(full))
            {
                return $"文件不存在：{full}";
            }

            if (!FileFilterService.TryToNtPath(full, out string ntPath))
            {
                return $"无法转换为 NT 路径：{full}";
            }

            DriverCallState state = DriverClient.UnlockFile(
                ntPath, out int total, out int closed, out int skipped, out int status);
            return state == DriverCallState.Success
                ? $"解除占用完成（内核 API）：共 {total} 个句柄，关闭 {closed} 个，跳过 {skipped} 个"
                : $"解除占用失败（内核 API）：0x{status:X8}";
        }

        public static string SetProtected(string path, bool protect)
        {
            string full = Path.GetFullPath(path);
            if (!File.Exists(full) && !Directory.Exists(full))
            {
                return $"路径不存在：{full}";
            }

            string error;
            bool ok = protect
                ? FileFilterService.ProtectPath(
                    full,
                    FileFilterService.ProtectMode.Filter,
                    FileFilterService.ProtectPermissions.Default,
                    out _,
                    out error)
                : FileFilterService.UnprotectPath(full, out _, out error);

            string action = protect ? "保护" : "取消保护";
            return ok
                ? $"{action}完成（内核 API）：{full}"
                : $"{action}失败（内核 API）：{error}";
        }

        public static string ListStreams(string path)
        {
            string full = Path.GetFullPath(path);
            if (!File.Exists(full))
            {
                return $"文件不存在：{full}";
            }

            List<NtfsStreamInfo> streams = NtfsStreamService.Enumerate(full);
            if (streams.Count == 0)
            {
                return $"文件没有备用数据流：{full}";
            }

            var builder = new StringBuilder();
            builder.AppendLine($"文件 {full} 的数据流：");
            foreach (NtfsStreamInfo stream in streams)
            {
                builder.AppendLine($":{stream.Name} | {FormatSize(stream.Size)}");
            }

            return builder.ToString().TrimEnd();
        }

        private static void CopyOne(string source, string target, bool useKernel, bool overwrite)
        {
            if (Directory.Exists(source))
            {
                if (!EnsureDirectory(target, useKernel, out string error))
                {
                    throw new IOException(error);
                }

                string targetRoot = Path.GetFullPath(target);
                foreach (string directory in Directory.EnumerateDirectories(
                    source, "*", SearchOption.AllDirectories))
                {
                    string relative = Path.GetRelativePath(source, directory);
                    string destination = Path.Combine(targetRoot, relative);
                    if (!EnsureDirectory(destination, useKernel, out error))
                    {
                        throw new IOException(error);
                    }
                }

                foreach (string file in Directory.EnumerateFiles(
                    source, "*", SearchOption.AllDirectories))
                {
                    string relative = Path.GetRelativePath(source, file);
                    CopyFile(file, Path.Combine(targetRoot, relative), useKernel, overwrite);
                }
            }
            else
            {
                CopyFile(source, target, useKernel, overwrite);
            }
        }

        private static void CopyFile(
            string source, string target, bool useKernel, bool overwrite)
        {
            if (useKernel)
            {
                if (!DriverClient.IsDriverRunning())
                {
                    throw new IOException("内核驱动未运行");
                }

                if (File.Exists(target))
                {
                    if (!overwrite)
                    {
                        target = GetUniquePath(target);
                    }
                    else
                    {
                        if (!FileFilterService.TryToNtPath(target, out string ntExisting))
                        {
                            throw new IOException("无法转换为 NT 路径：" + target);
                        }

                        DriverCallState deleteState = DriverClient.ForceDeleteFile(
                            ntExisting, out _, out int deleteStatus, out _, out _);
                        if (deleteState != DriverCallState.Success)
                        {
                            throw new IOException($"无法覆盖目标文件：0x{deleteStatus:X8}");
                        }
                    }
                }

                if (!FileFilterService.TryToNtPath(source, out string ntSource)
                    || !FileFilterService.TryToNtPath(target, out string ntTarget))
                {
                    throw new IOException("无法转换为 NT 路径");
                }

                DriverCallState state = DriverClient.KernelCopyFile(
                    ntSource, ntTarget, out int status);
                if (state != DriverCallState.Success)
                {
                    throw new IOException($"内核复制失败：0x{status:X8}");
                }
            }
            else
            {
                File.Copy(source, target, overwrite);
            }
        }

        private static bool EnsureDirectory(string path, bool useKernel, out string error)
        {
            error = string.Empty;
            if (Directory.Exists(path))
            {
                return true;
            }

            if (!useKernel)
            {
                Directory.CreateDirectory(path);
                return true;
            }

            if (!DriverClient.IsDriverRunning())
            {
                error = "内核驱动未运行";
                return false;
            }

            if (!FileFilterService.TryToNtPath(path, out string ntPath))
            {
                error = $"无法转换为 NT 路径：{path}";
                return false;
            }

            DriverCallState state = DriverClient.KernelCreateDirectory(ntPath, out int status);
            if (state != DriverCallState.Success)
            {
                error = $"内核创建目录失败：0x{status:X8}";
                return false;
            }

            return true;
        }

        private static string GetUniquePath(string path)
        {
            if (!File.Exists(path) && !Directory.Exists(path))
            {
                return path;
            }

            string? directory = Path.GetDirectoryName(path);
            string name = Path.GetFileNameWithoutExtension(path);
            string extension = Path.GetExtension(path);
            for (int index = 2; index < 10000; index++)
            {
                string candidate = Path.Combine(
                    directory ?? string.Empty, $"{name} ({index}){extension}");
                if (!File.Exists(candidate) && !Directory.Exists(candidate))
                {
                    return candidate;
                }
            }

            return path + "." + Guid.NewGuid().ToString("N")[..8];
        }

        private static string FormatSize(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double value = bytes;
            int unit = 0;
            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }

            return unit == 0 ? $"{bytes} B" : $"{value:0.##} {units[unit]}";
        }
    }
}
