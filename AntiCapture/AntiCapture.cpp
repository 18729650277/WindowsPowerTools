// AntiCapture.dll —— 「窗口反捕获」注入模块
//
// SetWindowDisplayAffinity 只能由窗口所属进程调用，所以宿主程序把本 DLL 注入目标进程，
// 再由本 DLL 在目标进程内统一给它的顶层窗口设置显示亲和性。
//
// 注入完成后，DLL 会创建一个消息专用窗口（class = WOTAntiCaptureHost），
// 宿主通过向该窗口发送 WM_APP + 0x51 来开 / 关反捕获：
//   wParam = 1  → WDA_EXCLUDEFROMCAPTURE（截屏 / 录屏时排除）
//   wParam = 0  → WDA_NONE（恢复正常）
// 返回值 1 表示至少有一个窗口设置成功，0 表示失败。

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX

#include <windows.h>
#include <mmsystem.h>
#include <string>

// 旧版 SDK 头文件里可能没有这两个常量
#ifndef WDA_NONE
#define WDA_NONE 0x00000000
#endif
#ifndef WDA_EXCLUDEFROMCAPTURE
#define WDA_EXCLUDEFROMCAPTURE 0x00000011
#endif

namespace
{
    constexpr wchar_t kHostClassName[] = L"WOTAntiCaptureHost";
    constexpr UINT kMessageAntiCapture = WM_APP + 0x51;

    // 最多记录的窗口数，超出后不再记录（正常程序远达不到）
    constexpr int kMaxTrackedWindows = 256;

    HINSTANCE g_instance = nullptr;
    HWND g_hostWindow = nullptr;

    HWND g_trackedWindows[kMaxTrackedWindows] = {};
    int g_trackedCount = 0;

    // 最近一次 SetWindowDisplayAffinity 失败的错误码，回传给宿主用于诊断
    DWORD g_lastError = 0;

    void Track(HWND window)
    {
        for (int i = 0; i < g_trackedCount; ++i)
        {
            if (g_trackedWindows[i] == window)
            {
                return;
            }
        }

        if (g_trackedCount < kMaxTrackedWindows)
        {
            g_trackedWindows[g_trackedCount++] = window;
        }
    }

    // 是否值得处理：本进程的可见顶层窗口（排除工具窗口与空窗口）
    bool ShouldApply(HWND window)
    {
        if (window == nullptr || window == g_hostWindow)
        {
            return false;
        }

        DWORD processId = 0;
        GetWindowThreadProcessId(window, &processId);
        if (processId != GetCurrentProcessId())
        {
            return false;
        }

        if (!IsWindowVisible(window))
        {
            return false;
        }

        if ((GetWindowLongPtrW(window, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0)
        {
            return false;
        }

        RECT bounds = {};
        if (!GetWindowRect(window, &bounds) || IsRectEmpty(&bounds))
        {
            return false;
        }

        return true;
    }

    BOOL CALLBACK EnableProc(HWND window, LPARAM context)
    {
        if (!ShouldApply(window))
        {
            return TRUE;
        }

        if (SetWindowDisplayAffinity(window, WDA_EXCLUDEFROMCAPTURE))
        {
            ++*reinterpret_cast<int*>(context);
            Track(window);
        }
        else
        {
            DWORD error = GetLastError();
            if (error != 0)
            {
                g_lastError = error;
            }
        }

        return TRUE;
    }

    // 开启 / 关闭反捕获，返回成功处理的窗口数
    int ApplyToProcess(bool enable)
    {
        if (enable)
        {
            int success = 0;
            EnumWindows(EnableProc, reinterpret_cast<LPARAM>(&success));
            return success;
        }

        int success = 0;
        for (int i = 0; i < g_trackedCount; ++i)
        {
            if (SetWindowDisplayAffinity(g_trackedWindows[i], WDA_NONE))
            {
                ++success;
            }
            else
            {
                DWORD error = GetLastError();
                if (error != 0)
                {
                    g_lastError = error;
                }
            }
        }

        g_trackedCount = 0;
        return success;
    }

    LRESULT CALLBACK HostWindowProc(HWND window, UINT message, WPARAM wParam, LPARAM lParam)
    {
        switch (message)
        {
        case kMessageAntiCapture:
        {
            g_lastError = 0;
            bool enable = wParam != 0;
            int success = ApplyToProcess(enable);

            // 1 = 成功（关闭时没有记录过窗口也算成功）；0 = 没有可处理的窗口；
            // 其他 = SetWindowDisplayAffinity 的 Win32 错误码
            if (success > 0 || (!enable && g_lastError == 0))
            {
                return 1;
            }

            return static_cast<LRESULT>(g_lastError);
        }
        case WM_DESTROY:
            PostQuitMessage(0);
            return 0;
        default:
            return DefWindowProcW(window, message, wParam, lParam);
        }
    }

    DWORD WINAPI HostThreadProc(LPVOID)
    {
        WNDCLASSEXW windowClass = {};
        windowClass.cbSize = sizeof(windowClass);
        windowClass.lpfnWndProc = HostWindowProc;
        windowClass.hInstance = g_instance;
        windowClass.lpszClassName = kHostClassName;

        // 类名全系统唯一，重复注册失败也无妨（说明已经注册过）
        RegisterClassExW(&windowClass);

        // 消息专用窗口：不可见、不参与枚举，只用来接收宿主的通知
        g_hostWindow = CreateWindowExW(
            0,
            kHostClassName,
            L"WOTAntiCaptureHost",
            0,
            0, 0, 0, 0,
            HWND_MESSAGE,
            nullptr,
            g_instance,
            nullptr);

        if (g_hostWindow == nullptr)
        {
            return 1;
        }

        MSG message = {};
        while (GetMessageW(&message, nullptr, 0, 0) > 0)
        {
            TranslateMessage(&message);
            DispatchMessageW(&message);
        }

        return 0;
    }
}

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        DisableThreadLibraryCalls(module);
        g_instance = module;

        // 窗口必须在独立线程里创建：DllMain 处于加载器锁内，不能做窗口/消息相关的重活
        HANDLE thread = CreateThread(nullptr, 0, HostThreadProc, nullptr, 0, nullptr);
        if (thread != nullptr)
        {
            CloseHandle(thread);
        }
    }

    return TRUE;
}

// 供 rundll32 在**独立进程**里播放提示音：
// 主程序开启驱动自我保护后，音频引擎无法拿到所需的进程句柄，
// 由不受保护的 rundll32 进程加载本 DLL 播放即可正常出声。
// 用法：rundll32.exe AntiCapture.dll,WptPlaySoundW "C:\...\lineAdd.wav"
extern "C" __declspec(dllexport) void CALLBACK WptPlaySoundW(
    HWND, HINSTANCE, LPWSTR commandLine, int)
{
    if (commandLine == nullptr)
    {
        return;
    }

    std::wstring path(commandLine);

    // 去掉 rundll32 传入的引号
    while (!path.empty() && (path.front() == L'"' || path.front() == L' '))
    {
        path.erase(path.begin());
    }

    while (!path.empty() && (path.back() == L'"' || path.back() == L' '))
    {
        path.pop_back();
    }

    if (path.empty())
    {
        return;
    }

    // 同步播放，函数返回前声音播完，rundll32 随后退出
    PlaySoundW(path.c_str(), nullptr, SND_FILENAME | SND_NODEFAULT);
}
