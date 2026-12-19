using Microsoft.Win32;

namespace LeigodAutoPause.Asar;

/// <summary>
/// 负责定位本机雷神加速器安装目录及派生关键路径（resources、app.asar、备份与版本号文件）。
/// </summary>
internal static class LeigodLocator
{
    // 64 位注册表视图（以及 HKCU）下的标准程序卸载项路径。
    private const string UninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    // 32 位程序在 64 位系统上的注册表重定向卸载项路径。
    private const string UninstallWowPath = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";

    // 注册表未命中时按常见安装习惯依次探测的候选目录。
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
    /// 找不到包含 <c>resources\app.asar</c> 的有效目录时返回 null。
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
    /// 判定给定路径是否为包含 <c>resources\app.asar</c> 的有效雷神安装目录。
    /// </summary>
    public static bool IsValidLeigodDir(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
        {
            return false;
        }

        return File.Exists(GetAppAsarPath(dir));
    }

    /// <summary>
    /// 返回雷神客户端 <c>resources</c> 资源子目录路径。
    /// </summary>
    public static string GetResourcesDir(string leigodDir) =>
        Path.Combine(leigodDir, "resources");

    /// <summary>
    /// 返回雷神主进程打包文件 <c>resources\app.asar</c> 完整路径。
    /// </summary>
    public static string GetAppAsarPath(string leigodDir) =>
        Path.Combine(leigodDir, "resources", "app.asar");

    /// <summary>
    /// 返回本工具保存的官方原版备份文件完整路径。
    /// </summary>
    public static string GetBackupAsarPath(string leigodDir) =>
        Path.Combine(leigodDir, "resources", "app.asar.leigod-autopause.bak");

    /// <summary>
    /// 读取雷神根目录 <c>version_f.txt</c> 中的客户端版本号，缺失或读取失败时返回 null。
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
