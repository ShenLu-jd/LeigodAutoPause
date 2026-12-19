using Microsoft.Win32;

namespace LeigodAutoPause.Leigod;

/// <summary>
/// 负责定位本机雷神加速器安装目录，并推导官方日志目录（resources\llogs 及 AppData 回退目录）与版本号路径。
/// </summary>
internal static class LeigodLocator
{
    // 64 位注册表视图（以及 HKCU）下的标准程序卸载项路径。
    private const string UninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    // 32 位程序在 64 位系统上的注册表重定向卸载项路径。
    private const string UninstallWowPath = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";

    // 注册表未命中时按常见安装习惯依次探测的候选根目录。
    private static readonly string[] FallbackDirs =
    [
        @"C:\Program Files (x86)\LeiGod_Acc",
        @"C:\Program Files\LeiGod_Acc",
        @"D:\App\LeiGod_Acc",
        @"D:\Program Files (x86)\LeiGod_Acc",
        @"D:\LeiGod_Acc"
    ];

    /// <summary>
    /// 按“显式配置 → 注册表卸载项 → 常见默认目录”的优先级定位雷神加速器根目录。
    /// 未命中有效目录时返回 null。
    /// </summary>
    public static string? Locate(string? configuredDir = null)
    {
        if (IsValidLeigodDir(configuredDir))
        {
            return Path.GetFullPath(configuredDir!);
        }

        string? fromReg = FindInRegistry();
        if (IsValidLeigodDir(fromReg))
        {
            return Path.GetFullPath(fromReg!);
        }

        foreach (string dir in FallbackDirs)
        {
            if (IsValidLeigodDir(dir))
            {
                return dir;
            }
        }

        return null;
    }

    /// <summary>
    /// 判定给定路径是否为有效的雷神安装目录（存在 <c>leigod.exe</c> 或 <c>resources\app.asar</c> 之一即可）。
    /// </summary>
    public static bool IsValidLeigodDir(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
        {
            return false;
        }

        return File.Exists(Path.Combine(dir, "leigod.exe")) ||
               File.Exists(Path.Combine(dir, "resources", "app.asar"));
    }

    /// <summary>
    /// 返回雷神客户端 <c>resources</c> 资源子目录路径。
    /// </summary>
    public static string GetResourcesDir(string leigodDir) =>
        Path.Combine(leigodDir, "resources");

    /// <summary>
    /// 返回雷神官方默认日志目录 <c>resources\llogs</c> 路径。
    /// </summary>
    public static string GetLlogsDir(string leigodDir) =>
        Path.Combine(leigodDir, "resources", "llogs");

    /// <summary>
    /// 按优先级返回本机所有实际存在的雷神日志候选目录（已去重，大小写不敏感）。
    /// 覆盖可写安装目录（如 D:\App\LeiGod_Acc\resources\llogs）以及只读目录（如 Program Files）下可能回退的 AppData 日志目录。
    /// </summary>
    public static IReadOnlyList<string> GetCandidateLlogsDirs(string? leigodDir)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<string>(3);

        void TryAdd(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            string full = Path.GetFullPath(path);
            if (seen.Add(full) && Directory.Exists(full))
            {
                results.Add(full);
            }
        }

        if (!string.IsNullOrWhiteSpace(leigodDir))
        {
            TryAdd(GetLlogsDir(leigodDir));
        }

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            TryAdd(Path.Combine(appData, "leigod", "llogs"));
            TryAdd(Path.Combine(appData, "leigod", "logs"));
        }

        return results;
    }

    /// <summary>
    /// 读取雷神根目录 <c>version_f.txt</c> 中的客户端版本号；文件缺失或读取失败时返回 null。
    /// </summary>
    public static string? GetVersion(string leigodDir)
    {
        string verFile = Path.Combine(leigodDir, "version_f.txt");
        if (!File.Exists(verFile))
        {
            return null;
        }

        try
        {
            return File.ReadAllText(verFile).Trim();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 扫描 Windows 卸载表定位雷神安装目录。
    /// 依次检查 32 位 WOW6432Node、64 位 HKLM 与当前用户 HKCU；命中名称后优先取 InstallLocation，缺失时回退解析 DisplayIcon。
    /// </summary>
    private static string? FindInRegistry()
    {
        (RegistryKey Root, string SubPath)[] targets =
        [
            (Registry.LocalMachine, UninstallWowPath),
            (Registry.LocalMachine, UninstallPath),
            (Registry.CurrentUser, UninstallPath)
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

                // 枚举子项并按显示名关键字匹配雷神客户端。
                foreach (string subName in baseKey.GetSubKeyNames())
                {
                    try
                    {
                        using RegistryKey? appKey = baseKey.OpenSubKey(subName, writable: false);
                        if (appKey is null)
                        {
                            continue;
                        }

                        string displayName = appKey.GetValue("DisplayName") as string ?? string.Empty;
                        if (!displayName.Contains("雷神", StringComparison.OrdinalIgnoreCase) &&
                            !displayName.Contains("leigod", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        // 优先采信 InstallLocation，缺失时再从 DisplayIcon 反推可执行文件所在目录。
                        string? installLocation = appKey.GetValue("InstallLocation") as string;
                        if (IsValidLeigodDir(installLocation))
                        {
                            return installLocation;
                        }

                        string? displayIcon = appKey.GetValue("DisplayIcon") as string;
                        string? exePath = ParseDisplayIconExe(displayIcon);
                        if (!string.IsNullOrEmpty(exePath))
                        {
                            string? dir = Path.GetDirectoryName(exePath);
                            if (IsValidLeigodDir(dir))
                            {
                                return dir;
                            }
                        }
                    }
                    catch
                    {
                        // 跳过无权限读取的单个卸载子项，继续扫描其余项。
                    }
                }
            }
            catch
            {
                // 跳过当前不可访问的注册表根键，继续尝试回退路径。
            }
        }

        return null;
    }

    /// <summary>
    /// 剥离 DisplayIcon 的外层引号与末尾图标索引（如 "\"D:\\App\\leigod.exe,0\"" -> "D:\\App\\leigod.exe"）。
    /// 非 exe 路径时返回 null。
    /// </summary>
    internal static string? ParseDisplayIconExe(string? icon)
    {
        if (string.IsNullOrWhiteSpace(icon))
        {
            return null;
        }

        string s = icon.Trim().Trim('"');
        int comma = s.LastIndexOf(',');
        if (comma > 0 && s[(comma + 1)..].Trim().All(char.IsAsciiDigit))
        {
            s = s[..comma];
        }

        s = s.Trim().Trim('"').Trim();
        return s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? s : null;
    }
}
