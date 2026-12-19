using System.Text;
using LeigodAutoPause.Config;
using Xunit;

namespace LeigodAutoPause.Tests;

/// <summary>
/// 验证 Windows DPAPI 凭据存储不会将明文 Token 落盘，并可正确往返解密。
/// </summary>
public sealed class DpapiTokenStoreTests
{
    // 写入临时加密文件后确认磁盘内容不含明文，且读取能完整还原 Token、来源与时间戳。
    [Fact]
    public void SaveAndLoad_EncryptsTokenOnDisk_AndRoundTrips()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"leigod_dpapi_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string tokenFile = Path.Combine(tempDir, "token.dat");
            const string secret = "abcdef1234567890abcdef1234567890";

            var store = new DpapiTokenStore(tokenFile);
            store.Save(secret, "unit-test");

            Assert.True(File.Exists(tokenFile));
            string rawDiskText = Encoding.UTF8.GetString(File.ReadAllBytes(tokenFile));
            Assert.DoesNotContain(secret, rawDiskText);

            CachedTokenRecord? loaded = store.Load();
            Assert.NotNull(loaded);
            Assert.Equal(secret, loaded!.Token);
            Assert.Equal("unit-test", loaded.Source);
            Assert.True(loaded.UpdatedAtUnixSeconds > 0);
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
