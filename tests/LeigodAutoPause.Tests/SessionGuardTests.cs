using LeigodAutoPause.Daemon;
using Xunit;

namespace LeigodAutoPause.Tests;

public sealed class SessionGuardTests : IDisposable
{
    // 独立的临时状态文件，避免污染当前用户的 %LocalAppData%\LeigodAutoPause\session.json。
    private readonly string _tempDir;
    private readonly string _stateFile;

    public SessionGuardTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"leigod-session-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _stateFile = Path.Combine(_tempDir, "session.json");
    }

    /// <summary>
    /// 验证雷神启动标记与确认暂停清理的完整读写往返。
    /// </summary>
    [Fact]
    public void MarkLeigodRunning_AndConfirmedPaused_RoundTripsCleanly()
    {
        var guard = new SessionGuard(_stateFile);
        DateTimeOffset start = DateTimeOffset.UtcNow;

        guard.MarkLeigodRunning(start);
        SessionState running = guard.Load();
        Assert.True(running.ActiveSession);
        Assert.Equal(start.ToUnixTimeSeconds(), running.SessionStartedAtUnixSeconds);
        Assert.False(running.PendingAutoPause);
        Assert.False(running.PendingReminder);

        guard.MarkConfirmedPaused();
        SessionState cleared = guard.Load();
        Assert.False(cleared.ActiveSession);
        Assert.False(cleared.PendingAutoPause);
        Assert.False(cleared.PendingReminder);
        Assert.Null(cleared.LastTriggerReason);
    }

    /// <summary>
    /// 验证待自动补停与待开机强提醒状态可在新建 SessionGuard 实例间持久化保留。
    /// </summary>
    [Fact]
    public void MarkPendingAutoPause_AndPendingReminder_PersistAcrossReload()
    {
        var writer = new SessionGuard(_stateFile);
        DateTimeOffset t1 = DateTimeOffset.UtcNow;

        writer.MarkPendingAutoPause("shutdown", t1);
        SessionState s1 = new SessionGuard(_stateFile).Load();
        Assert.True(s1.PendingAutoPause);
        Assert.False(s1.PendingReminder);
        Assert.Equal("shutdown", s1.LastTriggerReason);
        Assert.Equal(t1.ToUnixTimeSeconds(), s1.LastEventAtUnixSeconds);

        DateTimeOffset t2 = t1.AddMinutes(3);
        writer.MarkPendingReminder("sleep", t2);
        SessionState s2 = new SessionGuard(_stateFile).Load();
        Assert.False(s2.PendingAutoPause);
        Assert.True(s2.PendingReminder);
        Assert.Equal("sleep", s2.LastTriggerReason);
        Assert.Equal(t2.ToUnixTimeSeconds(), s2.LastEventAtUnixSeconds);
    }

    /// <summary>
    /// 验证中文耗时文案覆盖不足 1 分钟、分钟、小时与天四个量级。
    /// </summary>
    [Fact]
    public void FormatElapsedChinese_FormatsMinutesHoursAndDays()
    {
        DateTimeOffset baseTime = new(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);

        Assert.Equal("不到 1 分钟", SessionGuard.FormatElapsedChinese(baseTime, baseTime.AddSeconds(30)));
        Assert.Equal("12 分钟", SessionGuard.FormatElapsedChinese(baseTime, baseTime.AddMinutes(12)));
        Assert.Equal("2 小时 15 分钟", SessionGuard.FormatElapsedChinese(baseTime, baseTime.AddHours(2).AddMinutes(15)));
        Assert.Equal("1 天 3 小时", SessionGuard.FormatElapsedChinese(baseTime, baseTime.AddDays(1).AddHours(3)));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // 测试清理失败不影响断言结果。
        }
    }
}
