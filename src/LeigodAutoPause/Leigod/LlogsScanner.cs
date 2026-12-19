using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LeigodAutoPause.Leigod;

/// <summary>
/// 从雷神官方滚动日志中提取到的一条有效 Token 命中记录。
/// </summary>
/// <param name="Token">原始 <c>account_token</c> 字符串（仅存于内存并加密写入 DPAPI，禁止写入日志或终端）。</param>
/// <param name="Source">命中的日志源标识（<c>llogs:http</c>、<c>llogs:socket</c> 或 <c>llogs:main</c>）。</param>
/// <param name="TimestampUtc">命中日志行对应的 UTC 时间戳（若行首无时间戳则回退至文件最后写入时间）。</param>
/// <param name="FilePath">命中来源日志文件的绝对路径。</param>
internal sealed record LogTokenHit(string Token, string Source, DateTimeOffset TimestampUtc, string FilePath);

/// <summary>
/// 从 <c>main-*.log</c> 的 <c>notify [accelerating-status-change]</c> 记录解析出的最新加速状态快照。
/// </summary>
/// <param name="IsAccelerating">当前是否处于雷神加速运行中（<c>status == "running"</c>）。</param>
/// <param name="GameId">雷神侧游戏 ID 字符串；无事件或关闭时可能为 null。</param>
/// <param name="GameName">雷神侧游戏中文名称；无事件或关闭时可能为 null。</param>
/// <param name="TimestampUtc">该状态记录对应的 UTC 时间戳。</param>
internal sealed record AccelerationStatusSnapshot(bool IsAccelerating, string? GameId, string? GameName, DateTimeOffset TimestampUtc);

/// <summary>
/// 雷神官方日志目录的只读健康检查摘要（绝不包含真实 Token 内容）。
/// </summary>
/// <param name="ExistingDirs">本机实际存在的候选日志目录列表。</param>
/// <param name="HttpLogCount">跨目录统计到的 <c>http-*.log</c> 文件数量。</param>
/// <param name="SocketLogCount">跨目录统计到的 <c>socket-*.log</c> 文件数量。</param>
/// <param name="MainLogCount">跨目录统计到的 <c>main-*.log</c> 文件数量。</param>
/// <param name="HasDetectableToken">当前日志中是否仍可提取到未脱敏的有效 Token。</param>
/// <param name="LatestTokenSource">最新命中的日志源标识；未命中时为 null。</param>
/// <param name="LatestTokenTimeUtc">最新命中记录的 UTC 时间戳；未命中时为 null。</param>
internal sealed record LlogsHealthSummary(
    IReadOnlyList<string> ExistingDirs,
    int HttpLogCount,
    int SocketLogCount,
    int MainLogCount,
    bool HasDetectableToken,
    string? LatestTokenSource,
    DateTimeOffset? LatestTokenTimeUtc);

/// <summary>
/// 零入侵雷神官方日志只读扫描器：
/// 通过共享读写句柄安全读取 <c>http-*.log</c>、<c>socket-*.log</c> 与 <c>main-*.log</c>，
/// 绝不修改客户端文件、也不阻塞雷神持续写入日志。
/// </summary>
internal static partial class LlogsScanner
{
    // 每类日志文件最多向后检查的最新文件数，兼顾跨日切换与扫描性能。
    private const int MaxFilesPerKind = 6;
    // 单文件最大尾读字节数（4 MiB），避免超大日志造成瞬间内存峰值。
    private const long MaxTailBytes = 4 * 1024 * 1024;
    // 倒序分块读取的单块大小（64 KiB），严格低于 85 KiB 大对象堆（LOH）门槛以消除 LOH 分配。
    private const int ReverseChunkSizeBytes = 64 * 1024;
    // 跨块拼接单行残片的最大字节上限（256 KiB），防止极端畸形超长无换行日志撑爆内存。
    private const int MaxCarryLineBytes = 256 * 1024;
    // 单文件 Token 扫描元数据缓存容量上限，防止长期运行后字典无限增长。
    private const int MaxTokenFileCacheEntries = 128;
    // 针对原始 UTF-8 字节行的零分配预过滤委托：仅在返回 true 时才将字节解码为托管 string。
    private delegate bool RawLinePredicate(ReadOnlySpan<byte> utf8Line);
    // 合法 account_token 的保守字符长度区间（实测 PC 端为 27 位，预留升级余量）。
    private const int MinTokenLength = 16;
    private const int MaxTokenLength = 128;
    // main-*.log 中记录用户手动点击或客户端执行暂停的固定日志关键字。
    private const string ManualPauseKeyword = "ipc handle pause-user-time";
    // main-*.log 中记录加速状态变更通知的固定日志关键字。
    private const string AccStatusNotifyKeyword = "notify [accelerating-status-change]";
    // main-*.log 中记录客户端主进程销毁退出的固定日志关键字。
    private const string HandleDestroyKeyword = "handle destroy";

    // 日志文件元数据快照（字节长度与最后写入 UTC 时间）。
    private readonly record struct LogFileMeta(string Path, long Length, DateTime LastWriteUtc);

    // 单个日志文件在特定长度与修改时间下的最新 Token 缓存项（未命中时 Hit 为 null）。
    private readonly record struct TokenFileCacheEntry(long Length, long LastWriteTicksUtc, LogTokenHit? Hit);

    // 保护 TokenFileCache 并发读写的锁对象。
    private static readonly object TokenFileCacheGate = new();
    // 键为 "{sourceName}|{filePath}"，用于跳过未发生大小与修改时间变化的日志文件。
    private static readonly Dictionary<string, TokenFileCacheEntry> TokenFileCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 清空日志文件元数据缓存（仅供单元测试隔离状态使用）。
    /// </summary>
    internal static void ClearCacheForTests()
    {
        lock (TokenFileCacheGate)
        {
            TokenFileCache.Clear();
        }
    }

    /// <summary>
    /// 扫描所有候选日志目录中的 <c>http-*.log</c>、<c>socket-*.log</c> 与 <c>main-*.log</c>（作为第 3 备份源），
    /// 返回时间戳最新的一条有效 Token 命中记录；全部缺失或已被脱敏时返回 null。
    /// </summary>
    public static LogTokenHit? ExtractLatestToken(IEnumerable<string> llogsDirs)
    {
        List<string> dirs = llogsDirs.Where(Directory.Exists).ToList();
        if (dirs.Count == 0)
        {
            return null;
        }

        // 分别从 HTTP、Socket 与 Main 三路日志提取各自最新的一条记录，再按时间戳择新。
        // 每路均先在原始 UTF-8 字节层做 SIMD/ASCII 零分配过滤，不匹配的行绝不调用 UTF8.GetString。
        LogTokenHit? bestHttp = ScanLatestInPattern(
            dirs,
            "http-*.log",
            "llogs:http",
            static line => ContainsAsciiIgnoreCase(line, "account_token="u8),
            TryExtractHttpToken);
        LogTokenHit? bestSocket = ScanLatestInPattern(
            dirs,
            "socket-*.log",
            "llogs:socket",
            static line => line.IndexOf("100014"u8) >= 0,
            TryExtractSocketToken);
        LogTokenHit? bestMain = ScanLatestInPattern(
            dirs,
            "main-*.log",
            "llogs:main",
            static line => ContainsAsciiIgnoreCase(line, "account_token"u8),
            TryExtractMainToken);

        LogTokenHit? best = bestHttp;
        if (bestSocket is not null && (best is null || bestSocket.TimestampUtc > best.TimestampUtc))
        {
            best = bestSocket;
        }

        if (bestMain is not null && (best is null || bestMain.TimestampUtc > best.TimestampUtc))
        {
            best = bestMain;
        }

        return best;
    }

    /// <summary>
    /// 从最新的 <c>main-*.log</c> 中倒序分块解析雷神当前加速状态与游戏名称（无需解密 SDK 文件，命中即停）。
    /// 若在状态事件之前先遇到 <c>handle destroy</c>，说明客户端已退出，返回 <see cref="AccelerationStatusSnapshot.IsAccelerating"/> 为 false。
    /// </summary>
    public static AccelerationStatusSnapshot? GetLatestAccelerationStatus(IEnumerable<string> llogsDirs)
    {
        List<LogFileMeta> files = EnumerateNewestFiles(llogsDirs, "main-*.log", MaxFilesPerKind);
        foreach (LogFileMeta meta in files)
        {
            DateTimeOffset fileWriteUtc = new(meta.LastWriteUtc, TimeSpan.Zero);
            AccelerationStatusSnapshot? resolved = null;

            ForEachTailLineReverse(
                meta.Path,
                minScanOffset: 0,
                static rawLine => ContainsAsciiIgnoreCase(rawLine, "accelerating-status-change"u8) ||
                                  ContainsAsciiIgnoreCase(rawLine, "handle destroy"u8),
                line =>
            {
                if (line.Contains(HandleDestroyKeyword, StringComparison.OrdinalIgnoreCase))
                {
                    DateTimeOffset destroyUtc = TryParseLogLineTimestampUtc(line, out DateTimeOffset parsedDestroy)
                        ? parsedDestroy
                        : fileWriteUtc;
                    resolved = new AccelerationStatusSnapshot(false, null, null, destroyUtc);
                    return true;
                }

                int idx = line.IndexOf(AccStatusNotifyKeyword, StringComparison.OrdinalIgnoreCase);
                if (idx < 0)
                {
                    return false;
                }

                int jsonStart = line.IndexOf('{', idx + AccStatusNotifyKeyword.Length);
                if (jsonStart < 0)
                {
                    return false;
                }

                DateTimeOffset tsUtc = TryParseLogLineTimestampUtc(line, out DateTimeOffset parsedTs)
                    ? parsedTs
                    : fileWriteUtc;

                try
                {
                    using JsonDocument doc = JsonDocument.Parse(line[jsonStart..]);
                    JsonElement root = doc.RootElement;
                    string status = root.TryGetProperty("status", out JsonElement statusEl)
                        ? statusEl.GetString() ?? string.Empty
                        : string.Empty;

                    // before-start 属于启动过渡态，跳过继续向前查找明确状态或等下一轮变为 running。
                    if (string.Equals(status, "before-start", StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }

                    bool isRunning = string.Equals(status, "running", StringComparison.OrdinalIgnoreCase);
                    string? gameId = root.TryGetProperty("id", out JsonElement idEl)
                        ? idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt64().ToString(CultureInfo.InvariantCulture) : idEl.GetString()
                        : null;
                    string? gameName = null;
                    if (root.TryGetProperty("option", out JsonElement optEl) && optEl.ValueKind == JsonValueKind.Object)
                    {
                        if (optEl.TryGetProperty("game_name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String)
                        {
                            gameName = nameEl.GetString();
                        }

                        if (string.IsNullOrWhiteSpace(gameId) && optEl.TryGetProperty("game_id", out JsonElement optIdEl))
                        {
                            gameId = optIdEl.ValueKind == JsonValueKind.Number
                                ? optIdEl.GetInt64().ToString(CultureInfo.InvariantCulture)
                                : optIdEl.GetString();
                        }
                    }

                    resolved = new AccelerationStatusSnapshot(isRunning, gameId, gameName, tsUtc);
                    return true;
                }
                catch
                {
                    // 单行 JSON 不完整或结构改版时忽略该行并继续向前扫描。
                    return false;
                }
            });

            if (resolved is not null)
            {
                return resolved;
            }
        }

        return null;
    }

    /// <summary>
    /// 检查 <c>main-*.log</c> 中在指定 UTC 时间之后（含 2 秒时钟容差）是否出现过 <c>ipc handle pause-user-time</c>。
    /// 采用倒序分块流式读取并命中即停，用于降级提醒模式下避免“用户已手动暂停却仍误弹忘关提醒”。
    /// </summary>
    public static bool HasManualPauseSince(IEnumerable<string> llogsDirs, DateTimeOffset sinceUtc)
    {
        DateTimeOffset threshold = sinceUtc.AddSeconds(-2);
        DateTimeOffset fileCutoff = sinceUtc.AddMinutes(-2);
        List<LogFileMeta> files = EnumerateNewestFiles(llogsDirs, "main-*.log", MaxFilesPerKind);

        foreach (LogFileMeta meta in files)
        {
            DateTimeOffset fileWriteUtc = new(meta.LastWriteUtc, TimeSpan.Zero);

            // 文件最后修改时间明显早于检查起点（留 2 分钟余量防文件系统时间戳粒度偏差）时直接跳过。
            if (fileWriteUtc < fileCutoff)
            {
                continue;
            }

            bool found = false;
            ForEachTailLineReverse(
                meta.Path,
                minScanOffset: 0,
                static rawLine => ContainsAsciiIgnoreCase(rawLine, "pause-user-time"u8),
                line =>
            {
                if (!line.Contains(ManualPauseKeyword, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (TryParseLogLineTimestampUtc(line, out DateTimeOffset lineUtc))
                {
                    if (lineUtc >= threshold)
                    {
                        found = true;
                        return true;
                    }
                }
                else if (fileWriteUtc >= threshold)
                {
                    found = true;
                    return true;
                }

                return false;
            });

            if (found)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 统计各候选日志目录下的官方日志文件数量，并探测当前是否能提取到未脱敏 Token（不返回明文）。
    /// </summary>
    public static LlogsHealthSummary InspectHealth(IEnumerable<string> llogsDirs)
    {
        List<string> existing = llogsDirs.Where(Directory.Exists).ToList();
        int httpCount = CountFiles(existing, "http-*.log");
        int socketCount = CountFiles(existing, "socket-*.log");
        int mainCount = CountFiles(existing, "main-*.log");

        LogTokenHit? hit = ExtractLatestToken(existing);
        return new LlogsHealthSummary(
            existing,
            httpCount,
            socketCount,
            mainCount,
            hit is not null,
            hit?.Source,
            hit?.TimestampUtc);
    }

    /// <summary>
    /// 从雷神官方日志行首提取本地时间并转换为 UTC。
    /// 示例："[13428][2026-12-19 16:49:08.853] [info] ..." -> 对应 UTC 时间，返回 true。
    /// </summary>
    internal static bool TryParseLogLineTimestampUtc(string line, out DateTimeOffset utc)
    {
        utc = default;
        if (string.IsNullOrEmpty(line))
        {
            return false;
        }

        Match m = LineTimestampRegex().Match(line);
        if (!m.Success)
        {
            return false;
        }

        if (!DateTime.TryParseExact(
                m.Groups[1].Value,
                "yyyy-MM-dd HH:mm:ss.fff",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal,
                out DateTime localTime))
        {
            return false;
        }

        utc = new DateTimeOffset(localTime).ToUniversalTime();
        return true;
    }

    /// <summary>
    /// 遍历某类日志文件（按最新写入倒序），结合文件元数据缓存、追加写增量尾扫、字节级零分配过滤与早停策略，
    /// 找出时间戳最新的一条 Token 命中记录。
    /// </summary>
    private static LogTokenHit? ScanLatestInPattern(
        IReadOnlyList<string> dirs,
        string searchPattern,
        string sourceName,
        RawLinePredicate rawLineFilter,
        Func<string, string?> extractor)
    {
        LogTokenHit? best = null;
        List<LogFileMeta> files = EnumerateNewestFiles(dirs, searchPattern, MaxFilesPerKind);

        foreach (LogFileMeta meta in files)
        {
            DateTimeOffset fileWriteUtc = new(meta.LastWriteUtc, TimeSpan.Zero);

            // 文件列表已按最后写入时间倒序排列；若当前文件明显早于已命中的最新记录（留 2 分钟时钟余量），直接早停。
            if (best is not null && fileWriteUtc < best.TimestampUtc.AddMinutes(-2))
            {
                break;
            }

            string cacheKey = $"{sourceName}|{meta.Path}";
            long writeTicks = meta.LastWriteUtc.Ticks;
            TokenFileCacheEntry cachedEntry = default;
            bool hasEntry = false;

            lock (TokenFileCacheGate)
            {
                hasEntry = TokenFileCache.TryGetValue(cacheKey, out cachedEntry);
            }

            // 完全未变化：直接复用缓存结果，零磁盘 I/O 与零内存分配。
            if (hasEntry && cachedEntry.Length == meta.Length && cachedEntry.LastWriteTicksUtc == writeTicks)
            {
                if (cachedEntry.Hit is not null && (best is null || cachedEntry.Hit.TimestampUtc > best.TimestampUtc))
                {
                    best = cachedEntry.Hit;
                }

                continue;
            }

            // 典型的滚动日志追加场景：仅增量倒序扫描新增尾部（向前留 64 KiB 重叠以覆盖实测最大 35,720 字节单行跨界）。
            // 若文件被截断重建或同长改写，则回退为全量扫描（minScanOffset = 0）。
            bool isAppendOnly = hasEntry && meta.Length > cachedEntry.Length;
            long minScanOffset = isAppendOnly ? Math.Max(0L, cachedEntry.Length - ReverseChunkSizeBytes) : 0L;
            LogTokenHit? newHit = null;

            ForEachTailLineReverse(meta.Path, minScanOffset, rawLineFilter, line =>
            {
                string? token = extractor(line);
                if (token is null)
                {
                    return false;
                }

                DateTimeOffset tsUtc = TryParseLogLineTimestampUtc(line, out DateTimeOffset parsed)
                    ? parsed
                    : fileWriteUtc;
                newHit = new LogTokenHit(token, sourceName, tsUtc, meta.Path);
                return true;
            });

            // 增量尾扫未命中新 Token 时保留历史命中记录；全量扫描则以本次结果为准。
            LogTokenHit? fileHit = newHit ?? (isAppendOnly ? cachedEntry.Hit : null);

            lock (TokenFileCacheGate)
            {
                if (TokenFileCache.Count >= MaxTokenFileCacheEntries && !TokenFileCache.ContainsKey(cacheKey))
                {
                    TokenFileCache.Clear();
                }

                TokenFileCache[cacheKey] = new TokenFileCacheEntry(meta.Length, writeTicks, fileHit);
            }

            if (fileHit is not null && (best is null || fileHit.TimestampUtc > best.TimestampUtc))
            {
                best = fileHit;
            }
        }

        return best;
    }

    // 从 HTTP 日志 URL 查询参数中提取 account_token；自动做 URL 解码并过滤脱敏占位符。
    private static string? TryExtractHttpToken(string line)
    {
        if (!line.Contains("account_token=", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        Match m = HttpTokenRegex().Match(line);
        if (!m.Success)
        {
            return null;
        }

        string candidate;
        try
        {
            candidate = Uri.UnescapeDataString(m.Groups[1].Value).Trim();
        }
        catch
        {
            candidate = m.Groups[1].Value.Trim();
        }

        return IsPlausibleToken(candidate) ? candidate : null;
    }

    // 从 Socket 日志的 method=100014 鉴权帧中提取 token 字段。
    private static string? TryExtractSocketToken(string line)
    {
        if (!line.Contains("100014", StringComparison.Ordinal))
        {
            return null;
        }

        Match m = SocketTokenRegex().Match(line);
        if (!m.Success)
        {
            return null;
        }

        string candidate = m.Groups[1].Value.Trim();
        return IsPlausibleToken(candidate) ? candidate : null;
    }

    // 从 main-*.log 的 accelerating-status-change 通知 JSON 中提取 account_token（第 3 备份源）。
    private static string? TryExtractMainToken(string line)
    {
        if (!line.Contains(AccStatusNotifyKeyword, StringComparison.OrdinalIgnoreCase) ||
            !line.Contains("\"account_token\"", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        Match m = MainAccountTokenRegex().Match(line);
        if (!m.Success)
        {
            return null;
        }

        string candidate = m.Groups[1].Value.Trim();
        return IsPlausibleToken(candidate) ? candidate : null;
    }

    // 过滤明显无效或已被官方/日志器脱敏的占位字符串（如长度异常、含空白、星号或 REDACTED）。
    private static bool IsPlausibleToken(string value)
    {
        if (value.Length is < MinTokenLength or > MaxTokenLength)
        {
            return false;
        }

        if (value.Contains('*') ||
            value.Contains("REDACTED", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("null", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (char c in value)
        {
            if (char.IsWhiteSpace(c))
            {
                return false;
            }
        }

        return true;
    }

    // 跨多个候选目录枚举匹配文件，单次读取 FileInfo 的长度与最后写入时间并按修改时间倒序截断。
    private static List<LogFileMeta> EnumerateNewestFiles(IEnumerable<string> dirs, string pattern, int limit)
    {
        List<LogFileMeta> items = new();
        foreach (string dir in dirs)
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            try
            {
                foreach (string file in Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        FileInfo info = new(file);
                        if (!info.Exists)
                        {
                            continue;
                        }

                        items.Add(new LogFileMeta(info.FullName, info.Length, info.LastWriteTimeUtc));
                    }
                    catch
                    {
                        // 忽略扫描瞬间被滚动删除的文件。
                    }
                }
            }
            catch
            {
                // 忽略无权限访问的目录。
            }
        }

        items.Sort((a, b) => b.LastWriteUtc.CompareTo(a.LastWriteUtc));
        if (items.Count > limit)
        {
            items.RemoveRange(limit, items.Count - limit);
        }

        return items;
    }

    // 统计多个目录下符合通配符的文件总数，跳过不可访问目录。
    private static int CountFiles(IEnumerable<string> dirs, string pattern)
    {
        int total = 0;
        foreach (string dir in dirs)
        {
            try
            {
                total += Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly).Count();
            }
            catch
            {
                // 忽略单目录枚举失败。
            }
        }
        return total;
    }

    /// <summary>
    /// 使用 <see cref="FileShare.ReadWrite"/> 与 <see cref="FileShare.Delete"/> 共享模式，
    /// 通过双 64 KiB 租用缓冲区从文件尾部向前倒序扫描至 <paramref name="minScanOffset"/>（同时受 <see cref="MaxTailBytes"/> 限制）。
    /// 每行先经 <paramref name="rawLineFilter"/> 在原始 UTF-8 字节层预过滤，仅命中行才解码为托管字符串；
    /// 回调 <paramref name="onLine"/> 返回 true 时立即停止读取。
    /// </summary>
    private static void ForEachTailLineReverse(
        string filePath,
        long minScanOffset,
        RawLinePredicate? rawLineFilter,
        Func<string, bool> onLine)
    {
        byte[] chunk = ArrayPool<byte>.Shared.Rent(ReverseChunkSizeBytes);
        byte[] carryBuf = ArrayPool<byte>.Shared.Rent(ReverseChunkSizeBytes);
        int carryLen = 0;

        try
        {
            // 第一阶段：以共享只读方式打开文件，确保不阻断雷神写入或滚动轮转。
            using FileStream fs = new(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096);

            long fileLength = fs.Length;
            if (fileLength <= 0)
            {
                return;
            }

            long tailWindowFloor = Math.Max(0L, fileLength - MaxTailBytes);
            long minPos = Math.Clamp(minScanOffset, tailWindowFloor, fileLength);
            long pos = fileLength;

            // 第二阶段：从文件末尾逐块向前 Seek 读取，按换行符 0x0A 逆序切分完整文本行，全程零 new byte[] 分配。
            while (pos > minPos)
            {
                int toRead = (int)Math.Min(ReverseChunkSizeBytes, pos - minPos);
                pos -= toRead;
                fs.Seek(pos, SeekOrigin.Begin);

                int bytesRead = ReadExactUpTo(fs, chunk.AsSpan(0, toRead));
                if (bytesRead <= 0)
                {
                    break;
                }

                int segEnd = bytesRead;
                for (int i = bytesRead - 1; i >= 0; i--)
                {
                    if (chunk[i] != (byte)'\n')
                    {
                        continue;
                    }

                    int segStart = i + 1;
                    bool isFileStartLine = pos == 0 && segStart == 0;
                    bool shouldStop = TryEmitCombinedLine(
                        chunk.AsSpan(segStart, segEnd - segStart),
                        carryBuf.AsSpan(0, carryLen),
                        isFileStartLine,
                        rawLineFilter,
                        onLine);
                    carryLen = 0;
                    segEnd = i;

                    if (shouldStop)
                    {
                        return;
                    }
                }

                // 将当前块开头尚未遇到换行符的字节前置复制到复用的 carryBuf，等待与上一块末尾合并。
                if (segEnd > 0)
                {
                    ReadOnlySpan<byte> prefix = chunk.AsSpan(0, segEnd);
                    int needed = prefix.Length + carryLen;
                    if (needed > MaxCarryLineBytes)
                    {
                        // 极端超长无换行内容直接丢弃残片，防止持续堆积占用内存。
                        carryLen = 0;
                    }
                    else
                    {
                        if (needed > carryBuf.Length)
                        {
                            byte[] grown = ArrayPool<byte>.Shared.Rent(needed);
                            carryBuf.AsSpan(0, carryLen).CopyTo(grown.AsSpan(prefix.Length));
                            ArrayPool<byte>.Shared.Return(carryBuf);
                            carryBuf = grown;
                        }
                        else if (carryLen > 0)
                        {
                            carryBuf.AsSpan(0, carryLen).CopyTo(carryBuf.AsSpan(prefix.Length));
                        }

                        prefix.CopyTo(carryBuf);
                        carryLen = needed;
                    }
                }
            }

            // 第三阶段：仅当回溯抵达文件绝对起始偏移 0 时才输出首行；否则丢弃扫描窗口头部截断残片。
            if (minPos == 0 && carryLen > 0)
            {
                _ = TryEmitCombinedLine(carryBuf.AsSpan(0, carryLen), [], stripUtf8Bom: true, rawLineFilter, onLine);
            }
        }
        catch
        {
            // 单文件被轮转删除或暂时不可读时静默跳过。
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
            ArrayPool<byte>.Shared.Return(carryBuf);
        }
    }

    // 在单次 Seek 后循环读取直至填满目标 Span 或遇到 EOF，正确处理底层文件流的短读。
    private static int ReadExactUpTo(FileStream fs, Span<byte> destination)
    {
        int totalRead = 0;
        while (totalRead < destination.Length)
        {
            int n = fs.Read(destination[totalRead..]);
            if (n <= 0)
            {
                break;
            }

            totalRead += n;
        }

        return totalRead;
    }

    // 先在原始 UTF-8 字节层做零分配过滤；仅当命中过滤条件时才解码为 string 并调用 onLine。
    // 返回 true 表示上层已命中目标并请求立即停止扫描。
    private static bool TryEmitCombinedLine(
        ReadOnlySpan<byte> head,
        ReadOnlySpan<byte> tail,
        bool stripUtf8Bom,
        RawLinePredicate? rawLineFilter,
        Func<string, bool> onLine)
    {
        int totalLen = head.Length + tail.Length;
        if (totalLen == 0)
        {
            return false;
        }

        // 无跨块拼接时直接基于 Span 原地过滤与按需解码，零额外字节拷贝。
        if (tail.Length == 0)
        {
            ReadOnlySpan<byte> slice = TrimBomAndTrailingCr(head, stripUtf8Bom);
            if (slice.IsEmpty || (rawLineFilter is not null && !rawLineFilter(slice)))
            {
                return false;
            }

            return onLine(Encoding.UTF8.GetString(slice));
        }

        byte[]? rented = null;
        try
        {
            Span<byte> buffer = totalLen <= 1024
                ? stackalloc byte[totalLen]
                : (rented = ArrayPool<byte>.Shared.Rent(totalLen)).AsSpan(0, totalLen);

            head.CopyTo(buffer);
            tail.CopyTo(buffer[head.Length..]);
            ReadOnlySpan<byte> slice = TrimBomAndTrailingCr(buffer, stripUtf8Bom);
            if (slice.IsEmpty || (rawLineFilter is not null && !rawLineFilter(slice)))
            {
                return false;
            }

            return onLine(Encoding.UTF8.GetString(slice));
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    // 零分配 ASCII 忽略大小写子串查找：利用 SIMD IndexOfAny 快速定位首字节，再按位折叠比对剩余字符。
    // 前置约束：asciiNeedle 必须为纯小写或非字母 ASCII 字节序列（例如 "account_token="u8）。
    private static bool ContainsAsciiIgnoreCase(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> asciiNeedle)
    {
        int needleLen = asciiNeedle.Length;
        if (needleLen == 0)
        {
            return true;
        }

        if (haystack.Length < needleLen)
        {
            return false;
        }

        byte firstLower = asciiNeedle[0];
        bool firstIsLetter = firstLower is >= (byte)'a' and <= (byte)'z';
        byte firstUpper = firstIsLetter ? (byte)(firstLower & 0xDF) : firstLower;

        int searchOffset = 0;
        int lastStart = haystack.Length - needleLen;
        while (searchOffset <= lastStart)
        {
            ReadOnlySpan<byte> window = haystack[searchOffset..(lastStart + 1)];
            int relIdx = firstIsLetter
                ? window.IndexOfAny(firstLower, firstUpper)
                : window.IndexOf(firstLower);
            if (relIdx < 0)
            {
                return false;
            }

            int start = searchOffset + relIdx;
            bool matched = true;
            for (int j = 1; j < needleLen; j++)
            {
                byte expected = asciiNeedle[j];
                byte actual = haystack[start + j];
                if (expected is >= (byte)'a' and <= (byte)'z')
                {
                    if ((byte)(actual | 0x20) != expected)
                    {
                        matched = false;
                        break;
                    }
                }
                else if (actual != expected)
                {
                    matched = false;
                    break;
                }
            }

            if (matched)
            {
                return true;
            }

            searchOffset = start + 1;
        }

        return false;
    }

    // 去除可选的文件首部 UTF-8 BOM（EF BB BF）与末尾回车符 '\r'。
    private static ReadOnlySpan<byte> TrimBomAndTrailingCr(ReadOnlySpan<byte> span, bool stripUtf8Bom)
    {
        if (stripUtf8Bom && span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
        {
            span = span[3..];
        }

        while (!span.IsEmpty && span[^1] == (byte)'\r')
        {
            span = span[..^1];
        }

        return span;
    }

    // 匹配日志行首 [PID][yyyy-MM-dd HH:mm:ss.fff] 时间前缀。
    // 示例："[4700][2026-12-19 16:08:37.237] [info] ..." -> 捕获组 1 为 "2026-12-19 16:08:37.237"。
    [GeneratedRegex(@"^\[\d+\]\[(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3})\]")]
    private static partial Regex LineTimestampRegex();

    // 匹配 URL 查询参数里的 account_token 值（遇到 &、空白或引号/JSON 结束符停止）。
    // 示例：".../status?os_type=0&account_token=Abc123xyz&foo=1" -> 捕获组 1 为 "Abc123xyz"。
    [GeneratedRegex(@"[?&]account_token=([^&\s""',}\r\n]+)", RegexOptions.IgnoreCase)]
    private static partial Regex HttpTokenRegex();

    // 匹配 Socket 100014 鉴权消息中的 token 字符串。
    // 示例：{"method":100014,"param":{"token":"Abc123xyz"},"id":1} -> 捕获组 1 为 "Abc123xyz"。
    [GeneratedRegex(@"""method""\s*:\s*100014[^\r\n]*""token""\s*:\s*""([^""\r\n]+)""")]
    private static partial Regex SocketTokenRegex();

    // 匹配 main-*.log 加速通知 JSON 中的 account_token 字段。
    // 示例：... "account_token":"Abc123xyz","token":"..." -> 捕获组 1 为 "Abc123xyz"。
    [GeneratedRegex(@"""account_token""\s*:\s*""([^""\r\n]+)""")]
    private static partial Regex MainAccountTokenRegex();
}
