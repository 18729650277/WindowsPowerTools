using System.Collections.Generic;
using System.Threading.Tasks;

namespace WindowsPowerTools.Services.Programmer
{
    /// <summary>
    /// 「程序员 · 进程」数据查询与操作：进程枚举、详情快照读取、结束 / 挂起 / 关键进程，
    /// 全部在后台线程执行，界面只 await 结果，避免批量操作时卡住主界面。
    /// </summary>
    internal static class ProcessQueryService
    {
        /// <summary>第一阶段：后台枚举 PID 与进程名（列表先显示出来）。</summary>
        public static Task<List<ProcessBasic>> EnumerateBasicsAsync() =>
            Task.Run(ProcessInfoService.EnumerateBasics);

        /// <summary>第二阶段：后台读取指定进程的详情快照与图标所需信息。</summary>
        public static Task<List<(uint ProcessId, ProcessSnapshot Snapshot)>> ReadSnapshotsAsync(
            IReadOnlyList<uint> processIds) =>
            Task.Run(() =>
            {
                var results = new List<(uint, ProcessSnapshot)>(processIds.Count);
                foreach (uint processId in processIds)
                {
                    results.Add((processId, ProcessInfoService.ReadSnapshot(processId)));
                }

                return results;
            });

        /// <summary>后台读取进程属性窗口所需的完整信息。</summary>
        public static Task<ProcessDetails> GetDetailsAsync(uint processId) =>
            Task.Run(() => ProcessInfoService.GetDetails(processId));

        /// <summary>后台批量结束进程，返回每个 PID 的结果。</summary>
        public static Task<List<(uint ProcessId, bool Success, int Error)>> TerminateManyAsync(
            IReadOnlyList<uint> processIds) =>
            Task.Run(() =>
            {
                var results = new List<(uint, bool, int)>(processIds.Count);
                foreach (uint processId in processIds)
                {
                    (bool success, int error) = ProcessInfoService.Terminate(processId);
                    results.Add((processId, success, error));
                }

                return results;
            });

        /// <summary>后台批量挂起 / 恢复进程，返回每个 PID 的结果。</summary>
        public static Task<List<(uint ProcessId, bool Success, int Status)>> SetSuspendedManyAsync(
            IReadOnlyList<uint> processIds, bool suspended) =>
            Task.Run(() =>
            {
                var results = new List<(uint, bool, int)>(processIds.Count);
                foreach (uint processId in processIds)
                {
                    (bool success, int status) =
                        ProcessInfoService.SetSuspended(processId, suspended);
                    results.Add((processId, success, status));
                }

                return results;
            });

        /// <summary>后台批量设置 / 取消关键进程，返回每个 PID 的结果。</summary>
        public static Task<List<(uint ProcessId, bool Success, int Status)>> SetCriticalManyAsync(
            IReadOnlyList<uint> processIds, bool critical) =>
            Task.Run(() =>
            {
                var results = new List<(uint, bool, int)>(processIds.Count);
                foreach (uint processId in processIds)
                {
                    (bool success, int status) =
                        ProcessInfoService.SetCritical(processId, critical);
                    results.Add((processId, success, status));
                }

                return results;
            });
    }
}
