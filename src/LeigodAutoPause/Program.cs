using LeigodAutoPause.Api;
using LeigodAutoPause.Asar;
using LeigodAutoPause.Config;
using LeigodAutoPause.Daemon;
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
            using var daemon = new DaemonHost(config, tokenStore, logger);
            return daemon.Run();
        }

        ConsoleHelper.AttachParentIfNeeded();

        if (args.Length == 0 || IsHelpArg(args[0]))
        {
            PrintHelp();
            return 0;
        }

        string cmd = args[0].ToLowerInvariant();
        string[] rest = args.Length > 1 ? args[1..] : [];

        return cmd switch
        {
            "status" => RunStatusAsync(config, tokenStore, logger).GetAwaiter().GetResult(),
            "pause" => RunPauseAsync(tokenStore, logger).GetAwaiter().GetResult(),
            "patch" => RunPatch(rest, config, logger),
            "restore" => RunRestore(rest, config, logger),
            "config" => RunConfig(rest, config),
            "doctor" => RunDoctor(config, tokenStore, logger),
            "stop" => RunStop(),
            "uninstall-cleanup" => RunUninstallCleanup(config, logger),
            _ => UnknownCommand(cmd)
        };
    }

    // 识别常见帮助参数别名。
    private static bool IsHelpArg(string arg) =>
        arg is "-h" or "--help" or "/?" or "help";

    // 打印命令行用法与子命令说明。
    private static void PrintHelp()
    {
        Console.WriteLine("LeigodAutoPause v1.0.0 — 雷神加速器退出与关机自动暂停工具");
        Console.WriteLine();
        Console.WriteLine("用法:");
        Console.WriteLine("  leigod-pause --daemon              启动后台隐形守护进程");
        Console.WriteLine("  leigod-pause status                查看守护、雷神补丁与 Token 状态");
        Console.WriteLine("  leigod-pause pause                 立即调用云端接口执行暂停");
        Console.WriteLine("  leigod-pause patch [--dir 路径] [--force]   检查并注入 app.asar 轻补丁");
        Console.WriteLine("  leigod-pause restore [--dir 路径]  将 app.asar 还原为官方原版");
        Console.WriteLine("  leigod-pause config [--notify on|off] [--auto-heal on|off] [--leigod-dir 路径] [--show]");
        Console.WriteLine("  leigod-pause doctor                自检安装目录、权限、补丁与日志");
        Console.WriteLine("  leigod-pause stop                  停止正在运行的后台守护");
        Console.WriteLine("  leigod-pause uninstall-cleanup     卸载时停守护、还原原版并清理数据");
    }

    /// <summary>
    /// 汇总本机守护进程、雷神客户端、补丁与 DPAPI Token 状态；若已有缓存 Token 则顺带做一次只读云端状态查询。
    /// </summary>
    private static async Task<int> RunStatusAsync(AppConfig config, DpapiTokenStore tokenStore, FileLogger logger)
    {
        // 第一阶段：收集本机运行态、目录版本、补丁与加密凭据信息。
        string? leigodDir = LeigodLocator.Locate(config.LeigodDir);
        string? version = leigodDir is null ? null : LeigodLocator.GetVersion(leigodDir);
        bool daemonRunning = IsDaemonRunning();
        bool leigodRunning = ProcessSnapshot.IsProcessRunning("leigod.exe");

        var healer = new AsarAutoHealer(logger);
        PatchCheckStatus patchStatus = healer.CheckStatus(leigodDir, out string? patchErr);
        CachedTokenRecord? tokenRecord = tokenStore.Load();

        Console.WriteLine("=== LeigodAutoPause 状态 ===");
        Console.WriteLine($"守护进程   : {(daemonRunning ? "运行中" : "未运行")}");
        Console.WriteLine($"雷神进程   : {(leigodRunning ? "运行中" : "未运行")}");
        Console.WriteLine($"雷神目录   : {leigodDir ?? "未找到"}{(version is null ? "" : $" (v{version})")}");
        Console.WriteLine($"补丁状态   : {FormatPatchStatus(patchStatus, patchErr)}");
        Console.WriteLine($"暂停通知   : {(config.NotifyOnPause ? "开启" : "关闭")}");
        Console.WriteLine($"自动重打   : {(config.AutoHealPatch ? "开启" : "关闭")}");
        Console.WriteLine($"Token 缓存 : {(tokenRecord is null ? "暂无（启动打补丁后的雷神即自动同步）" : $"已加密保存（来源={tokenRecord.Source}, 更新={DateTimeOffset.FromUnixTimeSeconds(tokenRecord.UpdatedAtUnixSeconds).ToLocalTime():yyyy-MM-dd HH:mm:ss}）")}");

        // 第二阶段：存在本地 Token 时补充查询云端状态，仅用于展示，提示假暂停风险。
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
    /// 使用本地 DPAPI 缓存 Token 立即调用一次云端暂停接口（幂等，400803 视为成功）。
    /// </summary>
    private static async Task<int> RunPauseAsync(DpapiTokenStore tokenStore, FileLogger logger)
    {
        CachedTokenRecord? tokenRecord = tokenStore.Load();
        if (tokenRecord is null || string.IsNullOrWhiteSpace(tokenRecord.Token))
        {
            Console.WriteLine("错误：本地尚无 DPAPI 加密 Token，请先运行已打补丁的雷神客户端自动同步。");
            return 1;
        }

        using var api = new LeigodApiClient();
        PauseResult result = await api.PauseAsync(tokenRecord.Token, TimeSpan.FromSeconds(6)).ConfigureAwait(false);
        logger.Info($"[CLI pause] 结果：{result.Outcome} (code={result.Code}, msg={result.Message})");
        Console.WriteLine($"暂停结果：{result.Outcome} — {result.Message} (code={result.Code})");
        return result.Outcome is PauseOutcome.PausedNow or PauseOutcome.AlreadyPaused ? 0 : 1;
    }

    /// <summary>
    /// 检查并注入 <c>app.asar</c> 轻补丁；若雷神运行中被安全推迟，仍返回 0 以便安装脚本顺利完成。
    /// </summary>
    private static int RunPatch(string[] args, AppConfig config, FileLogger logger)
    {
        string? dirArg = GetOptionValue(args, "--dir");
        bool force = args.Any(a => string.Equals(a, "--force", StringComparison.OrdinalIgnoreCase));
        string? leigodDir = LeigodLocator.Locate(dirArg ?? config.LeigodDir);
        if (leigodDir is null)
        {
            Console.WriteLine("错误：未找到雷神加速器安装目录，请使用 --dir 指定。");
            return 1;
        }

        var healer = new AsarAutoHealer(logger);
        HealResult res = healer.EnsurePatched(leigodDir, AppPaths.PipeName, force: force);
        Console.WriteLine(res.Message);
        return res.Success || res.DeferredUntilExit ? 0 : 1;
    }

    /// <summary>
    /// 将指定或自动探测到的雷神 <c>app.asar</c> 还原为官方原版。
    /// </summary>
    private static int RunRestore(string[] args, AppConfig config, FileLogger logger)
    {
        string? dirArg = GetOptionValue(args, "--dir");
        string? leigodDir = LeigodLocator.Locate(dirArg ?? config.LeigodDir);
        if (leigodDir is null)
        {
            Console.WriteLine("错误：未找到雷神加速器安装目录，请使用 --dir 指定。");
            return 1;
        }

        var healer = new AsarAutoHealer(logger);
        HealResult res = healer.Restore(leigodDir);
        Console.WriteLine(res.Message);
        return res.Success ? 0 : 1;
    }

    /// <summary>
    /// 读取并按命令行开关更新 <c>config.json</c>，最后统一打印当前生效配置。
    /// </summary>
    private static int RunConfig(string[] args, AppConfig config)
    {
        bool changed = false;

        string? notifyVal = GetOptionValue(args, "--notify");
        if (TryParseBool(notifyVal, out bool notify))
        {
            config.NotifyOnPause = notify;
            changed = true;
        }

        string? healVal = GetOptionValue(args, "--auto-heal");
        if (TryParseBool(healVal, out bool autoHeal))
        {
            config.AutoHealPatch = autoHeal;
            changed = true;
        }

        string? exitPauseVal = GetOptionValue(args, "--pause-on-exit");
        if (TryParseBool(exitPauseVal, out bool pauseExit))
        {
            config.PauseOnLeigodExit = pauseExit;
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

        Console.WriteLine($"配置文件   : {AppPaths.ConfigFile}");
        Console.WriteLine($"LeigodDir  : {config.LeigodDir ?? "(自动探测)"}");
        Console.WriteLine($"Notify     : {(config.NotifyOnPause ? "on" : "off")}");
        Console.WriteLine($"AutoHeal   : {(config.AutoHealPatch ? "on" : "off")}");
        Console.WriteLine($"PauseExit  : {(config.PauseOnLeigodExit ? "on" : "off")}");
        Console.WriteLine($"PauseSleep : {(config.PauseOnShutdownOrSleep ? "on" : "off")}");
        return 0;
    }

    /// <summary>
    /// 执行只读环境自检，报告雷神目录、版本、写入权限、补丁状态、管道名与数据路径。
    /// </summary>
    private static int RunDoctor(AppConfig config, DpapiTokenStore tokenStore, FileLogger logger)
    {
        string? leigodDir = LeigodLocator.Locate(config.LeigodDir);
        var healer = new AsarAutoHealer(logger);
        PatchCheckStatus patchStatus = healer.CheckStatus(leigodDir, out string? patchErr);
        bool writable = leigodDir is not null && healer.CanWriteResources(leigodDir);
        bool hasBackup = leigodDir is not null && File.Exists(LeigodLocator.GetBackupAsarPath(leigodDir));
        bool daemonRunning = IsDaemonRunning();

        Console.WriteLine("=== LeigodAutoPause 环境自检 ===");
        Console.WriteLine($"[{(leigodDir is not null ? "OK" : "FAIL")}] 雷神安装目录 : {leigodDir ?? "未找到"}");
        if (leigodDir is not null)
        {
            Console.WriteLine($"[{(LeigodLocator.GetVersion(leigodDir) is not null ? "OK" : "WARN")}] 雷神客户端版本 : {LeigodLocator.GetVersion(leigodDir) ?? "未知"}");
            Console.WriteLine($"[{(writable ? "OK" : "WARN")}] resources 写权限 : {(writable ? "可写（更新后可静默重打）" : "只读（需安装器授权或管理员权限）")}");
            Console.WriteLine($"[{(patchStatus == PatchCheckStatus.Patched ? "OK" : "INFO")}] app.asar 补丁 : {FormatPatchStatus(patchStatus, patchErr)}");
            Console.WriteLine($"[INFO] 原版备份文件 : {(hasBackup ? "已存在" : "无")}");
        }

        Console.WriteLine($"[INFO] 守护进程状态 : {(daemonRunning ? "运行中" : "未运行")}");
        Console.WriteLine($"[INFO] Named Pipe   : \\\\.\\pipe\\{AppPaths.PipeName}");
        Console.WriteLine($"[INFO] Token 加密盘 : {(File.Exists(tokenStore.FilePath) ? "存在" : "尚无")} ({tokenStore.FilePath})");
        Console.WriteLine($"[INFO] 日志文件路径 : {logger.LogPath}");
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
    /// 供 Inno Setup 卸载器调用的清理流程：通知守护退出、移除开机自启、还原原版 <c>app.asar</c> 并删除本地数据目录。
    /// </summary>
    private static int RunUninstallCleanup(AppConfig config, FileLogger logger)
    {
        ShutdownWindow.PostStopSignalToRunningInstance();
        // 等待后台守护响应停止消息并释放互斥体与日志句柄后再清理目录。
        Thread.Sleep(600);

        RemoveAutoStart();

        string? leigodDir = LeigodLocator.Locate(config.LeigodDir);
        if (leigodDir is not null)
        {
            var healer = new AsarAutoHealer(logger);
            HealResult res = healer.Restore(leigodDir);
            Console.WriteLine(res.Message);
        }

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

    // 将补丁状态枚举格式化为适合终端阅读的中文文案。
    private static string FormatPatchStatus(PatchCheckStatus status, string? error) => status switch
    {
        PatchCheckStatus.Patched => "已注入轻补丁",
        PatchCheckStatus.Unpatched => "官方原版（未打补丁）",
        PatchCheckStatus.NotFound => $"未找到 ({error})",
        _ => $"检测失败 ({error})"
    };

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
