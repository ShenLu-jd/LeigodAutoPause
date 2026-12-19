using System.Text.Json.Serialization;
using LeigodAutoPause.Api;
using LeigodAutoPause.Daemon;

namespace LeigodAutoPause.Config;

/// <summary>
/// Native AOT 禁用反射序列化，所有 JSON DTO 均需在此显式注册源生成。
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AppConfig))]
[JsonSerializable(typeof(CachedTokenRecord))]
[JsonSerializable(typeof(SessionState))]
[JsonSerializable(typeof(LeigodTokenRequest))]
[JsonSerializable(typeof(LeigodPauseResponse))]
[JsonSerializable(typeof(LeigodUserInfoResponse))]
[JsonSerializable(typeof(LeigodUserInfoData))]
internal sealed partial class AppJsonContext : JsonSerializerContext
{
}
