using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace LeigodAutoPause.Win32;

/// <summary>
/// 单条活动进程快照信息。
/// </summary>
/// <param name="ProcessId">Windows 进程 PID（0/4 为系统核心伪进程，通常不查询路径）。</param>
/// <param name="ExeName">进程可执行文件名（如 <c>GTA5_Enhanced.exe</c>）。</param>
/// <param name="FullPath">进程镜像完整绝对路径；受权限或反作弊保护无法打开句柄时为 null。</param>
internal readonly record struct RunningProcessInfo(uint ProcessId, string ExeName, string? FullPath);

// 采用 Win32 Toolhelp 快照而非 Process.GetProcesses() 或 WMI，避免全量托管对象分配与 AOT 反射开销。
internal static unsafe class ProcessSnapshot
{
    // 查询进程完整镜像路径时使用的固定字符缓冲区上限（覆盖长目录路径）。
    private const int MaxImagePathChars = 1024;
    // 当前线程在 EnumWindows 枚举期间收集可见窗口所属 PID 的临时集合（避免非托管回调闭包分配）。
    [ThreadStatic]
    private static HashSet<uint>? _enumVisiblePids;

    /// <summary>
    /// 通过操作系统进程快照检查指定可执行文件名（忽略大小写，如 <c>leigod.exe</c>）是否正在运行。
    /// 快照获取失败时保守返回 false。
    /// </summary>
    public static bool IsProcessRunning(string exeName)
    {
        nint snap = NativeMethods.CreateToolhelp32Snapshot(NativeMethods.TH32CS_SNAPPROCESS, 0);
        if (snap == NativeMethods.INVALID_HANDLE_VALUE || snap == 0)
        {
            return false;
        }

        try
        {
            // 按 Win32 规范必须先填写结构体字节大小 dwSize，否则 Process32FirstW 会直接失败。
            NativeMethods.PROCESSENTRY32W entry = new()
            {
                dwSize = (uint)Marshal.SizeOf<NativeMethods.PROCESSENTRY32W>()
            };

            if (!NativeMethods.Process32FirstW(snap, &entry))
            {
                return false;
            }

            // 直接基于固定 UTF-16 缓冲区的零终止切片比较，避免每进程分配托管 string。
            do
            {
                ReadOnlySpan<char> name = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(entry.szExeFile);
                if (name.Equals(exeName.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            while (NativeMethods.Process32NextW(snap, &entry));

            return false;
        }
        finally
        {
            NativeMethods.CloseHandle(snap);
        }
    }

    /// <summary>
    /// 枚举当前所有活动进程；<paramref name="includeFullPath"/> 为 true 时按需以最小权限查询每个进程的完整镜像路径。
    /// 快照获取失败时返回空列表；单个受保护进程无法读取路径时其 <see cref="RunningProcessInfo.FullPath"/> 为 null。
    /// </summary>
    public static List<RunningProcessInfo> EnumerateProcesses(bool includeFullPath)
    {
        List<RunningProcessInfo> results = new();
        nint snap = NativeMethods.CreateToolhelp32Snapshot(NativeMethods.TH32CS_SNAPPROCESS, 0);
        if (snap == NativeMethods.INVALID_HANDLE_VALUE || snap == 0)
        {
            return results;
        }

        try
        {
            NativeMethods.PROCESSENTRY32W entry = new()
            {
                dwSize = (uint)Marshal.SizeOf<NativeMethods.PROCESSENTRY32W>()
            };

            if (!NativeMethods.Process32FirstW(snap, &entry))
            {
                return results;
            }

            do
            {
                ReadOnlySpan<char> nameSpan = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(entry.szExeFile);
                if (nameSpan.IsEmpty)
                {
                    continue;
                }

                string exeName = new(nameSpan);
                string? fullPath = null;
                if (includeFullPath && entry.th32ProcessID > 4)
                {
                    fullPath = TryQueryProcessFullPath(entry.th32ProcessID);
                }

                results.Add(new RunningProcessInfo(entry.th32ProcessID, exeName, fullPath));
            }
            while (NativeMethods.Process32NextW(snap, &entry));
        }
        finally
        {
            NativeMethods.CloseHandle(snap);
        }

        return results;
    }

    /// <summary>
    /// 枚举当前所有拥有可见顶层窗口的进程 PID 集合（过滤系统伪进程 PID &lt;= 4）。
    /// 用于本地游戏引擎指纹识别时排除纯后台守护/服务进程。
    /// </summary>
    public static HashSet<uint> GetVisibleWindowProcessIds()
    {
        HashSet<uint> pids = new();
        _enumVisiblePids = pids;
        try
        {
            _ = NativeMethods.EnumWindows(&EnumWindowsCallback, 0);
        }
        catch
        {
            // 枚举异常时返回已收集到的结果。
        }
        finally
        {
            _enumVisiblePids = null;
        }

        return pids;
    }

    // Native AOT 兼容的 EnumWindows 静态非托管回调：收集可见顶层窗口对应的 PID。
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int EnumWindowsCallback(nint hwnd, nint lParam)
    {
        HashSet<uint>? set = _enumVisiblePids;
        if (set is null)
        {
            return 0;
        }

        if (NativeMethods.IsWindowVisible(hwnd))
        {
            _ = NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid > 4)
            {
                set.Add(pid);
            }
        }

        return 1;
    }

    /// <summary>
    /// 以最小权限 <c>PROCESS_QUERY_LIMITED_INFORMATION</c> 查询指定 PID 的完整可执行文件路径；
    /// 权限不足（如反作弊或系统高权限进程）或进程已退出时返回 null。
    /// </summary>
    private static string? TryQueryProcessFullPath(uint pid)
    {
        nint handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == 0)
        {
            return null;
        }

        try
        {
            Span<char> buffer = stackalloc char[MaxImagePathChars];
            uint len = (uint)buffer.Length;
            fixed (char* ptr = buffer)
            {
                if (!NativeMethods.QueryFullProcessImageNameW(handle, 0, ptr, &len) || len == 0)
                {
                    return null;
                }
            }

            return new string(buffer[..(int)len]);
        }
        catch
        {
            return null;
        }
        finally
        {
            NativeMethods.CloseHandle(handle);
        }
    }
}
