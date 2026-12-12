﻿﻿﻿using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using WindowsPowerTools.Pages;
using WindowsPowerTools.Services;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace WindowsPowerTools
{
    /// <summary>
    /// Provides application-specific behavior to supplement the default Application class.
    /// </summary>
    public partial class App : Application
    {
        /// <summary>主窗口实例，供页面访问（例如设置页切换主题）。</summary>
        public static MainWindow? MainWindow { get; private set; }

        /// <summary>
        /// Initializes the singleton application object.  This is the first line of authored code
        /// executed, and as such is the logical equivalent of main() or WinMain().
        /// </summary>
        public App()
        {
            InitializeComponent();

            // 安装崩溃捕获：未处理异常时写出内存转储（.dmp）
            CrashReporter.Register();

            // WinUI 在 UI 线程抛出的未处理异常走这里，一并纳入捕获
            UnhandledException += (_, e) => CrashReporter.Report(e.Exception);

            // 任何退出路径都检测并停止驱动：
            // 覆盖 Environment.Exit（强制删除助手、启动阶段提前退出）与进程正常结束；
            // 主窗口关闭另有专门处理，两者共用同一个幂等入口，不会重复停止。
            AppDomain.CurrentDomain.ProcessExit += (_, _) => StopDriverOnExit("进程退出");
            AppDomain.CurrentDomain.UnhandledException += (_, _) => StopDriverOnExit("未处理异常");
        }

        /// <summary>本进程是否主实例：只有主实例退出时才负责停止驱动。</summary>
        internal static bool IsMainInstance { get; private set; }

        /// <summary>
        /// 退出时停驱动：主实例，或本进程亲自启动过驱动（如强制删除助手）才执行，
        /// 避免误停其他仍在运行的实例正在使用的驱动。
        /// </summary>
        private static void StopDriverOnExit(string reason)
        {
            AppLog.Operation($"进程退出（{reason}）：PID {Environment.ProcessId}");

            if (IsMainInstance || DriverLoadService.StartedByThisProcess)
            {
                // 删除诱饵文件后再停止驱动
                RansomwareGuardService.Stop();
                DriverLoadService.StopIfRunningOnExit(reason);
            }
        }

        /// <summary>
        /// Invoked when the application is launched.
        /// </summary>
        /// <param name="args">Details about the launch request and process.</param>
        protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
        {
            // 看门狗模式：等待主程序退出后检测并停止驱动。
            // 必须在权限提升、单实例检测之前处理，且不创建任何界面。
            if (DriverWatchdog.TryGetTargetPid(Environment.GetCommandLineArgs(), out int watchdogTargetPid))
            {
                // 关键顺序：先拿到主程序句柄，再开启自我保护。
                // 驱动只在创建句柄时剥离权限，提前拿到的句柄之后仍可附加调试器 / 写转储。
                DriverWatchdog.OpenTargetProcess(watchdogTargetPid);

                // 看门狗也是一个常驻进程，同样需要自我保护，避免被任务管理器等结束
                DriverLoadService.EnsureSelfProtection();

                DriverWatchdog.Run(watchdogTargetPid);
                Environment.Exit(0);
                return;
            }

            // 管理员批准模式下启动时可能只拿到筛选令牌（非提升）：自动以完整管理员权限重启自身。
            // 必须放在单实例检测之前，否则旧进程占用的通知通道会让新实例误判并退出。
            PrivilegeService.Initialize();
            if (!PrivilegeService.IsElevated && !PrivilegeService.IsElevateRetry)
            {
                if (PrivilegeService.TryRelaunchElevated())
                {
                    AppLog.Operation("启动：当前为筛选令牌，已请求以完全管理员权限重启");
                    Environment.Exit(0);
                    return;
                }

                AppLog.Operation("启动：当前为筛选令牌，自动提升失败，继续以当前权限运行");
            }

            // 命令行 --exit：请求运行中的实例释放驱动、清理资源后自行退出。
            // 本进程只负责转发并等待，不创建界面。
            if (HasSwitch("--exit"))
            {
                bool exited = SingleInstance.RequestExit();
                AppLog.Operation(exited
                    ? "--exit：运行中的实例已退出"
                    : "--exit：没有运行中的实例（或等待超时）");
                Environment.Exit(0);
                return;
            }

            // 先读取持久化设置：语言必须在界面构建前确定
            AppSettings.Load();
            Localization.Current = AppSettings.Language;

            // 资源管理器「强制删除」入口：用独立 WinUI 窗口完成确认与删除，不参与单实例
            if (FileContextMenuService.TryGetForceDeleteTargets(
                    Environment.GetCommandLineArgs(), out List<string> forceDeletePaths))
            {
                // 多选时合并到同一个窗口；非协调进程直接退出
                List<string>? collected = FileContextMenuService.CollectForceDeletePaths(forceDeletePaths);
                if (collected is { Count: > 0 })
                {
                    ForceDeleteWindow.Run(collected);
                }
                else
                {
                    // 非协调进程：路径已交给协调者，直接退出
                    Environment.Exit(0);
                }

                return;
            }

            // 打开时先做阻塞式多实例检测：已有实例则切到它的界面并退出本次启动
            // （若旧实例 2 秒未响应，会被结束，这里返回 false 正常启动）
            if (SingleInstance.DetectExistingInstance())
            {
                Environment.Exit(0);
                return;
            }

            // 从这里开始就是主实例：退出时由它负责停驱动，并允许启动看门狗兜底强杀场景
            IsMainInstance = true;
            DriverWatchdog.Enabled = true;

            bool startedAtBoot = IsStartupLaunch();

            MainWindow = new MainWindow();

            if (startedAtBoot)
            {
                // 开机自启动：不显示主界面，仅保留托盘图标与全局快捷键
                AppLog.Operation("以 --startup 启动：仅在后台托盘运行");
            }
            else
            {
                MainWindow.Activate();
            }

            // 监听其他实例的唤起请求：切回本实例界面并回执；--exit 请求则正常退出
            SingleInstance.StartListening(
                MainWindow.DispatcherQueue,
                MainWindow.ShowFromOtherInstance,
                MainWindow.ExitFromOtherInstance);
        }

        /// <summary>命令行是否包含 <c>--startup</c>（由开机自启动的计划任务写入）。</summary>
        private static bool IsStartupLaunch() => HasSwitch("--startup");

        /// <summary>命令行是否包含指定开关（不区分大小写）。</summary>
        private static bool HasSwitch(string name)
        {
            foreach (string argument in Environment.GetCommandLineArgs())
            {
                if (string.Equals(argument, name, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
