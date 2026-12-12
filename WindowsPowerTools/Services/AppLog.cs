using System;
using System.IO;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 统一日志：写入设置存储目录（%USERPROFILE%\AppData\WindowsPowerTools）的 app.log。
    /// 「默认」等级只记录用户操作与错误；「调试」等级额外记录全部诊断信息（设置页可切换）。
    /// </summary>
    internal static class AppLog
    {
        private static readonly object SyncRoot = new();

        /// <summary>日志文件完整路径（与设置文件放在同一目录）。</summary>
        public static string FilePath { get; } = Path.Combine(AppSettings.ConfigDirectory, "app.log");

        /// <summary>诊断信息：只在「调试」等级记录。</summary>
        public static void Debug(string message)
        {
            if (AppSettings.IsDebugLogging)
            {
                Write("DEBUG", message);
            }
        }

        /// <summary>用户操作（置顶、反捕获、快捷栏、改设置等）：任何等级都记录。</summary>
        public static void Operation(string message) => Write("INFO", message);

        /// <summary>错误：任何等级都记录。</summary>
        public static void Error(string message) => Write("ERROR", message);

        public static void Error(string message, Exception exception) => Write("ERROR", $"{message}：{exception}");

        private static void Write(string level, string message)
        {
            try
            {
                lock (SyncRoot)
                {
                    Directory.CreateDirectory(AppSettings.ConfigDirectory);
                    File.AppendAllText(
                        FilePath,
                        $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}");
                }
            }
            catch
            {
                // 日志写入失败不应影响主流程
            }
        }
    }
}
