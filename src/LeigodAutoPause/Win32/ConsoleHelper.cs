using System.Text;

namespace LeigodAutoPause.Win32;

/// <summary>
/// 解决 WinExe 子系统双击无黑框、但在终端运行 CLI 子命令时仍需正常输出中文与保留管道重定向的问题。
/// </summary>
internal static class ConsoleHelper
{
    /// <summary>
    /// 在 CLI 模式下决定沿用已重定向的标准输出句柄，或附着到父进程控制台。
    /// </summary>
    public static bool AttachParentIfNeeded()
    {
        nint stdOut = NativeMethods.GetStdHandle(NativeMethods.STD_OUTPUT_HANDLE);
        // WinExe 若已被 > 或 | 重定向，必须沿用原句柄；直接 AttachConsole 会导致重定向输出丢失。
        if (IsRedirectedHandle(stdOut))
        {
            TryConfigureUtf8();
            return true;
        }

        if (NativeMethods.AttachConsole(NativeMethods.ATTACH_PARENT_PROCESS))
        {
            TryConfigureUtf8();
            Console.WriteLine();
            return true;
        }

        return false;
    }

    // 判断标准输出是否指向磁盘文件或匿名管道（即调用方使用了 > 或 | 重定向）。
    private static bool IsRedirectedHandle(nint handle)
    {
        if (handle == 0 || handle == NativeMethods.INVALID_HANDLE_VALUE)
        {
            return false;
        }

        uint fileType = NativeMethods.GetFileType(handle);
        return fileType == NativeMethods.FILE_TYPE_DISK || fileType == NativeMethods.FILE_TYPE_PIPE;
    }

    // 尝试切换控制台输出为 UTF-8，避免中文日志在旧版 GBK 代码页终端显示乱码。
    private static void TryConfigureUtf8()
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch
        {
            // 部分宿主管道句柄不支持切换代码页，忽略以保留正常输出。
        }
    }
}
