using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.UI.Dispatching;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 单实例控制：打开时以阻塞方式检测是否已有实例在运行——
    /// 有则请求其显示界面，2 秒内回执即退出本次启动；超时未响应则结束旧实例后正常启动。
    /// </summary>
    internal static class SingleInstance
    {
        private const string ShowEventName = @"Local\WindowsPowerTools.SingleInstance.Show";
        private const string AckEventName = @"Local\WindowsPowerTools.SingleInstance.Ack";
        private const string ExitEventName = @"Local\WindowsPowerTools.SingleInstance.Exit";
        private const int ResponseTimeoutMilliseconds = 2000;

        private static EventWaitHandle? _showEvent;
        private static EventWaitHandle? _ackEvent;
        private static EventWaitHandle? _exitEvent;
        private static RegisteredWaitHandle? _registeredWait;
        private static RegisteredWaitHandle? _exitWait;

        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(int dwProcessId);

        /// <summary>
        /// 打开时的阻塞式检测：若已有实例在运行，则请求其显示界面并阻塞等待回执——
        /// 2 秒内收到回执返回 true（本次启动应立即退出）；超时未响应则结束旧实例并返回 false（本次正常启动）。
        /// 若没有实例，则立即建好通知通道并返回 false，保证之后任何时刻启动的实例都能检测到。
        /// 调用线程会一直阻塞，直到得出明确结论。
        /// </summary>
        public static bool DetectExistingInstance()
        {
            if (TryOpenChannel(out EventWaitHandle? show, out EventWaitHandle? ack))
            {
                using (show)
                using (ack)
                {
                    using (Process? other = FindOtherInstance())
                    {
                        if (other is not null)
                        {
                            // 授权旧实例把窗口切到前台（否则会被系统前台锁定策略拦截）
                            AllowSetForegroundWindow(other.Id);
                        }

                        ack!.Reset();
                        show!.Set();

                        if (ack.WaitOne(ResponseTimeoutMilliseconds))
                        {
                            return true;   // 旧实例已显示界面，本次启动退出
                        }
                    }

                    // 2 秒未响应：强制结束旧实例，本次正常启动
                    KillOtherInstances();
                    return false;
                }
            }

            // 本进程是首个实例：立即建好通道（早于界面创建，消除同时启动的空窗）
            CreateChannel();
            return false;
        }

        /// <summary>
        /// 开始监听其他实例的唤起请求。回调中先显示界面、再回执，且必须由 UI 线程执行——
        /// 界面被挂起时不会回执，新实例据此判定「未响应」。
        /// </summary>
        public static void StartListening(DispatcherQueue dispatcher, Action showWindow, Action exitApplication)
        {
            // 首个实例已在 DetectExistingInstance 中建好通道；接管的实例在此补齐
            _showEvent ??= new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            _ackEvent ??= new EventWaitHandle(false, EventResetMode.AutoReset, AckEventName);
            _exitEvent ??= new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName);

            _registeredWait = ThreadPool.RegisterWaitForSingleObject(
                _showEvent,
                (_, _) => dispatcher.TryEnqueue(() =>
                {
                    // 唤起异常不能抛给 XAML 调度器（会 fail-fast 成 0xc000027b）；
                    // 只有成功显示才回执，失败时让新实例按「未响应」接管。
                    bool shown = false;
                    try
                    {
                        showWindow();
                        shown = true;
                    }
                    catch (Exception ex)
                    {
                        AppLog.Error("单实例唤起失败", ex);
                    }
                    finally
                    {
                        if (shown)
                        {
                            _ackEvent?.Set();
                        }
                    }
                }),
                state: null,
                millisecondsTimeOutInterval: Timeout.Infinite,
                executeOnlyOnce: false);

            // --exit：收到退出请求后走正常退出流程（停驱动、销毁托盘与快捷键）
            _exitWait = ThreadPool.RegisterWaitForSingleObject(
                _exitEvent,
                (_, _) => dispatcher.TryEnqueue(() =>
                {
                    try
                    {
                        exitApplication();
                    }
                    catch (Exception ex)
                    {
                        AppLog.Error("单实例退出失败", ex);
                    }
                }),
                state: null,
                millisecondsTimeOutInterval: Timeout.Infinite,
                executeOnlyOnce: false);
        }

        private static void CreateChannel()
        {
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            _ackEvent = new EventWaitHandle(false, EventResetMode.AutoReset, AckEventName);
            _exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName);
        }

        /// <summary>
        /// 请求运行中的实例退出（--exit）：释放驱动、清理资源后由它自行关闭。
        /// 返回是否确认实例已退出；没有实例时返回 false。
        /// </summary>
        public static bool RequestExit()
        {
            if (!TryOpenExitEvent(out EventWaitHandle? exitEvent))
            {
                return false;
            }

            try
            {
                using (exitEvent)
                {
                    exitEvent!.Set();
                }

                // 轮询事件对象：主实例退出后句柄释放，事件对象随之销毁（最多等待 15 秒）
                for (int index = 0; index < 75; index++)
                {
                    Thread.Sleep(200);
                    if (!TryOpenExitEvent(out EventWaitHandle? probe))
                    {
                        return true;
                    }

                    probe?.Dispose();
                }

                return false;
            }
            catch (Exception exception)
            {
                AppLog.Error("请求实例退出失败", exception);
                return false;
            }
        }

        private static bool TryOpenExitEvent(out EventWaitHandle? exitEvent)
        {
            exitEvent = null;
            try
            {
                exitEvent = EventWaitHandle.OpenExisting(ExitEventName);
                return true;
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                return false;
            }
        }

        private static bool TryOpenChannel(out EventWaitHandle? show, out EventWaitHandle? ack)
        {
            show = null;
            ack = null;
            try
            {
                show = EventWaitHandle.OpenExisting(ShowEventName);
                ack = EventWaitHandle.OpenExisting(AckEventName);
                return true;
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                show?.Dispose();
                ack?.Dispose();
                show = null;
                ack = null;
                return false;
            }
        }

        /// <summary>查找同名进程中除自身以外的实例。</summary>
        private static Process? FindOtherInstance()
        {
            string name = Process.GetCurrentProcess().ProcessName;
            int currentId = Environment.ProcessId;

            foreach (Process process in Process.GetProcessesByName(name))
            {
                if (process.Id != currentId)
                {
                    return process;
                }

                process.Dispose();
            }

            return null;
        }

        /// <summary>结束所有同名进程（自身除外）。</summary>
        private static void KillOtherInstances()
        {
            string name = Process.GetCurrentProcess().ProcessName;
            int currentId = Environment.ProcessId;

            foreach (Process process in Process.GetProcessesByName(name))
            {
                try
                {
                    if (process.Id != currentId)
                    {
                        process.Kill();   // Process.Kill 内部调用 TerminateProcess
                        process.WaitForExit(3000);
                    }
                }
                catch
                {
                    // 旧实例可能刚好自行退出，忽略
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
    }
}
