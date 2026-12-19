using System.Net;
using System.Text;
using LeigodAutoPause.Api;
using Xunit;

namespace LeigodAutoPause.Tests;

/// <summary>
/// 通过本地桩 Handler 验证雷神暂停接口返回码映射与主备双域名自动 failover。
/// </summary>
public sealed class LeigodApiClientTests
{
    // 模拟 HTTP 响应并记录实际请求 URL 列表的测试桩。
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<string> RequestedUrls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedUrls.Add(request.RequestUri?.ToString() ?? string.Empty);
            return Task.FromResult(responder(request));
        }
    }

    // code=0 应识别为本次真实暂停成功（PausedNow），且优先访问主域名 webapi.leigod.com。
    [Fact]
    public async Task PauseAsync_Code0_ReturnsPausedNow()
    {
        var handler = new StubHandler(_ => JsonResponse("{\"code\":0,\"msg\":\"暂停成功\"}"));
        using var client = new LeigodApiClient(handler);

        PauseResult res = await client.PauseAsync("tok_123", TimeSpan.FromSeconds(3));
        Assert.Equal(PauseOutcome.PausedNow, res.Outcome);
        Assert.Single(handler.RequestedUrls);
        Assert.StartsWith("https://webapi.leigod.com/api/user/pause", handler.RequestedUrls[0]);
    }

    // code=400803 应幂等映射为 AlreadyPaused，供上层静默跳过通知。
    [Fact]
    public async Task PauseAsync_Code400803_ReturnsAlreadyPaused()
    {
        var handler = new StubHandler(_ => JsonResponse("{\"code\":400803,\"msg\":\"已暂停\"}"));
        using var client = new LeigodApiClient(handler);

        PauseResult res = await client.PauseAsync("tok_123", TimeSpan.FromSeconds(3));
        Assert.Equal(PauseOutcome.AlreadyPaused, res.Outcome);
    }

    // 登录态过期码 400006 应映射为 SessionExpired，避免无意义重试。
    [Fact]
    public async Task PauseAsync_Code400006_ReturnsSessionExpired()
    {
        var handler = new StubHandler(_ => JsonResponse("{\"code\":400006,\"msg\":\"账号未登录\"}"));
        using var client = new LeigodApiClient(handler);

        PauseResult res = await client.PauseAsync("tok_123", TimeSpan.FromSeconds(3));
        Assert.Equal(PauseOutcome.SessionExpired, res.Outcome);
    }

    // 主域名返回 HTTP 418 / CloudWAF 时应自动切换至备用域名 webapi.nn.com 并成功返回。
    [Fact]
    public async Task PauseAsync_PrimaryWaf418_FailsOverToSecondaryHost()
    {
        var handler = new StubHandler(req =>
            req.RequestUri!.Host.Contains("leigod.com")
                ? new HttpResponseMessage((HttpStatusCode)418) { Content = new StringContent("CloudWAF") }
                : JsonResponse("{\"code\":0,\"msg\":\"ok\"}"));

        using var client = new LeigodApiClient(handler);
        PauseResult res = await client.PauseAsync("tok_123", TimeSpan.FromSeconds(3));

        Assert.Equal(PauseOutcome.PausedNow, res.Outcome);
        Assert.Equal(2, handler.RequestedUrls.Count);
        Assert.Contains("webapi.nn.com", handler.RequestedUrls[1]);
    }

    // 构造 HTTP 200 的 JSON 响应对象供各测试用例复用。
    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
}
