using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 取当前前台程序中被选中的文本：模拟发送 Ctrl+C，再从剪贴板读取。
    ///
    /// 全局唤醒（快捷键 / 鼠标多击）不激活主界面，因此只能走这条系统通用路径；
    /// 某些程序（如部分游戏、受保护窗口）不支持复制时返回空串。
    /// </summary>
    internal static class SelectionCapture
    {
        private const int VkControl = 0x11;
        private const int VkC = 0x43;
        private const int VkLeftMenu = 0xA4;
        private const int VkRightMenu = 0xA5;
        private const int VkLeftWin = 0x5B;
        private const int VkRightWin = 0x5C;

        private const uint InputKeyboard = 1;
        private const uint KeyEventKeyUp = 0x0002;

        /// <summary>
        /// 读取选中文本（必须在 UI 线程调用：剪贴板 API 要求）。
        /// 读不到返回空串。
        /// </summary>
        public static async Task<string> GetSelectedTextAsync()
        {
            string original = await ReadClipboardTextAsync();

            // 先把可能还按住的 Alt / Win 抬起，否则复制会变成 Ctrl+Alt+C 之类的组合键
            SendKeyUp(VkLeftMenu);
            SendKeyUp(VkRightMenu);
            SendKeyUp(VkLeftWin);
            SendKeyUp(VkRightWin);

            SendKeyDown(VkControl);
            SendKeyDown(VkC);
            SendKeyUp(VkC);
            SendKeyUp(VkControl);

            // 目标程序写入剪贴板需要一点时间，最多等约 1 秒
            for (int i = 0; i < 14; i++)
            {
                await Task.Delay(70);

                string current = await ReadClipboardTextAsync();
                if (!string.IsNullOrEmpty(current) && current != original)
                {
                    return current.Trim();
                }
            }

            string final = await ReadClipboardTextAsync();
            return !string.IsNullOrEmpty(final) && final != original ? final.Trim() : string.Empty;
        }

        private static async Task<string> ReadClipboardTextAsync()
        {
            try
            {
                DataPackageView content = Clipboard.GetContent();
                if (content.Contains(StandardDataFormats.Text))
                {
                    return await content.GetTextAsync();
                }
            }
            catch
            {
                // 剪贴板被其他程序占用时忽略，稍后重试
            }

            return string.Empty;
        }

        private static void SendKeyDown(int virtualKey) => SendKey(virtualKey, keyUp: false);

        private static void SendKeyUp(int virtualKey) => SendKey(virtualKey, keyUp: true);

        private static void SendKey(int virtualKey, bool keyUp)
        {
            var input = new Input
            {
                type = InputKeyboard,
                data = new InputUnion
                {
                    keyboard = new KeyboardInput
                    {
                        virtualKey = (ushort)virtualKey,
                        flags = keyUp ? KeyEventKeyUp : 0,
                    },
                },
            };

            try
            {
                SendInput(1, new[] { input }, Marshal.SizeOf<Input>());
            }
            catch
            {
                // 发送失败不影响主流程（只是取不到选中文本）
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Input
        {
            public uint type;
            public InputUnion data;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)]
            public KeyboardInput keyboard;

            [FieldOffset(0)]
            public MouseInput mouse;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KeyboardInput
        {
            public ushort virtualKey;
            public ushort scanCode;
            public uint flags;
            public uint time;
            public IntPtr extraInfo;
        }

        // 联合体大小必须与系统一致，这里补上鼠标结构以保证 x86 / x64 下 INPUT 尺寸正确
        [StructLayout(LayoutKind.Sequential)]
        private struct MouseInput
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint flags;
            public uint time;
            public IntPtr extraInfo;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint inputCount, Input[] inputs, int size);
    }
}
