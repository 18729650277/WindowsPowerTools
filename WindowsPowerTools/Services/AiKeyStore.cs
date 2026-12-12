using System;
using System.Runtime.InteropServices;
using System.Text;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// DeepSeek API Key 的存储：仅使用 Windows DPAPI（当前用户作用域）加密。
    ///
    /// 密文以 Base64 文本保存在配置文件（WPT.Settings.Json）的 AiKeyProtected 字段中；
    /// 密文与当前 Windows 用户绑定，复制配置文件到其他账户也无法解密。
    /// DPAPI 是系统内置能力，不再依赖 NTFS 交换数据流。
    /// </summary>
    internal static class AiKeyStore
    {
        /// <summary>DPAPI 禁止弹窗（避免在无界面场景下阻塞）。</summary>
        private const int CryptProtectUiForbidden = 0x1;

        /// <summary>加密或保存失败时的内存回退值（仅本次运行有效）。</summary>
        private static string _memoryKey = string.Empty;

        /// <summary>读取 API Key；不存在或解密失败时返回空串。</summary>
        public static string Load()
        {
            try
            {
                string stored = AppSettings.AiKeyProtected;
                if (string.IsNullOrEmpty(stored))
                {
                    return _memoryKey;
                }

                byte[] raw = Convert.FromBase64String(stored);

                string? decrypted = Unprotect(raw);
                if (decrypted is not null)
                {
                    return decrypted;
                }

                // 兼容旧格式（明文 Base64）：能读出来就顺手迁移成 DPAPI 密文
                string legacy = Encoding.UTF8.GetString(raw);
                if (!string.IsNullOrWhiteSpace(legacy))
                {
                    Save(legacy);
                    return legacy;
                }

                return _memoryKey;
            }
            catch
            {
                return _memoryKey;
            }
        }

        /// <summary>
        /// 保存 API Key（空串表示清除）。返回 false 表示加密或写配置失败，
        /// 此时 Key 只在本进程内有效。
        /// </summary>
        public static bool Save(string key)
        {
            _memoryKey = key ?? string.Empty;

            try
            {
                if (_memoryKey.Length == 0)
                {
                    AppSettings.AiKeyProtected = string.Empty;
                    AppSettings.Save();
                    return true;
                }

                byte[]? cipher = Protect(_memoryKey);
                if (cipher is null)
                {
                    AppLog.Error("DPAPI 加密 AI API Key 失败");
                    return false;
                }

                AppSettings.AiKeyProtected = Convert.ToBase64String(cipher);
                AppSettings.Save();
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Error("保存 AI API Key 失败：" + ex.Message);
                return false;
            }
        }

        // ------------------------------------------------------------------
        // DPAPI（CryptProtectData / CryptUnprotectData）
        // ------------------------------------------------------------------

        private static byte[]? Protect(string plainText)
        {
            byte[] data = Encoding.UTF8.GetBytes(plainText);
            IntPtr inputPtr = Marshal.AllocHGlobal(data.Length);

            try
            {
                Marshal.Copy(data, 0, inputPtr, data.Length);
                var input = new DataBlob { cbData = data.Length, pbData = inputPtr };

                if (!CryptProtectData(
                        ref input,
                        "Windows Power Tools AI Key",
                        IntPtr.Zero,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        CryptProtectUiForbidden,
                        out DataBlob output))
                {
                    return null;
                }

                try
                {
                    var cipher = new byte[output.cbData];
                    Marshal.Copy(output.pbData, cipher, 0, output.cbData);
                    return cipher;
                }
                finally
                {
                    LocalFree(output.pbData);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(inputPtr);
            }
        }

        private static string? Unprotect(byte[] cipher)
        {
            if (cipher.Length == 0)
            {
                return null;
            }

            IntPtr inputPtr = Marshal.AllocHGlobal(cipher.Length);

            try
            {
                Marshal.Copy(cipher, 0, inputPtr, cipher.Length);
                var input = new DataBlob { cbData = cipher.Length, pbData = inputPtr };

                if (!CryptUnprotectData(
                        ref input,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        CryptProtectUiForbidden,
                        out DataBlob output))
                {
                    return null;
                }

                try
                {
                    var plain = new byte[output.cbData];
                    Marshal.Copy(output.pbData, plain, 0, output.cbData);
                    return Encoding.UTF8.GetString(plain);
                }
                finally
                {
                    LocalFree(output.pbData);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(inputPtr);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob
        {
            public int cbData;
            public IntPtr pbData;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(
            ref DataBlob dataIn,
            string? dataDescription,
            IntPtr optionalEntropy,
            IntPtr reserved,
            IntPtr promptStruct,
            int flags,
            out DataBlob dataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(
            ref DataBlob dataIn,
            IntPtr dataDescr,
            IntPtr optionalEntropy,
            IntPtr reserved,
            IntPtr promptStruct,
            int flags,
            out DataBlob dataOut);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);
    }
}
