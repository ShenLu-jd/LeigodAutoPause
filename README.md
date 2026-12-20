# LeigodAutoPause

[![Release](https://img.shields.io/github/v/release/ShenLu-jd/LeigodAutoPause?style=flat-square&label=release)](https://github.com/ShenLu-jd/LeigodAutoPause/releases/latest)
[![CI](https://img.shields.io/github/actions/workflow/status/ShenLu-jd/LeigodAutoPause/ci-release.yml?style=flat-square&label=CI)](https://github.com/ShenLu-jd/LeigodAutoPause/actions/workflows/ci-release.yml)
[![License](https://img.shields.io/github/license/ShenLu-jd/LeigodAutoPause?style=flat-square)](LICENSE)
![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0078D4?style=flat-square)
![Runtime](https://img.shields.io/badge/.NET%2010-Native%20AOT-512BD4?style=flat-square)

雷神加速器**零入侵自动暂停与关机兜底提醒**后台隐形守护工具：在关闭雷神客户端、关机/重启、睡眠/休眠及游戏退出满 5 分钟时自动暂停加速时长，无需账号密码、无需管理员权限、不修改雷神任何文件。

| 指标 | 实测表现（Windows 10/11 x64） |
| --- | --- |
| 后台常驻内存 | 常驻约 **`1–5 MB`** |
| CPU 占用 | 稳态 **`0–0.1%`** |
| 安装包 / 单文件体积 | `Setup.exe` 约 **`4.1 MB`**，Native AOT EXE 约 **`5.1 MB`** |
| 外部依赖 | **零依赖**（无需安装 .NET 运行时） |
| 入侵程度 | **完全零入侵**（不改 `app.asar`、不注入进程、无调试端口） |

## 快速安装与使用

1. 前往 [GitHub Releases](https://github.com/ShenLu-jd/LeigodAutoPause/releases/latest) 下载最新的安装包（`LeigodAutoPause-Setup-*.exe`）。
2. 双击运行安装向导（会自动探测雷神加速器安装目录，无需管理员权限）。
3. 安装完成后，守护进程立即在后台隐形启动并配置开机静默自启，**无需任何手动登录或额外配置**。

日常小提示：
- **手动重启守护**：如果你曾在任务管理器结束了 `leigod-pause.exe`，只需从开始菜单点击「启动 LeigodAutoPause（后台守护）」或直接双击 `leigod-pause.exe`，程序会在后台重新拉起并弹出气泡提示。
- **彻底卸载**：通过 Windows「设置 → 应用」或开始菜单卸载项卸载，会自动停止后台守护、移除开机自启并清理全部本地数据。

## 核心特性

### 1. 完全零入侵与免频繁短信登录
- 以共享只读方式读取雷神官方滚动日志（`resources\llogs\http-*.log`、`socket-*.log` 与 `main-*.log`，兼容 AppData 回退目录），不阻断雷神写入，不触发新版客户端反篡改自检。
- 采用原始 UTF-8 字节层零分配预过滤与 64 KiB 重叠增量尾扫，提取最新 `account_token` 后使用 **Windows DPAPI（当前用户作用域）** 加密保存至本地，免去每隔几天短信重登的烦恼。

### 2. 全场景自动暂停
- **关闭雷神自动暂停**：检测到 `leigod.exe` 退出后延迟二次确认（防客户端更新重启误判），立即调用 `/api/user/pause`。
- **关机 / 重启 / 睡眠 / 休眠抢停**：通过隐藏顶层 Win32 窗口接收 `WM_QUERYENDSESSION` 与 `WM_POWERBROADCAST` 广播，在系统休眠或关机前同步完成暂停。
- **断网与断电恢复补停**：会话状态持久化落盘；若关机瞬间断网或遭遇突然断电/蓝屏，下次开机或唤醒后自动补停。
- **幂等双域名容错**：支持 `webapi.leigod.com` 与 `webapi.nn.com` 自动切换；将 `400803`（已暂停）视为幂等成功且静默不打扰。

### 3. 游戏退出 5 分钟防误停自动暂停
- **15+ 主流 PC 游戏平台自动探测**：支持 Steam（含多盘 `libraryfolders.vdf`）、Epic（含 `MainWindowProcessName`）、GOG Galaxy、Xbox/PCGP、Riot、Ubisoft、EA、Rockstar、Battle.net、HoYoPlay/米哈游、Wargaming、Gaijin、WeGame、Amazon 与 itch.io。
- **智能黑名单过滤**：内置各平台客户端、二级弹窗启动器（CDPR REDlauncher / Paradox / 2K 遗留）、反作弊服务、崩溃上报及 Steam 常驻工具（如 Wallpaper Engine）排除列表，避免误判与常驻无法暂停。
- **本地非平台单机游戏零配置识别**：结合可见窗口游戏引擎/SDK 目录指纹（Unity / Unreal / Steam / EOS / DLSS / Bink / FMOD 等）、独占全屏 Direct3D 前台检测，以及 CLI 自定义白名单兜底。
- **防误停宽限状态机**：`Idle → WarmingUp (≥15s) → Playing → GraceCountdown（默认 300s）→ 自动暂停`；重连或切换游戏立即取消倒计时，挂机加速下载不误停。

### 4. 双层防线降级智能提醒
若本地无可用 Token（或未来雷神官方对日志脱敏），工具会自动切换至防误报提醒模式：
- 先核查 `main-*.log` 是否存在近期 `ipc handle pause-user-time` 手动暂停记录，避免用户已手动暂停仍误报。
- 普通退出立即弹出带系统提示音的警告气泡；关机时短暂提示约 3.5 秒（绝不死锁关机）并落盘待提醒状态。
- 下次开机或睡眠唤醒后，自动等待桌面解锁（避免气泡被锁屏界面吞掉），再弹出强提醒并注明已过去时长。

### 5. 极致轻量化与隐形体验
- 无 GUI 主窗口、无常驻托盘图标，仅在真正执行暂停或需要强提醒时弹出短暂气泡通知。
- 采用单次 Toolhelp 进程快照、零分配进程名预过滤、PID 路径缓存、空闲态降频轮询与懒加载 `HttpClient`，稳态 CPU 约 `0–0.1%`，内存基本控制在 `1–5 MB`。

## 常用 CLI 命令

在安装目录下打开终端即可使用（输入 `leigod-pause --help` 查看完整说明）：

```powershell
leigod-pause status                           # 查看守护、雷神、加速状态、日志源与 Token 状态
leigod-pause games                            # 查看已扫描游戏库目录与当前活跃游戏进程
leigod-pause game add <exe或目录>             # 添加非平台独立游戏白名单
leigod-pause game remove <exe或目录>          # 移除自定义游戏白名单
leigod-pause game ignore <exe>                # 添加误报进程忽略黑名单（最高优先级）
leigod-pause game unignore <exe>              # 取消忽略指定进程
leigod-pause game list                        # 查看自定义白名单与黑名单
leigod-pause config --watch-games on|off      # 开关游戏退出自动暂停
leigod-pause config --game-grace 300          # 设置退出宽限倒计时（秒，范围 30–1800，默认 300）
leigod-pause config --leigod-dir <路径>       # 手动指定雷神安装目录
leigod-pause config --notify on|off           # 开关暂停成功提示音通知
leigod-pause config --fallback-reminder on|off # 开关无 Token 降级强提醒
leigod-pause config --shutdown-warn on|off    # 开关无 Token 关机短暂提示
leigod-pause doctor                           # 只读自检安装目录与官方日志健康度（不输出明文 Token）
leigod-pause sync                             # 立即从官方 llogs 只读同步并加密保存 Token
leigod-pause pause                            # 手动立即暂停一次
leigod-pause logs [行数]                       # 查看 app.log 路径与最近 N 行日志（默认 30）
leigod-pause test-notify [warn]               # 弹出带系统提示音的测试气泡通知
leigod-pause stop                             # 停止后台守护进程
```

## 常见问题（FAQ）

**Q：为什么不采用修改 `app.asar` 的方案？**  
雷神加速器新版（如 `11.3.3.6`）内置了 `app.asar` 完整性自检，直接改动客户端文件会导致雷神静默退出无法启动。零入侵只读日志方案彻底避开了这一风险，官方升级也无需重打补丁。

**Q：游戏退出触发自动暂停后，雷神客户端界面为什么没有立刻刷新成“已暂停”？**  
本工具通过雷神官方云端接口执行暂停，云端计时在收到通知时已真实停止；雷神桌面客户端界面有时存在本地状态刷新延迟。你可以手动刷新雷神界面、查看手机 App，或运行 `leigod-pause status` 核验最新结果。

**Q：如果以后雷神升级不再往日志输出 Token 怎么办？**  
程序不会报错崩溃，而是无缝进入「降级智能提醒」模式：关闭雷神、关机或睡眠前疑似未暂停时弹出带提示音的提醒，并在下次解锁桌面后补充强提醒。

## 数据存储与隐私安全

所有运行数据仅保存在本机 `%LocalAppData%\LeigodAutoPause\` 目录，**不会向任何第三方服务器上传数据**（仅在暂停/查询时访问雷神官方 API）：
- `config.json`：功能开关、宽限时间与雷神目录配置；
- `token.dat`：经 Windows DPAPI（当前用户作用域）加密的 Token，绝不明文落盘；
- `session.json`：会话运行态标记（用于断电、蓝屏与无 Token 关机后开机补停/提醒）；
- `app.log`：滚动运行日志（上限 2 MB），自动对长 Token 与手机号脱敏。

## 从源码构建（开发者）

项目模块职责、技术选型依据与内存控制细节见 [架构与技术选型说明](docs/ARCHITECTURE.md)。

环境要求：Windows 10/11 x64、`.NET 10 SDK`、Windows SDK（Native AOT 链接所需）以及 [Inno Setup 6](https://jrsoftware.org/isinfo.php)（仅打包安装包时需要）。可直接用 Rider 2026 或 Visual Studio 打开 `LeigodAutoPause.sln`。

```powershell
# 1. 运行 Release 全量单元测试
dotnet test LeigodAutoPause.sln -c Release --nologo

# 2. 发布 Native AOT 单文件 EXE
dotnet publish src\LeigodAutoPause\LeigodAutoPause.csproj -c Release -r win-x64 -o publish\win-x64 --nologo

# 3. 制作 Inno Setup 6 安装包（输出至 dist\）
iscc installer\LeigodAutoPause.iss
```

## 免责声明与开源协议

- 本项目为个人开源学习与效率辅助工具，与雷神加速器官方无任何隶属、合作或授权关系。
- 使用本工具产生的任何账号或计时争议，作者不承担责任；请通过官方正规渠道使用相关服务。
- 本项目基于 [MIT License](LICENSE) 开源。
