using System.Text;
using System.Text.RegularExpressions;
using LeigodAutoPause.Config;

namespace LeigodAutoPause.Logging;

/// <summary>
/// 线程安全的滚动文件日志器：单文件上限 2MB（保留 1 份 .old），写入前自动脱敏长 Token 与手机号。
/// </summary>
internal sealed partial class FileLogger
{
    // 单日志文件上限：2 MiB（单位：字节），达到上限时滚动覆盖同目录 .old 归档。
    private const long MaxLogBytes = 2 * 1024 * 1024;
    // 当前日志文件路径，默认指向 %LocalAppData%\LeigodAutoPause\app.log。
    private readonly string _logPath;
    // 保护多线程并发追加写入与文件滚动的互斥锁。
    private readonly object _gate = new();

    public FileLogger(string? logPath = null)
    {
        _logPath = logPath ?? AppPaths.LogFile;
    }

    public string LogPath => _logPath;

    // 按级别追加日志行（写入前自动脱敏）。
    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message) => Write("ERROR", message);

    /// <summary>
    /// 格式化并加锁追加日志；文件达上限时滚动覆盖 <c>.old</c>，并吞掉磁盘异常避免影响守护主流程。
    /// </summary>
    private void Write(string level, string message)
    {
        string safe = MaskSecrets(message);
        string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {safe}{Environment.NewLine}";

        lock (_gate)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_logPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                // 超过 2MB 时仅保留上一份归档，防止长期后台运行无限吃满磁盘。
                if (File.Exists(_logPath) && new FileInfo(_logPath).Length >= MaxLogBytes)
                {
                    string oldPath = _logPath + ".old";
                    File.Move(_logPath, oldPath, overwrite: true);
                }

                File.AppendAllText(_logPath, line, Encoding.UTF8);
            }
            catch
            {
                // 日志写入失败绝不可反向拖垮后台守护。
            }
        }
    }

    /// <summary>
    /// 对日志文本中的长凭据字符串与大陆手机号做不可逆打码，便于用户安全分享排查日志。
    /// </summary>
    public static string MaskSecrets(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input;
        }

        string s = TokenRegex().Replace(input, m =>
        {
            string val = m.Value;
            return val.Length <= 8 ? "****" : $"{val[..4]}****{val[^3..]}";
        });
        return PhoneRegex().Replace(s, m => $"{m.Value[..3]}****{m.Value[^2..]}");
    }

    // 匹配查询参数 account_token=、JSON "token" 字段、20 位以上十六进制或 24 位以上 Token 串（覆盖 27 位雷神 Token）并首尾保留。
    // 示例："account_token=Abcdef1234567890XYZ12345678" -> "account_token=Abcd****678"。
    [GeneratedRegex(@"(?<=account_token=)[^&\s""',}]+|(?<=""token""\s*:\s*"")[^""]+|\b[a-fA-F0-9]{20,}\b|\b[A-Za-z0-9_-]{24,}\b")]
    private static partial Regex TokenRegex();

    // 匹配 11 位大陆手机号并遮蔽中段，示例："13812345678" -> "138****78"。
    [GeneratedRegex(@"\b1[3-9]\d{9}\b")]
    private static partial Regex PhoneRegex();
}
