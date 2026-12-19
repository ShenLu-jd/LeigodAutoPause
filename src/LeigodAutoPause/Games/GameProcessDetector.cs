using LeigodAutoPause.Config;
using LeigodAutoPause.Win32;

namespace LeigodAutoPause.Games;

/// <summary>
/// 识别到的一个正在运行的游戏进程。
/// </summary>
/// <param name="ProcessId">Windows 进程 PID。</param>
/// <param name="ExeName">进程可执行文件名。</param>
/// <param name="FullPath">完整可执行文件路径；通过清单进程名命中但受权限保护无法读路径时可能为 null。</param>
/// <param name="MatchSource">命中来源标识（<c>custom-exe</c>、<c>library:{Platform}</c> 或 <c>manifest-exe</c>）。</param>
/// <param name="DisplayLabel">适合用于日志与气泡通知的游戏名称标签。</param>
internal sealed record DetectedGameProcess(
    uint ProcessId,
    string ExeName,
    string? FullPath,
    string MatchSource,
    string DisplayLabel);

/// <summary>
/// 基于多平台游戏库目录、平台清单已知主进程名、内置启动器/反作弊黑名单及用户自定义规则的活跃游戏识别器。
/// </summary>
internal static class GameProcessDetector
{
    // 内置精确排除的进程名集合：涵盖各平台客户端、反作弊服务、崩溃上报、雷神自身与常见系统外壳。
    private static readonly HashSet<string> BuiltInIgnoredExeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // 游戏平台客户端与覆盖层
        "steam.exe",
        "steamwebhelper.exe",
        "steamservice.exe",
        "gameoverlayui.exe",
        "epicgameslauncher.exe",
        "epicwebhelper.exe",
        "eosoverlayrenderer-win64-shipping.exe",
        "eosoverlayrenderer-win32-shipping.exe",
        "upc.exe",
        "ubisoftconnect.exe",
        "uplaywebcore.exe",
        "launcher.exe",
        "launcherpatcher.exe",
        "socialclubhelper.exe",
        "rockstarservice.exe",
        "eadesktop.exe",
        "eabackgroundservice.exe",
        "eacefsubprocess.exe",
        "origin.exe",
        "battle.net.exe",
        "agent.exe",
        "wegame.exe",
        "tgp_daemon.exe",
        "rail.exe",
        // 常见 Steam 常驻工具软件（非游戏本体，避免常驻后台导致永远无法触发退出暂停）
        "wallpaper32.exe",
        "wallpaper64.exe",
        "webwallpaper32.exe",
        "webwallpaper64.exe",
        "ui32.exe",
        "vrserver.exe",
        "vrmonitor.exe",
        "vrcompositor.exe",
        "vrdashboard.exe",
        "losslessscaling.exe",
        "soundpad.exe",
        "translucenttb.exe",
        "dsx.exe",
        // 雷神自身与本工具
        "leigod.exe",
        "leigod_launcher.exe",
        "leigod-pause.exe",
        // 常见反作弊与驱动守护
        "easyanticheat.exe",
        "easyanticheat_eos.exe",
        "easyanticheat_launcher.exe",
        "beservice.exe",
        "bedaisy.exe",
        "vgc.exe",
        "vgtray.exe",
        "sguard64.exe",
        "sguardsvc64.exe",
        // 崩溃上报、安装器、升级器与系统命令外壳
        "crashreportclient.exe",
        "crashhandler.exe",
        "crashhandler64.exe",
        "vc_redist.x64.exe",
        "vc_redist.x86.exe",
        "dxsetup.exe",
        "unins000.exe",
        "uninstall.exe",
        "setup.exe",
        "updater.exe",
        "cmd.exe",
        "conhost.exe",
        "powershell.exe",
        "pwsh.exe",
        "explorer.exe"
    };

    // 内置排除的进程名子串（匹配变体崩溃上报、内嵌浏览器、运行库与安装脚本）。
    private static readonly string[] BuiltInIgnoredSubstrings =
    [
        "crashreport",
        "crashhandler",
        "bugsplat",
        "webhelper",
        "vcredist",
        "dxsetup",
        "anticheat",
        "battleye",
        "eosoverlayrenderer",
        "redist",
        "unins"
    ];

    // 内置排除的库内非游戏子文件夹（如 Steam 常驻桌面壁纸或工具软件目录）。
    private static readonly string[] BuiltInIgnoredSubFolders =
    [
        @"\wallpaper_engine\",
        @"\steamworks shared\",
        @"\steam controller configs\",
        @"\proton "
    ];

    /// <summary>
    /// 从当前进程快照中筛选出正在运行的游戏进程列表。
    /// 优先级：用户忽略黑名单 &gt; 用户自定义白名单 &gt; 内置黑名单 &gt; 游戏库目录路径匹配 &gt; 清单已知主进程名匹配。
    /// </summary>
    public static List<DetectedGameProcess> DetectActiveGames(
        IReadOnlyList<RunningProcessInfo> processes,
        GameLibraryCatalog catalog,
        AppConfig config)
    {
        HashSet<string> userIgnored = BuildNormalizedExeSet(config.IgnoredProcesses);
        HashSet<string> userCustom = BuildNormalizedExeSet(config.CustomGameProcesses);
        List<DetectedGameProcess> matched = new();

        foreach (RunningProcessInfo proc in processes)
        {
            string exe = proc.ExeName;
            if (string.IsNullOrWhiteSpace(exe))
            {
                continue;
            }

            // 1. 用户显式忽略的进程拥有最高优先级，绝不计入游戏。
            if (userIgnored.Contains(exe))
            {
                continue;
            }

            // 2. 用户自定义白名单可直接识别非平台独立游戏，绕过内置黑名单限制。
            if (userCustom.Contains(exe))
            {
                string label = Path.GetFileNameWithoutExtension(exe);
                matched.Add(new DetectedGameProcess(proc.ProcessId, exe, proc.FullPath, "custom-exe", label));
                continue;
            }

            // 3. 过滤内置启动器、反作弊、崩溃上报与安装器等非游戏本体进程。
            if (IsBuiltInIgnored(exe))
            {
                continue;
            }

            // 4. 若可读到完整镜像路径，优先判断其是否位于任一游戏库目录或自定义游戏目录内，并排除 Steam 常驻工具子目录。
            if (!string.IsNullOrWhiteSpace(proc.FullPath))
            {
                GameLibraryEntry? hitEntry = FindMatchingLibraryEntry(proc.FullPath, catalog.Directories);
                if (hitEntry is not null && !IsBuiltInIgnoredSubFolder(hitEntry, proc.FullPath))
                {
                    string label = DeriveDisplayLabel(hitEntry, proc.FullPath, exe);
                    matched.Add(new DetectedGameProcess(proc.ProcessId, exe, proc.FullPath, $"library:{hitEntry.Platform}", label));
                    continue;
                }
            }

            // 5. 若反作弊导致无法读取进程完整路径，回退使用清单提取的已知主进程名精确匹配（如 GTA5_Enhanced.exe）。
            if (catalog.KnownMainExeNames.Contains(exe))
            {
                string label = Path.GetFileNameWithoutExtension(exe);
                matched.Add(new DetectedGameProcess(proc.ProcessId, exe, proc.FullPath, "manifest-exe", label));
            }
        }

        return matched;
    }

    /// <summary>
    /// 规范化用户输入的进程名（去空白、去目录前缀并自动补齐 <c>.exe</c> 后缀）。
    /// 示例："  cs2  " -> "cs2.exe"，"D:\\Games\\Foo.EXE" -> "Foo.EXE"。
    /// </summary>
    public static string NormalizeExeName(string raw)
    {
        string trimmed = raw.Trim().Trim('"');
        string name = Path.GetFileName(trimmed);
        if (string.IsNullOrWhiteSpace(name))
        {
            name = trimmed;
        }

        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? name
            : name + ".exe";
    }

    // 检查路径是否位于内置忽略的非游戏子目录中（用户自定义目录不适用此过滤）。
    private static bool IsBuiltInIgnoredSubFolder(GameLibraryEntry entry, string fullPath)
    {
        if (string.Equals(entry.Platform, "Custom", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (string folder in BuiltInIgnoredSubFolders)
        {
            if (fullPath.Contains(folder, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    // 检查进程名是否命中内置精确黑名单或子串规则。
    private static bool IsBuiltInIgnored(string exeName)
    {
        if (BuiltInIgnoredExeNames.Contains(exeName))
        {
            return true;
        }

        foreach (string sub in BuiltInIgnoredSubstrings)
        {
            if (exeName.Contains(sub, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    // 判断进程完整路径是否位于已扫描的任一游戏库目录下（目录项均已规范化以反斜杠结尾）。
    private static GameLibraryEntry? FindMatchingLibraryEntry(string fullPath, IReadOnlyList<GameLibraryEntry> entries)
    {
        foreach (GameLibraryEntry entry in entries)
        {
            if (fullPath.StartsWith(entry.DirectoryPath, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }

        return null;
    }

    // 推导适合通知与状态展示的游戏名：优先用平台清单显示名，其次取库根目录下的首层游戏文件夹名，最后回退 exe 名。
    private static string DeriveDisplayLabel(GameLibraryEntry entry, string fullPath, string exeName)
    {
        if (!string.IsNullOrWhiteSpace(entry.DisplayName))
        {
            return entry.DisplayName;
        }

        if (fullPath.Length > entry.DirectoryPath.Length)
        {
            string relative = fullPath[entry.DirectoryPath.Length..];
            int sep = relative.IndexOfAny(['\\', '/']);
            if (sep > 0)
            {
                string firstFolder = relative[..sep];
                if (!string.IsNullOrWhiteSpace(firstFolder))
                {
                    return firstFolder;
                }
            }
        }

        return Path.GetFileNameWithoutExtension(exeName);
    }

    // 将配置字符串集合规范化为忽略大小写的 exe 文件名集合。
    private static HashSet<string> BuildNormalizedExeSet(IEnumerable<string> items)
    {
        HashSet<string> set = new(StringComparer.OrdinalIgnoreCase);
        foreach (string item in items)
        {
            if (!string.IsNullOrWhiteSpace(item))
            {
                set.Add(NormalizeExeName(item));
            }
        }
        return set;
    }
}
