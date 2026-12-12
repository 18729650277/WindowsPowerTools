using System.Collections.Generic;
using System.Threading.Tasks;

namespace WindowsPowerTools.Services.Programmer
{
    /// <summary>
    /// 「程序员 · 窗口」数据查询：把枚举顶层窗口、读取窗口详情等原生调用放到后台线程，
    /// 界面只负责把结果套用到控件上，避免遍历窗口时卡住主界面。
    /// </summary>
    internal static class WindowQueryService
    {
        /// <summary>后台枚举全部顶层窗口（按 Z 序）。</summary>
        public static Task<List<WindowInfo>> EnumerateAsync() =>
            Task.Run(WindowInfoService.EnumerateWindows);

        /// <summary>后台读取单个窗口的详情（样式、矩形、父子、Z 序等）。</summary>
        public static Task<WindowDetails> GetDetailsAsync(nint handle) =>
            Task.Run(() => WindowInfoService.GetDetails(handle));
    }
}
