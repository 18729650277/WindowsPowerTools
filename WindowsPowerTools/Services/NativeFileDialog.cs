using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Storage;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// Windows 10 兼容的文件选择器。
    /// 未打包且以管理员身份运行时，UWP 的 FileOpenPicker / FileSavePicker 在 Windows 10 上
    /// 会以 0x80004005（E_FAIL）失败（Windows 11 已修复），因此 Windows 10 改用 Win32 通用对话框。
    /// </summary>
    internal static class NativeFileDialog
    {
        /// <summary>Windows 11（内部版本 22000）及以上仍使用系统新式选择器。</summary>
        public static bool IsWindows10 => Environment.OSVersion.Version.Build < 22000;

        private const int OfnOverwritePrompt = 0x00000002;
        private const int OfnNoChangeDir = 0x00000008;
        private const int OfnAllowMultiSelect = 0x00000200;
        private const int OfnPathMustExist = 0x00000800;
        private const int OfnFileMustExist = 0x00001000;
        private const int OfnExplorer = 0x00080000;

        /// <summary>打开文件对话框；用户取消时返回空数组。</summary>
        public static string[] OpenFiles(nint owner, bool multiSelect, params string[] extensions)
        {
            const int maxFileChars = 8192;
            nint buffer = Marshal.AllocHGlobal(maxFileChars * sizeof(char));
            try
            {
                ClearBuffer(buffer, maxFileChars);

                var dialog = new OpenFileName
                {
                    lStructSize = Marshal.SizeOf<OpenFileName>(),
                    hwndOwner = owner,
                    lpstrFilter = BuildFilter(extensions),
                    lpstrFile = buffer,
                    nMaxFile = maxFileChars,
                    Flags = OfnExplorer | OfnFileMustExist | OfnPathMustExist | OfnNoChangeDir
                            | (multiSelect ? OfnAllowMultiSelect : 0),
                };

                return GetOpenFileNameW(ref dialog)
                    ? ParseMultiSelect(ReadBuffer(buffer, maxFileChars))
                    : Array.Empty<string>();
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        /// <summary>另存为对话框；用户取消时返回 null。</summary>
        public static string? SaveFile(nint owner, string defaultName, string extension, params string[] extensions)
        {
            string suffix = extension.StartsWith('.') ? extension : "." + extension;
            const int maxFileChars = 1024;
            nint buffer = Marshal.AllocHGlobal(maxFileChars * sizeof(char));
            try
            {
                ClearBuffer(buffer, maxFileChars);
                WriteBuffer(buffer, defaultName, maxFileChars);

                var dialog = new OpenFileName
                {
                    lStructSize = Marshal.SizeOf<OpenFileName>(),
                    hwndOwner = owner,
                    lpstrFilter = BuildFilter(extensions.Length > 0 ? extensions : new[] { suffix }),
                    lpstrFile = buffer,
                    nMaxFile = maxFileChars,
                    lpstrDefExt = suffix.TrimStart('.'),
                    Flags = OfnExplorer | OfnPathMustExist | OfnOverwritePrompt | OfnNoChangeDir,
                };

                return GetSaveFileNameW(ref dialog) ? Marshal.PtrToStringUni(buffer) : null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        /// <summary>把非托管缓冲区清零，避免对话框读到随机残留字符。</summary>
        private static void ClearBuffer(nint buffer, int maxChars)
        {
            var zeros = new byte[maxChars * sizeof(char)];
            Marshal.Copy(zeros, 0, buffer, zeros.Length);
        }

        /// <summary>把初始文件名写进非托管缓冲区（保留末尾 0）。</summary>
        private static void WriteBuffer(nint buffer, string text, int maxChars)
        {
            char[] chars = text.Length > maxChars - 1
                ? text[..(maxChars - 1)].ToCharArray()
                : text.ToCharArray();
            Marshal.Copy(chars, 0, buffer, chars.Length);
        }

        /// <summary>
        /// 读取对话框返回的缓冲区：单选是完整路径，多选是「目录\0文件1\0文件2\0\0」，
        /// 因此以连续两个 0 作为结束标志（PtrToStringUni 会截断在第一个 0，不能用于多选）。
        /// </summary>
        private static string ReadBuffer(nint buffer, int maxChars)
        {
            var chars = new List<char>(maxChars);
            for (int i = 0; i < maxChars; i++)
            {
                short value = Marshal.ReadInt16(buffer, i * sizeof(char));
                if (value == 0)
                {
                    short next = i + 1 < maxChars
                        ? Marshal.ReadInt16(buffer, (i + 1) * sizeof(char))
                        : (short)0;
                    if (next == 0)
                    {
                        break;
                    }
                }

                chars.Add((char)value);
            }

            return new string(chars.ToArray());
        }

        /// <summary>把对话框返回的路径转成 StorageFile；保存场景允许创建新文件。</summary>
        public static async Task<StorageFile?> ToStorageFileAsync(string path, bool createIfMissing)
        {
            if (!createIfMissing)
            {
                return File.Exists(path) ? await StorageFile.GetFileFromPathAsync(path) : null;
            }

            string? directory = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(directory))
            {
                return null;
            }

            StorageFolder folder = await StorageFolder.GetFolderFromPathAsync(directory);
            return await folder.CreateFileAsync(Path.GetFileName(path), CreationCollisionOption.ReplaceExisting);
        }

        private static string BuildFilter(string[] extensions)
        {
            string patterns = string.Join(";", Array.ConvertAll(extensions, e => "*" + e));
            // 每段之间用 \0 分隔，最后以两个 \0 结束
            return $"Files ({patterns})\0{patterns}\0All files (*.*)\0*.*\0\0";
        }

        private static string[] ParseMultiSelect(string raw)
        {
            string[] parts = raw.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                return Array.Empty<string>();
            }

            // 单选时缓冲区就是完整路径；多选时第一段是目录，后面是文件名
            if (parts.Length == 1)
            {
                return parts;
            }

            var files = new List<string>(parts.Length - 1);
            for (int i = 1; i < parts.Length; i++)
            {
                files.Add(Path.Combine(parts[0], parts[i]));
            }

            return files.ToArray();
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct OpenFileName
        {
            public int lStructSize;
            public nint hwndOwner;
            public nint hInstance;
            [MarshalAs(UnmanagedType.LPWStr)] public string? lpstrFilter;
            [MarshalAs(UnmanagedType.LPWStr)] public string? lpstrCustomFilter;
            public int nMaxCustFilter;
            public int nFilterIndex;
            public nint lpstrFile;
            public int nMaxFile;
            public nint lpstrFileTitle;
            public int nMaxFileTitle;
            [MarshalAs(UnmanagedType.LPWStr)] public string? lpstrInitialDir;
            [MarshalAs(UnmanagedType.LPWStr)] public string? lpstrTitle;
            public int Flags;
            public short nFileOffset;
            public short nFileExtension;
            [MarshalAs(UnmanagedType.LPWStr)] public string? lpstrDefExt;
            public nint lCustData;
            public nint lpfnHook;
            [MarshalAs(UnmanagedType.LPWStr)] public string? lpTemplateName;
            public nint pvReserved;
            public int dwReserved;
            public int flagsEx;
        }

        [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetOpenFileNameW(ref OpenFileName dialog);

        [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetSaveFileNameW(ref OpenFileName dialog);
    }
}
