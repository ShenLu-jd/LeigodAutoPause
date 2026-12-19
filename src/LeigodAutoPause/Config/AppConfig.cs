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
    // 是否在雷神更新覆盖 app.asar 后自动备份并静默重打轻补丁。
    public bool AutoHealPatch { get; set; } = true;
    // 是否在检测到 leigod.exe 退出时执行兜底自动暂停。
    public bool PauseOnLeigodExit { get; set; } = true;
    // 是否在系统关机、注销或进入睡眠/休眠前同步抢停计时。
    public bool PauseOnShutdownOrSleep { get; set; } = true;
    // 退出后二次确认延时（单位：ms；运行时限幅 500–10000ms），过滤雷神更新/内部重启导致的瞬时进程消失。
    public int ExitConfirmDelayMs { get; set; } = 2000;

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
