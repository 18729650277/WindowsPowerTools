using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace WindowsPowerTools.Services
{
    /// <summary>文件的一个备用数据流（ADS）。</summary>
    internal sealed record NtfsStreamInfo(string Name, string RawName, long Size);

    /// <summary>通过 FindFirstStreamW / FindNextStreamW 枚举与读取 NTFS 备用数据流。</summary>
    internal static class NtfsStreamService
    {
        private const int StreamInfoLevelStandard = 0;
        private static readonly nint InvalidHandle = new(-1);

        public static List<NtfsStreamInfo> Enumerate(string filePath)
        {
            var streams = new List<NtfsStreamInfo>();
            nint handle = FindFirstStreamW(
                filePath, StreamInfoLevelStandard, out Win32FindStreamData data, 0);
            if (handle == InvalidHandle || handle == 0)
            {
                return streams;
            }

            try
            {
                while (true)
                {
                    string raw = data.StreamName ?? string.Empty;

                    // 无名数据流（::$DATA）就是文件内容本身，不列入备用数据流
                    if (!raw.StartsWith("::", StringComparison.Ordinal))
                    {
                        string name = raw.TrimStart(':');
                        int suffix = name.LastIndexOf(":$DATA", StringComparison.OrdinalIgnoreCase);
                        if (suffix >= 0)
                        {
                            name = name.Substring(0, suffix);
                        }

                        if (name.Length > 0)
                        {
                            streams.Add(new NtfsStreamInfo(name, raw, data.StreamSize));
                        }
                    }

                    if (!FindNextStreamW(handle, out data))
                    {
                        break;
                    }
                }
            }
            finally
            {
                FindClose(handle);
            }

            streams.Sort((left, right) =>
                string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase));
            return streams;
        }

        /// <summary>读取数据流内容（最多 maxBytes 字节）。</summary>
        public static (byte[] Data, bool Truncated) Read(string streamPath, int maxBytes)
        {
            using var stream = new FileStream(
                streamPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                64 * 1024,
                FileOptions.SequentialScan);

            long length = stream.Length;
            int count = (int)Math.Min(length, maxBytes);
            var buffer = new byte[count];
            int read = 0;
            while (read < count)
            {
                int current = stream.Read(buffer, read, count - read);
                if (current <= 0)
                {
                    break;
                }

                read += current;
            }

            if (read < count)
            {
                Array.Resize(ref buffer, read);
            }

            return (buffer, length > count);
        }

        /// <summary>把「文件:流」路径拆成宿主文件与流名（含 :$DATA 后缀）。</summary>
        public static bool TryParseStreamPath(string path, out string file, out string rawStream)
        {
            file = string.Empty;
            rawStream = string.Empty;

            if (path.Length < 4)
            {
                return false;
            }

            int colon = path.IndexOf(':', 2);
            if (colon <= 2)
            {
                return false;
            }

            string candidate = path.Substring(0, colon);
            if (!File.Exists(candidate))
            {
                return false;
            }

            string stream = path.Substring(colon + 1);
            if (stream.Length == 0)
            {
                return false;
            }

            file = candidate;
            rawStream = stream;
            return true;
        }

        /// <summary>「:Zone.Identifier:$DATA」→「Zone.Identifier」。</summary>
        public static string GetDisplayName(string rawStream)
        {
            string name = rawStream.TrimStart(':');
            int suffix = name.LastIndexOf(":$DATA", StringComparison.OrdinalIgnoreCase);
            return suffix >= 0 ? name.Substring(0, suffix) : name;
        }

        /// <summary>数据流是否存在。</summary>
        public static bool StreamExists(string file, string streamName)
        {
            try
            {
                using var stream = new FileStream(
                    file + ":" + streamName,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>在指定宿主文件上生成不重名的数据流名称。</summary>
        public static string GetUniqueStreamName(string file, string desiredName)
        {
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (NtfsStreamInfo stream in Enumerate(file))
            {
                existing.Add(stream.Name);
            }

            if (!existing.Contains(desiredName))
            {
                return desiredName;
            }

            string baseName = desiredName;
            string extension = string.Empty;
            int dot = desiredName.LastIndexOf('.');
            if (dot > 0)
            {
                baseName = desiredName.Substring(0, dot);
                extension = desiredName.Substring(dot);
            }

            for (int index = 2; index < 1000; index++)
            {
                string candidate = $"{baseName} ({index}){extension}";
                if (!existing.Contains(candidate))
                {
                    return candidate;
                }
            }

            return desiredName + " (" + Environment.TickCount64 + ")";
        }

        /// <summary>流 → 文件 / 流，按块复制，支持取消。</summary>
        public static void CopyTo(string sourcePath, string destinationPath, CancellationToken token)
        {
            using var input = new FileStream(
                sourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                64 * 1024,
                FileOptions.SequentialScan);

            using var output = new FileStream(
                destinationPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                64 * 1024,
                FileOptions.SequentialScan);

            var buffer = new byte[64 * 1024];
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int read = input.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    break;
                }

                output.Write(buffer, 0, read);
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct Win32FindStreamData
        {
            public long StreamSize;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)]
            public string StreamName;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint FindFirstStreamW(
            string fileName,
            int infoLevel,
            out Win32FindStreamData findStreamData,
            uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindNextStreamW(
            nint findStream,
            out Win32FindStreamData findStreamData);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindClose(nint findHandle);
    }
}
