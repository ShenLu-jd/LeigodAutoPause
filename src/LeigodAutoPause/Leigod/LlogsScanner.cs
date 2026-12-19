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
    // 合法 account_token 的保守字符长度区间（实测 PC 端为 27 位，预留升级余量）。
    private const int MinTokenLength = 16;
    private const int MaxTokenLength = 128;
    // main-*.log 中记录用户手动点击或客户端执行暂停的固定日志关键字。
    private const string ManualPauseKeyword = "ipc handle pause-user-time";
    // main-*.log 中记录加速状态变更通知的固定日志关键字。
    private const string AccStatusNotifyKeyword = "notify [accelerating-status-change]";
    // main-*.log 中记录客户端主进程销毁退出的固定日志关键字。
    private const string HandleDestroyKeyword = "handle destroy";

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
        LogTokenHit? bestHttp = ScanLatestInPattern(dirs, "http-*.log", "llogs:http", TryExtractHttpToken);
        LogTokenHit? bestSocket = ScanLatestInPattern(dirs, "socket-*.log", "llogs:socket", TryExtractSocketToken);
        LogTokenHit? bestMain = ScanLatestInPattern(dirs, "main-*.log", "llogs:main", TryExtractMainToken);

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
    /// 从最新的 <c>main-*.log</c> 中倒序解析雷神当前加速状态与游戏名称（无需解密 SDK 文件）。
    /// 若在状态事件之前先遇到 <c>handle destroy</c>，说明客户端已退出，返回 <see cref="AccelerationStatusSnapshot.IsAccelerating"/> 为 false。
    /// </summary>
    public static AccelerationStatusSnapshot? GetLatestAccelerationStatus(IEnumerable<string> llogsDirs)
    {
        List<string> files = EnumerateNewestFiles(llogsDirs, "main-*.log", MaxFilesPerKind);
        foreach (string file in files)
        {
            DateTimeOffset fileWriteUtc;
            try
            {
                fileWriteUtc = File.GetLastWriteTimeUtc(file);
            }
            catch
            {
                continue;
            }

            string[] lines = ReadTailLinesShared(file);
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                string line = lines[i];
                if (line.Contains(HandleDestroyKeyword, StringComparison.OrdinalIgnoreCase))
                {
                    DateTimeOffset destroyUtc = TryParseLogLineTimestampUtc(line, out DateTimeOffset parsedDestroy)
                        ? parsedDestroy
                        : fileWriteUtc;
                    return new AccelerationStatusSnapshot(false, null, null, destroyUtc);
                }

                int idx = line.IndexOf(AccStatusNotifyKeyword, StringComparison.OrdinalIgnoreCase);
                if (idx < 0)
                {
                    continue;
                }

                int jsonStart = line.IndexOf('{', idx + AccStatusNotifyKeyword.Length);
                if (jsonStart < 0)
                {
                    continue;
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
                        continue;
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

                    return new AccelerationStatusSnapshot(isRunning, gameId, gameName, tsUtc);
                }
                catch
                {
                    // 单行 JSON 不完整或结构改版时忽略该行并继续向前扫描。
                }
            }
        }

        return null;
    }

    /// <summary>
    /// 检查 <c>main-*.log</c> 中在指定 UTC 时间之后（含 2 秒时钟容差）是否出现过 <c>ipc handle pause-user-time</c>。
    /// 用于降级提醒模式下避免“用户已手动暂停却仍误弹忘关提醒”。
    /// </summary>
    public static bool HasManualPauseSince(IEnumerable<string> llogsDirs, DateTimeOffset sinceUtc)
    {
        DateTimeOffset threshold = sinceUtc.AddSeconds(-2);
        List<string> files = EnumerateNewestFiles(llogsDirs, "main-*.log", MaxFilesPerKind);

        foreach (string file in files)
        {
            DateTimeOffset fileWriteUtc;
            try
            {
                fileWriteUtc = File.GetLastWriteTimeUtc(file);
            }
            catch
            {
                continue;
            }

            // 文件最后修改时间明显早于检查起点（留 2 分钟余量防文件系统时间戳粒度偏差）时直接跳过。
            if (fileWriteUtc < sinceUtc.AddMinutes(-2))
            {
                continue;
            }

            string[] lines = ReadTailLinesShared(file);
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                string line = lines[i];
                if (!line.Contains(ManualPauseKeyword, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (TryParseLogLineTimestampUtc(line, out DateTimeOffset lineUtc))
                {
                    if (lineUtc >= threshold)
                    {
                        return true;
                    }
                }
                else if (fileWriteUtc >= threshold)
                {
                    return true;
                }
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
    /// 遍历某类日志文件（按最新写入倒序），调用指定提取器找出时间戳最新的一条 Token 命中记录。
    /// </summary>
    private static LogTokenHit? ScanLatestInPattern(
        IReadOnlyList<string> dirs,
        string searchPattern,
        string sourceName,
        Func<string, string?> extractor)
    {
        LogTokenHit? best = null;
        List<string> files = EnumerateNewestFiles(dirs, searchPattern, MaxFilesPerKind);

        foreach (string file in files)
        {
            DateTimeOffset fileWriteUtc;
            try
            {
                fileWriteUtc = File.GetLastWriteTimeUtc(file);
            }
            catch
            {
                continue;
            }

            // 倒序扫描单文件行，优先命中该文件内最新的 Token。
            string[] lines = ReadTailLinesShared(file);
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                string line = lines[i];
                string? token = extractor(line);
                if (token is null)
                {
                    continue;
                }

                DateTimeOffset tsUtc = TryParseLogLineTimestampUtc(line, out DateTimeOffset parsed)
                    ? parsed
                    : fileWriteUtc;

                if (best is null || tsUtc > best.TimestampUtc)
                {
                    best = new LogTokenHit(token, sourceName, tsUtc, file);
                }

                // 单个滚动日志按时间顺序追加，倒序首次命中即为该文件最新记录。
                break;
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

    // 跨多个候选目录枚举匹配文件，按最后修改时间倒序截断至指定数量。
    private static List<string> EnumerateNewestFiles(IEnumerable<string> dirs, string pattern, int limit)
    {
        var items = new List<(string Path, DateTime WriteUtc)>();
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
                        items.Add((file, File.GetLastWriteTimeUtc(file)));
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

        return items
            .OrderByDescending(x => x.WriteUtc)
            .Take(limit)
            .Select(x => x.Path)
            .ToList();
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
    /// 使用 <see cref="FileShare.ReadWrite"/> 与 <see cref="FileShare.Delete"/> 共享模式只读读取文件尾部最多 4 MiB，
    /// 确保不会阻断雷神主进程追加写入或跨日轮转日志。
    /// </summary>
    private static string[] ReadTailLinesShared(string filePath)
    {
        try
        {
            using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            long length = fs.Length;
            if (length == 0)
            {
                return [];
            }

            // 超过 4 MiB 时从尾部定位并丢弃可能截断的首行残片。
            bool trimmedHead = length > MaxTailBytes;
            if (trimmedHead)
            {
                fs.Seek(-MaxTailBytes, SeekOrigin.End);
            }

            using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            if (trimmedHead)
            {
                _ = reader.ReadLine();
            }

            string content = reader.ReadToEnd();
            return content.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        }
        catch
        {
            return [];
        }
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
