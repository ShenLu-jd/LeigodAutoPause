# LeigodAutoPause 架构与技术选型说明

本文面向仓库维护者与二次开发者，记录 `LeigodAutoPause` 的核心约束、技术选型依据、工程目录结构、运行链路、性能控制机制与安全边界。

## 1. 架构目标与核心约束

- **零入侵**：不修改雷神客户端 `app.asar`、不注入进程、不开启远程调试端口，避免客户端完整性校验阻断启动。
- **零外部依赖与低权限**：无需管理员权限，无需预装 .NET 运行时，安装后即可在用户会话下静默自启。
- **轻量化常驻**：后台无 GUI 窗口、无常驻托盘图标，实测空闲私有工作集约 `1.6 MB`，活跃监测期间约 `1.9 MB`，稳态 CPU 约 `0–0.1%`。
- **双层兜底**：有可用 `account_token` 时直接幂等调用官方暂停接口；无可用 Token 或未来官方日志脱敏时，切换至防误报提醒链路。

## 2. 技术选型与路线取舍

### 2.1 凭据获取与触发路线对比

| 路线 | 实现思路 | 结论与原因 |
| --- | --- | --- |
| 修改 `app.asar` 补丁 | 解包 Electron 资源，挂钩退出逻辑并读取内存态 Token | **放弃**。雷神 `11.3.3.6` 内置完整性校验，比对 `dist/main/main.js` 不匹配后静默退出。 |
| 官网账号密码/短信登录 API | 用户手动配置或每数天短信重登获取 `account_token` | **放弃**。登录过期频率过高，违背“一次安装、后续无感”的目标。 |
| 零入侵官方日志只读 + DPAPI | 共享只读扫描 `resources\llogs\` 三路日志提取最新 Token，经 DPAPI 加密持久化 | **采用**。免短信重登、不阻断客户端写入，官方改版时可无痛退回降级提醒模式。 |

### 2.2 语言与工具链选择

| 组件 | 选型 | 理由 |
| --- | --- | --- |
| 主程序与运行时 | C# / `.NET 10 Native AOT`（`win-x64`） | 产出约 `5.1 MB` 原生单文件 EXE，零运行时依赖，强类型且易于维护。 |
| 系统交互层 | Win32 P/Invoke（`unsafe` + `ExactSpelling = true`） | 直接调用 Toolhelp、窗口广播、WTS 锁屏通知、DPAPI 与 `Shell_NotifyIconW`，避免反射与 AOT 裁剪告警。 |
| JSON 序列化 | `System.Text.Json` 源生成（`AppJsonContext`） | 兼容 Native AOT，避免运行时反射。 |
| 安装包 | Inno Setup 6 | 支持 `PrivilegesRequired=lowest` 用户级安装、覆盖前停旧与卸载全清理。 |
| CI 与发布 | GitHub Actions（`windows-latest`） | 自动跑单测、发布 Native AOT EXE、编译安装包、生成校验文件并创建 Release。 |

## 3. 工程目录与模块职责

```text
LeigodAutoPause/
├── .github/workflows/ci-release.yml   # CI 单测与 v* 标签自动打包发版流水线
├── assets/app.ico                     # 6 尺寸透明应用图标（绑定 EXE、窗口类与通知）
├── docs/ARCHITECTURE.md               # 本文档
├── installer/LeigodAutoPause.iss      # Inno Setup 6 安装与 3 层跨目录停旧启新脚本
├── src/LeigodAutoPause/
│   ├── LeigodAutoPause.csproj         # Native AOT、低内存 GC 与版本号配置
│   ├── Program.cs                     # 统一入口：守护启动、双击反馈与 CLI 子命令分发
│   ├── Api/
│   │   └── LeigodApiClient.cs         # 主备双域名 failover 暂停/查询客户端（懒加载 HttpClient）
│   ├── Config/
│   │   ├── AppConfig.cs               # config.json 读写模型与默认值
│   │   ├── AppJsonContext.cs          # AOT 兼容 JSON 源生成上下文
│   │   ├── AppPaths.cs                # 数据目录、互斥体名、窗口类名与动态 AppVersion
│   │   └── DpapiTokenStore.cs         # 当前用户作用域 Windows DPAPI 加密 Token 存储
│   ├── Daemon/
│   │   ├── DaemonHost.cs              # 后台主循环、--replace 接管、暂停/提醒调度与冷回收
│   │   ├── SessionGuard.cs            # session.json 会话持久化（断电/蓝屏/无 Token 恢复）
│   │   └── ShutdownWindow.cs          # 不可见顶层 Win32 窗口（关机/休眠/锁屏消息泵）
│   ├── Games/
│   │   ├── GameLibraryScanner.cs      # 15+ 主流 PC 游戏平台安装库与清单扫描器
│   │   ├── GameProcessDetector.cs     # 进程匹配、二级启动器黑名单与本地引擎/全屏识别
│   │   └── GameWatchStateMachine.cs   # 游戏退出 5 分钟防误停宽限状态机
│   ├── Leigod/
│   │   ├── LeigodLocator.cs           # 雷神目录探测与候选 llogs 目录枚举
│   │   └── LlogsScanner.cs            # 三路官方日志只读增量扫描与加速状态解析
│   ├── Logging/
│   │   └── FileLogger.cs              # 滚动脱敏日志（上限 2 MB，自动掩码 Token/手机号）
│   └── Win32/
│       ├── ConsoleHelper.cs           # WinExe CLI 附着控制台、UTF-8 输出与提示符恢复
│       ├── NativeMethods.cs           # 全量 Win32 P/Invoke 声明与辅助方法
│       ├── ProcessSnapshot.cs         # 单次 Toolhelp 快照、PID 路径缓存与可见窗口枚举
│       └── ToastNotifier.cs           # 临时托盘气泡通知（5.5s / 12s 自动销毁）
└── tests/LeigodAutoPause.Tests/       # xUnit 单元测试（34 条）
    ├── DpapiTokenStoreTests.cs        # 加密落盘与往返解密测试
    ├── GameDetectorTests.cs           # 平台解析、黑名单、本地识别、预过滤与复用缓冲测试
    ├── GameWatchStateMachineTests.cs  # 预热、宽限倒计时、重连取消与退出复位测试
    ├── LeigodApiClientTests.cs        # 状态码映射与双域名 WAF failover 测试
    ├── LlogsScannerTests.cs           # 三路提取、跨块读取、增量尾扫与时间戳边界测试
    └── SessionGuardTests.cs           # 会话状态持久化与耗时文案测试
```

## 4. 核心运行链路与状态机

### 4.1 三路日志同步与 DPAPI 存储

- `LlogsScanner.ExtractLatestToken` 按时间择新只读扫描三路官方日志：`http-*.log`（URL 查询参数 `account_token=`）、`socket-*.log`（`method=100014` 鉴权帧）与 `main-*.log`（加速通知 JSON 备份源）。
- 以 `FileShare.ReadWrite | FileShare.Delete` 打开句柄，不阻断雷神写入与日志滚动。
- 提取到新 Token 后立即更新内存热缓存，清除失效标记，并由 `DpapiTokenStore` 经 Windows DPAPI 加密写入 `token.dat`。

### 4.2 系统关机、休眠与锁屏延后提醒

- `ShutdownWindow` 创建不可见顶层窗口（非 `HWND_MESSAGE`，确保能收到广播），监听 `WM_QUERYENDSESSION`、`WM_ENDSESSION`、`WM_POWERBROADCAST` 与自定义停机消息 `WM_APP_STOP_DAEMON`（`0x8003`）。
- 收到关机或睡眠事件时，若有可用 Token 则短超时（2s × 最多 2 次）同步抢停；失败或无 Token 且雷神疑似未暂停时写入 `session.json` 供下次开机/唤醒补停或强提醒。
- 注册 `WTSRegisterSessionNotification` 监听锁屏/解锁，并配合 `SHQueryUserNotificationState` 判断 `QUNS_NOT_PRESENT`：锁屏期间暂缓弹窗（避免气泡被系统吞掉），待解锁桌面后再补弹。

### 4.3 游戏退出防误停状态机

```text
Idle ──(检测到活跃游戏)──> WarmingUp ──(持续 >= 15s)──> Playing
  ▲                            │                          │
  │                     (不足 15s 消失)            (全部游戏退出)
  │                            │                          ▼
  └────────(归零触发暂停)──────┴────(重连/切游戏)── GraceCountdown (默认 300s)
```

- 平台覆盖：Steam（含多盘 `libraryfolders.vdf`）、Epic（含 `MainWindowProcessName`）、GOG、Xbox/PCGP、Riot、Ubisoft、EA、Rockstar、Battle.net、HoYoPlay/米哈游、Wargaming、Gaijin、WeGame、Amazon 与 itch.io。
- 过滤规则：内置各平台客户端、二级启动器（CDPR REDlauncher / Paradox / 2K 遗留）、反作弊、崩溃上报、Steam 常驻工具（如 Wallpaper Engine）与 35 个系统后台进程。
- 非平台本地游戏：结合可见窗口引擎/SDK 目录指纹（Unity / Unreal / Steam/EOS/DLSS/Bink/FMOD 等）与 `QUNS_RUNNING_D3D_FULL_SCREEN` 独占全屏进程检测，外加 CLI 白名单/黑名单兜底。

### 4.4 云端暂停与防假暂停策略

- `LeigodApiClient` 顺序请求 `webapi.leigod.com` 与 `webapi.nn.com`，遇到 HTTP `418`、`CloudWAF` 或网络超时时自动切换备用域名。
- 由于 PC 端恢复加速后服务端 `pause_status_id` 可能仍停留在 `1`（假暂停），守护不据此跳过暂停，而是直接幂等调用 `/api/user/pause`，将 `400803`（已暂停）视为成功且保持静默。

## 5. 性能与内存控制机制

### 5.1 核心优化手段

- **日志层**：`ForEachTailLineReverse` 使用双 `64 KiB` `ArrayPool<byte>` 租用缓冲（避开 85 KiB LOH 门槛）倒序扫描；每行先经 `ReadOnlySpan<byte>` 字节级 SIMD/ASCII 预过滤，不匹配的行不调用 `Encoding.UTF8.GetString`；文件追加写入时仅增量扫描 `[上次长度 - 64 KiB .. 新长度]`，未命中新 Token 时保留历史命中。
- **进程扫描层**：`ProcessSnapshot.ScanProcesses` 将雷神存活检测与候选游戏进程采集合为单次 Toolhelp 快照；先用 `AlternateLookup<ReadOnlySpan<char>>` 零分配跳过系统与黑名单进程；命中 `(PID, ExeName)` 缓存直接复用路径，跳过 `OpenProcess`；空闲态游戏检测降频至 4 秒，游戏中与倒计时保持 2 秒；复用 `_reusableSeenPids`、`_reusableVisiblePids`、`_reusableCandidates` 与 `_reusableActiveGames`。
- **GC 与网络层**：`.csproj` 关闭 Server / Concurrent / RetainVM GC 与 HTTP 活动追踪，配置 `System.GC.ConserveMemory = 9`；`LeigodApiClient` 改为懒加载 `HttpClient`（空闲连接池超时 30 秒，生命周期 2 分钟）；启动冷路径、10 分钟扫库、每 2 分钟托管堆超 `3 MiB` 以及自动暂停结束 6.5 秒后执行压缩回收与 `SetProcessWorkingSetSize(-1, -1)`。

### 5.2 实测演变对比（Windows 10/11 x64）

| 阶段 | 私有工作集 `PrivWS` | 私有提交 `PrivBytes` | 说明 |
| --- | --- | --- | --- |
| 优化前初版（`v1.0.0`） | `29.36 MB`（峰值 `48.60 MB`） | `32.49 MB` | 每 30 秒全量 `ReadToEnd` 读 9.3 MiB 日志进 LOH，双快照盲查全进程 |
| 第一轮优化（`f202d62`） | `18.40 MB`（峰值 `25.65 MB`） | `22.26 MB` | `socket-*.log` 持续追加且无 `100014`，每 30 秒全量解码 3,491 行 |
| 第二轮优化（`df98a40`） | `2.60 MB` / 暂停后 `4.58 MB` | `8.29 MB` | 字节级预过滤 + 64 KiB 重叠增量尾扫 + 强制压缩冷回收 |
| 当前版本（`v1.0.1`） | 空闲 `1.60 MB` / 活跃 `1.91 MB` | `6.52 MB` | 复用活跃游戏列表 + 暂停 6.5 秒后冷回收；活跃 228s `PrivBytes` 仅 `+0.02 MB` |

## 6. 安装升级与自动发版机制

- **动态版本号**：`AppPaths.AppVersion` 从程序集元数据读取三段式版本，随 CI `-p:Version` 自动同步至 `--help`、`status` 与守护启动日志。
- **3 层跨目录停旧启新**：
  1. `LeigodAutoPause.iss` 的 `PrepareToInstall` 通过 `FindWindowByClassName('LeigodAutoPauseHiddenWnd')` 跨目录向运行中旧守护投递 `WM_APP_STOP_DAEMON`（`$8003`）。
  2. 每 `150 ms` 轮询最多 `3000 ms` 确认旧窗口销毁；超时未退时调用 `taskkill.exe /F /IM leigod-pause.exe` 兜底。
  3. `[Run]` 移除 `skipifsilent` 并带 `--daemon --replace` 启动新版；新版若抢互斥体失败会再次发停机信号并等待最多 `4 s` 接管。
- **终端体验**：`ConsoleHelper.RestorePromptIfAttached` 在交互终端运行 `WinExe` CLI 结束且输入缓冲为空时，向父控制台注入一对 `VK_RETURN` 并 `FreeConsole()`，避免用户多按一次回车。
- **CI/CD 发布**：`.github/workflows/ci-release.yml` 在 `master` / `main` push 及 PR 时运行 `Release` 全量单测；在推送 `v*` 标签时以 `fetch-depth: 0` 检出，发布 Native AOT EXE、编译 Inno Setup 安装包、生成 `SHA256SUMS.txt`，并读取 `git tag -a` 附注正文（自动补 `Full Changelog` 对比链接）创建 GitHub Release。

## 7. 数据存储与隐私安全边界

所有本地文件均位于 `%LocalAppData%\LeigodAutoPause\`：

| 文件 | 内容 | 安全边界 |
| --- | --- | --- |
| `config.json` | 功能开关、宽限秒数、雷神目录与黑白名单 | 无凭据信息 |
| `token.dat` | 经 Windows DPAPI 加密的 `account_token` | 仅当前 Windows 用户账户可解密，绝不明文落盘 |
| `session.json` | 活跃会话、待补停/待提醒标志与时间戳 | 无凭据信息 |
| `app.log` | 滚动运行日志（上限 `2 MB`） | `FileLogger.MaskSecrets` 自动脱敏长 Token 与手机号 |

- **网络边界**：仅在暂停或 `status` 查询时访问雷神官方域名（`webapi.leigod.com` / `webapi.nn.com`），不向任何第三方服务器发送数据。
- **卸载清理**：卸载时调用 `leigod-pause uninstall-cleanup`，停止后台守护、移除 `HKCU\...\Run\LeigodAutoPause` 自启键并删除数据目录。
