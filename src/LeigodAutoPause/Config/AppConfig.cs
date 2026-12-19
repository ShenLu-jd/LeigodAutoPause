using System.Text.Json;

namespace LeigodAutoPause.Config;

/// <summary>
/// 工具运行配置（以 JSON 持久化于 %LocalAppData%\LeigodAutoPause\config.json）。
/// </summary>
internal sealed class AppConfig
{
    // 雷神安装根目录；为空或 null 时自动通过注册表与常见默认路径探测。
    public string? LeigodDir { get; set; }
    // 仅在真实执行暂停成功时弹一条轻通知；原本已暂停（400803）始终保持静默。
    public bool NotifyOnPause { get; set; } = true;
    // 当无有效 Token（例如未来官方脱敏日志且旧凭据过期）且未检测到手动暂停时，启用忘关强提醒兜底。
    public bool FallbackReminder { get; set; } = true;
    // 处于无 Token 降级态且关机时检测到雷神疑似未暂停，是否短暂挂起 Windows 关机提示（约 3.5 秒，绝不死锁关机）。
    public bool WarnOnShutdownWithoutToken { get; set; } = true;
    // 是否在检测到 leigod.exe 退出时执行自动暂停或降级提醒。
    public bool PauseOnLeigodExit { get; set; } = true;
    // 是否在系统关机、注销或进入睡眠/休眠前同步抢停计时（无 Token 时切换为提示与落盘开机强提醒）。
    public bool PauseOnShutdownOrSleep { get; set; } = true;
    // 退出后二次确认延时（单位：ms；运行时限幅 500–10000ms），过滤雷神更新/内部重启导致的瞬时进程消失。
    public int ExitConfirmDelayMs { get; set; } = 2000;
    // 是否启用二期“游戏进程全部退出且熬过宽限期后自动暂停雷神”。
    public bool WatchGameExit { get; set; } = true;
    // 是否启用非平台本地单机游戏的零配置识别（引擎/SDK 目录指纹 + 独占全屏 D3D 前台进程检测）。
    public bool DetectLocalGamesHeuristically { get; set; } = true;
    // 所有游戏退出后的宽限倒计时（单位：秒；默认 300 秒即 5 分钟；运行时限幅 30–1800 秒）。
    public int GameExitGraceSeconds { get; set; } = 300;
    // 用户自定义的游戏进程名白名单（如 "MyIndieGame.exe"），用于覆盖未接入主流平台的独立游戏。
    public List<string> CustomGameProcesses { get; set; } = new();
    // 用户自定义的独立游戏目录白名单（目录内非黑名单 exe 均视为游戏）。
    public List<string> CustomGameDirs { get; set; } = new();
    // 用户显式忽略的进程名黑名单（优先级最高，绝不计入活跃游戏）。
    public List<string> IgnoredProcesses { get; set; } = new();

    /// <summary>
    /// 读取配置文件；文件不存在、内容损坏或反序列化异常时安全回退为默认配置。
    /// </summary>
    public static AppConfig Load(string? path = null)
    {
        string file = path ?? AppPaths.ConfigFile;
        try
        {
            if (!File.Exists(file))
            {
                return new AppConfig();
            }

            string json = File.ReadAllText(file);
            return JsonSerializer.Deserialize(json, AppJsonContext.Default.AppConfig) ?? new AppConfig();
        }
        catch
        {
            return new AppConfig();
        }
    }

    /// <summary>
    /// 将当前配置原子写入磁盘（先写临时文件再覆盖目标），防止关机或异常中断留下损坏文件。
    /// </summary>
    public void Save(string? path = null)
    {
        string file = path ?? AppPaths.ConfigFile;
        string? dir = Path.GetDirectoryName(file);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string json = JsonSerializer.Serialize(this, AppJsonContext.Default.AppConfig);
        string tmp = file + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, file, overwrite: true);
    }
}
