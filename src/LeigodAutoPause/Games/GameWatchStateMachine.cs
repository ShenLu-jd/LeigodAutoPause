namespace LeigodAutoPause.Games;

/// <summary>
/// 游戏退出监控状态机的运行阶段枚举。
/// </summary>
internal enum GameWatchPhase
{
    // 空闲态：雷神运行中但尚未检测到任何游戏（如挂加速下载或浏览商店），绝不误停。
    Idle,
    // 预热态：刚检测到游戏进程出现，等待稳定运行满 MinPlayDuration（默认 15 秒）以过滤闪退的启动器。
    WarmingUp,
    // 游戏中：已确认至少一款游戏稳定运行中。
    Playing,
    // 宽限倒计时：此前已确认玩过游戏，当前全部游戏进程已退出，等待宽限期（默认 5 分钟）归零后再暂停。
    GraceCountdown
}

/// <summary>
/// 状态机单次推进后的动作指令枚举。
/// </summary>
internal enum GameWatchActionKind
{
    // 无需执行额外动作。
    None,
    // 宽限倒计时归零，应立即执行幂等自动暂停（无 Token 时切换为降级强提醒）。
    TriggerAutoPause
}

/// <summary>
/// 状态机单次轮询返回结果快照。
/// </summary>
/// <param name="Phase">推进后的当前状态阶段。</param>
/// <param name="Action">本轮是否需要触发自动暂停。</param>
/// <param name="SummaryGameName">本轮关联的代表游戏名称（用于日志与通知文案）。</param>
/// <param name="RemainingGrace">处于 <see cref="GameWatchPhase.GraceCountdown"/> 时剩余的宽限时长；其余阶段为 null。</param>
internal sealed record GameWatchTickResult(
    GameWatchPhase Phase,
    GameWatchActionKind Action,
    string? SummaryGameName,
    TimeSpan? RemainingGrace);

/// <summary>
/// 游戏进程退出防误停宽限状态机：
/// <c>Idle -&gt; WarmingUp (≥15s) -&gt; Playing -&gt; GraceCountdown (默认 300s) -&gt; TriggerAutoPause -&gt; Idle</c>。
/// 期间若用户重新打开或切换游戏，立刻取消倒计时并回到 <see cref="GameWatchPhase.Playing"/>。
/// </summary>
internal sealed class GameWatchStateMachine
{
    // 默认最小有效游玩时长：过滤仅闪烁几秒就退出的启动器或更新器。
    public static readonly TimeSpan DefaultMinPlayDuration = TimeSpan.FromSeconds(15);

    // 进入 Playing 状态前要求游戏连续存活的最短时长。
    private readonly TimeSpan _minPlayDuration;
    // 当前阶段状态。
    private GameWatchPhase _phase = GameWatchPhase.Idle;
    // 首次检测到游戏进程的 UTC 时间（用于 WarmingUp 计时）。
    private DateTimeOffset _firstSeenUtc = DateTimeOffset.MinValue;
    // 所有游戏进程退出的 UTC 时间（用于 GraceCountdown 计时）。
    private DateTimeOffset _allExitedUtc = DateTimeOffset.MinValue;
    // 最近一次观察到的活跃游戏显示名。
    private string? _lastSeenGameName;

    public GameWatchStateMachine(TimeSpan? minPlayDuration = null)
    {
        _minPlayDuration = minPlayDuration ?? DefaultMinPlayDuration;
    }

    public GameWatchPhase Phase => _phase;
    public string? LastSeenGameName => _lastSeenGameName;

    /// <summary>
    /// 推进一次状态机（建议每 2 秒调用一次）。
    /// 当 <paramref name="leigodRunning"/> 为 false 时立即重置为 <see cref="GameWatchPhase.Idle"/>，交由一期退出逻辑接管。
    /// </summary>
    public GameWatchTickResult Update(
        bool leigodRunning,
        IReadOnlyList<DetectedGameProcess> activeGames,
        DateTimeOffset nowUtc,
        TimeSpan graceDuration)
    {
        if (!leigodRunning)
        {
            Reset();
            return new GameWatchTickResult(GameWatchPhase.Idle, GameWatchActionKind.None, null, null);
        }

        if (activeGames.Count > 0)
        {
            _lastSeenGameName = activeGames[0].DisplayLabel;

            switch (_phase)
            {
                case GameWatchPhase.Idle:
                    _phase = GameWatchPhase.WarmingUp;
                    _firstSeenUtc = nowUtc;
                    if (_minPlayDuration <= TimeSpan.Zero)
                    {
                        _phase = GameWatchPhase.Playing;
                    }
                    break;

                case GameWatchPhase.WarmingUp:
                    if ((nowUtc - _firstSeenUtc) >= _minPlayDuration)
                    {
                        _phase = GameWatchPhase.Playing;
                    }
                    break;

                case GameWatchPhase.GraceCountdown:
                    // 宽限期内重连或切换至新游戏，立即取消倒计时并恢复 Playing。
                    _phase = GameWatchPhase.Playing;
                    _allExitedUtc = DateTimeOffset.MinValue;
                    break;
            }

            return new GameWatchTickResult(_phase, GameWatchActionKind.None, _lastSeenGameName, null);
        }

        // 当前无任何活跃游戏进程：按既有阶段决定复位、开启倒计时或判定宽限期结束。
        switch (_phase)
        {
            case GameWatchPhase.WarmingUp:
                // 仅短暂出现不足 15 秒，判定为启动器闪烁，直接退回空闲。
                Reset();
                return new GameWatchTickResult(GameWatchPhase.Idle, GameWatchActionKind.None, null, null);

            case GameWatchPhase.Playing:
                _phase = GameWatchPhase.GraceCountdown;
                _allExitedUtc = nowUtc;
                return new GameWatchTickResult(GameWatchPhase.GraceCountdown, GameWatchActionKind.None, _lastSeenGameName, graceDuration);

            case GameWatchPhase.GraceCountdown:
                TimeSpan elapsed = nowUtc - _allExitedUtc;
                TimeSpan remaining = graceDuration - elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    string? gameName = _lastSeenGameName;
                    Reset();
                    return new GameWatchTickResult(GameWatchPhase.Idle, GameWatchActionKind.TriggerAutoPause, gameName, TimeSpan.Zero);
                }
                return new GameWatchTickResult(GameWatchPhase.GraceCountdown, GameWatchActionKind.None, _lastSeenGameName, remaining);

            default:
                return new GameWatchTickResult(GameWatchPhase.Idle, GameWatchActionKind.None, null, null);
        }
    }

    /// <summary>
    /// 清空全部内部状态并回到空闲态（用于雷神退出、关机/休眠或触发暂停后复位）。
    /// </summary>
    public void Reset()
    {
        _phase = GameWatchPhase.Idle;
        _firstSeenUtc = DateTimeOffset.MinValue;
        _allExitedUtc = DateTimeOffset.MinValue;
        _lastSeenGameName = null;
    }
}
