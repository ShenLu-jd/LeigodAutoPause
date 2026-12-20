using System.Runtime;
using LeigodAutoPause.Api;
using LeigodAutoPause.Config;
using LeigodAutoPause.Games;
using LeigodAutoPause.Leigod;
using LeigodAutoPause.Logging;
using LeigodAutoPause.Win32;

namespace LeigodAutoPause.Daemon;

/// <summary>
/// 零入侵后台隐形守护宿主：
/// 1) 只读监听雷神官方 <c>llogs</c> 双日志提取 <c>account_token</c> 并以 DPAPI 加密持久化；
/// 2) 主路径在雷神退出、关机或休眠时自动调用 <c>/api/user/pause</c>；
/// 3) 降级态（无有效 Token 或未来日志脱敏）结合 <c>main-*.log</c> 手动暂停识别、关机短暂提示与开机/唤醒强提醒兜底。
/// </summary>
internal sealed class DaemonHost : IDisposable
{
    // 雷神运行期间定期重扫 llogs 同步最新 Token 的间隔时间。
    private static readonly TimeSpan TokenRefreshInterval = TimeSpan.FromSeconds(30);
    // 雷神运行期间定期重扫多平台游戏安装库的间隔时间（兼顾新装游戏发现与低开销）。
    private static readonly TimeSpan GameCatalogRefreshInterval = TimeSpan.FromMinutes(10);
    // 游戏监控处于空闲态（未检测到游戏）时的检测间隔：降频至 4 秒降低后台 CPU 唤醒；游戏中与宽限倒计时期间仍保持 2 秒。
    private static readonly TimeSpan IdleGameWatchInterval = TimeSpan.FromSeconds(4);
    // 托管堆水位巡检间隔（2 分钟），防止突发扫描后 GC 区域长期滞留。
    private static readonly TimeSpan MemoryTrimCheckInterval = TimeSpan.FromMinutes(2);
    // 触发压缩冷回收的托管堆阈值（3 MiB）：超过该值时执行一次 Gen2/LOH 压缩并归还空闲页给操作系统。
    private const long ManagedHeapTrimThresholdBytes = 3 * 1024 * 1024;
    // 降级态检查 main-*.log 中近期手动暂停记录时的最大回溯窗口。
    private static readonly TimeSpan ManualPauseLookback = TimeSpan.FromMinutes(5);

    // ---- 核心协作组件 ----
    // 运行配置快照（启动时从 config.json 加载）。
    private readonly AppConfig _config;
    // 当前用户作用域的 DPAPI 加密 Token 存储。
    private readonly DpapiTokenStore _tokenStore;
    // 跨关机、休眠与突然断电的会话运行态持久化管理器。
    private readonly SessionGuard _sessionGuard;
    // 雷神云端暂停 API 客户端（支持主备双域名切换）。
    private readonly LeigodApiClient _api;
    // 滚动脱敏文件日志器。
    private readonly FileLogger _logger;
    // 仅内存生效的测试开关：忽略本地 token.dat 与 llogs 中的 Token 提取（不改动磁盘文件），用于安全验收降级提醒链路。
    private readonly bool _simulateNoToken;
    // 是否在隐藏消息窗口就绪后弹一条“已在后台启动”提示（仅用户双击 EXE 或从开始菜单手动拉起时为 true，开机自启保持静默）。
    private readonly bool _notifyOnStart;
    // 是否在检测到旧实例仍占有单实例互斥体时发送停止信号并等待接管（供覆盖升级与静默更新使用）。
    private readonly bool _replaceExisting;
    // 统一停止信号，用于协同退出监测循环与开机/唤醒恢复任务。
    private readonly CancellationTokenSource _cts = new();
    // 接收关机/休眠/唤醒广播与卸载停止信号的不可见顶层 Win32 窗口。
    private readonly ShutdownWindow _window;

    // ---- 运行态字段 ----
    // 已定位的雷神安装目录；启动时探测，未命中时在日志同步期间懒加载。
    private string? _leigodDir;
    // 内存热缓存的 account_token；启动时由 DPAPI 预热，扫描 llogs 命中新值时即时刷新。
    private string? _cachedToken;
    // 标记当前缓存的 Token 已被云端判定失效（如 400006）；重新从 llogs 读到新 Token 时清零。
    private volatile bool _tokenMarkedExpired;
    // 最近一次触发 llogs Token 扫描的 UTC 时间（MinValue 表示需立即扫描）。
    private DateTimeOffset _lastTokenSyncUtc = DateTimeOffset.MinValue;
    // 防止睡眠唤醒、解锁与冷启动恢复同时并发执行的原子重入闸门（0=空闲，1=恢复中）。
    private int _resumeRecoveryGate;
    // 标记唤醒/开机时因锁屏或桌面未就绪而暂缓了未暂停强提醒，待解锁桌面后再补弹并清空标记。
    private volatile bool _deferredReminderWaitingUnlock;
    // 二期游戏退出防误停宽限状态机。
    private readonly GameWatchStateMachine _gameWatch = new();
    // 最近一次扫描得到的本机游戏安装库目录快照（按 10 分钟周期懒刷新）。
    private GameLibraryCatalog? _gameCatalog;
    // 上一轮日志输出的游戏监控状态阶段，用于仅在阶段切换时记录简洁日志。
    private GameWatchPhase _lastLoggedGamePhase = GameWatchPhase.Idle;
    // 启动时预构建的用户忽略进程名集合，避免监测循环每轮重复分配 HashSet。
    private readonly HashSet<string> _userIgnoredExeSet;
    // 启动时预构建的用户自定义游戏白名单集合，避免监测循环每轮重复分配 HashSet。
    private readonly HashSet<string> _userCustomExeSet;
    // 跨轮次复用的 PID -> 镜像路径缓存，大幅减少 OpenProcess 与托管字符串分配。
    private readonly Dictionary<uint, ProcessPathCacheEntry> _processPathCache = new();
    // 单次快照扫描期间复用的存活候选 PID 集合（用于剔除已退出 PID）。
    private readonly HashSet<uint> _reusableSeenPids = new();
    // 单次游戏检测期间复用的可见顶层窗口 PID 集合。
    private readonly HashSet<uint> _reusableVisiblePids = new();
    // 单次快照扫描期间复用的候选进程输出列表。
    private readonly List<RunningProcessInfo> _reusableCandidates = new();
    // 单次游戏识别期间复用的活跃游戏结果列表，消除轮询热路径上剩余的 List 分配。
    private readonly List<DetectedGameProcess> _reusableActiveGames = new();
    // 防止多次暂停事件重复叠加调度延迟冷回收的原子闸门（0=空闲，1=已调度）。
    private int _postPauseTrimScheduled;
    // 最近一次执行游戏进程检测的 UTC 时间（用于空闲态 4 秒自适应降频）。
    private DateTimeOffset _lastGameWatchUtc = DateTimeOffset.MinValue;
    // 标记启动冷路径完成后是否已执行过一次工作集收缩。
    private bool _initialMemoryTrimmed;
    // 最近一次执行托管堆水位巡检的 UTC 时间。
    private DateTimeOffset _lastMemoryTrimCheckUtc = DateTimeOffset.MinValue;

    /// <summary>
    /// 装配守护运行所需的核心组件（此时尚未启动消息窗口与监测循环）。
    /// </summary>
    /// <param name="simulateNoToken">为 true 时仅在内存中模拟无 Token 降级态，不读取也不修改 <c>token.dat</c>。</param>
    /// <param name="notifyOnStart">为 true 时在守护窗口就绪后弹出启动成功气泡，用于双击 EXE 的交互反馈。</param>
    /// <param name="replaceExisting">为 true 时若旧守护仍占有互斥体，会先发送停止信号并最多等待 4 秒接管。</param>
    public DaemonHost(
        AppConfig config,
        DpapiTokenStore tokenStore,
        FileLogger logger,
        bool simulateNoToken = false,
        bool notifyOnStart = false,
        bool replaceExisting = false)
    {
        _config = config;
        _tokenStore = tokenStore;
        _logger = logger;
        _simulateNoToken = simulateNoToken;
        _notifyOnStart = notifyOnStart;
        _replaceExisting = replaceExisting;
        _sessionGuard = new SessionGuard();
        _api = new LeigodApiClient();
        _userIgnoredExeSet = GameProcessDetector.BuildNormalizedExeSet(config.IgnoredProcesses);
        _userCustomExeSet = GameProcessDetector.BuildNormalizedExeSet(config.CustomGameProcesses);
        _window = new ShutdownWindow(
            OnSystemSuspendOrShutdown,
            () => _ = RecoverPendingSessionAsync("resume", _cts.Token),
            () => _cts.Cancel(),
            logger,
            () => _ = RecoverPendingSessionAsync("unlock", _cts.Token));
    }

    /// <summary>
    /// 启动守护主流程并阻塞直至收到停止信号或系统会话结束。
    /// 若当前登录会话已存在运行中的守护实例，则静默返回 0。
    /// </summary>
    public int Run()
    {
        // 第一阶段：获取当前会话级单实例互斥体；升级模式（--replace）会主动通知旧实例退出并等待接管。
        using Mutex mutex = new(initiallyOwned: true, AppPaths.MutexName, out bool createdNew);
        bool ownsMutex = createdNew;
        if (!ownsMutex && _replaceExisting)
        {
            _logger.Info($"[v{AppPaths.AppVersion}] 检测到旧守护进程仍在运行，正在请求停止并等待接管...");
            _ = ShutdownWindow.PostStopSignalToRunningInstance();
            try
            {
                ownsMutex = mutex.WaitOne(TimeSpan.FromSeconds(4));
            }
            catch (AbandonedMutexException)
            {
                // 旧进程异常退出遗弃了互斥体，当前实例已安全接管所有权。
                ownsMutex = true;
            }
        }

        if (!ownsMutex)
        {
            _logger.Info("守护进程已在运行中，跳过重复启动");
            return 0;
        }

        try
        {
            // 第二阶段：定位雷神安装目录；非模拟模式下预热本地 DPAPI Token 并先尝试同步官方日志中的最新凭据。
            if (_simulateNoToken)
            {
                _logger.Info($"守护进程启动（v{AppPaths.AppVersion}，PID={Environment.ProcessId}，降级提醒模拟模式：忽略本地与日志 Token）");
                _cachedToken = null;
            }
            else
            {
                _logger.Info($"守护进程启动（v{AppPaths.AppVersion}，PID={Environment.ProcessId}，零入侵双日志模式）");
                _cachedToken = _tokenStore.Load()?.Token;
            }

            _leigodDir = LeigodLocator.Locate(_config.LeigodDir);
            _logger.Info($"雷神安装目录：{_leigodDir ?? "未发现"}");

            TrySyncTokenFromLlogs("startup");

            // 第三阶段：启动隐藏 Win32 消息窗口，必要时给出手动启动反馈，异步执行一次开机/遗留会话恢复并进入轻量监测循环。
            _window.Start();
            if (_notifyOnStart)
            {
                _window.ShowNotification("LeigodAutoPause 已在后台启动", "关闭雷神或关机时将自动为你暂停计时");
            }
            Task startupRecovery = RecoverPendingSessionAsync("startup", _cts.Token);

            try
            {
                MonitorLoop(_cts.Token);
            }
            catch (OperationCanceledException)
            {
                // 正常收到停止信号后退出主循环。
            }
            finally
            {
                _cts.Cancel();
                try { startupRecovery.Wait(TimeSpan.FromSeconds(1)); } catch { }
                _window.Dispose();
                _logger.Info("守护进程已退出");
            }
        }
        finally
        {
            try
            {
                mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // 互斥体若因异常路径未由当前线程持有，忽略释放异常。
            }
        }

        return 0;
    }

    /// <summary>
    /// 每 2 秒通过单次进程快照轮询 <c>leigod.exe</c> 存活状态与按需游戏候选进程：
    /// 启动或恢复运行时标记会话活跃并立即同步日志 Token；空闲态游戏检测自动降频至 4 秒；由运行转为退出时触发自动暂停或降级提醒。
    /// </summary>
    private void MonitorLoop(CancellationToken ct)
    {
        bool wasRunning = ProcessSnapshot.IsProcessRunning("leigod.exe");
        if (wasRunning)
        {
            _sessionGuard.MarkLeigodRunning(DateTimeOffset.UtcNow);
            _lastTokenSyncUtc = DateTimeOffset.MinValue;
            TrySyncTokenFromLlogs("initial-running");
        }

        while (!ct.IsCancellationRequested)
        {
            ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(2));
            if (ct.IsCancellationRequested)
            {
                break;
            }

            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            bool needGameScan = wasRunning &&
                _config.WatchGameExit &&
                (_gameWatch.Phase != GameWatchPhase.Idle || (nowUtc - _lastGameWatchUtc) >= IdleGameWatchInterval);

            // 单次 Toolhelp 快照同时判断雷神存活与采集已预过滤的候选游戏进程，避免每轮双快照与盲查 OpenProcess。
            bool isRunning = ProcessSnapshot.ScanProcesses(
                "leigod.exe",
                needGameScan,
                ShouldSkipGameCandidate,
                _processPathCache,
                _reusableSeenPids,
                _reusableCandidates);

            if (isRunning && !wasRunning)
            {
                _logger.Info("检测到 leigod.exe 启动");
                _sessionGuard.MarkLeigodRunning(nowUtc);
                // 雷神刚启动时立即重置同步与游戏检测计时，及时刷新最新登录 Token。
                _lastTokenSyncUtc = DateTimeOffset.MinValue;
                _lastGameWatchUtc = DateTimeOffset.MinValue;
            }
            else if (isRunning && (nowUtc - _lastTokenSyncUtc) >= TokenRefreshInterval)
            {
                TrySyncTokenFromLlogs("periodic");
            }
            else if (wasRunning && !isRunning)
            {
                _logger.Info("检测到 leigod.exe 退出");
                HandleLeigodExit(ct);
            }

            if (isRunning && _config.WatchGameExit)
            {
                if (needGameScan)
                {
                    _lastGameWatchUtc = nowUtc;
                    StepGameWatch(nowUtc, _reusableCandidates);
                }
            }
            else
            {
                if (_processPathCache.Count > 0)
                {
                    _processPathCache.Clear();
                }

                if (_gameWatch.Phase != GameWatchPhase.Idle)
                {
                    _gameWatch.Reset();
                    _lastLoggedGamePhase = GameWatchPhase.Idle;
                }
            }

            if (!_initialMemoryTrimmed)
            {
                _initialMemoryTrimmed = true;
                _lastMemoryTrimCheckUtc = nowUtc;
                TrimWorkingSetAfterColdWork();
            }
            else if ((nowUtc - _lastMemoryTrimCheckUtc) >= MemoryTrimCheckInterval)
            {
                _lastMemoryTrimCheckUtc = nowUtc;
                if (GC.GetTotalMemory(forceFullCollection: false) >= ManagedHeapTrimThresholdBytes)
                {
                    TrimWorkingSetAfterColdWork();
                }
            }

            if (_deferredReminderWaitingUnlock && !IsDesktopLockedOrAbsent())
            {
                _ = RecoverPendingSessionAsync("desktop-ready", ct);
            }

            wasRunning = isRunning;
        }
    }

    /// <summary>
    /// 处理雷神进程退出事件：延迟二次确认防自动更新重启误判，随后优先调用云端暂停接口；
    /// 若处于无 Token/已失效降级态，则在确认未手动暂停后弹出高优先级忘关提醒。
    /// </summary>
    private void HandleLeigodExit(CancellationToken ct)
    {
        // 第一阶段：延迟确认（限幅 0.5~10 秒），若期间重新拉起则视为客户端更新或重启并取消处理。
        int confirmMs = Math.Clamp(_config.ExitConfirmDelayMs, 500, 10000);
        if (ct.WaitHandle.WaitOne(confirmMs))
        {
            return;
        }

        if (ProcessSnapshot.IsProcessRunning("leigod.exe"))
        {
            _logger.Info("leigod.exe 已重新启动，取消本次退出自动暂停");
            return;
        }

        // 雷神已退出时重置游戏监控状态机，避免下次启动沿用旧倒计时。
        _gameWatch.Reset();
        _lastLoggedGamePhase = GameWatchPhase.Idle;

        if (!_config.PauseOnLeigodExit)
        {
            _sessionGuard.MarkConfirmedPaused();
            return;
        }

        // 第二阶段：退出前再扫一次官方日志，尽量捕获本次会话最新写入的 Token。
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        TrySyncTokenFromLlogs("before-exit-pause");
        SessionState session = _sessionGuard.Load();

        // 第三阶段：主路径优先使用有效且未标记失效的 Token 调用云端暂停接口。
        string? token = GetUsableToken();
        if (token is not null)
        {
            PauseOutcome outcome = ExecuteApiPause("leigod-exit", token, TimeSpan.FromSeconds(5), maxAttempts: 2);
            switch (outcome)
            {
                case PauseOutcome.PausedNow:
                case PauseOutcome.AlreadyPaused:
                    _sessionGuard.MarkConfirmedPaused();
                    return;

                case PauseOutcome.Failed:
                    _sessionGuard.MarkPendingAutoPause("exit", nowUtc);
                    if (_config.FallbackReminder)
                    {
                        _window.ShowNotification(
                            "雷神退出但暂停失败",
                            "网络异常未能暂停，请手动核对或在联网恢复后确认",
                            isWarning: true);
                    }
                    return;

                case PauseOutcome.SessionExpired:
                    _tokenMarkedExpired = true;
                    break;
            }
        }

        // 第四阶段：降级提醒分支——先检查 main-*.log 是否已有近期手动暂停记录，避免误报。
        if (_config.FallbackReminder)
        {
            DateTimeOffset checkSince = ComputeManualPauseCheckSince(session, nowUtc);
            if (HasManualPauseSince(checkSince))
            {
                _logger.Info("退出前检测到 main 日志存在手动暂停记录，跳过忘关提醒");
            }
            else
            {
                _window.ShowNotification(
                    "雷神已关闭，请确认是否已暂停",
                    "当前无法自动暂停，请检查雷神或手机 App 避免浪费时长",
                    isWarning: true);
                _logger.Warn("[leigod-exit] 无可用 Token 且未见手动暂停，已弹出忘关提醒");
            }
        }

        _sessionGuard.MarkConfirmedPaused();
    }

    /// <summary>
    /// 响应系统关机、注销或睡眠/休眠广播：
    /// 有有效 Token 时短超时同步抢停；无 Token 且疑似未暂停时落盘开机提醒，关机场景按配置短暂展示提示文案。
    /// </summary>
    private ShutdownReaction OnSystemSuspendOrShutdown(string reason)
    {
        if (!_config.PauseOnShutdownOrSleep)
        {
            return ShutdownReaction.AllowImmediate;
        }

        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        _gameWatch.Reset();
        _lastLoggedGamePhase = GameWatchPhase.Idle;
        _logger.Info($"收到系统事件 [{reason}]，开始执行关机/休眠保护");
        TrySyncTokenFromLlogs($"system:{reason}");

        bool leigodRunning = ProcessSnapshot.IsProcessRunning("leigod.exe");
        SessionState session = _sessionGuard.Load();

        // 主路径：存在可用 Token 时立即抢停；若仅是断网/超时且存在运行会话，则落盘待开机自动补停。
        string? token = GetUsableToken();
        if (token is not null)
        {
            PauseOutcome outcome = ExecuteApiPause($"system:{reason}", token, TimeSpan.FromSeconds(2), maxAttempts: 2);
            switch (outcome)
            {
                case PauseOutcome.PausedNow:
                case PauseOutcome.AlreadyPaused:
                    _sessionGuard.MarkConfirmedPaused();
                    return ShutdownReaction.AllowImmediate;

                case PauseOutcome.Failed:
                    if (leigodRunning || session.ActiveSession)
                    {
                        _sessionGuard.MarkPendingAutoPause(reason, nowUtc);
                    }
                    return ShutdownReaction.AllowImmediate;

                case PauseOutcome.SessionExpired:
                    _tokenMarkedExpired = true;
                    break;
            }
        }

        // 降级分支：仅当雷神仍在运行或存在尚未确认暂停的活跃会话时才记录并提示，避免日常关机误打扰。
        if (!leigodRunning && !session.ActiveSession)
        {
            return ShutdownReaction.AllowImmediate;
        }

        DateTimeOffset checkSince = ComputeManualPauseCheckSince(session, nowUtc);
        if (HasManualPauseSince(checkSince))
        {
            _logger.Info($"[system:{reason}] main 日志显示用户已手动暂停，放行且不记录提醒");
            _sessionGuard.MarkConfirmedPaused();
            return ShutdownReaction.AllowImmediate;
        }

        _sessionGuard.MarkPendingReminder(reason, nowUtc);
        _logger.Warn($"[system:{reason}] 当前无可用 Token 且雷神疑似未暂停，已落盘待开机/唤醒强提醒");

        if (string.Equals(reason, "shutdown", StringComparison.Ordinal) &&
            _config.FallbackReminder &&
            _config.WarnOnShutdownWithoutToken)
        {
            return ShutdownReaction.BriefBlock(
                "雷神加速器可能尚未暂停计时（可取消关机先核对，几秒后自动放行）",
                holdMs: 3500);
        }

        return ShutdownReaction.AllowImmediate;
    }

    /// <summary>
    /// 在冷启动、睡眠/休眠唤醒或桌面解锁后检查遗留会话状态：
    /// 有 Token 时立即自动补停（不受锁屏影响）；需要弹出可见警告气泡时若处于锁屏状态，则暂缓并保留 <c>session.json</c>，待解锁桌面后再补弹。
    /// </summary>
    private async Task RecoverPendingSessionAsync(string trigger, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _resumeRecoveryGate, 1) != 0)
        {
            return;
        }

        try
        {
            // 冷启动/唤醒稍等网络与托盘就绪；解锁后短等 1.5s 让显示器点亮稳定；兜底轮询仅等 0.5s。
            int delayMs = trigger switch
            {
                "unlock" => 1500,
                "desktop-ready" => 500,
                _ => 3500
            };
            await Task.Delay(delayMs, ct).ConfigureAwait(false);

            SessionState s = _sessionGuard.Load();
            bool leigodRunning = ProcessSnapshot.IsProcessRunning("leigod.exe");
            bool needsRecovery = s.PendingAutoPause || s.PendingReminder || (s.ActiveSession && !leigodRunning);
            if (!needsRecovery)
            {
                _deferredReminderWaitingUnlock = false;
                return;
            }

            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            TrySyncTokenFromLlogs($"recovery:{trigger}");

            // 若有有效 Token 且属于“断网失败”或“突然断电遗留”，无论是否锁屏均立即自动补停。
            string? token = GetUsableToken();
            if (token is not null && (s.PendingAutoPause || s.ActiveSession))
            {
                PauseOutcome outcome = ExecuteApiPause($"recovery:{trigger}", token, TimeSpan.FromSeconds(4), maxAttempts: 2);
                switch (outcome)
                {
                    case PauseOutcome.PausedNow:
                        _deferredReminderWaitingUnlock = false;
                        _sessionGuard.MarkConfirmedPaused();
                        if (_config.NotifyOnPause && !IsDesktopLockedOrAbsent())
                        {
                            _window.ShowNotification("开机/唤醒补停成功", "已为你补停上次关机或断电前未暂停的雷神时长");
                        }
                        return;

                    case PauseOutcome.AlreadyPaused:
                        _deferredReminderWaitingUnlock = false;
                        _sessionGuard.MarkConfirmedPaused();
                        return;

                    case PauseOutcome.Failed:
                        if (!_config.FallbackReminder)
                        {
                            _deferredReminderWaitingUnlock = false;
                            _sessionGuard.MarkConfirmedPaused();
                            return;
                        }

                        if (IsDesktopLockedOrAbsent())
                        {
                            _deferredReminderWaitingUnlock = true;
                            _logger.Info($"[recovery:{trigger}] 当前处于锁屏或未就绪状态，暂缓弹出补停失败强提醒，等待解锁桌面");
                            return;
                        }

                        _deferredReminderWaitingUnlock = false;
                        _window.ShowNotification(
                            BuildRecoveryReminderTitle(s.LastTriggerReason),
                            "补停时网络异常，请立即打开雷神或手机 App 核对时长！",
                            isWarning: true);
                        _sessionGuard.MarkConfirmedPaused();
                        return;

                    case PauseOutcome.SessionExpired:
                        _tokenMarkedExpired = true;
                        break;
                }
            }

            // 降级强提醒分支：无有效 Token 或 Token 过期时提醒用户人工核对。
            if (!_config.FallbackReminder)
            {
                _deferredReminderWaitingUnlock = false;
                _sessionGuard.MarkConfirmedPaused();
                return;
            }

            DateTimeOffset checkSince = ComputeManualPauseCheckSince(s, nowUtc);
            if (HasManualPauseSince(checkSince))
            {
                _deferredReminderWaitingUnlock = false;
                _logger.Info($"[recovery:{trigger}] main 日志显示上次会话前已手动暂停，跳过强提醒");
                _sessionGuard.MarkConfirmedPaused();
                return;
            }

            // 唤醒瞬间通常仍在锁屏画面，Windows 会吞掉此刻弹出的气泡；保留待提醒状态待用户解锁进入桌面后再弹。
            if (IsDesktopLockedOrAbsent())
            {
                _deferredReminderWaitingUnlock = true;
                _logger.Info($"[recovery:{trigger}] 当前处于锁屏或未就绪状态，暂缓弹出未暂停强提醒，等待用户解锁桌面后再提醒");
                return;
            }

            _deferredReminderWaitingUnlock = false;

            long refUnix = s.LastEventAtUnixSeconds > 0 ? s.LastEventAtUnixSeconds : s.SessionStartedAtUnixSeconds;
            DateTimeOffset refUtc = refUnix > 0
                ? DateTimeOffset.FromUnixTimeSeconds(refUnix)
                : nowUtc;

            string localTime = refUtc.ToLocalTime().ToString("HH:mm");
            string elapsed = SessionGuard.FormatElapsedChinese(refUtc, nowUtc);
            string title = BuildRecoveryReminderTitle(s.LastTriggerReason);

            _window.ShowNotification(
                title,
                $"上次于 {localTime}（已过去 {elapsed}）未能确认暂停，请立即打开雷神或手机 App 核对时长！",
                isWarning: true);
            _logger.Warn($"[recovery:{trigger}] 已弹出开机/唤醒未暂停强提醒（原因={s.LastTriggerReason ?? "unknown"}，参考时间={localTime}，已过去={elapsed}）");

            // 提醒一次后清空待处理标记，避免后续每次重启重复打扰。
            _sessionGuard.MarkConfirmedPaused();
        }
        catch (OperationCanceledException)
        {
            // 守护退出时正常取消等待。
        }
        catch (Exception ex)
        {
            _logger.Warn($"[recovery:{trigger}] 恢复遗留会话异常：{ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _resumeRecoveryGate, 0);
        }
    }

    /// <summary>
    /// 推进一次二期游戏退出监控：按周期刷新游戏库目录快照，复用已预过滤的候选进程列表检测活跃游戏，
    /// 并在宽限倒计时归零时按“主路径幂等暂停 / 无 Token 降级提醒”执行处理。
    /// </summary>
    private void StepGameWatch(DateTimeOffset nowUtc, IReadOnlyList<RunningProcessInfo> candidateProcesses)
    {
        try
        {
            bool catalogRefreshed = false;
            if (_gameCatalog is null || (nowUtc - _gameCatalog.ScannedAtUtc) >= GameCatalogRefreshInterval)
            {
                _gameCatalog = GameLibraryScanner.Scan(_config);
                catalogRefreshed = true;
                _logger.Info($"已刷新游戏安装库快照：目录={_gameCatalog.Directories.Count}，已知主进程={_gameCatalog.KnownMainExeNames.Count}");
            }

            HashSet<uint>? visiblePids = null;
            if (_config.DetectLocalGamesHeuristically)
            {
                ProcessSnapshot.FillVisibleWindowProcessIds(_reusableVisiblePids);
                visiblePids = _reusableVisiblePids;
            }

            uint? fullscreenD3dPid = _config.DetectLocalGamesHeuristically
                ? NativeMethods.TryGetExclusiveFullscreenD3dPid()
                : null;
            List<DetectedGameProcess> activeGames = GameProcessDetector.DetectActiveGames(
                candidateProcesses,
                _gameCatalog,
                _config,
                visiblePids,
                fullscreenD3dPid,
                _userIgnoredExeSet,
                _userCustomExeSet,
                _reusableActiveGames);

            int graceSec = Math.Clamp(_config.GameExitGraceSeconds, 30, 1800);
            TimeSpan graceDuration = TimeSpan.FromSeconds(graceSec);
            GameWatchTickResult tick = _gameWatch.Update(true, activeGames, nowUtc, graceDuration);

            if (tick.Phase != _lastLoggedGamePhase)
            {
                switch (tick.Phase)
                {
                    case GameWatchPhase.Playing:
                        string resumeLabel = _lastLoggedGamePhase == GameWatchPhase.GraceCountdown ? "已重连/切换游戏，取消暂停倒计时" : "确认进入游戏";
                        _logger.Info($"[game-watch] {resumeLabel}：{tick.SummaryGameName ?? "未知游戏"}");
                        break;

                    case GameWatchPhase.GraceCountdown:
                        _logger.Info($"[game-watch] 游戏《{tick.SummaryGameName ?? "未知"}》已退出，开始 {graceSec} 秒宽限倒计时");
                        break;
                }

                _lastLoggedGamePhase = tick.Phase;
            }

            if (tick.Action == GameWatchActionKind.TriggerAutoPause)
            {
                _lastLoggedGamePhase = GameWatchPhase.Idle;
                HandleGameExitAutoPause(tick.SummaryGameName, graceSec, nowUtc);
            }

            if (catalogRefreshed)
            {
                TrimWorkingSetAfterColdWork();
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"[game-watch] 轮询异常：{ex.Message}");
        }
    }

    // 零分配预过滤回调：在调用 OpenProcess 之前直接排除系统进程与黑白名单无关进程。
    private bool ShouldSkipGameCandidate(ReadOnlySpan<char> exeNameSpan) =>
        GameProcessDetector.ShouldSkipProcessName(exeNameSpan, _userIgnoredExeSet, _userCustomExeSet);

    // 在自动暂停通知展示结束后（等待 6.5 秒）补做一次冷回收，压回首次 TLS 握手留下的可回收页。
    private void SchedulePostPauseMemoryTrim()
    {
        if (Interlocked.Exchange(ref _postPauseTrimScheduled, 1) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(6500), _cts.Token).ConfigureAwait(false);
                TrimWorkingSetAfterColdWork();
            }
            catch (OperationCanceledException)
            {
                // 守护退出时正常取消等待。
            }
            finally
            {
                Interlocked.Exchange(ref _postPauseTrimScheduled, 0);
            }
        });
    }

    // 在启动初始化、10 分钟低频全盘扫描或托管堆超阈值时执行强制压缩回收并归还冷页给操作系统。
    private static void TrimWorkingSetAfterColdWork()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        NativeMethods.TrimCurrentProcessWorkingSet();
    }

    /// <summary>
    /// 游戏退出熬过宽限期后的暂停与降级提醒处理（遵循决策：只要雷神开着且刚玩过游戏退出就幂等暂停）。
    /// </summary>
    private void HandleGameExitAutoPause(string? detectedGameName, int graceSeconds, DateTimeOffset nowUtc)
    {
        TrySyncTokenFromLlogs("before-game-exit-pause");

        // 若雷神 main 日志当前明确记录了正在加速的游戏名，优先用于通知文案。
        IReadOnlyList<string> llogsDirs = LeigodLocator.GetCandidateLlogsDirs(_leigodDir ?? LeigodLocator.Locate(_config.LeigodDir));
        AccelerationStatusSnapshot? acc = llogsDirs.Count > 0 ? LlogsScanner.GetLatestAccelerationStatus(llogsDirs) : null;
        string gameLabel = acc is { IsAccelerating: true } && !string.IsNullOrWhiteSpace(acc.GameName)
            ? acc.GameName
            : string.IsNullOrWhiteSpace(detectedGameName) ? "游戏" : detectedGameName;
        int graceMinutes = Math.Max(1, (int)Math.Round(graceSeconds / 60.0));

        string? token = GetUsableToken();
        if (token is not null)
        {
            string notifyTitle = "游戏已退出，雷神已自动暂停";
            string notifyBody = $"检测到《{gameLabel}》已退出满 {graceMinutes} 分钟，已为你自动暂停计时";
            PauseOutcome outcome = ExecuteApiPause("game-exit", token, TimeSpan.FromSeconds(5), maxAttempts: 2, notifyTitle, notifyBody);
            switch (outcome)
            {
                case PauseOutcome.PausedNow:
                case PauseOutcome.AlreadyPaused:
                    return;

                case PauseOutcome.Failed:
                    if (_config.FallbackReminder)
                    {
                        _window.ShowNotification(
                            "游戏已退出但暂停失败",
                            $"《{gameLabel}》退出已满 {graceMinutes} 分钟，网络异常未能暂停，请手动核对",
                            isWarning: true);
                    }
                    return;

                case PauseOutcome.SessionExpired:
                    _tokenMarkedExpired = true;
                    break;
            }
        }

        if (!_config.FallbackReminder)
        {
            return;
        }

        if (HasManualPauseSince(nowUtc.AddSeconds(-graceSeconds - 30)))
        {
            _logger.Info($"[game-exit] 检测到近期已手动暂停，跳过《{gameLabel}》退出提醒");
            return;
        }

        _window.ShowNotification(
            "游戏已退出，请确认是否暂停雷神",
            $"检测到《{gameLabel}》已退出满 {graceMinutes} 分钟，当前无法自动暂停，请及时核对",
            isWarning: true);
        _logger.Warn($"[game-exit] 无可用 Token，已弹出《{gameLabel}》退出未暂停提醒");
    }

    /// <summary>
    /// 按给定超时与重试次数同步调用雷神云端暂停接口。
    /// 仅在真实执行暂停成功（PausedNow）且非恢复流程内部时按配置弹通知（支持自定义标题与正文）。
    /// </summary>
    private PauseOutcome ExecuteApiPause(
        string trigger,
        string token,
        TimeSpan perHostTimeout,
        int maxAttempts,
        string? customTitle = null,
        string? customBody = null)
    {
        PauseOutcome lastOutcome = PauseOutcome.Failed;

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            PauseResult result = _api.PauseAsync(token, perHostTimeout).GetAwaiter().GetResult();
            lastOutcome = result.Outcome;
            _logger.Info($"[{trigger}] 第 {attempt} 次暂停结果：{result.Outcome} (code={result.Code}, msg={result.Message})");

            switch (result.Outcome)
            {
                case PauseOutcome.PausedNow:
                    if (_config.NotifyOnPause && !trigger.StartsWith("recovery:", StringComparison.Ordinal))
                    {
                        string title = customTitle ?? "雷神已自动暂停";
                        string body = customBody ?? (trigger.StartsWith("system:", StringComparison.Ordinal)
                            ? "关机/休眠前已为你暂停计时"
                            : "检测到雷神退出，已为你暂停计时");
                        _window.ShowNotification(title, body);
                    }
                    if (!trigger.StartsWith("system:", StringComparison.Ordinal))
                    {
                        SchedulePostPauseMemoryTrim();
                    }
                    return PauseOutcome.PausedNow;

                case PauseOutcome.AlreadyPaused:
                    if (!trigger.StartsWith("system:", StringComparison.Ordinal))
                    {
                        SchedulePostPauseMemoryTrim();
                    }
                    return result.Outcome;

                case PauseOutcome.SessionExpired:
                    return result.Outcome;
            }
        }

        return lastOutcome;
    }

    /// <summary>
    /// 从官方 <c>llogs</c> 候选目录中只读扫描最新 Token；命中新值时即时刷新内存缓存、解除过期标记并 DPAPI 加密落盘。
    /// </summary>
    private void TrySyncTokenFromLlogs(string reason)
    {
        if (_simulateNoToken)
        {
            return;
        }

        _lastTokenSyncUtc = DateTimeOffset.UtcNow;
        _leigodDir ??= LeigodLocator.Locate(_config.LeigodDir);

        IReadOnlyList<string> dirs = LeigodLocator.GetCandidateLlogsDirs(_leigodDir);
        if (dirs.Count == 0)
        {
            return;
        }

        LogTokenHit? hit = LlogsScanner.ExtractLatestToken(dirs);
        if (hit is null || string.IsNullOrWhiteSpace(hit.Token))
        {
            return;
        }

        if (!string.Equals(hit.Token, _cachedToken, StringComparison.Ordinal))
        {
            _cachedToken = hit.Token;
            _tokenMarkedExpired = false;
            _tokenStore.Save(hit.Token, hit.Source);
            _logger.Info($"[{reason}] 已从官方日志同步最新 Token 并 DPAPI 加密保存（来源：{hit.Source}）");
        }
    }

    // 综合会话锁屏标志与 Shell 通知状态，判断当前是否处于无法看到气泡的锁屏或屏保画面。
    private bool IsDesktopLockedOrAbsent() =>
        _window.IsSessionLocked || NativeMethods.IsWorkstationLockedOrAbsent();

    // 按触发原因生成准确的未暂停强提醒标题。
    private static string BuildRecoveryReminderTitle(string? reason) => reason switch
    {
        "sleep" => "⚠ 上次睡眠前雷神可能未暂停",
        "shutdown" or "endsession" => "⚠ 上次关机前雷神可能未暂停",
        _ => "⚠ 上次离开前雷神可能未暂停"
    };

    // 返回当前可用且未被云端判定失效的 Token；无缓存、已失效或处于模拟降级模式时返回 null。
    private string? GetUsableToken()
    {
        if (_simulateNoToken || _tokenMarkedExpired)
        {
            return null;
        }

        string? token = _cachedToken;
        if (string.IsNullOrWhiteSpace(token))
        {
            token = _tokenStore.Load()?.Token;
            _cachedToken = token;
        }

        return string.IsNullOrWhiteSpace(token) ? null : token;
    }

    // 计算降级态核查 main-*.log 手动暂停记录的起始时间：取会话开始时间与“当前前推 5 分钟”中的较晚者，
    // 若无会话开始记录则直接回退到“当前前推 5 分钟”。
    private static DateTimeOffset ComputeManualPauseCheckSince(SessionState session, DateTimeOffset nowUtc)
    {
        DateTimeOffset lookback = nowUtc - ManualPauseLookback;
        if (session.SessionStartedAtUnixSeconds <= 0)
        {
            return lookback;
        }

        DateTimeOffset started = DateTimeOffset.FromUnixTimeSeconds(session.SessionStartedAtUnixSeconds);
        return started > lookback ? started : lookback;
    }

    // 查询各候选日志目录下的 main-*.log 中自 sinceUtc 以来是否出现过手动暂停操作。
    private bool HasManualPauseSince(DateTimeOffset sinceUtc)
    {
        _leigodDir ??= LeigodLocator.Locate(_config.LeigodDir);
        IReadOnlyList<string> dirs = LeigodLocator.GetCandidateLlogsDirs(_leigodDir);
        return dirs.Count > 0 && LlogsScanner.HasManualPauseSince(dirs, sinceUtc);
    }

    /// <summary>
    /// 释放隐藏消息窗口、HTTP 客户端与取消令牌资源。
    /// </summary>
    public void Dispose()
    {
        _window.Dispose();
        _api.Dispose();
        _cts.Dispose();
    }
}
