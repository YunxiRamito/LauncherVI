; Launcher VI 安装器（Inno Setup 6）
; 构造：ISCC.exe /DAppFiles=<发布目录> /DOutputDir=<输出目录> /DAppVersion=<版本> /DPrereqExe=<运行时助手> installer.iss
;
; 职责边界：安装器只管「选目录 + 装文件 + 快捷方式 + 卸载项」。
; 主程序使用自包含 .NET 与 Windows App SDK，不依赖目标电脑预装 Windows App Runtime。
; LauncherVI.Prereq.exe 只补齐仍需系统安装的 .NET / VC++ 组件。

#ifndef AppVersion
  #define AppVersion "0.1.0.1"
#endif
#ifndef AppFiles
  #define AppFiles "..\..\.preview\publish\alpha1"
#endif
#ifndef OutputDir
  #define OutputDir "..\..\.preview\publish\setup"
#endif
#ifndef PrereqExe
  #define PrereqExe "..\..\.preview\publish\prereq\LauncherVI.Prereq.exe"
#endif
#define AppIcon "..\..\assets\launcher-vi.ico"
#ifdef LauncherLegacyUpgrade
  #ifdef LauncherPreview
    #error Legacy upgrade and side-by-side preview are mutually exclusive
  #endif
#endif
#define StableGuid "8E4A1D2C-5F3B-4C7E-9A16-2B0D7C41E5A9"
#ifdef LauncherPreview
  #define ProductGuid "96350D70-841F-41AE-95D7-020230C7BCA5"
  #define ProductName "Launcher VI Preview"
  #define ProductFolder "LauncherVI-Preview"
#else
  #define ProductGuid StableGuid
  #define ProductName "Launcher VI"
  #define ProductFolder "LauncherVI"
#endif
#define AppId "{{" + ProductGuid + "}"

[Setup]
AppId={#AppId}
AppName={#ProductName}
AppVersion={#AppVersion}
AppVerName={#ProductName} {#AppVersion}
AppPublisher=ramirinko
AppPublisherURL=https://vi.ramirinko.top
AppSupportURL=https://vi.ramirinko.top
#ifdef LauncherLegacyUpgrade
DefaultDirName={code:LegacyDirectory}
#else
DefaultDirName={localappdata}\{#ProductFolder}\app
#endif
DefaultGroupName={#ProductName}
DisableProgramGroupPage=yes
; 每用户安装，不需要管理员；目录可改
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir={#OutputDir}
#ifdef LauncherLegacyUpgrade
OutputBaseFilename=LauncherVI-Upgrade-{#AppVersion}
UsePreviousAppDir=no
DisableDirPage=yes
#else
OutputBaseFilename=LauncherVI-Setup-{#AppVersion}
#endif
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ShowLanguageDialog=no
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayIcon={app}\LauncherVI.exe
UninstallDisplayName={#ProductName}
SetupIconFile={#AppIcon}
DisableWelcomePage=no
CloseApplications=yes
RestartApplications=no
VersionInfoVersion={#AppVersion}
VersionInfoProductVersion={#AppVersion}
VersionInfoProductName={#ProductName}
VersionInfoDescription={#ProductName} 安装程序

[Languages]
Name: "zhcn"; MessagesFile: "{#SourcePath}\ChineseSimplified.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

#ifdef LauncherLegacyUpgrade
[CustomMessages]
zhcn.UpgradeMissing=未找到可覆盖的 Launcher VI 0.x 或 1.x 安装。请使用原安装账户和相同的安装权限，或改用独立预览版安装器。
en.UpgradeMissing=No eligible Launcher VI 0.x or 1.x installation was found. Use the original account and install mode, or use the separate Preview installer.
zhcn.UpgradeConfirm=将 Launcher VI %1 原地升级到 2.0 预览版？%n%n%2%n%n程序文件会被替换，继续使用原有数据和设置。请先备份存档、Mod 和配置。预览版需手动更新。要退回旧版，需重新安装旧版并按需还原备份。
en.UpgradeConfirm=Replace Launcher VI %1 with the 2.0 preview in this folder?%n%n%2%n%nThe preview will use your existing data and settings. Back up saves, mods and settings first. Updates are manual. To go back, reinstall the old version and restore your backup if needed.
zhcn.UpgradeChanged=旧版目录或版本已变化。请退出安装程序并重新检查原安装位置。
en.UpgradeChanged=The installation folder or version has changed. Exit Setup and check the original installation.
#endif

[Tasks]
Name: "desktopicon"; Description: "在桌面创建快捷方式"; GroupDescription: "附加图标"

#ifndef LauncherLegacyUpgrade
[InstallDelete]
; 0.2.1.x 及以前的布局把 InfoHost 的整套运行时放在 info-host\（210 MB）。新版本不再发布这个
; 目录（InfoHost 与启动器同目录、共享同一份运行时），而 Inno 不会自动删掉旧版本装进去的文件。
; 不收拾的话，覆盖安装完会在磁盘上留一份 210 MB 的孤儿。
Type: filesandordirs; Name: "{app}\info-host"
; 镜像控制台（日志模式）的回显程序从 0.2.1.3 起由启动器自己兼任（同一份自包含运行时），
; 不再发布 LauncherVI.ConsoleHost.*。旧版本装进去的那几个文件是框架依赖的，一跑就弹
; 「You must install or update .NET」（0x80008096）；虽然没人再启动它，留着只会误导排查。
Type: files; Name: "{app}\LauncherVI.ConsoleHost.exe"
Type: files; Name: "{app}\LauncherVI.ConsoleHost.dll"
Type: files; Name: "{app}\LauncherVI.ConsoleHost.deps.json"
Type: files; Name: "{app}\LauncherVI.ConsoleHost.runtimeconfig.json"

#endif

[Files]
Source: "{#AppFiles}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#PrereqExe}"; DestDir: "{tmp}"

[Icons]
Name: "{group}\{#ProductName}"; Filename: "{app}\LauncherVI.exe"; WorkingDir: "{app}"
Name: "{group}\卸载 {#ProductName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#ProductName}"; Filename: "{app}\LauncherVI.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
; 先补运行时（缺什么装什么），再拉起启动器
Filename: "{app}\LauncherVI.exe"; Description: "启动 {#ProductName}"; Flags: nowait postinstall skipifsilent; Check: PrerequisitesReady

[Code]
var
  RuntimeReady: Boolean;
#ifdef LauncherLegacyUpgrade
  ConfirmedFolder, ConfirmedVersion: String;
#endif

function PrerequisitesReady(): Boolean;
begin
  Result := RuntimeReady;
end;

#ifdef LauncherLegacyUpgrade
function LegacyDirectory(Param: String): String;
begin
  Result := ConfirmedFolder;
end;

function SharesFolder(const First, Second: String): Boolean;
var
  A, B: String;
begin
  A := Uppercase(AddBackslash(ExpandFileName(First)));
  B := Uppercase(AddBackslash(ExpandFileName(Second)));
  Result := (Pos(A, B) = 1) or (Pos(B, A) = 1);
end;

// This installer owns the original AppId. Only an existing install under that same hive may be updated.
function LegacyTarget(var Folder, DisplayVersion: String): Boolean;
var
  Key, PreviewKey, Other, Root, Dll: String;
  MajorMinor, BuildRevision: Cardinal;
begin
  Result := False;
  Key := 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{' + '{#StableGuid}' + '}_is1';
  PreviewKey := 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{96350D70-841F-41AE-95D7-020230C7BCA5}_is1';
  if not RegQueryStringValue(HKA, Key, 'InstallLocation', Folder) then Exit;
  if (Length(Folder) < 4) or (Copy(Folder, 2, 2) <> ':\') then Exit;
  Folder := RemoveBackslashUnlessRoot(ExpandFileName(Folder));
  if (Length(Folder) < 4) or not DirExists(Folder) then Exit;
  Root := AddBackslash(Folder);
  if SharesFolder(Root, ExpandConstant('{localappdata}\LauncherVI-Preview')) then Exit;
  if RegQueryStringValue(HKCU, PreviewKey, 'InstallLocation', Other) then
    if (Other <> '') and SharesFolder(Root, Other) then Exit;
  if RegQueryStringValue(HKLM, PreviewKey, 'InstallLocation', Other) then
    if (Other <> '') and SharesFolder(Root, Other) then Exit;
  Dll := Root + 'LauncherVI.dll';
  if not FileExists(Root + 'LauncherVI.exe') or
     not FileExists(Root + 'LauncherVI.deps.json') or
     not FileExists(Root + 'LauncherVI.runtimeconfig.json') then Exit;
  if not GetVersionNumbers(Dll, MajorMinor, BuildRevision) then Exit;
  // 1.9 is the preview range. Never let a preview overwrite 2.x or a newer preview.
  if ((MajorMinor = 0) and (BuildRevision = 0)) or (MajorMinor >= $00010009) then Exit;
  Result := GetVersionNumbersString(Dll, DisplayVersion);
end;

function InitializeSetup(): Boolean;
var
  Folder, OldVersion: String;
begin
  Result := False;
  if WizardSilent then Exit;
  if not LegacyTarget(Folder, OldVersion) then
  begin
    MsgBox(CustomMessage('UpgradeMissing'), mbError, MB_OK);
    Exit;
  end;
  Result := MsgBox(FmtMessage(CustomMessage('UpgradeConfirm'), [OldVersion, Folder]),
                   mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
  if Result then
  begin
    ConfirmedFolder := Folder;
    ConfirmedVersion := OldVersion;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Folder, OldVersion: String;
begin
  Result := CustomMessage('UpgradeChanged');
  if not LegacyTarget(Folder, OldVersion) then Exit;
  if (CompareText(ConfirmedFolder, Folder) <> 0) or (ConfirmedVersion <> OldVersion) then Exit;
  if CompareText(AddBackslash(Folder), AddBackslash(ExpandFileName(WizardDirValue))) <> 0 then Exit;
  Result := '';
end;
#else
// 已有安装时说明覆盖语义；静默安装不能弹框。
function InitializeSetup(): Boolean;
var
  existing: String;
  key: String;
begin
  Result := True;
  key := 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{' + '{#ProductGuid}' + '}_is1';
  if WizardSilent then
    Exit;

  if RegQueryStringValue(HKCU, key, 'InstallLocation', existing) then
  begin
    if MsgBox('检测到已安装的 {#ProductName}：' + #13#10 + existing + #13#10#13#10 +
              '继续会覆盖安装（配置与缓存保留）。要继续吗？', mbConfirmation, MB_YESNO) = IDNO then
      Result := False;
  end;
end;

#endif

#ifdef LauncherPreview
// Also validate /DIR= and silent installs before [InstallDelete] can touch an existing installation.
function Overlaps(const First, Second: String): Boolean;
var
  A, B: String;
begin
  A := Uppercase(AddBackslash(ExpandFileName(First)));
  B := Uppercase(AddBackslash(ExpandFileName(Second)));
  Result := (Pos(A, B) = 1) or (Pos(B, A) = 1);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Target, StableKey, PreviewKey, Existing: String;
begin
  Target := WizardDirValue;
  StableKey := 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{' + '{#StableGuid}' + '}_is1';
  Result := 'Launcher VI Preview requires its own installation folder. 请选择独立的预览版安装目录。';
  if Overlaps(Target, ExpandConstant('{localappdata}\LauncherVI')) then Exit;
  if RegQueryStringValue(HKCU, StableKey, 'InstallLocation', Existing) then
    if (Existing <> '') and Overlaps(Target, Existing) then Exit;
  if RegQueryStringValue(HKLM, StableKey, 'InstallLocation', Existing) then
    if (Existing <> '') and Overlaps(Target, Existing) then Exit;
  if FileExists(AddBackslash(Target) + 'LauncherVI.exe') then
  begin
    PreviewKey := 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{' + '{#ProductGuid}' + '}_is1';
    if not RegQueryStringValue(HKA, PreviewKey, 'InstallLocation', Existing) then Exit;
    if CompareText(AddBackslash(Existing), AddBackslash(Target)) <> 0 then Exit;
  end;
  Result := '';
end;
#endif

#ifndef LauncherLegacyUpgrade
#ifndef LauncherPreview
// Keep preview saves and configuration when leaving the test. Never recursively delete a preview root.
// 卸载后单独问一句要不要连数据一起删；默认不删，静默卸载不弹框。
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  dataDir: String;
begin
  if CurUninstallStep <> usPostUninstall then
    Exit;
  if UninstallSilent then
    Exit;

  dataDir := ExpandConstant('{localappdata}\{#ProductFolder}');
  if not DirExists(dataDir) then
    Exit;

  if MsgBox('要把启动器的配置、缓存和着色器索引一起删掉吗？' + #13#10 + dataDir,
            mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
    DelTree(dataDir, True, True, True);
end;

#endif
#endif
// The bootstrapper owns a short-lived temp folder. Don't pass it to the installed app.
function SetProcessEnv(Name, Value: String): Boolean;
  external 'SetEnvironmentVariableW@kernel32.dll stdcall';

procedure RestoreSetupEnvironment();
begin
  if GetEnv('LVI_SETUP_SCRATCH') <> '' then
  begin
    SetProcessEnv('TMP', GetEnv('LVI_SETUP_OLD_TMP'));
    SetProcessEnv('TEMP', GetEnv('LVI_SETUP_OLD_TEMP'));
    SetProcessEnv('LVI_SETUP_SCRATCH', '');
    SetProcessEnv('LVI_SETUP_OLD_TMP', '');
    SetProcessEnv('LVI_SETUP_OLD_TEMP', '');
  end;
end;

// 补运行库并复核：两点是以前没有的
//   1) 用 --check 复跑一遍体检，确认补真的生效了；
//   2) 补不上就明确弹一句，而不是让用户装完再被 WinAppSDK 的弹窗拦一次。
procedure CurStepChanged(CurStep: TSetupStep);
var
  resultCode: Integer;
  logPath: String;
begin
  if CurStep <> ssPostInstall then
    Exit;

  logPath := ExpandConstant('{localappdata}\{#ProductFolder}\prereq.log');
  Exec(ExpandConstant('{tmp}\LauncherVI.Prereq.exe'), '--quiet', ExpandConstant('{app}'),
       SW_HIDE, ewWaitUntilTerminated, resultCode);
  if Exec(ExpandConstant('{tmp}\LauncherVI.Prereq.exe'), '--check --quiet', ExpandConstant('{app}'),
          SW_HIDE, ewWaitUntilTerminated, resultCode) and (resultCode = 0) then
  begin
    RuntimeReady := True;
    RestoreSetupEnvironment();
    Exit;
  end;

  RestoreSetupEnvironment();
  if not WizardSilent then
    if MsgBox('运行环境未补齐。请手动安装缺少的组件，再从开始菜单启动 {#ProductName}。' + #13#10#13#10 +
           'Visual C++ 运行库 (x64)' + #13#10 +
           'https://aka.ms/vs/17/release/vc_redist.x64.exe' + #13#10#13#10 +
           '诊断日志：' + logPath + #13#10#13#10 +
           '现在打开 Visual C++ 运行库下载页面吗？', mbError, MB_YESNO) = IDYES then
      ShellExec('open', 'https://aka.ms/vs/17/release/vc_redist.x64.exe',
                '', '', SW_SHOWNORMAL, ewNoWait, resultCode);
end;
