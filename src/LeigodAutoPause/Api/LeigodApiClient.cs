using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LeigodAutoPause.Config;

namespace LeigodAutoPause.Api;

/// <summary>
/// 雷神云端 token 鉴权接口（info / pause）的统一 JSON 请求体。
/// </summary>
internal sealed class LeigodTokenRequest
{
    // 当前雷神主会话登录态凭证（account_token）。
    [JsonPropertyName("account_token")]
    public string AccountToken { get; set; } = string.Empty;

    // 响应提示语言，固定简体中文。
    [JsonPropertyName("lang")]
    public string Lang { get; set; } = "zh_CN";

    // 客户端类型标识：4 表示官网 Web 通道（与 webapi 接口实测约定一致）。
    [JsonPropertyName("os_type")]
    public int OsType { get; set; } = 4;
}

/// <summary>
/// <c>/api/user/pause</c> 响应体。
/// </summary>
internal sealed class LeigodPauseResponse
{
    // 业务状态码：0 成功，400803 已暂停，其余错误码见 SessionExpiredCodes 或服务端提示。
    [JsonPropertyName("code")]
    public int Code { get; set; }

    // 服务端返回的可读提示文案，可能为空。
    [JsonPropertyName("msg")]
    public string? Msg { get; set; }
}

/// <summary>
/// <c>/api/user/info</c> 响应体。
/// </summary>
internal sealed class LeigodUserInfoResponse
{
    // 业务状态码：0 表示查询成功。
    [JsonPropertyName("code")]
    public int Code { get; set; }

    // 服务端提示文案，可能为空。
    [JsonPropertyName("msg")]
    public string? Msg { get; set; }

    // 账号详情数据；失败或未登录时为 null。
    [JsonPropertyName("data")]
    public LeigodUserInfoData? Data { get; set; }
}

/// <summary>
/// 账号详情关键字段。
/// </summary>
internal sealed class LeigodUserInfoData
{
    // 暂停状态标记：0=加速中，1=已暂停，null=服务端未返回。注意：PC 端恢复加速不会清除该标记（假暂停）。
    [JsonPropertyName("pause_status_id")]
    public int? PauseStatusId { get; set; }

    // 剩余可暂停时长（单位：秒）；部分账号或新版响应下可能为 null。
    [JsonPropertyName("expiry_time_samp")]
    public long? ExpiryTimeSamp { get; set; }
}

/// <summary>
/// 暂停调用的归一化业务结果枚举。
/// </summary>
internal enum PauseOutcome
{
    // 本次请求实际执行了暂停（code=0），上层可按配置弹轻通知。
    PausedNow,
    // 账号原本已处于暂停状态（code=400803），视为幂等成功且上层应保持静默。
    AlreadyPaused,
    // 缓存 Token 已失效或被异端顶号，继续重试无意义，需等待雷神重新同步新 Token。
    SessionExpired,
    // 网络错误、超时、WAF 拦截或未归类业务错误，上层可按策略重试。
    Failed
}

/// <summary>
/// 暂停接口调用结果摘要（含归一化枚举、原始错误码、消息与最终命中的域名）。
/// </summary>
internal sealed record PauseResult(PauseOutcome Outcome, int Code, string Message, string? Host = null);

/// <summary>
/// 账号信息只读查询结果摘要（<paramref name="ExpiryTimeSamp"/> 单位：秒）。
/// </summary>
internal sealed record UserInfoResult(bool Success, bool SessionExpired, int Code, string Message, int? PauseStatusId = null, long? ExpiryTimeSamp = null);

/// <summary>
/// 雷神加速器云端接口客户端：
/// - 主备双域名自动 failover（webapi.leigod.com -> webapi.nn.com）
/// - 不信任云端 pause_status_id（防假暂停漏扣），直接幂等调用 /api/user/pause（400803 视为已暂停）
/// </summary>
internal sealed class LeigodApiClient : IDisposable
{
    // 服务端通用成功业务码。
    public const int CodeSuccess = 0;
    // 账号已处于暂停状态（幂等无害）。
    public const int CodeAlreadyPaused = 400803;
    // 来自官网前端统一按退出登录处理的会话失效错误码集合。
    private static readonly int[] SessionExpiredCodes = [400006, 400007, 400008, 400816, 400334, 400027];

    // 官网 Web API 固定公共查询参数。
    private const string CommonQuery = "?os_type=4&region_code=1&src_channel=guanwang&lang=zh_CN";
    // 接口域名故障切换顺序：主域名在前，镜像备用域名在后。
    private readonly string[] _hosts;
    // 外部注入的自定义处理器（仅单元测试使用）；为 null 时按需懒创建 SocketsHttpHandler。
    private readonly HttpMessageHandler? _externalHandler;
    // 保护懒加载 _http 创建与释放的互斥锁。
    private readonly object _httpGate = new();
    // 懒加载的底层 HTTP 客户端实例；首次发起真实网络请求时才初始化，避免空闲常驻网络栈内存。
    private HttpClient? _http;
    // 是否由本实例创建并负责在 Dispose 时释放 _http（测试注入外部 handler 时为 false）。
    private readonly bool _ownsHttp;

    /// <summary>
    /// 初始化雷神云端 API 客户端；仅记录配置而不提前创建 <see cref="HttpClient"/>，可传入自定义处理器用于单元测试。
    /// </summary>
    public LeigodApiClient(HttpMessageHandler? handler = null, string[]? hosts = null)
    {
        _hosts = hosts ?? ["https://webapi.leigod.com", "https://webapi.nn.com"];
        _externalHandler = handler;
        _ownsHttp = handler is null;
    }

    /// <summary>
    /// 线程安全地懒创建并返回内部 <see cref="HttpClient"/>；空闲连接超时收缩至 30 秒以减少驻留开销。
    /// </summary>
    private HttpClient GetOrCreateHttpClient()
    {
        lock (_httpGate)
        {
            if (_http is not null)
            {
                return _http;
            }

            HttpClient client;
            if (_externalHandler is null)
            {
                SocketsHttpHandler socketsHandler = new()
                {
                    // 缩短空闲连接保活时间，避免低频守护长期驻留 TLS/DNS 连接池资源。
                    PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                    PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30)
                };
                client = new HttpClient(socketsHandler, disposeHandler: true);
            }
            else
            {
                client = new HttpClient(_externalHandler, disposeHandler: false);
            }

            // 禁用 HttpClient 全局超时，改为由各域名独立的 CancellationTokenSource 精确控制单主机超时。
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            _http = client;
            return client;
        }
    }

    /// <summary>
    /// 直接幂等调用 <c>/api/user/pause</c> 暂停计时，支持主备域名自动 failover。
    /// 返回值含义：<c>code == 0</c> 为 <see cref="PauseOutcome.PausedNow"/>（本次真实暂停），
    /// <c>code == 400803</c> 为 <see cref="PauseOutcome.AlreadyPaused"/>（原本已暂停，调用方应保持静默），
    /// 会话失效码映射为 <see cref="PauseOutcome.SessionExpired"/>。
    /// </summary>
    public async Task<PauseResult> PauseAsync(string token, TimeSpan perHostTimeout, CancellationToken ct = default)
    {
        // 前置检查并序列化请求体，空 Token 直接快速失败避免无意义网络请求。
        if (string.IsNullOrWhiteSpace(token))
        {
            return new PauseResult(PauseOutcome.Failed, -1, "无有效 Token");
        }

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(
            new LeigodTokenRequest { AccountToken = token.Trim() },
            AppJsonContext.Default.LeigodTokenRequest);

        string? lastError = null;

        // 按顺序尝试主备域名，仅在网络错误、超时、非 2xx 或 WAF 拦截时继续切换下一域名。
        foreach (string host in _hosts)
        {
            try
            {
                using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(perHostTimeout);

                HttpClient http = GetOrCreateHttpClient();
                using HttpRequestMessage req = CreateRequest(host + "/api/user/pause" + CommonQuery, payload);
                using HttpResponseMessage resp = await http.SendAsync(req, cts.Token).ConfigureAwait(false);
                string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);

                // HTTP 418 或 CloudWAF 拦截页面代表当前域名触发风控，立即切换备用域名重试。
                if ((int)resp.StatusCode == 418 || body.Contains("CloudWAF", StringComparison.OrdinalIgnoreCase))
                {
                    lastError = $"{host} 被 WAF 拦截 (418)";
                    continue;
                }

                if (!resp.IsSuccessStatusCode)
                {
                    lastError = $"{host} HTTP {(int)resp.StatusCode}";
                    continue;
                }

                // 解析业务响应并按雷神返回码归类；业务层明确返回的结果直接结束，不再切换备用域名。
                LeigodPauseResponse? parsed = JsonSerializer.Deserialize(body, AppJsonContext.Default.LeigodPauseResponse);
                if (parsed is null)
                {
                    lastError = $"{host} 响应解析失败";
                    continue;
                }

                if (parsed.Code == CodeSuccess)
                {
                    return new PauseResult(PauseOutcome.PausedNow, 0, parsed.Msg ?? "暂停成功", host);
                }

                if (parsed.Code == CodeAlreadyPaused)
                {
                    return new PauseResult(PauseOutcome.AlreadyPaused, parsed.Code, parsed.Msg ?? "已处于暂停状态", host);
                }

                if (SessionExpiredCodes.Contains(parsed.Code))
                {
                    return new PauseResult(PauseOutcome.SessionExpired, parsed.Code, parsed.Msg ?? "登录态已过期", host);
                }

                return new PauseResult(PauseOutcome.Failed, parsed.Code, parsed.Msg ?? $"业务错误 {parsed.Code}", host);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                lastError = $"{host} 请求超时";
            }
            catch (Exception ex)
            {
                lastError = $"{host} 网络错误: {ex.Message}";
            }
        }

        return new PauseResult(PauseOutcome.Failed, -2, lastError ?? "所有接口域名均不可用");
    }

    /// <summary>
    /// 只读查询账号信息（<c>/api/user/info</c>），供 CLI <c>status</c> 展示当前暂停标记与剩余秒数。
    /// 注意：PC 端恢复加速后云端 <c>pause_status_id</c> 可能仍为 1（假暂停），不可据此跳过暂停调用。
    /// </summary>
    public async Task<UserInfoResult> QueryInfoAsync(string token, TimeSpan perHostTimeout, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return new UserInfoResult(false, false, -1, "无有效 Token");
        }

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(
            new LeigodTokenRequest { AccountToken = token.Trim() },
            AppJsonContext.Default.LeigodTokenRequest);

        string? lastError = null;

        // 按主备顺序发起只读查询，遇到风控或网络失败时自动 failover。
        foreach (string host in _hosts)
        {
            try
            {
                using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(perHostTimeout);

                HttpClient http = GetOrCreateHttpClient();
                using HttpRequestMessage req = CreateRequest(host + "/api/user/info" + CommonQuery, payload);
                using HttpResponseMessage resp = await http.SendAsync(req, cts.Token).ConfigureAwait(false);
                string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);

                // HTTP 418 或 CloudWAF 拦截页面代表当前域名触发风控，立即切换备用域名重试。
                if ((int)resp.StatusCode == 418 || body.Contains("CloudWAF", StringComparison.OrdinalIgnoreCase))
                {
                    lastError = $"{host} 被 WAF 拦截 (418)";
                    continue;
                }

                if (!resp.IsSuccessStatusCode)
                {
                    lastError = $"{host} HTTP {(int)resp.StatusCode}";
                    continue;
                }

                LeigodUserInfoResponse? parsed = JsonSerializer.Deserialize(body, AppJsonContext.Default.LeigodUserInfoResponse);
                if (parsed is null)
                {
                    lastError = $"{host} 响应解析失败";
                    continue;
                }

                if (parsed.Code == CodeSuccess)
                {
                    return new UserInfoResult(true, false, 0, parsed.Msg ?? "ok", parsed.Data?.PauseStatusId, parsed.Data?.ExpiryTimeSamp);
                }

                if (SessionExpiredCodes.Contains(parsed.Code))
                {
                    return new UserInfoResult(false, true, parsed.Code, parsed.Msg ?? "登录态已过期");
                }

                return new UserInfoResult(false, false, parsed.Code, parsed.Msg ?? $"业务错误 {parsed.Code}");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                lastError = $"{host} 请求超时";
            }
            catch (Exception ex)
            {
                lastError = $"{host} 网络错误: {ex.Message}";
            }
        }

        return new UserInfoResult(false, false, -2, lastError ?? "所有接口域名均不可用");
    }

    /// <summary>
    /// 构造附带官网 Origin/Referer 请求头的 JSON POST 请求，降低触发接口防刷风控的概率。
    /// </summary>
    private static HttpRequestMessage CreateRequest(string url, byte[] jsonPayload)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new ByteArrayContent(jsonPayload)
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        req.Headers.TryAddWithoutValidation("Origin", "https://www.leigod.com");
        req.Headers.TryAddWithoutValidation("Referer", "https://www.leigod.com/user/");
        return req;
    }

    /// <summary>
    /// 仅在客户端已实际懒创建且自行拥有内部 <see cref="HttpClient"/> 时释放它；外部注入 handler 时保留调用方生命周期。
    /// </summary>
    public void Dispose()
    {
        HttpClient? toDispose = null;
        lock (_httpGate)
        {
            if (_ownsHttp && _http is not null)
            {
                toDispose = _http;
                _http = null;
            }
        }

        toDispose?.Dispose();
    }
}
