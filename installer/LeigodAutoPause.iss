; LeigodAutoPause Inno Setup 6 安装脚本（零入侵版，无需管理员权限，不修改雷神任何文件）
; 打包前请先执行：
;   dotnet publish src\LeigodAutoPause\LeigodAutoPause.csproj -c Release -r win-x64 -o publish\win-x64
; 然后执行：
;   iscc installer\LeigodAutoPause.iss

#define MyAppName "LeigodAutoPause"
#ifndef MyAppVersion
  #define MyAppVersion "1.0.1"
#endif
#define MyAppExeName "leigod-pause.exe"

[Setup]
AppId={{9F8B3E21-6C47-4A9E-B8A1-2D7F6E5C1001}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
DefaultDirName={localappdata}\Programs\{#MyAppName}
DefaultGroupName={#MyAppName}
OutputDir=..\dist
OutputBaseFilename=LeigodAutoPause-Setup-{#MyAppVersion}
Compression=lzma2/ultra64
SolidCompression=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayIcon={app}\{#MyAppExeName}
SetupIconFile=..\assets\app.ico

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "..\publish\win-x64\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "LeigodAutoPause"; ValueData: """{app}\{#MyAppExeName}"" --daemon"; Flags: uninsdeletevalue

[Icons]
; 不传 --daemon 参数，以便用户从开始菜单手动点击时获得“已在后台启动 / 已在后台运行中”气泡反馈（开机自启仍走 --daemon 保持静默）。
Name: "{group}\启动 {#MyAppName}（后台守护）"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"

[Run]
; 保存雷神路径配置
Filename: "{app}\{#MyAppExeName}"; Parameters: "config --leigod-dir ""{code:GetLeigodDir}"""; Flags: runhidden waituntilterminated; Check: HasValidLeigodDir
; 尝试从官方 llogs 只读同步一次最新 Token（DPAPI 加密保存，不阻塞安装）
Filename: "{app}\{#MyAppExeName}"; Parameters: "sync"; Flags: runhidden waituntilterminated; Check: HasValidLeigodDir
; 立即启动后台隐形守护进程（带 --replace 接管任何残余旧实例；移除 skipifsilent 确保静默升级也自动拉起新版）
Filename: "{app}\{#MyAppExeName}"; Parameters: "--daemon --replace"; Flags: nowait runhidden

[UninstallRun]
Filename: "{app}\{#MyAppExeName}"; Parameters: "uninstall-cleanup"; Flags: runhidden waituntilterminated; RunOnceId: "CleanupLeigodAutoPause"

[Code]
var
  LeigodDirPage: TInputDirWizardPage;
  DetectedLeigodDir: string;

function TryDetectFromUninstall(RootKey: Integer; SubPath: string): string;
var
  Names: TArrayOfString;
  I: Integer;
  DisplayName, InstallLoc: string;
begin
  Result := '';
  if RegGetSubkeyNames(RootKey, SubPath, Names) then
  begin
    for I := 0 to GetArrayLength(Names) - 1 do
    begin
      if RegQueryStringValue(RootKey, SubPath + '\' + Names[I], 'DisplayName', DisplayName) then
      begin
        if (Pos('雷神', DisplayName) > 0) or (Pos('leigod', Lowercase(DisplayName)) > 0) then
        begin
          if RegQueryStringValue(RootKey, SubPath + '\' + Names[I], 'InstallLocation', InstallLoc) then
          begin
            if FileExists(AddBackslash(InstallLoc) + 'leigod.exe') or FileExists(AddBackslash(InstallLoc) + 'resources\app.asar') then
            begin
              Result := RemoveBackslashUnlessRoot(InstallLoc);
              Exit;
            end;
          end;
        end;
      end;
    end;
  end;
end;

procedure InitializeWizard;
begin
  DetectedLeigodDir := TryDetectFromUninstall(HKLM, 'SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall');
  if DetectedLeigodDir = '' then
    DetectedLeigodDir := TryDetectFromUninstall(HKLM, 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall');
  if DetectedLeigodDir = '' then
    DetectedLeigodDir := TryDetectFromUninstall(HKCU, 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall');
  if (DetectedLeigodDir = '') and FileExists('C:\Program Files (x86)\LeiGod_Acc\leigod.exe') then
    DetectedLeigodDir := 'C:\Program Files (x86)\LeiGod_Acc';
  if (DetectedLeigodDir = '') and FileExists('D:\App\LeiGod_Acc\leigod.exe') then
    DetectedLeigodDir := 'D:\App\LeiGod_Acc';

  LeigodDirPage := CreateInputDirPage(
    wpSelectDir,
    '确认雷神加速器安装目录',
    '请选择雷神加速器根目录（工具不会修改雷神任何文件）',
    '本工具采用零入侵方案，仅只读读取官方日志用于自动暂停与降级提醒，不需要管理员权限，卸载时会自动清理全部本地数据。',
    False,
    '');
  LeigodDirPage.Add('雷神加速器安装目录：');
  LeigodDirPage.Values[0] := DetectedLeigodDir;
end;

function GetLeigodDir(Param: string): string;
begin
  Result := LeigodDirPage.Values[0];
end;

function HasValidLeigodDir: Boolean;
begin
  Result := (LeigodDirPage.Values[0] <> '') and (FileExists(AddBackslash(LeigodDirPage.Values[0]) + 'leigod.exe') or FileExists(AddBackslash(LeigodDirPage.Values[0]) + 'resources\app.asar'));
end;

// 覆盖安装或换目录升级前跨目录停止运行中的旧守护：
// 1) 通过隐藏窗口类名发送 WM_APP_STOP_DAEMON ($8003) 优雅停机；
// 2) 每 150ms 轮询等待最多 3000ms 确认窗口销毁；
// 3) 若仍未退出（例如正卡在网络请求中），使用 taskkill 兜底强杀以防文件占用或抢锁失败。
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Hwnd: HWND;
  Retries: Integer;
  ResultCode: Integer;
begin
  Result := '';
  Hwnd := FindWindowByClassName('LeigodAutoPauseHiddenWnd');
  if Hwnd <> 0 then
  begin
    PostMessage(Hwnd, $8003, 0, 0);
    Retries := 0;
    while (FindWindowByClassName('LeigodAutoPauseHiddenWnd') <> 0) and (Retries < 20) do
    begin
      Sleep(150);
      Retries := Retries + 1;
    end;

    if FindWindowByClassName('LeigodAutoPauseHiddenWnd') <> 0 then
    begin
      Exec('taskkill.exe', '/F /IM {#MyAppExeName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
      Sleep(300);
    end
    else
    begin
      Sleep(200);
    end;
  end;
end;
