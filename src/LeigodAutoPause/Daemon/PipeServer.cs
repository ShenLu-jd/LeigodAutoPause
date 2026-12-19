using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using LeigodAutoPause.Config;
using LeigodAutoPause.Logging;

namespace LeigodAutoPause.Daemon;

/// <summary>
/// 接收雷神补丁进程推送事件（Token、暂停回执、恢复事件）的本机单向 Named Pipe 服务端。
/// </summary>
internal sealed class PipeServer(string pipeName, Action<PipeMessage> onMessage, FileLogger logger)
{
    // 限制单行最大 16KB，防止异常客户端写入超长载荷耗尽内存。
    private const int MaxLineBytes = 16 * 1024;

    /// <summary>
    /// 持续监听并接收当前登录用户的短连接管道客户端；每接收到一个连接即移交异步任务处理，避免阻塞后续事件。
    /// </summary>
    public Task RunAsync(CancellationToken ct) => Task.Run(async () =>
    {
        logger.Info($"Named Pipe 服务启动：\\\\.\\pipe\\{pipeName}");
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                // CurrentUserOnly 仅允许当前 Windows 登录用户的进程接入，防止同机其他账户伪造管道消息。
                server = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.In,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                _ = HandleClientAsync(server, ct);
                // 连接流所有权已移交 HandleClientAsync，置空防止 finally 提前释放。
                server = null;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.Warn($"Named Pipe 接收连接异常：{ex.Message}");
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
            finally
            {
                server?.Dispose();
            }
        }
    }, ct);

    /// <summary>
    /// 在 3 秒读超时保护下按行读取单连接 JSON 消息，校验长度后反序列化并分发给业务回调。
    /// </summary>
    private async Task HandleClientAsync(NamedPipeServerStream stream, CancellationToken ct)
    {
        using (stream)
        using (var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true))
        {
            try
            {
                // 限制单次连接最长读取 3 秒，防止恶意或挂死的客户端长期占用管道实例。
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(TimeSpan.FromSeconds(3));

                while (!readCts.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(readCts.Token).ConfigureAwait(false);
                    if (line is null)
                    {
                        break;
                    }

                    if (line.Length == 0 || Encoding.UTF8.GetByteCount(line) > MaxLineBytes)
                    {
                        continue;
                    }

                    PipeMessage? msg = JsonSerializer.Deserialize(line, AppJsonContext.Default.PipeMessage);
                    if (msg is not null && !string.IsNullOrEmpty(msg.Type))
                    {
                        onMessage(msg);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 客户端超时或守护进程退出属于正常结束。
            }
            catch (Exception ex)
            {
                logger.Warn($"Named Pipe 读取消息失败：{ex.Message}");
            }
        }
    }
}
