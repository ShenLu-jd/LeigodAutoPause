using LeigodAutoPause.Config;
using LeigodAutoPause.Win32;

namespace LeigodAutoPause.Games;

/// <summary>
/// 识别到的一个正在运行的游戏进程。
/// </summary>
/// <param name="ProcessId">Windows 进程 PID。</param>
/// <param name="ExeName">进程可执行文件名。</param>
/// <param name="FullPath">完整可执行文件路径；通过清单进程名命中但受权限保护无法读路径时可能为 null。</param>
/// <param name="MatchSource">命中来源标识（<c>custom-exe</c>、<c>library:{Platform}</c>、<c>manifest-exe</c>、<c>local-fullscreen:D3D</c> 或 <c>local-engine:{Tag}</c>）。</param>
/// <param name="DisplayLabel">适合用于日志与气泡通知的游戏名称标签。</param>
internal sealed record DetectedGameProcess(
    uint ProcessId,
    string ExeName,
    string? FullPath,
    string MatchSource,
    string DisplayLabel);

/// <summary>
/// 基于多平台游戏库目录、平台清单已知主进程名、内置启动器/反作弊黑名单、
/// 本地游戏引擎/SDK 目录指纹、独占全屏 D3D 状态及用户自定义规则的活跃游戏识别器。
/// </summary>
internal static class GameProcessDetector
{
    // 目录引擎指纹缓存容量上限，防止长期运行后字典无限增长。
    private const int MaxEngineCacheEntries = 512;

    // 保护目录引擎指纹内存缓存的并发锁。
    private static readonly object EngineCacheGate = new();
    // 键为规范化目录路径，值为命中的引擎标识（如 "local-engine:Unity"），未命中时缓存为 null。
    private static readonly Dictionary<string, string?> DirEngineCache = new(StringComparer.OrdinalIgnoreCase);

    // 内置精确排除的进程名集合：涵盖各平台客户端、二级启动器、反作弊服务、常驻工具、崩溃上报与系统外壳。
    private static readonly HashSet<string> BuiltInIgnoredExeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // 主流游戏平台客户端与覆盖层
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
        // 二级弹窗启动器与更多平台客户端（CDPR REDlauncher、Paradox、2K 遗留、Riot、米哈游、Wargaming、Gaijin、GOG、Amazon、itch、Xbox）
        "redlauncher.exe",
        "redprelauncher.exe",
        "dowser.exe",
        "paradox launcher.exe",
        "bootstrapper-v2.exe",
        "t2gplauncher.exe",
        "riotclientservices.exe",
        "riotclientux.exe",
        "riotclientuxrender.exe",
        "riotclientcrashhandler.exe",
        "hyp.exe",
        "zfgamebrowser.exe",
        "wgc.exe",
        "wgc_renderer.exe",
        "gjagent.exe",
        "gogclient.exe",
        "galaxyclient.exe",
        "galaxyclient helper.exe",
        "galaxycommunication.exe",
        "amazongames.exe",
        "amazongamesui.exe",
        "itch.exe",
        "xboxpcapp.exe",
        "gamingservices.exe",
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
        // 常见 Windows 核心与系统后台常驻进程（提前跳过以大幅减少 OpenProcess 与路径字符串分配）
        "system",
        "registry",
        "memory compression",
        "idle",
        "smss.exe",
        "csrss.exe",
        "wininit.exe",
        "services.exe",
        "lsass.exe",
        "winlogon.exe",
        "svchost.exe",
        "dwm.exe",
        "fontdrvhost.exe",
        "sihost.exe",
        "ctfmon.exe",
        "taskhostw.exe",
        "runtimebroker.exe",
        "dllhost.exe",
        "wmiprvse.exe",
        "spoolsv.exe",
        "searchindexer.exe",
        "msmpeng.exe",
        "audiodg.exe",
        "securityhealthservice.exe",
        "smartscreen.exe",
        "backgroundtaskhost.exe",
        "comppkgsrv.exe",
        "widgetservice.exe",
        "widgets.exe",
        "phoneexperiencehost.exe",
        "lockapp.exe",
        "msedgewebview2.exe",
        "dashost.exe",
        "nissrv.exe",
        "wudfhost.exe",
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

    // 仅用于“本地启发式识别”阶段排除的常见桌面软件（不影响用户显式白名单）。
    private static readonly HashSet<string> NonGameDesktopApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome.exe",
        "msedge.exe",
        "firefox.exe",
        "opera.exe",
        "brave.exe",
        "wechat.exe",
        "weixin.exe",
        "qq.exe",
        "tim.exe",
        "dingtalk.exe",
        "feishu.exe",
        "discord.exe",
        "slack.exe",
        "telegram.exe",
        "rider64.exe",
        "devenv.exe",
        "code.exe",
        "antigravity.exe",
        "cursor.exe",
        "idea64.exe",
        "unity.exe",
        "unityhub.exe",
        "unrealeditor.exe",
        "ue4editor.exe",
        "blender.exe",
        "obs64.exe",
        "obs32.exe",
        "vlc.exe",
        "potplayermini64.exe",
        "cloudmusic.exe",
        "qqmusic.exe",
        "spotify.exe",
        "wps.exe",
        "winword.exe",
        "excel.exe",
        "powerpnt.exe",
        "onenote.exe",
        "ms-teams.exe",
        "teams.exe",
        "notepad.exe",
        "notepad++.exe",
        "windowsterminal.exe",
        "wt.exe",
        "taskmgr.exe",
        "snippingtool.exe",
        "applicationframehost.exe",
        "shellexperiencehost.exe",
        "searchhost.exe",
        "startmenuexperiencehost.exe",
        "textinputhost.exe",
        "nvidia overlay.exe",
        "nvcontainer.exe",
        "radeonsoftware.exe"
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

    // 内置排除的库内非游戏子文件夹（如 Steam 常驻桌面壁纸或运行库目录）。
    private static readonly string[] BuiltInIgnoredSubFolders =
    [
        @"\wallpaper_engine\",
        @"\steamworks shared\",
        @"\steam controller configs\",
        @"\proton "
    ];

    // 高置信度本地游戏引擎/SDK 动态库文件名（存在任意一项即高度确认为游戏安装目录）。
    private static readonly string[] HighSignalGameSdkDlls =
    [
        "steam_api64.dll",
        "steam_api.dll",
        "EOSSDK-Win64-Shipping.dll",
        "EOSSDK-Win32-Shipping.dll",
        "nvngx_dlss.dll",
        "ffx_fsr2_api_x64.dll",
        "amd_ags_x64.dll",
        "bink2w64.dll",
        "binkw32.dll",
        "fmodstudio.dll",
        "fmod64.dll",
        "CrySystem.dll",
        "libScePad.dll",
        "GFSDK_Aftermath_Lib.x64.dll",
        "oo2core_9_win64.dll",
        "oo2core_8_win64.dll"
    ];

    // 启发式本地识别时跳过的系统、开发工具与常用办公目录前缀（避免扫描或误判非游戏软件）。
    private static readonly string[] NonGameSystemPathPrefixes = BuildNonGameSystemPathPrefixes();

    // 零分配备用查找视图：直接基于 ReadOnlySpan<char> 查询 BuiltInIgnoredExeNames，避免为每个进程创建 string。
    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> BuiltInIgnoredLookup =
        BuiltInIgnoredExeNames.GetAlternateLookup<ReadOnlySpan<char>>();

    /// <summary>
    /// 在调用 <c>OpenProcess</c> 查询完整镜像路径之前，零分配地判断给定进程名是否应直接跳过。
    /// 规则优先级与 <see cref="DetectActiveGames"/> 完全一致：用户忽略黑名单 &gt; 用户自定义白名单 &gt; 内置黑名单与子串规则。
    /// </summary>
    public static bool ShouldSkipProcessName(
        ReadOnlySpan<char> exeNameSpan,
        HashSet<string>? userIgnored,
        HashSet<string>? userCustom)
    {
        if (exeNameSpan.IsEmpty)
        {
            return true;
        }

        if (userIgnored is not null && userIgnored.Count > 0 &&
            userIgnored.GetAlternateLookup<ReadOnlySpan<char>>().Contains(exeNameSpan))
        {
            return true;
        }

        if (userCustom is not null && userCustom.Count > 0 &&
            userCustom.GetAlternateLookup<ReadOnlySpan<char>>().Contains(exeNameSpan))
        {
            return false;
        }

        if (BuiltInIgnoredLookup.Contains(exeNameSpan))
        {
            return true;
        }

        foreach (string sub in BuiltInIgnoredSubstrings)
        {
            if (exeNameSpan.Contains(sub.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 从当前进程快照中筛选出正在运行的游戏进程列表。
    /// 优先级：用户忽略黑名单 &gt; 用户自定义白名单 &gt; 内置黑名单 &gt; 游戏库目录路径匹配 &gt; 清单已知主进程名匹配
    /// &gt; 独占全屏 D3D 检测（本地零配置） &gt; 可见窗口引擎/SDK 目录指纹（本地零配置）。
    /// 可传入预构建的 <paramref name="prebuiltUserIgnored"/> 与 <paramref name="prebuiltUserCustom"/> 以避免每轮重复分配 HashSet，
    /// 也可传入 <paramref name="outputBuffer"/> 以原地复用输出列表减少 Gen0 分配。
    /// </summary>
    public static List<DetectedGameProcess> DetectActiveGames(
        IReadOnlyList<RunningProcessInfo> processes,
        GameLibraryCatalog catalog,
        AppConfig config,
        IReadOnlySet<uint>? visibleWindowPids = null,
        uint? exclusiveFullscreenD3dPid = null,
        IReadOnlySet<string>? prebuiltUserIgnored = null,
        IReadOnlySet<string>? prebuiltUserCustom = null,
        List<DetectedGameProcess>? outputBuffer = null)
    {
        IReadOnlySet<string> userIgnored = prebuiltUserIgnored ?? BuildNormalizedExeSet(config.IgnoredProcesses);
        IReadOnlySet<string> userCustom = prebuiltUserCustom ?? BuildNormalizedExeSet(config.CustomGameProcesses);
        List<DetectedGameProcess> matched;
        if (outputBuffer is not null)
        {
            outputBuffer.Clear();
            matched = outputBuffer;
        }
        else
        {
            matched = new List<DetectedGameProcess>();
        }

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

            // 3. 过滤内置启动器、二级弹窗壳、反作弊、崩溃上报与安装器等非游戏本体进程。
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
                continue;
            }

            // 以下为非平台本地单机游戏的零配置启发式识别（仅在开关开启且不属于系统/桌面办公软件时执行）。
            if (!config.DetectLocalGamesHeuristically || IsNonGameDesktopAppOrPath(exe, proc.FullPath))
            {
                continue;
            }

            // 6. 独占全屏 Direct3D 前台进程识别：可捕获任意全屏 3D 本地单机游戏。
            if (exclusiveFullscreenD3dPid.HasValue && proc.ProcessId == exclusiveFullscreenD3dPid.Value)
            {
                string label = DeriveLocalGameLabel(proc.FullPath, exe);
                matched.Add(new DetectedGameProcess(proc.ProcessId, exe, proc.FullPath, "local-fullscreen:D3D", label));
                continue;
            }

            // 7. 可见窗口进程的引擎/游戏 SDK 目录指纹识别（要求有可见窗口以排除后台常驻服务）。
            if (visibleWindowPids is not null &&
                visibleWindowPids.Contains(proc.ProcessId) &&
                !string.IsNullOrWhiteSpace(proc.FullPath))
            {
                string? engineTag = ProbeLocalGameEngineTag(exe, proc.FullPath);
                if (engineTag is not null)
                {
                    string label = DeriveLocalGameLabel(proc.FullPath, exe);
                    matched.Add(new DetectedGameProcess(proc.ProcessId, exe, proc.FullPath, engineTag, label));
                }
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

    /// <summary>
    /// 探测本地可执行文件是否具有强游戏引擎或游戏 SDK 目录特征（带上限 512 项的内存缓存）。
    /// </summary>
    internal static string? ProbeLocalGameEngineTag(string exeName, string fullPath)
    {
        if (exeName.EndsWith("-Win64-Shipping.exe", StringComparison.OrdinalIgnoreCase) ||
            exeName.EndsWith("-Win32-Shipping.exe", StringComparison.OrdinalIgnoreCase))
        {
            return "local-engine:Unreal";
        }

        string? dir = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(dir))
        {
            return null;
        }

        lock (EngineCacheGate)
        {
            if (DirEngineCache.TryGetValue(dir, out string? cached))
            {
                return cached;
            }
        }

        string? detected = InspectDirectoryForGameEngine(dir);

        lock (EngineCacheGate)
        {
            if (DirEngineCache.Count >= MaxEngineCacheEntries)
            {
                DirEngineCache.Clear();
            }
            DirEngineCache[dir] = detected;
        }

        return detected;
    }

    // 检查进程所在目录（及上一层父目录）是否包含 Unity 引擎或高置信度游戏 SDK 动态库。
    private static string? InspectDirectoryForGameEngine(string exeDir)
    {
        try
        {
            if (File.Exists(Path.Combine(exeDir, "UnityPlayer.dll")) ||
                File.Exists(Path.Combine(exeDir, "GameAssembly.dll")))
            {
                return "local-engine:Unity";
            }

            if (ContainsAnyFile(exeDir, HighSignalGameSdkDlls))
            {
                return "local-engine:GameSDK";
            }

            string? parentDir = Path.GetDirectoryName(exeDir.TrimEnd('\\', '/'));
            if (!string.IsNullOrWhiteSpace(parentDir) && !IsDriveRoot(parentDir))
            {
                if (ContainsAnyFile(parentDir, HighSignalGameSdkDlls))
                {
                    return "local-engine:GameSDK";
                }
            }
        }
        catch
        {
            // 单目录读取权限不足时静默跳过。
        }

        return null;
    }

    // 检查目录内是否存在数组中的任意一个文件名。
    private static bool ContainsAnyFile(string dir, string[] fileNames)
    {
        foreach (string fileName in fileNames)
        {
            if (File.Exists(Path.Combine(dir, fileName)))
            {
                return true;
            }
        }
        return false;
    }

    // 判断是否为磁盘根目录（如 "D:\"），避免把游戏特征扫描扩大到整块磁盘根目录。
    private static bool IsDriveRoot(string path)
    {
        string trimmed = path.TrimEnd('\\', '/');
        return trimmed.Length <= 2;
    }

    // 判断是否属于常见非游戏桌面软件或系统/开发工具安装路径。
    private static bool IsNonGameDesktopAppOrPath(string exeName, string? fullPath)
    {
        if (NonGameDesktopApps.Contains(exeName))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return false;
        }

        foreach (string prefix in NonGameSystemPathPrefixes)
        {
            if (fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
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

    // 为本地非平台游戏生成友好标签：优先去除常见 UE/子目录（如 Win64/Binaries）后的文件夹名，回退 exe 主名。
    private static string DeriveLocalGameLabel(string? fullPath, string exeName)
    {
        if (!string.IsNullOrWhiteSpace(fullPath))
        {
            string? dir = Path.GetDirectoryName(fullPath);
            while (!string.IsNullOrWhiteSpace(dir) && !IsDriveRoot(dir))
            {
                string name = Path.GetFileName(dir);
                if (!string.IsNullOrWhiteSpace(name) &&
                    !string.Equals(name, "Win64", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(name, "Win32", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(name, "Binaries", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(name, "bin", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(name, "x64", StringComparison.OrdinalIgnoreCase))
                {
                    return name;
                }
                dir = Path.GetDirectoryName(dir);
            }
        }

        return Path.GetFileNameWithoutExtension(exeName);
    }

    // 构建启发式本地识别要跳过的系统/开发工具/浏览器目录前缀集合。
    private static string[] BuildNonGameSystemPathPrefixes()
    {
        List<string> list = new();
        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            string normalized = path.EndsWith('\\') ? path : path + "\\";
            list.Add(normalized);
        }

        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string progFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        Add(win);
        Add(appData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            Add(Path.Combine(localAppData, "Programs", "Microsoft VS Code"));
            Add(Path.Combine(localAppData, "Programs", "Antigravity"));
            Add(Path.Combine(localAppData, "Programs", "Cursor"));
            Add(Path.Combine(localAppData, "JetBrains"));
            Add(Path.Combine(localAppData, "Google"));
            Add(Path.Combine(localAppData, "Microsoft"));
        }

        if (!string.IsNullOrWhiteSpace(progFiles))
        {
            Add(Path.Combine(progFiles, "JetBrains"));
            Add(Path.Combine(progFiles, "Microsoft Visual Studio"));
            Add(Path.Combine(progFiles, "Google"));
            Add(Path.Combine(progFiles, "Mozilla Firefox"));
            Add(Path.Combine(progFiles, "Microsoft Office"));
            Add(Path.Combine(progFiles, "Adobe"));
            Add(Path.Combine(progFiles, "OBS Studio"));
            Add(Path.Combine(progFiles, "obs-studio"));
            Add(Path.Combine(progFiles, "VideoLAN"));
            Add(Path.Combine(progFiles, "Unity"));
            Add(Path.Combine(progFiles, "Blender Foundation"));
            Add(Path.Combine(progFiles, "NVIDIA Corporation"));
        }

        if (!string.IsNullOrWhiteSpace(progFilesX86))
        {
            Add(Path.Combine(progFilesX86, "Google"));
            Add(Path.Combine(progFilesX86, "Microsoft"));
            Add(Path.Combine(progFilesX86, "NVIDIA Corporation"));
        }

        return list.ToArray();
    }

    /// <summary>
    /// 将配置字符串集合规范化为忽略大小写的 exe 文件名集合（供守护进程启动时预构建复用）。
    /// </summary>
    public static HashSet<string> BuildNormalizedExeSet(IEnumerable<string> items)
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
