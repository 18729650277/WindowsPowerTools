using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using SharpSevenZip;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 压缩包创建：通过 7z.dll（SharpSevenZip）在用户态完成，仅 R3，不经过内核驱动。
    /// 支持 7z / ZIP 两种可写格式，以及 7z.dll 对应的压缩算法。
    /// </summary>
    internal static class ArchiveCompressionService
    {
        public enum ArchiveKind
        {
            SevenZip,
            Zip,
        }

        private static readonly object LibraryGate = new();
        private static bool _libraryConfigured;

        /// <summary>当前格式可选的算法 Key（default 为格式默认算法）。</summary>
        public static IReadOnlyList<string> GetMethodKeys(ArchiveKind kind) => kind == ArchiveKind.Zip
            ? new[] { "default", "deflate", "bzip2", "lzma", "ppmd", "copy" }
            : new[] { "default", "lzma2", "lzma", "ppmd", "bzip2", "deflate", "copy" };

        /// <summary>把选中的文件 / 文件夹（递归）压缩到指定压缩包。</summary>
        public static void CompressPaths(
            string archivePath,
            IReadOnlyList<string> paths,
            ArchiveKind kind,
            int level,
            string methodKey,
            CancellationToken token,
            IProgress<int>? progress)
        {
            var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (string path in paths)
            {
                token.ThrowIfCancellationRequested();

                string trimmed = Path.TrimEndingDirectorySeparator(path);
                string topName = Path.GetFileName(trimmed);
                if (topName.Length == 0)
                {
                    continue;
                }

                if (Directory.Exists(trimmed))
                {
                    // 顶层目录 + 递归目录（用于保留空文件夹）
                    entries[topName] = null!;
                    string parent = Path.GetDirectoryName(trimmed) ?? string.Empty;

                    foreach (string directory in Directory.EnumerateDirectories(
                        trimmed, "*", SearchOption.AllDirectories))
                    {
                        token.ThrowIfCancellationRequested();
                        entries[Path.GetRelativePath(parent, directory)] = null!;
                    }

                    foreach (string file in Directory.EnumerateFiles(
                        trimmed, "*", SearchOption.AllDirectories))
                    {
                        token.ThrowIfCancellationRequested();
                        entries[Path.GetRelativePath(parent, file)] = file;
                    }
                }
                else if (File.Exists(trimmed))
                {
                    entries[topName] = trimmed;
                }
            }

            if (entries.Count == 0)
            {
                throw new InvalidOperationException(Localization.T("FileCompressNoSelection"));
            }

            SharpSevenZipCompressor compressor = CreateCompressor(kind, level, methodKey, progress);
            compressor.CompressFileDictionary(entries, archivePath);
        }

        /// <summary>把数据流内容压缩到指定压缩包（条目名使用流名称）。</summary>
        public static void CompressStreams(
            string archivePath,
            IReadOnlyList<(string EntryName, string StreamPath)> items,
            ArchiveKind kind,
            int level,
            string methodKey,
            CancellationToken token,
            IProgress<int>? progress)
        {
            if (items.Count == 0)
            {
                throw new InvalidOperationException(Localization.T("FileCompressNoSelection"));
            }

            var entries = new Dictionary<string, StreamWithAttributes>(StringComparer.OrdinalIgnoreCase);
            var streams = new List<FileStream>();

            try
            {
                foreach ((string entryName, string streamPath) in items)
                {
                    token.ThrowIfCancellationRequested();
                    var stream = new FileStream(
                        streamPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete,
                        64 * 1024,
                        FileOptions.SequentialScan);
                    streams.Add(stream);
                    entries[entryName] = new StreamWithAttributes(stream, null, null, null);
                }

                SharpSevenZipCompressor compressor = CreateCompressor(kind, level, methodKey, progress);
                compressor.CompressStreamDictionary(entries, archivePath);
            }
            finally
            {
                foreach (FileStream stream in streams)
                {
                    stream.Dispose();
                }
            }
        }

        private static SharpSevenZipCompressor CreateCompressor(
            ArchiveKind kind, int level, string methodKey, IProgress<int>? progress)
        {
            EnsureLibrary();

            var compressor = new SharpSevenZipCompressor
            {
                ArchiveFormat = kind == ArchiveKind.Zip ? OutArchiveFormat.Zip : OutArchiveFormat.SevenZip,
                CompressionLevel = MapLevel(level),
                CompressionMethod = MapMethod(methodKey, kind),
                IncludeEmptyDirectories = true,
            };

            if (progress is not null)
            {
                compressor.Compressing += (_, args) => progress.Report(args.PercentDone);
            }

            return compressor;
        }

        private static void EnsureLibrary()
        {
            lock (LibraryGate)
            {
                if (_libraryConfigured)
                {
                    return;
                }

                string library = Path.Combine(AppContext.BaseDirectory, "x64", "7z.dll");
                if (!File.Exists(library))
                {
                    throw new FileNotFoundException(
                        string.Format(Localization.T("FileCompressFailed"), library));
                }

                SharpSevenZipBase.SetLibraryPath(library);
                _libraryConfigured = true;
            }
        }

        private static CompressionLevel MapLevel(int level) => level switch
        {
            <= 0 => CompressionLevel.None,
            <= 2 => CompressionLevel.Fast,
            <= 4 => CompressionLevel.Low,
            <= 6 => CompressionLevel.Normal,
            <= 8 => CompressionLevel.High,
            _ => CompressionLevel.Ultra,
        };

        private static CompressionMethod MapMethod(string key, ArchiveKind kind) => key switch
        {
            "copy" => CompressionMethod.Copy,
            "deflate" => CompressionMethod.Deflate,
            "bzip2" => CompressionMethod.BZip2,
            "lzma" => CompressionMethod.Lzma,
            "lzma2" when kind == ArchiveKind.SevenZip => CompressionMethod.Lzma2,
            "ppmd" => CompressionMethod.Ppmd,
            _ => CompressionMethod.Default,
        };
    }
}
