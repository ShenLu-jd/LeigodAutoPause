using System.Text.Json.Serialization;

namespace LeigodAutoPause.Daemon;

/// <summary>
/// 补丁与 C# 守护之间通过本机 Named Pipe 通信的统一消息包。
/// 一期使用 type="token" / "paused" / "resumed"；二期可直接扩展 "acc_state" 推送当前加速游戏进程。
/// </summary>
internal sealed class PipeMessage
{
    // 消息类型："token" | "paused" | "resumed"（二期可扩展 "acc_state"）。
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    // 仅 type="token" 时携带雷神主会话 account_token。
    [JsonPropertyName("token")]
    public string? Token { get; set; }

    // 事件来源标识（如 "login"、"probe:get-login-info"、"before-quit"）。
    [JsonPropertyName("source")]
    public string? Source { get; set; }

    // 仅暂停/恢复类事件携带，标识客户端内部调用是否成功完成。
    [JsonPropertyName("ok")]
    public bool? Ok { get; set; }

    // 补丁侧产生的 Unix 毫秒时间戳。
    [JsonPropertyName("ts")]
    public long? Ts { get; set; }
}
