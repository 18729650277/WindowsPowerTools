// Windows Power Tools 内核驱动（KMDF）
//
// 设计原则（务必保持）：
//   1. 只做设备对象 + IOCTL 通信：不挂钩子、不注册进程/线程通知、不使用动态线程；
//   2. 所有来自用户态的输入先校验长度，再取出缓冲区使用；
//   3. 未定义的 IOCTL 一律返回 STATUS_INVALID_DEVICE_REQUEST；
//   4. 驱动不自动加载，也不随系统启动；只在用户点击「加载驱动」时由 SCM 拉起。
//
// 本版本新增（均按需触发，不会自动执行）：
//   - 结束进程（ZwTerminateProcess / PsTerminateProcess / PspTerminateProcess）
//   - 冻结 / 解冻（PsFreezeProcess / PsThawProcess）
//   - 进程句柄枚举（SystemExtendedHandleInformation，只读快照）
//   - Ob 回调保护进程及其所有线程（仅放行查询有限信息权限）
//   - 文件保护微过滤器：原来独立的 WindowsPowerToolsFilter 已合并到本驱动，
//     保护用户显式加入的路径（拒绝删除 / 写入 / 重命名等），见文件末尾「文件保护」段

// fltKernel.h 内部包含 ntifs.h，微过滤器与进程管理共用同一个驱动对象
#include <fltKernel.h>
#include <wdmsec.h>
#include <ntimage.h>

// WDK 公共头文件未声明该例程，这里按官方文档签名声明（ntoskrnl 导出），
// 用于在目标进程地址空间内读写内存，避免仅在调用方进程上下文中访问。
NTKERNELAPI
NTSTATUS
NTAPI
MmCopyVirtualMemory(
    _In_ PEPROCESS FromProcess,
    _In_ PVOID FromAddress,
    _In_ PEPROCESS ToProcess,
    _Out_ PVOID ToAddress,
    _In_ SIZE_T BufferSize,
    _In_ KPROCESSOR_MODE PreviousMode,
    _Out_ PSIZE_T ReturnSize
    );

#define WPT_DEVICE_NAME     L"\\Device\\WindowsPowerTools"
#define WPT_SYMBOLIC_LINK   L"\\DosDevices\\WindowsPowerTools"

// 与用户态约定的 IOCTL 号（METHOD_BUFFERED，管理员与 SYSTEM 可访问）
#define IOCTL_WPT_PING              CTL_CODE(FILE_DEVICE_UNKNOWN, 0x800, METHOD_BUFFERED, FILE_ANY_ACCESS)
#define IOCTL_WPT_GET_VERSION       CTL_CODE(FILE_DEVICE_UNKNOWN, 0x801, METHOD_BUFFERED, FILE_ANY_ACCESS)
#define IOCTL_WPT_TERMINATE         CTL_CODE(FILE_DEVICE_UNKNOWN, 0x802, METHOD_BUFFERED, FILE_ANY_ACCESS)
#define IOCTL_WPT_SET_FROZEN        CTL_CODE(FILE_DEVICE_UNKNOWN, 0x803, METHOD_BUFFERED, FILE_ANY_ACCESS)
#define IOCTL_WPT_SET_PROTECTED     CTL_CODE(FILE_DEVICE_UNKNOWN, 0x804, METHOD_BUFFERED, FILE_ANY_ACCESS)
#define IOCTL_WPT_QUERY_HANDLES     CTL_CODE(FILE_DEVICE_UNKNOWN, 0x805, METHOD_BUFFERED, FILE_ANY_ACCESS)
#define IOCTL_WPT_CLOSE_HANDLE      CTL_CODE(FILE_DEVICE_UNKNOWN, 0x806, METHOD_BUFFERED, FILE_ANY_ACCESS)
#define IOCTL_WPT_FORCE_DELETE_FILE CTL_CODE(FILE_DEVICE_UNKNOWN, 0x807, METHOD_BUFFERED, FILE_ANY_ACCESS)
// 解除文件占用：关闭所有指向指定文件的用户态句柄，不删除文件
#define IOCTL_WPT_UNLOCK_FILE       CTL_CODE(FILE_DEVICE_UNKNOWN, 0x81B, METHOD_BUFFERED, FILE_ANY_ACCESS)
#define IOCTL_WPT_INSPECT_PATH      CTL_CODE(FILE_DEVICE_UNKNOWN, 0x808, METHOD_BUFFERED, FILE_ANY_ACCESS)
// 文件保护（原微过滤器 IOCTL 改为 0x810 起，避开已有编号）
#define IOCTL_WPT_FILE_ADD_PATH     CTL_CODE(FILE_DEVICE_UNKNOWN, 0x810, METHOD_BUFFERED, FILE_ANY_ACCESS)
#define IOCTL_WPT_FILE_REMOVE_PATH  CTL_CODE(FILE_DEVICE_UNKNOWN, 0x811, METHOD_BUFFERED, FILE_ANY_ACCESS)
#define IOCTL_WPT_FILE_CLEAR_PATHS  CTL_CODE(FILE_DEVICE_UNKNOWN, 0x812, METHOD_BUFFERED, FILE_ANY_ACCESS)
#define IOCTL_WPT_FILE_QUERY_COUNT  CTL_CODE(FILE_DEVICE_UNKNOWN, 0x813, METHOD_BUFFERED, FILE_ANY_ACCESS)
// 内核文件转移（Ctrl 强化的复制 / 剪贴）：复制文件、建目录、删空目录
#define IOCTL_WPT_FILE_COPY         CTL_CODE(FILE_DEVICE_UNKNOWN, 0x814, METHOD_BUFFERED, FILE_ANY_ACCESS)
#define IOCTL_WPT_FILE_CREATE_DIR   CTL_CODE(FILE_DEVICE_UNKNOWN, 0x815, METHOD_BUFFERED, FILE_ANY_ACCESS)
#define IOCTL_WPT_FILE_DELETE_DIR   CTL_CODE(FILE_DEVICE_UNKNOWN, 0x816, METHOD_BUFFERED, FILE_ANY_ACCESS)
#define IOCTL_WPT_FILE_CREATE_FILE  CTL_CODE(FILE_DEVICE_UNKNOWN, 0x818, METHOD_BUFFERED, FILE_ANY_ACCESS)
// 查询进程是否在保护列表中（结束进程前由 R3 判断是否需要取消保护）
#define IOCTL_WPT_QUERY_PROTECTED   CTL_CODE(FILE_DEVICE_UNKNOWN, 0x819, METHOD_BUFFERED, FILE_ANY_ACCESS)
// 枚举所有受保护进程的 PID（进程页信息按钮 / 批量结束前查询）
#define IOCTL_WPT_QUERY_PROTECTED_LIST CTL_CODE(FILE_DEVICE_UNKNOWN, 0x81A, METHOD_BUFFERED, FILE_ANY_ACCESS)
// 诊断：查询微过滤器注册状态（即便注册失败也能返回原因）
#define IOCTL_WPT_FILTER_STATUS     CTL_CODE(FILE_DEVICE_UNKNOWN, 0x817, METHOD_BUFFERED, FILE_ANY_ACCESS)
// 设置窗口 Z 序层级（ZBID）：R3 的 SetWindowBand 对任意窗口恒被拒绝，只能由驱动直调 win32kfull 内部函数
#define IOCTL_WPT_SET_WINDOW_BAND   CTL_CODE(FILE_DEVICE_UNKNOWN, 0x81C, METHOD_BUFFERED, FILE_ANY_ACCESS)
// 内存浏览：安全读取 / 安全写入任意虚拟地址（不可读的字节填 0，不访问非法内存）
#define IOCTL_WPT_READ_MEMORY       CTL_CODE(FILE_DEVICE_UNKNOWN, 0x81D, METHOD_BUFFERED, FILE_ANY_ACCESS)
#define IOCTL_WPT_WRITE_MEMORY      CTL_CODE(FILE_DEVICE_UNKNOWN, 0x81E, METHOD_BUFFERED, FILE_ANY_ACCESS)
// 线程：枚举 / 内核结束 / 保护（普通结束由用户态 OpenThread + TerminateThread 完成）
#define IOCTL_WPT_ENUM_THREADS      CTL_CODE(FILE_DEVICE_UNKNOWN, 0x81F, METHOD_BUFFERED, FILE_ANY_ACCESS)
#define IOCTL_WPT_TERMINATE_THREAD  CTL_CODE(FILE_DEVICE_UNKNOWN, 0x820, METHOD_BUFFERED, FILE_ANY_ACCESS)
#define IOCTL_WPT_PROTECT_THREAD    CTL_CODE(FILE_DEVICE_UNKNOWN, 0x821, METHOD_BUFFERED, FILE_ANY_ACCESS)
// 勒索病毒防护：开启 / 登记诱饵文件 / 清空诱饵 / 读取告警 / 释放进程
#define IOCTL_WPT_RW_SET_ENABLED    CTL_CODE(FILE_DEVICE_UNKNOWN, 0x822, METHOD_BUFFERED, FILE_ANY_ACCESS)
#define IOCTL_WPT_RW_ADD_BAIT       CTL_CODE(FILE_DEVICE_UNKNOWN, 0x823, METHOD_BUFFERED, FILE_ANY_ACCESS)
#define IOCTL_WPT_RW_CLEAR_BAITS    CTL_CODE(FILE_DEVICE_UNKNOWN, 0x824, METHOD_BUFFERED, FILE_ANY_ACCESS)
#define IOCTL_WPT_RW_POLL           CTL_CODE(FILE_DEVICE_UNKNOWN, 0x825, METHOD_BUFFERED, FILE_ANY_ACCESS)
#define IOCTL_WPT_RW_RELEASE        CTL_CODE(FILE_DEVICE_UNKNOWN, 0x826, METHOD_BUFFERED, FILE_ANY_ACCESS)
#define IOCTL_WPT_SCAN_MEMORY       CTL_CODE(FILE_DEVICE_UNKNOWN, 0x827, METHOD_BUFFERED, FILE_ANY_ACCESS)
// 文件保护「内核霸占」：驱动以受限共享模式常驻持有句柄 / 释放
#define IOCTL_WPT_FILE_OCCUPY       CTL_CODE(FILE_DEVICE_UNKNOWN, 0x828, METHOD_BUFFERED, FILE_ANY_ACCESS)
#define IOCTL_WPT_FILE_RELEASE      CTL_CODE(FILE_DEVICE_UNKNOWN, 0x829, METHOD_BUFFERED, FILE_ANY_ACCESS)

// 驱动版本：高 16 位主版本，低 16 位次版本（2.0）
#define WPT_DRIVER_VERSION          0x00020000UL

// 结束进程的方式（与用户态 ProcessKillMethod 保持一致）
#define WPT_KILL_ZW                 0
#define WPT_KILL_PS                 1
#define WPT_KILL_PSP                2

// 句柄查询方向
#define WPT_HANDLE_HELD_BY_PROCESS  0   // 该进程持有的句柄
#define WPT_HANDLE_HELD_ON_PROCESS  1   // 指向该进程的句柄

#define WPT_PROCESS_NAME_CHARS      16
#define WPT_TYPE_NAME_CHARS         32
#define WPT_OBJECT_TEXT_CHARS       260
#define WPT_HANDLE_SCAN_LIMIT       (64UL * 1024 * 1024)
#define WPT_POOL_TAG                'TpWP'

// Ob 回调注册高度
#define WPT_OB_ALTITUDE             L"329900"

// 进程访问权限（内核头文件不带这些常量，按文档值定义）
#define WPT_PROCESS_TERMINATE       0x0001UL
#define WPT_PROCESS_QUERY_LIMITED_INFORMATION 0x1000UL

// 受保护进程被打开（创建 / 复制句柄）时只放行查询权限，
// 其余权限（结束、挂起、写内存、创建线程、复制句柄等）全部剥离
#define WPT_PROTECT_ALLOWED_ACCESS  WPT_PROCESS_QUERY_LIMITED_INFORMATION
// 受保护进程的线程同样处理：只放行查询权限（查询线程基本信息需要 THREAD_QUERY_INFORMATION），
// 结束、挂起/恢复、取/设上下文、设置令牌、冒充等权限全部剥离
#define WPT_THREAD_QUERY_LIMITED_INFORMATION 0x0800UL
#define WPT_THREAD_PROTECT_ALLOWED_ACCESS    (WPT_THREAD_QUERY_LIMITED_INFORMATION | 0x0040UL)

#pragma warning(push)
#pragma warning(disable: 4201)  // 结构体联合（LDR 数据结构与系统布局一致）

// 驱动对象 -> DriverSection 指向的模块表项（与系统 _LDR_DATA_TABLE_ENTRY 布局一致）
typedef struct _WPT_LDR_DATA
{
    LIST_ENTRY InLoadOrderLinks;
    LIST_ENTRY InMemoryOrderLinks;
    LIST_ENTRY InInitializationOrderLinks;
    PVOID DllBase;
    PVOID EntryPoint;
    ULONG32 SizeOfImage;
    UINT8 Padding0[0x4];
    UNICODE_STRING FullDllName;
    UNICODE_STRING BaseDllName;
    ULONG32 Flags;
} WPT_LDR_DATA, *PWPT_LDR_DATA;

#pragma warning(pop)

// ------------------------------------------------------------------
// 线程相关：WDK 头文件未声明的导出函数与系统信息结构
// ------------------------------------------------------------------

// 以下例程均由 ntoskrnl 导出，但当前 WDK 头文件没有声明，按文档原型手工声明
NTSYSAPI NTSTATUS NTAPI ZwOpenThread(
    _Out_ PHANDLE ThreadHandle,
    _In_ ACCESS_MASK DesiredAccess,
    _In_ POBJECT_ATTRIBUTES ObjectAttributes,
    _In_opt_ PCLIENT_ID ClientId);

NTSYSAPI NTSTATUS NTAPI ZwQueryInformationThread(
    _In_ HANDLE ThreadHandle,
    _In_ THREADINFOCLASS ThreadInformationClass,
    _Out_writes_bytes_opt_(ThreadInformationLength) PVOID ThreadInformation,
    _In_ ULONG ThreadInformationLength,
    _Out_opt_ PULONG ReturnLength);

// WOW64 进程检测：返回非 NULL 表示 32 位进程
NTKERNELAPI PVOID NTAPI PsGetProcessWow64Process(_In_ PEPROCESS Process);

// ZwQuerySystemInformation(SystemProcessInformation) 的线程信息条目（与 winternl.h 布局一致）
typedef struct _WPT_SYSTEM_THREAD_INFORMATION
{
    LARGE_INTEGER KernelTime;
    LARGE_INTEGER UserTime;
    LARGE_INTEGER CreateTime;
    ULONG WaitTime;
    ULONG Padding0;
    PVOID StartAddress;
    CLIENT_ID ClientId;
    KPRIORITY Priority;
    LONG BasePriority;
    ULONG ContextSwitches;
    ULONG ThreadState;
    ULONG WaitReason;
    ULONG Padding1;
} WPT_SYSTEM_THREAD_INFORMATION, *PWPT_SYSTEM_THREAD_INFORMATION;

C_ASSERT(sizeof(WPT_SYSTEM_THREAD_INFORMATION) == 80);

// SystemProcessInformation 的条目：只用于按 PID 找到线程数组，字段顺序必须与系统一致
typedef struct _WPT_SYSTEM_PROCESS_INFORMATION
{
    ULONG NextEntryOffset;
    ULONG NumberOfThreads;
    LARGE_INTEGER WorkingSetPrivateSize;
    ULONG HardFaultCount;
    ULONG NumberOfThreadsHighWatermark;
    ULONGLONG CycleTime;
    LARGE_INTEGER CreateTime;
    LARGE_INTEGER UserTime;
    LARGE_INTEGER KernelTime;
    UNICODE_STRING ImageName;
    KPRIORITY BasePriority;
    ULONG Padding0;
    HANDLE UniqueProcessId;
    HANDLE InheritedFromUniqueProcessId;
    ULONG HandleCount;
    ULONG SessionId;
    ULONG_PTR UniqueProcessKey;
    SIZE_T PeakVirtualSize;
    SIZE_T VirtualSize;
    ULONG PageFaultCount;
    ULONG Padding1;
    SIZE_T PeakWorkingSetSize;
    SIZE_T WorkingSetSize;
    SIZE_T QuotaPeakPagedPoolUsage;
    SIZE_T QuotaPagedPoolUsage;
    SIZE_T QuotaPeakNonPagedPoolUsage;
    SIZE_T QuotaNonPagedPoolUsage;
    SIZE_T PagefileUsage;
    SIZE_T PeakPagefileUsage;
    SIZE_T PrivatePageCount;
    LARGE_INTEGER ReadOperationCount;
    LARGE_INTEGER WriteOperationCount;
    LARGE_INTEGER OtherOperationCount;
    LARGE_INTEGER ReadTransferCount;
    LARGE_INTEGER WriteTransferCount;
    LARGE_INTEGER OtherTransferCount;
    WPT_SYSTEM_THREAD_INFORMATION Threads[1];
} WPT_SYSTEM_PROCESS_INFORMATION, *PWPT_SYSTEM_PROCESS_INFORMATION;

C_ASSERT(FIELD_OFFSET(WPT_SYSTEM_PROCESS_INFORMATION, Threads) == 256);

// 线程基本信息：ZwQueryInformationThread(ThreadBasicInformation) 的输出结构
typedef struct _WPT_THREAD_BASIC_INFORMATION
{
    NTSTATUS ExitStatus;
    PVOID TebBaseAddress;
    CLIENT_ID ClientId;
    KAFFINITY AffinityMask;
    KPRIORITY Priority;
    KPRIORITY BasePriority;
} WPT_THREAD_BASIC_INFORMATION, *PWPT_THREAD_BASIC_INFORMATION;

// 线程句柄访问权限（WDK 未定义这些线程专用常量时按文档值使用）
#define WPT_THREAD_TERMINATE             0x0001UL
#define WPT_THREAD_QUERY_INFORMATION     0x0040UL

// SystemProcessInformation 信息类
#define WPT_SYSTEM_PROCESS_INFORMATION_CLASS 5UL

// IOCTL 统一返回结构：IOCTL 本身执行成功，具体结果放在 Status 中
typedef struct _WPT_RESULT
{
    NTSTATUS Status;
} WPT_RESULT, *PWPT_RESULT;

// IOCTL_WPT_PING 的输入/输出结构：把 Value 做一次可逆变换后返回，用于验证通信是否打通
typedef struct _WPT_PING
{
    ULONG Value;
} WPT_PING, *PWPT_PING;

typedef struct _WPT_TERMINATE_REQUEST
{
    ULONG ProcessId;
    ULONG Method;
} WPT_TERMINATE_REQUEST, *PWPT_TERMINATE_REQUEST;

typedef struct _WPT_FREEZE_REQUEST
{
    ULONG ProcessId;
    ULONG Freeze;       // 1 = 冻结，0 = 解冻
} WPT_FREEZE_REQUEST, *PWPT_FREEZE_REQUEST;

typedef struct _WPT_PROTECT_REQUEST
{
    ULONG ProcessId;
    ULONG Protect;      // 1 = 保护，0 = 取消保护
} WPT_PROTECT_REQUEST, *PWPT_PROTECT_REQUEST;

// 设置窗口 Z 序层级：Window 为 HWND，Band 为 ZBID 数值（0 ~ 18）
typedef struct _WPT_WINDOW_BAND_REQUEST
{
    ULONG_PTR Window;
    ULONG Band;
    ULONG Reserved;
} WPT_WINDOW_BAND_REQUEST, *PWPT_WINDOW_BAND_REQUEST;

// tagWND 中 band 的访问路径（与本机 win32kfull 的 NtUserGetWindowBand 一致）：
//   band = *(DWORD*)(*(PVOID*)(tagWND + 0x28) + 0xEC)
#define WPT_WND_CONTAINER_OFFSET    0x28
#define WPT_WND_BAND_OFFSET         0xEC

// 设置窗口 Z 序的结果：Stage 标明失败环节（0 失败环节未知 / 成功时也为 0）
//   1 未找到 win32kfull，2 未找到 ValidateHwnd 导入槽，3 导入槽越界，
//   4 ValidateHwnd 指针不在内核地址空间，5 HWND 校验失败，
//   6 band 容器指针非法，7 band 字段当前值超出范围（为避免误写而拒绝），8 写入后读回不一致
// Detail 为诊断细节：命中的模块内偏移或解析出的指针值
typedef struct _WPT_WINDOW_BAND_RESPONSE
{
    NTSTATUS Status;
    ULONG Stage;
    ULONG_PTR Detail;
} WPT_WINDOW_BAND_RESPONSE, *PWPT_WINDOW_BAND_RESPONSE;

C_ASSERT(sizeof(WPT_WINDOW_BAND_RESPONSE) == 16);

// 内存读写请求：Address 为虚拟地址，Length 为字节数（上限见 WPT_MEMORY_MAX_LENGTH），
// ProcessId 为目标进程（0 表示当前进程，即调用方）
typedef struct _WPT_MEMORY_REQUEST
{
    ULONG_PTR Address;
    ULONG Length;
    ULONG ProcessId;
} WPT_MEMORY_REQUEST, *PWPT_MEMORY_REQUEST;

C_ASSERT(sizeof(WPT_MEMORY_REQUEST) == 16);

// 单次请求允许的最大字节数（与用户态一致）
#define WPT_MEMORY_MAX_LENGTH       0x10000UL

// 读取结果：16 字节头部之后紧跟 Requested 个字节；不可读的位置保持 0
typedef struct _WPT_MEMORY_READ_RESPONSE
{
    NTSTATUS Status;
    ULONG Read;         // 实际成功读取的字节数
    ULONG Requested;    // 请求读取的字节数
    ULONG Reserved;
} WPT_MEMORY_READ_RESPONSE, *PWPT_MEMORY_READ_RESPONSE;

C_ASSERT(sizeof(WPT_MEMORY_READ_RESPONSE) == 16);

// 写入结果：Written 为成功写入的字节数（失败时通常为 0）
typedef struct _WPT_MEMORY_WRITE_RESPONSE
{
    NTSTATUS Status;
    ULONG Written;
} WPT_MEMORY_WRITE_RESPONSE, *PWPT_MEMORY_WRITE_RESPONSE;

C_ASSERT(sizeof(WPT_MEMORY_WRITE_RESPONSE) == 8);

// ------------------------------------------------------------------
// 内存扫描（在目标进程内搜索字节模式，支持 ?? 通配）
// ------------------------------------------------------------------

// 单次扫描请求。Pattern 与 Wildcard 位图紧跟在结构体之后：
//   Pattern[PatternLength] + Wildcard[(PatternLength + 7) / 8]
// Wildcard 每个 bit 对应一个字节，1 表示该字节为通配（??）。
typedef struct _WPT_SCAN_REQUEST
{
    ULONG_PTR Address;
    ULONG Length;           // 本次扫描长度，<= WPT_SCAN_MAX_LENGTH
    ULONG ProcessId;        // 0 表示当前进程（发起 IOCTL 的进程）
    ULONG PatternLength;    // 1..WPT_SCAN_MAX_PATTERN
    ULONG MaxHits;          // 期望返回的命中数上限
} WPT_SCAN_REQUEST, *PWPT_SCAN_REQUEST;

C_ASSERT(sizeof(WPT_SCAN_REQUEST) == 24);

#define WPT_SCAN_MAX_LENGTH         0x00400000UL   // 4 MB / 次（用户态分批，避免内核长时间占用）
#define WPT_SCAN_MAX_PATTERN        4096UL
#define WPT_SCAN_MAX_HITS           512UL
#define WPT_SCAN_CHUNK              0x10000UL      // 64 KB 读取块

// 扫描结果：16 字节头部之后紧跟 HitCount 个 ULONG_PTR 命中地址
typedef struct _WPT_SCAN_RESPONSE
{
    NTSTATUS Status;
    ULONG Scanned;          // 实际扫描的字节数
    ULONG HitCount;         // 写入的命中数
    ULONG Truncated;        // 1 = 命中数超过 MaxHits，已截断
} WPT_SCAN_RESPONSE, *PWPT_SCAN_RESPONSE;

C_ASSERT(sizeof(WPT_SCAN_RESPONSE) == 16);

// ------------------------------------------------------------------
// 线程相关结构（与用户态 DriverClient 一一对应）
// ------------------------------------------------------------------

typedef struct _WPT_THREAD_REQUEST
{
    ULONG ProcessId;
    ULONG Reserved;
} WPT_THREAD_REQUEST, *PWPT_THREAD_REQUEST;

C_ASSERT(sizeof(WPT_THREAD_REQUEST) == 8);

// 单个线程的信息
typedef struct _WPT_THREAD_ENTRY
{
    ULONG ThreadId;
    ULONG State;            // KTHREAD_STATE：0 已初始化 1 就绪 2 运行 3 待命
                            //               4 已终止 5 等待 6 转换 7 延迟就绪 8 门等待
    ULONG WaitReason;       // KWAIT_REASON（仅 State == 5 时有意义）
    ULONG Protected;        // 1 = 已被本驱动保护（含所属进程受保护）
    LONG Priority;          // 当前优先级
    LONG BasePriority;      // 基础优先级
    ULONG Reserved0;
    ULONG Reserved1;
    ULONG_PTR StartAddress; // 线程启动地址（SystemProcessInformation 中的 StartAddress）
    ULONG_PTR AffinityMask; // 亲和性掩码（查询失败为 0）
    ULONG_PTR TebBaseAddress;   // 用户态 TEB 地址（查询失败为 0）
    ULONG_PTR MemoryStart;  // 所属进程用户地址空间起始地址
    ULONG_PTR MemoryEnd;    // 所属进程用户地址空间结束地址
} WPT_THREAD_ENTRY, *PWPT_THREAD_ENTRY;

C_ASSERT(sizeof(WPT_THREAD_ENTRY) == 72);

// 线程列表：16 字节头部之后紧跟 Returned 个 WPT_THREAD_ENTRY
typedef struct _WPT_THREAD_LIST_RESPONSE
{
    NTSTATUS Status;
    ULONG Total;        // 该进程的线程总数（可能大于 Returned）
    ULONG Returned;     // 本次实际写入的条数
    ULONG Reserved;
} WPT_THREAD_LIST_RESPONSE, *PWPT_THREAD_LIST_RESPONSE;

C_ASSERT(sizeof(WPT_THREAD_LIST_RESPONSE) == 16);

// 内核方式结束线程：ProcessId 用于校验线程归属，防止误结束
typedef struct _WPT_THREAD_TERMINATE_REQUEST
{
    ULONG ProcessId;
    ULONG ThreadId;
} WPT_THREAD_TERMINATE_REQUEST, *PWPT_THREAD_TERMINATE_REQUEST;

C_ASSERT(sizeof(WPT_THREAD_TERMINATE_REQUEST) == 8);

// 内核结束的第一步结果：WasProtected 为 1 表示原先受保护、已临时解除，
// 用户态结束失败时可用「保护线程」恢复
typedef struct _WPT_THREAD_TERMINATE_RESPONSE
{
    NTSTATUS Status;
    ULONG WasProtected;
} WPT_THREAD_TERMINATE_RESPONSE, *PWPT_THREAD_TERMINATE_RESPONSE;

C_ASSERT(sizeof(WPT_THREAD_TERMINATE_RESPONSE) == 8);

// 线程保护：Protect 为 1 保护、0 取消
typedef struct _WPT_THREAD_PROTECT_REQUEST
{
    ULONG ProcessId;
    ULONG ThreadId;
    ULONG Protect;
    ULONG Reserved;
} WPT_THREAD_PROTECT_REQUEST, *PWPT_THREAD_PROTECT_REQUEST;

C_ASSERT(sizeof(WPT_THREAD_PROTECT_REQUEST) == 16);

// 查询进程保护状态：Protected 为 1 表示在保护列表中
typedef struct _WPT_QUERY_PROTECTED_RESPONSE
{
    NTSTATUS Status;
    ULONG Protected;
} WPT_QUERY_PROTECTED_RESPONSE, *PWPT_QUERY_PROTECTED_RESPONSE;

// 保护进程列表：头部之后紧跟 Returned 个 ULONG PID
typedef struct _WPT_PROTECTED_LIST_RESPONSE
{
    NTSTATUS Status;
    ULONG Total;        // 保护列表中的进程总数
    ULONG Returned;     // 本次实际写入的 PID 数量
} WPT_PROTECTED_LIST_RESPONSE, *PWPT_PROTECTED_LIST_RESPONSE;

typedef struct _WPT_HANDLE_REQUEST
{
    ULONG ProcessId;
    ULONG Direction;
} WPT_HANDLE_REQUEST, *PWPT_HANDLE_REQUEST;

// 废除（关闭）指定进程内的一个句柄
typedef struct _WPT_CLOSE_HANDLE_REQUEST
{
    ULONG ProcessId;        // 句柄所属进程
    ULONG Reserved;
    ULONG_PTR HandleValue;  // 被关闭的句柄值
} WPT_CLOSE_HANDLE_REQUEST, *PWPT_CLOSE_HANDLE_REQUEST;

// 强制删除文件：输入为 NT 路径（\Device\HarddiskVolumeX\...）
typedef struct _WPT_FORCE_DELETE_REQUEST
{
    ULONG PathChars;        // 路径字符数（不含结尾 NUL）
    ULONG Reserved;
    WCHAR Path[1];
} WPT_FORCE_DELETE_REQUEST, *PWPT_FORCE_DELETE_REQUEST;

typedef struct _WPT_FORCE_DELETE_RESPONSE
{
    NTSTATUS Status;        // 删除结果（绕过 Minifilter 直接下发文件系统）
    ULONG ClosedHandles;    // 已关闭的占用句柄数
    ULONG Stage;            // 失败阶段：1 路径解析，2 取卷设备，3 绕过筛选器打开，4 普通打开，5 取文件对象，6 删除请求，7 受保护拒绝
    ULONG OpenMode;         // 打开方式：1 绕过 Minifilter（设备提示），2 普通内核打开
} WPT_FORCE_DELETE_RESPONSE, *PWPT_FORCE_DELETE_RESPONSE;

C_ASSERT(sizeof(WPT_FORCE_DELETE_RESPONSE) == 16);

// 解除文件占用：Total 为匹配到的句柄总数，Skipped 为系统进程句柄（不关闭）
typedef struct _WPT_UNLOCK_FILE_RESPONSE
{
    NTSTATUS Status;
    ULONG TotalHandles;
    ULONG ClosedHandles;
    ULONG SkippedHandles;
} WPT_UNLOCK_FILE_RESPONSE, *PWPT_UNLOCK_FILE_RESPONSE;

C_ASSERT(sizeof(WPT_UNLOCK_FILE_RESPONSE) == 16);

// 诊断用：只解析路径并尝试以 DELETE 权限打开，随后立即关闭句柄，不发送任何删除请求
typedef struct _WPT_INSPECT_RESPONSE
{
    NTSTATUS SplitStatus;    // 路径拆分结果（0 表示拆分成功）
    NTSTATUS VolumeStatus;   // IoGetDeviceObjectPointer 的结果
    NTSTATUS OpenStatus;     // 以 DELETE 权限打开的结果
    ULONG PathChars;         // 驱动收到的字符数
    ULONG FirstChar;         // 路径第一个字符（用于确认是否是 NT 路径）
    ULONG SplitIndex;        // 卷名与相对路径的拆分位置
    ULONG OpenMode;          // 0 未打开，1 设备提示打开（绕过 Minifilter），2 普通内核打开
    WCHAR VolumeName[64];    // 拆分出的卷设备名
    WCHAR RelativePath[160]; // 拆分出的卷内相对路径
} WPT_INSPECT_RESPONSE, *PWPT_INSPECT_RESPONSE;

C_ASSERT(sizeof(WPT_INSPECT_RESPONSE) == 476);

// 句柄列表中的一行：用户态按固定长度解析（不要改动顺序）
typedef struct _WPT_HANDLE_ENTRY
{
    ULONG ProcessId;        // 方向 0：对象进程 PID（非进程对象为 0）；方向 1：持有者 PID
    ULONG GrantedAccess;    // 句柄权限
    ULONG OwnerProcessId;   // 句柄所属进程（废除时使用）
    ULONG Reserved;
    ULONG_PTR HandleValue;  // 句柄值（废除时使用）
    WCHAR ProcessName[WPT_PROCESS_NAME_CHARS];
    WCHAR TypeName[WPT_TYPE_NAME_CHARS];
    WCHAR ObjectText[WPT_OBJECT_TEXT_CHARS];    // 「对象」列显示文本：进程为 "PID, 名称"，文件为路径
} WPT_HANDLE_ENTRY, *PWPT_HANDLE_ENTRY;

typedef struct _WPT_HANDLE_RESPONSE
{
    NTSTATUS Status;
    ULONG Total;            // 匹配到的句柄总数（可能大于 Returned）
    ULONG Returned;         // 实际写入的条数
    ULONG Reserved;         // 显式占位：保证 Entries 从 16 字节开始（与用户态一致）
    WPT_HANDLE_ENTRY Entries[1];
} WPT_HANDLE_RESPONSE, *PWPT_HANDLE_RESPONSE;

// 与用户态 DriverClient 的固定约定：任何一方改动布局都会在编译期报错
C_ASSERT(sizeof(WPT_HANDLE_ENTRY) == 640);
C_ASSERT(FIELD_OFFSET(WPT_HANDLE_RESPONSE, Entries) == 16);
C_ASSERT(sizeof(WPT_CLOSE_HANDLE_REQUEST) == 16);

// SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX（SystemExtendedHandleInformation = 64）
typedef struct _WPT_SYSTEM_HANDLE_ENTRY
{
    PVOID Object;
    ULONG_PTR UniqueProcessId;
    ULONG_PTR HandleValue;
    ULONG GrantedAccess;
    USHORT CreatorBackTraceIndex;
    USHORT ObjectTypeIndex;
    ULONG HandleAttributes;
    ULONG Reserved;
} WPT_SYSTEM_HANDLE_ENTRY, *PWPT_SYSTEM_HANDLE_ENTRY;

// 部分 WDK 头文件不声明这些例程，这里显式声明（与系统原型一致）
NTKERNELAPI PCHAR NTAPI PsGetProcessImageFileName(
    _In_ PEPROCESS Process);

NTSYSAPI NTSTATUS NTAPI ZwQuerySystemInformation(
    _In_ ULONG SystemInformationClass,
    _Inout_ PVOID SystemInformation,
    _In_ ULONG SystemInformationLength,
    _Out_opt_ PULONG ReturnLength);

// 部分 WDK 头文件不声明该例程；用于安全关闭其他进程中的句柄
NTSYSAPI NTSTATUS NTAPI ZwDuplicateObject(
    _In_ HANDLE SourceProcessHandle,
    _In_ HANDLE SourceHandle,
    _In_opt_ HANDLE TargetProcessHandle,
    _Out_opt_ PHANDLE TargetHandle,
    _In_ ACCESS_MASK DesiredAccess,
    _In_ ULONG HandleAttributes,
    _In_ ULONG Options);

// 常见对象类型（由 ntoskrnl 导出），用于判断句柄类型；不解析版本相关的类型表
extern POBJECT_TYPE* IoFileObjectType;
extern POBJECT_TYPE* ExEventObjectType;
extern POBJECT_TYPE* ExSemaphoreObjectType;
extern POBJECT_TYPE* MmSectionObjectType;
extern POBJECT_TYPE* SeTokenObjectType;
extern POBJECT_TYPE* CmKeyObjectType;
extern POBJECT_TYPE* IoCompletionObjectType;

DRIVER_INITIALIZE DriverEntry;
DRIVER_UNLOAD WptDriverUnload;
DRIVER_DISPATCH WptDispatchCreateClose;
DRIVER_DISPATCH WptDispatchDeviceControl;

// 受保护进程列表节点：动态分配，不限制数量
typedef struct _WPT_PROTECTED_PID
{
    LIST_ENTRY Link;
    ULONG ProcessId;
} WPT_PROTECTED_PID, *PWPT_PROTECTED_PID;

// 受保护线程列表节点：按进程 + 线程号记录，随保护 / 取消保护动态增删
typedef struct _WPT_PROTECTED_TID
{
    LIST_ENTRY Link;
    ULONG ProcessId;
    ULONG ThreadId;
} WPT_PROTECTED_TID, *PWPT_PROTECTED_TID;

static KSPIN_LOCK g_ProtectLock;
static LIST_ENTRY g_ProtectedList;
static ULONG g_ProtectedCount;
static LIST_ENTRY g_ProtectedThreadList;
static ULONG g_ProtectedThreadCount;
static PVOID g_ObRegistration;

static PDEVICE_OBJECT g_DeviceObject;
static KMUTEX g_IoLock;      // 顺序处理 IOCTL，等价于原来的顺序队列

// ------------------------------------------------------------------
// 字符串与保护列表
// ------------------------------------------------------------------

static VOID WptCopyWide(
    _Out_writes_(MaxChars) PWCHAR Destination,
    _In_ ULONG MaxChars,
    _In_opt_ PCWSTR Source)
{
    ULONG index = 0;

    if (Destination == NULL || MaxChars == 0)
    {
        return;
    }

    Destination[0] = UNICODE_NULL;
    if (Source == NULL)
    {
        return;
    }

    while (index + 1 < MaxChars && Source[index] != UNICODE_NULL)
    {
        Destination[index] = Source[index];
        index++;
    }

    Destination[index] = UNICODE_NULL;
}

// PsGetProcessImageFileName 返回 ANSI 名称（不含扩展名），逐字符转成 WCHAR
static VOID WptCopyProcessName(
    _Out_writes_(MaxChars) PWCHAR Destination,
    _In_ ULONG MaxChars,
    _In_opt_ PCHAR Source)
{
    ULONG index = 0;

    if (Destination == NULL || MaxChars == 0)
    {
        return;
    }

    Destination[0] = UNICODE_NULL;
    if (Source == NULL)
    {
        return;
    }

    while (index + 1 < MaxChars && Source[index] != '\0')
    {
        Destination[index] = (WCHAR)(UCHAR)Source[index];
        index++;
    }

    Destination[index] = UNICODE_NULL;
}

static BOOLEAN WptIsPidProtected(_In_ ULONG ProcessId)
{
    KIRQL irql;
    BOOLEAN found = FALSE;
    PLIST_ENTRY entry;

    KeAcquireSpinLock(&g_ProtectLock, &irql);
    for (entry = g_ProtectedList.Flink; entry != &g_ProtectedList; entry = entry->Flink)
    {
        PWPT_PROTECTED_PID node = CONTAINING_RECORD(entry, WPT_PROTECTED_PID, Link);
        if (node->ProcessId == ProcessId)
        {
            found = TRUE;
            break;
        }
    }
    KeReleaseSpinLock(&g_ProtectLock, irql);

    return found;
}

static BOOLEAN WptIsTidProtected(_In_ ULONG ThreadId)
{
    KIRQL irql;
    BOOLEAN found = FALSE;
    PLIST_ENTRY entry;

    if (ThreadId == 0)
    {
        return FALSE;
    }

    KeAcquireSpinLock(&g_ProtectLock, &irql);
    for (entry = g_ProtectedThreadList.Flink;
         entry != &g_ProtectedThreadList;
         entry = entry->Flink)
    {
        PWPT_PROTECTED_TID node = CONTAINING_RECORD(entry, WPT_PROTECTED_TID, Link);
        if (node->ThreadId == ThreadId)
        {
            found = TRUE;
            break;
        }
    }
    KeReleaseSpinLock(&g_ProtectLock, irql);

    return found;
}

// ------------------------------------------------------------------
// Ob 回调：受保护进程及其每个线程仅放行查询有限信息权限
// ------------------------------------------------------------------

// 进程与线程共用同一个回调：受保护进程及其所有线程只保留查询权限
static OB_PREOP_CALLBACK_STATUS WptProtectedObjectPreOperation(
    _In_ PVOID RegistrationContext,
    _Inout_ POB_PRE_OPERATION_INFORMATION OperationInformation)
{
    ULONG processId;
    ACCESS_MASK allowedAccess;
    BOOLEAN protect;

    UNREFERENCED_PARAMETER(RegistrationContext);

    // 严格模式：内核句柄同样按保护规则处理，不再放行其他驱动

    if (OperationInformation->ObjectType == *PsProcessType)
    {
        processId = (ULONG)(ULONG_PTR)PsGetProcessId(
            (PEPROCESS)OperationInformation->Object);
        allowedAccess = WPT_PROTECT_ALLOWED_ACCESS;
        protect = WptIsPidProtected(processId);
    }
    else if (OperationInformation->ObjectType == *PsThreadType)
    {
        PETHREAD thread = (PETHREAD)OperationInformation->Object;

        // 线程受保护的条件：自身在保护列表，或所属进程受保护（保护后新建的线程同样覆盖）
        processId = (ULONG)(ULONG_PTR)PsGetProcessId(IoThreadToProcess(thread));
        allowedAccess = WPT_THREAD_PROTECT_ALLOWED_ACCESS;
        protect = WptIsPidProtected(processId)
            || WptIsTidProtected((ULONG)(ULONG_PTR)PsGetThreadId(thread));
    }
    else
    {
        return OB_PREOP_SUCCESS;
    }

    if (!protect)
    {
        return OB_PREOP_SUCCESS;
    }

    if (OperationInformation->Operation == OB_OPERATION_HANDLE_CREATE)
    {
        // 只保留查询权限，其余权限请求一律剥离
        OperationInformation->Parameters->CreateHandleInformation.DesiredAccess &=
            allowedAccess;
    }
    else if (OperationInformation->Operation == OB_OPERATION_HANDLE_DUPLICATE)
    {
        OperationInformation->Parameters->DuplicateHandleInformation.DesiredAccess &=
            allowedAccess;
    }

    return OB_PREOP_SUCCESS;
}

// 首次保护时注册回调；注册失败（例如签名不满足 Ob 回调要求）会原样返回错误
static NTSTATUS WptEnsureObRegistration(VOID)
{
    NTSTATUS status;
    UNICODE_STRING altitude;
    OB_OPERATION_REGISTRATION operationRegistration[2];
    OB_CALLBACK_REGISTRATION callbackRegistration;

    if (g_ObRegistration != NULL)
    {
        return STATUS_SUCCESS;
    }

    RtlInitUnicodeString(&altitude, WPT_OB_ALTITUDE);
    RtlZeroMemory(operationRegistration, sizeof(operationRegistration));

    // 进程
    operationRegistration[0].ObjectType = PsProcessType;
    operationRegistration[0].Operations = OB_OPERATION_HANDLE_CREATE | OB_OPERATION_HANDLE_DUPLICATE;
    operationRegistration[0].PreOperation = WptProtectedObjectPreOperation;
    operationRegistration[0].PostOperation = NULL;

    // 线程：与进程同一个回调，按所属进程 PID 判断
    operationRegistration[1].ObjectType = PsThreadType;
    operationRegistration[1].Operations = OB_OPERATION_HANDLE_CREATE | OB_OPERATION_HANDLE_DUPLICATE;
    operationRegistration[1].PreOperation = WptProtectedObjectPreOperation;
    operationRegistration[1].PostOperation = NULL;

    RtlZeroMemory(&callbackRegistration, sizeof(callbackRegistration));
    callbackRegistration.Version = OB_FLT_REGISTRATION_VERSION;
    callbackRegistration.OperationRegistrationCount = 2;
    callbackRegistration.Altitude = altitude;
    callbackRegistration.RegistrationContext = NULL;
    callbackRegistration.OperationRegistration = operationRegistration;

    status = ObRegisterCallbacks(&callbackRegistration, &g_ObRegistration);
    if (!NT_SUCCESS(status))
    {
        g_ObRegistration = NULL;
    }

    return status;
}

static NTSTATUS WptSetProtected(_In_ ULONG ProcessId, _In_ BOOLEAN Protect)
{
    NTSTATUS status;
    KIRQL irql;
    PLIST_ENTRY entry;
    PWPT_PROTECTED_PID node = NULL;
    PWPT_PROTECTED_PID found = NULL;
    BOOLEAN unregister = FALSE;

    if (ProcessId == 0)
    {
        return STATUS_INVALID_PARAMETER;
    }

    if (Protect)
    {
        status = WptEnsureObRegistration();
        if (!NT_SUCCESS(status))
        {
            return status;
        }

        // 先分配节点：列表按需增长，不限制保护数量
        node = (PWPT_PROTECTED_PID)ExAllocatePoolUninitialized(
            NonPagedPoolNx, sizeof(WPT_PROTECTED_PID), WPT_POOL_TAG);
        if (node == NULL)
        {
            return STATUS_INSUFFICIENT_RESOURCES;
        }

        KeAcquireSpinLock(&g_ProtectLock, &irql);
        for (entry = g_ProtectedList.Flink; entry != &g_ProtectedList; entry = entry->Flink)
        {
            PWPT_PROTECTED_PID current = CONTAINING_RECORD(entry, WPT_PROTECTED_PID, Link);
            if (current->ProcessId == ProcessId)
            {
                found = current;
                break;
            }
        }

        if (found == NULL)
        {
            node->ProcessId = ProcessId;
            InsertTailList(&g_ProtectedList, &node->Link);
            g_ProtectedCount++;
            node = NULL;
        }

        KeReleaseSpinLock(&g_ProtectLock, irql);

        if (node != NULL)
        {
            ExFreePoolWithTag(node, WPT_POOL_TAG);
        }

        return STATUS_SUCCESS;
    }

    KeAcquireSpinLock(&g_ProtectLock, &irql);
    for (entry = g_ProtectedList.Flink; entry != &g_ProtectedList; entry = entry->Flink)
    {
        PWPT_PROTECTED_PID current = CONTAINING_RECORD(entry, WPT_PROTECTED_PID, Link);
        if (current->ProcessId == ProcessId)
        {
            RemoveEntryList(&current->Link);
            g_ProtectedCount--;
            found = current;

            if (g_ProtectedCount == 0
                && g_ProtectedThreadCount == 0
                && g_ObRegistration != NULL)
            {
                // 没有受保护的进程或线程时注销回调，恢复系统默认行为
                unregister = TRUE;
            }

            break;
        }
    }
    KeReleaseSpinLock(&g_ProtectLock, irql);

    // 链表节点与 ObUnRegisterCallbacks 都在 PASSIVE_LEVEL 释放/调用
    if (found != NULL)
    {
        ExFreePoolWithTag(found, WPT_POOL_TAG);
    }

    if (unregister)
    {
        ObUnRegisterCallbacks(g_ObRegistration);
        g_ObRegistration = NULL;
    }

    return STATUS_SUCCESS;
}

// 验证线程存在且属于指定进程（避免 PID/TID 组合被伪造）
static NTSTATUS WptValidateThreadOwner(_In_ ULONG ProcessId, _In_ ULONG ThreadId)
{
    NTSTATUS status;
    PETHREAD thread = NULL;

    if (ProcessId == 0 || ThreadId == 0)
    {
        return STATUS_INVALID_PARAMETER;
    }

    status = PsLookupThreadByThreadId((HANDLE)(ULONG_PTR)ThreadId, &thread);
    if (!NT_SUCCESS(status))
    {
        return status;
    }

    if ((ULONG)(ULONG_PTR)PsGetThreadProcessId(thread) != ProcessId)
    {
        status = STATUS_INVALID_PARAMETER;
    }

    ObDereferenceObject(thread);
    return status;
}

// 保护 / 取消保护单个线程：加入列表后由 Ob 回调剥离句柄的危险权限
static NTSTATUS WptSetThreadProtected(
    _In_ ULONG ProcessId,
    _In_ ULONG ThreadId,
    _In_ BOOLEAN Protect)
{
    NTSTATUS status;
    KIRQL irql;
    PLIST_ENTRY entry;
    PWPT_PROTECTED_TID node = NULL;
    PWPT_PROTECTED_TID found = NULL;
    BOOLEAN unregister = FALSE;

    status = WptValidateThreadOwner(ProcessId, ThreadId);
    if (!NT_SUCCESS(status))
    {
        return status;
    }

    if (Protect)
    {
        status = WptEnsureObRegistration();
        if (!NT_SUCCESS(status))
        {
            return status;
        }

        node = (PWPT_PROTECTED_TID)ExAllocatePoolUninitialized(
            NonPagedPoolNx, sizeof(WPT_PROTECTED_TID), WPT_POOL_TAG);
        if (node == NULL)
        {
            return STATUS_INSUFFICIENT_RESOURCES;
        }

        KeAcquireSpinLock(&g_ProtectLock, &irql);
        for (entry = g_ProtectedThreadList.Flink;
             entry != &g_ProtectedThreadList;
             entry = entry->Flink)
        {
            PWPT_PROTECTED_TID current = CONTAINING_RECORD(entry, WPT_PROTECTED_TID, Link);
            if (current->ThreadId == ThreadId)
            {
                found = current;
                break;
            }
        }

        if (found == NULL)
        {
            node->ProcessId = ProcessId;
            node->ThreadId = ThreadId;
            InsertTailList(&g_ProtectedThreadList, &node->Link);
            g_ProtectedThreadCount++;
            node = NULL;
        }

        KeReleaseSpinLock(&g_ProtectLock, irql);

        if (node != NULL)
        {
            ExFreePoolWithTag(node, WPT_POOL_TAG);
        }

        return STATUS_SUCCESS;
    }

    KeAcquireSpinLock(&g_ProtectLock, &irql);
    for (entry = g_ProtectedThreadList.Flink;
         entry != &g_ProtectedThreadList;
         entry = entry->Flink)
    {
        PWPT_PROTECTED_TID current = CONTAINING_RECORD(entry, WPT_PROTECTED_TID, Link);
        if (current->ThreadId == ThreadId)
        {
            RemoveEntryList(&current->Link);
            g_ProtectedThreadCount--;
            found = current;

            if (g_ProtectedCount == 0
                && g_ProtectedThreadCount == 0
                && g_ObRegistration != NULL)
            {
                unregister = TRUE;
            }

            break;
        }
    }
    KeReleaseSpinLock(&g_ProtectLock, irql);

    if (found != NULL)
    {
        ExFreePoolWithTag(found, WPT_POOL_TAG);
    }

    if (unregister)
    {
        ObUnRegisterCallbacks(g_ObRegistration);
        g_ObRegistration = NULL;
    }

    return STATUS_SUCCESS;
}

// ------------------------------------------------------------------
// 结束、冻结
// ------------------------------------------------------------------

// PsTerminateProcess / PspTerminateProcess 未导出时的等价实现：
// 直接由 EPROCESS 指针打开进程（内核句柄）并结束，内部路径与二者一致
static NTSTATUS WptTerminateByPointer(_In_ PEPROCESS Process)
{
    NTSTATUS status;
    HANDLE processHandle = NULL;

    status = ObOpenObjectByPointer(
        Process,
        OBJ_KERNEL_HANDLE,
        NULL,
        WPT_PROCESS_TERMINATE,
        *PsProcessType,
        KernelMode,
        &processHandle);
    if (NT_SUCCESS(status))
    {
        status = ZwTerminateProcess(processHandle, STATUS_SUCCESS);
        ZwClose(processHandle);
    }

    return status;
}

static NTSTATUS WptTerminateProcess(_In_ ULONG ProcessId, _In_ ULONG Method)
{
    NTSTATUS status;
    PEPROCESS process = NULL;

    status = PsLookupProcessByProcessId((HANDLE)(ULONG_PTR)ProcessId, &process);
    if (!NT_SUCCESS(status))
    {
        return status;
    }

    switch (Method)
    {
    case WPT_KILL_ZW:
    {
        CLIENT_ID clientId;
        OBJECT_ATTRIBUTES attributes;
        HANDLE processHandle = NULL;

        clientId.UniqueProcess = (HANDLE)(ULONG_PTR)ProcessId;
        clientId.UniqueThread = NULL;
        InitializeObjectAttributes(&attributes, NULL, OBJ_KERNEL_HANDLE, NULL, NULL);

        status = ZwOpenProcess(
            &processHandle, WPT_PROCESS_TERMINATE, &attributes, &clientId);
        if (NT_SUCCESS(status))
        {
            status = ZwTerminateProcess(processHandle, STATUS_SUCCESS);
            ZwClose(processHandle);
        }

        break;
    }

    case WPT_KILL_PS:
    {
        // PsTerminateProcess 未导出，按名称解析；解析不到时用等价路径
        typedef NTSTATUS (NTAPI *PWPT_PS_TERMINATE)(PEPROCESS Process, NTSTATUS ExitStatus);
        UNICODE_STRING routineName;
        PWPT_PS_TERMINATE routine;

        RtlInitUnicodeString(&routineName, L"PsTerminateProcess");
        routine = (PWPT_PS_TERMINATE)MmGetSystemRoutineAddress(&routineName);
        status = routine != NULL
            ? routine(process, STATUS_SUCCESS)
            : WptTerminateByPointer(process);
        break;
    }

    case WPT_KILL_PSP:
    {
        // PspTerminateProcess 未导出：解析不到时用等价路径
        typedef NTSTATUS (NTAPI *PWPT_PSP_TERMINATE)(PEPROCESS Process, NTSTATUS ExitStatus);
        UNICODE_STRING routineName;
        PWPT_PSP_TERMINATE routine;

        RtlInitUnicodeString(&routineName, L"PspTerminateProcess");
        routine = (PWPT_PSP_TERMINATE)MmGetSystemRoutineAddress(&routineName);
        status = routine != NULL
            ? routine(process, STATUS_SUCCESS)
            : WptTerminateByPointer(process);
        break;
    }

    default:
        status = STATUS_INVALID_PARAMETER;
        break;
    }

    ObDereferenceObject(process);
    return status;
}

static NTSTATUS WptSetFrozen(_In_ ULONG ProcessId, _In_ BOOLEAN Freeze)
{
    typedef NTSTATUS (NTAPI *PWPT_PS_FREEZE)(PEPROCESS Process, BOOLEAN Freeze);
    typedef NTSTATUS (NTAPI *PWPT_PS_SUSPEND)(PEPROCESS Process);

    NTSTATUS status;
    PEPROCESS process = NULL;
    UNICODE_STRING routineName;
    PWPT_PS_FREEZE freezeRoutine = NULL;
    PWPT_PS_SUSPEND suspendRoutine = NULL;

    // PsFreezeProcess / PsThawProcess 并不是 ntoskrnl 的导出函数：
    // 先尝试按名称解析，解析不到时退回系统导出的 PsSuspendProcess / PsResumeProcess
    RtlInitUnicodeString(
        &routineName, Freeze ? L"PsFreezeProcess" : L"PsThawProcess");
    freezeRoutine = (PWPT_PS_FREEZE)MmGetSystemRoutineAddress(&routineName);

    if (freezeRoutine == NULL && !Freeze)
    {
        // 个别版本只有 PsFreezeProcess（通过 BOOLEAN 参数控制冻结 / 解冻）
        RtlInitUnicodeString(&routineName, L"PsFreezeProcess");
        freezeRoutine = (PWPT_PS_FREEZE)MmGetSystemRoutineAddress(&routineName);
    }

    if (freezeRoutine == NULL)
    {
        RtlInitUnicodeString(
            &routineName, Freeze ? L"PsSuspendProcess" : L"PsResumeProcess");
        suspendRoutine = (PWPT_PS_SUSPEND)MmGetSystemRoutineAddress(&routineName);
        if (suspendRoutine == NULL)
        {
            return STATUS_PROCEDURE_NOT_FOUND;
        }
    }

    status = PsLookupProcessByProcessId((HANDLE)(ULONG_PTR)ProcessId, &process);
    if (!NT_SUCCESS(status))
    {
        return status;
    }

    status = freezeRoutine != NULL
        ? freezeRoutine(process, Freeze)
        : suspendRoutine(process);

    ObDereferenceObject(process);
    return status;
}

// ------------------------------------------------------------------
// 句柄枚举
// ------------------------------------------------------------------

// 无符号整数转十进制宽字符，返回写入的字符数
static ULONG WptUlongToWide(_Out_writes_(16) PWCHAR Buffer, _In_ ULONG Value)
{
    WCHAR reversed[10];
    ULONG count = 0;
    ULONG index;

    do
    {
        reversed[count++] = (WCHAR)(L'0' + (Value % 10));
        Value /= 10;
    } while (Value != 0);

    for (index = 0; index < count; index++)
    {
        Buffer[index] = reversed[count - 1 - index];
    }

    Buffer[count] = UNICODE_NULL;
    return count;
}

// 在缓冲末尾追加字符串（自动截断）
static VOID WptAppendWide(
    _Inout_updates_all_(Chars) PWCHAR Buffer,
    _In_ ULONG Chars,
    _Inout_ PULONG Position,
    _In_opt_ PCWSTR Text)
{
    ULONG pos = *Position;

    while (Text != NULL && *Text != UNICODE_NULL && pos + 1 < Chars)
    {
        Buffer[pos++] = *Text++;
    }

    Buffer[pos] = UNICODE_NULL;
    *Position = pos;
}

// 通过已知对象类型判断句柄类型；进程对象取 PID / 进程名，文件对象取路径
static PCWSTR WptResolveObjectType(
    _In_ PVOID Object,
    _Out_ PULONG ProcessId,
    _Out_writes_(NameChars) PWCHAR ProcessName,
    _In_ ULONG NameChars,
    _Out_writes_(TextChars) PWCHAR ObjectText,
    _In_ ULONG TextChars)
{
    typedef struct _WPT_TYPE_PROBE
    {
        POBJECT_TYPE Type;
        PCWSTR Name;
    } WPT_TYPE_PROBE;

    WPT_TYPE_PROBE probes[10];
    ULONG count = 0;
    ULONG index;

    *ProcessId = 0;
    ProcessName[0] = UNICODE_NULL;
    ObjectText[0] = UNICODE_NULL;

    probes[count].Type = *PsProcessType;            probes[count].Name = L"Process";      count++;
    probes[count].Type = *PsThreadType;             probes[count].Name = L"Thread";       count++;
    probes[count].Type = *IoFileObjectType;         probes[count].Name = L"File";         count++;
    probes[count].Type = *ExEventObjectType;        probes[count].Name = L"Event";        count++;
    probes[count].Type = *ExSemaphoreObjectType;    probes[count].Name = L"Semaphore";    count++;
    probes[count].Type = *MmSectionObjectType;      probes[count].Name = L"Section";      count++;
    probes[count].Type = *SeTokenObjectType;        probes[count].Name = L"Token";        count++;
    probes[count].Type = *CmKeyObjectType;          probes[count].Name = L"Key";          count++;
    probes[count].Type = *IoCompletionObjectType;   probes[count].Name = L"IoCompletion"; count++;

    for (index = 0; index < count; index++)
    {
        if (probes[index].Type == NULL)
        {
            continue;
        }

        if (NT_SUCCESS(ObReferenceObjectByPointer(
                Object, 0, probes[index].Type, KernelMode)))
        {
            if (probes[index].Type == *PsProcessType)
            {
                PEPROCESS process = (PEPROCESS)Object;
                ULONG position;

                *ProcessId = (ULONG)(ULONG_PTR)PsGetProcessId(process);
                WptCopyProcessName(
                    ProcessName, NameChars, PsGetProcessImageFileName(process));

                // 进程对象显示为 "PID, 进程名"
                position = WptUlongToWide(ObjectText, *ProcessId);
                WptAppendWide(ObjectText, TextChars, &position, L", ");
                WptAppendWide(ObjectText, TextChars, &position, ProcessName);
            }
            else if (probes[index].Type == *IoFileObjectType)
            {
                // 文件对象显示文件路径（FILE_OBJECT->FileName 为 NT 路径）
                PFILE_OBJECT fileObject = (PFILE_OBJECT)Object;
                ULONG chars;
                ULONG position;

                if (fileObject->FileName.Buffer != NULL && fileObject->FileName.Length > 0)
                {
                    chars = fileObject->FileName.Length / sizeof(WCHAR);
                    if (chars > TextChars - 1)
                    {
                        chars = TextChars - 1;
                    }

                    for (position = 0; position < chars; position++)
                    {
                        ObjectText[position] = fileObject->FileName.Buffer[position];
                    }

                    ObjectText[chars] = UNICODE_NULL;
                }
            }

            ObDereferenceObject(Object);
            return probes[index].Name;
        }
    }

    return L"Object";
}

// 取系统全部句柄快照；调用方负责 ExFreePoolWithTag 释放
static NTSTATUS WptQueryHandleSnapshot(
    _Outptr_ PVOID* Buffer,
    _Out_ PULONG_PTR HandleCount)
{
    NTSTATUS status = STATUS_SUCCESS;
    ULONG length = 1024 * 1024;
    ULONG returnLength = 0;
    PVOID buffer = NULL;
    ULONG attempt;

    *Buffer = NULL;
    *HandleCount = 0;

    for (attempt = 0; attempt < 6; attempt++)
    {
        buffer = ExAllocatePoolUninitialized(NonPagedPoolNx, length, WPT_POOL_TAG);
        if (buffer == NULL)
        {
            return STATUS_INSUFFICIENT_RESOURCES;
        }

        status = ZwQuerySystemInformation(64, buffer, length, &returnLength);
        if (status != STATUS_INFO_LENGTH_MISMATCH)
        {
            break;
        }

        ExFreePoolWithTag(buffer, WPT_POOL_TAG);
        buffer = NULL;

        if (returnLength == 0 || returnLength > WPT_HANDLE_SCAN_LIMIT)
        {
            return STATUS_INSUFFICIENT_RESOURCES;
        }

        length = returnLength + 0x10000;
    }

    if (buffer == NULL)
    {
        return STATUS_INSUFFICIENT_RESOURCES;
    }

    if (!NT_SUCCESS(status))
    {
        ExFreePoolWithTag(buffer, WPT_POOL_TAG);
        return status;
    }

    *Buffer = buffer;
    *HandleCount = *(ULONG_PTR*)buffer;
    return STATUS_SUCCESS;
}

static NTSTATUS WptQueryHandles(
    _In_ ULONG ProcessId,
    _In_ ULONG Direction,
    _Out_ PWPT_HANDLE_RESPONSE Response,
    _In_ ULONG ResponseLength,
    _Out_ PULONG Information)
{
    NTSTATUS status;
    PEPROCESS targetProcess = NULL;
    PVOID snapshot = NULL;
    ULONG_PTR handleCount = 0;
    ULONG_PTR index;
    ULONG capacity;
    ULONG total = 0;
    ULONG returned = 0;
    PUCHAR entryBase;

    Response->Status = STATUS_SUCCESS;
    Response->Total = 0;
    Response->Returned = 0;
    *Information = FIELD_OFFSET(WPT_HANDLE_RESPONSE, Entries);
    capacity = (ResponseLength - FIELD_OFFSET(WPT_HANDLE_RESPONSE, Entries))
        / sizeof(WPT_HANDLE_ENTRY);

    if (ProcessId == 0)
    {
        Response->Status = STATUS_INVALID_PARAMETER;
        return STATUS_SUCCESS;
    }

    if (Direction != WPT_HANDLE_HELD_BY_PROCESS && Direction != WPT_HANDLE_HELD_ON_PROCESS)
    {
        Response->Status = STATUS_INVALID_PARAMETER;
        return STATUS_SUCCESS;
    }

    status = PsLookupProcessByProcessId((HANDLE)(ULONG_PTR)ProcessId, &targetProcess);
    if (!NT_SUCCESS(status))
    {
        Response->Status = status;
        return STATUS_SUCCESS;
    }

    status = WptQueryHandleSnapshot(&snapshot, &handleCount);
    if (!NT_SUCCESS(status))
    {
        ObDereferenceObject(targetProcess);
        Response->Status = status;
        return STATUS_SUCCESS;
    }

    entryBase = (PUCHAR)snapshot + sizeof(ULONG_PTR) * 2;

    for (index = 0; index < handleCount; index++)
    {
        PWPT_SYSTEM_HANDLE_ENTRY entry = (PWPT_SYSTEM_HANDLE_ENTRY)(
            entryBase + index * sizeof(WPT_SYSTEM_HANDLE_ENTRY));

        if (entry->Object == NULL)
        {
            continue;
        }

        if (Direction == WPT_HANDLE_HELD_BY_PROCESS)
        {
            PWPT_HANDLE_ENTRY output;

            if (entry->UniqueProcessId != (ULONG_PTR)ProcessId)
            {
                continue;
            }

            total++;
            if (returned >= capacity)
            {
                continue;
            }

            output = &Response->Entries[returned];
            RtlZeroMemory(output, sizeof(*output));
            output->GrantedAccess = entry->GrantedAccess;
            output->OwnerProcessId = ProcessId;
            output->HandleValue = entry->HandleValue;
            WptCopyWide(
                output->TypeName,
                WPT_TYPE_NAME_CHARS,
                WptResolveObjectType(
                    entry->Object,
                    &output->ProcessId,
                    output->ProcessName,
                    WPT_PROCESS_NAME_CHARS,
                    output->ObjectText,
                    WPT_OBJECT_TEXT_CHARS));
            returned++;
        }
        else
        {
            PWPT_HANDLE_ENTRY output;
            PEPROCESS holder = NULL;

            if (entry->Object != (PVOID)targetProcess)
            {
                continue;
            }

            total++;
            if (returned >= capacity)
            {
                continue;
            }

            output = &Response->Entries[returned];
            RtlZeroMemory(output, sizeof(*output));
            output->ProcessId = (ULONG)entry->UniqueProcessId;
            output->GrantedAccess = entry->GrantedAccess;
            output->OwnerProcessId = (ULONG)entry->UniqueProcessId;
            output->HandleValue = entry->HandleValue;
            WptCopyWide(output->TypeName, WPT_TYPE_NAME_CHARS, L"Process");

            if (NT_SUCCESS(PsLookupProcessByProcessId(
                    (HANDLE)entry->UniqueProcessId, &holder)))
            {
                WptCopyProcessName(
                    output->ProcessName,
                    WPT_PROCESS_NAME_CHARS,
                    PsGetProcessImageFileName(holder));
                ObDereferenceObject(holder);
            }

            returned++;
        }
    }

    ExFreePoolWithTag(snapshot, WPT_POOL_TAG);
    ObDereferenceObject(targetProcess);

    Response->Total = total;
    Response->Returned = returned;
    *Information = FIELD_OFFSET(WPT_HANDLE_RESPONSE, Entries)
        + returned * sizeof(WPT_HANDLE_ENTRY);

    return STATUS_SUCCESS;
}

// 安全关闭目标进程里的句柄。
// 不能用 ObCloseHandle：句柄在快照之后可能已失效/被复用，ObCloseHandle 遇到
// 无效句柄会直接触发 INVALID_KERNEL_HANDLE(0x93) 蓝屏。
// ZwDuplicateObject + DUPLICATE_CLOSE_SOURCE 会先做句柄表校验，失效句柄只返回错误。
static NTSTATUS WptCloseHandleInProcess(
    _In_ PEPROCESS Process,
    _In_ ULONG_PTR HandleValue)
{
    NTSTATUS status;
    HANDLE processHandle = NULL;

    if (Process == NULL || HandleValue == 0)
    {
        return STATUS_INVALID_PARAMETER;
    }

    status = ObOpenObjectByPointer(
        Process,
        OBJ_KERNEL_HANDLE,
        NULL,
        PROCESS_DUP_HANDLE,
        *PsProcessType,
        KernelMode,
        &processHandle);
    if (!NT_SUCCESS(status))
    {
        return status;
    }

    status = ZwDuplicateObject(
        processHandle,
        (HANDLE)HandleValue,
        NULL,
        NULL,
        0,
        0,
        DUPLICATE_CLOSE_SOURCE);

    ZwClose(processHandle);
    return status;
}

// 废除（关闭）指定进程内的句柄
static NTSTATUS WptCloseProcessHandle(
    _In_ ULONG ProcessId,
    _In_ ULONG_PTR HandleValue)
{
    NTSTATUS status;
    PEPROCESS process = NULL;

    if (ProcessId == 0 || HandleValue == 0)
    {
        return STATUS_INVALID_PARAMETER;
    }

    status = PsLookupProcessByProcessId((HANDLE)(ULONG_PTR)ProcessId, &process);
    if (!NT_SUCCESS(status))
    {
        return status;
    }

    status = WptCloseHandleInProcess(process, HandleValue);
    ObDereferenceObject(process);
    return status;
}

// 比较两个 UNICODE_STRING 是否相同（忽略大小写）
static BOOLEAN WptUnicodeEqualsNoCase(
    _In_ PCUNICODE_STRING Left,
    _In_ PCUNICODE_STRING Right)
{
    USHORT index;
    USHORT chars;

    if (Left->Length != Right->Length)
    {
        return FALSE;
    }

    chars = (USHORT)(Left->Length / sizeof(WCHAR));
    for (index = 0; index < chars; index++)
    {
        if (RtlUpcaseUnicodeChar(Left->Buffer[index]) != RtlUpcaseUnicodeChar(Right->Buffer[index]))
        {
            return FALSE;
        }
    }

    return TRUE;
}

// 直接下发的 IRP 完成例程：唤醒等待中的线程
static NTSTATUS WptDirectIrpCompletion(
    _In_ PDEVICE_OBJECT DeviceObject,
    _In_ PIRP Irp,
    _In_opt_ PVOID Context)
{
    UNREFERENCED_PARAMETER(DeviceObject);
    UNREFERENCED_PARAMETER(Irp);

    KeSetEvent((PKEVENT)Context, IO_NO_INCREMENT, FALSE);
    return STATUS_MORE_PROCESSING_REQUIRED;
}

// 绕过 Minifilter：把 IRP 直接交给文件系统卷设备（Vpb->DeviceObject），
// 不再经过挂在其上的 Minifilter，从而避开 Minifilter 对删除的拦截。
static NTSTATUS WptSetInformationBelowFilters(
    _In_ PDEVICE_OBJECT FsDevice,
    _In_ PFILE_OBJECT FileObject,
    _In_ FILE_INFORMATION_CLASS InformationClass,
    _In_ PVOID Buffer,
    _In_ ULONG Length)
{
    PIRP irp;
    PIO_STACK_LOCATION stack;
    KEVENT event;
    NTSTATUS status;

    irp = IoAllocateIrp(FsDevice->StackSize, FALSE);
    if (irp == NULL)
    {
        return STATUS_INSUFFICIENT_RESOURCES;
    }

    KeInitializeEvent(&event, NotificationEvent, FALSE);

    stack = IoGetNextIrpStackLocation(irp);
    stack->MajorFunction = IRP_MJ_SET_INFORMATION;
    stack->DeviceObject = FsDevice;
    stack->FileObject = FileObject;
    stack->Flags = 0;
    stack->Control = 0;
    stack->Parameters.SetFile.Length = Length;
    stack->Parameters.SetFile.FileInformationClass = InformationClass;
    stack->Parameters.SetFile.FileObject = FileObject;

    irp->AssociatedIrp.SystemBuffer = Buffer;
    irp->RequestorMode = KernelMode;
    irp->Tail.Overlay.Thread = PsGetCurrentThread();
    irp->Tail.Overlay.OriginalFileObject = FileObject;
    irp->UserIosb = NULL;
    irp->UserEvent = NULL;

    IoSetCompletionRoutine(irp, WptDirectIrpCompletion, &event, TRUE, TRUE, TRUE);

    status = IoCallDriver(FsDevice, irp);
    if (status == STATUS_PENDING)
    {
        KeWaitForSingleObject(&event, Executive, KernelMode, FALSE, NULL);
        status = irp->IoStatus.Status;
    }

    IoFreeIrp(irp);
    return status;
}

// 拆分 NT 路径：\Device\HarddiskVolumeX\dir\file -> 卷设备名 + 卷内相对路径。
// 文件对象里的 FileName 只保存卷内相对路径（例如 \Program Files\...），
// 所以关闭占用句柄时必须拿它来比较，不能用完整的 \Device\... 路径。
static BOOLEAN WptSplitVolumePath(
    _In_ PCUNICODE_STRING Path,
    _Out_ PUNICODE_STRING VolumeName,
    _Out_ PUNICODE_STRING RelativePath)
{
    USHORT index;
    USHORT chars;
    USHORT split = 0;
    ULONG backslashes = 0;

    if (Path->Buffer == NULL || Path->Length < 4 * sizeof(WCHAR) || Path->Buffer[0] != L'\\')
    {
        return FALSE;
    }

    chars = (USHORT)(Path->Length / sizeof(WCHAR));
    for (index = 1; index < chars; index++)
    {
        if (Path->Buffer[index] == L'\\')
        {
            backslashes++;
            if (backslashes == 2)
            {
                split = index;
                break;
            }
        }
    }

    // \Device\HarddiskVolumeX 之后必须还有文件路径，否则目标就是卷本身
    if (split == 0 || split + 1 >= chars)
    {
        return FALSE;
    }

    VolumeName->Buffer = Path->Buffer;
    VolumeName->Length = (USHORT)(split * sizeof(WCHAR));
    VolumeName->MaximumLength = VolumeName->Length;

    RelativePath->Buffer = Path->Buffer + split;
    RelativePath->Length = (USHORT)((chars - split) * sizeof(WCHAR));
    RelativePath->MaximumLength = RelativePath->Length;

    return TRUE;
}

// 取得卷的文件系统卷设备（例如 NTFS 的 VDO）。同时带出卷文件对象，
// 调用方必须保持引用直到删除结束，避免删除过程中卷被卸载。
static NTSTATUS WptGetVolumeFileSystemDevice(
    _In_ PUNICODE_STRING VolumeName,
    _Out_ PFILE_OBJECT *VolumeFileObject,
    _Out_ PDEVICE_OBJECT *FsDevice)
{
    NTSTATUS status;
    PFILE_OBJECT volumeFileObject = NULL;
    PDEVICE_OBJECT volumeDevice = NULL;
    PDEVICE_OBJECT fsDevice = NULL;

    *VolumeFileObject = NULL;
    *FsDevice = NULL;

    // 卷设备必须用 FILE_READ_DATA 打开（只请求 FILE_READ_ATTRIBUTES 会返回
    // STATUS_NOT_SUPPORTED）；依次尝试，兼容不同文件系统的限制
    {
        ACCESS_MASK accessMasks[3];
        ULONG index;

        accessMasks[0] = FILE_READ_DATA | FILE_READ_ATTRIBUTES | SYNCHRONIZE;
        accessMasks[1] = FILE_READ_DATA;
        accessMasks[2] = FILE_READ_ATTRIBUTES;

        status = STATUS_NOT_SUPPORTED;
        for (index = 0; index < 3; index++)
        {
            status = IoGetDeviceObjectPointer(
                VolumeName,
                accessMasks[index],
                &volumeFileObject,
                &volumeDevice);
            if (NT_SUCCESS(status))
            {
                break;
            }
        }

        if (!NT_SUCCESS(status))
        {
            return status;
        }
    }

    // 卷文件对象/卷设备的 Vpb 指向文件系统挂载的卷设备
    if (volumeFileObject->Vpb != NULL)
    {
        fsDevice = volumeFileObject->Vpb->DeviceObject;
    }

    if (fsDevice == NULL && volumeDevice != NULL && volumeDevice->Vpb != NULL)
    {
        fsDevice = volumeDevice->Vpb->DeviceObject;
    }

    // 兜底：从栈顶向下找“Vpb 指向自己”的设备，即文件系统卷设备
    if (fsDevice == NULL && volumeDevice != NULL)
    {
        PDEVICE_OBJECT current = IoGetAttachedDeviceReference(volumeDevice);

        while (current != NULL)
        {
            PDEVICE_OBJECT lower = NULL;

            if (current->Vpb != NULL && current->Vpb->DeviceObject == current)
            {
                fsDevice = current;
                ObDereferenceObject(current);
                break;
            }

            lower = IoGetLowerDeviceObject(current);
            ObDereferenceObject(current);
            current = lower;
        }
    }

    *VolumeFileObject = volumeFileObject;

    if (fsDevice == NULL)
    {
        ObDereferenceObject(volumeFileObject);
        *VolumeFileObject = NULL;
        return STATUS_NOT_SUPPORTED;
    }

    *FsDevice = fsDevice;
    return STATUS_SUCCESS;
}

// 以文件系统卷设备为「设备提示」打开文件：CREATE 只下发给文件系统本身，
// 不再经过挂在该卷上的 Minifilter（火绒 sysdiag 等），
// 从根源上避开 Minifilter 对打开请求返回拒绝访问（0xC0000022）。
static NTSTATUS WptOpenFileBelowFilters(
    _In_ PUNICODE_STRING Target,
    _In_ PDEVICE_OBJECT FsDevice,
    _Out_ PHANDLE Handle)
{
    IO_STATUS_BLOCK iosb;
    OBJECT_ATTRIBUTES attributes;

    *Handle = NULL;

    InitializeObjectAttributes(
        &attributes,
        Target,
        OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE,
        NULL,
        NULL);

    return IoCreateFileSpecifyDeviceObjectHint(
        Handle,
        DELETE | SYNCHRONIZE | FILE_READ_ATTRIBUTES,
        &attributes,
        &iosb,
        NULL,
        FILE_ATTRIBUTE_NORMAL,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        FILE_OPEN,
        FILE_SYNCHRONOUS_IO_NONALERT | FILE_NON_DIRECTORY_FILE
            | FILE_OPEN_REPARSE_POINT | FILE_OPEN_FOR_BACKUP_INTENT,
        NULL,
        0,
        CreateFileTypeNone,
        NULL,
        IO_IGNORE_SHARE_ACCESS_CHECK,
        FsDevice);
}

// 通用版本：以文件系统卷设备为提示打开/创建文件，跳过挂在其上的 Minifilter。
// 用于新建、复制等需要在受保护目录里落盘的操作（与强制删除同一绕过方式）。
static NTSTATUS WptOpenPathBelowFilters(
    _In_ PUNICODE_STRING Target,
    _In_ PDEVICE_OBJECT FsDevice,
    _In_ ACCESS_MASK DesiredAccess,
    _In_ ULONG CreateDisposition,
    _In_ ULONG CreateOptions,
    _In_ ULONG FileAttributes,
    _Out_ PHANDLE Handle)
{
    IO_STATUS_BLOCK iosb;
    OBJECT_ATTRIBUTES attributes;

    *Handle = NULL;

    InitializeObjectAttributes(
        &attributes,
        Target,
        OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE,
        NULL,
        NULL);

    return IoCreateFileSpecifyDeviceObjectHint(
        Handle,
        DesiredAccess,
        &attributes,
        &iosb,
        NULL,
        FileAttributes,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        CreateDisposition,
        CreateOptions,
        NULL,
        0,
        CreateFileTypeNone,
        NULL,
        IO_IGNORE_SHARE_ACCESS_CHECK,
        FsDevice);
}

// 解析路径所属卷，返回文件系统卷设备与卷文件对象（调用方负责释放卷文件对象）
static NTSTATUS WptResolvePathVolume(
    _In_ PUNICODE_STRING Target,
    _Out_ PDEVICE_OBJECT* FsDevice,
    _Out_ PFILE_OBJECT* VolumeFileObject)
{
    UNICODE_STRING volumeName;
    UNICODE_STRING relativePath;

    *FsDevice = NULL;
    *VolumeFileObject = NULL;

    if (!WptSplitVolumePath(Target, &volumeName, &relativePath))
    {
        return STATUS_INVALID_PARAMETER;
    }

    return WptGetVolumeFileSystemDevice(&volumeName, VolumeFileObject, FsDevice);
}

static VOID WptCopyUnicodeToBuffer(
    _Out_writes_(MaxChars) PWCHAR Destination,
    _In_ ULONG MaxChars,
    _In_ PCUNICODE_STRING Source)
{
    ULONG chars = Source->Length / sizeof(WCHAR);
    ULONG index;

    if (Destination == NULL || MaxChars == 0)
    {
        return;
    }

    if (chars >= MaxChars)
    {
        chars = MaxChars - 1;
    }

    for (index = 0; index < chars; index++)
    {
        Destination[index] = Source->Buffer[index];
    }

    Destination[chars] = UNICODE_NULL;
}

// 诊断：拆分路径、取文件系统卷设备、尝试以 DELETE 权限打开后立即关闭，不做任何删除
static VOID WptInspectPath(
    _In_reads_(PathChars) PCWSTR NtPath,
    _In_ ULONG PathChars,
    _Out_ PWPT_INSPECT_RESPONSE Output)
{
    UNICODE_STRING target;
    UNICODE_STRING volumeName;
    UNICODE_STRING relativePath;
    PFILE_OBJECT volumeFileObject = NULL;
    PDEVICE_OBJECT fsDevice = NULL;
    HANDLE handle = NULL;
    NTSTATUS status;

    RtlZeroMemory(Output, sizeof(WPT_INSPECT_RESPONSE));
    Output->PathChars = PathChars;

    if (NtPath == NULL || PathChars == 0 || PathChars > 0x7FFE)
    {
        Output->SplitStatus = STATUS_INVALID_PARAMETER;
        return;
    }

    Output->FirstChar = NtPath[0];

    target.Buffer = (PWCH)NtPath;
    target.Length = (USHORT)(PathChars * sizeof(WCHAR));
    target.MaximumLength = (USHORT)(target.Length + sizeof(WCHAR));

    if (!WptSplitVolumePath(&target, &volumeName, &relativePath))
    {
        Output->SplitStatus = STATUS_INVALID_PARAMETER;
        return;
    }

    Output->SplitStatus = STATUS_SUCCESS;
    Output->SplitIndex = (ULONG)(PathChars - relativePath.Length / sizeof(WCHAR));
    WptCopyUnicodeToBuffer(Output->VolumeName, 64, &volumeName);
    WptCopyUnicodeToBuffer(Output->RelativePath, 160, &relativePath);

    Output->VolumeStatus = WptGetVolumeFileSystemDevice(&volumeName, &volumeFileObject, &fsDevice);
    if (!NT_SUCCESS(Output->VolumeStatus))
    {
        fsDevice = NULL;
    }

    status = STATUS_UNSUCCESSFUL;
    if (fsDevice != NULL)
    {
        status = WptOpenFileBelowFilters(&target, fsDevice, &handle);
        if (NT_SUCCESS(status))
        {
            Output->OpenMode = 1;
        }
    }

    if (handle == NULL)
    {
        OBJECT_ATTRIBUTES attributes;
        IO_STATUS_BLOCK iosb;

        InitializeObjectAttributes(
            &attributes,
            &target,
            OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE,
            NULL,
            NULL);

        status = IoCreateFile(
            &handle,
            DELETE | SYNCHRONIZE | FILE_READ_ATTRIBUTES,
            &attributes,
            &iosb,
            NULL,
            FILE_ATTRIBUTE_NORMAL,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            FILE_OPEN,
            FILE_SYNCHRONOUS_IO_NONALERT | FILE_NON_DIRECTORY_FILE
                | FILE_OPEN_REPARSE_POINT | FILE_OPEN_FOR_BACKUP_INTENT,
            NULL,
            0,
            CreateFileTypeNone,
            NULL,
            IO_IGNORE_SHARE_ACCESS_CHECK);

        if (NT_SUCCESS(status))
        {
            Output->OpenMode = 2;
        }
    }

    Output->OpenStatus = status;

    if (handle != NULL)
    {
        ZwClose(handle);
    }

    if (volumeFileObject != NULL)
    {
        ObDereferenceObject(volumeFileObject);
    }
}

// 把删除请求直接下发给文件系统卷设备（跳过 Minifilter）。
// 正在运行的 EXE/DLL 会被映射成镜像节（ImageSectionObject），文件系统会据此拒绝删除；
// 首次失败后把该指针置空再试：节对象仍被进程地址空间持有，页面在进程退出前保持有效。
static NTSTATUS WptDeleteFileDisposition(
    _In_ PDEVICE_OBJECT FsDevice,
    _In_ PFILE_OBJECT FileObject)
{
    NTSTATUS status;
    FILE_DISPOSITION_INFORMATION_EX dispositionEx;

    dispositionEx.Flags = FILE_DISPOSITION_DELETE
        | FILE_DISPOSITION_POSIX_SEMANTICS
        | FILE_DISPOSITION_IGNORE_READONLY_ATTRIBUTE;

    status = WptSetInformationBelowFilters(
        FsDevice,
        FileObject,
        FileDispositionInformationEx,
        &dispositionEx,
        sizeof(dispositionEx));

    if (!NT_SUCCESS(status)
        && status != STATUS_INVALID_INFO_CLASS
        && status != STATUS_INVALID_PARAMETER
        && status != STATUS_NOT_IMPLEMENTED
        && status != STATUS_NOT_SUPPORTED
        && FileObject->SectionObjectPointer != NULL
        && FileObject->SectionObjectPointer->ImageSectionObject != NULL
        && (status == STATUS_CANNOT_DELETE || status == STATUS_ACCESS_DENIED))
    {
        FileObject->SectionObjectPointer->ImageSectionObject = NULL;
        status = WptSetInformationBelowFilters(
            FsDevice,
            FileObject,
            FileDispositionInformationEx,
            &dispositionEx,
            sizeof(dispositionEx));
    }

    // 老文件系统不支持 Ex 版本时退回普通 FileDispositionInformation
    if (status == STATUS_INVALID_INFO_CLASS
        || status == STATUS_INVALID_PARAMETER
        || status == STATUS_NOT_IMPLEMENTED
        || status == STATUS_NOT_SUPPORTED)
    {
        FILE_DISPOSITION_INFORMATION disposition;

        disposition.DeleteFile = TRUE;

        status = WptSetInformationBelowFilters(
            FsDevice,
            FileObject,
            FileDispositionInformation,
            &disposition,
            sizeof(disposition));

        if (!NT_SUCCESS(status)
            && FileObject->SectionObjectPointer != NULL
            && FileObject->SectionObjectPointer->ImageSectionObject != NULL
            && (status == STATUS_CANNOT_DELETE || status == STATUS_ACCESS_DENIED))
        {
            FileObject->SectionObjectPointer->ImageSectionObject = NULL;
            status = WptSetInformationBelowFilters(
                FsDevice,
                FileObject,
                FileDispositionInformation,
                &disposition,
                sizeof(disposition));
        }
    }

    return status;
}

// 打开目标文件后，把删除请求直接发给文件系统卷设备，跳过 Minifilter。
// Stage：3 设备提示打开失败，4 普通打开失败，5 取文件对象失败，6 删除请求失败；
// OpenMode：1 已绕过 Minifilter 打开，2 普通内核打开。
static NTSTATUS WptDeleteBelowFilters(
    _In_ PUNICODE_STRING Target,
    _In_opt_ PDEVICE_OBJECT FsDevice,
    _Out_ PULONG Stage,
    _Out_ PULONG OpenMode)
{
    NTSTATUS status;
    HANDLE handle = NULL;
    OBJECT_ATTRIBUTES attributes;
    IO_STATUS_BLOCK iosb;
    PFILE_OBJECT fileObject = NULL;
    PDEVICE_OBJECT fsDevice = FsDevice;

    *Stage = 0;
    *OpenMode = 0;

    // 1) 优先以文件系统卷设备为提示打开：CREATE 不经过 Minifilter，也不做 ACL 检查
    if (fsDevice != NULL)
    {
        status = WptOpenFileBelowFilters(Target, fsDevice, &handle);
        if (NT_SUCCESS(status))
        {
            *OpenMode = 1;
        }
        else
        {
            *Stage = 3;
        }
    }

    // 2) 设备提示不可用（跨卷重解析点、旧文件系统等）时退回普通内核打开
    if (handle == NULL)
    {
        InitializeObjectAttributes(
            &attributes,
            Target,
            OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE,
            NULL,
            NULL);

        status = IoCreateFile(
            &handle,
            DELETE | SYNCHRONIZE | FILE_READ_ATTRIBUTES,
            &attributes,
            &iosb,
            NULL,
            FILE_ATTRIBUTE_NORMAL,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            FILE_OPEN,
            FILE_SYNCHRONOUS_IO_NONALERT | FILE_NON_DIRECTORY_FILE
                | FILE_OPEN_REPARSE_POINT | FILE_OPEN_FOR_BACKUP_INTENT,
            NULL,
            0,
            CreateFileTypeNone,
            NULL,
            0);

        if (!NT_SUCCESS(status))
        {
            *Stage = 4;
            return status;
        }

        *OpenMode = 2;
    }

    status = ObReferenceObjectByHandle(
        handle,
        DELETE,
        *IoFileObjectType,
        KernelMode,
        (PVOID*)&fileObject,
        NULL);

    if (!NT_SUCCESS(status))
    {
        *Stage = 5;
        ZwClose(handle);
        return status;
    }

    // 文件对象上的 Vpb 是权威来源（普通打开时也能拿到文件系统卷设备）
    if (fileObject->Vpb != NULL && fileObject->Vpb->DeviceObject != NULL)
    {
        fsDevice = fileObject->Vpb->DeviceObject;
    }

    if (fsDevice != NULL)
    {
        *Stage = 6;
        status = WptDeleteFileDisposition(fsDevice, fileObject);
    }
    else
    {
        status = STATUS_INVALID_DEVICE_REQUEST;
    }

    ObDereferenceObject(fileObject);
    ZwClose(handle);
    return status;
}

// 关闭所有指向指定文件的句柄，然后绕过 Minifilter 由文件系统直接删除
static NTSTATUS WptForceDeleteFile(
    _In_reads_(PathChars) PCWSTR NtPath,
    _In_ ULONG PathChars,
    _Out_ PULONG ClosedHandles,
    _Out_ PULONG Stage,
    _Out_ PULONG OpenMode)
{
    NTSTATUS status;
    PVOID snapshot = NULL;
    ULONG_PTR handleCount = 0;
    ULONG_PTR index;
    PUCHAR entryBase;
    UNICODE_STRING target;
    UNICODE_STRING volumeName;
    UNICODE_STRING relativePath;
    OBJECT_ATTRIBUTES attributes;
    PDEVICE_OBJECT fsDevice = NULL;
    PFILE_OBJECT volumeFileObject = NULL;
    ULONG closed = 0;

    *ClosedHandles = 0;
    *Stage = 0;
    *OpenMode = 0;

    if (NtPath == NULL || PathChars == 0 || PathChars > 0x7FFE)
    {
        return STATUS_INVALID_PARAMETER;
    }

    target.Buffer = (PWCH)NtPath;
    target.Length = (USHORT)(PathChars * sizeof(WCHAR));
    target.MaximumLength = (USHORT)(target.Length + sizeof(WCHAR));

    // 同时得到卷设备名与卷内相对路径：文件对象里的 FileName 只有相对路径
    if (!WptSplitVolumePath(&target, &volumeName, &relativePath))
    {
        *Stage = 1;
        return STATUS_INVALID_PARAMETER;
    }

    // 1) 先尝试常规删除：经过完整文件系统栈（含 Minifilter），
    //    对普通文件最快、副作用最小
    InitializeObjectAttributes(
        &attributes,
        &target,
        OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE,
        NULL,
        NULL);

    status = ZwDeleteFile(&attributes);
    if (NT_SUCCESS(status))
    {
        goto Cleanup;
    }

    // 2) 常规删除失败（被安全软件拦截、文件被占用或正在运行）时，
    //    再取文件系统卷设备：既作为 CREATE 的设备提示（绕过 Minifilter），
    //    也用于校验要关闭的句柄确实属于同一个卷
    status = WptGetVolumeFileSystemDevice(&volumeName, &volumeFileObject, &fsDevice);
    if (!NT_SUCCESS(status))
    {
        *Stage = 2;
        fsDevice = NULL;
    }

    status = WptQueryHandleSnapshot(&snapshot, &handleCount);
    if (!NT_SUCCESS(status))
    {
        goto Cleanup;
    }

    entryBase = (PUCHAR)snapshot + 2 * sizeof(ULONG_PTR);
    for (index = 0; index < handleCount; index++)
    {
        PWPT_SYSTEM_HANDLE_ENTRY entry =
            (PWPT_SYSTEM_HANDLE_ENTRY)(entryBase + index * sizeof(WPT_SYSTEM_HANDLE_ENTRY));
        PFILE_OBJECT fileObject;
        PEPROCESS owner = NULL;

        // 系统进程的句柄不动，避免影响内核自身持有的文件
        if (entry->Object == NULL || entry->HandleValue == 0
            || entry->UniqueProcessId == 0 || entry->UniqueProcessId == 4)
        {
            continue;
        }

        if (!NT_SUCCESS(ObReferenceObjectByPointer(
                entry->Object, 0, *IoFileObjectType, KernelMode)))
        {
            continue;
        }

        fileObject = (PFILE_OBJECT)entry->Object;
        if (fileObject->FileName.Buffer == NULL
            || fileObject->FileName.Length == 0)
        {
            ObDereferenceObject(fileObject);
            continue;
        }

        // 句柄里的 FileName 是卷内相对路径（不含 \Device\HarddiskVolumeX）
        if (!WptUnicodeEqualsNoCase(&fileObject->FileName, &relativePath))
        {
            ObDereferenceObject(fileObject);
            continue;
        }

        // 同名文件可能位于其他卷：能拿到文件系统卷设备时再校验一次归属
        if (fsDevice != NULL
            && (fileObject->Vpb == NULL || fileObject->Vpb->DeviceObject != fsDevice))
        {
            ObDereferenceObject(fileObject);
            continue;
        }

        status = PsLookupProcessByProcessId((HANDLE)entry->UniqueProcessId, &owner);
        if (NT_SUCCESS(status))
        {
            status = WptCloseHandleInProcess(owner, entry->HandleValue);
            ObDereferenceObject(owner);

            if (NT_SUCCESS(status))
            {
                closed++;
            }
        }

        ObDereferenceObject(fileObject);
    }

    ExFreePoolWithTag(snapshot, WPT_POOL_TAG);
    snapshot = NULL;
    *ClosedHandles = closed;

    // 3) 常规删除失败后再绕过 Minifilter：把删除请求直接交给文件系统卷设备
    status = WptDeleteBelowFilters(
        &target,
        fsDevice,
        Stage,
        OpenMode);

Cleanup:
    if (snapshot != NULL)
    {
        ExFreePoolWithTag(snapshot, WPT_POOL_TAG);
    }

    if (volumeFileObject != NULL)
    {
        ObDereferenceObject(volumeFileObject);
    }

    return status;
}

// 解除文件占用：关闭所有指向指定文件的用户态句柄（系统进程 PID 4 的句柄跳过并计数）
static NTSTATUS WptUnlockFile(
    _In_reads_(PathChars) PCWSTR NtPath,
    _In_ ULONG PathChars,
    _Out_ PULONG TotalHandles,
    _Out_ PULONG ClosedHandles,
    _Out_ PULONG SkippedHandles)
{
    NTSTATUS status;
    PVOID snapshot = NULL;
    ULONG_PTR handleCount = 0;
    ULONG_PTR index;
    PUCHAR entryBase;
    UNICODE_STRING target;
    UNICODE_STRING volumeName;
    UNICODE_STRING relativePath;
    PFILE_OBJECT volumeFileObject = NULL;
    PDEVICE_OBJECT fsDevice = NULL;

    *TotalHandles = 0;
    *ClosedHandles = 0;
    *SkippedHandles = 0;

    if (NtPath == NULL || PathChars == 0 || PathChars > 0x7FFE)
    {
        return STATUS_INVALID_PARAMETER;
    }

    target.Buffer = (PWCH)NtPath;
    target.Length = (USHORT)(PathChars * sizeof(WCHAR));
    target.MaximumLength = (USHORT)(target.Length + sizeof(WCHAR));

    if (!WptSplitVolumePath(&target, &volumeName, &relativePath))
    {
        return STATUS_INVALID_PARAMETER;
    }

    // 必须拿到文件系统卷设备，否则同名相对路径可能误关其他卷上的文件
    status = WptGetVolumeFileSystemDevice(&volumeName, &volumeFileObject, &fsDevice);
    if (volumeFileObject != NULL)
    {
        ObDereferenceObject(volumeFileObject);
        volumeFileObject = NULL;
    }

    if (!NT_SUCCESS(status))
    {
        return status;
    }

    if (fsDevice == NULL)
    {
        return STATUS_NOT_SUPPORTED;
    }

    status = WptQueryHandleSnapshot(&snapshot, &handleCount);
    if (!NT_SUCCESS(status))
    {
        return status;
    }

    entryBase = (PUCHAR)snapshot + 2 * sizeof(ULONG_PTR);
    for (index = 0; index < handleCount; index++)
    {
        PWPT_SYSTEM_HANDLE_ENTRY entry =
            (PWPT_SYSTEM_HANDLE_ENTRY)(entryBase + index * sizeof(WPT_SYSTEM_HANDLE_ENTRY));
        PFILE_OBJECT fileObject;
        PEPROCESS owner = NULL;

        if (entry->Object == NULL || entry->HandleValue == 0
            || entry->UniqueProcessId == 0)
        {
            continue;
        }

        if (!NT_SUCCESS(ObReferenceObjectByPointer(
                entry->Object, 0, *IoFileObjectType, KernelMode)))
        {
            continue;
        }

        fileObject = (PFILE_OBJECT)entry->Object;
        if (fileObject->FileName.Buffer == NULL
            || fileObject->FileName.Length == 0
            || !WptUnicodeEqualsNoCase(&fileObject->FileName, &relativePath)
            || fileObject->Vpb == NULL
            || fileObject->Vpb->DeviceObject != fsDevice)
        {
            ObDereferenceObject(fileObject);
            continue;
        }

        (*TotalHandles)++;

        // 系统进程句柄（内核 / 缓存等）强行关闭风险高，只统计不处理
        if (entry->UniqueProcessId == 4)
        {
            (*SkippedHandles)++;
            ObDereferenceObject(fileObject);
            continue;
        }

        status = PsLookupProcessByProcessId((HANDLE)entry->UniqueProcessId, &owner);
        if (NT_SUCCESS(status))
        {
            status = WptCloseHandleInProcess(owner, entry->HandleValue);
            ObDereferenceObject(owner);

            if (NT_SUCCESS(status))
            {
                (*ClosedHandles)++;
            }
        }

        ObDereferenceObject(fileObject);
    }

    ExFreePoolWithTag(snapshot, WPT_POOL_TAG);
    return STATUS_SUCCESS;
}

// ------------------------------------------------------------------
// 文件保护（微过滤器，与原 WindowsPowerToolsFilter 合并）
//
// 设计原则：
//   1. 只保护用户显式加入的路径（文件或文件夹），其余操作一律放行；
//   2. 路径以 NT 设备路径保存（由用户态 QueryDosDevice 转换），前缀匹配、
//      大小写不敏感，受保护文件夹下的所有内容一并受保护；
//   3. 被保护的项目拒绝：删除、重命名、截断 / 扩容、写入、修改安全描述符、可写映射；
//   4. 取不到文件名等异常情况一律放行（失败开放），避免影响系统正常读写。
// ------------------------------------------------------------------

#define WPT_FILE_PATH_MAX_CHARS 1024UL
#define WPT_FILE_POOL_TAG       'FpWP'

// 每条保护项按位记录要拦截的操作（与用户态 FileFilterService.ProtectPermissions 一致）
#define WPT_FILE_PERM_READ      0x01UL
#define WPT_FILE_PERM_WRITE     0x02UL
#define WPT_FILE_PERM_DELETE    0x04UL
#define WPT_FILE_PERM_RENAME    0x08UL
#define WPT_FILE_PERM_ALL       (WPT_FILE_PERM_READ | WPT_FILE_PERM_WRITE | \
                                 WPT_FILE_PERM_DELETE | WPT_FILE_PERM_RENAME)

// 霸占请求里的「目标是目录」标记
#define WPT_FILE_FLAG_DIRECTORY 0x100UL

// 各权限位对应的打开访问掩码（按位组合后与 DesiredAccess 取交集判断）
#define WPT_FILE_READ_ACCESS    (FILE_READ_DATA | FILE_READ_EA | FILE_EXECUTE | \
                                 GENERIC_READ | GENERIC_ALL)
#define WPT_FILE_WRITE_ACCESS   (FILE_WRITE_DATA | FILE_APPEND_DATA | FILE_WRITE_EA | \
                                 FILE_WRITE_ATTRIBUTES | WRITE_DAC | WRITE_OWNER | \
                                 GENERIC_WRITE | GENERIC_ALL)
#define WPT_FILE_DELETE_ACCESS  (DELETE | FILE_DELETE_CHILD | GENERIC_ALL)

typedef struct _WPT_PROTECTED_PATH
{
    LIST_ENTRY ListEntry;
    UNICODE_STRING Path;
    ULONG Permissions;
} WPT_PROTECTED_PATH, *PWPT_PROTECTED_PATH;

// IOCTL 输入结构：PathChars 为不含结尾 '\0' 的字符数，Path 以 '\0' 结尾。
// 新版在路径前多一个 Permissions 字段；旧版（只有 PathChars）按全权限处理。
typedef struct _WPT_FILE_PATH_REQUEST
{
    ULONG PathChars;
    ULONG Permissions;
    WCHAR Path[1];
} WPT_FILE_PATH_REQUEST, *PWPT_FILE_PATH_REQUEST;

// 内核霸占请求：Permissions + IsDirectory + 路径
typedef struct _WPT_FILE_OCCUPY_REQUEST
{
    ULONG PathChars;
    ULONG Flags;
    WCHAR Path[1];
} WPT_FILE_OCCUPY_REQUEST, *PWPT_FILE_OCCUPY_REQUEST;

// 内核霸占项：驱动以受限共享模式常驻持有句柄，进程退出 / 取消保护时释放
typedef struct _WPT_OCCUPIED_FILE
{
    LIST_ENTRY ListEntry;
    UNICODE_STRING Path;
    HANDLE Handle;
    ULONG Permissions;
} WPT_OCCUPIED_FILE, *PWPT_OCCUPIED_FILE;

static PFLT_FILTER g_FileFilter;
static NTSTATUS g_FileFilterStatus;     // FltRegisterFilter / FltStartFiltering 的结果（诊断用）
static ERESOURCE g_FilePathLock;
static LIST_ENTRY g_FilePathList;
static LONG g_FilePathCount;
static BOOLEAN g_FilePathInitialized;
static ERESOURCE g_OccupyLock;
static LIST_ENTRY g_OccupyList;
static LONG g_OccupyCount;
static BOOLEAN g_OccupyInitialized;
static LONG g_CleanupDone;      // 统一清理只执行一次（卸载回调可能来自不同路径）

// fullPath 是否等于 prefix 或位于 prefix 之下（均按路径边界匹配）
static BOOLEAN WptFilePathMatches(
    _In_ PCUNICODE_STRING FullPath,
    _In_ PCUNICODE_STRING Prefix)
{
    if (Prefix->Length == 0 || Prefix->Length > FullPath->Length)
    {
        return FALSE;
    }

    if (!RtlPrefixUnicodeString((PUNICODE_STRING)Prefix, (PUNICODE_STRING)FullPath, TRUE))
    {
        return FALSE;
    }

    if (FullPath->Length == Prefix->Length)
    {
        return TRUE;
    }

    return FullPath->Buffer[Prefix->Length / sizeof(WCHAR)] == L'\\';
}

// 当前回调对应的文件命中的保护权限位（多条规则命中时取最具体的那条）；
// 未受保护或取不到文件名时返回 FALSE（失败开放，按未保护处理）
static BOOLEAN WptFileGetPermissions(
    _In_ PFLT_CALLBACK_DATA Data,
    _Out_ PULONG Permissions)
{
    NTSTATUS status;
    PFLT_FILE_NAME_INFORMATION info = NULL;
    BOOLEAN found = FALSE;
    ULONG bestLength = 0;

    *Permissions = 0;

    if (g_FileFilter == NULL)
    {
        return FALSE;
    }

    // 没有保护路径时直接放行，避免给全系统的写入操作增加路径查询开销
    if (InterlockedCompareExchange(&g_FilePathCount, 0, 0) == 0)
    {
        return FALSE;
    }

    status = FltGetFileNameInformation(
        Data, FLT_FILE_NAME_NORMALIZED | FLT_FILE_NAME_QUERY_DEFAULT, &info);
    if (!NT_SUCCESS(status))
    {
        return FALSE;
    }

    status = FltParseFileNameInformation(info);
    if (NT_SUCCESS(status))
    {
        PLIST_ENTRY entry;

        ExAcquireResourceSharedLite(&g_FilePathLock, TRUE);
        for (entry = g_FilePathList.Flink; entry != &g_FilePathList; entry = entry->Flink)
        {
            PWPT_PROTECTED_PATH item =
                CONTAINING_RECORD(entry, WPT_PROTECTED_PATH, ListEntry);
            if (WptFilePathMatches(&info->Name, &item->Path)
                && item->Path.Length >= bestLength)
            {
                bestLength = item->Path.Length;
                *Permissions = item->Permissions;
                found = TRUE;
            }
        }
        ExReleaseResourceLite(&g_FilePathLock);
    }

    FltReleaseFileNameInformation(info);
    return found;
}

// NT 路径（\Device\HarddiskVolumeX\...）是否命中保护列表。
// 驱动级删除不经过微过滤器，必须显式调用本函数检查，保证保护优先。
static BOOLEAN WptNtPathIsProtected(_In_ PCUNICODE_STRING FullPath)
{
    BOOLEAN found = FALSE;

    if (!g_FilePathInitialized
        || FullPath == NULL
        || FullPath->Length == 0
        || InterlockedCompareExchange(&g_FilePathCount, 0, 0) == 0)
    {
        return FALSE;
    }

    ExAcquireResourceSharedLite(&g_FilePathLock, TRUE);
    for (PLIST_ENTRY entry = g_FilePathList.Flink;
         entry != &g_FilePathList;
         entry = entry->Flink)
    {
        PWPT_PROTECTED_PATH item =
            CONTAINING_RECORD(entry, WPT_PROTECTED_PATH, ListEntry);
        if (WptFilePathMatches(FullPath, &item->Path))
        {
            found = TRUE;
            break;
        }
    }
    ExReleaseResourceLite(&g_FilePathLock);

    return found;
}

static NTSTATUS WptFileAddPathInternal(_In_ PCUNICODE_STRING Path, _In_ ULONG Permissions)
{
    ULONG chars;
    ULONG size;
    PWPT_PROTECTED_PATH item;

    chars = Path->Length / sizeof(WCHAR);
    if (chars == 0 || chars > WPT_FILE_PATH_MAX_CHARS || Path->Buffer[0] != L'\\')
    {
        return STATUS_INVALID_PARAMETER;
    }

    // 权限位为 0 等于不拦截任何操作，没有意义
    Permissions &= WPT_FILE_PERM_ALL;
    if (Permissions == 0)
    {
        return STATUS_INVALID_PARAMETER;
    }

    size = sizeof(WPT_PROTECTED_PATH) + (chars + 1) * sizeof(WCHAR);
    item = (PWPT_PROTECTED_PATH)ExAllocatePoolUninitialized(
        NonPagedPoolNx, size, WPT_FILE_POOL_TAG);
    if (item == NULL)
    {
        return STATUS_INSUFFICIENT_RESOURCES;
    }

    RtlZeroMemory(item, size);
    item->Path.Buffer = (PWCH)(item + 1);
    item->Path.Length = (USHORT)(chars * sizeof(WCHAR));
    item->Path.MaximumLength = (USHORT)((chars + 1) * sizeof(WCHAR));
    RtlCopyMemory(item->Path.Buffer, Path->Buffer, chars * sizeof(WCHAR));
    item->Path.Buffer[chars] = UNICODE_NULL;
    item->Permissions = Permissions;

    ExAcquireResourceExclusiveLite(&g_FilePathLock, TRUE);

    // 已存在（大小写不敏感）时更新权限位，不重复加入
    for (PLIST_ENTRY entry = g_FilePathList.Flink;
         entry != &g_FilePathList;
         entry = entry->Flink)
    {
        PWPT_PROTECTED_PATH existing =
            CONTAINING_RECORD(entry, WPT_PROTECTED_PATH, ListEntry);
        if (RtlEqualUnicodeString(&existing->Path, &item->Path, TRUE))
        {
            existing->Permissions = Permissions;
            ExReleaseResourceLite(&g_FilePathLock);
            ExFreePoolWithTag(item, WPT_FILE_POOL_TAG);
            return STATUS_SUCCESS;
        }
    }

    InsertTailList(&g_FilePathList, &item->ListEntry);
    InterlockedIncrement(&g_FilePathCount);
    ExReleaseResourceLite(&g_FilePathLock);

    return STATUS_SUCCESS;
}

static NTSTATUS WptFileRemovePathInternal(_In_ PCUNICODE_STRING Path)
{
    PWPT_PROTECTED_PATH found = NULL;

    ExAcquireResourceExclusiveLite(&g_FilePathLock, TRUE);
    for (PLIST_ENTRY entry = g_FilePathList.Flink;
         entry != &g_FilePathList;
         entry = entry->Flink)
    {
        PWPT_PROTECTED_PATH item =
            CONTAINING_RECORD(entry, WPT_PROTECTED_PATH, ListEntry);
        if (RtlEqualUnicodeString(&item->Path, Path, TRUE))
        {
            RemoveEntryList(&item->ListEntry);
            InterlockedDecrement(&g_FilePathCount);
            found = item;
            break;
        }
    }
    ExReleaseResourceLite(&g_FilePathLock);

    if (found == NULL)
    {
        return STATUS_NOT_FOUND;
    }

    ExFreePoolWithTag(found, WPT_FILE_POOL_TAG);
    return STATUS_SUCCESS;
}

static VOID WptFileClearPathsInternal(VOID)
{
    LIST_ENTRY removed;

    if (!g_FilePathInitialized)
    {
        return;
    }

    InitializeListHead(&removed);

    ExAcquireResourceExclusiveLite(&g_FilePathLock, TRUE);
    while (!IsListEmpty(&g_FilePathList))
    {
        PLIST_ENTRY entry = RemoveHeadList(&g_FilePathList);
        InsertTailList(&removed, entry);
    }
    g_FilePathCount = 0;
    ExReleaseResourceLite(&g_FilePathLock);

    while (!IsListEmpty(&removed))
    {
        PLIST_ENTRY entry = RemoveHeadList(&removed);
        PWPT_PROTECTED_PATH item = CONTAINING_RECORD(entry, WPT_PROTECTED_PATH, ListEntry);
        ExFreePoolWithTag(item, WPT_FILE_POOL_TAG);
    }
}

// ------------------------------------------------------------------
// 内核霸占：以受限共享模式常驻持有文件 / 目录句柄
//
// 设计原则：
//   1. 只处理用户显式加入的路径；句柄由驱动打开并常驻持有，
//      用户态进程退出不会释放，直到取消霸占、清除全部或驱动卸载；
//   2. 共享模式按权限位收缩：去掉某一位对应的 FILE_SHARE_*，
//      其他进程再申请该操作时被系统直接拒绝（STATUS_SHARING_VIOLATION）；
//   3. 打开失败（已被其他程序以冲突方式占用等）如实返回错误，由用户态提示。
// ------------------------------------------------------------------

#define WPT_OCCUPY_MAX          256UL
#define WPT_OCCUPY_POOL_TAG     'OcWP'

// 以受限共享模式打开目标；Permissions 中置位的操作不授予他人共享
static NTSTATUS WptOccupyOpenHandle(
    _In_ PCUNICODE_STRING Path,
    _In_ ULONG Permissions,
    _In_ BOOLEAN IsDirectory,
    _Out_ PHANDLE Handle)
{
    OBJECT_ATTRIBUTES attributes;
    IO_STATUS_BLOCK statusBlock;
    ACCESS_MASK shareAccess = FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE;
    ULONG createOptions = FILE_OPEN_REPARSE_POINT;

    *Handle = NULL;

    if ((Permissions & WPT_FILE_PERM_READ) != 0)
    {
        shareAccess &= ~FILE_SHARE_READ;
    }
    if ((Permissions & WPT_FILE_PERM_WRITE) != 0)
    {
        shareAccess &= ~FILE_SHARE_WRITE;
    }
    if ((Permissions & (WPT_FILE_PERM_DELETE | WPT_FILE_PERM_RENAME)) != 0)
    {
        shareAccess &= ~FILE_SHARE_DELETE;
    }

    createOptions |= IsDirectory ? FILE_DIRECTORY_FILE : FILE_NON_DIRECTORY_FILE;

    InitializeObjectAttributes(
        &attributes,
        (PUNICODE_STRING)Path,
        OBJ_KERNEL_HANDLE | OBJ_CASE_INSENSITIVE,
        NULL,
        NULL);

    // 必须请求真实的数据访问权限：只请求 FILE_READ_ATTRIBUTES 等元数据权限时，
    // 文件系统不会把该句柄纳入共享冲突判定，霸占就形同虚设。
    return ZwCreateFile(
        Handle,
        FILE_READ_DATA | FILE_READ_ATTRIBUTES | SYNCHRONIZE,
        &attributes,
        &statusBlock,
        NULL,
        FILE_ATTRIBUTE_NORMAL,
        shareAccess,
        FILE_OPEN,
        createOptions,
        NULL,
        0);
}

// 路径是否已在霸占列表中（调用方需持有 g_OccupyLock）
static PWPT_OCCUPIED_FILE WptOccupyFind(_In_ PCUNICODE_STRING Path)
{
    for (PLIST_ENTRY entry = g_OccupyList.Flink;
         entry != &g_OccupyList;
         entry = entry->Flink)
    {
        PWPT_OCCUPIED_FILE item =
            CONTAINING_RECORD(entry, WPT_OCCUPIED_FILE, ListEntry);
        if (RtlEqualUnicodeString(&item->Path, Path, TRUE))
        {
            return item;
        }
    }

    return NULL;
}

static NTSTATUS WptOccupyAddInternal(
    _In_ PCUNICODE_STRING Path,
    _In_ ULONG Permissions,
    _In_ BOOLEAN IsDirectory)
{
    NTSTATUS status;
    HANDLE handle = NULL;
    ULONG chars;
    ULONG size;
    PWPT_OCCUPIED_FILE item;
    PWPT_OCCUPIED_FILE replaced = NULL;

    chars = Path->Length / sizeof(WCHAR);
    if (chars == 0 || chars > WPT_FILE_PATH_MAX_CHARS || Path->Buffer[0] != L'\\')
    {
        return STATUS_INVALID_PARAMETER;
    }

    Permissions &= WPT_FILE_PERM_ALL;
    if (Permissions == 0)
    {
        return STATUS_INVALID_PARAMETER;
    }

    if (!g_OccupyInitialized)
    {
        return STATUS_NOT_SUPPORTED;
    }

    // 先打开句柄再上锁：打开过程会经过本驱动的 PreCreate 回调，避免持锁递归
    status = WptOccupyOpenHandle(Path, Permissions, IsDirectory, &handle);
    if (!NT_SUCCESS(status))
    {
        return status;
    }

    size = sizeof(WPT_OCCUPIED_FILE) + (chars + 1) * sizeof(WCHAR);
    item = (PWPT_OCCUPIED_FILE)ExAllocatePoolUninitialized(
        NonPagedPoolNx, size, WPT_OCCUPY_POOL_TAG);
    if (item == NULL)
    {
        ZwClose(handle);
        return STATUS_INSUFFICIENT_RESOURCES;
    }

    RtlZeroMemory(item, size);
    item->Path.Buffer = (PWCH)(item + 1);
    item->Path.Length = (USHORT)(chars * sizeof(WCHAR));
    item->Path.MaximumLength = (USHORT)((chars + 1) * sizeof(WCHAR));
    RtlCopyMemory(item->Path.Buffer, Path->Buffer, chars * sizeof(WCHAR));
    item->Path.Buffer[chars] = UNICODE_NULL;
    item->Handle = handle;
    item->Permissions = Permissions;

    ExAcquireResourceExclusiveLite(&g_OccupyLock, TRUE);

    // 同一路径重复霸占：先摘除旧项，插入新项后再关闭旧句柄（避免持锁关闭）
    replaced = WptOccupyFind(Path);
    if (replaced != NULL)
    {
        RemoveEntryList(&replaced->ListEntry);
        InterlockedDecrement(&g_OccupyCount);
    }
    else if (InterlockedCompareExchange(&g_OccupyCount, 0, 0) >= (LONG)WPT_OCCUPY_MAX)
    {
        ExReleaseResourceLite(&g_OccupyLock);
        ZwClose(handle);
        ExFreePoolWithTag(item, WPT_OCCUPY_POOL_TAG);
        return STATUS_QUOTA_EXCEEDED;
    }

    InsertTailList(&g_OccupyList, &item->ListEntry);
    InterlockedIncrement(&g_OccupyCount);
    ExReleaseResourceLite(&g_OccupyLock);

    if (replaced != NULL)
    {
        if (replaced->Handle != NULL)
        {
            ZwClose(replaced->Handle);
        }

        ExFreePoolWithTag(replaced, WPT_OCCUPY_POOL_TAG);
    }

    return STATUS_SUCCESS;
}

static NTSTATUS WptOccupyRemoveInternal(_In_ PCUNICODE_STRING Path)
{
    PWPT_OCCUPIED_FILE found;

    if (!g_OccupyInitialized)
    {
        return STATUS_NOT_FOUND;
    }

    ExAcquireResourceExclusiveLite(&g_OccupyLock, TRUE);
    found = WptOccupyFind(Path);
    if (found != NULL)
    {
        RemoveEntryList(&found->ListEntry);
        InterlockedDecrement(&g_OccupyCount);
    }
    ExReleaseResourceLite(&g_OccupyLock);

    if (found == NULL)
    {
        return STATUS_NOT_FOUND;
    }

    if (found->Handle != NULL)
    {
        ZwClose(found->Handle);
    }

    ExFreePoolWithTag(found, WPT_OCCUPY_POOL_TAG);
    return STATUS_SUCCESS;
}

static VOID WptOccupyClearInternal(VOID)
{
    LIST_ENTRY removed;

    if (!g_OccupyInitialized)
    {
        return;
    }

    InitializeListHead(&removed);

    ExAcquireResourceExclusiveLite(&g_OccupyLock, TRUE);
    while (!IsListEmpty(&g_OccupyList))
    {
        InsertTailList(&removed, RemoveHeadList(&g_OccupyList));
    }
    g_OccupyCount = 0;
    ExReleaseResourceLite(&g_OccupyLock);

    while (!IsListEmpty(&removed))
    {
        PWPT_OCCUPIED_FILE item = CONTAINING_RECORD(
            RemoveHeadList(&removed), WPT_OCCUPIED_FILE, ListEntry);
        if (item->Handle != NULL)
        {
            ZwClose(item->Handle);
        }

        ExFreePoolWithTag(item, WPT_OCCUPY_POOL_TAG);
    }
}

// 勒索病毒防护清理（实现见「勒索病毒防护」段）
static VOID WptRwCleanup(VOID);

// 统一清理：注销微过滤器、删除设备、清空进程保护列表与文件保护路径。
// 无论卸载来自 FilterUnloadCallback（微过滤器已注册）还是 WptDriverUnload
// （微过滤器注册失败）都走这里，且只真正执行一次。
static VOID WptCleanupAll(VOID)
{
    KIRQL irql;
    PVOID registration;
    UNICODE_STRING symbolicLink;

    if (InterlockedExchange(&g_CleanupDone, 1) != 0)
    {
        return;
    }

    // 1) 先注销微过滤器：之后不会再有回调访问路径列表
    if (g_FileFilter != NULL)
    {
        FltUnregisterFilter(g_FileFilter);
        g_FileFilter = NULL;
    }

    // 2) 释放文件保护路径与资源
    if (g_FilePathInitialized)
    {
        WptFileClearPathsInternal();
        ExDeleteResourceLite(&g_FilePathLock);
        g_FilePathInitialized = FALSE;
    }

    // 2.1) 关闭内核霸占的常驻句柄（否则卸载后仍会挡住文件）
    if (g_OccupyInitialized)
    {
        WptOccupyClearInternal();
        ExDeleteResourceLite(&g_OccupyLock);
        g_OccupyInitialized = FALSE;
    }

    // 2.2) 释放勒索病毒防护的诱饵列表与事件统计
    WptRwCleanup();

    // 3) 删除符号链接与设备
    RtlInitUnicodeString(&symbolicLink, WPT_SYMBOLIC_LINK);
    IoDeleteSymbolicLink(&symbolicLink);

    // 4) 清空进程 / 线程保护列表并注销 Ob 回调（ObUnRegisterCallbacks 需 PASSIVE_LEVEL）
    KeAcquireSpinLock(&g_ProtectLock, &irql);
    while (!IsListEmpty(&g_ProtectedList))
    {
        PLIST_ENTRY entry = RemoveHeadList(&g_ProtectedList);
        ExFreePoolWithTag(
            CONTAINING_RECORD(entry, WPT_PROTECTED_PID, Link), WPT_POOL_TAG);
    }
    while (!IsListEmpty(&g_ProtectedThreadList))
    {
        PLIST_ENTRY entry = RemoveHeadList(&g_ProtectedThreadList);
        ExFreePoolWithTag(
            CONTAINING_RECORD(entry, WPT_PROTECTED_TID, Link), WPT_POOL_TAG);
    }
    g_ProtectedCount = 0;
    g_ProtectedThreadCount = 0;
    registration = g_ObRegistration;
    g_ObRegistration = NULL;
    KeReleaseSpinLock(&g_ProtectLock, irql);

    if (registration != NULL)
    {
        ObUnRegisterCallbacks(registration);
    }

    if (g_DeviceObject != NULL)
    {
        IoDeleteDevice(g_DeviceObject);
        g_DeviceObject = NULL;
    }
}

// ------------------------------------------------------------------
// 文件保护回调
// ------------------------------------------------------------------

// 勒索病毒防护的诱饵监控（实现见文件末尾「勒索病毒防护」段）
static VOID WptRwObserve(_In_ PFLT_CALLBACK_DATA Data);
static VOID WptRwObserveCreate(_In_ PFLT_CALLBACK_DATA Data);

static FLT_PREOP_CALLBACK_STATUS WptFileDeny(_Inout_ PFLT_CALLBACK_DATA Data)
{
    Data->IoStatus.Status = STATUS_ACCESS_DENIED;
    Data->IoStatus.Information = 0;
    return FLT_PREOP_COMPLETE;
}

// 打开：按保护项权限位拒绝读 / 写 / 删除意图的打开请求
static FLT_PREOP_CALLBACK_STATUS WptFilePreCreate(
    _Inout_ PFLT_CALLBACK_DATA Data,
    _In_ PCFLT_RELATED_OBJECTS FltObjects,
    _Flt_CompletionContext_Outptr_ PVOID *CompletionContext)
{
    ACCESS_MASK desiredAccess;
    ACCESS_MASK blocked = 0;
    ULONG options;
    ULONG permissions = 0;

    UNREFERENCED_PARAMETER(FltObjects);
    UNREFERENCED_PARAMETER(CompletionContext);

    if (Data->Iopb->Parameters.Create.SecurityContext == NULL)
    {
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }

    desiredAccess = Data->Iopb->Parameters.Create.SecurityContext->DesiredAccess;
    options = Data->Iopb->Parameters.Create.Options;

    // 勒索防护：删除诱饵后重新创建同名文件、或创建同名多后缀衍生文件时记录事件
    {
        ULONG disposition = options & 0x00FFFFFFUL;
        if (disposition == FILE_CREATE
            || disposition == FILE_OVERWRITE
            || disposition == FILE_OVERWRITE_IF
            || (desiredAccess & (FILE_WRITE_DATA | FILE_APPEND_DATA)) != 0)
        {
            WptRwObserveCreate(Data);
        }
    }

    if (!WptFileGetPermissions(Data, &permissions))
    {
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }

    if ((permissions & WPT_FILE_PERM_READ) != 0)
    {
        blocked |= WPT_FILE_READ_ACCESS;
    }
    if ((permissions & WPT_FILE_PERM_WRITE) != 0)
    {
        blocked |= WPT_FILE_WRITE_ACCESS;
    }
    if ((permissions & WPT_FILE_PERM_DELETE) != 0)
    {
        blocked |= WPT_FILE_DELETE_ACCESS;
    }

    if ((desiredAccess & blocked) != 0
        || ((options & FILE_DELETE_ON_CLOSE) != 0
            && (permissions & WPT_FILE_PERM_DELETE) != 0))
    {
        return WptFileDeny(Data);
    }

    return FLT_PREOP_SUCCESS_NO_CALLBACK;
}

// 写入：保护项开启「禁止写」时拒绝（含其子文件）
static FLT_PREOP_CALLBACK_STATUS WptFilePreWrite(
    _Inout_ PFLT_CALLBACK_DATA Data,
    _In_ PCFLT_RELATED_OBJECTS FltObjects,
    _Flt_CompletionContext_Outptr_ PVOID *CompletionContext)
{
    ULONG permissions = 0;

    UNREFERENCED_PARAMETER(FltObjects);
    UNREFERENCED_PARAMETER(CompletionContext);

    // 分页 I/O 必须放行，否则内存管理器刷新受保护文件会失败，可能损坏数据甚至蓝屏。
    if ((Data->Iopb->IrpFlags & IRP_PAGING_IO) != 0)
    {
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }

    // 勒索病毒防护：诱饵文件被写入时记录事件（放行，交给判定逻辑）
    WptRwObserve(Data);

    if (!WptFileGetPermissions(Data, &permissions)
        || (permissions & WPT_FILE_PERM_WRITE) == 0)
    {
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }

    return WptFileDeny(Data);
}

// 设置文件信息：按删除 / 重命名 / 改内容三类权限分别拒绝
static FLT_PREOP_CALLBACK_STATUS WptFilePreSetInformation(
    _Inout_ PFLT_CALLBACK_DATA Data,
    _In_ PCFLT_RELATED_OBJECTS FltObjects,
    _Flt_CompletionContext_Outptr_ PVOID *CompletionContext)
{
    ULONG needed;
    ULONG permissions = 0;

    UNREFERENCED_PARAMETER(FltObjects);
    UNREFERENCED_PARAMETER(CompletionContext);

    // 勒索病毒防护：诱饵文件被重命名时记录事件（放行，交给判定逻辑）
    if (Data->Iopb->Parameters.SetFileInformation.FileInformationClass == FileRenameInformation
        || Data->Iopb->Parameters.SetFileInformation.FileInformationClass == FileRenameInformationEx)
    {
        WptRwObserve(Data);
    }
    else if (Data->Iopb->Parameters.SetFileInformation.FileInformationClass == FileDispositionInformation
        || Data->Iopb->Parameters.SetFileInformation.FileInformationClass == FileDispositionInformationEx)
    {
        // 删除诱饵：计入额外事件，与随后的重建 / 改名合并判定
        WptRwObserveCreate(Data);
    }

    switch (Data->Iopb->Parameters.SetFileInformation.FileInformationClass)
    {
    case FileDispositionInformation:
    case FileDispositionInformationEx:
        needed = WPT_FILE_PERM_DELETE;
        break;

    case FileRenameInformation:
    case FileRenameInformationEx:
        needed = WPT_FILE_PERM_RENAME;
        break;

    case FileLinkInformation:
    case FileLinkInformationEx:
    case FileShortNameInformation:
    case FileEndOfFileInformation:
    case FileAllocationInformation:
    case FileValidDataLengthInformation:
    case FileBasicInformation:
        needed = WPT_FILE_PERM_WRITE;
        break;

    default:
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }

    if (!WptFileGetPermissions(Data, &permissions)
        || (permissions & needed) == 0)
    {
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }

    return WptFileDeny(Data);
}

// 修改安全描述符：按「禁止写」处理
static FLT_PREOP_CALLBACK_STATUS WptFilePreSetSecurity(
    _Inout_ PFLT_CALLBACK_DATA Data,
    _In_ PCFLT_RELATED_OBJECTS FltObjects,
    _Flt_CompletionContext_Outptr_ PVOID *CompletionContext)
{
    ULONG permissions = 0;

    UNREFERENCED_PARAMETER(FltObjects);
    UNREFERENCED_PARAMETER(CompletionContext);

    if (!WptFileGetPermissions(Data, &permissions)
        || (permissions & WPT_FILE_PERM_WRITE) == 0)
    {
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }

    return WptFileDeny(Data);
}

// 可写内存映射：禁止写时拒绝（否则绕过 IRP_MJ_WRITE 直接改写文件内容）
static FLT_PREOP_CALLBACK_STATUS WptFilePreAcquireForModWrite(
    _Inout_ PFLT_CALLBACK_DATA Data,
    _In_ PCFLT_RELATED_OBJECTS FltObjects,
    _Flt_CompletionContext_Outptr_ PVOID *CompletionContext)
{
    ULONG permissions = 0;

    UNREFERENCED_PARAMETER(FltObjects);
    UNREFERENCED_PARAMETER(CompletionContext);

    if (!WptFileGetPermissions(Data, &permissions)
        || (permissions & WPT_FILE_PERM_WRITE) == 0)
    {
        return FLT_PREOP_SUCCESS_NO_CALLBACK;
    }

    return WptFileDeny(Data);
}

static const FLT_OPERATION_REGISTRATION g_FileCallbacks[] =
{
    { IRP_MJ_CREATE, 0, WptFilePreCreate, NULL },
    { IRP_MJ_WRITE, 0, WptFilePreWrite, NULL },
    { IRP_MJ_SET_INFORMATION, 0, WptFilePreSetInformation, NULL },
    { IRP_MJ_SET_SECURITY, 0, WptFilePreSetSecurity, NULL },
    { IRP_MJ_ACQUIRE_FOR_MOD_WRITE, 0, WptFilePreAcquireForModWrite, NULL },
    { IRP_MJ_OPERATION_END, 0, NULL, NULL }
};

static NTSTATUS WptFileInstanceSetup(
    _In_ PCFLT_RELATED_OBJECTS FltObjects,
    _In_ FLT_INSTANCE_SETUP_FLAGS Flags,
    _In_ DEVICE_TYPE VolumeDeviceType,
    _In_ FLT_FILESYSTEM_TYPE VolumeFilesystemType)
{
    UNREFERENCED_PARAMETER(FltObjects);
    UNREFERENCED_PARAMETER(Flags);

    // 只挂载到真实文件系统：RAW 卷、内存盘等不挂载，避免影响系统启动
    if (VolumeFilesystemType == FLT_FSTYPE_RAW)
    {
        return STATUS_FLT_DO_NOT_ATTACH;
    }

    UNREFERENCED_PARAMETER(VolumeDeviceType);
    return STATUS_SUCCESS;
}

static NTSTATUS WptFileInstanceQueryTeardown(
    _In_ PCFLT_RELATED_OBJECTS FltObjects,
    _In_ FLT_INSTANCE_QUERY_TEARDOWN_FLAGS Flags)
{
    UNREFERENCED_PARAMETER(FltObjects);
    UNREFERENCED_PARAMETER(Flags);
    return STATUS_SUCCESS;
}

// 微过滤器卸载：FltMgr 接管驱动卸载后，本回调负责全部清理
static NTSTATUS WptFileFilterUnload(_In_ FLT_FILTER_UNLOAD_FLAGS Flags)
{
    UNREFERENCED_PARAMETER(Flags);

    WptCleanupAll();
    return STATUS_SUCCESS;
}

static const FLT_REGISTRATION g_FileRegistration =
{
    sizeof(FLT_REGISTRATION),
    FLT_REGISTRATION_VERSION,
    0,
    NULL,
    g_FileCallbacks,
    WptFileFilterUnload,
    WptFileInstanceSetup,
    WptFileInstanceQueryTeardown,
    NULL,
    NULL
};

// ------------------------------------------------------------------
// 微过滤器实例注册表：驱动加载时自行创建
//
// FltRegisterFilter 依赖服务键下的 Instances\DefaultInstance 与 Altitude；
// 这些值通常由 INF 或用户态在启动服务前写入。这里在 DriverEntry 中再补齐一次，
// 保证即使服务是手工 sc create 注册（没有走 INF）也能直接挂载微过滤器。
// ------------------------------------------------------------------

#define WPT_FILTER_REG_SERVICE_PATH \
    L"\\Registry\\Machine\\SYSTEM\\CurrentControlSet\\Services\\WindowsPowerToolsDriver"
#define WPT_FILTER_REG_INSTANCES_PATH \
    WPT_FILTER_REG_SERVICE_PATH L"\\Instances"
#define WPT_FILTER_REG_INSTANCE_PATH \
    WPT_FILTER_REG_INSTANCES_PATH L"\\WindowsPowerTools Instance"
#define WPT_FILTER_INSTANCE_NAME    L"WindowsPowerTools Instance"
#define WPT_FILTER_ALTITUDE         L"370039"

// 打开（不存在则创建）注册表键，只需要写值权限
static NTSTATUS WptCreateKeyForSet(_In_ PCWSTR Path, _Out_ PHANDLE Key)
{
    UNICODE_STRING name;
    OBJECT_ATTRIBUTES attributes;
    ULONG disposition = 0;

    RtlInitUnicodeString(&name, Path);
    InitializeObjectAttributes(
        &attributes, &name, OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE, NULL, NULL);

    return ZwCreateKey(
        Key, KEY_SET_VALUE, &attributes, 0, NULL, REG_OPTION_NON_VOLATILE, &disposition);
}

static NTSTATUS WptSetKeyString(_In_ HANDLE Key, _In_ PCWSTR ValueName, _In_ PCWSTR Value)
{
    UNICODE_STRING name;
    UNICODE_STRING data;

    RtlInitUnicodeString(&name, ValueName);
    RtlInitUnicodeString(&data, Value);

    // REG_SZ 需要包含结尾 NUL
    return ZwSetValueKey(Key, &name, 0, REG_SZ, data.Buffer, data.Length + sizeof(WCHAR));
}

static NTSTATUS WptSetKeyDword(_In_ HANDLE Key, _In_ PCWSTR ValueName, _In_ ULONG Value)
{
    UNICODE_STRING name;
    RtlInitUnicodeString(&name, ValueName);

    return ZwSetValueKey(Key, &name, 0, REG_DWORD, &Value, sizeof(Value));
}

// 写入微过滤器实例信息（Instances\DefaultInstance + 实例 Altitude/Flags）
static void WptEnsureFilterInstanceRegistry(void)
{
    HANDLE serviceKey = NULL;
    HANDLE instancesKey = NULL;
    HANDLE instanceKey = NULL;

    if (!NT_SUCCESS(WptCreateKeyForSet(WPT_FILTER_REG_SERVICE_PATH, &serviceKey)))
    {
        return;
    }

    if (NT_SUCCESS(WptCreateKeyForSet(WPT_FILTER_REG_INSTANCES_PATH, &instancesKey)))
    {
        WptSetKeyString(instancesKey, L"DefaultInstance", WPT_FILTER_INSTANCE_NAME);
        ZwClose(instancesKey);
    }

    if (NT_SUCCESS(WptCreateKeyForSet(WPT_FILTER_REG_INSTANCE_PATH, &instanceKey)))
    {
        WptSetKeyString(instanceKey, L"Altitude", WPT_FILTER_ALTITUDE);
        WptSetKeyDword(instanceKey, L"Flags", 0);
        ZwClose(instanceKey);
    }

    // 与 WDK 微过滤器示例保持一致（支持的特性位）
    WptSetKeyDword(serviceKey, L"SupportedFeatures", 3);
    ZwClose(serviceKey);
}

// 注册并启动微过滤器；失败时返回错误码，由调用方决定是否继续（不影响进程管理）
static NTSTATUS WptFileRegisterFilter(_In_ PDRIVER_OBJECT DriverObject)
{
    NTSTATUS status;

    status = FltRegisterFilter(DriverObject, &g_FileRegistration, &g_FileFilter);
    if (!NT_SUCCESS(status))
    {
        g_FileFilter = NULL;
        // FltRegisterFilter 可能已接管 DriverUnload，失败后恢复本驱动的卸载例程
        DriverObject->DriverUnload = WptDriverUnload;
        return status;
    }

    status = FltStartFiltering(g_FileFilter);
    if (!NT_SUCCESS(status))
    {
        FltUnregisterFilter(g_FileFilter);
        g_FileFilter = NULL;
        // 注销过滤器后恢复卸载例程，保证 SCM 停止服务时仍会删除设备与清理列表
        DriverObject->DriverUnload = WptDriverUnload;
        return status;
    }

    return STATUS_SUCCESS;
}

// 解析文件保护路径 IOCTL 的输入：
//   新版 = PathChars + Permissions + 以 '\0' 结尾的路径；
//   旧版 = PathChars + 以 '\0' 结尾的路径（按全权限处理，兼容旧用户态）。
static NTSTATUS WptFileHandlePathRequest(
    _In_opt_ PVOID Buffer,
    _In_ ULONG InputLength,
    _In_ BOOLEAN Add)
{
    PWPT_FILE_PATH_REQUEST request;
    PWCH pathBuffer;
    UNICODE_STRING path;
    ULONG chars;
    ULONG permissions = WPT_FILE_PERM_ALL;

    if (Buffer == NULL || InputLength < sizeof(ULONG))
    {
        return STATUS_BUFFER_TOO_SMALL;
    }

    request = (PWPT_FILE_PATH_REQUEST)Buffer;
    chars = request->PathChars;

    if (chars == 0 || chars > WPT_FILE_PATH_MAX_CHARS)
    {
        return STATUS_INVALID_PARAMETER;
    }

    // 先按长度判断格式，避免读到输入缓冲区之外（METHOD_BUFFERED 按输入长度分配）
    if (InputLength >= (ULONG)FIELD_OFFSET(WPT_FILE_PATH_REQUEST, Path)
            + (chars + 1) * (ULONG)sizeof(WCHAR)
        && request->Path[chars] == UNICODE_NULL)
    {
        permissions = request->Permissions;
        pathBuffer = request->Path;
    }
    else if (InputLength >= (ULONG)FIELD_OFFSET(WPT_FILE_PATH_REQUEST, Permissions)
            + (chars + 1) * (ULONG)sizeof(WCHAR))
    {
        pathBuffer = (PWCH)((PUCHAR)Buffer
            + FIELD_OFFSET(WPT_FILE_PATH_REQUEST, Permissions));
        if (pathBuffer[chars] != UNICODE_NULL)
        {
            return STATUS_INVALID_PARAMETER;
        }
    }
    else
    {
        return STATUS_BUFFER_TOO_SMALL;
    }

    path.Buffer = pathBuffer;
    path.Length = (USHORT)(chars * sizeof(WCHAR));
    path.MaximumLength = path.Length;

    return Add
        ? WptFileAddPathInternal(&path, permissions)
        : WptFileRemovePathInternal(&path);
}

// 解析「内核霸占 / 释放」IOCTL 的输入（PathChars + Flags + 以 '\0' 结尾的路径）
static NTSTATUS WptFileHandleOccupyRequest(
    _In_opt_ PVOID Buffer,
    _In_ ULONG InputLength,
    _In_ BOOLEAN Occupy)
{
    PWPT_FILE_OCCUPY_REQUEST request;
    UNICODE_STRING path;
    ULONG chars;
    ULONG headerSize = (ULONG)FIELD_OFFSET(WPT_FILE_OCCUPY_REQUEST, Path);

    if (Buffer == NULL || InputLength < headerSize)
    {
        return STATUS_BUFFER_TOO_SMALL;
    }

    request = (PWPT_FILE_OCCUPY_REQUEST)Buffer;
    chars = request->PathChars;

    if (chars == 0 || chars > WPT_FILE_PATH_MAX_CHARS)
    {
        return STATUS_INVALID_PARAMETER;
    }

    if (InputLength < headerSize + (chars + 1) * (ULONG)sizeof(WCHAR)
        || request->Path[chars] != UNICODE_NULL)
    {
        return STATUS_BUFFER_TOO_SMALL;
    }

    path.Buffer = request->Path;
    path.Length = (USHORT)(chars * sizeof(WCHAR));
    path.MaximumLength = path.Length;

    return Occupy
        ? WptOccupyAddInternal(
            &path,
            request->Flags,
            (request->Flags & WPT_FILE_FLAG_DIRECTORY) != 0)
        : WptOccupyRemoveInternal(&path);
}

// ------------------------------------------------------------------
// 勒索病毒防护（诱饵文件监控）
//
// 设计原则：
//   1. 用户态在桌面 / 图片 / 文档 / 非 C 盘根目录放置若干隐藏诱饵文件，
//      并通过 IOCTL 把 NT 路径登记到本驱动；
//   2. 微过滤器在写入、重命名诱饵文件时记录事件（按进程统计）；
//   3. 同一进程 2 秒内波及 2 个不同诱饵文件，立即判定为疑似勒索：
//      先由系统工作线程暂停该进程，再把告警放入队列供用户态轮询；
//   4. 用户态放行（解冻 + 释放记录）或拦截（结束进程）；
//   5. 监控关闭 / 驱动卸载时清空诱饵列表与事件，不影响文件保护逻辑。
// ------------------------------------------------------------------

#define WPT_RW_MAX_BAITS        64UL
#define WPT_RW_MAX_TRACKS       32UL
#define WPT_RW_ALERT_QUEUE      16UL
#define WPT_RW_WINDOW_100NS     20000000LL    // 2 秒（100ns 单位）
#define WPT_RW_THRESHOLD        2UL           // 达到 2 个不同诱饵文件即判定
#define WPT_RW_POOL_TAG         'RwWP'

// 开关与忽略进程（用户态自身 PID 不参与统计）
typedef struct _WPT_RW_CONFIG_REQUEST
{
    ULONG Enabled;
    ULONG IgnoreProcessId;
} WPT_RW_CONFIG_REQUEST, *PWPT_RW_CONFIG_REQUEST;

// 轮询输出：Present=0 表示当前没有告警
typedef struct _WPT_RW_ALERT
{
    ULONG Present;
    ULONG ProcessId;
    ULONG EventCount;
    ULONG Reserved;
    LONGLONG FirstTick;
    LONGLONG LastTick;
} WPT_RW_ALERT, *PWPT_RW_ALERT;

C_ASSERT(sizeof(WPT_RW_ALERT) == 32);

// 每个进程一组的 2 秒窗口统计（64 位掩码，最多 64 个诱饵）
typedef struct _WPT_RW_TRACK
{
    ULONG ProcessId;
    ULONG Alerted;
    LONGLONG WindowStart;
    LONGLONG FirstTick;
    LONGLONG LastTick;
    ULONGLONG Mask;
    ULONG ExtraCount;   // 删除 / 重新创建（同名多后缀）等额外事件
} WPT_RW_TRACK, *PWPT_RW_TRACK;

typedef struct _WPT_RW_ALERT_ENTRY
{
    ULONG ProcessId;
    ULONG EventCount;
    LONGLONG FirstTick;
    LONGLONG LastTick;
} WPT_RW_ALERT_ENTRY, *PWPT_RW_ALERT_ENTRY;

// 暂停进程的工作项（诱饵回调运行在目标进程上下文，不能就地挂起自己）
typedef struct _WPT_RW_WORK_ITEM
{
    WORK_QUEUE_ITEM Item;
    ULONG ProcessId;
} WPT_RW_WORK_ITEM, *PWPT_RW_WORK_ITEM;

static ERESOURCE g_RwBaitLock;
static LIST_ENTRY g_RwBaitList;
static LONG g_RwBaitCount;
static BOOLEAN g_RwInitialized;
static volatile LONG g_RwEnabled;
static volatile ULONG g_RwIgnorePid;

static KSPIN_LOCK g_RwEventLock;
static WPT_RW_TRACK g_RwTracks[WPT_RW_MAX_TRACKS];
static WPT_RW_ALERT_ENTRY g_RwAlerts[WPT_RW_ALERT_QUEUE];
static ULONG g_RwAlertHead;
static ULONG g_RwAlertTail;
static ULONG g_RwAlertCount;

// 统计 64 位掩码中置位的个数
static ULONG WptRwPopCount(_In_ ULONGLONG Value)
{
    ULONG count = 0;
    while (Value != 0)
    {
        Value &= Value - 1;
        count++;
    }

    return count;
}

// 从回调数据里取出文件路径，判断是否为已登记的诱饵或其衍生名
// （同名多后缀，例如 !abc.txt → !abc.txt.locked）；命中时返回诱饵下标与是否为衍生名
static BOOLEAN WptRwIsBait(
    _In_ PFLT_CALLBACK_DATA Data,
    _Out_ PULONG BaitIndex,
    _Out_ PBOOLEAN Derived)
{
    NTSTATUS status;
    PFLT_FILE_NAME_INFORMATION info = NULL;
    ULONG index = 0;
    BOOLEAN found = FALSE;

    *BaitIndex = 0;
    *Derived = FALSE;

    if (g_FileFilter == NULL
        || InterlockedCompareExchange(&g_RwEnabled, 0, 0) == 0
        || InterlockedCompareExchange(&g_RwBaitCount, 0, 0) == 0)
    {
        return FALSE;
    }

    // 资源不能在 DISPATCH_LEVEL 获取：分页 I/O 等场景直接跳过
    if (KeGetCurrentIrql() > APC_LEVEL)
    {
        return FALSE;
    }

    status = FltGetFileNameInformation(
        Data, FLT_FILE_NAME_NORMALIZED | FLT_FILE_NAME_QUERY_DEFAULT, &info);
    if (!NT_SUCCESS(status))
    {
        return FALSE;
    }

    status = FltParseFileNameInformation(info);
    if (NT_SUCCESS(status))
    {
        ExAcquireResourceSharedLite(&g_RwBaitLock, TRUE);
        for (PLIST_ENTRY entry = g_RwBaitList.Flink;
             entry != &g_RwBaitList;
             entry = entry->Flink, index++)
        {
            PWPT_PROTECTED_PATH item =
                CONTAINING_RECORD(entry, WPT_PROTECTED_PATH, ListEntry);
            if (RtlEqualUnicodeString(&info->Name, &item->Path, TRUE))
            {
                found = TRUE;
                *BaitIndex = index;
                *Derived = FALSE;
                break;
            }

            // 同名多后缀：诱饵路径是当前路径的前缀，且紧跟一个 '.'
            if (info->Name.Length > item->Path.Length
                && info->Name.Buffer != NULL
                && RtlPrefixUnicodeString(&item->Path, &info->Name, TRUE)
                && info->Name.Buffer[item->Path.Length / sizeof(WCHAR)] == L'.')
            {
                found = TRUE;
                *BaitIndex = index;
                *Derived = TRUE;
                break;
            }
        }
        ExReleaseResourceLite(&g_RwBaitLock);
    }

    FltReleaseFileNameInformation(info);
    return found;
}

static VOID WptRwSuspendWorker(_In_ PVOID Context);

// 记录一次诱饵事件；Extra 表示删除 / 重新创建（同名多后缀）等额外事件
static VOID WptRwRecordInternal(_In_ ULONG BaitIndex, _In_ BOOLEAN Extra)
{
    ULONG processId;
    LONGLONG now;
    KIRQL irql;
    ULONG slot = WPT_RW_MAX_TRACKS;
    ULONG index;
    ULONG count;
    PWPT_RW_TRACK track = NULL;
    BOOLEAN enqueue = FALSE;

    if (BaitIndex >= WPT_RW_MAX_BAITS || InterlockedCompareExchange(&g_RwEnabled, 0, 0) == 0)
    {
        return;
    }

    processId = (ULONG)(ULONG_PTR)PsGetCurrentProcessId();
    if (processId == 0 || processId == 4 || processId == g_RwIgnorePid)
    {
        return;
    }

    now = (LONGLONG)KeQueryInterruptTime();

    KeAcquireSpinLock(&g_RwEventLock, &irql);

    for (index = 0; index < WPT_RW_MAX_TRACKS; index++)
    {
        if (g_RwTracks[index].ProcessId == processId)
        {
            track = &g_RwTracks[index];
            break;
        }

        if (slot == WPT_RW_MAX_TRACKS && g_RwTracks[index].ProcessId == 0)
        {
            slot = index;
        }
    }

    if (track == NULL && slot < WPT_RW_MAX_TRACKS)
    {
        track = &g_RwTracks[slot];
        RtlZeroMemory(track, sizeof(*track));
        track->ProcessId = processId;
        track->WindowStart = now;
    }

    if (track != NULL)
    {
        // 超出 2 秒窗口：重新开始统计
        if (now - track->WindowStart > WPT_RW_WINDOW_100NS)
        {
            track->WindowStart = now;
            track->Mask = 0;
            track->ExtraCount = 0;
            track->Alerted = 0;
            track->FirstTick = 0;
        }

        if (track->FirstTick == 0)
        {
            track->FirstTick = now;
        }

        if (Extra)
        {
            track->ExtraCount++;
        }
        else
        {
            track->Mask |= (1ULL << BaitIndex);
        }

        track->LastTick = now;
        count = WptRwPopCount(track->Mask) + track->ExtraCount;

        if (track->Alerted == 0 && count >= WPT_RW_THRESHOLD)
        {
            track->Alerted = 1;
            enqueue = TRUE;

            if (g_RwAlertCount >= WPT_RW_ALERT_QUEUE)
            {
                // 队列满：丢弃最旧的一条告警
                g_RwAlertHead = (g_RwAlertHead + 1) % WPT_RW_ALERT_QUEUE;
                g_RwAlertCount--;
            }

            g_RwAlerts[g_RwAlertTail].ProcessId = processId;
            g_RwAlerts[g_RwAlertTail].EventCount = count;
            g_RwAlerts[g_RwAlertTail].FirstTick = track->FirstTick;
            g_RwAlerts[g_RwAlertTail].LastTick = track->LastTick;
            g_RwAlertTail = (g_RwAlertTail + 1) % WPT_RW_ALERT_QUEUE;
            g_RwAlertCount++;
        }
    }

    KeReleaseSpinLock(&g_RwEventLock, irql);

    if (enqueue)
    {
        // 由系统工作线程暂停目标进程：在目标进程自己的 I/O 回调里直接挂起会卡住 IRP
        PWPT_RW_WORK_ITEM work = (PWPT_RW_WORK_ITEM)ExAllocatePoolUninitialized(
            NonPagedPoolNx, sizeof(WPT_RW_WORK_ITEM), WPT_RW_POOL_TAG);
        if (work != NULL)
        {
            work->ProcessId = processId;
            ExInitializeWorkItem(&work->Item, WptRwSuspendWorker, work);
            ExQueueWorkItem(&work->Item, DelayedWorkQueue);
        }
    }
}

// 工作线程：暂停疑似勒索进程
static VOID WptRwSuspendWorker(_In_ PVOID Context)
{
    PWPT_RW_WORK_ITEM work = (PWPT_RW_WORK_ITEM)Context;
    ULONG processId = work->ProcessId;

    ExFreePoolWithTag(work, WPT_RW_POOL_TAG);

    if (processId != 0 && processId != 4)
    {
        WptSetFrozen(processId, TRUE);
    }
}

// 微过滤器回调入口：判断当前操作是否作用于诱饵并记录事件（不拦截操作）
static VOID WptRwObserve(_In_ PFLT_CALLBACK_DATA Data)
{
    ULONG baitIndex;
    BOOLEAN derived;

    if (InterlockedCompareExchange(&g_RwEnabled, 0, 0) == 0)
    {
        return;
    }

    if (WptRwIsBait(Data, &baitIndex, &derived))
    {
        WptRwRecordInternal(baitIndex, derived);
    }
}

// 创建 / 覆盖 / 删除：同名重建与同名多后缀衍生都算一次额外事件
static VOID WptRwObserveCreate(_In_ PFLT_CALLBACK_DATA Data)
{
    ULONG baitIndex;
    BOOLEAN derived;

    if (InterlockedCompareExchange(&g_RwEnabled, 0, 0) == 0)
    {
        return;
    }

    if (WptRwIsBait(Data, &baitIndex, &derived))
    {
        UNREFERENCED_PARAMETER(derived);
        WptRwRecordInternal(baitIndex, TRUE);
    }
}

static NTSTATUS WptRwAddBaitInternal(_In_ PCUNICODE_STRING Path)
{
    ULONG chars;
    ULONG size;
    PWPT_PROTECTED_PATH item;

    chars = Path->Length / sizeof(WCHAR);
    if (chars == 0 || chars > WPT_FILE_PATH_MAX_CHARS || Path->Buffer[0] != L'\\')
    {
        return STATUS_INVALID_PARAMETER;
    }

    if (InterlockedCompareExchange(&g_RwBaitCount, 0, 0) >= (LONG)WPT_RW_MAX_BAITS)
    {
        return STATUS_QUOTA_EXCEEDED;
    }

    size = sizeof(WPT_PROTECTED_PATH) + (chars + 1) * sizeof(WCHAR);
    item = (PWPT_PROTECTED_PATH)ExAllocatePoolUninitialized(
        NonPagedPoolNx, size, WPT_RW_POOL_TAG);
    if (item == NULL)
    {
        return STATUS_INSUFFICIENT_RESOURCES;
    }

    RtlZeroMemory(item, size);
    item->Path.Buffer = (PWCH)(item + 1);
    item->Path.Length = (USHORT)(chars * sizeof(WCHAR));
    item->Path.MaximumLength = (USHORT)((chars + 1) * sizeof(WCHAR));
    RtlCopyMemory(item->Path.Buffer, Path->Buffer, chars * sizeof(WCHAR));
    item->Path.Buffer[chars] = UNICODE_NULL;

    ExAcquireResourceExclusiveLite(&g_RwBaitLock, TRUE);
    for (PLIST_ENTRY entry = g_RwBaitList.Flink;
         entry != &g_RwBaitList;
         entry = entry->Flink)
    {
        PWPT_PROTECTED_PATH existing =
            CONTAINING_RECORD(entry, WPT_PROTECTED_PATH, ListEntry);
        if (RtlEqualUnicodeString(&existing->Path, &item->Path, TRUE))
        {
            ExReleaseResourceLite(&g_RwBaitLock);
            ExFreePoolWithTag(item, WPT_RW_POOL_TAG);
            return STATUS_SUCCESS;
        }
    }
    InsertTailList(&g_RwBaitList, &item->ListEntry);
    InterlockedIncrement(&g_RwBaitCount);
    ExReleaseResourceLite(&g_RwBaitLock);

    return STATUS_SUCCESS;
}

static VOID WptRwClearBaitsInternal(VOID)
{
    LIST_ENTRY removed;

    if (!g_RwInitialized)
    {
        return;
    }

    InitializeListHead(&removed);

    ExAcquireResourceExclusiveLite(&g_RwBaitLock, TRUE);
    while (!IsListEmpty(&g_RwBaitList))
    {
        InsertTailList(&removed, RemoveHeadList(&g_RwBaitList));
    }
    g_RwBaitCount = 0;
    ExReleaseResourceLite(&g_RwBaitLock);

    while (!IsListEmpty(&removed))
    {
        ExFreePoolWithTag(
            CONTAINING_RECORD(RemoveHeadList(&removed), WPT_PROTECTED_PATH, ListEntry),
            WPT_RW_POOL_TAG);
    }
}

// 清空事件统计与告警队列
static VOID WptRwResetEvents(VOID)
{
    KIRQL irql;

    KeAcquireSpinLock(&g_RwEventLock, &irql);
    RtlZeroMemory(g_RwTracks, sizeof(g_RwTracks));
    RtlZeroMemory(g_RwAlerts, sizeof(g_RwAlerts));
    g_RwAlertHead = 0;
    g_RwAlertTail = 0;
    g_RwAlertCount = 0;
    KeReleaseSpinLock(&g_RwEventLock, irql);
}

// 驱动卸载清理：释放诱饵列表、事件统计与资源锁
static VOID WptRwCleanup(VOID)
{
    if (!g_RwInitialized)
    {
        return;
    }

    WptRwClearBaitsInternal();
    WptRwResetEvents();
    ExDeleteResourceLite(&g_RwBaitLock);
    g_RwInitialized = FALSE;
}

// 释放单个进程的统计与告警（用户已放行 / 已拦截）
static VOID WptRwReleaseProcess(_In_ ULONG ProcessId)
{
    KIRQL irql;
    ULONG index;
    ULONG kept = 0;
    WPT_RW_ALERT_ENTRY alerts[WPT_RW_ALERT_QUEUE];

    KeAcquireSpinLock(&g_RwEventLock, &irql);

    for (index = 0; index < WPT_RW_MAX_TRACKS; index++)
    {
        if (g_RwTracks[index].ProcessId == ProcessId)
        {
            RtlZeroMemory(&g_RwTracks[index], sizeof(WPT_RW_TRACK));
        }
    }

    for (index = 0; index < g_RwAlertCount; index++)
    {
        ULONG position = (g_RwAlertHead + index) % WPT_RW_ALERT_QUEUE;
        if (g_RwAlerts[position].ProcessId != ProcessId)
        {
            alerts[kept++] = g_RwAlerts[position];
        }
    }

    RtlZeroMemory(g_RwAlerts, sizeof(g_RwAlerts));
    for (index = 0; index < kept; index++)
    {
        g_RwAlerts[index] = alerts[index];
    }
    g_RwAlertHead = 0;
    g_RwAlertTail = kept % WPT_RW_ALERT_QUEUE;
    g_RwAlertCount = kept;

    KeReleaseSpinLock(&g_RwEventLock, irql);
}

// ------------------------------------------------------------------
// 内核文件转移：复制文件 / 建目录 / 删空目录
//
// 面向「按住 Ctrl 操作」的强化复制 / 剪贴：
//   - 读写由内核直接完成，请求以 KernelMode 身份通过文件保护回调（受保护路径也放行）；
//   - 文件夹由用户态逐项下发（复制文件 → 建目录 → 删目录），因此可显示进度并可停止；
//   - 目标必须不存在（覆盖 / 重名由用户态先算好唯一名称）。
// ------------------------------------------------------------------

#define WPT_TRANSFER_BUFFER_SIZE (256UL * 1024)
#define WPT_TRANSFER_MAX_CHARS   32767UL
#define WPT_TRANSFER_POOL_TAG    'TfWP'

// 输入：SourceChars、DestinationChars、Source('\0')、Destination('\0')
typedef struct _WPT_FILE_COPY_REQUEST
{
    ULONG SourceChars;
    ULONG DestinationChars;
    WCHAR Paths[1];
} WPT_FILE_COPY_REQUEST, *PWPT_FILE_COPY_REQUEST;

// 文件保护微过滤器注册状态（诊断）
typedef struct _WPT_FILTER_STATUS_RESPONSE
{
    NTSTATUS Status;        // FltRegisterFilter / FltStartFiltering 的结果
    ULONG Registered;       // 1 = 微过滤器已启动
    ULONG PathCount;        // 当前保护路径数量
    ULONG Reserved;
} WPT_FILTER_STATUS_RESPONSE, *PWPT_FILTER_STATUS_RESPONSE;

static NTSTATUS WptParseSinglePath(
    _In_opt_ PVOID Buffer,
    _In_ ULONG Length,
    _Out_ PUNICODE_STRING Path)
{
    PWPT_FILE_PATH_REQUEST request;
    ULONG headerSize = (ULONG)FIELD_OFFSET(WPT_FILE_PATH_REQUEST, Path);

    if (Buffer == NULL || Length < headerSize)
    {
        return STATUS_BUFFER_TOO_SMALL;
    }

    request = (PWPT_FILE_PATH_REQUEST)Buffer;
    if (request->PathChars == 0 || request->PathChars > WPT_TRANSFER_MAX_CHARS)
    {
        return STATUS_INVALID_PARAMETER;
    }

    if (Length < headerSize + (request->PathChars + 1) * sizeof(WCHAR))
    {
        return STATUS_BUFFER_TOO_SMALL;
    }

    if (request->Path[request->PathChars] != UNICODE_NULL)
    {
        return STATUS_INVALID_PARAMETER;
    }

    Path->Buffer = request->Path;
    Path->Length = (USHORT)(request->PathChars * sizeof(WCHAR));
    Path->MaximumLength = Path->Length;
    return STATUS_SUCCESS;
}

// 删除单个文件 / 空目录（失败时不报告，用于清理写了一半的目标）
static VOID WptDeletePathKernel(_In_ PCUNICODE_STRING Path)
{
    OBJECT_ATTRIBUTES attributes;

    InitializeObjectAttributes(
        &attributes,
        (PUNICODE_STRING)Path,
        OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE,
        NULL,
        NULL);

    (VOID)ZwDeleteFile(&attributes);
}

static NTSTATUS WptCreateDirectoryKernel(_In_ PCUNICODE_STRING Path)
{
    HANDLE handle = NULL;
    OBJECT_ATTRIBUTES attributes;
    IO_STATUS_BLOCK iosb;
    NTSTATUS status;

    InitializeObjectAttributes(
        &attributes,
        (PUNICODE_STRING)Path,
        OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE,
        NULL,
        NULL);

    status = ZwCreateFile(
        &handle,
        FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES | SYNCHRONIZE,
        &attributes,
        &iosb,
        NULL,
        FILE_ATTRIBUTE_DIRECTORY,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        FILE_OPEN_IF,
        FILE_SYNCHRONOUS_IO_NONALERT | FILE_DIRECTORY_FILE,
        NULL,
        0);
    if (NT_SUCCESS(status))
    {
        ZwClose(handle);
        return status;
    }

    // 普通创建失败：绕过 Minifilter，直接以卷设备为提示再创建
    PDEVICE_OBJECT fsDevice = NULL;
    PFILE_OBJECT volumeFileObject = NULL;
    if (NT_SUCCESS(WptResolvePathVolume((PUNICODE_STRING)Path, &fsDevice, &volumeFileObject))
        && fsDevice != NULL)
    {
        HANDLE belowHandle = NULL;
        status = WptOpenPathBelowFilters(
            (PUNICODE_STRING)Path,
            fsDevice,
            FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES | SYNCHRONIZE,
            FILE_OPEN_IF,
            FILE_SYNCHRONOUS_IO_NONALERT | FILE_DIRECTORY_FILE
                | FILE_OPEN_REPARSE_POINT | FILE_OPEN_FOR_BACKUP_INTENT,
            FILE_ATTRIBUTE_DIRECTORY,
            &belowHandle);

        if (NT_SUCCESS(status))
        {
            ZwClose(belowHandle);
        }
    }

    if (volumeFileObject != NULL)
    {
        ObDereferenceObject(volumeFileObject);
    }

    return status;
}

static NTSTATUS WptCreateFileKernel(_In_ PCUNICODE_STRING Path)
{
    HANDLE handle = NULL;
    OBJECT_ATTRIBUTES attributes;
    IO_STATUS_BLOCK iosb;
    NTSTATUS status;

    InitializeObjectAttributes(
        &attributes,
        (PUNICODE_STRING)Path,
        OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE,
        NULL,
        NULL);

    status = ZwCreateFile(
        &handle,
        FILE_WRITE_DATA | FILE_READ_ATTRIBUTES | SYNCHRONIZE,
        &attributes,
        &iosb,
        NULL,
        FILE_ATTRIBUTE_NORMAL,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        FILE_OPEN_IF,
        FILE_SYNCHRONOUS_IO_NONALERT | FILE_NON_DIRECTORY_FILE,
        NULL,
        0);
    if (NT_SUCCESS(status))
    {
        ZwClose(handle);
        return status;
    }

    // 普通创建失败：绕过 Minifilter，直接以卷设备为提示再创建
    PDEVICE_OBJECT fsDevice = NULL;
    PFILE_OBJECT volumeFileObject = NULL;
    if (NT_SUCCESS(WptResolvePathVolume((PUNICODE_STRING)Path, &fsDevice, &volumeFileObject))
        && fsDevice != NULL)
    {
        HANDLE belowHandle = NULL;
        status = WptOpenPathBelowFilters(
            (PUNICODE_STRING)Path,
            fsDevice,
            FILE_WRITE_DATA | FILE_READ_ATTRIBUTES | SYNCHRONIZE,
            FILE_OPEN_IF,
            FILE_SYNCHRONOUS_IO_NONALERT | FILE_NON_DIRECTORY_FILE
                | FILE_OPEN_REPARSE_POINT | FILE_OPEN_FOR_BACKUP_INTENT,
            FILE_ATTRIBUTE_NORMAL,
            &belowHandle);

        if (NT_SUCCESS(status))
        {
            ZwClose(belowHandle);
        }
    }

    if (volumeFileObject != NULL)
    {
        ObDereferenceObject(volumeFileObject);
    }

    return status;
}

static NTSTATUS WptDeleteDirectoryKernel(_In_ PCUNICODE_STRING Path)
{
    HANDLE handle = NULL;
    OBJECT_ATTRIBUTES attributes;
    IO_STATUS_BLOCK iosb;
    FILE_DISPOSITION_INFORMATION disposition;
    NTSTATUS status;

    InitializeObjectAttributes(
        &attributes,
        (PUNICODE_STRING)Path,
        OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE,
        NULL,
        NULL);

    status = ZwCreateFile(
        &handle,
        DELETE | SYNCHRONIZE | FILE_LIST_DIRECTORY,
        &attributes,
        &iosb,
        NULL,
        FILE_ATTRIBUTE_DIRECTORY,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        FILE_OPEN,
        FILE_SYNCHRONOUS_IO_NONALERT | FILE_DIRECTORY_FILE,
        NULL,
        0);
    if (!NT_SUCCESS(status))
    {
        return status;
    }

    disposition.DeleteFile = TRUE;
    status = ZwSetInformationFile(
        handle, &iosb, &disposition, sizeof(disposition), FileDispositionInformation);
    ZwClose(handle);
    return status;
}

// 内核复制单个文件：读源、建目标、循环读写，成功后复制时间戳；失败时删除半成品
static NTSTATUS WptCopyFileKernel(
    _In_ PCUNICODE_STRING Source,
    _In_ PCUNICODE_STRING Destination)
{
    HANDLE sourceHandle = NULL;
    HANDLE destinationHandle = NULL;
    OBJECT_ATTRIBUTES attributes;
    IO_STATUS_BLOCK iosb;
    NTSTATUS status;
    PVOID buffer = NULL;
    FILE_BASIC_INFORMATION basicInformation;
    BOOLEAN hasBasicInformation = FALSE;

    InitializeObjectAttributes(
        &attributes,
        (PUNICODE_STRING)Source,
        OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE,
        NULL,
        NULL);

    status = ZwCreateFile(
        &sourceHandle,
        FILE_READ_DATA | FILE_READ_ATTRIBUTES | SYNCHRONIZE,
        &attributes,
        &iosb,
        NULL,
        FILE_ATTRIBUTE_NORMAL,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        FILE_OPEN,
        FILE_SYNCHRONOUS_IO_NONALERT | FILE_NON_DIRECTORY_FILE,
        NULL,
        0);

    // 源文件被 Minifilter 拦截时同样改为从卷设备打开
    if (!NT_SUCCESS(status))
    {
        PDEVICE_OBJECT sourceFs = NULL;
        PFILE_OBJECT sourceVolume = NULL;

        if (NT_SUCCESS(WptResolvePathVolume(
                (PUNICODE_STRING)Source, &sourceFs, &sourceVolume))
            && sourceFs != NULL)
        {
            status = WptOpenPathBelowFilters(
                (PUNICODE_STRING)Source,
                sourceFs,
                FILE_READ_DATA | FILE_READ_ATTRIBUTES | SYNCHRONIZE,
                FILE_OPEN,
                FILE_SYNCHRONOUS_IO_NONALERT | FILE_NON_DIRECTORY_FILE
                    | FILE_OPEN_REPARSE_POINT | FILE_OPEN_FOR_BACKUP_INTENT,
                FILE_ATTRIBUTE_NORMAL,
                &sourceHandle);
        }

        if (sourceVolume != NULL)
        {
            ObDereferenceObject(sourceVolume);
        }
    }

    if (!NT_SUCCESS(status))
    {
        return status;
    }

    RtlZeroMemory(&basicInformation, sizeof(basicInformation));
    if (NT_SUCCESS(ZwQueryInformationFile(
            sourceHandle,
            &iosb,
            &basicInformation,
            sizeof(basicInformation),
            FileBasicInformation)))
    {
        hasBasicInformation = TRUE;
    }

    InitializeObjectAttributes(
        &attributes,
        (PUNICODE_STRING)Destination,
        OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE,
        NULL,
        NULL);

    status = ZwCreateFile(
        &destinationHandle,
        FILE_WRITE_DATA | FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES | SYNCHRONIZE,
        &attributes,
        &iosb,
        NULL,
        FILE_ATTRIBUTE_NORMAL,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        FILE_CREATE,
        FILE_SYNCHRONOUS_IO_NONALERT | FILE_NON_DIRECTORY_FILE,
        NULL,
        0);

    // 目标目录被 Minifilter 保护时，绕过过滤驱动直接在文件系统上创建目标文件
    if (!NT_SUCCESS(status))
    {
        PDEVICE_OBJECT destinationFs = NULL;
        PFILE_OBJECT destinationVolume = NULL;

        if (NT_SUCCESS(WptResolvePathVolume(
                (PUNICODE_STRING)Destination, &destinationFs, &destinationVolume))
            && destinationFs != NULL)
        {
            status = WptOpenPathBelowFilters(
                (PUNICODE_STRING)Destination,
                destinationFs,
                FILE_WRITE_DATA | FILE_READ_ATTRIBUTES
                    | FILE_WRITE_ATTRIBUTES | SYNCHRONIZE,
                FILE_CREATE,
                FILE_SYNCHRONOUS_IO_NONALERT | FILE_NON_DIRECTORY_FILE
                    | FILE_OPEN_REPARSE_POINT | FILE_OPEN_FOR_BACKUP_INTENT,
                FILE_ATTRIBUTE_NORMAL,
                &destinationHandle);
        }

        if (destinationVolume != NULL)
        {
            ObDereferenceObject(destinationVolume);
        }
    }

    if (!NT_SUCCESS(status))
    {
        ZwClose(sourceHandle);
        return status;
    }

    buffer = ExAllocatePoolUninitialized(
        NonPagedPoolNx, WPT_TRANSFER_BUFFER_SIZE, WPT_TRANSFER_POOL_TAG);
    if (buffer == NULL)
    {
        status = STATUS_INSUFFICIENT_RESOURCES;
    }
    else
    {
        // 句柄可能是通过卷设备提示打开的：后续读写直接落在文件系统栈上，
        // 不再经过 Minifilter，与强制删除使用同一条绕过路径
        for (;;)
        {
            status = ZwReadFile(
                sourceHandle,
                NULL,
                NULL,
                NULL,
                &iosb,
                buffer,
                WPT_TRANSFER_BUFFER_SIZE,
                NULL,
                NULL);

            if (status == STATUS_END_OF_FILE)
            {
                status = STATUS_SUCCESS;
                break;
            }

            if (!NT_SUCCESS(status) || iosb.Information == 0)
            {
                break;
            }

            status = ZwWriteFile(
                destinationHandle,
                NULL,
                NULL,
                NULL,
                &iosb,
                buffer,
                (ULONG)iosb.Information,
                NULL,
                NULL);
            if (!NT_SUCCESS(status))
            {
                break;
            }
        }
    }

    ZwClose(sourceHandle);

    if (NT_SUCCESS(status) && hasBasicInformation)
    {
        // 0 表示不修改该字段，只保留最后写入时间与创建时间
        FILE_BASIC_INFORMATION setInformation = basicInformation;
        setInformation.LastAccessTime.QuadPart = 0;
        setInformation.ChangeTime.QuadPart = 0;
        setInformation.FileAttributes = 0;
        (VOID)ZwSetInformationFile(
            destinationHandle,
            &iosb,
            &setInformation,
            sizeof(setInformation),
            FileBasicInformation);
    }

    ZwClose(destinationHandle);

    if (buffer != NULL)
    {
        ExFreePoolWithTag(buffer, WPT_TRANSFER_POOL_TAG);
    }

    if (!NT_SUCCESS(status))
    {
        WptDeletePathKernel(Destination);
    }

    return status;
}

static NTSTATUS WptHandleCopyRequest(_In_opt_ PVOID Buffer, _In_ ULONG Length)
{
    PWPT_FILE_COPY_REQUEST request;
    PWCHAR destinationStart;
    UNICODE_STRING source;
    UNICODE_STRING destination;
    ULONG headerSize = (ULONG)FIELD_OFFSET(WPT_FILE_COPY_REQUEST, Paths);
    ULONG required;

    if (Buffer == NULL || Length < headerSize)
    {
        return STATUS_BUFFER_TOO_SMALL;
    }

    request = (PWPT_FILE_COPY_REQUEST)Buffer;
    if (request->SourceChars == 0 ||
        request->DestinationChars == 0 ||
        request->SourceChars > WPT_TRANSFER_MAX_CHARS ||
        request->DestinationChars > WPT_TRANSFER_MAX_CHARS)
    {
        return STATUS_INVALID_PARAMETER;
    }

    required = headerSize +
        (request->SourceChars + 1 + request->DestinationChars + 1) * (ULONG)sizeof(WCHAR);
    if (Length < required)
    {
        return STATUS_BUFFER_TOO_SMALL;
    }

    if (request->Paths[request->SourceChars] != UNICODE_NULL)
    {
        return STATUS_INVALID_PARAMETER;
    }

    destinationStart = request->Paths + request->SourceChars + 1;
    if (destinationStart[request->DestinationChars] != UNICODE_NULL)
    {
        return STATUS_INVALID_PARAMETER;
    }

    source.Buffer = request->Paths;
    source.Length = (USHORT)(request->SourceChars * sizeof(WCHAR));
    source.MaximumLength = source.Length;

    destination.Buffer = destinationStart;
    destination.Length = (USHORT)(request->DestinationChars * sizeof(WCHAR));
    destination.MaximumLength = destination.Length;

    return WptCopyFileKernel(&source, &destination);
}

// ------------------------------------------------------------------
// 窗口 Z 序（ZBID）设置
// ------------------------------------------------------------------
// SetWindowBand 在 R3 对任意窗口恒返回 ACCESS_DENIED：权限检查在
// NtUserSetWindowBand 内。这里改为驱动解析 win32kfull 导出与函数特征码，
// 取到 HWND -> tagWND 的校验函数（win32kbase!ValidateHwnd），
// 再直接改写窗口结构体里的 band 字段，不调用任何 win32k 内部函数。
// 结构与特征码布局随系统版本变化，任何一步不匹配都安全失败（不做猜测）。

typedef PVOID (NTAPI *WPT_HM_VALIDATE)(PVOID Handle, UCHAR Type);

extern PLIST_ENTRY PsLoadedModuleList;

// 忽略大小写比较 LDR 模块名与以 NUL 结尾的宽字符串
static BOOLEAN WptModuleNameEquals(const WCHAR* name, ULONG chars, const WCHAR* expected)
{
    ULONG i;

    for (i = 0; i < chars; i++)
    {
        WCHAR left = name[i];
        WCHAR right = expected[i];

        if (right == L'\0')
        {
            return FALSE;
        }

        if (left >= L'A' && left <= L'Z')
        {
            left = (WCHAR)(left + (L'a' - L'A'));
        }

        if (right >= L'A' && right <= L'Z')
        {
            right = (WCHAR)(right + (L'a' - L'A'));
        }

        if (left != right)
        {
            return FALSE;
        }
    }

    return expected[chars] == L'\0';
}

// 在内核模块表中按模块名查找基址
static PVOID WptFindKernelModule(const WCHAR* moduleName, _Out_ PULONG sizeOfImage)
{
    PLIST_ENTRY entry;

    *sizeOfImage = 0;
    if (PsLoadedModuleList == NULL)
    {
        return NULL;
    }

    for (entry = PsLoadedModuleList->Flink; entry != PsLoadedModuleList; entry = entry->Flink)
    {
        PWPT_LDR_DATA ldr = CONTAINING_RECORD(entry, WPT_LDR_DATA, InLoadOrderLinks);

        if (ldr->BaseDllName.Buffer == NULL || ldr->BaseDllName.Length == 0)
        {
            continue;
        }

        if (WptModuleNameEquals(
                ldr->BaseDllName.Buffer,
                ldr->BaseDllName.Length / sizeof(WCHAR),
                moduleName))
        {
            *sizeOfImage = ldr->SizeOfImage;
            return ldr->DllBase;
        }
    }

    return NULL;
}

// 判断 [ptr, ptr+length) 是否完全落在模块映像内
static BOOLEAN WptRangeInImage(PVOID base, ULONG size, PVOID ptr, ULONG length)
{
    ULONG_PTR start = (ULONG_PTR)base;
    ULONG_PTR address = (ULONG_PTR)ptr;

    return address >= start && length <= size && address - start <= size - length;
}

// 忽略大小写比较以 NUL 结尾的 ANSI 名称
static BOOLEAN WptAsciiNameEquals(const char* name, const char* expected)
{
    ULONG i = 0;

    while (name[i] != '\0' && expected[i] != '\0')
    {
        CHAR a = name[i];
        CHAR b = expected[i];

        if (a >= 'A' && a <= 'Z')
        {
            a = (CHAR)(a - 'A' + 'a');
        }

        if (b >= 'A' && b <= 'Z')
        {
            b = (CHAR)(b - 'A' + 'a');
        }

        if (a != b)
        {
            return FALSE;
        }

        i++;
    }

    return name[i] == '\0' && expected[i] == '\0';
}

// 只读解析 PE 导入表，返回指定函数在 IAT 中的槽地址（失败返回 NULL）。
// 槽里的值在模块加载时已由系统写成真实函数地址，不依赖函数体特征码。
static PVOID* WptFindImportSlot(PVOID base, ULONG size, const char* functionName)
{
    PIMAGE_DOS_HEADER dos;
    PIMAGE_NT_HEADERS nt;
    PIMAGE_IMPORT_DESCRIPTOR descriptor;
    ULONG importRva;
    ULONG i;

    if (base == NULL || size < sizeof(IMAGE_DOS_HEADER))
    {
        return NULL;
    }

    dos = (PIMAGE_DOS_HEADER)base;
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew <= 0)
    {
        return NULL;
    }

    if (!WptRangeInImage(base, size, (PUCHAR)base + dos->e_lfanew, sizeof(IMAGE_NT_HEADERS)))
    {
        return NULL;
    }

    nt = (PIMAGE_NT_HEADERS)((PUCHAR)base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE)
    {
        return NULL;
    }

    importRva = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT].VirtualAddress;
    if (importRva == 0
        || !WptRangeInImage(base, size, (PUCHAR)base + importRva, sizeof(IMAGE_IMPORT_DESCRIPTOR)))
    {
        return NULL;
    }

    descriptor = (PIMAGE_IMPORT_DESCRIPTOR)((PUCHAR)base + importRva);

    for (; WptRangeInImage(base, size, descriptor, sizeof(IMAGE_IMPORT_DESCRIPTOR))
        && descriptor->Name != 0; descriptor++)
    {
        ULONG_PTR lookupRva = descriptor->OriginalFirstThunk != 0
            ? descriptor->OriginalFirstThunk
            : descriptor->FirstThunk;
        PULONG_PTR lookup;
        PULONG_PTR iat;

        if (lookupRva == 0 || descriptor->FirstThunk == 0)
        {
            break;
        }

        if (!WptRangeInImage(base, size, (PUCHAR)base + lookupRva, sizeof(PVOID))
            || !WptRangeInImage(base, size, (PUCHAR)base + descriptor->FirstThunk, sizeof(PVOID)))
        {
            break;
        }

        lookup = (PULONG_PTR)((PUCHAR)base + lookupRva);
        iat = (PULONG_PTR)((PUCHAR)base + descriptor->FirstThunk);

        for (i = 0; i < 0x2000; i++)
        {
            ULONG_PTR entry;

            if (!WptRangeInImage(base, size, &lookup[i], sizeof(PVOID))
                || !WptRangeInImage(base, size, &iat[i], sizeof(PVOID)))
            {
                break;
            }

            entry = lookup[i];
            if (entry == 0)
            {
                break;
            }

            if ((entry & (ULONG_PTR)IMAGE_ORDINAL_FLAG64) != 0)
            {
                continue;
            }

            {
                ULONG nameRva = (ULONG)(entry & 0x7FFFFFFF);
                PUCHAR importName;

                if (nameRva == 0)
                {
                    continue;
                }

                importName = (PUCHAR)base + nameRva;
                if (WptRangeInImage(base, size, importName, sizeof(USHORT))
                    && WptAsciiNameEquals((const char*)importName + sizeof(USHORT), functionName))
                {
                    return (PVOID*)&iat[i];
                }
            }
        }
    }

    return NULL;
}

// 直接修改窗口结构体中的 band 字段，不调用 win32k 内部函数。
// 字段路径取自本机 win32kfull 的 NtUserGetWindowBand：
//   tagWND* pwnd = ValidateHwnd(hwnd);
//   band = *(DWORD*)(*(PVOID*)((PUCHAR)pwnd + 0x28) + 0xEC);
// ValidateHwnd 是 win32kfull 从 win32kbase 导入的函数，直接从 IAT 取地址，
// 不依赖函数体特征码，系统更新后更不容易失效。
static NTSTATUS WptSetWindowBand(
    _In_ ULONG_PTR hwndValue,
    _In_ ULONG band,
    _Out_ PWPT_WINDOW_BAND_RESPONSE output)
{
    PVOID moduleBase;
    ULONG moduleSize;
    PVOID* slot;
    WPT_HM_VALIDATE validate;
    PUCHAR window;
    PVOID container;
    ULONG current;

    output->Status = STATUS_UNSUCCESSFUL;
    output->Stage = 0;
    output->Detail = 0;

    if (hwndValue == 0)
    {
        output->Status = STATUS_INVALID_HANDLE;
        return output->Status;
    }

    if (band > 18)
    {
        output->Status = STATUS_INVALID_PARAMETER;
        return output->Status;
    }

    moduleBase = WptFindKernelModule(L"win32kfull.sys", &moduleSize);
    if (moduleBase == NULL || moduleSize == 0)
    {
        output->Stage = 1;
        output->Status = STATUS_NOT_FOUND;
        return output->Status;
    }

    // 1) HWND -> tagWND：win32kbase!ValidateHwnd（从导入表直接取函数指针）
    slot = WptFindImportSlot(moduleBase, moduleSize, "ValidateHwnd");
    if (slot == NULL)
    {
        output->Stage = 2;
        output->Status = STATUS_PROCEDURE_NOT_FOUND;
        output->Detail = (ULONG_PTR)moduleBase;
        return output->Status;
    }

    if (!WptRangeInImage(moduleBase, moduleSize, slot, sizeof(PVOID)))
    {
        output->Stage = 3;
        output->Status = STATUS_PROCEDURE_NOT_FOUND;
        return output->Status;
    }

    validate = (WPT_HM_VALIDATE)(*slot);

    // 只检查是否落在内核地址空间：MmIsAddressValid 对已换出页面的代码会返回 FALSE，
    // 而 win32k 代码是可分页的；此处处于 PASSIVE_LEVEL，直接调用时缺页会由系统正常换入。
    if ((ULONG_PTR)validate < 0xFFFF800000000000ULL)
    {
        output->Stage = 4;
        output->Status = STATUS_PROCEDURE_NOT_FOUND;
        return output->Status;
    }

    window = (PUCHAR)validate((PVOID)hwndValue, 1);
    if (window == NULL || (ULONG_PTR)window < 0xFFFF800000000000ULL)
    {
        output->Stage = 5;
        output->Status = STATUS_INVALID_HANDLE;
        return output->Status;
    }

    output->Detail = (ULONG_PTR)window;

    // 2) band 容器对象（tagWND + 0x28），band 值在容器 + 0xEC
    container = *(PVOID*)(window + WPT_WND_CONTAINER_OFFSET);
    if ((ULONG_PTR)container < 0xFFFF800000000000ULL)
    {
        output->Stage = 6;
        output->Status = STATUS_INVALID_ADDRESS;
        return output->Status;
    }

    output->Detail = (ULONG_PTR)container;

    current = *(ULONG*)((PUCHAR)container + WPT_WND_BAND_OFFSET);
    if (current > 18)
    {
        // 当前值不像 ZBID，说明目标 Windows 版本的布局已变，拒绝写入以免破坏结构
        output->Stage = 7;
        output->Status = STATUS_INVALID_PARAMETER;
        output->Detail = current;
        return output->Status;
    }

    *(ULONG*)((PUCHAR)container + WPT_WND_BAND_OFFSET) = band;

    if (*(ULONG*)((PUCHAR)container + WPT_WND_BAND_OFFSET) != band)
    {
        output->Stage = 8;
        output->Status = STATUS_UNSUCCESSFUL;
        return output->Status;
    }

    output->Status = STATUS_SUCCESS;
    return STATUS_SUCCESS;
}

// 地址空间边界：低于该值视为用户态地址；内核规范地址要求高于 WPT_KERNEL_ADDRESS_MIN
#define WPT_USER_ADDRESS_LIMIT      0x0000800000000000ULL
#define WPT_KERNEL_ADDRESS_MIN      0xFFFF800000000000ULL

// 读写按页（4KB）分块，单块失败只影响该块，便于「不可读填 00」与部分写入统计
#define WPT_MEMORY_CHUNK            0x1000UL

// 安全读取一段虚拟内存：
//   - 指定了目标进程时，用 MmCopyVirtualMemory 直接读取目标进程地址空间；
//   - 否则用户态地址用 ProbeForRead + SEH，内核态地址用 MmCopyMemory（内部做地址有效性检查）；
//   - 逐 4KB 分块，任何一块失败都只跳过该块，目标缓冲区对应位置保持 0；
//   - 全程不直接解引用未知地址，非法地址不会导致蓝屏。
// 返回实际成功读取的字节数。
// 判断 data 起始处是否匹配 pattern（wildcard 位图：1 = 通配该字节）
static BOOLEAN WptScanPatternMatch(
    const UCHAR* data,
    const UCHAR* pattern,
    const UCHAR* wildcard,
    ULONG patternLength)
{
    ULONG i;

    for (i = 0; i < patternLength; i++)
    {
        if (((wildcard[i >> 3] >> (i & 7)) & 1) != 0)
        {
            continue;
        }

        if (data[i] != pattern[i])
        {
            return FALSE;
        }
    }

    return TRUE;
}

// 在目标进程的 [address, address + length) 内扫描 pattern，命中地址写入 hits。
// 不可读块按 0 填充后继续（与读内存行为一致），跨块匹配通过保留尾部重叠实现。
static NTSTATUS WptScanProcessMemory(
    PEPROCESS targetProcess,
    ULONG_PTR address,
    ULONG length,
    const UCHAR* pattern,
    const UCHAR* wildcard,
    ULONG patternLength,
    ULONG_PTR* hits,
    ULONG maxHits,
    ULONG* hitCount,
    ULONG* scanned,
    ULONG* truncated)
{
    PUCHAR buffer;
    ULONG bufferSize;
    ULONG overlap;
    ULONG carry = 0;
    ULONG offset = 0;
    ULONG count = 0;
    BOOLEAN isTruncated = FALSE;

    *hitCount = 0;
    *scanned = 0;
    *truncated = 0;

    if (patternLength == 0 || patternLength > WPT_SCAN_MAX_PATTERN)
    {
        return STATUS_INVALID_PARAMETER;
    }

    overlap = patternLength - 1;
    bufferSize = WPT_SCAN_CHUNK + overlap;

    buffer = (PUCHAR)ExAllocatePool2(POOL_FLAG_PAGED, bufferSize, 'cSnW');
    if (buffer == NULL)
    {
        return STATUS_INSUFFICIENT_RESOURCES;
    }

    while (offset < length)
    {
        ULONG chunk = length - offset;
        ULONG_PTR current;
        ULONG total;
        ULONG validLength;
        ULONG limit;
        ULONG i;
        SIZE_T copied = 0;
        NTSTATUS copyStatus;

        if (chunk > WPT_SCAN_CHUNK)
        {
            chunk = WPT_SCAN_CHUNK;
        }

        // 地址回绕：后续不可能有效，直接结束
        if (address + offset < address)
        {
            break;
        }

        current = address + offset;

        // 先清零，保证未复制部分为 00
        RtlZeroMemory(buffer + carry, chunk);

        // 只把“实际可读”的字节纳入匹配，避免把不可读页的填充 0 误判为命中
        validLength = 0;
        if (current < WPT_USER_ADDRESS_LIMIT)
        {
            copyStatus = MmCopyVirtualMemory(
                targetProcess,
                (PVOID)current,
                PsGetCurrentProcess(),
                buffer + carry,
                chunk,
                KernelMode,
                &copied);

            if (NT_SUCCESS(copyStatus))
            {
                validLength = chunk;
            }
            else if (copyStatus == STATUS_PARTIAL_COPY)
            {
                validLength = copied > chunk ? chunk : (ULONG)copied;
            }
        }

        total = carry + validLength;
        if (total >= patternLength)
        {
            limit = total - patternLength;
            for (i = 0; i <= limit; i++)
            {
                if (WptScanPatternMatch(buffer + i, pattern, wildcard, patternLength))
                {
                    if (count < maxHits)
                    {
                        hits[count++] = current - carry + i;
                    }
                    else
                    {
                        isTruncated = TRUE;
                        break;
                    }
                }
            }
        }

        offset += chunk;
        *scanned = offset;

        if (isTruncated)
        {
            break;
        }

        // 保留尾部 overlap 字节，供下一块跨块匹配
        if (overlap > 0)
        {
            carry = total < overlap ? total : overlap;
            RtlMoveMemory(buffer, buffer + total - carry, carry);
        }
        else
        {
            carry = 0;
        }
    }

    ExFreePoolWithTag(buffer, 'cSnW');
    *hitCount = count;
    *truncated = isTruncated ? 1UL : 0UL;
    return STATUS_SUCCESS;
}

static ULONG WptReadMemorySafe(
    _In_ ULONG_PTR address,
    _Out_writes_bytes_(length) PUCHAR destination,
    _In_ ULONG length,
    _In_opt_ PEPROCESS targetProcess)
{
    ULONG offset = 0;
    ULONG read = 0;

    while (offset < length)
    {
        ULONG chunk = length - offset;
        ULONG_PTR current;

        if (chunk > WPT_MEMORY_CHUNK)
        {
            chunk = WPT_MEMORY_CHUNK;
        }

        if (address + offset < address)
        {
            break;      // 地址溢出，后续不可能有效
        }

        current = address + offset;

        if (current < WPT_USER_ADDRESS_LIMIT)
        {
            if (targetProcess != NULL)
            {
                SIZE_T copied = 0;
                NTSTATUS copyStatus = MmCopyVirtualMemory(
                    targetProcess,
                    (PVOID)current,
                    PsGetCurrentProcess(),
                    destination + offset,
                    chunk,
                    KernelMode,
                    &copied);

                if (NT_SUCCESS(copyStatus) || copyStatus == STATUS_PARTIAL_COPY)
                {
                    read += (ULONG)copied;
                }
            }
            else
            {
                BOOLEAN ok = FALSE;

                __try
                {
                    ProbeForRead((PVOID)current, chunk, 1);
                    RtlCopyMemory(destination + offset, (PVOID)current, chunk);
                    ok = TRUE;
                }
                __except (EXCEPTION_EXECUTE_HANDLER)
                {
                    ok = FALSE;
                }

                if (ok)
                {
                    read += chunk;
                }
            }
        }
        else
        {
            MM_COPY_ADDRESS source;
            SIZE_T copied = 0;

            // 规范地址空洞（0x00008000_00000000 ~ 0xFFFF7FFF_FFFFFFFF）不调用拷贝例程，
            // 该范围不可能映射有效内存，直接保持 00
            if (current < WPT_KERNEL_ADDRESS_MIN)
            {
                offset += chunk;
                continue;
            }

            source.VirtualAddress = (PVOID)current;
            if (NT_SUCCESS(MmCopyMemory(
                    destination + offset, source, chunk, MM_COPY_MEMORY_VIRTUAL, &copied)))
            {
                read += (ULONG)copied;
            }
        }

        offset += chunk;
    }

    return read;
}

// 安全写入一段虚拟内存：
//   - 指定了目标进程时，用 MmCopyVirtualMemory 写入目标进程地址空间（内部校验目标可写）；
//   - 否则用户态地址先整体 ProbeForWrite，任一页不可写则直接失败，不写入任何字节；
//   - 内核态地址：IoAllocateMdl + MmProbeAndLockPages(IoModifyAccess) 验证可写，
//     通过系统映射写入，全程 SEH 兜底，绝不直接解引用未知地址。
// written 返回成功写入的字节数。
static NTSTATUS WptWriteMemorySafe(
    _In_ ULONG_PTR address,
    _In_reads_bytes_(length) const UCHAR* source,
    _In_ ULONG length,
    _In_opt_ PEPROCESS targetProcess,
    _Out_ PULONG written)
{
    *written = 0;

    if (address == 0 || source == NULL || length == 0)
    {
        return STATUS_INVALID_PARAMETER;
    }

    if (address + length < address)
    {
        return STATUS_INVALID_ADDRESS;
    }

    if (address < WPT_USER_ADDRESS_LIMIT)
    {
        if (targetProcess != NULL)
        {
            SIZE_T copied = 0;
            NTSTATUS copyStatus = MmCopyVirtualMemory(
                PsGetCurrentProcess(),
                (PVOID)source,
                targetProcess,
                (PVOID)address,
                length,
                KernelMode,
                &copied);

            *written = (ULONG)copied;
            return copyStatus;
        }

        __try
        {
            ProbeForWrite((PVOID)address, length, 1);
            RtlCopyMemory((PVOID)address, source, length);
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            return STATUS_ACCESS_VIOLATION;
        }

        *written = length;
        return STATUS_SUCCESS;
    }

    // 非规范的内核地址（位于用户态下限与内核下限之间）一律拒绝
    if (address < WPT_KERNEL_ADDRESS_MIN)
    {
        return STATUS_INVALID_ADDRESS;
    }

    {
        PMDL mdl = IoAllocateMdl((PVOID)address, length, FALSE, FALSE, NULL);
        BOOLEAN locked = FALSE;
        PVOID mapped;

        if (mdl == NULL)
        {
            return STATUS_INSUFFICIENT_RESOURCES;
        }

        __try
        {
            MmProbeAndLockPages(mdl, KernelMode, IoModifyAccess);
            locked = TRUE;
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            locked = FALSE;
        }

        if (!locked)
        {
            IoFreeMdl(mdl);
            return STATUS_ACCESS_VIOLATION;
        }

        mapped = MmGetSystemAddressForMdlSafe(mdl, NormalPagePriority | MdlMappingNoExecute);
        if (mapped == NULL)
        {
            MmUnlockPages(mdl);
            IoFreeMdl(mdl);
            return STATUS_INSUFFICIENT_RESOURCES;
        }

        RtlCopyMemory(mapped, source, length);
        MmUnlockPages(mdl);
        IoFreeMdl(mdl);
        *written = length;
        return STATUS_SUCCESS;
    }
}

// ------------------------------------------------------------------
// 线程：枚举 / 内核结束
// ------------------------------------------------------------------

// 用户地址空间范围（用于线程页显示与跳转）
#define WPT_USER_MEMORY_START       0x0000000000010000ULL
#define WPT_USER_MEMORY_END_X64     0x00007FFFFFFEFFFFULL
#define WPT_USER_MEMORY_END_WOW64   0x000000007FFEFFFFULL

typedef NTSTATUS (NTAPI *PWPT_QUERY_SYSTEM_INFORMATION)(
    ULONG SystemInformationClass,
    PVOID SystemInformation,
    ULONG SystemInformationLength,
    PULONG ReturnLength);

// 取 SystemProcessInformation：按需扩容，返回 PagedPool 缓冲区，调用方负责释放
static NTSTATUS WptQuerySystemProcesses(
    _Outptr_ PVOID* Buffer,
    _Out_ PULONG BufferLength)
{
    UNICODE_STRING routineName;
    PWPT_QUERY_SYSTEM_INFORMATION routine = NULL;
    ULONG size = 1024UL * 1024UL;
    ULONG attempt;

    *Buffer = NULL;
    *BufferLength = 0;

    RtlInitUnicodeString(&routineName, L"ZwQuerySystemInformation");
    routine = (PWPT_QUERY_SYSTEM_INFORMATION)MmGetSystemRoutineAddress(&routineName);
    if (routine == NULL)
    {
        RtlInitUnicodeString(&routineName, L"NtQuerySystemInformation");
        routine = (PWPT_QUERY_SYSTEM_INFORMATION)MmGetSystemRoutineAddress(&routineName);
    }

    if (routine == NULL)
    {
        return STATUS_PROCEDURE_NOT_FOUND;
    }

    for (attempt = 0; attempt < 6; attempt++)
    {
        PVOID buffer = ExAllocatePoolUninitialized(PagedPool, size, WPT_POOL_TAG);
        ULONG returned = 0;
        NTSTATUS status;

        if (buffer == NULL)
        {
            return STATUS_INSUFFICIENT_RESOURCES;
        }

        status = routine(
            WPT_SYSTEM_PROCESS_INFORMATION_CLASS, buffer, size, &returned);
        if (NT_SUCCESS(status))
        {
            *Buffer = buffer;
            *BufferLength = size;
            return STATUS_SUCCESS;
        }

        ExFreePoolWithTag(buffer, WPT_POOL_TAG);

        if (status != STATUS_INFO_LENGTH_MISMATCH)
        {
            return status;
        }

        size *= 2;
    }

    return STATUS_INSUFFICIENT_RESOURCES;
}

// 打开线程句柄查询亲和性与 TEB；失败时保持 0，不影响其余信息
static VOID WptQueryThreadDetails(
    _In_ ULONG ThreadId,
    _Out_ PULONG_PTR AffinityMask,
    _Out_ PULONG_PTR TebAddress)
{
    CLIENT_ID clientId;
    OBJECT_ATTRIBUTES attributes;
    HANDLE threadHandle = NULL;
    WPT_THREAD_BASIC_INFORMATION basic;
    NTSTATUS status;

    *AffinityMask = 0;
    *TebAddress = 0;

    clientId.UniqueProcess = NULL;
    clientId.UniqueThread = (HANDLE)(ULONG_PTR)ThreadId;
    InitializeObjectAttributes(&attributes, NULL, OBJ_KERNEL_HANDLE, NULL, NULL);

    status = ZwOpenThread(
        &threadHandle,
        WPT_THREAD_QUERY_INFORMATION | WPT_THREAD_QUERY_LIMITED_INFORMATION,
        &attributes,
        &clientId);
    if (!NT_SUCCESS(status))
    {
        return;
    }

    RtlZeroMemory(&basic, sizeof(basic));
    status = ZwQueryInformationThread(
        threadHandle, ThreadBasicInformation, &basic, sizeof(basic), NULL);
    if (NT_SUCCESS(status))
    {
        *AffinityMask = (ULONG_PTR)basic.AffinityMask;
        *TebAddress = (ULONG_PTR)basic.TebBaseAddress;
    }

    ZwClose(threadHandle);
}

// 按 PID 从 SystemProcessInformation 中提取线程列表；Total 返回线程总数
static NTSTATUS WptBuildThreadList(
    _In_ ULONG ProcessId,
    _Out_writes_(Capacity) PWPT_THREAD_ENTRY Entries,
    _In_ ULONG Capacity,
    _Out_ PULONG Total)
{
    NTSTATUS status;
    PEPROCESS process = NULL;
    PVOID buffer = NULL;
    ULONG bufferLength = 0;
    ULONG_PTR memoryStart;
    ULONG_PTR memoryEnd;
    ULONG written = 0;
    ULONG index;
    BOOLEAN found = FALSE;
    PUCHAR cursor;
    PUCHAR end;

    *Total = 0;

    if (ProcessId == 0)
    {
        return STATUS_INVALID_PARAMETER;
    }

    status = PsLookupProcessByProcessId((HANDLE)(ULONG_PTR)ProcessId, &process);
    if (!NT_SUCCESS(status))
    {
        return status;
    }

    // WOW64 进程只有 4GB 用户空间，其余按 x64 用户地址空间上限
    memoryEnd = PsGetProcessWow64Process(process) != NULL
        ? (ULONG_PTR)WPT_USER_MEMORY_END_WOW64
        : (ULONG_PTR)WPT_USER_MEMORY_END_X64;
    memoryStart = (ULONG_PTR)WPT_USER_MEMORY_START;

    ObDereferenceObject(process);

    status = WptQuerySystemProcesses(&buffer, &bufferLength);
    if (!NT_SUCCESS(status))
    {
        return status;
    }

    cursor = (PUCHAR)buffer;
    end = cursor + bufferLength;

    // 逐条遍历并做边界检查，避免结构体布局异常时越界读取
    while (cursor + FIELD_OFFSET(WPT_SYSTEM_PROCESS_INFORMATION, Threads) <= end)
    {
        PWPT_SYSTEM_PROCESS_INFORMATION info = (PWPT_SYSTEM_PROCESS_INFORMATION)cursor;
        ULONGLONG need;

        need = (ULONGLONG)FIELD_OFFSET(WPT_SYSTEM_PROCESS_INFORMATION, Threads)
            + (ULONGLONG)info->NumberOfThreads * sizeof(WPT_SYSTEM_THREAD_INFORMATION);
        if ((ULONGLONG)(end - cursor) < need)
        {
            break;
        }

        if ((ULONG)(ULONG_PTR)info->UniqueProcessId == ProcessId)
        {
            found = TRUE;
            *Total = info->NumberOfThreads;

            for (index = 0;
                 index < info->NumberOfThreads && written < Capacity;
                 index++)
            {
                PWPT_SYSTEM_THREAD_INFORMATION source = &info->Threads[index];
                PWPT_THREAD_ENTRY entry = &Entries[written];

                entry->ThreadId = (ULONG)(ULONG_PTR)source->ClientId.UniqueThread;
                entry->State = source->ThreadState;
                entry->WaitReason = source->WaitReason;
                entry->Priority = source->Priority;
                entry->BasePriority = source->BasePriority;
                entry->StartAddress = (ULONG_PTR)source->StartAddress;
                entry->MemoryStart = memoryStart;
                entry->MemoryEnd = memoryEnd;
                entry->Protected =
                    (WptIsPidProtected(ProcessId) || WptIsTidProtected(entry->ThreadId))
                        ? 1UL
                        : 0UL;

                WptQueryThreadDetails(
                    entry->ThreadId, &entry->AffinityMask, &entry->TebBaseAddress);
                written++;
            }

            break;
        }

        if (info->NextEntryOffset == 0
            || info->NextEntryOffset > (ULONG)(end - cursor))
        {
            break;
        }

        cursor += info->NextEntryOffset;
    }

    ExFreePoolWithTag(buffer, WPT_POOL_TAG);
    return found ? STATUS_SUCCESS : STATUS_NOT_FOUND;
}

// 内核方式结束线程的第一步：校验线程归属，并临时解除本驱动对该线程的保护。
// 真正的结束由用户态 OpenThread + TerminateThread 完成（内核未导出线程结束例程）。
static NTSTATUS WptPrepareThreadTerminate(
    _In_ ULONG ProcessId,
    _In_ ULONG ThreadId,
    _Out_ PULONG WasProtected)
{
    NTSTATUS status;

    *WasProtected = 0;

    status = WptValidateThreadOwner(ProcessId, ThreadId);
    if (!NT_SUCCESS(status))
    {
        return status;
    }

    if (WptIsTidProtected(ThreadId))
    {
        status = WptSetThreadProtected(ProcessId, ThreadId, FALSE);
        if (!NT_SUCCESS(status))
        {
            return status;
        }

        *WasProtected = 1;
    }

    return STATUS_SUCCESS;
}

// ------------------------------------------------------------------
// 设备与 IOCTL
// ------------------------------------------------------------------

// 设备控制：只处理白名单内的 IOCTL，其余直接拒绝
NTSTATUS WptDispatchDeviceControl(
    _In_ PDEVICE_OBJECT DeviceObject,
    _In_ PIRP Irp)
{
    PIO_STACK_LOCATION stack;
    PVOID buffer;
    NTSTATUS status = STATUS_INVALID_DEVICE_REQUEST;
    ULONG_PTR information = 0;
    ULONG OutputBufferLength;
    ULONG InputBufferLength;
    ULONG IoControlCode;

    UNREFERENCED_PARAMETER(DeviceObject);

    stack = IoGetCurrentIrpStackLocation(Irp);
    IoControlCode = stack->Parameters.DeviceIoControl.IoControlCode;
    InputBufferLength = stack->Parameters.DeviceIoControl.InputBufferLength;
    OutputBufferLength = stack->Parameters.DeviceIoControl.OutputBufferLength;
    // METHOD_BUFFERED：输入和输出共用同一个系统缓冲区
    buffer = Irp->AssociatedIrp.SystemBuffer;

    // 顺序执行，同一时间只处理一个请求（与原来的顺序队列行为一致）
    KeWaitForSingleObject(&g_IoLock, Executive, KernelMode, FALSE, NULL);

    switch (IoControlCode)
    {
    case IOCTL_WPT_PING:
    {
        PWPT_PING input = (PWPT_PING)buffer;
        PWPT_PING output = (PWPT_PING)buffer;

        if (buffer == NULL
            || InputBufferLength < sizeof(WPT_PING)
            || OutputBufferLength < sizeof(WPT_PING))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        output->Value = input->Value ^ 0x57505431UL;   // "WPT1"，可逆，仅用于连通性检查
        information = sizeof(WPT_PING);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_WPT_GET_VERSION:
    {
        ULONG* version = (ULONG*)buffer;

        if (buffer == NULL || OutputBufferLength < sizeof(ULONG))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        *version = (ULONG)WPT_DRIVER_VERSION;
        information = sizeof(ULONG);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_WPT_TERMINATE:
    {
        PWPT_TERMINATE_REQUEST input = (PWPT_TERMINATE_REQUEST)buffer;
        PWPT_RESULT output = (PWPT_RESULT)buffer;

        if (buffer == NULL
            || InputBufferLength < sizeof(WPT_TERMINATE_REQUEST)
            || OutputBufferLength < sizeof(WPT_RESULT))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        // 保护优先：驱动级结束进程同样不能绕过进程保护，
        // 必须先由 R3 取消保护（带确认）后再调用本 IOCTL。
        if (WptIsPidProtected(input->ProcessId))
        {
            output->Status = STATUS_ACCESS_DENIED;
            information = sizeof(WPT_RESULT);
            status = STATUS_SUCCESS;
            break;
        }

        output->Status = WptTerminateProcess(input->ProcessId, input->Method);
        information = sizeof(WPT_RESULT);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_WPT_SET_FROZEN:
    {
        PWPT_FREEZE_REQUEST input = (PWPT_FREEZE_REQUEST)buffer;
        PWPT_RESULT output = (PWPT_RESULT)buffer;

        if (buffer == NULL
            || InputBufferLength < sizeof(WPT_FREEZE_REQUEST)
            || OutputBufferLength < sizeof(WPT_RESULT))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        output->Status = WptSetFrozen(input->ProcessId, input->Freeze != 0);
        information = sizeof(WPT_RESULT);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_WPT_SET_PROTECTED:
    {
        PWPT_PROTECT_REQUEST input = (PWPT_PROTECT_REQUEST)buffer;
        PWPT_RESULT output = (PWPT_RESULT)buffer;

        if (buffer == NULL
            || InputBufferLength < sizeof(WPT_PROTECT_REQUEST)
            || OutputBufferLength < sizeof(WPT_RESULT))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        output->Status = WptSetProtected(input->ProcessId, input->Protect != 0);
        information = sizeof(WPT_RESULT);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_WPT_QUERY_PROTECTED:
    {
        PWPT_PROTECT_REQUEST input = (PWPT_PROTECT_REQUEST)buffer;
        PWPT_QUERY_PROTECTED_RESPONSE output = (PWPT_QUERY_PROTECTED_RESPONSE)buffer;
        ULONG processId;

        if (buffer == NULL
            || InputBufferLength < sizeof(WPT_PROTECT_REQUEST)
            || OutputBufferLength < sizeof(WPT_QUERY_PROTECTED_RESPONSE))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        // METHOD_BUFFERED 下输入输出共用缓冲区：先取 PID，再写输出
        processId = input->ProcessId;
        output->Protected = WptIsPidProtected(processId) ? 1 : 0;
        output->Status = STATUS_SUCCESS;
        information = sizeof(WPT_QUERY_PROTECTED_RESPONSE);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_WPT_QUERY_PROTECTED_LIST:
    {
        PWPT_PROTECTED_LIST_RESPONSE output = (PWPT_PROTECTED_LIST_RESPONSE)buffer;
        PULONG pids;
        ULONG capacity;
        ULONG total = 0;
        ULONG returned = 0;
        KIRQL irql;
        PLIST_ENTRY entry;

        if (buffer == NULL || OutputBufferLength < sizeof(WPT_PROTECTED_LIST_RESPONSE))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        pids = (PULONG)((PUCHAR)output + sizeof(WPT_PROTECTED_LIST_RESPONSE));
        capacity = (OutputBufferLength - sizeof(WPT_PROTECTED_LIST_RESPONSE)) / sizeof(ULONG);

        KeAcquireSpinLock(&g_ProtectLock, &irql);
        for (entry = g_ProtectedList.Flink;
             entry != &g_ProtectedList;
             entry = entry->Flink)
        {
            PWPT_PROTECTED_PID node = CONTAINING_RECORD(entry, WPT_PROTECTED_PID, Link);
            if (returned < capacity)
            {
                pids[returned] = node->ProcessId;
                returned++;
            }

            total++;
        }
        KeReleaseSpinLock(&g_ProtectLock, irql);

        output->Total = total;
        output->Returned = returned;
        output->Status = STATUS_SUCCESS;
        information = sizeof(WPT_PROTECTED_LIST_RESPONSE) + returned * sizeof(ULONG);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_WPT_QUERY_HANDLES:
    {
        PWPT_HANDLE_REQUEST input = (PWPT_HANDLE_REQUEST)buffer;
        PWPT_HANDLE_RESPONSE output = (PWPT_HANDLE_RESPONSE)buffer;

        if (buffer == NULL
            || InputBufferLength < sizeof(WPT_HANDLE_REQUEST)
            || OutputBufferLength < sizeof(WPT_HANDLE_RESPONSE))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        {
            ULONG informationLength = 0;
            status = WptQueryHandles(
                input->ProcessId,
                input->Direction,
                output,
                (ULONG)OutputBufferLength,
                &informationLength);
            information = informationLength;
        }
        break;
    }

    case IOCTL_WPT_CLOSE_HANDLE:
    {
        PWPT_CLOSE_HANDLE_REQUEST input = (PWPT_CLOSE_HANDLE_REQUEST)buffer;
        PWPT_RESULT output = (PWPT_RESULT)buffer;

        if (buffer == NULL
            || InputBufferLength < sizeof(WPT_CLOSE_HANDLE_REQUEST)
            || OutputBufferLength < sizeof(WPT_RESULT))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        output->Status = WptCloseProcessHandle(input->ProcessId, input->HandleValue);
        information = sizeof(WPT_RESULT);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_WPT_FORCE_DELETE_FILE:
    {
        PWPT_FORCE_DELETE_REQUEST input = (PWPT_FORCE_DELETE_REQUEST)buffer;
        PWPT_FORCE_DELETE_RESPONSE output = (PWPT_FORCE_DELETE_RESPONSE)buffer;
        ULONG closed = 0;
        ULONG pathChars;
        PWCH pathCopy;

        if (buffer == NULL
            || InputBufferLength < (ULONG)FIELD_OFFSET(WPT_FORCE_DELETE_REQUEST, Path)
            || OutputBufferLength < sizeof(WPT_FORCE_DELETE_RESPONSE))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        if (input->PathChars == 0
            || input->PathChars > 0x7FFE
            || InputBufferLength < (ULONG)FIELD_OFFSET(WPT_FORCE_DELETE_REQUEST, Path)
                + (input->PathChars + 1) * sizeof(WCHAR)
            || input->Path[input->PathChars] != L'\0')
        {
            status = STATUS_INVALID_PARAMETER;
            break;
        }

        // 保护优先：路径命中保护列表时直接拒绝驱动级删除。
        // 必须在写输出前判断（METHOD_BUFFERED 下输出会覆盖输入路径）。
        {
            UNICODE_STRING targetPath;

            targetPath.Buffer = input->Path;
            targetPath.Length = (USHORT)(input->PathChars * sizeof(WCHAR));
            targetPath.MaximumLength =
                (USHORT)((input->PathChars + 1) * sizeof(WCHAR));

            if (WptNtPathIsProtected(&targetPath))
            {
                output->Status = STATUS_ACCESS_DENIED;
                output->ClosedHandles = 0;
                output->Stage = 7;
                output->OpenMode = 0;
                information = sizeof(WPT_FORCE_DELETE_RESPONSE);
                status = STATUS_SUCCESS;
                break;
            }
        }

        // 关键：METHOD_BUFFERED 下输入输出共用同一块系统缓冲区，
        // 而响应里的 Stage/OpenMode 正好覆盖输入路径的起始位置（偏移 8），
        // 必须先复制路径，再写输出，否则路径会被清零导致解析失败。
        pathChars = input->PathChars;
        pathCopy = (PWCH)ExAllocatePoolUninitialized(
            NonPagedPoolNx, (pathChars + 1) * sizeof(WCHAR), WPT_POOL_TAG);
        if (pathCopy == NULL)
        {
            output->Status = STATUS_INSUFFICIENT_RESOURCES;
            output->ClosedHandles = 0;
            output->Stage = 0;
            output->OpenMode = 0;
            information = sizeof(WPT_FORCE_DELETE_RESPONSE);
            status = STATUS_SUCCESS;
            break;
        }

        RtlCopyMemory(pathCopy, input->Path, pathChars * sizeof(WCHAR));
        pathCopy[pathChars] = UNICODE_NULL;

        output->Status = WptForceDeleteFile(
            pathCopy,
            pathChars,
            &closed,
            &output->Stage,
            &output->OpenMode);
        output->ClosedHandles = closed;
        ExFreePoolWithTag(pathCopy, WPT_POOL_TAG);
        information = sizeof(WPT_FORCE_DELETE_RESPONSE);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_WPT_UNLOCK_FILE:
    {
        PWPT_FORCE_DELETE_REQUEST input = (PWPT_FORCE_DELETE_REQUEST)buffer;
        PWPT_UNLOCK_FILE_RESPONSE output = (PWPT_UNLOCK_FILE_RESPONSE)buffer;
        ULONG total = 0;
        ULONG closed = 0;
        ULONG skipped = 0;
        ULONG pathChars;
        PWCH pathCopy;

        if (buffer == NULL
            || InputBufferLength < (ULONG)FIELD_OFFSET(WPT_FORCE_DELETE_REQUEST, Path)
            || OutputBufferLength < sizeof(WPT_UNLOCK_FILE_RESPONSE))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        if (input->PathChars == 0
            || input->PathChars > 0x7FFE
            || InputBufferLength < (ULONG)FIELD_OFFSET(WPT_FORCE_DELETE_REQUEST, Path)
                + (input->PathChars + 1) * sizeof(WCHAR)
            || input->Path[input->PathChars] != L'\0')
        {
            status = STATUS_INVALID_PARAMETER;
            break;
        }

        // METHOD_BUFFERED 输入输出共用缓冲区：先复制路径，再写响应
        pathChars = input->PathChars;
        pathCopy = (PWCH)ExAllocatePoolUninitialized(
            NonPagedPoolNx, (pathChars + 1) * sizeof(WCHAR), WPT_POOL_TAG);
        if (pathCopy == NULL)
        {
            output->Status = STATUS_INSUFFICIENT_RESOURCES;
            output->TotalHandles = 0;
            output->ClosedHandles = 0;
            output->SkippedHandles = 0;
            information = sizeof(WPT_UNLOCK_FILE_RESPONSE);
            status = STATUS_SUCCESS;
            break;
        }

        RtlCopyMemory(pathCopy, input->Path, pathChars * sizeof(WCHAR));
        pathCopy[pathChars] = UNICODE_NULL;

        output->Status = WptUnlockFile(
            pathCopy,
            pathChars,
            &total,
            &closed,
            &skipped);
        output->TotalHandles = total;
        output->ClosedHandles = closed;
        output->SkippedHandles = skipped;

        ExFreePoolWithTag(pathCopy, WPT_POOL_TAG);
        information = sizeof(WPT_UNLOCK_FILE_RESPONSE);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_WPT_INSPECT_PATH:
    {
        PWPT_FORCE_DELETE_REQUEST input = (PWPT_FORCE_DELETE_REQUEST)buffer;
        PWPT_INSPECT_RESPONSE output = (PWPT_INSPECT_RESPONSE)buffer;
        ULONG pathChars;
        PWCH pathCopy;

        if (buffer == NULL
            || InputBufferLength < (ULONG)FIELD_OFFSET(WPT_FORCE_DELETE_REQUEST, Path)
            || OutputBufferLength < sizeof(WPT_INSPECT_RESPONSE))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        if (input->PathChars == 0
            || input->PathChars > 0x7FFE
            || InputBufferLength < (ULONG)FIELD_OFFSET(WPT_FORCE_DELETE_REQUEST, Path)
                + (input->PathChars + 1) * sizeof(WCHAR)
            || input->Path[input->PathChars] != L'\0')
        {
            status = STATUS_INVALID_PARAMETER;
            break;
        }

        // 与强制删除相同：先复制路径，再写输出（输出会覆盖输入路径）
        pathChars = input->PathChars;
        pathCopy = (PWCH)ExAllocatePoolUninitialized(
            NonPagedPoolNx, (pathChars + 1) * sizeof(WCHAR), WPT_POOL_TAG);
        if (pathCopy == NULL)
        {
            status = STATUS_INSUFFICIENT_RESOURCES;
            break;
        }

        RtlCopyMemory(pathCopy, input->Path, pathChars * sizeof(WCHAR));
        pathCopy[pathChars] = UNICODE_NULL;

        WptInspectPath(pathCopy, pathChars, output);
        ExFreePoolWithTag(pathCopy, WPT_POOL_TAG);
        information = sizeof(WPT_INSPECT_RESPONSE);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_WPT_FILE_ADD_PATH:
    case IOCTL_WPT_FILE_REMOVE_PATH:
        if (g_FileFilter == NULL)
        {
            // 当前驱动未启用（或未能注册）文件保护微过滤器
            status = STATUS_NOT_SUPPORTED;
            break;
        }

        status = WptFileHandlePathRequest(
            buffer,
            InputBufferLength,
            IoControlCode == IOCTL_WPT_FILE_ADD_PATH);
        break;

    case IOCTL_WPT_FILE_OCCUPY:
    case IOCTL_WPT_FILE_RELEASE:
        // 霸占依赖驱动常驻句柄，与微过滤器是否注册无关
        status = WptFileHandleOccupyRequest(
            buffer,
            InputBufferLength,
            IoControlCode == IOCTL_WPT_FILE_OCCUPY);
        break;

    case IOCTL_WPT_FILE_CLEAR_PATHS:
        WptFileClearPathsInternal();
        WptOccupyClearInternal();
        status = STATUS_SUCCESS;
        break;

    case IOCTL_WPT_FILE_QUERY_COUNT:
        if (g_FileFilter == NULL)
        {
            status = STATUS_NOT_SUPPORTED;
            break;
        }

        if (OutputBufferLength < sizeof(ULONG))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        if (buffer != NULL)
        {
            *(ULONG*)buffer = (ULONG)InterlockedCompareExchange(&g_FilePathCount, 0, 0);
            information = sizeof(ULONG);
        }

        status = STATUS_SUCCESS;
        break;

    case IOCTL_WPT_FILE_COPY:
    {
        PWPT_RESULT output = (PWPT_RESULT)buffer;

        if (buffer == NULL || OutputBufferLength < sizeof(WPT_RESULT))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        output->Status = WptHandleCopyRequest(buffer, InputBufferLength);
        information = sizeof(WPT_RESULT);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_WPT_FILE_CREATE_DIR:
    case IOCTL_WPT_FILE_DELETE_DIR:
    case IOCTL_WPT_FILE_CREATE_FILE:
    {
        PWPT_RESULT output = (PWPT_RESULT)buffer;
        UNICODE_STRING path;
        NTSTATUS resultStatus;

        if (buffer == NULL || OutputBufferLength < sizeof(WPT_RESULT))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        resultStatus = WptParseSinglePath(buffer, InputBufferLength, &path);
        if (NT_SUCCESS(resultStatus))
        {
            resultStatus = IoControlCode == IOCTL_WPT_FILE_CREATE_DIR
                ? WptCreateDirectoryKernel(&path)
                : IoControlCode == IOCTL_WPT_FILE_CREATE_FILE
                    ? WptCreateFileKernel(&path)
                    : WptNtPathIsProtected(&path)
                        ? STATUS_ACCESS_DENIED
                        : WptDeleteDirectoryKernel(&path);
        }

        output->Status = resultStatus;
        information = sizeof(WPT_RESULT);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_WPT_FILTER_STATUS:
    {
        PWPT_FILTER_STATUS_RESPONSE output = (PWPT_FILTER_STATUS_RESPONSE)buffer;

        if (buffer == NULL || OutputBufferLength < sizeof(WPT_FILTER_STATUS_RESPONSE))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        output->Status = g_FileFilterStatus;
        output->Registered = (g_FileFilter != NULL) ? 1 : 0;
        output->PathCount = (ULONG)InterlockedCompareExchange(&g_FilePathCount, 0, 0);
        output->Reserved = 0;
        information = sizeof(WPT_FILTER_STATUS_RESPONSE);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_WPT_SET_WINDOW_BAND:
    {
        PWPT_WINDOW_BAND_REQUEST input = (PWPT_WINDOW_BAND_REQUEST)buffer;
        PWPT_WINDOW_BAND_RESPONSE output = (PWPT_WINDOW_BAND_RESPONSE)buffer;

        if (buffer == NULL
            || InputBufferLength < sizeof(WPT_WINDOW_BAND_REQUEST)
            || OutputBufferLength < sizeof(WPT_WINDOW_BAND_RESPONSE))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        WptSetWindowBand(input->Window, input->Band, output);
        information = sizeof(WPT_WINDOW_BAND_RESPONSE);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_WPT_READ_MEMORY:
    {
        PWPT_MEMORY_REQUEST input = (PWPT_MEMORY_REQUEST)buffer;
        PWPT_MEMORY_READ_RESPONSE output = (PWPT_MEMORY_READ_RESPONSE)buffer;
        PUCHAR destination;
        PEPROCESS targetProcess = NULL;

        if (buffer == NULL
            || InputBufferLength < sizeof(WPT_MEMORY_REQUEST)
            || OutputBufferLength < sizeof(WPT_MEMORY_READ_RESPONSE))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        // 长度非法或输出缓冲区装不下：返回明确错误，不访问目标地址
        if (input->Length == 0
            || input->Length > WPT_MEMORY_MAX_LENGTH
            || OutputBufferLength < sizeof(WPT_MEMORY_READ_RESPONSE) + input->Length)
        {
            output->Status = STATUS_INVALID_PARAMETER;
            output->Read = 0;
            output->Requested = input->Length;
            output->Reserved = 0;
            information = sizeof(WPT_MEMORY_READ_RESPONSE);
            status = STATUS_SUCCESS;
            break;
        }

        destination = (PUCHAR)buffer + sizeof(WPT_MEMORY_READ_RESPONSE);
        // 先清零：不可读的页保持 00（用户态要求「无法读取的显示为 00」）
        RtlZeroMemory(destination, input->Length);

        // 指定进程时读取目标进程地址空间；否则保持原有（当前进程 / 内核地址）行为
        if (input->ProcessId != 0)
        {
            if (!NT_SUCCESS(PsLookupProcessByProcessId(
                    (HANDLE)(ULONG_PTR)input->ProcessId, &targetProcess)))
            {
                output->Status = STATUS_INVALID_PARAMETER;
                output->Read = 0;
                output->Requested = input->Length;
                output->Reserved = 0;
                information = sizeof(WPT_MEMORY_READ_RESPONSE);
                status = STATUS_SUCCESS;
                break;
            }
        }

        output->Requested = input->Length;
        output->Read = WptReadMemorySafe(
            input->Address, destination, input->Length, targetProcess);
        output->Reserved = 0;
        output->Status = STATUS_SUCCESS;
        information = sizeof(WPT_MEMORY_READ_RESPONSE) + input->Length;
        status = STATUS_SUCCESS;

        if (targetProcess != NULL)
        {
            ObDereferenceObject(targetProcess);
        }

        break;
    }

    case IOCTL_WPT_WRITE_MEMORY:
    {
        PWPT_MEMORY_REQUEST input = (PWPT_MEMORY_REQUEST)buffer;
        PWPT_MEMORY_WRITE_RESPONSE output = (PWPT_MEMORY_WRITE_RESPONSE)buffer;
        const UCHAR* source;
        ULONG written = 0;
        NTSTATUS resultStatus;
        PEPROCESS targetProcess = NULL;

        if (buffer == NULL
            || OutputBufferLength < sizeof(WPT_MEMORY_WRITE_RESPONSE))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        if (InputBufferLength < sizeof(WPT_MEMORY_REQUEST)
            || input->Length == 0
            || input->Length > WPT_MEMORY_MAX_LENGTH
            || InputBufferLength < sizeof(WPT_MEMORY_REQUEST) + input->Length)
        {
            output->Status = STATUS_INVALID_PARAMETER;
            output->Written = 0;
            information = sizeof(WPT_MEMORY_WRITE_RESPONSE);
            status = STATUS_SUCCESS;
            break;
        }

        if (input->ProcessId != 0)
        {
            if (!NT_SUCCESS(PsLookupProcessByProcessId(
                    (HANDLE)(ULONG_PTR)input->ProcessId, &targetProcess)))
            {
                output->Status = STATUS_INVALID_PARAMETER;
                output->Written = 0;
                information = sizeof(WPT_MEMORY_WRITE_RESPONSE);
                status = STATUS_SUCCESS;
                break;
            }
        }

        source = (const UCHAR*)buffer + sizeof(WPT_MEMORY_REQUEST);
        resultStatus = WptWriteMemorySafe(
            input->Address, source, input->Length, targetProcess, &written);

        // 写头部会覆盖输入数据区，但此时数据已经使用完毕
        output->Status = resultStatus;
        output->Written = written;
        information = sizeof(WPT_MEMORY_WRITE_RESPONSE);
        status = STATUS_SUCCESS;

        if (targetProcess != NULL)
        {
            ObDereferenceObject(targetProcess);
        }

        break;
    }

    case IOCTL_WPT_SCAN_MEMORY:
    {
        PWPT_SCAN_REQUEST input = (PWPT_SCAN_REQUEST)buffer;
        PWPT_SCAN_RESPONSE output = (PWPT_SCAN_RESPONSE)buffer;
        const UCHAR* pattern;
        const UCHAR* wildcard;
        ULONG wildcardBytes;
        ULONG expectedInput;
        ULONG maxHits;
        ULONG maxHitsByOutput;
        ULONG hitCount = 0;
        ULONG scanned = 0;
        ULONG truncated = 0;
        PEPROCESS targetProcess = NULL;
        NTSTATUS result;

        if (buffer == NULL
            || InputBufferLength < sizeof(WPT_SCAN_REQUEST)
            || OutputBufferLength < sizeof(WPT_SCAN_RESPONSE))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        // 参数合法性：pattern 长度、扫描长度
        if (input->PatternLength == 0
            || input->PatternLength > WPT_SCAN_MAX_PATTERN
            || input->Length == 0
            || input->Length > WPT_SCAN_MAX_LENGTH)
        {
            output->Status = STATUS_INVALID_PARAMETER;
            output->Scanned = 0;
            output->HitCount = 0;
            output->Truncated = 0;
            information = sizeof(WPT_SCAN_RESPONSE);
            status = STATUS_SUCCESS;
            break;
        }

        // 输入必须容纳 header + pattern + wildcard 位图
        wildcardBytes = (input->PatternLength + 7) / 8;
        expectedInput = sizeof(WPT_SCAN_REQUEST) + input->PatternLength + wildcardBytes;
        if (InputBufferLength < expectedInput)
        {
            output->Status = STATUS_INVALID_PARAMETER;
            output->Scanned = 0;
            output->HitCount = 0;
            output->Truncated = 0;
            information = sizeof(WPT_SCAN_RESPONSE);
            status = STATUS_SUCCESS;
            break;
        }

        // 输出容量限制实际可返回的命中数
        maxHitsByOutput = (OutputBufferLength - sizeof(WPT_SCAN_RESPONSE)) / sizeof(ULONG_PTR);
        maxHits = input->MaxHits;
        if (maxHits > WPT_SCAN_MAX_HITS)
        {
            maxHits = WPT_SCAN_MAX_HITS;
        }

        if (maxHits > maxHitsByOutput)
        {
            maxHits = maxHitsByOutput;
        }

        if (maxHits == 0)
        {
            output->Status = STATUS_INVALID_PARAMETER;
            output->Scanned = 0;
            output->HitCount = 0;
            output->Truncated = 0;
            information = sizeof(WPT_SCAN_RESPONSE);
            status = STATUS_SUCCESS;
            break;
        }

        pattern = (const UCHAR*)buffer + sizeof(WPT_SCAN_REQUEST);
        wildcard = pattern + input->PatternLength;

        if (input->ProcessId != 0)
        {
            if (!NT_SUCCESS(PsLookupProcessByProcessId(
                    (HANDLE)(ULONG_PTR)input->ProcessId, &targetProcess)))
            {
                output->Status = STATUS_INVALID_PARAMETER;
                output->Scanned = 0;
                output->HitCount = 0;
                output->Truncated = 0;
                information = sizeof(WPT_SCAN_RESPONSE);
                status = STATUS_SUCCESS;
                break;
            }
        }
        else
        {
            targetProcess = PsGetCurrentProcess();
            ObReferenceObject(targetProcess);
        }

        result = WptScanProcessMemory(
            targetProcess,
            input->Address,
            input->Length,
            pattern,
            wildcard,
            input->PatternLength,
            (ULONG_PTR*)((PUCHAR)buffer + sizeof(WPT_SCAN_RESPONSE)),
            maxHits,
            &hitCount,
            &scanned,
            &truncated);

        output->Status = result;
        output->Scanned = scanned;
        output->HitCount = hitCount;
        output->Truncated = truncated;
        information = sizeof(WPT_SCAN_RESPONSE) + hitCount * sizeof(ULONG_PTR);
        status = STATUS_SUCCESS;

        if (targetProcess != NULL)
        {
            ObDereferenceObject(targetProcess);
        }

        break;
    }

    case IOCTL_WPT_ENUM_THREADS:
    {
        PWPT_THREAD_REQUEST input = (PWPT_THREAD_REQUEST)buffer;
        PWPT_THREAD_LIST_RESPONSE output = (PWPT_THREAD_LIST_RESPONSE)buffer;
        PWPT_THREAD_ENTRY entries;
        ULONG capacity;
        ULONG total = 0;
        NTSTATUS result;

        if (buffer == NULL
            || InputBufferLength < sizeof(WPT_THREAD_REQUEST)
            || OutputBufferLength < sizeof(WPT_THREAD_LIST_RESPONSE))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        capacity = (OutputBufferLength - sizeof(WPT_THREAD_LIST_RESPONSE))
            / sizeof(WPT_THREAD_ENTRY);
        entries = (PWPT_THREAD_ENTRY)(
            (PUCHAR)buffer + sizeof(WPT_THREAD_LIST_RESPONSE));
        RtlZeroMemory(entries, (SIZE_T)capacity * sizeof(WPT_THREAD_ENTRY));

        result = WptBuildThreadList(input->ProcessId, entries, capacity, &total);

        output->Status = result;
        output->Total = total;
        output->Returned = total < capacity ? total : capacity;
        output->Reserved = 0;
        information = sizeof(WPT_THREAD_LIST_RESPONSE)
            + (ULONG_PTR)output->Returned * sizeof(WPT_THREAD_ENTRY);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_WPT_TERMINATE_THREAD:
    {
        PWPT_THREAD_TERMINATE_REQUEST input = (PWPT_THREAD_TERMINATE_REQUEST)buffer;
        PWPT_THREAD_TERMINATE_RESPONSE output = (PWPT_THREAD_TERMINATE_RESPONSE)buffer;
        ULONG processId;
        ULONG threadId;
        ULONG wasProtected = 0;

        if (buffer == NULL
            || InputBufferLength < sizeof(WPT_THREAD_TERMINATE_REQUEST)
            || OutputBufferLength < sizeof(WPT_THREAD_TERMINATE_RESPONSE))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        processId = input->ProcessId;
        threadId = input->ThreadId;
        output->Status = WptPrepareThreadTerminate(processId, threadId, &wasProtected);
        output->WasProtected = wasProtected;
        information = sizeof(WPT_THREAD_TERMINATE_RESPONSE);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_WPT_PROTECT_THREAD:
    {
        PWPT_THREAD_PROTECT_REQUEST input = (PWPT_THREAD_PROTECT_REQUEST)buffer;
        PWPT_RESULT output = (PWPT_RESULT)buffer;
        ULONG processId;
        ULONG threadId;
        ULONG protect;

        if (buffer == NULL
            || InputBufferLength < sizeof(WPT_THREAD_PROTECT_REQUEST)
            || OutputBufferLength < sizeof(WPT_RESULT))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        processId = input->ProcessId;
        threadId = input->ThreadId;
        protect = input->Protect;
        output->Status = WptSetThreadProtected(processId, threadId, protect != 0);
        information = sizeof(WPT_RESULT);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_WPT_RW_SET_ENABLED:
    {
        PWPT_RW_CONFIG_REQUEST input = (PWPT_RW_CONFIG_REQUEST)buffer;
        PWPT_RESULT output = (PWPT_RESULT)buffer;

        if (buffer == NULL
            || InputBufferLength < sizeof(WPT_RW_CONFIG_REQUEST)
            || OutputBufferLength < sizeof(WPT_RESULT))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        g_RwIgnorePid = input->IgnoreProcessId;
        InterlockedExchange(&g_RwEnabled, input->Enabled != 0 ? 1 : 0);
        if (input->Enabled == 0)
        {
            WptRwResetEvents();
        }

        output->Status = STATUS_SUCCESS;
        information = sizeof(WPT_RESULT);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_WPT_RW_ADD_BAIT:
    {
        UNICODE_STRING path;
        PWPT_RESULT output = (PWPT_RESULT)buffer;
        NTSTATUS resultStatus;

        if (buffer == NULL || OutputBufferLength < sizeof(WPT_RESULT))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        resultStatus = WptParseSinglePath(buffer, InputBufferLength, &path);
        if (NT_SUCCESS(resultStatus))
        {
            resultStatus = WptRwAddBaitInternal(&path);
        }

        output->Status = resultStatus;
        information = sizeof(WPT_RESULT);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_WPT_RW_CLEAR_BAITS:
    {
        PWPT_RESULT output = (PWPT_RESULT)buffer;

        if (buffer == NULL || OutputBufferLength < sizeof(WPT_RESULT))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        WptRwClearBaitsInternal();
        WptRwResetEvents();
        output->Status = STATUS_SUCCESS;
        information = sizeof(WPT_RESULT);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_WPT_RW_POLL:
    {
        PWPT_RW_ALERT output = (PWPT_RW_ALERT)buffer;
        KIRQL irql;

        if (buffer == NULL || OutputBufferLength < sizeof(WPT_RW_ALERT))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        RtlZeroMemory(output, sizeof(WPT_RW_ALERT));

        KeAcquireSpinLock(&g_RwEventLock, &irql);
        if (g_RwAlertCount > 0)
        {
            PWPT_RW_ALERT_ENTRY entry = &g_RwAlerts[g_RwAlertHead];
            output->Present = 1;
            output->ProcessId = entry->ProcessId;
            output->EventCount = entry->EventCount;
            output->FirstTick = entry->FirstTick;
            output->LastTick = entry->LastTick;

            g_RwAlertHead = (g_RwAlertHead + 1) % WPT_RW_ALERT_QUEUE;
            g_RwAlertCount--;
        }
        KeReleaseSpinLock(&g_RwEventLock, irql);

        information = sizeof(WPT_RW_ALERT);
        status = STATUS_SUCCESS;
        break;
    }

    case IOCTL_WPT_RW_RELEASE:
    {
        PWPT_PROTECT_REQUEST input = (PWPT_PROTECT_REQUEST)buffer;
        PWPT_RESULT output = (PWPT_RESULT)buffer;

        if (buffer == NULL
            || InputBufferLength < sizeof(WPT_PROTECT_REQUEST)
            || OutputBufferLength < sizeof(WPT_RESULT))
        {
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        WptRwReleaseProcess(input->ProcessId);
        output->Status = STATUS_SUCCESS;
        information = sizeof(WPT_RESULT);
        status = STATUS_SUCCESS;
        break;
    }

    default:
        // 未定义的 IOCTL：不执行任何操作
        status = STATUS_INVALID_DEVICE_REQUEST;
        break;
    }

    KeReleaseMutex(&g_IoLock, FALSE);

    Irp->IoStatus.Status = status;
    Irp->IoStatus.Information = information;
    IoCompleteRequest(Irp, IO_NO_INCREMENT);
    return status;
}

// 创建 / 关闭：设备独占，直接放行
NTSTATUS WptDispatchCreateClose(
    _In_ PDEVICE_OBJECT DeviceObject,
    _In_ PIRP Irp)
{
    UNREFERENCED_PARAMETER(DeviceObject);

    Irp->IoStatus.Status = STATUS_SUCCESS;
    Irp->IoStatus.Information = 0;
    IoCompleteRequest(Irp, IO_NO_INCREMENT);
    return STATUS_SUCCESS;
}

// 创建设备与符号链接
static NTSTATUS WptCreateDevice(_In_ PDRIVER_OBJECT DriverObject)
{
    // 只允许 SYSTEM 与本机管理员打开设备，避免普通进程误用
    static const GUID deviceClassGuid =
        { 0x8f3a0d52, 0x6b1e, 0x4c2a, { 0x9e, 0x11, 0x5a, 0x7c, 0x3d, 0x64, 0x02, 0xaf } };

    NTSTATUS status;
    UNICODE_STRING deviceName;
    UNICODE_STRING symbolicLink;
    UNICODE_STRING sddl;

    RtlInitUnicodeString(&deviceName, WPT_DEVICE_NAME);
    RtlInitUnicodeString(&symbolicLink, WPT_SYMBOLIC_LINK);
    RtlInitUnicodeString(&sddl, L"D:P(A;;GA;;;SY)(A;;GA;;;BA)");

    // 允许多个句柄同时打开：进程页查询与文件保护 IOCTL 可能并发，
    // 所有 IOCTL 已由 g_IoLock 串行处理，无需独占设备
    status = IoCreateDeviceSecure(
        DriverObject,
        0,
        &deviceName,
        FILE_DEVICE_UNKNOWN,
        FILE_DEVICE_SECURE_OPEN,
        FALSE,
        &sddl,
        &deviceClassGuid,
        &g_DeviceObject);
    if (!NT_SUCCESS(status))
    {
        return status;
    }

    g_DeviceObject->Flags |= DO_BUFFERED_IO;

    status = IoCreateSymbolicLink(&symbolicLink, &deviceName);
    if (!NT_SUCCESS(status))
    {
        IoDeleteDevice(g_DeviceObject);
        g_DeviceObject = NULL;
        return status;
    }

    DriverObject->MajorFunction[IRP_MJ_CREATE] = WptDispatchCreateClose;
    DriverObject->MajorFunction[IRP_MJ_CLOSE] = WptDispatchCreateClose;
    DriverObject->MajorFunction[IRP_MJ_DEVICE_CONTROL] = WptDispatchDeviceControl;
    // 注册卸载例程：SCM 才能通过 sc stop / ControlService 动态停止驱动
    DriverObject->DriverUnload = WptDriverUnload;

    g_DeviceObject->Flags &= ~DO_DEVICE_INITIALIZING;
    return STATUS_SUCCESS;
}

// 驱动卸载：微过滤器注册失败时由本回调清理；注册成功时由 WptFileFilterUnload 清理
VOID WptDriverUnload(_In_ PDRIVER_OBJECT DriverObject)
{
    UNREFERENCED_PARAMETER(DriverObject);

    WptCleanupAll();
}

NTSTATUS DriverEntry(
    _In_ PDRIVER_OBJECT DriverObject,
    _In_ PUNICODE_STRING RegistryPath)
{
    NTSTATUS status;
    RTL_OSVERSIONINFOW versionInfo;

    UNREFERENCED_PARAMETER(RegistryPath);

    // 1) 仅支持 Windows 10 及以上：更低版本直接返回加载错误
    RtlZeroMemory(&versionInfo, sizeof(versionInfo));
    versionInfo.dwOSVersionInfoSize = sizeof(versionInfo);
    if (!NT_SUCCESS(RtlGetVersion(&versionInfo)) || versionInfo.dwMajorVersion < 10)
    {
        return STATUS_NOT_SUPPORTED;
    }

    // 2) 从已加载模块链表隐藏本驱动（Flags 0x20）
    if (DriverObject->DriverSection != NULL)
    {
        PWPT_LDR_DATA ldr = (PWPT_LDR_DATA)DriverObject->DriverSection;
        ldr->Flags |= 0x20;
    }

    // 3) 保护列表锁、IOCTL 串行锁与文件保护路径锁
    KeInitializeSpinLock(&g_ProtectLock);
    InitializeListHead(&g_ProtectedList);
    InitializeListHead(&g_ProtectedThreadList);
    g_ProtectedCount = 0;
    g_ProtectedThreadCount = 0;
    g_ObRegistration = NULL;
    KeInitializeMutex(&g_IoLock, 0);

    ExInitializeResourceLite(&g_FilePathLock);
    InitializeListHead(&g_FilePathList);
    g_FilePathCount = 0;
    g_FilePathInitialized = TRUE;

    // 内核霸占状态
    ExInitializeResourceLite(&g_OccupyLock);
    InitializeListHead(&g_OccupyList);
    g_OccupyCount = 0;
    g_OccupyInitialized = TRUE;

    g_CleanupDone = 0;
    g_FileFilter = NULL;
    g_FileFilterStatus = STATUS_NOT_SUPPORTED;

    // 勒索病毒防护状态
    ExInitializeResourceLite(&g_RwBaitLock);
    InitializeListHead(&g_RwBaitList);
    g_RwBaitCount = 0;
    g_RwInitialized = TRUE;
    g_RwEnabled = 0;
    g_RwIgnorePid = 0;
    KeInitializeSpinLock(&g_RwEventLock);
    RtlZeroMemory(g_RwTracks, sizeof(g_RwTracks));
    RtlZeroMemory(g_RwAlerts, sizeof(g_RwAlerts));
    g_RwAlertHead = 0;
    g_RwAlertTail = 0;
    g_RwAlertCount = 0;

    // 4) 创建设备、符号链接并注册卸载例程
    status = WptCreateDevice(DriverObject);
    if (!NT_SUCCESS(status))
    {
        ExDeleteResourceLite(&g_FilePathLock);
        g_FilePathInitialized = FALSE;
        if (g_RwInitialized)
        {
            ExDeleteResourceLite(&g_RwBaitLock);
            g_RwInitialized = FALSE;
        }
        return status;
    }

    // 5) 文件保护微过滤器：先由驱动自己补齐实例注册表（不依赖 INF / 用户态预写），
    //    再注册并启动。服务需以文件系统驱动类型加载。
    //    注册失败不影响进程管理等其余功能：设备与 IOCTL 已就绪，仅文件保护不可用。
    WptEnsureFilterInstanceRegistry();
    g_FileFilterStatus = WptFileRegisterFilter(DriverObject);

    return STATUS_SUCCESS;
}
