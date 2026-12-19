# LeigodAutoPause（一期）

雷神加速器**退出与系统关机/休眠自动暂停**后台隐形守护工具（C# `.NET 10 Native AOT` + 纯 C# `app.asar` 轻补丁自愈 + CLI 管理，零外部运行时依赖）。

## 一期核心特性

- **纯后台隐形运行**：无 GUI 窗口、无常驻托盘图标，仅在真正执行暂停成功时弹出一条约 5 秒后自动消失的轻通知（可通过 CLI 关闭）。
- **双保险自动暂停**：
  - 正常退出雷神：注入 `dist/main/main.js` 的轻补丁通过 Electron `before-quit` 直接调用客户端内置 `pause-user-time`；
  - 强杀 / 崩溃 / 关机 / 注销 / 休眠：隐藏 Win32 顶层窗口监听 `WM_QUERYENDSESSION` / `WM_ENDSESSION` / `WM_POWERBROADCAST`，配合 `leigod.exe` 进程监测，使用 Windows DPAPI 加密缓存的 Token 直接幂等调用 `/api/user/pause`（双域名自动 failover）。
- **零 Node.js 纯 C# ASAR 补丁与自愈**：无需安装 Node.js 或开启 `9222` 调试端口；首次打补丁前自动备份官方原版，雷神更新覆盖后自动检测并静默重打补丁。
- **二期扩展预留**：Named Pipe 协议采用带 `type` 字段的 JSON 消息，二期可直接新增 `acc_state` 推送当前加速游戏进程。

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
leigod-pause status                                 # 查看守护、雷神、补丁与 Token 状态
leigod-pause doctor                                 # 自检安装目录、写权限与补丁完整性
leigod-pause pause                                  # 手动立即暂停一次
leigod-pause patch [--dir 路径] [--force]           # 检查/注入 app.asar 轻补丁
leigod-pause restore [--dir 路径]                   # 还原官方原版 app.asar
leigod-pause config --notify off                    # 关闭暂停气泡通知
leigod-pause stop                                   # 停止后台守护进程
```

## 数据与隐私

所有运行数据存于 `%LocalAppData%\LeigodAutoPause\`：
- `config.json`：功能开关与雷神目录配置；
- `token.dat`：Windows DPAPI（当前用户作用域）加密的 Token，绝不明文落盘；
- `app.log`：滚动运行日志（上限 2MB），自动脱敏长 Token 与手机号。
