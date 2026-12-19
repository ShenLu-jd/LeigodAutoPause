using System.Text.Json;
using LeigodAutoPause.Win32;

namespace LeigodAutoPause.Config;

/// <summary>
/// DPAPI 加密落盘的本地登录态凭据记录。
/// </summary>
internal sealed class CachedTokenRecord
{
    // 雷神主会话 account_token（明文仅存于加密前的内存与解密后的调用栈中）。
    public string Token { get; set; } = string.Empty;
    // 捕获来源标识（如 "login"、"probe:get-login-info"、"unit-test"）。
    public string Source { get; set; } = string.Empty;
    // 本次同步写入的 UTC Unix 时间戳（单位：秒）。
    public long UpdatedAtUnixSeconds { get; set; }
}

/// <summary>
/// 基于 Windows DPAPI（CryptProtectData / CryptUnprotectData）的当前用户作用域加密凭据存储。
/// 无需在程序中硬编码密钥，加密文件拷贝到其他用户或其他电脑无法解密。
/// </summary>
internal sealed unsafe class DpapiTokenStore
{
    // 加密凭据文件绝对路径，默认指向 %LocalAppData%\LeigodAutoPause\token.dat。
    private readonly string _filePath;
    // 保护同进程内 Pipe 写入、CLI 读取与清理操作的并发安全。
    private readonly object _gate = new();

    public DpapiTokenStore(string? filePath = null)
    {
        _filePath = filePath ?? AppPaths.TokenFile;
    }

    public string FilePath => _filePath;

    /// <summary>
    /// 将 Token 连同来源与时间戳序列化后经 DPAPI 加密，原子写入 <see cref="FilePath"/>。
    /// 空白 Token 会直接忽略，避免误清空已有有效凭据。
    /// </summary>
    public void Save(string token, string source)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return;
        }

        // 先在内存完成 JSON 序列化与 DPAPI 加密，减少持锁时间。
        var record = new CachedTokenRecord
        {
            Token = token.Trim(),
            Source = source,
            UpdatedAtUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };

        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(record, AppJsonContext.Default.CachedTokenRecord);
        byte[] encrypted = Protect(plain);

        // 持锁执行原子替换，避免 Named Pipe 写入与 CLI 读盘交错冲突。
        lock (_gate)
        {
            string? dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tmp = _filePath + ".tmp";
            File.WriteAllBytes(tmp, encrypted);
            File.Move(tmp, _filePath, overwrite: true);
        }
    }

    /// <summary>
    /// 读取并解密本地缓存的 Token 记录；文件缺失、跨账户拷贝或数据损坏时返回 null。
    /// </summary>
    public CachedTokenRecord? Load()
    {
        lock (_gate)
        {
            if (!File.Exists(_filePath))
            {
                return null;
            }

            try
            {
                byte[] encrypted = File.ReadAllBytes(_filePath);
                byte[] plain = Unprotect(encrypted);
                return JsonSerializer.Deserialize(plain, AppJsonContext.Default.CachedTokenRecord);
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// 线程安全地删除本地加密 Token 文件。
    /// </summary>
    public void Clear()
    {
        lock (_gate)
        {
            if (File.Exists(_filePath))
            {
                File.Delete(_filePath);
            }
        }
    }

    /// <summary>
    /// 调用 Win32 CryptProtectData 按当前 Windows 登录用户作用域加密明文字节，失败时抛出 <see cref="InvalidOperationException"/>。
    /// </summary>
    internal static byte[] Protect(byte[] plainBytes)
    {
        fixed (byte* pIn = plainBytes)
        {
            var dataIn = new NativeMethods.DATA_BLOB
            {
                cbData = (uint)plainBytes.Length,
                pbData = pIn
            };
            var dataOut = default(NativeMethods.DATA_BLOB);

            // CRYPTPROTECT_UI_FORBIDDEN 防止后台无界面守护触发系统弹窗。
            if (!NativeMethods.CryptProtectData(&dataIn, null, null, 0, 0, NativeMethods.CRYPTPROTECT_UI_FORBIDDEN, &dataOut))
            {
                throw new InvalidOperationException($"DPAPI CryptProtectData failed: {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
            }

            try
            {
                var result = new byte[dataOut.cbData];
                new ReadOnlySpan<byte>(dataOut.pbData, (int)dataOut.cbData).CopyTo(result);
                return result;
            }
            finally
            {
                // DPAPI 输出缓冲由 Win32 堆分配，必须用 LocalFree 显式释放以免泄漏。
                NativeMethods.LocalFree((nint)dataOut.pbData);
            }
        }
    }

    /// <summary>
    /// 调用 Win32 CryptUnprotectData 解密密文字节；密文损坏或非原加密用户调用时抛出 <see cref="InvalidOperationException"/>。
    /// </summary>
    internal static byte[] Unprotect(byte[] encryptedBytes)
    {
        fixed (byte* pIn = encryptedBytes)
        {
            var dataIn = new NativeMethods.DATA_BLOB
            {
                cbData = (uint)encryptedBytes.Length,
                pbData = pIn
            };
            var dataOut = default(NativeMethods.DATA_BLOB);

            if (!NativeMethods.CryptUnprotectData(&dataIn, null, null, 0, 0, NativeMethods.CRYPTPROTECT_UI_FORBIDDEN, &dataOut))
            {
                throw new InvalidOperationException($"DPAPI CryptUnprotectData failed: {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
            }

            try
            {
                var result = new byte[dataOut.cbData];
                new ReadOnlySpan<byte>(dataOut.pbData, (int)dataOut.cbData).CopyTo(result);
                return result;
            }
            finally
            {
                // DPAPI 输出缓冲由 Win32 堆分配，必须用 LocalFree 显式释放以免泄漏。
                NativeMethods.LocalFree((nint)dataOut.pbData);
            }
        }
    }
}
