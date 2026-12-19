using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LeigodAutoPause.Config;
using LeigodAutoPause.Logging;
using LeigodAutoPause.Win32;

namespace LeigodAutoPause.Daemon;

/// <summary>
/// 关机问询回调返回的响应策略：控制是否需要短暂挂起 Windows 关机界面以提示用户确认暂停。
/// </summary>
/// <param name="ShowBriefBlock">为 true 时在关机画面短暂展示 <paramref name="BlockReason"/>，超时后自动放行。</param>
/// <param name="BlockReason">展示在 Windows 关机阻塞界面的简短中文提示文案。</param>
/// <param name="HoldMs">提示展示时长（单位：ms；运行时限幅 1000–5000ms，绝不死锁关机）。</param>
internal readonly record struct ShutdownReaction(bool ShowBriefBlock, string? BlockReason, int HoldMs)
{
    public static ShutdownReaction AllowImmediate { get; } = new(false, null, 0);

    public static ShutdownReaction BriefBlock(string reason, int holdMs = 3500) => new(true, reason, holdMs);
}

/// <summary>
/// 不可见顶层 Win32 窗口（非 HWND_MESSAGE），确保稳定接收关机（WM_QUERYENDSESSION）
/// 与休眠/睡眠广播（WM_POWERBROADCAST / PBT_APMSUSPEND 与恢复事件），同时承接轻量系统通知与卸载停机信号。
/// </summary>
internal sealed unsafe class ShutdownWindow : IDisposable
{
    // 供非托管静态回调 WndProc 找回托管实例的进程级引用（每个守护进程仅有一个窗口实例）。
    private static ShutdownWindow? _current;
    // 收到关机/休眠触发时执行的同步抢停或降级检测回调，参数为触发原因标识（shutdown/endsession/sleep）。
    private readonly Func<string, ShutdownReaction> _onSystemPauseOrBlock;
    // 系统从睡眠/休眠恢复后触发的异步补停或强提醒回调。
    private readonly Action _onSystemResume;
    // 用户从锁屏解锁进入桌面后触发的待展示提醒补弹回调。
    private readonly Action _onSessionUnlock;
    // 收到确认关机或外部停止信号时触发的退出回调。
    private readonly Action _onStopRequested;
    private readonly FileLogger _logger;
    // 用于阻塞 Start() 直至消息线程完成隐藏窗口句柄创建的就绪信号。
    private readonly ManualResetEventSlim _ready = new(false);
    // 独占运行 Win32 消息循环的前台线程。
    private readonly Thread _thread;
    // 已创建的不可见顶层窗口句柄；创建前或失败时为 0。
    private nint _hwnd;
    // 单次关机/休眠周期内的原子去重标记：0=未触发，1=已触发（系统从睡眠恢复时重置为 0）。
    private int _sessionPauseDone;
    // 标记当前登录会话是否处于锁屏状态（由 WTS_SESSION_LOCK / WTS_SESSION_UNLOCK 维护）。
    private volatile bool _isSessionLocked;

    public ShutdownWindow(
        Func<string, ShutdownReaction> onSystemPauseOrBlock,
        Action onSystemResume,
        Action onStopRequested,
        FileLogger logger,
        Action? onSessionUnlock = null)
    {
        _onSystemPauseOrBlock = onSystemPauseOrBlock;
        _onSystemResume = onSystemResume;
        _onStopRequested = onStopRequested;
        _logger = logger;
        _onSessionUnlock = onSessionUnlock ?? (() => { });
        _thread = new Thread(MessageLoop)
        {
            Name = "leigod-win32-msg",
            IsBackground = false
        };
    }

    public nint Handle => _hwnd;
    public bool IsSessionLocked => _isSessionLocked;

    /// <summary>
    /// 启动独立消息泵线程并最多等待 5 秒确认隐藏窗口完成创建。
    /// </summary>
    public void Start()
    {
        _current = this;
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// 向自身隐藏窗口投递自定义停止消息，以安全退出消息循环。
    /// </summary>
    public void RequestStop()
    {
        nint hwnd = _hwnd;
        if (hwnd != 0)
        {
            NativeMethods.PostMessageW(hwnd, NativeMethods.WM_APP_STOP_DAEMON, 0, 0);
        }
    }

    /// <summary>
    /// 依托当前隐藏窗口句柄弹出一条短暂的系统气泡通知（支持普通静音通知与警告强提醒）。
    /// </summary>
    public void ShowNotification(string title, string message, bool isWarning = false)
    {
        nint hwnd = _hwnd;
        if (hwnd == 0)
        {
            return;
        }

        // Shell_NotifyIconW 支持跨线程以 hwnd 投递临时气泡，无需阻塞消息循环。
        ToastNotifier.ShowTransientBalloon(hwnd, title, message, isWarning);
    }

    /// <summary>
    /// 按窗口类名查找正在运行的后台守护实例并投递停止消息，供 CLI <c>stop</c> 与卸载清理调用。
    /// </summary>
    public static bool PostStopSignalToRunningInstance()
    {
        fixed (char* cls = AppPaths.ShutdownWindowClassName)
        {
            nint hwnd = NativeMethods.FindWindowW(cls, null);
            if (hwnd == 0)
            {
                return false;
            }
            return NativeMethods.PostMessageW(hwnd, NativeMethods.WM_APP_STOP_DAEMON, 0, 0);
        }
    }

    /// <summary>
    /// 专属 Win32 消息循环：注册窗口类、创建不可见顶层窗口并持续派发关机/休眠/控制消息。
    /// </summary>
    private void MessageLoop()
    {
        try
        {
            // 第一阶段：注册窗口类并绑定非托管回调 WndProc。
            nint hInstance = NativeMethods.GetModuleHandleW(null);
            // 优先加载 EXE 内嵌的应用主图标（32×32 与 16×16 共享句柄），确保任务管理器正确显示专属图标而非默认小窗口图标。
            nint bigIcon = NativeMethods.LoadImageW(hInstance, NativeMethods.IDI_APPLICATION, NativeMethods.IMAGE_ICON, 32, 32, NativeMethods.LR_SHARED);
            if (bigIcon == 0)
            {
                bigIcon = NativeMethods.LoadIconW(hInstance, NativeMethods.IDI_APPLICATION);
            }

            nint smallIcon = NativeMethods.LoadImageW(hInstance, NativeMethods.IDI_APPLICATION, NativeMethods.IMAGE_ICON, 16, 16, NativeMethods.LR_SHARED);
            if (smallIcon == 0)
            {
                smallIcon = bigIcon;
            }

            fixed (char* className = AppPaths.ShutdownWindowClassName)
            fixed (char* windowTitle = "LeigodAutoPause")
            {
                NativeMethods.WNDCLASSEXW wc = new()
                {
                    cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEXW>(),
                    lpfnWndProc = &WndProc,
                    hInstance = hInstance,
                    hIcon = bigIcon,
                    hIconSm = smallIcon,
                    lpszClassName = className
                };

                ushort atom = NativeMethods.RegisterClassExW(&wc);
                if (atom == 0)
                {
                    int err = Marshal.GetLastWin32Error();
                    _logger.Warn($"注册隐藏窗口类失败：{err}");
                }

                // 第二阶段：创建无 WS_VISIBLE 的不可见顶层窗口（parent=0）；若改用 HWND_MESSAGE 将收不到 WM_POWERBROADCAST 广播。
                _hwnd = NativeMethods.CreateWindowExW(
                    NativeMethods.WS_EX_TOOLWINDOW,
                    className,
                    windowTitle,
                    NativeMethods.WS_OVERLAPPED,
                    0, 0, 0, 0,
                    0, 0,
                    hInstance,
                    0);

                if (_hwnd == 0)
                {
                    _logger.Error($"创建隐藏监听窗口失败：{Marshal.GetLastWin32Error()}");
                    _ready.Set();
                    return;
                }
            }

            // 注册当前会话锁屏/解锁通知，避免在锁屏画面弹出会被系统丢弃的气泡提醒。
            if (!NativeMethods.WTSRegisterSessionNotification(_hwnd, NativeMethods.NOTIFY_FOR_THIS_SESSION))
            {
                _logger.Warn($"注册会话锁屏通知失败：{Marshal.GetLastWin32Error()}");
            }

            // 通知启动线程窗口已就绪，然后进入阻塞式消息泵直到收到 WM_QUIT。
            _logger.Info("已创建隐藏 Win32 消息窗口（监听关机 / 注销 / 休眠 / 锁屏解锁）");
            _ready.Set();

            NativeMethods.MSG msg;
            while (NativeMethods.GetMessageW(&msg, 0, 0, 0) > 0)
            {
                NativeMethods.TranslateMessage(&msg);
                NativeMethods.DispatchMessageW(&msg);
            }
        }
        catch (Exception ex)
        {
            _logger.Error($"Win32 消息循环异常：{ex.Message}");
            _ready.Set();
        }
    }

    /// <summary>
    /// 在单次关机或休眠周期内仅触发一次同步暂停/检查；关机问询阶段按返回策略申请或更新短暂阻塞提示。
    /// </summary>
    private void TriggerOnce(string reason, nint hwnd, bool createShutdownBlock)
    {
        // 原子去重：防止关机流程中 WM_QUERYENDSESSION 与 WM_ENDSESSION 连续触发两次处理。
        if (Interlocked.Exchange(ref _sessionPauseDone, 1) != 0)
        {
            return;
        }

        try
        {
            if (createShutdownBlock)
            {
                fixed (char* blockText = "正在自动暂停雷神加速器时长...")
                {
                    NativeMethods.ShutdownBlockReasonCreate(hwnd, blockText);
                }
            }

            ShutdownReaction reaction = _onSystemPauseOrBlock(reason);

            // 无 Token 降级态下检测到雷神疑似未暂停时，短暂展示警告文案后自动放行关机（绝不死锁）。
            if (createShutdownBlock && reaction.ShowBriefBlock && !string.IsNullOrWhiteSpace(reaction.BlockReason))
            {
                fixed (char* warnText = reaction.BlockReason)
                {
                    NativeMethods.ShutdownBlockReasonCreate(hwnd, warnText);
                }

                int holdMs = Math.Clamp(reaction.HoldMs, 1000, 5000);
                Thread.Sleep(holdMs);
            }
        }
        finally
        {
            if (createShutdownBlock)
            {
                NativeMethods.ShutdownBlockReasonDestroy(hwnd);
            }
        }
    }

    /// <summary>
    /// Win32 非托管窗口过程回调（Native AOT 兼容）：分发关机、会话结束、休眠唤醒与停止守护消息。
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        ShutdownWindow? self = _current;
        if (self is not null)
        {
            switch (msg)
            {
                case NativeMethods.WM_QUERYENDSESSION:
                    self.TriggerOnce("shutdown", hwnd, createShutdownBlock: true);
                    // 无论暂停成功与否均返回 1，避免卡住用户正常关机。
                    return 1;

                case NativeMethods.WM_ENDSESSION:
                    self.TriggerOnce("endsession", hwnd, createShutdownBlock: false);
                    // wParam 非零表示会话确认结束，主动停掉主循环并退出消息泵。
                    if (wParam != 0)
                    {
                        self._onStopRequested();
                        NativeMethods.PostQuitMessage(0);
                    }
                    return 0;

                case NativeMethods.WM_POWERBROADCAST:
                    if ((nint)wParam == NativeMethods.PBT_APMSUSPEND)
                    {
                        self.TriggerOnce("sleep", hwnd, createShutdownBlock: false);
                    }
                    else if ((nint)wParam == NativeMethods.PBT_APMRESUMEAUTOMATIC ||
                             (nint)wParam == NativeMethods.PBT_APMRESUMESUSPEND)
                    {
                        // 系统唤醒时会先后发送 AUTOMATIC 与 RESUMESUSPEND，仅在标记由 1 复位为 0 时记一次日志避免刷屏。
                        if (Interlocked.Exchange(ref self._sessionPauseDone, 0) != 0)
                        {
                            self._logger.Info("系统已从睡眠/休眠恢复，已重置暂停触发标记");
                        }
                        _ = Task.Run(() =>
                        {
                            try
                            {
                                self._onSystemResume();
                            }
                            catch (Exception ex)
                            {
                                self._logger.Warn($"系统唤醒恢复回调异常：{ex.Message}");
                            }
                        });
                    }
                    return 1;

                case NativeMethods.WM_WTSSESSION_CHANGE:
                    if ((nint)wParam == NativeMethods.WTS_SESSION_LOCK)
                    {
                        self._isSessionLocked = true;
                    }
                    else if ((nint)wParam == NativeMethods.WTS_SESSION_UNLOCK)
                    {
                        self._isSessionLocked = false;
                        self._logger.Info("检测到桌面已解锁，触发待展示提醒检查");
                        _ = Task.Run(() =>
                        {
                            try
                            {
                                self._onSessionUnlock();
                            }
                            catch (Exception ex)
                            {
                                self._logger.Warn($"桌面解锁补弹回调异常：{ex.Message}");
                            }
                        });
                    }
                    return 0;

                case NativeMethods.WM_APP_STOP_DAEMON:
                    self._logger.Info("收到停止守护信号，准备退出");
                    self._onStopRequested();
                    NativeMethods.DestroyWindow(hwnd);
                    return 0;

                case NativeMethods.WM_DESTROY:
                    NativeMethods.WTSUnRegisterSessionNotification(hwnd);
                    NativeMethods.PostQuitMessage(0);
                    return 0;
            }
        }

        return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    /// <summary>
    /// 投递停止信号并最多等待 2 秒回收消息线程资源。
    /// </summary>
    public void Dispose()
    {
        RequestStop();
        if (_thread.IsAlive && Thread.CurrentThread != _thread)
        {
            _thread.Join(TimeSpan.FromSeconds(2));
        }
        _ready.Dispose();
    }
}
