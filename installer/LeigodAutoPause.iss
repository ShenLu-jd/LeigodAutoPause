; LeigodAutoPause Inno Setup 6 安装脚本
; 打包前请先执行：
;   dotnet publish src\LeigodAutoPause\LeigodAutoPause.csproj -c Release -r win-x64 -o publish\win-x64
; 然后执行：
;   iscc installer\LeigodAutoPause.iss

#define MyAppName "LeigodAutoPause"
#define MyAppVersion "1.0.0"
#define MyAppExeName "leigod-pause.exe"

[Setup]
AppId={{9F8B3E21-6C47-4A9E-B8A1-2D7F6E5C1001}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
OutputDir=..\dist
OutputBaseFilename=LeigodAutoPause-Setup-{#MyAppVersion}
Compression=lzma2/ultra64
SolidCompression=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayIcon={app}\{#MyAppExeName}

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "..\publish\win-x64\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "LeigodAutoPause"; ValueData: """{app}\{#MyAppExeName}"" --daemon"; Flags: uninsdeletevalue

[Run]
; 一次性为雷神 resources 目录授当前用户修改权限，日后雷神更新覆盖 app.asar 时可静默自动重打补丁（无需再弹 UAC）。
Filename: "icacls.exe"; Parameters: """{code:GetLeigodResourcesDir}"" /grant ""{username}:(OI)(CI)M"" /T /Q"; Flags: runhidden waituntilterminated; Check: HasValidLeigodDir
; 保存雷神路径配置
Filename: "{app}\{#MyAppExeName}"; Parameters: "config --leigod-dir ""{code:GetLeigodDir}"""; Flags: runhidden waituntilterminated; Check: HasValidLeigodDir
; 尝试打轻补丁（若雷神正在运行，会自动推迟到退出雷神后静默完成）
Filename: "{app}\{#MyAppExeName}"; Parameters: "patch --dir ""{code:GetLeigodDir}"""; Flags: runhidden waituntilterminated; Check: HasValidLeigodDir
; 立即启动后台隐形守护进程
Filename: "{app}\{#MyAppExeName}"; Parameters: "--daemon"; Flags: nowait runhidden skipifsilent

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
            if FileExists(AddBackslash(InstallLoc) + 'resources\app.asar') then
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
  if (DetectedLeigodDir = '') and FileExists('C:\Program Files (x86)\LeiGod_Acc\resources\app.asar') then
    DetectedLeigodDir := 'C:\Program Files (x86)\LeiGod_Acc';
  if (DetectedLeigodDir = '') and FileExists('D:\App\LeiGod_Acc\resources\app.asar') then
    DetectedLeigodDir := 'D:\App\LeiGod_Acc';

  LeigodDirPage := CreateInputDirPage(
    wpSelectDir,
    '确认雷神加速器安装目录',
    '请选择包含 resources\app.asar 的雷神加速器根目录',
    '安装程序将一次性授予该目录的 resources 子目录修改权限，以便雷神更新后后台静默自动维护补丁。卸载时会自动还原官方原版 app.asar。',
    False,
    '');
  LeigodDirPage.Add('雷神加速器安装目录：');
  LeigodDirPage.Values[0] := DetectedLeigodDir;
end;

function GetLeigodDir(Param: string): string;
begin
  Result := LeigodDirPage.Values[0];
end;

function GetLeigodResourcesDir(Param: string): string;
begin
  Result := AddBackslash(LeigodDirPage.Values[0]) + 'resources';
end;

function HasValidLeigodDir: Boolean;
begin
  Result := (LeigodDirPage.Values[0] <> '') and FileExists(AddBackslash(LeigodDirPage.Values[0]) + 'resources\app.asar');
end;
