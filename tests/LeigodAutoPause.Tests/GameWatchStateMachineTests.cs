using LeigodAutoPause.Games;
using Xunit;

namespace LeigodAutoPause.Tests;

public sealed class GameWatchStateMachineTests
{
    // 统一测试用默认 5 分钟宽限期。
    private static readonly TimeSpan FiveMinutes = TimeSpan.FromMinutes(5);
    // 统一测试用虚拟活跃游戏样本。
    private static readonly List<DetectedGameProcess> SampleGame =
    [
        new(1234, "r5apex.exe", @"D:\Game\Steam\steamapps\common\Apex\r5apex.exe", "library:Steam", "Apex")
    ];

    /// <summary>
    /// 验证挂加速但未打开任何游戏（如下载更新）时始终处于 Idle，不会误触发暂停。
    /// </summary>
    [Fact]
    public void IdleWithoutGames_NeverTriggersAutoPause()
    {
        GameWatchStateMachine sm = new();
        DateTimeOffset t0 = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

        GameWatchTickResult r1 = sm.Update(true, [], t0, FiveMinutes);
        GameWatchTickResult r2 = sm.Update(true, [], t0.AddMinutes(30), FiveMinutes);

        Assert.Equal(GameWatchPhase.Idle, r1.Phase);
        Assert.Equal(GameWatchActionKind.None, r1.Action);
        Assert.Equal(GameWatchPhase.Idle, r2.Phase);
        Assert.Equal(GameWatchActionKind.None, r2.Action);
    }

    /// <summary>
    /// 验证仅闪现不足 15 秒的进程会被预热期过滤并回到 Idle，不进入宽限倒计时。
    /// </summary>
    [Fact]
    public void BriefLauncherFlashUnder15Seconds_ResetsToIdleWithoutPause()
    {
        GameWatchStateMachine sm = new();
        DateTimeOffset t0 = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

        GameWatchTickResult r1 = sm.Update(true, SampleGame, t0, FiveMinutes);
        GameWatchTickResult r2 = sm.Update(true, SampleGame, t0.AddSeconds(10), FiveMinutes);
        GameWatchTickResult r3 = sm.Update(true, [], t0.AddSeconds(12), FiveMinutes);

        Assert.Equal(GameWatchPhase.WarmingUp, r1.Phase);
        Assert.Equal(GameWatchPhase.WarmingUp, r2.Phase);
        Assert.Equal(GameWatchPhase.Idle, r3.Phase);
        Assert.Equal(GameWatchActionKind.None, r3.Action);
    }

    /// <summary>
    /// 验证游戏稳定运行满 15 秒后全部退出，满 5 分钟宽限期准确触发一次自动暂停并回到 Idle。
    /// </summary>
    [Fact]
    public void GamePlayedAndExited_TriggersAutoPauseAfter5MinuteGrace()
    {
        GameWatchStateMachine sm = new();
        DateTimeOffset t0 = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

        sm.Update(true, SampleGame, t0, FiveMinutes);
        GameWatchTickResult playing = sm.Update(true, SampleGame, t0.AddSeconds(16), FiveMinutes);
        Assert.Equal(GameWatchPhase.Playing, playing.Phase);

        DateTimeOffset exitAt = t0.AddMinutes(10);
        GameWatchTickResult graceStart = sm.Update(true, [], exitAt, FiveMinutes);
        Assert.Equal(GameWatchPhase.GraceCountdown, graceStart.Phase);
        Assert.Equal(GameWatchActionKind.None, graceStart.Action);

        GameWatchTickResult graceMid = sm.Update(true, [], exitAt.AddMinutes(4), FiveMinutes);
        Assert.Equal(GameWatchPhase.GraceCountdown, graceMid.Phase);
        Assert.Equal(GameWatchActionKind.None, graceMid.Action);

        GameWatchTickResult triggered = sm.Update(true, [], exitAt.AddMinutes(5), FiveMinutes);
        Assert.Equal(GameWatchActionKind.TriggerAutoPause, triggered.Action);
        Assert.Equal("Apex", triggered.SummaryGameName);
        Assert.Equal(GameWatchPhase.Idle, triggered.Phase);
    }

    /// <summary>
    /// 验证宽限倒计时期间重连或启动新游戏会立即取消暂停并回到 Playing。
    /// </summary>
    [Fact]
    public void GameReopenedDuringGrace_CancelsPauseAndResumesPlaying()
    {
        GameWatchStateMachine sm = new();
        DateTimeOffset t0 = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

        sm.Update(true, SampleGame, t0, FiveMinutes);
        sm.Update(true, SampleGame, t0.AddSeconds(20), FiveMinutes);
        sm.Update(true, [], t0.AddMinutes(5), FiveMinutes);

        GameWatchTickResult resumed = sm.Update(true, SampleGame, t0.AddMinutes(7), FiveMinutes);
        Assert.Equal(GameWatchPhase.Playing, resumed.Phase);
        Assert.Equal(GameWatchActionKind.None, resumed.Action);
    }

    /// <summary>
    /// 验证宽限期内雷神客户端退出时立即复位为空闲，避免下次启动误触发暂停。
    /// </summary>
    [Fact]
    public void LeigodExitedDuringGrace_ResetsToIdle()
    {
        GameWatchStateMachine sm = new();
        DateTimeOffset t0 = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

        sm.Update(true, SampleGame, t0, FiveMinutes);
        sm.Update(true, SampleGame, t0.AddSeconds(20), FiveMinutes);
        sm.Update(true, [], t0.AddMinutes(2), FiveMinutes);

        GameWatchTickResult reset = sm.Update(false, [], t0.AddMinutes(3), FiveMinutes);
        Assert.Equal(GameWatchPhase.Idle, reset.Phase);
        Assert.Equal(GameWatchActionKind.None, reset.Action);
    }
}
