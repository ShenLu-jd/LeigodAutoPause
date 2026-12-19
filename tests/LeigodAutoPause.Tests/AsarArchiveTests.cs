using System.Security.Cryptography;
using System.Text;
using LeigodAutoPause.Asar;
using Xunit;

namespace LeigodAutoPause.Tests;

/// <summary>
/// 验证纯 C# ASAR 读写器在合成包与真实雷神主包副本上的替换、偏移重排、integrity 重算与剥离还原能力。
/// </summary>
public sealed class AsarArchiveTests
{
    // 验证合成 ASAR 中替换目标文件不会破坏相邻文件字节，且 size / SHA256 hash / blocks 同步刷新。
    [Fact]
    public void SyntheticArchive_ReplaceFile_PreservesOtherEntriesAndUpdatesIntegrity()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"leigod_asar_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string asarPath = Path.Combine(tempDir, "app.asar");
            byte[] pkgBytes = Encoding.UTF8.GetBytes("{\"name\":\"demo\",\"version\":\"1.0.0\"}");
            byte[] mainBytes = Encoding.UTF8.GetBytes("require(\"bytenode\");\nrequire(\"./main.jsc\");\n");
            byte[] extraBytes = Encoding.UTF8.GetBytes("0123456789ABCDEF");

            AsarArchive.BuildSyntheticArchive(asarPath, new Dictionary<string, byte[]>
            {
                ["package.json"] = pkgBytes,
                ["dist/main/main.js"] = mainBytes,
                ["dist/main/extra.bin"] = extraBytes
            });

            string patchedText = PatchPayload.ApplyPatch(Encoding.UTF8.GetString(mainBytes), "TestPipe_123456789abc");
            byte[] patchedBytes = Encoding.UTF8.GetBytes(patchedText);

            AsarArchive.ReplaceFile(asarPath, "dist/main/main.js", patchedBytes);

            Assert.Equal(pkgBytes, AsarArchive.ReadFileBytes(asarPath, "package.json"));
            Assert.Equal(extraBytes, AsarArchive.ReadFileBytes(asarPath, "dist/main/extra.bin"));
            Assert.Equal(patchedBytes, AsarArchive.ReadFileBytes(asarPath, "dist/main/main.js"));

            var header = AsarArchive.ReadHeader(asarPath);
            var mainNode = header.Root["files"]!["dist"]!["files"]!["main"]!["files"]!["main.js"]!;
            string expectedHash = Convert.ToHexStringLower(SHA256.HashData(patchedBytes));
            Assert.Equal(patchedBytes.Length, mainNode["size"]!.GetValue<int>());
            Assert.Equal(expectedHash, mainNode["integrity"]!["hash"]!.GetValue<string>());
            Assert.Equal(expectedHash, mainNode["integrity"]!["blocks"]![0]!.GetValue<string>());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    // 仅复制本机雷神 app.asar 到临时目录测试（绝不修改原文件），验证真实大包打补丁与剥离往返一致性。
    [Fact]
    public void RealLeigodAppAsarCopy_PatchAndStrip_RoundTripsCleanly()
    {
        const string realAsar = @"D:\App\LeiGod_Acc\resources\app.asar";
        if (!File.Exists(realAsar))
        {
            return; // 本机未安装雷神于默认开发路径时直接跳过。
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"leigod_real_copy_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string copyPath = Path.Combine(tempDir, "app.asar");
            File.Copy(realAsar, copyPath);

            byte[] originalPkg = AsarArchive.ReadFileBytes(copyPath, "package.json");
            byte[] originalMainJsc = AsarArchive.ReadFileBytes(copyPath, "dist/main/main.jsc");
            string originalMainJs = AsarArchive.ReadFileText(copyPath, PatchPayload.EntryRelativePath);
            Assert.Contains("bytenode", originalMainJs);

            string patchedJs = PatchPayload.ApplyPatch(originalMainJs, "LeigodAutoPause_aabbccddeeff");
            byte[] patchedBytes = Encoding.UTF8.GetBytes(patchedJs);
            AsarArchive.ReplaceFile(copyPath, PatchPayload.EntryRelativePath, patchedBytes);

            string readBackPatched = AsarArchive.ReadFileText(copyPath, PatchPayload.EntryRelativePath);
            Assert.True(PatchPayload.IsPatched(readBackPatched));
            Assert.Equal(originalPkg, AsarArchive.ReadFileBytes(copyPath, "package.json"));
            Assert.Equal(originalMainJsc, AsarArchive.ReadFileBytes(copyPath, "dist/main/main.jsc"));

            // 校验目标文件 SHA256 完整性哈希已按补丁内容更新。
            var header = AsarArchive.ReadHeader(copyPath);
            var mainNode = header.Root["files"]!["dist"]!["files"]!["main"]!["files"]!["main.js"]!;
            string expectedHash = Convert.ToHexStringLower(SHA256.HashData(patchedBytes));
            Assert.Equal(expectedHash, mainNode["integrity"]!["hash"]!.GetValue<string>());

            // 剥离补丁后需与官方原始入口文本完全一致。
            string strippedJs = PatchPayload.StripPatch(readBackPatched);
            Assert.Equal(originalMainJs, strippedJs);
            Assert.False(PatchPayload.IsPatched(strippedJs));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
