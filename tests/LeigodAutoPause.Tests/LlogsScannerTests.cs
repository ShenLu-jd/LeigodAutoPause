using System.Text;
using LeigodAutoPause.Leigod;
using LeigodAutoPause.Logging;
using Xunit;

namespace LeigodAutoPause.Tests;

public sealed class LlogsScannerTests : IDisposable
{
    // 每个测试独立创建的临时日志目录，测试结束时自动清理。
    private readonly string _tempDir;

    public LlogsScannerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"leigod-llogs-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    /// <summary>
    /// 验证可以从 HTTP 日志查询参数中正确提取 account_token 及时间戳。
    /// </summary>
    [Fact]
    public void ExtractLatestToken_FromHttpLog_ParsesAccountToken()
    {
        const string fakeToken = "FakeHttpToken_1234567890ABC";
        string httpFile = Path.Combine(_tempDir, "http-2026-12-19.log");
        File.WriteAllText(
            httpFile,
            $"[1001][2026-12-19 16:40:18.622] [info] [post] \"https://api1.leigod.com/client/pause/status?os_type=0&account_token={fakeToken}&foo=1\"{Environment.NewLine}",
            Encoding.UTF8);

        LogTokenHit? hit = LlogsScanner.ExtractLatestToken([_tempDir]);

        Assert.NotNull(hit);
        Assert.Equal(fakeToken, hit.Token);
        Assert.Equal("llogs:http", hit.Source);
    }

    /// <summary>
    /// 验证可以从 Socket 日志的 method=100014 鉴权帧中提取 token。
    /// </summary>
    [Fact]
    public void ExtractLatestToken_FromSocketLog_ParsesMethod100014Token()
    {
        const string fakeToken = "FakeSockToken_9876543210XYZ";
        string sockFile = Path.Combine(_tempDir, "socket-2026-12-19.log");
        File.WriteAllText(
            sockFile,
            $"[1002][2026-12-19 16:39:08.841] [info] [socket]: send message {{\"method\":100014,\"param\":{{\"token\":\"{fakeToken}\"}},\"id\":1}}{Environment.NewLine}",
            Encoding.UTF8);

        LogTokenHit? hit = LlogsScanner.ExtractLatestToken([_tempDir]);

        Assert.NotNull(hit);
        Assert.Equal(fakeToken, hit.Token);
        Assert.Equal("llogs:socket", hit.Source);
    }

    /// <summary>
    /// 验证 HTTP 与 Socket 日志同时存在时，会按行首时间戳挑选较新的 Token。
    /// </summary>
    [Fact]
    public void ExtractLatestToken_PicksNewerTimestampAcrossHttpAndSocket()
    {
        const string olderHttp = "OlderHttpToken_000000000001";
        const string newerSock = "NewerSockToken_000000000002";

        File.WriteAllText(
            Path.Combine(_tempDir, "http-2026-12-19.log"),
            $"[1][2026-12-19 10:00:00.000] [info] \"https://api1.leigod.com/a?account_token={olderHttp}\"{Environment.NewLine}",
            Encoding.UTF8);

        File.WriteAllText(
            Path.Combine(_tempDir, "socket-2026-12-19.log"),
            $"[1][2026-12-19 10:05:00.000] [info] [socket]: send message {{\"method\":100014,\"param\":{{\"token\":\"{newerSock}\"}},\"id\":1}}{Environment.NewLine}",
            Encoding.UTF8);

        LogTokenHit? hit = LlogsScanner.ExtractLatestToken([_tempDir]);

        Assert.NotNull(hit);
        Assert.Equal(newerSock, hit.Token);
        Assert.Equal("llogs:socket", hit.Source);
    }

    /// <summary>
    /// 验证雷神主进程正在以写共享模式占用日志文件时，扫描器依然能够安全只读提取。
    /// </summary>
    [Fact]
    public void ExtractLatestToken_WorksWhileLogFileIsLockedForWriting()
    {
        const string fakeToken = "LockedWriteToken_1234567890";
        string httpFile = Path.Combine(_tempDir, "http-2026-12-19.log");

        using var writer = new FileStream(httpFile, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        byte[] bytes = Encoding.UTF8.GetBytes($"[99][2026-12-19 16:59:08.994] [info] \"https://api1.leigod.com/status?account_token={fakeToken}\"\n");
        writer.Write(bytes);
        writer.Flush();

        LogTokenHit? hit = LlogsScanner.ExtractLatestToken([_tempDir]);

        Assert.NotNull(hit);
        Assert.Equal(fakeToken, hit.Token);
    }

    /// <summary>
    /// 验证 main-*.log 手动暂停检测能正确区分时间边界，避免历史暂停记录屏蔽本次提醒。
    /// </summary>
    [Fact]
    public void HasManualPauseSince_RespectsTimestampBoundary()
    {
        string mainFile = Path.Combine(_tempDir, "main-2026-12-19.log");
        File.WriteAllText(
            mainFile,
            "[4700][2026-12-19 16:08:39.193] [info] ipc handle pause-user-time with [{}]\n",
            Encoding.UTF8);

        Assert.True(LlogsScanner.TryParseLogLineTimestampUtc("[4700][2026-12-19 16:08:39.193] [info]", out DateTimeOffset logUtc));
        Assert.True(LlogsScanner.HasManualPauseSince([_tempDir], logUtc.AddMinutes(-1)));
        Assert.False(LlogsScanner.HasManualPauseSince([_tempDir], logUtc.AddMinutes(5)));
    }

    /// <summary>
    /// 验证 FileLogger.MaskSecrets 能完整打码 27 位雷神 Token 以及 URL/JSON 中的凭据字段。
    /// </summary>
    [Fact]
    public void FileLogger_MaskSecrets_Masks27CharTokenAndQueryParam()
    {
        const string token27 = "AbcdefGhij1234567890KlmnoPQ";
        string maskedQuery = FileLogger.MaskSecrets($"url=https://x/y?account_token={token27}&a=1");
        string maskedJson = FileLogger.MaskSecrets($"{{\"token\":\"{token27}\"}}");

        Assert.DoesNotContain(token27, maskedQuery);
        Assert.DoesNotContain(token27, maskedJson);
        Assert.Contains("****", maskedQuery);
        Assert.Contains("****", maskedJson);
    }

    /// <summary>
    /// 验证超过 130 KB（跨越多个 64 KiB 倒序分块）的日志文件，仍能准确提取跨块行与尾部的最新 Token。
    /// </summary>
    [Fact]
    public void ExtractLatestToken_AcrossMultiple64KbChunks_ParsesLatestAndBoundaryLine()
    {
        LlogsScanner.ClearCacheForTests();
        const string earlyToken = "EarlyChunkToken_1111111111";
        const string boundaryToken = "BoundaryChunkToken_222222222";
        string httpFile = Path.Combine(_tempDir, "http-2026-12-19.log");

        StringBuilder sb = new(160 * 1024);
        sb.Append($"[1][2026-12-19 10:00:00.000] [info] \"https://api1.leigod.com/a?account_token={earlyToken}\"\n");
        // 填充约 70 KiB 噪音行，再写入目标行，随后再填充约 65 KiB 噪音行，确保目标行位于 64 KiB 块边界附近。
        string noiseLine = $"[2][2026-12-19 10:01:00.000] [info] {new string('x', 200)}\n";
        for (int i = 0; i < 300; i++)
        {
            sb.Append(noiseLine);
        }

        sb.Append($"[3][2026-12-19 10:02:00.000] [info] \"https://api1.leigod.com/b?account_token={boundaryToken}&pad={new string('z', 256)}\"\n");
        for (int i = 0; i < 290; i++)
        {
            sb.Append(noiseLine);
        }

        File.WriteAllText(httpFile, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        LogTokenHit? hit = LlogsScanner.ExtractLatestToken([_tempDir]);

        Assert.NotNull(hit);
        Assert.Equal(boundaryToken, hit.Token);
        Assert.Equal("llogs:http", hit.Source);
    }

    /// <summary>
    /// 验证日志文件追加新 Token 后，元数据缓存（长度 + 修改时间）会自动失效并提取到最新值。
    /// </summary>
    [Fact]
    public void ExtractLatestToken_InvalidatesMetadataCacheOnAppend()
    {
        LlogsScanner.ClearCacheForTests();
        const string firstToken = "FirstCachedToken_1234567890";
        const string secondToken = "SecondFreshToken_9876543210";
        string httpFile = Path.Combine(_tempDir, "http-2026-12-19.log");

        File.WriteAllText(
            httpFile,
            $"[10][2026-12-19 11:00:00.000] [info] \"https://api1.leigod.com/a?account_token={firstToken}\"\n",
            Encoding.UTF8);

        LogTokenHit? hit1 = LlogsScanner.ExtractLatestToken([_tempDir]);
        Assert.NotNull(hit1);
        Assert.Equal(firstToken, hit1.Token);

        File.AppendAllText(
            httpFile,
            $"[10][2026-12-19 11:05:00.000] [info] \"https://api1.leigod.com/a?account_token={secondToken}\"\n",
            Encoding.UTF8);

        LogTokenHit? hit2 = LlogsScanner.ExtractLatestToken([_tempDir]);
        Assert.NotNull(hit2);
        Assert.Equal(secondToken, hit2.Token);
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
