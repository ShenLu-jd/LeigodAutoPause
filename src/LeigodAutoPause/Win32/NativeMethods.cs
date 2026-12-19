using System.Runtime.InteropServices;

namespace LeigodAutoPause.Win32;

// 统一使用 unsafe 指针与 ExactSpelling=true，避免运行时反射封送并消除 Native AOT 警告。
internal static unsafe class NativeMethods
{
    // ---- 控制台与标准句柄 ----
    public const uint ATTACH_PARENT_PROCESS = 0xFFFFFFFF;
    public const int STD_INPUT_HANDLE = -10;
    public const int STD_OUTPUT_HANDLE = -11;
    public const int STD_ERROR_HANDLE = -12;
    public const uint FILE_TYPE_DISK = 0x0001;
    public const uint FILE_TYPE_PIPE = 0x0003;
    // WriteConsoleInputW 键盘事件类型与回车虚拟键码，用于在 WinExe CLI 退出后触发父终端重绘提示符。
    public const ushort KEY_EVENT = 0x0001;
    public const ushort VK_RETURN = 0x000D;

    // ---- Toolhelp 进程快照 ----
    public const uint TH32CS_SNAPPROCESS = 0x00000002;
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    public const int ERROR_NO_MORE_FILES = 18;
    public static readonly nint INVALID_HANDLE_VALUE = -1;

    // ---- 隐藏消息窗口、关机/休眠广播与守护控制消息 ----
    public const uint WS_EX_TOOLWINDOW = 0x00000080;
    public const uint WS_OVERLAPPED = 0x00000000;
    public const uint WM_DESTROY = 0x0002;
    public const uint WM_CLOSE = 0x0010;
    public const uint WM_QUERYENDSESSION = 0x0011;
    public const uint WM_ENDSESSION = 0x0016;
    public const uint WM_POWERBROADCAST = 0x0218;
    public const uint WM_APP = 0x8000;
    // 自定义应用消息：预留给跨线程通知投递。
    public const uint WM_APP_SHOW_NOTIFY = WM_APP + 2;
    // 自定义应用消息：通知后台守护窗口停止消息循环并退出。
    public const uint WM_APP_STOP_DAEMON = WM_APP + 3;

    // 电源广播参数：即将进入睡眠/休眠。
    public const nint PBT_APMSUSPEND = 0x0004;
    // 电源广播参数：系统自动唤醒（无人工操作也触发，用于重置暂停去重标记）。
    public const nint PBT_APMRESUMEAUTOMATIC = 0x0012;
    // 电源广播参数：用户触发的从睡眠/休眠恢复。
    public const nint PBT_APMRESUMESUSPEND = 0x0007;

    // 会话锁屏/解锁状态变化消息（需先通过 WTSRegisterSessionNotification 注册）。
    public const uint WM_WTSSESSION_CHANGE = 0x02B1;
    // 仅监听当前登录会话的锁屏/解锁事件。
    public const uint NOTIFY_FOR_THIS_SESSION = 0;
    // WTS 会话事件：进入锁屏状态。
    public const nint WTS_SESSION_LOCK = 0x7;
    // WTS 会话事件：用户已解锁并回到桌面交互状态。
    public const nint WTS_SESSION_UNLOCK = 0x8;
    // SHQueryUserNotificationState 返回值：锁屏、屏保运行或快速切换用户中（此时系统会吞掉托盘气泡）。
    public const int QUNS_NOT_PRESENT = 1;
    // SHQueryUserNotificationState 返回值：当前前台运行着独占全屏 Direct3D 游戏。
    public const int QUNS_RUNNING_D3D_FULL_SCREEN = 3;

    // ---- 系统托盘临时气泡通知 ----
    public const uint NIM_ADD = 0x00000000;
    public const uint NIM_MODIFY = 0x00000001;
    public const uint NIM_DELETE = 0x00000002;
    public const uint NIF_MESSAGE = 0x00000001;
    public const uint NIF_ICON = 0x00000002;
    public const uint NIF_TIP = 0x00000004;
    public const uint NIF_INFO = 0x00000010;
    public const uint NIIF_INFO = 0x00000001;
    // 警告级气泡图标标志，用于未暂停强提醒兜底。
    public const uint NIIF_WARNING = 0x00000002;
    public const uint NIIF_NOSOUND = 0x00000010;

    public const int IDI_APPLICATION = 32512;
    // LoadImageW 图标资源类型与共享句柄标志（共享图标无需手动 DestroyIcon）。
    public const uint IMAGE_ICON = 1;
    public const uint LR_SHARED = 0x00008000;

    // ---- Windows DPAPI ----
    // 禁止 DPAPI 在后台静默加解密期间弹出任何交互界面。
    public const uint CRYPTPROTECT_UI_FORBIDDEN = 0x00000001;

    public delegate nint WndProcDelegate(nint hWnd, uint msg, nuint wParam, nint lParam);

    // Win32 INPUT_RECORD 的键盘事件布局（EventType 占 2 字节 + 2 字节对齐填充 + 16 字节 KEY_EVENT_RECORD，总长 20 字节）。
    [StructLayout(LayoutKind.Explicit, Size = 20)]
    public struct INPUT_RECORD_KEY
    {
        // 事件类型：键盘事件固定为 KEY_EVENT (0x0001)。
        [FieldOffset(0)] public ushort EventType;
        // 1 表示按键按下，0 表示按键释放。
        [FieldOffset(4)] public int bKeyDown;
        // 按键重复次数（通常为 1）。
        [FieldOffset(8)] public ushort wRepeatCount;
        // 虚拟键码（如回车 VK_RETURN = 0x000D）。
        [FieldOffset(10)] public ushort wVirtualKeyCode;
        // 硬件扫描码（软注入可置 0）。
        [FieldOffset(12)] public ushort wVirtualScanCode;
        // 对应的 UTF-16 字符（回车为 '\r'）。
        [FieldOffset(14)] public char UnicodeChar;
        // 修饰键状态标志位。
        [FieldOffset(16)] public uint dwControlKeyState;
    }

    // Toolhelp 进程快照条目，szExeFile 为最大 MAX_PATH(260) 的 UTF-16 零终止进程文件名。
    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public nuint th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        public fixed char szExeFile[260];
    }

    // Win32 二维屏幕坐标点（像素）。
    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    // Win32 消息队列条目。
    [StructLayout(LayoutKind.Sequential)]
    public struct MSG
    {
        public nint hwnd;
        public uint message;
        public nuint wParam;
        public nint lParam;
        public uint time;
        public POINT pt;
        public uint lPrivate;
    }

    // 窗口类注册信息，lpfnWndProc 指向 Native AOT 非托管回调函数指针。
    [StructLayout(LayoutKind.Sequential)]
    public struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint> lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public char* lpszMenuName;
        public char* lpszClassName;
        public nint hIconSm;
    }

    // Shell_NotifyIconW 托盘与气泡通知数据结构；szTip/szInfo/szInfoTitle 长度均为固定 UTF-16 字符上限，uTimeoutOrVersion 单位为 ms。
    [StructLayout(LayoutKind.Sequential)]
    public struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        public fixed char szTip[128];
        public uint dwState;
        public uint dwStateMask;
        public fixed char szInfo[256];
        public uint uTimeoutOrVersion;
        public fixed char szInfoTitle[64];
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    // DPAPI 输入/输出字节缓冲区描述符，cbData 单位为字节，pbData 在输出端需通过 LocalFree 释放。
    [StructLayout(LayoutKind.Sequential)]
    public struct DATA_BLOB
    {
        public uint cbData;
        public byte* pbData;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AttachConsole(uint dwProcessId);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FreeConsole();

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetNumberOfConsoleInputEvents(nint hConsoleInput, out uint lpcNumberOfEvents);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WriteConsoleInputW(
        nint hConsoleInput,
        INPUT_RECORD_KEY* lpBuffer,
        uint nLength,
        out uint lpNumberOfEventsWritten);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    public static extern nint GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    public static extern uint GetFileType(nint hFile);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    public static extern nint GetModuleHandleW(char* lpModuleName);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    public static extern nint CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool Process32FirstW(nint hSnapshot, PROCESSENTRY32W* lppe);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool Process32NextW(nint hSnapshot, PROCESSENTRY32W* lppe);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(nint hObject);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    public static extern nint OpenProcess(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwProcessId);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryFullProcessImageNameW(
        nint hProcess,
        uint dwFlags,
        char* lpExeName,
        uint* lpdwSize);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    public static extern nint LocalFree(nint hMem);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    public static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetProcessWorkingSetSize(nint hProcess, nint dwMinimumWorkingSetSize, nint dwMaximumWorkingSetSize);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    public static extern ushort RegisterClassExW(WNDCLASSEXW* lpwcx);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    public static extern nint CreateWindowExW(
        uint dwExStyle,
        char* lpClassName,
        char* lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    public static extern nint DefWindowProcW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    public static extern int GetMessageW(MSG* lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool TranslateMessage(MSG* lpMsg);

    [DllImport("user32.dll", ExactSpelling = true)]
    public static extern nint DispatchMessageW(MSG* lpMsg);

    [DllImport("user32.dll", ExactSpelling = true)]
    public static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PostMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    public static extern nint FindWindowW(char* lpClassName, char* lpWindowName);

    [DllImport("user32.dll", ExactSpelling = true)]
    public static extern nint GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    public static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool EnumWindows(delegate* unmanaged[Stdcall]<nint, nint, int> lpEnumFunc, nint lParam);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ShutdownBlockReasonCreate(nint hWnd, char* pwszReason);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ShutdownBlockReasonDestroy(nint hWnd);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    public static extern nint LoadIconW(nint hInstance, nint lpIconName);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    public static extern nint LoadImageW(nint hInst, nint name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("shell32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool Shell_NotifyIconW(uint dwMessage, NOTIFYICONDATAW* lpData);

    [DllImport("shell32.dll", ExactSpelling = true)]
    public static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("wtsapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WTSRegisterSessionNotification(nint hWnd, uint dwFlags);

    [DllImport("wtsapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WTSUnRegisterSessionNotification(nint hWnd);

    /// <summary>
    /// 通知 Windows 温和收缩当前进程的冷物理工作集（参数均为 -1），不丢弃任何业务状态，仅释放已不再频繁访问的冷页。
    /// </summary>
    public static void TrimCurrentProcessWorkingSet()
    {
        try
        {
            _ = SetProcessWorkingSetSize(GetCurrentProcess(), -1, -1);
        }
        catch
        {
            // 工作集裁剪属于纯优化行为，失败不影响守护正常运行。
        }
    }

    /// <summary>
    /// 检测当前前台是否处于独占全屏 Direct3D 模式（<see cref="QUNS_RUNNING_D3D_FULL_SCREEN"/>），
    /// 命中时返回前台窗口所属进程 PID；否则返回 null。
    /// </summary>
    public static uint? TryGetExclusiveFullscreenD3dPid()
    {
        try
        {
            int hr = SHQueryUserNotificationState(out int state);
            if (hr != 0 || state != QUNS_RUNNING_D3D_FULL_SCREEN)
            {
                return null;
            }

            nint fg = GetForegroundWindow();
            if (fg == 0)
            {
                return null;
            }

            _ = GetWindowThreadProcessId(fg, out uint pid);
            return pid > 4 ? pid : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 检测当前桌面是否处于锁屏、屏保或未就绪状态（<see cref="QUNS_NOT_PRESENT"/>）。
    /// 接口调用失败时保守返回 false，避免无限暂缓提醒。
    /// </summary>
    public static bool IsWorkstationLockedOrAbsent()
    {
        try
        {
            int hr = SHQueryUserNotificationState(out int state);
            return hr == 0 && state == QUNS_NOT_PRESENT;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("crypt32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CryptProtectData(
        DATA_BLOB* pDataIn,
        char* szDataDescr,
        DATA_BLOB* pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        DATA_BLOB* pDataOut);

    [DllImport("crypt32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CryptUnprotectData(
        DATA_BLOB* pDataIn,
        char** ppszDataDescr,
        DATA_BLOB* pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        DATA_BLOB* pDataOut);
}
