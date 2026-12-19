# LeigodAutoPause（零入侵双日志版）

雷神加速器**退出、系统关机/休眠与游戏进程退出自动暂停 + 降级智能提醒**后台隐形守护工具（C# `.NET 10 Native AOT` + CLI 管理，零文件修改、零管理员权限、零外部运行时依赖）。

## 核心特性

- **完全零入侵**：不修改 `app.asar`、不注入进程、不开启调试端口，雷神更新（如 `11.3.3.6` 反篡改自检）绝不影响启动。
- **三路官方日志同步 Token**：以共享只读方式读取雷神官方 `resources\llogs\http-*.log`、`socket-*.log` 与 `main-*.log`（兼容 AppData 回退目录），提取最新 `account_token` 并通过 Windows DPAPI 加密持久化，免除频繁短信登录。
- **二期：游戏退出 5 分钟防误停自动暂停**：
  - 自动探测 Steam（支持多盘 `libraryfolders.vdf`）、Epic（含 `MainWindowProcessName`）、GOG Galaxy、Xbox/PCGP、Riot、Ubisoft、EA、Rockstar、Battle.net、HoYoPlay/米哈游、Wargaming、Gaijin、WeGame、Amazon 与 itch.io，内置二级启动器（CDPR REDlauncher / Paradox / 2K 遗留）、反作弊、崩溃上报与 Steam 常驻工具黑名单。
  - 非平台本地单机游戏支持三层零配置识别：可见窗口游戏引擎/SDK 目录指纹（Unity / Unreal / Steam/EOS/DLSS/Bink/FMOD 等）+ 独占全屏 Direct3D 前台进程检测 + CLI 白名单兜底。
  - 防误停宽限状态机：`Idle → WarmingUp (≥15s) → Playing → GraceCountdown (默认 300s) → 自动暂停`；重连/切游戏立即取消倒计时，挂加速下载不误停。
- **双层防线（自动暂停 + 降级智能提醒）**：
  - **主路径（有可用 Token）**：雷神退出或系统关机/休眠时立即调用 `/api/user/pause`（双域名自动 failover，400803 幂等视为已暂停）；断网或突然断电遗留的会话会在下次开机/唤醒后自动补停。
  - **降级态（无 Token / 未来官方脱敏日志）**：先核查 `main-*.log` 是否存在 `ipc handle pause-user-time` 避免误报；普通关闭立即弹出警告提醒，关机时短暂提示（约 3.5 秒，不死锁）并落盘状态，下次开机/唤醒在桌面解锁后弹强提醒并注明已过去时长。
- **纯后台隐形运行**：无 GUI 窗口、无常驻托盘图标，仅在暂停成功或需要强提醒时弹出带系统提示音的短暂气泡通知。

## 开发与构建（Rider 2026 / CLI）

直接使用 **Rider 2026** 打开 `LeigodAutoPause.sln` 即可调试与运行测试。

### 运行单元测试

```powershell
dotnet test LeigodAutoPause.sln
```

### 发布 Native AOT 单文件 EXE

```powershell
dotnet publish src\LeigodAutoPause\LeigodAutoPause.csproj -c Release -r win-x64 -o publish\win-x64
```

### 制作安装包（需 Inno Setup 6）

```powershell
winget install --id JRSoftware.InnoSetup -e
iscc installer\LeigodAutoPause.iss
```

## 常用 CLI 命令

```powershell
leigod-pause status                           # 查看守护、雷神、加速状态、日志源与 Token 状态
leigod-pause games                            # 查看已扫描游戏库目录与当前活跃游戏进程
leigod-pause game add <exe或目录>             # 添加非平台独立游戏白名单
leigod-pause game ignore <exe>                # 添加误报进程忽略黑名单
leigod-pause game list                        # 查看自定义白名单与黑名单
leigod-pause config --watch-games on|off      # 开关游戏退出自动暂停
leigod-pause config --game-grace 300          # 设置退出宽限倒计时（秒，默认 300）
leigod-pause doctor                           # 只读自检安装目录与官方日志健康度（不输出明文 Token）
leigod-pause sync                             # 立即从官方 llogs 只读同步并加密保存 Token
leigod-pause pause                            # 手动立即暂停一次
leigod-pause logs [行数]                       # 查看 app.log 路径与最近 N 行日志（默认 30）
leigod-pause test-notify [warn]               # 弹出带系统提示音的测试气泡通知
leigod-pause --daemon --simulate-no-token     # 纯内存模拟无 Token 降级态（不修改 token.dat）
leigod-pause config --notify off              # 关闭暂停成功提示音通知
leigod-pause config --fallback-reminder on    # 开关无 Token 降级强提醒
leigod-pause config --shutdown-warn on        # 开关无 Token 关机短暂提示
leigod-pause stop                             # 停止后台守护进程
```

## 数据与隐私

所有运行数据存于 `%LocalAppData%\LeigodAutoPause\`：
- `config.json`：功能开关与雷神目录配置；
- `token.dat`：Windows DPAPI（当前用户作用域）加密的 Token，绝不明文落盘；
- `session.json`：会话运行态标记（用于断电、蓝屏与无 Token 关机后开机补停/提醒）；
- `app.log`：滚动运行日志（上限 2MB），自动脱敏长 Token 与手机号。
