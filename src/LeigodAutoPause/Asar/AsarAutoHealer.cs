using System.Text;
using LeigodAutoPause.Config;
using LeigodAutoPause.Logging;
using LeigodAutoPause.Win32;

namespace LeigodAutoPause.Asar;

/// <summary>
/// <c>app.asar</c> 补丁检查状态枚举。
/// </summary>
internal enum PatchCheckStatus
{
    // 未定位到雷神目录或缺少 resources\app.asar。
    NotFound,
    // 入口脚本已包含成对的补丁起止标记。
    Patched,
    // 入口脚本为官方原版（不含补丁标记）。
    Unpatched,
    // 读取或解析 app.asar 头部/入口文件时发生异常。
    Error
}

/// <summary>
/// 补丁注入或还原操作的结果描述。
/// <paramref name="DeferredUntilExit"/> 为 true 时表示因雷神正在运行或文件被占用而推迟，
/// 调用方应保留待修复状态，等待雷神进程退出释放句柄后重试。
/// </summary>
internal sealed record HealResult(bool Success, string Message, bool DeferredUntilExit = false);

/// <summary>
/// 负责雷神 app.asar 补丁状态检测、安全备份、自动重打与卸载还原的自愈协调器。
/// </summary>
internal sealed class AsarAutoHealer(FileLogger logger)
{
    /// <summary>
    /// 只读检查指定雷神目录下的 app.asar 是否已包含补丁标记，失败时通过 <paramref name="error"/> 返回原因。
    /// </summary>
    public PatchCheckStatus CheckStatus(string? leigodDir, out string? error)
    {
        error = null;
        if (string.IsNullOrEmpty(leigodDir))
        {
            error = "未找到雷神加速器安装目录";
            return PatchCheckStatus.NotFound;
        }

        string asarPath = LeigodLocator.GetAppAsarPath(leigodDir);
        if (!File.Exists(asarPath))
        {
            error = $"未找到 {asarPath}";
            return PatchCheckStatus.NotFound;
        }

        try
        {
            string mainJs = AsarArchive.ReadFileText(asarPath, PatchPayload.EntryRelativePath);
            return PatchPayload.IsPatched(mainJs) ? PatchCheckStatus.Patched : PatchCheckStatus.Unpatched;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return PatchCheckStatus.Error;
        }
    }

    /// <summary>
    /// 用实际落盘探针判断写权限，比解析 Windows ACL 更能反映 UAC 虚拟化与杀软拦截的真实结果。
    /// </summary>
    public bool CanWriteResources(string leigodDir)
    {
        string resDir = LeigodLocator.GetResourcesDir(leigodDir);
        if (!Directory.Exists(resDir))
        {
            return false;
        }

        string probe = Path.Combine(resDir, $".leigod_autopause_probe_{Guid.NewGuid():N}");
        try
        {
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 确保指定雷神目录的 app.asar 已注入轻补丁。
    /// 雷神运行中且未显式允许覆盖时返回 <c>DeferredUntilExit = true</c>，交由守护进程等雷神退出后再静默补打；
    /// 仅当原包未含补丁标记（即官方原版）时刷新 <c>.bak</c> 备份，防止把已补丁包误存为原版。
    /// </summary>
    public HealResult EnsurePatched(string leigodDir, string pipeName, bool force = false, bool allowWhenRunning = false)
    {
        string asarPath = LeigodLocator.GetAppAsarPath(leigodDir);
        string backupPath = LeigodLocator.GetBackupAsarPath(leigodDir);

        // 前置校验：确认主包存在，且避免在雷神运行期间写入被句柄锁定的文件。
        if (!File.Exists(asarPath))
        {
            return new HealResult(false, $"未找到雷神主包：{asarPath}");
        }

        if (!allowWhenRunning && ProcessSnapshot.IsProcessRunning("leigod.exe"))
        {
            return new HealResult(false, "雷神正在运行中，已推迟至雷神退出后自动打补丁", DeferredUntilExit: true);
        }

        try
        {
            // 读取入口判断补丁状态：已打补丁且非强制刷新时直接跳过，减少无意义磁盘重写。
            string mainJs = AsarArchive.ReadFileText(asarPath, PatchPayload.EntryRelativePath);
            bool alreadyPatched = PatchPayload.IsPatched(mainJs);
            if (alreadyPatched && !force)
            {
                return new HealResult(true, "补丁已存在，无需重复处理");
            }

            // 仅在原包确实为官方原版（不含补丁标记）时更新 .bak，确保备份始终对应当前安装的雷神版本。
            if (!alreadyPatched)
            {
                File.Copy(asarPath, backupPath, overwrite: true);
                logger.Info($"已备份原版 app.asar -> {backupPath}");
            }

            // 注入补丁并原子重写 ASAR，随后回读入口校验标记已落盘。
            string patchedJs = PatchPayload.ApplyPatch(mainJs, pipeName);
            AsarArchive.ReplaceFile(asarPath, PatchPayload.EntryRelativePath, Encoding.UTF8.GetBytes(patchedJs));

            string verifyJs = AsarArchive.ReadFileText(asarPath, PatchPayload.EntryRelativePath);
            if (!PatchPayload.IsPatched(verifyJs))
            {
                return new HealResult(false, "补丁写入后校验未通过");
            }

            logger.Info($"已完成 app.asar 轻补丁注入：{asarPath}");
            return new HealResult(true, alreadyPatched ? "已强制刷新轻补丁" : "已成功注入轻补丁");
        }
        catch (UnauthorizedAccessException ex)
        {
            logger.Warn($"无权限修改 app.asar：{ex.Message}");
            return new HealResult(false, $"无权限修改 {asarPath}，请使用管理员权限或安装包完成目录授权");
        }
        catch (IOException ex)
        {
            // 文件被占用多发生在雷神刚退出或更新器运行瞬间，标记推迟等待下一轮重试。
            logger.Warn($"app.asar 被占用或写入失败：{ex.Message}");
            return new HealResult(false, $"app.asar 被占用或写入失败：{ex.Message}", DeferredUntilExit: true);
        }
        catch (Exception ex)
        {
            logger.Error($"打补丁异常：{ex.Message}");
            return new HealResult(false, $"打补丁失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 将 app.asar 还原为官方原版：优先使用 <c>.bak</c> 备份覆盖，若备份被删则回退为剥离补丁标记块。
    /// 若雷神正在运行且未放行，会拒绝写入并提示用户先退出客户端。
    /// </summary>
    public HealResult Restore(string leigodDir, bool allowWhenRunning = false)
    {
        string asarPath = LeigodLocator.GetAppAsarPath(leigodDir);
        string backupPath = LeigodLocator.GetBackupAsarPath(leigodDir);

        // 前置校验：主包不存在或客户端运行中时拒绝操作。
        if (!File.Exists(asarPath))
        {
            return new HealResult(false, $"未找到雷神主包：{asarPath}");
        }

        if (!allowWhenRunning && ProcessSnapshot.IsProcessRunning("leigod.exe"))
        {
            return new HealResult(false, "雷神正在运行中，请先退出雷神后再还原");
        }

        try
        {
            // 若当前主包已是原版，仅清理可能残留的旧备份文件。
            string currentMainJs = AsarArchive.ReadFileText(asarPath, PatchPayload.EntryRelativePath);
            bool hasPatch = PatchPayload.IsPatched(currentMainJs);

            if (!hasPatch)
            {
                if (File.Exists(backupPath))
                {
                    File.Delete(backupPath);
                }
                return new HealResult(true, "当前 app.asar 已是官方原版，无需还原");
            }

            // 存在原版备份时直接整包覆盖，保证与官方发布包完全一致。
            if (File.Exists(backupPath))
            {
                File.Copy(backupPath, asarPath, overwrite: true);
                File.Delete(backupPath);
                logger.Info($"已从备份还原官方原版 app.asar：{asarPath}");
                return new HealResult(true, "已从原版备份还原 app.asar");
            }

            // 备份缺失时回退为剥离补丁标记块，确保卸载仍能恢复干净入口。
            string stripped = PatchPayload.StripPatch(currentMainJs);
            AsarArchive.ReplaceFile(asarPath, PatchPayload.EntryRelativePath, Encoding.UTF8.GetBytes(stripped));
            logger.Info($"未找到备份，已通过剥离补丁还原 app.asar：{asarPath}");
            return new HealResult(true, "已剥离补丁并还原 dist/main/main.js");
        }
        catch (Exception ex)
        {
            logger.Error($"还原 app.asar 失败：{ex.Message}");
            return new HealResult(false, $"还原失败：{ex.Message}");
        }
    }
}
