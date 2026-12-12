using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 提权进程（high MIC）默认收不到资源管理器（medium MIC）的拖放消息：
    /// UIPI 会拦截 WM_DROPFILES 等消息。这里放开相关消息、注册传统文件拖放
    /// （DragAcceptFiles），并把拖入的文件路径转发给订阅者。
    /// </summary>
    internal static class WindowDropService
    {
        /// <summary>拖入文件时触发（在 UI 线程）。</summary>
        public static event Action<IReadOnlyList<string>>? FilesDropped;

        private const uint WmDropFiles = 0x0233;
        private const uint WmCopyData = 0x004A;
        private const uint WmCopyGlobalData = 0x0049;
        private const uint MsgfltAllow = 1;

        private static SubclassProc? _subclassProc;   // 保持委托存活，避免被 GC 回收
        private static nint _attachedHwnd;
        private static readonly HashSet<nint> _subclassed = new();

        /// <summary>
        /// 为主窗口挂上拖放支持。可重复调用：首次接入顶级窗口，之后每次补充
        /// 处理新建的子窗口（XAML 内容岛等，创建时间晚于窗口本身）。
        /// </summary>
        public static void Attach(nint hwnd)
        {
            if (hwnd == 0)
            {
                return;
            }

            _subclassProc ??= WindowProc;

            if (hwnd != _attachedHwnd)
            {
                _attachedHwnd = hwnd;
                SetUpWindow(hwnd);
            }

            // XAML 内容岛是子窗口，拖放真正落在子窗口上，逐个处理（含新建的子窗口）
            EnumChildWindows(hwnd, (child, _) =>
            {
                SetUpWindow(child);
                return true;
            }, 0);
        }

        /// <summary>放开消息过滤、注册传统文件拖放，并挂上消息子类化（同一个窗口只做一次）。</summary>
        private static void SetUpWindow(nint hwnd)
        {
            if (!_subclassed.Add(hwnd))
            {
                return;
            }

            AllowMessage(hwnd, WmDropFiles);
            AllowMessage(hwnd, WmCopyData);
            AllowMessage(hwnd, WmCopyGlobalData);

            DragAcceptFiles(hwnd, true);
            SetWindowSubclass(hwnd, _subclassProc!, 1, 0);
        }

        private static nint WindowProc(
            nint hwnd, uint message, nint wParam, nint lParam, nuint id, nuint data)
        {
            if (message != WmDropFiles)
            {
                return DefSubclassProc(hwnd, message, wParam, lParam);
            }

            var files = new List<string>();
            uint count = DragQueryFileW(wParam, 0xFFFFFFFF, null, 0);
            for (uint index = 0; index < count; index++)
            {
                uint length = DragQueryFileW(wParam, index, null, 0);
                if (length == 0)
                {
                    continue;
                }

                var buffer = new char[length + 1];
                if (DragQueryFileW(wParam, index, buffer, (uint)buffer.Length) > 0)
                {
                    files.Add(new string(buffer, 0, (int)length));
                }
            }

            DragFinish(wParam);

            if (files.Count > 0)
            {
                FilesDropped?.Invoke(files);
            }

            return 0;
        }

        private static void AllowMessage(nint hwnd, uint message) =>
            ChangeWindowMessageFilterEx(hwnd, message, MsgfltAllow, 0);

        private delegate bool EnumChildProc(nint hwnd, nint lParam);

        private delegate nint SubclassProc(
            nint hwnd, uint message, nint wParam, nint lParam, nuint idSubclass, nuint refData);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool ChangeWindowMessageFilterEx(
            nint hwnd, uint message, uint action, nint changeInfo);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(nint parent, EnumChildProc callback, nint lParam);

        [DllImport("shell32.dll", SetLastError = true)]
        private static extern void DragAcceptFiles(nint hwnd, bool accept);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, EntryPoint = "DragQueryFileW")]
        private static extern uint DragQueryFileW(nint hDrop, uint fileIndex, char[]? fileName, uint cch);

        [DllImport("shell32.dll")]
        private static extern void DragFinish(nint hDrop);

        [DllImport("comctl32.dll", SetLastError = true)]
        private static extern bool SetWindowSubclass(
            nint hwnd, SubclassProc callback, nuint id, nuint refData);

        [DllImport("comctl32.dll")]
        private static extern nint DefSubclassProc(nint hwnd, uint message, nint wParam, nint lParam);
    }
}
