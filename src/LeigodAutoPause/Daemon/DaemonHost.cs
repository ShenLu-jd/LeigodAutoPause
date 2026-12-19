using LeigodAutoPause.Api;
using LeigodAutoPause.Asar;
using LeigodAutoPause.Config;
using LeigodAutoPause.Logging;
using LeigodAutoPause.Win32;

namespace LeigodAutoPause.Daemon;

/// <summary>
/// 后台隐形守护宿主：统筹单实例互斥、Named Pipe 事件接收、Win32 关机/休眠抢停、
/// 雷神进程退出兜底暂停以及 app.asar 补丁自愈。
/// </summary>
internal sealed class DaemonHost : IDisposable
{
    // ---- 核心协作组件 ----
    // 运行配置快照（启动时从 config.json 加载）。
    private readonly AppConfig _config;
    // 当前用户作用域的 DPAPI 加密 Token 存储。
    private readonly DpapiTokenStore _tokenStore;
    // app.asar 补丁检测、备份与自动重打执行器。
    private readonly AsarAutoHealer _healer;
    // 雷神云端暂停 API 客户端（支持主备双域名切换）。
    private readonly LeigodApiClient _api;
    // 滚动脱敏文件日志器。
    private readonly FileLogger _logger;
    // 统一停止信号，用于协同退出 PipeServer 与监测循环。
    private readonly CancellationTokenSource _cts = new();
    // 接收关机/休眠广播与停止信号的不可见顶层 Win32 窗口。
    private readonly ShutdownWindow _window;
    // 接收雷神补丁事件推送的本机 Named Pipe 服务端。
    private readonly PipeServer _pipeServer;
    // 监听 resources\app.asar 变更的文件监控器；定位失败或启动异常时为 null。
    private FileSystemWatcher? _asarWatcher;

    // ---- 运行态字段 ----
    // 已定位的雷神安装目录；启动时探测，未命中时在后续自愈重试中懒加载。
    private string? _leigodDir;
    // 内存热缓存的 account_token；启动时从 DPAPI 文件预热，收到 Pipe token 消息时即时刷新。
    private string? _cachedToken;
    // 最近一次确认完成暂停（内部钩子或 API 调用）的 UTC 时间；用于 15 秒去重窗口，未触发过时为 MinValue。
    private DateTimeOffset _lastHookPausedUtc = DateTimeOffset.MinValue;
    // 跨线程待修复标记：文件监控回调或雷神运行中推迟补丁时置 true，主循环在雷神退出后成功重打或确定失败后清零。
    private volatile bool _pendingHeal;

    /// <summary>
    /// 装配守护运行所需的核心组件（此时尚未启动监听线程与文件监控）。
    /// </summary>
    public DaemonHost(AppConfig config, DpapiTokenStore tokenStore, FileLogger logger)
    {
        _config = config;
        _tokenStore = tokenStore;
        _logger = logger;
        _healer = new AsarAutoHealer(logger);
        _api = new LeigodApiClient();
        _window = new ShutdownWindow(OnSystemSuspendOrShutdown, () => _cts.Cancel(), logger);
        _pipeServer = new PipeServer(AppPaths.PipeName, OnPipeMessage, logger);
    }

    /// <summary>
    /// 启动守护主流程并阻塞直至收到停止信号或系统会话结束。
    /// 若本会话已存在运行中的守护实例，则静默返回 0。
    /// </summary>
    public int Run()
    {
        // 第一阶段：获取当前会话级单实例互斥体，防止开机自启与手动启动并存。
        using var mutex = new Mutex(initiallyOwned: true, AppPaths.MutexName, out bool createdNew);
        if (!createdNew)
        {
            _logger.Info("守护进程已在运行中，跳过重复启动");
            return 0;
        }

        // 第二阶段：预热本地缓存 Token、定位雷神安装目录并执行一次补丁状态检查与文件监听挂载。
        _logger.Info($"守护进程启动（PID={Environment.ProcessId}）");
        _cachedToken = _tokenStore.Load()?.Token;
        _leigodDir = LeigodLocator.Locate(_config.LeigodDir);
        _logger.Info($"雷神安装目录：{_leigodDir ?? "未发现"}");

        if (_config.AutoHealPatch && _leigodDir is not null)
        {
            TryHealPatch("startup");
            StartAsarWatcher(_leigodDir);
        }

        // 第三阶段：启动关机/休眠隐藏窗口与 Named Pipe 服务，进入轻量进程监测循环。
        _window.Start();
        Task pipeTask = _pipeServer.RunAsync(_cts.Token);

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
            // 退出阶段：统一取消异步任务并释放监听器与消息窗口资源。
            _cts.Cancel();
            try { pipeTask.Wait(TimeSpan.FromSeconds(1)); } catch { }
            _asarWatcher?.Dispose();
            _window.Dispose();
            _logger.Info("守护进程已退出");
        }

        return 0;
    }

    /// <summary>
    /// 每 2 秒轮询一次 <c>leigod.exe</c> 存活状态：
    /// 由运行转为退出时触发兜底暂停与补丁自愈；未运行且存在待修复标记时重试补丁。
    /// </summary>
    private void MonitorLoop(CancellationToken ct)
    {
        bool wasRunning = ProcessSnapshot.IsProcessRunning("leigod.exe");
        while (!ct.IsCancellationRequested)
        {
            ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(2));
            if (ct.IsCancellationRequested)
            {
                break;
            }

            bool isRunning = ProcessSnapshot.IsProcessRunning("leigod.exe");

            if (wasRunning && !isRunning)
            {
                _logger.Info("检测到 leigod.exe 退出");
                HandleLeigodExit(ct);
            }
            else if (!isRunning && _pendingHeal && _config.AutoHealPatch)
            {
                TryHealPatch("pending-retry");
            }

            wasRunning = isRunning;
        }
    }

    /// <summary>
    /// 处理雷神进程退出事件：先延迟二次确认防自动更新重启误判，再按去重窗口决定是否调用云端暂停兜底，最后触发补丁自愈。
    /// </summary>
    private void HandleLeigodExit(CancellationToken ct)
    {
        // 第一阶段：延迟确认（限幅 0.5~10 秒），若期间重新拉起则视为内部重启并取消兜底。
        int confirmMs = Math.Clamp(_config.ExitConfirmDelayMs, 500, 10000);
        if (ct.WaitHandle.WaitOne(confirmMs))
        {
            return;
        }

        // 若刚刚发生的是雷神内部重启（如自动更新），不误触暂停。
        if (ProcessSnapshot.IsProcessRunning("leigod.exe"))
        {
            _logger.Info("leigod.exe 已重新启动，取消本次退出兜底暂停");
            return;
        }

        // 第二阶段：15 秒去重窗口避免 before-quit 钩子刚完成暂停后，外部进程监测在退出瞬间重复请求并弹通知。
        if (_config.PauseOnLeigodExit)
        {
            TimeSpan sinceHook = DateTimeOffset.UtcNow - _lastHookPausedUtc;
            if (sinceHook <= TimeSpan.FromSeconds(15))
            {
                _logger.Info($"雷神 before-quit 钩子已于 {sinceHook.TotalSeconds:F1}s 前完成暂停，跳过外部重复请求");
            }
            else
            {
                ExecuteApiPause("leigod-exit-fallback", TimeSpan.FromSeconds(5), maxAttempts: 2);
            }
        }

        // 第三阶段：留出 1500ms 等待操作系统彻底释放退出进程的 app.asar 文件句柄，再校验并重打补丁。
        if (_config.AutoHealPatch)
        {
            if (!ct.WaitHandle.WaitOne(1500))
            {
                TryHealPatch("after-leigod-exit");
            }
        }
    }

    /// <summary>
    /// 响应系统关机、注销或睡眠/休眠广播，以短超时重试策略同步抢停计时。
    /// </summary>
    private void OnSystemSuspendOrShutdown(string reason)
    {
        if (!_config.PauseOnShutdownOrSleep)
        {
            return;
        }

        _logger.Info($"收到系统事件 [{reason}]，开始同步抢停");
        ExecuteApiPause($"system:{reason}", TimeSpan.FromSeconds(2), maxAttempts: 2);
    }

    /// <summary>
    /// 读取内存或 DPAPI 缓存 Token 并按给定重试次数同步调用云端暂停接口。
    /// 仅在真实执行暂停成功（PausedNow）时按配置弹轻通知；已暂停（400803）与过期场景均立即终止重试。
    /// </summary>
    private void ExecuteApiPause(string trigger, TimeSpan perHostTimeout, int maxAttempts)
    {
        string? token = _cachedToken ?? _tokenStore.Load()?.Token;
        if (string.IsNullOrWhiteSpace(token))
        {
            _logger.Warn($"[{trigger}] 本地尚无已同步的 DPAPI Token，跳过兜底暂停");
            return;
        }

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            PauseResult result = _api.PauseAsync(token, perHostTimeout).GetAwaiter().GetResult();
            _logger.Info($"[{trigger}] 第 {attempt} 次暂停结果：{result.Outcome} (code={result.Code}, msg={result.Message})");

            switch (result.Outcome)
            {
                case PauseOutcome.PausedNow:
                    _lastHookPausedUtc = DateTimeOffset.UtcNow;
                    if (_config.NotifyOnPause)
                    {
                        _window.ShowNotification("雷神已自动暂停", trigger.StartsWith("system:") ? "关机/休眠前已为你暂停计时" : "检测到雷神退出，已为你暂停计时");
                    }
                    return;

                case PauseOutcome.AlreadyPaused:
                    _lastHookPausedUtc = DateTimeOffset.UtcNow;
                    return;

                case PauseOutcome.SessionExpired:
                    _logger.Warn($"[{trigger}] 缓存 Token 已过期，等待下次打开雷神时自动刷新");
                    return;
            }
        }
    }

    /// <summary>
    /// 分发来自雷神主进程补丁的管道消息：同步 Token、记录暂停回执并按配置弹通知，以及预留恢复事件日志。
    /// </summary>
    private void OnPipeMessage(PipeMessage msg)
    {
        switch (msg.Type)
        {
            case "token":
                if (!string.IsNullOrWhiteSpace(msg.Token))
                {
                    _cachedToken = msg.Token.Trim();
                    _tokenStore.Save(_cachedToken, msg.Source ?? "ipc");
                    _logger.Info($"已通过 Named Pipe 加密同步最新 Token（来源：{msg.Source}）");
                }
                break;

            case "paused":
                _lastHookPausedUtc = DateTimeOffset.UtcNow;
                _logger.Info($"收到雷神内部暂停回执（source={msg.Source}, ok={msg.Ok}）");
                // 仅在退出前钩子真正成功时弹窗，避免日常在客户端手动点暂停也被重复打扰。
                if (string.Equals(msg.Source, "before-quit", StringComparison.Ordinal) &&
                    msg.Ok == true &&
                    _config.NotifyOnPause)
                {
                    _window.ShowNotification("雷神已自动暂停", "退出雷神前已为你自动暂停计时");
                }
                break;

            case "resumed":
                _logger.Info($"收到雷神恢复/加速事件（source={msg.Source}）");
                break;
        }
    }

    /// <summary>
    /// 执行一次补丁自愈校验；若因雷神运行中或文件占用暂不可写，则置位 <c>_pendingHeal</c> 留待后续轮询重试。
    /// </summary>
    private void TryHealPatch(string reason)
    {
        _leigodDir ??= LeigodLocator.Locate(_config.LeigodDir);
        if (_leigodDir is null)
        {
            return;
        }

        HealResult res = _healer.EnsurePatched(_leigodDir, AppPaths.PipeName);
        if (res.DeferredUntilExit)
        {
            _pendingHeal = true;
            _logger.Info($"[{reason}] {res.Message}");
        }
        else if (res.Success)
        {
            _pendingHeal = false;
            if (!res.Message.Contains("无需重复", StringComparison.Ordinal))
            {
                _logger.Info($"[{reason}] {res.Message}");
            }
        }
        else
        {
            _pendingHeal = false;
            _logger.Warn($"[{reason}] {res.Message}");
        }
    }

    /// <summary>
    /// 监听雷神 <c>resources\app.asar</c> 的替换与写入变化，以便在官方客户端热更新后及时排队校验补丁。
    /// </summary>
    private void StartAsarWatcher(string leigodDir)
    {
        try
        {
            string resDir = LeigodLocator.GetResourcesDir(leigodDir);
            if (!Directory.Exists(resDir))
            {
                return;
            }

            _asarWatcher = new FileSystemWatcher(resDir, "app.asar")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                EnableRaisingEvents = true
            };
            _asarWatcher.Changed += OnAsarChanged;
            _asarWatcher.Created += OnAsarChanged;
            _asarWatcher.Renamed += OnAsarChanged;
        }
        catch (Exception ex)
        {
            _logger.Warn($"启动 app.asar 文件监听失败：{ex.Message}");
        }
    }

    // 仅置位待校验标记，交由主循环在雷神退出且句柄释放后串行执行补丁，避免在 IO 回调线程直接写盘。
    private void OnAsarChanged(object sender, FileSystemEventArgs e)
    {
        if (!_config.AutoHealPatch || _leigodDir is null)
        {
            return;
        }

        _pendingHeal = true;
        _logger.Info($"检测到 app.asar 变动（{e.ChangeType}），已安排校验与自动重打补丁");
    }

    /// <summary>
    /// 释放文件监听、隐藏消息窗口、HTTP 客户端与取消令牌资源。
    /// </summary>
    public void Dispose()
    {
        _asarWatcher?.Dispose();
        _window.Dispose();
        _api.Dispose();
        _cts.Dispose();
    }
}
