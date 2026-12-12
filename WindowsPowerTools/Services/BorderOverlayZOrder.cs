using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 边框浮层的层级管理，基于窗口「所有者（owner）」关系做系统级自动绑定。
    ///
    /// 每个边框浮层都以目标窗口为 owner，系统便自动保证「边框永远紧贴在自己窗口的正上方」，
    /// 并随目标窗口最小化 / 还原 / 关闭自动联动；不再需要每帧手动抢 z-order，
    /// 也不会出现边框飘在所有窗口最前面、盖住开始菜单等情况。
    ///
    /// 同一个目标窗口可能同时存在多圈边框（置顶边框 + 反捕获边框）。按需求
    /// 「先绘制粗细大的，后绘制小的」，这里把同一个目标的边框按粗细从大到小串成 owner 链：
    /// 目标 ← 最粗 ← … ← 最细，链尾（最细）自然显示在最上面。
    /// </summary>
    internal static class BorderOverlayZOrder
    {
        private const int GwlExStyle = -20;
        private const int GwlpHwndParent = -8;
        private const uint GwOwner = 4;
        private const int WsExTopmost = 0x00000008;

        private const uint SwpNoSize = 0x0001;
        private const uint SwpNoMove = 0x0002;
        private const uint SwpNoActivate = 0x0010;

        private static readonly nint HwndTopMost = new(-1);
        private static readonly nint HwndNotTopMost = new(-2);

        private static readonly List<Entry> Items = new();
        private static bool _dirty;

        private readonly record struct Entry(nint Hwnd, nint Target, int Thickness);

        /// <summary>登记一个浮层（重复登记只更新目标与粗细）。</summary>
        public static void Register(nint hwnd, nint target, int thickness)
        {
            int index = IndexOf(hwnd);

            if (index >= 0)
            {
                if (Items[index].Target == target && Items[index].Thickness == thickness)
                {
                    return; // 没有变化，不必重建 owner 链
                }

                Items[index] = new Entry(hwnd, target, thickness);
            }
            else
            {
                Items.Add(new Entry(hwnd, target, thickness));
            }

            _dirty = true;
            Arrange();
        }

        /// <summary>浮层销毁时注销。</summary>
        public static void Unregister(nint hwnd)
        {
            int index = IndexOf(hwnd);
            if (index < 0)
            {
                return;
            }

            Items.RemoveAt(index);
            _dirty = true;
            Arrange();
        }

        /// <summary>
        /// 让边框窗口的「顶层」状态跟随目标窗口：目标是置顶窗口时边框也置顶，否则跟随普通层级。
        /// 返回最新状态，供调用方缓存，避免每帧重复设置。
        /// </summary>
        public static bool SyncTopmost(nint hwnd, nint target, bool previous)
        {
            bool topmost = (GetWindowLongPtr(target, GwlExStyle) & WsExTopmost) != 0;
            if (topmost == previous)
            {
                return previous;
            }

            SetWindowPos(
                hwnd,
                topmost ? HwndTopMost : HwndNotTopMost,
                0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpNoActivate);

            return topmost;
        }

        /// <summary>按「粗在下、细在上」重建 owner 链。</summary>
        private static void Arrange()
        {
            if (!_dirty || Items.Count == 0)
            {
                return;
            }

            _dirty = false;

            var targets = new List<nint>();
            foreach (Entry item in Items)
            {
                if (!targets.Contains(item.Target))
                {
                    targets.Add(item.Target);
                }
            }

            foreach (nint target in targets)
            {
                var group = new List<Entry>();
                foreach (Entry item in Items)
                {
                    if (item.Target == target)
                    {
                        group.Add(item);
                    }
                }

                group.Sort((left, right) => right.Thickness.CompareTo(left.Thickness));

                // 最粗的一圈以目标窗口为 owner，其余依次以上一圈为 owner
                nint owner = target;
                foreach (Entry item in group)
                {
                    if (GetWindow(item.Hwnd, GwOwner) != owner)
                    {
                        SetWindowLongPtr(item.Hwnd, GwlpHwndParent, owner);
                    }

                    owner = item.Hwnd;
                }
            }
        }

        private static int IndexOf(nint hwnd)
        {
            for (int i = 0; i < Items.Count; i++)
            {
                if (Items[i].Hwnd == hwnd)
                {
                    return i;
                }
            }

            return -1;
        }

        private static nint GetWindowLongPtr(nint hWnd, int nIndex) =>
            IntPtr.Size == 8 ? GetWindowLongPtrW(hWnd, nIndex) : GetWindowLongW(hWnd, nIndex);

        private static nint SetWindowLongPtr(nint hWnd, int nIndex, nint value) =>
            IntPtr.Size == 8
                ? SetWindowLongPtrW(hWnd, nIndex, value)
                : SetWindowLongW(hWnd, nIndex, value.ToInt32());

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
        private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
        private static extern int GetWindowLongW(nint hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
        private static extern nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
        private static extern int SetWindowLongW(nint hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll")]
        private static extern nint GetWindow(nint hWnd, uint uCmd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint flags);
    }
}
