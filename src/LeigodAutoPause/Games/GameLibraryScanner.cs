using System.Text.Json;
using System.Text.RegularExpressions;
using LeigodAutoPause.Config;
using Microsoft.Win32;

namespace LeigodAutoPause.Games;

/// <summary>
/// 单个游戏库目录或单个游戏的安装根目录记录。
/// </summary>
/// <param name="Platform">来源平台名称（<c>Steam</c>、<c>Epic</c>、<c>Ubisoft</c>、<c>EA</c>、<c>Rockstar</c>、<c>BattleNet</c>、<c>WeGame</c> 或 <c>Custom</c>）。</param>
/// <param name="DirectoryPath">已规范化且以反斜杠结尾的目录绝对路径（便于无歧义前缀匹配）。</param>
/// <param name="DisplayName">可选的游戏显示名（单游戏清单条目自带时用于通知文案；库根目录时为 null）。</param>
internal sealed record GameLibraryEntry(string Platform, string DirectoryPath, string? DisplayName = null);

/// <summary>
/// 本机游戏安装目录与已知主进程名的只读扫描目录快照。
/// </summary>
/// <param name="Directories">去重后的游戏库根目录及单游戏安装目录列表。</param>
/// <param name="KnownMainExeNames">从平台清单（如 Epic <c>MainWindowProcessName</c>）收集到的已知主进程名集合（忽略大小写）。</param>
/// <param name="ScannedAtUtc">本次扫描完成的 UTC 时间戳。</param>
internal sealed record GameLibraryCatalog(
    IReadOnlyList<GameLibraryEntry> Directories,
    IReadOnlySet<string> KnownMainExeNames,
    DateTimeOffset ScannedAtUtc);

/// <summary>
/// 多平台游戏安装库只读扫描器（零外部依赖、Native AOT 安全，全程仅使用 <see cref="JsonDocument"/> 与注册表读取）。
/// 覆盖 Steam、Epic、Ubisoft、EA、Rockstar、Battle.net、WeGame 以及用户自定义目录。
/// </summary>
internal static partial class GameLibraryScanner
{
    // 64 位与 32 位程序卸载注册表根路径。
    private const string UninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string UninstallWowPath = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";

    // Epic Games 标准安装清单文件路径与详细 .item 目录路径。
    private const string EpicLauncherInstalledPath = @"C:\ProgramData\Epic\UnrealEngineLauncher\LauncherInstalled.dat";
    private const string EpicManifestsDir = @"C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests";

    // 卸载表匹配发行商时需排除的启动器/运行库/非游戏显示名关键字。
    private static readonly string[] IgnoredPublisherProductKeywords =
    [
        "launcher",
        "social club",
        "battle.net",
        "ea app",
        "origin",
        "sdk",
        "redistributable",
        "anticheat",
        "crash handler",
        "installer",
        "game center",
        "vanguard",
        "riot client",
        "hoyoplay",
        "米哈游启动器",
        "启动器",
        "updater"
    ];

    /// <summary>
    /// 扫描本机所有受支持游戏平台的安装目录与已知主进程名，并合并用户自定义游戏目录。
    /// 单个平台或单个注册表键读取失败时静默跳过，绝不中断整体扫描。
    /// </summary>
    public static GameLibraryCatalog Scan(AppConfig config)
    {
        List<GameLibraryEntry> entries = new();
        HashSet<string> seenDirs = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> knownExes = new(StringComparer.OrdinalIgnoreCase);

        void AddDir(string platform, string? rawPath, string? displayName = null)
        {
            string? normalized = NormalizeDirectoryWithTrailingSlash(rawPath);
            if (normalized is null || !Directory.Exists(normalized))
            {
                return;
            }

            if (seenDirs.Add(normalized))
            {
                entries.Add(new GameLibraryEntry(platform, normalized, displayName));
            }
        }

        // 第一阶段：扫描 Steam 库目录（支持多磁盘 libraryfolders.vdf）。
        ScanSteamLibraries(AddDir);

        // 第二阶段：扫描 Epic Games 的 .item 详细清单（含 MainWindowProcessName）与 LauncherInstalled.dat。
        ScanEpicLibraries(AddDir, knownExes);

        // 第三阶段：扫描 GOG、Xbox/PCGP、Riot、Ubisoft、EA、Rockstar、Battle.net、HoYoPlay、Wargaming、Gaijin、WeGame、Amazon 与 itch.io。
        ScanGogGames(AddDir);
        ScanXboxGames(AddDir);
        ScanRiotGames(AddDir);
        ScanUbisoftGames(AddDir);
        ScanEaGames(AddDir);
        ScanPublisherUninstallEntries(AddDir);
        ScanWeGameLibrary(AddDir);
        ScanAmazonAndItch(AddDir);

        // 第四阶段：合并用户在配置中手动添加的独立游戏目录。
        foreach (string customDir in config.CustomGameDirs)
        {
            AddDir("Custom", customDir);
        }

        return new GameLibraryCatalog(entries, knownExes, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// 解析 Steam <c>libraryfolders.vdf</c> 文本中的全部库根目录路径（自动还原 JSON/VDF 双反斜杠）。
    /// </summary>
    internal static List<string> ParseSteamLibraryVdf(string vdfContent)
    {
        List<string> paths = new();
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(vdfContent))
        {
            return paths;
        }

        foreach (Match match in SteamLibraryPathRegex().Matches(vdfContent))
        {
            string raw = match.Groups[1].Value.Replace(@"\\", @"\").Trim();
            if (!string.IsNullOrWhiteSpace(raw) && seen.Add(raw))
            {
                paths.Add(raw);
            }
        }

        return paths;
    }

    /// <summary>
    /// 解析 Epic <c>LauncherInstalled.dat</c> 的安装列表，自动跳过虚幻引擎编辑器目录（如 <c>UE_5.4</c>）。
    /// </summary>
    internal static List<string> ParseEpicLauncherInstalledJson(string json)
    {
        List<string> locations = new();
        if (string.IsNullOrWhiteSpace(json))
        {
            return locations;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("InstallationList", out JsonElement list) ||
                list.ValueKind != JsonValueKind.Array)
            {
                return locations;
            }

            foreach (JsonElement item in list.EnumerateArray())
            {
                if (!item.TryGetProperty("InstallLocation", out JsonElement locEl) ||
                    locEl.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                string? loc = locEl.GetString();
                if (string.IsNullOrWhiteSpace(loc))
                {
                    continue;
                }

                string folderName = Path.GetFileName(loc.TrimEnd('\\', '/'));
                if (folderName.StartsWith("UE_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                locations.Add(loc);
            }
        }
        catch
        {
            // 清单损坏时跳过。
        }

        return locations;
    }

    /// <summary>
    /// 解析单个 Epic <c>.item</c> 游戏清单文件，返回安装目录、显示名与主窗口进程名。
    /// 未完成安装或仅属于引擎/插件而非游戏的条目返回 null。
    /// </summary>
    internal static (string InstallLocation, string? DisplayName, string? MainProcessName)? ParseEpicItemManifestJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            if (root.TryGetProperty("bIsIncompleteInstall", out JsonElement incEl) &&
                incEl.ValueKind == JsonValueKind.True)
            {
                return null;
            }

            // 若显式带 AppCategories 但不包含 games（如纯引擎或工具），则跳过以免误报。
            if (root.TryGetProperty("AppCategories", out JsonElement catsEl) &&
                catsEl.ValueKind == JsonValueKind.Array)
            {
                bool hasGameCategory = false;
                bool hasAnyCategory = false;
                foreach (JsonElement cat in catsEl.EnumerateArray())
                {
                    hasAnyCategory = true;
                    if (string.Equals(cat.GetString(), "games", StringComparison.OrdinalIgnoreCase))
                    {
                        hasGameCategory = true;
                        break;
                    }
                }

                if (hasAnyCategory && !hasGameCategory)
                {
                    return null;
                }
            }

            if (!root.TryGetProperty("InstallLocation", out JsonElement locEl) ||
                locEl.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            string? installLocation = locEl.GetString();
            if (string.IsNullOrWhiteSpace(installLocation))
            {
                return null;
            }

            string? displayName = root.TryGetProperty("DisplayName", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String
                ? nameEl.GetString()
                : null;
            string? mainExe = root.TryGetProperty("MainWindowProcessName", out JsonElement exeEl) && exeEl.ValueKind == JsonValueKind.String
                ? exeEl.GetString()
                : null;

            return (installLocation, displayName, string.IsNullOrWhiteSpace(mainExe) ? null : mainExe.Trim());
        }
        catch
        {
            return null;
        }
    }

    // 扫描 Steam 根目录与 libraryfolders.vdf 中列出的全部库盘，收集其下的 steamapps\common 目录。
    private static void ScanSteamLibraries(Action<string, string?, string?> addDir)
    {
        string? steamPath = ReadRegistryString(Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath")
            ?? ReadRegistryString(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath");

        if (string.IsNullOrWhiteSpace(steamPath))
        {
            return;
        }

        addDir("Steam", Path.Combine(steamPath, "steamapps", "common"), null);

        string vdfPath = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
        if (!File.Exists(vdfPath))
        {
            return;
        }

        try
        {
            string content = File.ReadAllText(vdfPath);
            List<string> libs = ParseSteamLibraryVdf(content);
            foreach (string lib in libs)
            {
                addDir("Steam", Path.Combine(lib, "steamapps", "common"), null);
            }
        }
        catch
        {
            // 忽略读取异常。
        }
    }

    // 扫描 Epic Games 的详细 .item 清单（优先提供显示名和 MainWindowProcessName）与通用安装列表。
    private static void ScanEpicLibraries(Action<string, string?, string?> addDir, HashSet<string> knownExes)
    {
        if (Directory.Exists(EpicManifestsDir))
        {
            try
            {
                foreach (string itemFile in Directory.EnumerateFiles(EpicManifestsDir, "*.item", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        string json = File.ReadAllText(itemFile);
                        (string InstallLocation, string? DisplayName, string? MainProcessName)? parsed = ParseEpicItemManifestJson(json);
                        if (parsed is null)
                        {
                            continue;
                        }

                        addDir("Epic", parsed.Value.InstallLocation, parsed.Value.DisplayName);
                        if (!string.IsNullOrWhiteSpace(parsed.Value.MainProcessName))
                        {
                            knownExes.Add(GameProcessDetector.NormalizeExeName(parsed.Value.MainProcessName));
                        }
                    }
                    catch
                    {
                        // 忽略单个损坏清单。
                    }
                }
            }
            catch
            {
                // 忽略清单目录枚举失败。
            }
        }

        if (File.Exists(EpicLauncherInstalledPath))
        {
            try
            {
                string json = File.ReadAllText(EpicLauncherInstalledPath);
                foreach (string loc in ParseEpicLauncherInstalledJson(json))
                {
                    addDir("Epic", loc, null);
                }
            }
            catch
            {
                // 忽略读取失败。
            }
        }
    }

    // 扫描 GOG Galaxy 写入注册表的全部游戏安装路径与显示名。
    private static void ScanGogGames(Action<string, string?, string?> addDir)
    {
        string[] paths = [@"SOFTWARE\WOW6432Node\GOG.com\Games", @"SOFTWARE\GOG.com\Games"];
        foreach (string keyPath in paths)
        {
            try
            {
                using RegistryKey? baseKey = Registry.LocalMachine.OpenSubKey(keyPath, writable: false);
                if (baseKey is null)
                {
                    continue;
                }

                foreach (string sub in baseKey.GetSubKeyNames())
                {
                    using RegistryKey? gameKey = baseKey.OpenSubKey(sub, writable: false);
                    string? gamePath = gameKey?.GetValue("path") as string;
                    string? gameName = gameKey?.GetValue("gameName") as string;
                    addDir("GOG", gamePath, gameName);
                }
            }
            catch
            {
                // 无 GOG 安装或无权限时忽略。
            }
        }
    }

    // 扫描各本地固定磁盘根目录下的 XboxGames（Xbox App / PC Game Pass）以及 ModifiableWindowsApps。
    private static void ScanXboxGames(Action<string, string?, string?> addDir)
    {
        try
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady)
                {
                    continue;
                }

                string xboxDir = Path.Combine(drive.RootDirectory.FullName, "XboxGames");
                addDir("Xbox", xboxDir, null);
            }
        }
        catch
        {
            // 忽略磁盘枚举异常。
        }

        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            addDir("Xbox", Path.Combine(programFiles, "ModifiableWindowsApps"), null);
        }
    }

    // 扫描各盘根目录下的 Riot Games（排除 Riot Client 子目录）以及 RiotClientInstalls.json 同级目录。
    private static void ScanRiotGames(Action<string, string?, string?> addDir)
    {
        void AddRiotRoot(string riotRoot)
        {
            if (!Directory.Exists(riotRoot))
            {
                return;
            }

            try
            {
                string rootName = Path.GetFileName(riotRoot.TrimEnd('\\', '/'));
                // 若父目录本身已是单个游戏目录（如国服 WeGame 下的 "f:\wegameapps\英雄联盟"），整体收录为一条记录，避免拆分出缓存子目录。
                if (!string.Equals(rootName, "Riot Games", StringComparison.OrdinalIgnoreCase))
                {
                    addDir("Riot", riotRoot, rootName);
                    return;
                }

                foreach (string subDir in Directory.EnumerateDirectories(riotRoot))
                {
                    string name = Path.GetFileName(subDir.TrimEnd('\\', '/'));
                    if (string.Equals(name, "Riot Client", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(name, "Riot Client Data", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    addDir("Riot", subDir, name);
                }
            }
            catch
            {
                // 忽略单目录枚举失败。
            }
        }

        try
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady)
                {
                    continue;
                }

                AddRiotRoot(Path.Combine(drive.RootDirectory.FullName, "Riot Games"));
            }
        }
        catch
        {
            // 忽略磁盘枚举异常。
        }

        const string installsJson = @"C:\ProgramData\Riot Games\RiotClientInstalls.json";
        if (File.Exists(installsJson))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(installsJson));
                if (doc.RootElement.TryGetProperty("rc_default", out JsonElement rcEl) && rcEl.ValueKind == JsonValueKind.String)
                {
                    string? rcPath = rcEl.GetString();
                    string? rcDir = string.IsNullOrWhiteSpace(rcPath) ? null : Path.GetDirectoryName(rcPath);
                    string? parent = string.IsNullOrWhiteSpace(rcDir) ? null : Path.GetDirectoryName(rcDir);
                    if (!string.IsNullOrWhiteSpace(parent))
                    {
                        AddRiotRoot(parent);
                    }
                }
            }
            catch
            {
                // 忽略配置解析失败。
            }
        }
    }

    // 扫描各磁盘 Amazon Games\Library 与用户目录下的 itch.io 游戏库。
    private static void ScanAmazonAndItch(Action<string, string?, string?> addDir)
    {
        try
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady)
                {
                    continue;
                }

                addDir("Amazon", Path.Combine(drive.RootDirectory.FullName, "Amazon Games", "Library"), null);
            }
        }
        catch
        {
            // 忽略磁盘枚举异常。
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            addDir("itch.io", Path.Combine(userProfile, "itch", "games"), null);
        }

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            addDir("itch.io", Path.Combine(appData, "itch", "apps"), null);
        }
    }

    // 扫描 Ubisoft Connect 已安装游戏注册表子项。
    private static void ScanUbisoftGames(Action<string, string?, string?> addDir)
    {
        const string keyPath = @"SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs";
        try
        {
            using RegistryKey? baseKey = Registry.LocalMachine.OpenSubKey(keyPath, writable: false);
            if (baseKey is null)
            {
                return;
            }

            foreach (string sub in baseKey.GetSubKeyNames())
            {
                using RegistryKey? gameKey = baseKey.OpenSubKey(sub, writable: false);
                string? installDir = gameKey?.GetValue("InstallDir") as string;
                addDir("Ubisoft", installDir, null);
            }
        }
        catch
        {
            // 无育碧安装或无权限时忽略。
        }
    }

    // 扫描 EA Games 注册表路径（兼容旧版 Origin 与新版 EA app）。
    private static void ScanEaGames(Action<string, string?, string?> addDir)
    {
        string[] paths = [@"SOFTWARE\WOW6432Node\EA Games", @"SOFTWARE\EA Games"];
        foreach (string keyPath in paths)
        {
            try
            {
                using RegistryKey? baseKey = Registry.LocalMachine.OpenSubKey(keyPath, writable: false);
                if (baseKey is null)
                {
                    continue;
                }

                foreach (string sub in baseKey.GetSubKeyNames())
                {
                    using RegistryKey? gameKey = baseKey.OpenSubKey(sub, writable: false);
                    string? installDir = gameKey?.GetValue("Install Dir") as string;
                    addDir("EA", installDir, sub);
                }
            }
            catch
            {
                // 忽略单个键访问异常。
            }
        }
    }

    // 从 Windows 卸载表中按发行商补扫 Rockstar Games、Electronic Arts 与 Blizzard Entertainment 的独立安装游戏。
    private static void ScanPublisherUninstallEntries(Action<string, string?, string?> addDir)
    {
        (RegistryKey Root, string SubPath)[] targets =
        [
            (Registry.LocalMachine, UninstallWowPath),
            (Registry.LocalMachine, UninstallPath)
        ];

        foreach ((RegistryKey root, string subPath) in targets)
        {
            try
            {
                using RegistryKey? baseKey = root.OpenSubKey(subPath, writable: false);
                if (baseKey is null)
                {
                    continue;
                }

                foreach (string subName in baseKey.GetSubKeyNames())
                {
                    try
                    {
                        using RegistryKey? appKey = baseKey.OpenSubKey(subName, writable: false);
                        if (appKey is null)
                        {
                            continue;
                        }

                        string publisher = appKey.GetValue("Publisher") as string ?? string.Empty;
                        string displayName = appKey.GetValue("DisplayName") as string ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(displayName) || IsIgnoredPublisherProduct(displayName))
                        {
                            continue;
                        }

                        string? platform = publisher switch
                        {
                            string p when p.Contains("Rockstar", StringComparison.OrdinalIgnoreCase) => "Rockstar",
                            string p when p.Contains("Blizzard", StringComparison.OrdinalIgnoreCase) => "BattleNet",
                            string p when p.Contains("Electronic Arts", StringComparison.OrdinalIgnoreCase) => "EA",
                            string p when p.Contains("HoYoverse", StringComparison.OrdinalIgnoreCase) ||
                                          p.Contains("Cognosphere", StringComparison.OrdinalIgnoreCase) ||
                                          p.Contains("miHoYo", StringComparison.OrdinalIgnoreCase) ||
                                          p.Contains("米哈游", StringComparison.OrdinalIgnoreCase) => "HoYoPlay",
                            string p when p.Contains("Wargaming", StringComparison.OrdinalIgnoreCase) => "Wargaming",
                            string p when p.Contains("Gaijin", StringComparison.OrdinalIgnoreCase) => "Gaijin",
                            string p when p.Contains("Riot Games", StringComparison.OrdinalIgnoreCase) => "Riot",
                            _ => null
                        };

                        if (platform is null)
                        {
                            continue;
                        }

                        string? installLoc = appKey.GetValue("InstallLocation") as string;
                        addDir(platform, installLoc, displayName);
                    }
                    catch
                    {
                        // 跳过单个无权限卸载子项。
                    }
                }
            }
            catch
            {
                // 跳过不可访问根键。
            }
        }
    }

    // 探测 WeGame 客户端目录下的 rail_apps 游戏库文件夹。
    private static void ScanWeGameLibrary(Action<string, string?, string?> addDir)
    {
        string? installPath = ReadRegistryString(Registry.CurrentUser, @"Software\Tencent\WeGame", "InstallPath")
            ?? ReadRegistryString(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Tencent\WeGame", "InstallPath");

        if (string.IsNullOrWhiteSpace(installPath))
        {
            return;
        }

        string railApps = Path.Combine(installPath, "rail_apps");
        addDir("WeGame", railApps, null);
    }

    // 判断卸载表显示名是否属于启动器、反作弊或运行库而非游戏本体。
    private static bool IsIgnoredPublisherProduct(string displayName)
    {
        foreach (string kw in IgnoredPublisherProductKeywords)
        {
            if (displayName.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    // 安全读取注册表字符串值。
    private static string? ReadRegistryString(RegistryKey root, string subPath, string valueName)
    {
        try
        {
            using RegistryKey? key = root.OpenSubKey(subPath, writable: false);
            return key?.GetValue(valueName) as string;
        }
        catch
        {
            return null;
        }
    }

    // 规范化目录绝对路径并确保末尾带反斜杠，避免前缀匹配把 "D:\Games" 误匹配到 "D:\Games2"。
    internal static string? NormalizeDirectoryWithTrailingSlash(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return null;
        }

        try
        {
            string full = Path.GetFullPath(rawPath.Trim().Trim('"'));
            return full.EndsWith(Path.DirectorySeparatorChar)
                ? full
                : full + Path.DirectorySeparatorChar;
        }
        catch
        {
            return null;
        }
    }

    // 匹配 Steam libraryfolders.vdf 中的 "path" "D:\\Game\\Steam" 键值行。
    // 示例："path"		"D:\\Game\\Steam" -> 捕获组 1 为 "D:\\Game\\Steam"。
    [GeneratedRegex(@"""path""\s+""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex SteamLibraryPathRegex();
}
