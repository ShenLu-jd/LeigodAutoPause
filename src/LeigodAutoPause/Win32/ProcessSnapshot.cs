using System.Runtime.InteropServices;

namespace LeigodAutoPause.Win32;

// 采用 Win32 Toolhelp 快照而非 Process.GetProcesses() 或 WMI，避免全量托管对象分配与 AOT 反射开销。
internal static unsafe class ProcessSnapshot
{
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
            var entry = new NativeMethods.PROCESSENTRY32W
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
}
