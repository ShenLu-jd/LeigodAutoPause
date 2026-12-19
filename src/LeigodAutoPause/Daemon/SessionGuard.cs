using System.Text.Json;
using LeigodAutoPause.Config;

namespace LeigodAutoPause.Daemon;

/// <summary>
/// 持久化于 <c>session.json</c> 的雷神会话运行态快照，用于跨关机、休眠与突然断电场景追踪“是否尚未确认暂停”。
/// </summary>
internal sealed class SessionState
{
    // 雷神已启动且尚未确认完成暂停；正常运行时落盘为 true，以便在突然断电/蓝屏重启后识别遗留会话。
    public bool ActiveSession { get; set; }
    // 本次雷神会话启动时的 UTC Unix 秒时间戳（0 表示无有效记录）。
    public long SessionStartedAtUnixSeconds { get; set; }
    // 曾持有 Token 但在退出、关机或休眠时因网络异常/超时未暂停成功，下次开机或唤醒后需自动补停。
    public bool PendingAutoPause { get; set; }
    // 无有效 Token 期间在疑似未暂停状态下发生了关机或休眠，下次开机或唤醒后需弹出强提醒。
    public bool PendingReminder { get; set; }
    // 最近一次触发未决状态的事件原因（"shutdown" / "sleep" / "exit" / "power-loss"）；为空表示无待处理原因。
    public string? LastTriggerReason { get; set; }
    // 最近一次触发事件的 UTC Unix 秒时间戳（0 表示尚未触发），用于在开机强提醒中展示经过时长。
    public long LastEventAtUnixSeconds { get; set; }
}

/// <summary>
/// 线程安全的会话运行态持久化管理器：采用临时文件 + 原子覆盖写入 <c>session.json</c>，
/// 避免关机中断或断电导致状态文件损坏。
/// </summary>
internal sealed class SessionGuard
{
    // 状态文件路径，默认指向 %LocalAppData%\LeigodAutoPause\session.json。
    private readonly string _stateFilePath;
    // 串行化后台轮询线程、Win32 关机回调与唤醒恢复任务对状态文件的读写。
    private readonly object _gate = new();

    public SessionGuard(string? stateFilePath = null)
    {
        _stateFilePath = stateFilePath ?? AppPaths.SessionStateFile;
    }

    public string FilePath => _stateFilePath;

    /// <summary>
    /// 从磁盘读取当前会话状态；文件不存在或内容损坏时安全回退为空状态。
    /// </summary>
    public SessionState Load()
    {
        lock (_gate)
        {
            return LoadCore();
        }
    }

    /// <summary>
    /// 记录雷神进入运行态；若此前已有活跃会话且未暂停，则保留原启动时间戳以便准确追溯持续时长。
    /// </summary>
    public void MarkLeigodRunning(DateTimeOffset nowUtc)
    {
        lock (_gate)
        {
            SessionState s = LoadCore();
            if (!s.ActiveSession || s.SessionStartedAtUnixSeconds <= 0)
            {
                s.SessionStartedAtUnixSeconds = nowUtc.ToUnixTimeSeconds();
            }

            s.ActiveSession = true;
            // 雷神重新运行后旧的“开机待补停/提醒”标记交由新一轮运行周期重新接管。
            s.PendingAutoPause = false;
            s.PendingReminder = false;
            s.LastTriggerReason = null;
            s.LastEventAtUnixSeconds = 0;
            SaveCore(s);
        }
    }

    /// <summary>
    /// 确认当前会话已完成暂停或已完成一次强提醒告知，清空全部待处理标记。
    /// </summary>
    public void MarkConfirmedPaused()
    {
        lock (_gate)
        {
            SaveCore(new SessionState());
        }
    }

    /// <summary>
    /// 标记当前有待自动补停任务（用于断网或关机超时导致暂停失败，等待下次开机/唤醒联网补停）。
    /// </summary>
    public void MarkPendingAutoPause(string reason, DateTimeOffset nowUtc)
    {
        lock (_gate)
        {
            SessionState s = LoadCore();
            s.ActiveSession = false;
            s.PendingAutoPause = true;
            s.PendingReminder = false;
            s.LastTriggerReason = reason;
            s.LastEventAtUnixSeconds = nowUtc.ToUnixTimeSeconds();
            SaveCore(s);
        }
    }

    /// <summary>
    /// 标记当前处于无 Token 降级态下的未暂停关机/休眠事件，等待下次开机或唤醒后弹出强提醒。
    /// </summary>
    public void MarkPendingReminder(string reason, DateTimeOffset nowUtc)
    {
        lock (_gate)
        {
            SessionState s = LoadCore();
            s.ActiveSession = false;
            s.PendingAutoPause = false;
            s.PendingReminder = true;
            s.LastTriggerReason = reason;
            s.LastEventAtUnixSeconds = nowUtc.ToUnixTimeSeconds();
            SaveCore(s);
        }
    }

    /// <summary>
    /// 将两个 UTC 时间点之间的间隔格式化为简洁易读的中文描述（如“不到 1 分钟”“12 分钟”“2 小时 15 分钟”“1 天 3 小时”）。
    /// </summary>
    public static string FormatElapsedChinese(DateTimeOffset fromUtc, DateTimeOffset toUtc)
    {
        TimeSpan diff = toUtc - fromUtc;
        if (diff.TotalMinutes < 1)
        {
            return "不到 1 分钟";
        }

        if (diff.TotalHours < 1)
        {
            return $"{(int)Math.Floor(diff.TotalMinutes)} 分钟";
        }

        if (diff.TotalDays < 1)
        {
            int hours = (int)Math.Floor(diff.TotalHours);
            int mins = diff.Minutes;
            return mins > 0 ? $"{hours} 小时 {mins} 分钟" : $"{hours} 小时";
        }

        int days = (int)Math.Floor(diff.TotalDays);
        int remHours = diff.Hours;
        return remHours > 0 ? $"{days} 天 {remHours} 小时" : $"{days} 天";
    }

    // 内部无锁读取逻辑，调用方必须持有 _gate。
    private SessionState LoadCore()
    {
        try
        {
            if (!File.Exists(_stateFilePath))
            {
                return new SessionState();
            }

            string json = File.ReadAllText(_stateFilePath);
            return JsonSerializer.Deserialize(json, AppJsonContext.Default.SessionState) ?? new SessionState();
        }
        catch
        {
            return new SessionState();
        }
    }

    // 内部无锁原子落盘逻辑：先写 .tmp 再覆盖目标，降低断电导致文件半写损坏的概率。
    private void SaveCore(SessionState state)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_stateFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(state, AppJsonContext.Default.SessionState);
            string tmp = _stateFilePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _stateFilePath, overwrite: true);
        }
        catch
        {
            // 状态落盘失败不应反向阻断守护主循环或关机流程。
        }
    }
}
