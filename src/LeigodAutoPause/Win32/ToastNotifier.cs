using System.Runtime.InteropServices;

namespace LeigodAutoPause.Win32;

internal static class ToastNotifier
{
    // 固定临时托盘图标 ID，便于 5.5 秒后精确调用 NIM_DELETE 移除且防重复叠加。
    private const uint BalloonIconId = 0x1001;

    /// <summary>
    /// 使用临时隐藏托盘图标弹出一条 Windows 系统气泡通知，并在展示结束后自动移除图标，保证日常托盘完全干净。
    /// 普通通知静音且约 5.5 秒后清除；<paramref name="isWarning"/> 为 true 时使用警告图标与提示音并延长展示至约 12 秒。
    /// </summary>
    public static unsafe void ShowTransientBalloon(nint ownerHwnd, string title, string message, bool isWarning = false)
    {
        if (ownerHwnd == 0)
        {
            return;
        }

        var nid = new NativeMethods.NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATAW>(),
            hWnd = ownerHwnd,
            uID = BalloonIconId,
            uFlags = NativeMethods.NIF_ICON | NativeMethods.NIF_TIP | NativeMethods.NIF_INFO,
            hIcon = NativeMethods.LoadIconW(0, NativeMethods.IDI_APPLICATION),
            dwInfoFlags = isWarning
                ? NativeMethods.NIIF_WARNING
                : NativeMethods.NIIF_INFO | NativeMethods.NIIF_NOSOUND,
            uTimeoutOrVersion = isWarning ? 10000u : 4000u
        };

        CopyTruncated("雷神自动暂停", nid.szTip, 128);
        CopyTruncated(title, nid.szInfoTitle, 64);
        CopyTruncated(message, nid.szInfo, 256);

        // 先清理同 ID 的历史残留再添加，保证短时间内连续触发通知时不会出现 Add 失败。
        NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_DELETE, &nid);
        if (!NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_ADD, &nid))
        {
            return;
        }

        ScheduleDelete(ownerHwnd, isWarning ? 12000 : 5500);
    }

    // 拆出非 unsafe 方法承载 async lambda，绕开 C# 禁止在 unsafe 上下文中 await 的限制。
    private static void ScheduleDelete(nint ownerHwnd, int delayMs)
    {
        // 等待系统气泡渲染完成后再移除临时图标，避免图标常驻通知栏。
        _ = Task.Run(async () =>
        {
            await Task.Delay(delayMs).ConfigureAwait(false);
            DeleteBalloonIcon(ownerHwnd);
        });
    }

    // 移除临时注册的系统托盘通知图标。
    private static unsafe void DeleteBalloonIcon(nint ownerHwnd)
    {
        var del = new NativeMethods.NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATAW>(),
            hWnd = ownerHwnd,
            uID = BalloonIconId
        };
        NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_DELETE, &del);
    }

    // 将托管字符串按目标定长缓冲区截断写入并补零终止符，预留 1 个 char 防止越界。
    private static unsafe void CopyTruncated(string value, char* destination, int capacity)
    {
        int len = Math.Min(value.Length, capacity - 1);
        value.AsSpan(0, len).CopyTo(new Span<char>(destination, capacity));
        destination[len] = '\0';
    }
}
