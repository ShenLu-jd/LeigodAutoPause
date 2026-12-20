using System.Security.Cryptography;
using System.Text;

namespace LeigodAutoPause.Config;

/// <summary>
/// 集中管理本工具的本地数据路径、注册表键名、跨进程窗口类名与单实例互斥体名称。
/// </summary>
internal static class AppPaths
{
    // %LocalAppData% 下的专属子目录名。
    public const string AppFolderName = "LeigodAutoPause";
    // HKCU\...\Run 自启项键名，需与 installer\LeigodAutoPause.iss 保持一致。
    public const string AutoStartValueName = "LeigodAutoPause";
    // 隐藏顶层消息窗口的类名，供 CLI stop 与卸载流程通过 FindWindowW 定位运行中守护。
    public const string ShutdownWindowClassName = "LeigodAutoPauseHiddenWnd";
    // 当前程序版本号（自动读取程序集 Version，兼容 Native AOT 与 CI -p:Version 动态注入）。
    public static string AppVersion { get; } = ResolveAppVersion();

    // 从程序集元数据提取三段式语义版本号，缺失时回退 "1.0.0"。
    private static string ResolveAppVersion()
    {
        Version? version = typeof(AppPaths).Assembly.GetName().Version;
        if (version is null)
        {
            return "1.0.0";
        }

        int build = Math.Max(0, version.Build);
        return $"{version.Major}.{version.Minor}.{build}";
    }

    // 运行期数据根目录（config.json、token.dat、session.json、app.log）。
    public static string DataDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        AppFolderName);

    public static string ConfigFile => Path.Combine(DataDir, "config.json");
    public static string TokenFile => Path.Combine(DataDir, "token.dat");
    // 会话运行态持久化文件，用于断电、蓝屏与无 Token 关机后在开机/唤醒时补停或强提醒。
    public static string SessionStateFile => Path.Combine(DataDir, "session.json");
    public static string LogFile => Path.Combine(DataDir, "app.log");

    // 当前 Windows 用户名的小写 SHA256 前 12 位 hex，用于隔离同机多用户会话互斥体。
    public static string UserHash12 { get; } = ComputeUserHash12(Environment.UserName);
    // 使用 Local\ 前缀限制在当前登录会话，避免普通权限下创建 Global\ 互斥体触发访问拒绝。
    public static string MutexName => $"Local\\LeigodAutoPause_Daemon_{UserHash12}";

    // 根据用户名生成 12 位十六进制摘要，保证同机多用户之间的互斥体名称互不冲突。
    // 示例："duo" -> SHA256("duo") 前 12 位小写 hex。
    public static string ComputeUserHash12(string userName)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes((userName ?? string.Empty).ToLowerInvariant()));
        return Convert.ToHexStringLower(hash)[..12];
    }

    /// <summary>
    /// 确保本地应用数据目录（%LocalAppData%\LeigodAutoPause）已创建。
    /// </summary>
    public static void EnsureDataDir()
    {
        Directory.CreateDirectory(DataDir);
    }
}
