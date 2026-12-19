using System.Text;

namespace LeigodAutoPause.Win32;

/// <summary>
/// 解决 WinExe 子系统双击无黑框、但在终端运行 CLI 子命令时仍需正常输出中文与保留管道重定向的问题。
/// </summary>
internal static class ConsoleHelper
{
    // 标记当前进程是否真实通过 AttachConsole 附着到了父级交互终端（管道/文件重定向与后台守护均为 false）。
    private static bool _attachedToParentConsole;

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
            _attachedToParentConsole = true;
            TryConfigureUtf8();
            Console.WriteLine();
            return true;
        }

        return false;
    }

    /// <summary>
    /// 在交互式父终端（CMD / PowerShell / Windows Terminal）中运行 WinExe CLI 结束前，
    /// 若输入缓冲区为空则补发一次回车事件，促使父终端立即重绘干净的命令提示符（避免用户多按一次回车），随后分离控制台。
    /// </summary>
    public static unsafe void RestorePromptIfAttached()
    {
        if (!_attachedToParentConsole)
        {
            return;
        }

        _attachedToParentConsole = false;
        try
        {
            Console.Out.Flush();
            Console.Error.Flush();

            nint stdIn = NativeMethods.GetStdHandle(NativeMethods.STD_INPUT_HANDLE);
            if (stdIn != 0 && stdIn != NativeMethods.INVALID_HANDLE_VALUE &&
                NativeMethods.GetNumberOfConsoleInputEvents(stdIn, out uint pending) &&
                pending == 0)
            {
                // 仅在输入缓冲完全为空时注入按下+释放一对回车键，防止误提交用户提前键入的命令。
                NativeMethods.INPUT_RECORD_KEY* events = stackalloc NativeMethods.INPUT_RECORD_KEY[2];
                events[0] = new NativeMethods.INPUT_RECORD_KEY
                {
                    EventType = NativeMethods.KEY_EVENT,
                    bKeyDown = 1,
                    wRepeatCount = 1,
                    wVirtualKeyCode = NativeMethods.VK_RETURN,
                    UnicodeChar = '\r'
                };
                events[1] = new NativeMethods.INPUT_RECORD_KEY
                {
                    EventType = NativeMethods.KEY_EVENT,
                    bKeyDown = 0,
                    wRepeatCount = 1,
                    wVirtualKeyCode = NativeMethods.VK_RETURN,
                    UnicodeChar = '\r'
                };
                _ = NativeMethods.WriteConsoleInputW(stdIn, events, 2, out _);
            }
        }
        catch
        {
            // 提示符刷新属于纯体验增强，失败不影响 CLI 退出码与输出内容。
        }
        finally
        {
            _ = NativeMethods.FreeConsole();
        }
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
