using LeigodAutoPause.Asar;
using Xunit;

namespace LeigodAutoPause.Tests;

/// <summary>
/// 验证补丁注入脚本的幂等性、标记隔离与剥离还原行为。
/// </summary>
public sealed class PatchPayloadTests
{
    private const string SampleMainJs =
        "try{\"use strict\";\nrequire(\"bytenode\");\nrequire(\"./main.jsc\");\n}catch(e){}";

    // 连续注入不同管道名应仅保留最新一份补丁块、不开启 9222 端口，且剥离后与原文一致。
    [Fact]
    public void ApplyPatch_IsIdempotent_AndStripsBackExactly()
    {
        string once = PatchPayload.ApplyPatch(SampleMainJs, "PipeA");
        string twice = PatchPayload.ApplyPatch(once, "PipeB");

        Assert.True(PatchPayload.IsPatched(once));
        Assert.True(PatchPayload.IsPatched(twice));
        Assert.Single(SplitOccurrences(twice, PatchPayload.BeginMarker));
        Assert.Contains("PipeB", twice);
        Assert.DoesNotContain("PipeA", twice);
        Assert.DoesNotContain("remote-debugging-port", twice);

        string stripped = PatchPayload.StripPatch(twice);
        Assert.False(PatchPayload.IsPatched(stripped));
        Assert.Equal(SampleMainJs, stripped);
    }

    // 统计指定标记在文本中出现的次数，用于断言补丁未重复嵌套。
    private static string[] SplitOccurrences(string text, string marker)
    {
        var list = new List<string>();
        int idx = 0;
        while ((idx = text.IndexOf(marker, idx, StringComparison.Ordinal)) >= 0)
        {
            list.Add(marker);
            idx += marker.Length;
        }
        return [.. list];
    }
}
