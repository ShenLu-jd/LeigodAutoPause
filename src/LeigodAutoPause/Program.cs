using LeigodAutoPause.Api;
using LeigodAutoPause.Config;
using LeigodAutoPause.Daemon;
using LeigodAutoPause.Games;
using LeigodAutoPause.Leigod;
using LeigodAutoPause.Logging;
using LeigodAutoPause.Win32;
using Microsoft.Win32;

namespace LeigodAutoPause;

/// <summary>
/// 程序统一入口：传入 <c>--daemon</c> 时静默启动后台守护，其余参数按 CLI 子命令分发并附着控制台输出。
/// </summary>
internal static class Program
{
    /// <summary>
    /// 初始化本地数据目录与基础服务后，按启动参数分流至后台守护模式或 CLI 管理模式。
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        AppPaths.EnsureDataDir();
        var logger = new FileLogger();
        var config = AppConfig.Load();
        var tokenStore = new DpapiTokenStore();

        // 守护模式绝不附着控制台，确保开机自启与日常运行完全隐形。
        if (args.Length > 0 && string.Equals(args[0], "--daemon", StringComparison.OrdinalIgnoreCase))
        {
            bool simulateNoToken = args.Skip(1).Any(a => string.Equals(a, "--simulate-no-token", StringComparison.OrdinalIgnoreCase));
            bool replaceExisting = args.Skip(1).Any(a => string.Equals(a, "--replace", StringComparison.OrdinalIgnoreCase));
            using DaemonHost daemon = new(config, tokenStore, logger, simulateNoToken, notifyOnStart: false, replaceExisting: replaceExisting);
            return daemon.Run();
        }

        bool hasConsole = ConsoleHelper.AttachParentIfNeeded();
        try
        {
            if (args.Length == 0)
            {
                // 在 CMD/PowerShell 中无参数调用仍打印帮助；在资源管理器双击或点击开始菜单（无父控制台）时直接后台拉起守护并给予气泡反馈。
                if (hasConsole)
                {
                    PrintHelp();
                    return 0;
                }

                return RunInteractiveDoubleClick(config, tokenStore, logger);
            }

            if (IsHelpArg(args[0]))
            {
                PrintHelp();
                return 0;
            }

            string cmd = args[0].ToLowerInvariant();
            string[] rest = args.Length > 1 ? args[1..] : [];

            return cmd switch
            {
                "status" => RunStatusAsync(config, tokenStore).GetAwaiter().GetResult(),
                "sync" => RunSync(config, tokenStore, logger),
                "pause" => RunPauseAsync(config, tokenStore, logger).GetAwaiter().GetResult(),
                "games" => RunGames(config),
                "game" => RunGameRule(rest, config),
                "config" => RunConfig(rest, config),
                "doctor" => RunDoctor(config, tokenStore, logger),
                "logs" => RunLogs(rest, logger),
                "test-notify" => RunTestNotify(rest, logger),
                "stop" => RunStop(),
                "uninstall-cleanup" => RunUninstallCleanup(),
                _ => UnknownCommand(cmd)
            };
        }
        finally
        {
            ConsoleHelper.RestorePromptIfAttached();
        }
    }

    /// <summary>
    /// 响应用户双击 EXE 或点击开始菜单快捷方式的无参数无控制台启动：
    /// 未运行时后台启动守护并弹启动提示；已在运行时弹“已在后台运行中”提示后安全退出。
    /// </summary>
    private static int RunInteractiveDoubleClick(AppConfig config, DpapiTokenStore tokenStore, FileLogger logger)
    {
        if (IsDaemonRunning())
        {
            using var window = new ShutdownWindow(
                _ => ShutdownReaction.AllowImmediate,
                () => { },
                () => { },
                logger);
            window.Start();
            window.ShowNotification("LeigodAutoPause 已在后台运行中", "无需重复启动，关闭雷神或关机时会自动暂停");
            // 气泡依托临时窗口句柄显示，等待 5.5 秒后再销毁以免被系统提前撤下。
            Thread.Sleep(5500);
            return 0;
        }

        using var daemon = new DaemonHost(config, tokenStore, logger, simulateNoToken: false, notifyOnStart: true);
        return daemon.Run();
    }

    // 识别常见帮助参数别名。
    private static bool IsHelpArg(string arg) =>
        arg is "-h" or "--help" or "/?" or "help";

    // 打印命令行用法与子命令说明。
    private static void PrintHelp()
    {
        Console.WriteLine($"LeigodAutoPause v{AppPaths.AppVersion} — 雷神加速器零入侵自动暂停与关机兜底提醒工具");
        Console.WriteLine("提示：直接双击 leigod-pause.exe 或点击开始菜单快捷方式，会自动在后台启动或检查守护状态。");
        Console.WriteLine();
        Console.WriteLine("用法:");
        Console.WriteLine("  leigod-pause --daemon [--replace] [--simulate-no-token]  启动后台隐形守护（--replace 用于升级接管旧实例）");
        Console.WriteLine("  leigod-pause status                查看守护、雷神、日志源、会话与 Token 状态");
        Console.WriteLine("  leigod-pause sync                  立即从雷神官方 llogs 只读提取并加密保存 Token");
        Console.WriteLine("  leigod-pause pause                 立即调用云端接口执行暂停");
        Console.WriteLine("  leigod-pause games                 查看当前加速游戏、已扫描游戏库与活跃游戏进程");
        Console.WriteLine("  leigod-pause game <子命令>         管理独立游戏白名单与忽略黑名单");
        Console.WriteLine("    add <exe或目录>                  添加非平台独立游戏进程名或安装目录");
        Console.WriteLine("    remove <exe或目录>               移除自定义游戏进程名或目录");
        Console.WriteLine("    ignore <exe>                     忽略误报进程（最高优先级）");
        Console.WriteLine("    unignore <exe>                   取消忽略指定进程");
        Console.WriteLine("    list                             查看当前自定义白名单与黑名单");
        Console.WriteLine("  leigod-pause logs [行数]           查看 app.log 路径与最近 N 行日志（默认 30 行）");
        Console.WriteLine("  leigod-pause test-notify [warn]    立即弹出一条带系统提示音的测试气泡通知");
        Console.WriteLine("  leigod-pause config [选项]         查看或修改配置项");
        Console.WriteLine("    --notify on|off                  真实暂停成功时是否弹提示音通知");
        Console.WriteLine("    --watch-games on|off             是否启用游戏退出后自动暂停（默认 on）");
        Console.WriteLine("    --local-game-detect on|off       是否启用本地非平台游戏零配置识别（默认 on）");
        Console.WriteLine("    --game-grace <秒>                全部游戏退出后的宽限倒计时（30-1800，默认 300）");
        Console.WriteLine("    --fallback-reminder on|off       无 Token 降级态是否启用忘关强提醒");
        Console.WriteLine("    --shutdown-warn on|off           无 Token 关机时是否短暂提示（3.5 秒）");
        Console.WriteLine("    --pause-on-exit on|off           雷神退出时是否自动暂停/提醒");
        Console.WriteLine("    --pause-on-sleep on|off          关机/休眠时是否抢停/落盘提醒");
        Console.WriteLine("    --leigod-dir <路径>              手动指定雷神安装根目录");
        Console.WriteLine("    --show                           仅显示当前配置");
        Console.WriteLine("  leigod-pause doctor                只读自检安装目录、官方日志健康度与运行环境");
        Console.WriteLine("  leigod-pause stop                  停止正在运行的后台守护");
        Console.WriteLine("  leigod-pause uninstall-cleanup     卸载时停守护、移除自启并清理本地数据");
    }

    /// <summary>
    /// 汇总本机守护进程、雷神客户端、官方日志源、会话守卫与 DPAPI Token 状态；
    /// 存在缓存 Token 时补充一次只读云端状态查询（不打印明文 Token）。
    /// </summary>
    private static async Task<int> RunStatusAsync(AppConfig config, DpapiTokenStore tokenStore)
    {
        // 第一阶段：收集本机运行态、目录版本、候选日志健康度、会话状态与加密凭据信息。
        string? leigodDir = LeigodLocator.Locate(config.LeigodDir);
        string? version = leigodDir is null ? null : LeigodLocator.GetVersion(leigodDir);
        bool daemonRunning = IsDaemonRunning();
        bool leigodRunning = ProcessSnapshot.IsProcessRunning("leigod.exe");

        IReadOnlyList<string> llogsDirs = LeigodLocator.GetCandidateLlogsDirs(leigodDir);
        LlogsHealthSummary health = LlogsScanner.InspectHealth(llogsDirs);
        AccelerationStatusSnapshot? accStatus = llogsDirs.Count > 0 ? LlogsScanner.GetLatestAccelerationStatus(llogsDirs) : null;
        CachedTokenRecord? tokenRecord = tokenStore.Load();
        SessionState session = new SessionGuard().Load();

        Console.WriteLine("=== LeigodAutoPause 状态 ===");
        Console.WriteLine($"程序版本   : v{AppPaths.AppVersion}");
        Console.WriteLine($"运行模式   : 零入侵双日志自动暂停 + 游戏退出宽限监控 + 降级智能提醒");
        Console.WriteLine($"守护进程   : {(daemonRunning ? "运行中" : "未运行")}");
        Console.WriteLine($"雷神进程   : {(leigodRunning ? "运行中" : "未运行")}");
        Console.WriteLine($"雷神目录   : {leigodDir ?? "未找到"}{(version is null ? "" : $" (v{version})")}");
        Console.WriteLine($"加速状态   : {FormatAccelerationStatus(accStatus)}");
        Console.WriteLine($"游戏监控   : {(config.WatchGameExit ? $"开启（宽限 {Math.Clamp(config.GameExitGraceSeconds, 30, 1800)} 秒）" : "关闭")}");
        Console.WriteLine($"日志目录   : {(health.ExistingDirs.Count > 0 ? string.Join(" ; ", health.ExistingDirs) : "未找到")}");
        Console.WriteLine($"日志探测   : {(health.HasDetectableToken ? $"可提取 Token（来源={health.LatestTokenSource}）" : "未检测到明文 Token（将自动启用降级提醒）")}");
        Console.WriteLine($"会话守卫   : {FormatSessionState(session)}");
        Console.WriteLine($"暂停通知   : {(config.NotifyOnPause ? "开启" : "关闭")}");
        Console.WriteLine($"降级提醒   : {(config.FallbackReminder ? "开启" : "关闭")}（关机短暂提示={(config.WarnOnShutdownWithoutToken ? "开启" : "关闭")}）");
        Console.WriteLine($"Token 缓存 : {(tokenRecord is null ? "暂无（可运行 leigod-pause sync 或启动雷神自动同步）" : $"已加密保存（来源={tokenRecord.Source}, 更新={DateTimeOffset.FromUnixTimeSeconds(tokenRecord.UpdatedAtUnixSeconds).ToLocalTime():yyyy-MM-dd HH:mm:ss}）")}");

        // 第二阶段：存在本地 Token 时补充查询云端状态，仅用于展示，并提示假暂停风险。
        if (tokenRecord is not null)
        {
            using var api = new LeigodApiClient();
            UserInfoResult info = await api.QueryInfoAsync(tokenRecord.Token, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            if (info.Success)
            {
                string state = info.PauseStatusId == 1 ? "云端标记已暂停（注意：可能存在假暂停）" : info.PauseStatusId == 0 ? "加速中" : "未知";
                Console.WriteLine($"云端状态   : {state}");
            }
            else
            {
                Console.WriteLine($"云端查询   : 失败 ({info.Code}: {info.Message})");
            }
        }

        return 0;
    }

    /// <summary>
    /// 立即只读扫描雷神官方 <c>llogs</c> 候选目录，提取最新 Token 并通过 Windows DPAPI 加密写入本地（不输出明文）。
    /// </summary>
    private static int RunSync(AppConfig config, DpapiTokenStore tokenStore, FileLogger logger)
    {
        string? leigodDir = LeigodLocator.Locate(config.LeigodDir);
        IReadOnlyList<string> llogsDirs = LeigodLocator.GetCandidateLlogsDirs(leigodDir);
        if (llogsDirs.Count == 0)
        {
            Console.WriteLine("错误：未找到雷神官方 llogs 日志目录，请先运行一次雷神客户端或使用 config --leigod-dir 指定。");
            return 1;
        }

        LogTokenHit? hit = LlogsScanner.ExtractLatestToken(llogsDirs);
        if (hit is null)
        {
            Console.WriteLine("未在官方日志中检测到可用 Token（可能尚未登录，或新版日志已脱敏）。工具将自动以智能提醒模式兜底。");
            return 1;
        }

        tokenStore.Save(hit.Token, hit.Source);
        logger.Info($"[CLI sync] 已从官方日志同步最新 Token（来源：{hit.Source}）");
        Console.WriteLine($"已安全同步最新 Token 并 DPAPI 加密保存（来源={hit.Source}, 日志时间={hit.TimestampUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}）。");
        return 0;
    }

    /// <summary>
    /// 使用本地 DPAPI 缓存 Token 立即调用一次云端暂停接口（幂等，400803 视为成功）。
    /// 若缓存为空，会先自动尝试从官方日志同步一次。
    /// </summary>
    private static async Task<int> RunPauseAsync(AppConfig config, DpapiTokenStore tokenStore, FileLogger logger)
    {
        CachedTokenRecord? tokenRecord = tokenStore.Load();
        if (tokenRecord is null || string.IsNullOrWhiteSpace(tokenRecord.Token))
        {
            string? leigodDir = LeigodLocator.Locate(config.LeigodDir);
            LogTokenHit? hit = LlogsScanner.ExtractLatestToken(LeigodLocator.GetCandidateLlogsDirs(leigodDir));
            if (hit is null)
            {
                Console.WriteLine("错误：本地无 DPAPI 缓存 Token，且官方日志中未检测到可用 Token，请打开雷神或手机 App 手动暂停。");
                return 1;
            }

            tokenStore.Save(hit.Token, hit.Source);
            tokenRecord = new CachedTokenRecord
            {
                Token = hit.Token,
                Source = hit.Source,
                UpdatedAtUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            };
            logger.Info($"[CLI pause] 自动从官方日志补同步 Token（来源：{hit.Source}）");
        }

        using var api = new LeigodApiClient();
        PauseResult result = await api.PauseAsync(tokenRecord.Token, TimeSpan.FromSeconds(6)).ConfigureAwait(false);
        logger.Info($"[CLI pause] 结果：{result.Outcome} (code={result.Code}, msg={result.Message})");
        Console.WriteLine($"暂停结果：{result.Outcome} — {result.Message} (code={result.Code})");
        return result.Outcome is PauseOutcome.PausedNow or PauseOutcome.AlreadyPaused ? 0 : 1;
    }

    /// <summary>
    /// 读取并按命令行开关更新 <c>config.json</c>，最后统一打印当前生效配置。
    /// </summary>
    private static int RunConfig(string[] args, AppConfig config)
    {
        bool changed = false;

        if (TryParseBool(GetOptionValue(args, "--notify"), out bool notify))
        {
            config.NotifyOnPause = notify;
            changed = true;
        }

        if (TryParseBool(GetOptionValue(args, "--fallback-reminder"), out bool fallbackReminder))
        {
            config.FallbackReminder = fallbackReminder;
            changed = true;
        }

        if (TryParseBool(GetOptionValue(args, "--shutdown-warn"), out bool shutdownWarn))
        {
            config.WarnOnShutdownWithoutToken = shutdownWarn;
            changed = true;
        }

        if (TryParseBool(GetOptionValue(args, "--pause-on-exit"), out bool pauseExit))
        {
            config.PauseOnLeigodExit = pauseExit;
            changed = true;
        }

        if (TryParseBool(GetOptionValue(args, "--pause-on-sleep"), out bool pauseSleep))
        {
            config.PauseOnShutdownOrSleep = pauseSleep;
            changed = true;
        }

        if (TryParseBool(GetOptionValue(args, "--watch-games"), out bool watchGames))
        {
            config.WatchGameExit = watchGames;
            changed = true;
        }

        if (TryParseBool(GetOptionValue(args, "--local-game-detect"), out bool localGameDetect))
        {
            config.DetectLocalGamesHeuristically = localGameDetect;
            changed = true;
        }

        string? graceVal = GetOptionValue(args, "--game-grace");
        if (graceVal is not null && int.TryParse(graceVal, out int parsedGrace))
        {
            config.GameExitGraceSeconds = Math.Clamp(parsedGrace, 30, 1800);
            changed = true;
        }

        string? dirVal = GetOptionValue(args, "--leigod-dir");
        if (dirVal is not null)
        {
            config.LeigodDir = string.IsNullOrWhiteSpace(dirVal) ? null : Path.GetFullPath(dirVal);
            changed = true;
        }

        if (changed)
        {
            config.Save();
            Console.WriteLine("配置已保存。");
        }

        Console.WriteLine($"配置文件         : {AppPaths.ConfigFile}");
        Console.WriteLine($"LeigodDir        : {config.LeigodDir ?? "(自动探测)"}");
        Console.WriteLine($"Notify           : {(config.NotifyOnPause ? "on" : "off")}");
        Console.WriteLine($"FallbackReminder : {(config.FallbackReminder ? "on" : "off")}");
        Console.WriteLine($"ShutdownWarn     : {(config.WarnOnShutdownWithoutToken ? "on" : "off")}");
        Console.WriteLine($"PauseExit        : {(config.PauseOnLeigodExit ? "on" : "off")}");
        Console.WriteLine($"PauseSleep       : {(config.PauseOnShutdownOrSleep ? "on" : "off")}");
        Console.WriteLine($"WatchGameExit    : {(config.WatchGameExit ? "on" : "off")}");
        Console.WriteLine($"LocalGameDetect  : {(config.DetectLocalGamesHeuristically ? "on" : "off")}");
        Console.WriteLine($"GameExitGraceSec : {Math.Clamp(config.GameExitGraceSeconds, 30, 1800)}");
        return 0;
    }

    /// <summary>
    /// 执行只读环境自检，报告雷神目录、版本、官方日志目录、文件数量、是否可探测 Token（不输出明文）及数据路径。
    /// </summary>
    private static int RunDoctor(AppConfig config, DpapiTokenStore tokenStore, FileLogger logger)
    {
        string? leigodDir = LeigodLocator.Locate(config.LeigodDir);
        IReadOnlyList<string> llogsDirs = LeigodLocator.GetCandidateLlogsDirs(leigodDir);
        LlogsHealthSummary health = LlogsScanner.InspectHealth(llogsDirs);
        bool daemonRunning = IsDaemonRunning();
        var sessionGuard = new SessionGuard();

        Console.WriteLine("=== LeigodAutoPause 环境自检 ===");
        Console.WriteLine($"[{(leigodDir is not null ? "OK" : "FAIL")}] 雷神安装目录 : {leigodDir ?? "未找到"}");
        if (leigodDir is not null)
        {
            string? ver = LeigodLocator.GetVersion(leigodDir);
            Console.WriteLine($"[{(ver is not null ? "OK" : "WARN")}] 雷神客户端版本 : {ver ?? "未知"}");
        }

        Console.WriteLine($"[{(health.ExistingDirs.Count > 0 ? "OK" : "WARN")}] 官方日志目录 : {(health.ExistingDirs.Count > 0 ? string.Join(" ; ", health.ExistingDirs) : "未找到")}");
        Console.WriteLine($"[INFO] 日志文件统计 : http={health.HttpLogCount}, socket={health.SocketLogCount}, main={health.MainLogCount}");
        Console.WriteLine($"[{(health.HasDetectableToken ? "OK" : "WARN")}] 日志 Token 探测 : {(health.HasDetectableToken ? $"可提取（来源={health.LatestTokenSource}, 时间={health.LatestTokenTimeUtc?.ToLocalTime():yyyy-MM-dd HH:mm:ss}，已隐藏明文）" : "暂未检测到（无 Token 时将自动降级为智能提醒）")}");
        Console.WriteLine($"[INFO] 守护进程状态 : {(daemonRunning ? "运行中" : "未运行")}");
        Console.WriteLine($"[INFO] Token 加密盘 : {(File.Exists(tokenStore.FilePath) ? "存在" : "尚无")} ({tokenStore.FilePath})");
        Console.WriteLine($"[INFO] 会话状态文件 : {(File.Exists(sessionGuard.FilePath) ? "存在" : "尚无")} ({sessionGuard.FilePath})");
        Console.WriteLine($"[INFO] 日志文件路径 : {logger.LogPath}");
        return 0;
    }

    /// <summary>
    /// 在终端直接输出 <c>app.log</c> 完整路径与最近 N 行内容（限幅 1–200 行，默认 30 行）。
    /// </summary>
    private static int RunLogs(string[] args, FileLogger logger)
    {
        int linesToShow = 30;
        if (args.Length > 0 && int.TryParse(args[0], out int parsed))
        {
            linesToShow = Math.Clamp(parsed, 1, 200);
        }

        Console.WriteLine($"日志文件路径：{logger.LogPath}");
        if (!File.Exists(logger.LogPath))
        {
            Console.WriteLine("当前尚无运行日志。");
            return 0;
        }

        try
        {
            string[] allLines = File.ReadAllLines(logger.LogPath);
            int start = Math.Max(0, allLines.Length - linesToShow);
            Console.WriteLine($"--- 最近 {allLines.Length - start} 行 ---");
            for (int i = start; i < allLines.Length; i++)
            {
                Console.WriteLine(allLines[i]);
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"读取日志失败：{ex.Message}");
            return 1;
        }
    }

    /// <summary>
    /// 弹出一条带系统提示音的测试气泡通知（传入 <c>warn</c> 时演示降级警告样式），并保持临时窗口 6.5 秒供系统完整渲染。
    /// </summary>
    private static int RunTestNotify(string[] args, FileLogger logger)
    {
        bool isWarning = args.Length > 0 && string.Equals(args[0], "warn", StringComparison.OrdinalIgnoreCase);
        using var window = new ShutdownWindow(
            _ => ShutdownReaction.AllowImmediate,
            () => { },
            () => { },
            logger);

        window.Start();
        if (isWarning)
        {
            window.ShowNotification("⚠ 测试警告提醒", "这是一条带系统提示音的降级警告测试通知", isWarning: true);
        }
        else
        {
            window.ShowNotification("雷神已自动暂停（测试）", "这是一条带系统提示音的普通暂停测试通知");
        }

        Console.WriteLine($"已弹出{(isWarning ? "警告" : "普通")}测试通知，等待 6.5 秒以便完整播放提示音与气泡...");
        // 气泡依托隐藏窗口句柄存在，过早销毁会导致系统直接撤下尚未播完的通知。
        Thread.Sleep(6500);
        return 0;
    }

    // 向正在运行的守护隐藏窗口投递停止消息。
    private static int RunStop()
    {
        bool sent = ShutdownWindow.PostStopSignalToRunningInstance();
        Console.WriteLine(sent ? "已向后台守护发送停止信号。" : "未检测到运行中的后台守护进程。");
        return 0;
    }

    /// <summary>
    /// 供 Inno Setup 卸载器调用的清理流程：通知守护退出、移除开机自启并删除本地数据目录（零入侵，无需还原雷神文件）。
    /// </summary>
    private static int RunUninstallCleanup()
    {
        ShutdownWindow.PostStopSignalToRunningInstance();
        // 等待后台守护响应停止消息并释放互斥体与日志句柄后再清理目录。
        Thread.Sleep(600);

        RemoveAutoStart();

        try
        {
            if (Directory.Exists(AppPaths.DataDir))
            {
                Directory.Delete(AppPaths.DataDir, recursive: true);
            }
        }
        catch
        {
            // 卸载时若日志仍被瞬时占用则跳过清理，不阻塞主卸载流程。
        }

        return 0;
    }

    // 从当前用户 Run 启动项中删除本工具的自启键值。
    private static void RemoveAutoStart()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            key?.DeleteValue(AppPaths.AutoStartValueName, throwOnMissingValue: false);
        }
        catch
        {
            // 缺少注册表写入权限或键已删除时不阻断卸载。
        }
    }

    // 通过探测会话级命名互斥体是否存在，判断后台守护是否正在运行。
    private static bool IsDaemonRunning()
    {
        try
        {
            if (Mutex.TryOpenExisting(AppPaths.MutexName, out Mutex? existing))
            {
                existing.Dispose();
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 只读扫描并展示雷神加速状态、本机各游戏平台安装库目录、当前活跃游戏进程及自定义规则统计。
    /// </summary>
    private static int RunGames(AppConfig config)
    {
        string? leigodDir = LeigodLocator.Locate(config.LeigodDir);
        IReadOnlyList<string> llogsDirs = LeigodLocator.GetCandidateLlogsDirs(leigodDir);
        AccelerationStatusSnapshot? accStatus = llogsDirs.Count > 0 ? LlogsScanner.GetLatestAccelerationStatus(llogsDirs) : null;
        GameLibraryCatalog catalog = GameLibraryScanner.Scan(config);
        List<RunningProcessInfo> processes = ProcessSnapshot.EnumerateProcesses(includeFullPath: true);
        HashSet<uint>? visiblePids = config.DetectLocalGamesHeuristically
            ? ProcessSnapshot.GetVisibleWindowProcessIds()
            : null;
        uint? fullscreenD3dPid = config.DetectLocalGamesHeuristically
            ? NativeMethods.TryGetExclusiveFullscreenD3dPid()
            : null;
        List<DetectedGameProcess> activeGames = GameProcessDetector.DetectActiveGames(
            processes,
            catalog,
            config,
            visiblePids,
            fullscreenD3dPid);

        Console.WriteLine("=== 游戏退出监控诊断 ===");
        Console.WriteLine($"监控开关   : {(config.WatchGameExit ? "开启" : "关闭")}（退出宽限 {Math.Clamp(config.GameExitGraceSeconds, 30, 1800)} 秒）");
        Console.WriteLine($"本地识别   : {(config.DetectLocalGamesHeuristically ? "开启（引擎/SDK 目录指纹 + 独占全屏 D3D）" : "关闭")}");
        Console.WriteLine($"加速状态   : {FormatAccelerationStatus(accStatus)}");
        Console.WriteLine($"自定义规则 : 白名单 exe={config.CustomGameProcesses.Count}, 目录={config.CustomGameDirs.Count}, 忽略={config.IgnoredProcesses.Count}");
        Console.WriteLine($"游戏库目录 : 共 {catalog.Directories.Count} 个，已知主进程名 {catalog.KnownMainExeNames.Count} 个");
        foreach (GameLibraryEntry entry in catalog.Directories)
        {
            string label = string.IsNullOrWhiteSpace(entry.DisplayName) ? string.Empty : $" ({entry.DisplayName})";
            Console.WriteLine($"  - [{entry.Platform}] {entry.DirectoryPath}{label}");
        }

        Console.WriteLine($"活跃游戏   : 共 {activeGames.Count} 个");
        foreach (DetectedGameProcess game in activeGames)
        {
            Console.WriteLine($"  * PID={game.ProcessId} {game.ExeName} [{game.MatchSource}] 标签={game.DisplayLabel}");
        }

        return 0;
    }

    /// <summary>
    /// 管理非平台独立游戏白名单（进程名或目录）与误报忽略黑名单，立即保存至 <c>config.json</c>。
    /// </summary>
    private static int RunGameRule(string[] args, AppConfig config)
    {
        if (args.Length == 0 || string.Equals(args[0], "list", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("=== 自定义游戏规则 ===");
            Console.WriteLine($"白名单进程 ({config.CustomGameProcesses.Count}) : {(config.CustomGameProcesses.Count == 0 ? "无" : string.Join(", ", config.CustomGameProcesses))}");
            Console.WriteLine($"白名单目录 ({config.CustomGameDirs.Count}) : {(config.CustomGameDirs.Count == 0 ? "无" : string.Join(" ; ", config.CustomGameDirs))}");
            Console.WriteLine($"忽略黑名单 ({config.IgnoredProcesses.Count}) : {(config.IgnoredProcesses.Count == 0 ? "无" : string.Join(", ", config.IgnoredProcesses))}");
            return 0;
        }

        string action = args[0].ToLowerInvariant();
        if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]))
        {
            Console.WriteLine("用法：leigod-pause game add|remove|ignore|unignore <exe或目录>  或  leigod-pause game list");
            return 1;
        }

        string target = args[1].Trim().Trim('"');
        switch (action)
        {
            case "add":
                if (IsLikelyDirectoryInput(target))
                {
                    string? normDir = GameLibraryScanner.NormalizeDirectoryWithTrailingSlash(target);
                    if (normDir is null)
                    {
                        Console.WriteLine($"错误：无效目录路径：{target}");
                        return 1;
                    }

                    AddUniqueIgnoreCase(config.CustomGameDirs, normDir);
                    config.Save();
                    Console.WriteLine($"已添加游戏目录白名单：{normDir}");
                }
                else
                {
                    string exe = GameProcessDetector.NormalizeExeName(target);
                    AddUniqueIgnoreCase(config.CustomGameProcesses, exe);
                    config.Save();
                    Console.WriteLine($"已添加游戏进程白名单：{exe}");
                }
                return 0;

            case "remove":
                int removed = RemoveIgnoreCase(config.CustomGameProcesses, GameProcessDetector.NormalizeExeName(target))
                    + RemoveIgnoreCase(config.CustomGameDirs, GameLibraryScanner.NormalizeDirectoryWithTrailingSlash(target) ?? target)
                    + RemoveIgnoreCase(config.CustomGameDirs, target);
                if (removed > 0)
                {
                    config.Save();
                    Console.WriteLine($"已从白名单移除 {removed} 项匹配规则。");
                }
                else
                {
                    Console.WriteLine("未在白名单中找到对应项。");
                }
                return 0;

            case "ignore":
                string ignoreExe = GameProcessDetector.NormalizeExeName(target);
                AddUniqueIgnoreCase(config.IgnoredProcesses, ignoreExe);
                config.Save();
                Console.WriteLine($"已添加忽略黑名单：{ignoreExe}");
                return 0;

            case "unignore":
                int unignored = RemoveIgnoreCase(config.IgnoredProcesses, GameProcessDetector.NormalizeExeName(target));
                if (unignored > 0)
                {
                    config.Save();
                    Console.WriteLine($"已取消忽略：{GameProcessDetector.NormalizeExeName(target)}");
                }
                else
                {
                    Console.WriteLine("忽略黑名单中未找到对应项。");
                }
                return 0;

            default:
                Console.WriteLine($"未知 game 子命令：{action}");
                return 1;
        }
    }

    // 判断用户输入参数更像是目录路径还是 exe 文件名。
    private static bool IsLikelyDirectoryInput(string target) =>
        Directory.Exists(target) ||
        (!target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
         (target.Contains('\\') || target.Contains('/')));

    // 向列表按忽略大小写方式追加唯一项。
    private static void AddUniqueIgnoreCase(List<string> list, string value)
    {
        if (!list.Any(existing => string.Equals(existing, value, StringComparison.OrdinalIgnoreCase)))
        {
            list.Add(value);
        }
    }

    // 从列表按忽略大小写方式移除所有匹配项并返回移除数量。
    private static int RemoveIgnoreCase(List<string> list, string value) =>
        list.RemoveAll(existing => string.Equals(existing, value, StringComparison.OrdinalIgnoreCase));

    // 将加速状态快照格式化为简洁中文摘要。
    private static string FormatAccelerationStatus(AccelerationStatusSnapshot? acc)
    {
        if (acc is null)
        {
            return "未知（未在 main 日志中找到记录）";
        }

        if (!acc.IsAccelerating)
        {
            return "未加速";
        }

        string name = string.IsNullOrWhiteSpace(acc.GameName) ? (acc.GameId ?? "未知游戏") : acc.GameName;
        return $"加速中（{name}）";
    }

    // 将会话守卫状态格式化为简洁的中文摘要。
    private static string FormatSessionState(SessionState s)
    {
        if (s.PendingAutoPause)
        {
            return $"待自动补停（原因={s.LastTriggerReason ?? "未知"}）";
        }

        if (s.PendingReminder)
        {
            return $"待开机/唤醒强提醒（原因={s.LastTriggerReason ?? "未知"}）";
        }

        if (s.ActiveSession)
        {
            return "雷神会话活跃中（已落盘防断电）";
        }

        return "空闲（无未决会话）";
    }

    // 在参数数组中查找指定选项名紧随其后的取值，未命中时返回 null。
    private static string? GetOptionValue(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }
        return null;
    }

    // 解析常见的布尔开关字符串（on/true/1/yes 与 off/false/0/no）。
    private static bool TryParseBool(string? raw, out bool value)
    {
        value = false;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "on" or "true" or "1" or "yes":
                value = true;
                return true;
            case "off" or "false" or "0" or "no":
                value = false;
                return true;
            default:
                return false;
        }
    }

    // 输出未知命令提示并附带完整用法说明。
    private static int UnknownCommand(string cmd)
    {
        Console.WriteLine($"未知命令：{cmd}");
        PrintHelp();
        return 1;
    }
}
