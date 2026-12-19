namespace LeigodAutoPause.Asar;

/// <summary>
/// 生成注入 dist/main/main.js 的轻补丁脚本。
/// 补丁插在 require("bytenode") 之前以抢先包装 ipcMain.handle（无需暴露 9222 调试端口），外层异常兜底避免未来改版拖垮雷神启动。
/// </summary>
internal static class PatchPayload
{
    // 雷神 Electron 主进程在 app.asar 内的明文启动入口路径。
    public const string EntryRelativePath = "dist/main/main.js";
    // 注入补丁块的起始标记，用于状态识别、幂等替换与无备份剥离。
    public const string BeginMarker = "/* __LEIGOD_AUTO_PAUSE_PATCH_V1_BEGIN__ */";
    // 注入补丁块的结束标记，与 BeginMarker 成对出现。
    public const string EndMarker = "/* __LEIGOD_AUTO_PAUSE_PATCH_V1_END__ */";

    /// <summary>
    /// 检查入口脚本文本中是否同时包含成对的补丁起止标记。
    /// </summary>
    public static bool IsPatched(string mainJs) =>
        mainJs.Contains(BeginMarker, StringComparison.Ordinal) &&
        mainJs.Contains(EndMarker, StringComparison.Ordinal);

    /// <summary>
    /// 循环剥离所有由本工具注入的补丁块（含紧随其后的换行符），还原干净的官方入口文本。
    /// 采用循环而非单次替换，可清理异常情况下残留的多段历史补丁。
    /// </summary>
    public static string StripPatch(string mainJs)
    {
        while (true)
        {
            int start = mainJs.IndexOf(BeginMarker, StringComparison.Ordinal);
            if (start < 0)
            {
                break;
            }

            int end = mainJs.IndexOf(EndMarker, start, StringComparison.Ordinal);
            if (end < 0)
            {
                break;
            }

            // 连同结束标记后的换行符一起移除，确保还原结果与原始文本逐字节一致。
            end += EndMarker.Length;
            while (end < mainJs.Length && (mainJs[end] == '\r' || mainJs[end] == '\n'))
            {
                end++;
            }

            mainJs = mainJs.Remove(start, end - start);
        }

        return mainJs;
    }

    /// <summary>
    /// 幂等地向入口脚本注入轻补丁：先剥离旧版本块，再优先插在 require("bytenode") 之前以抢先包装 Electron IPC。
    /// 若入口文件不再含 bytenode 语句，则退化为插入文件头部。
    /// </summary>
    public static string ApplyPatch(string originalMainJs, string pipeName)
    {
        string clean = StripPatch(originalMainJs);
        string snippet = BuildSnippet(pipeName);

        const string bytenodeAnchor = "require(\"bytenode\");";
        int idx = clean.IndexOf(bytenodeAnchor, StringComparison.Ordinal);
        if (idx >= 0)
        {
            return clean.Insert(idx, snippet + "\n");
        }

        const string bytenodeSingle = "require('bytenode');";
        idx = clean.IndexOf(bytenodeSingle, StringComparison.Ordinal);
        if (idx >= 0)
        {
            return clean.Insert(idx, snippet + "\n");
        }

        return snippet + "\n" + clean;
    }

    /// <summary>
    /// 构造注入雷神主进程的 JS 补丁源码，绑定至指定用户的本机 Named Pipe 名称。
    /// 补丁负责三件事：拦截 ipcMain.handle 提取 Token、退出前调 pause-user-time、并通过管道同步事件。
    /// </summary>
    public static string BuildSnippet(string pipeName)
    {
        string safePipe = pipeName.Replace("\\", "\\\\").Replace("\"", "\\\"");

        // 延迟 8000ms 探测是为等主进程完成本地会话恢复；before-quit 限时 2500ms 防止弱网卡死雷神退出流程。
        return $$"""
{{BeginMarker}}
try {
  (function () {
    const electron = require("electron");
    const net = require("net");
    const { app, ipcMain } = electron;
    if (!app || !ipcMain || globalThis.__leigodAutoPauseInstalled) return;
    globalThis.__leigodAutoPauseInstalled = true;

    // 与 C# 守护进程约定的当前用户专属 Named Pipe 路径。
    const PIPE_PATH = "\\\\.\\pipe\\{{safePipe}}";
    // 缓存已注册的核心 IPC 原始处理器（键为 channel 名），供退出钩子与延迟探测直接复用。
    const handlers = new Map();
    // 最近一次已同步给守护进程的 Token，用于去重避免重复写盘。
    let lastToken = "";
    // 防止 before-quit 异步等待期间重复触发暂停逻辑。
    let quitPauseStarted = false;
    // 暂停完成后置为 true，放行第二次 app.quit() 正常结束进程。
    let quitAllowed = false;

    // 通过短连接 Named Pipe 将单行 JSON 事件推送给 C# 守护；守护未启动时静默吞错，不影响雷神本身。
    function sendPipe(obj) {
      try {
        const line = JSON.stringify(obj) + "\n";
        const client = net.createConnection(PIPE_PATH);
        client.setTimeout(1000);
        client.on("connect", () => {
          try { client.write(line); } catch (_) {}
          try { client.end(); } catch (_) {}
        });
        client.on("error", () => { try { client.destroy(); } catch (_) {} });
        client.on("timeout", () => { try { client.destroy(); } catch (_) {} });
      } catch (_) {}
    }

    // 递归从 IPC 返回值（可能是 JSON 字符串、login_info 或 data 嵌套对象）中提取主 account_token，限制深度 5 防环引用。
    function extractToken(value, depth) {
      if (!value || depth > 5) return null;
      if (typeof value === "string") {
        if (value.startsWith("{") && value.endsWith("}")) {
          try { return extractToken(JSON.parse(value), depth + 1); } catch (_) {}
        }
        return null;
      }
      if (typeof value !== "object") return null;
      const direct = value.account_token || value.user_token || value.accountToken;
      if (typeof direct === "string" && direct.length >= 16) return direct;
      if (value.login_info) {
        const nested = extractToken(value.login_info, depth + 1);
        if (nested) return nested;
      }
      if (value.data) {
        const nested = extractToken(value.data, depth + 1);
        if (nested) return nested;
      }
      return null;
    }

    // 仅在提取到新 Token 且与上次不同时推送，避免重复触发 DPAPI 写盘。
    function reportTokenFromResult(channel, result) {
      try {
        const token = extractToken(result, 0);
        if (token && token !== lastToken) {
          lastToken = token;
          sendPipe({ type: "token", token, source: channel, ts: Date.now() });
        }
      } catch (_) {}
    }

    // 包装 ipcMain.handle：保留核心处理器引用，并顺手监听登录 Token、暂停回执与恢复/加速事件（预留二期扩展）。
    const origHandle = ipcMain.handle.bind(ipcMain);
    ipcMain.handle = function (channel, listener) {
      if (typeof channel === "string" && typeof listener === "function") {
        const wrapped = async function (event, ...args) {
          const res = await listener.call(this, event, ...args);
          if (channel === "login" || channel === "get-login-info" || channel === "get-cached-user-info") {
            reportTokenFromResult(channel, res);
          } else if (channel === "pause-user-time") {
            sendPipe({ type: "paused", source: "ipc", ok: true, ts: Date.now() });
          } else if (channel === "recover-user-time" || channel === "start-acc") {
            sendPipe({ type: "resumed", source: channel, ok: true, ts: Date.now() });
          }
          return res;
        };
        if (channel === "pause-user-time" || channel === "get-login-info" || channel === "get-cached-user-info") {
          handlers.set(channel, listener);
        }
        return origHandle(channel, wrapped);
      }
      return origHandle(channel, listener);
    };

    // 为异步 IPC 调用叠加超时竞速，避免退出流程或探测调用因网络异常永久挂起。
    function withTimeout(promise, ms) {
      return Promise.race([
        promise,
        new Promise((_, reject) => setTimeout(() => reject(new Error("timeout")), ms))
      ]);
    }

    // 启动就绪 8 秒后若尚未被动捕获 Token，则主动调用一次只读会话处理器完成首次同步。
    app.whenReady().then(() => {
      setTimeout(async () => {
        if (lastToken) return;
        for (const ch of ["get-login-info", "get-cached-user-info"]) {
          const fn = handlers.get(ch);
          if (!fn) continue;
          try {
            const res = await withTimeout(Promise.resolve(fn({}, undefined)), 3000);
            reportTokenFromResult("probe:" + ch, res);
            if (lastToken) break;
          } catch (_) {}
        }
      }, 8000);
    });

    // 正常退出前先拦下一次 before-quit，限时调用客户端内置暂停；无论成败均放行 app.quit()，保证不会卡死退出。
    app.on("before-quit", (e) => {
      if (quitAllowed) return;
      const pauseFn = handlers.get("pause-user-time");
      if (!pauseFn) return;
      if (quitPauseStarted) {
        e.preventDefault();
        return;
      }
      quitPauseStarted = true;
      e.preventDefault();
      let pausedOk = false;
      Promise.resolve()
        .then(() => withTimeout(Promise.resolve(pauseFn({}, undefined)), 2500))
        .then(() => { pausedOk = true; })
        .catch(() => {})
        .finally(() => {
          sendPipe({ type: "paused", source: "before-quit", ok: pausedOk, ts: Date.now() });
          quitAllowed = true;
          setTimeout(() => { try { app.quit(); } catch (_) {} }, 120);
        });
    });
  })();
} catch (_) {}
{{EndMarker}}
""";
    }
}
