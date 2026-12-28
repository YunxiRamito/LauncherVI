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
#define PreviewGuid "96350D70-841F-41AE-95D7-020230C7BCA5"
#ifdef LauncherPreview
  #define ProductGuid PreviewGuid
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
; The outer EXE requests UAC. Preserve the existing install scope and uninstall hive.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
UsePreviousPrivileges=yes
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

[CustomMessages]
zhcn.FolderConflict=正式版和独立预览版必须分别安装，两个目录不能相同或互相包含。请检查安装位置和安装范围，确认目标目录没有其他版本或更高版本。
en.FolderConflict=Launcher VI and Launcher VI Preview need separate folders. Neither folder can contain the other. Check the installation scope and make sure the folder does not contain another edition or a newer version.
zhcn.OverwriteConfirm=已检测到 %1。%n%2%n%n要继续安装吗？请先备份存档、Mod 和设置。
en.OverwriteConfirm=Found an installation of %1.%n%2%n%nContinue with setup? Back up your saves, mods and settings first.
#ifdef LauncherLegacyUpgrade
zhcn.UpgradeMissing=未找到可升级的 Launcher VI 0.x、1.x 或更早的覆盖预览版。请使用原安装账户和相同的安装权限。独立预览版请使用对应的独立安装器。
en.UpgradeMissing=No eligible Launcher VI 0.x, 1.x or earlier in-place preview was found. Use the original account and install mode. For a separate Preview installation, use its own installer.
zhcn.UpgradeConfirm=将 Launcher VI %1 原地升级到 2.0 预览版？%n%n%2%n%n程序文件会被替换，继续使用原有数据和设置。请先备份存档、Mod 和配置。预览版需手动更新。要退回旧版，需重新安装旧版并按需还原备份。
en.UpgradeConfirm=Replace Launcher VI %1 with the 2.0 preview in this folder?%n%n%2%n%nThe preview will use your existing data and settings. Back up saves, mods and settings first. Updates are manual. To go back, reinstall the old version and restore your backup if needed.
zhcn.UpgradeChanged=旧版目录或版本已变化。请退出安装程序并重新检查原安装位置。
en.UpgradeChanged=The installation folder or version has changed. Exit Setup and check the original installation.
#endif

[Tasks]
Name: "desktopicon"; Description: "在桌面创建快捷方式"; GroupDescription: "附加图标"

; Use Inno's uninstall log only. No data-root cleanup or recursive directory deletion.
#ifndef LauncherLegacyUpgrade
[InstallDelete]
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

[Messages]
zhcn.FinishedLabel=[name] 已安装。请从开始菜单或桌面快捷方式启动。
en.FinishedLabel=[name] is installed. Start it from the Start menu or desktop shortcut.

[Code]
// Shared by the interactive wizard, /DIR overrides and silent installations.
function UninstallKey(Preview: Boolean): String;
var
  Id: String;
begin
  if Preview then Id := '{#PreviewGuid}' else Id := '{#StableGuid}';
  Result := 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{' + Id + '}_is1';
end;

function SameFolder(const First, Second: String): Boolean;
begin
  Result := CompareText(AddBackslash(ExpandFileName(First)), AddBackslash(ExpandFileName(Second))) = 0;
end;

function SharesFolder(const First, Second: String): Boolean;
var
  A, B: String;
begin
  A := Uppercase(AddBackslash(ExpandFileName(First)));
  B := Uppercase(AddBackslash(ExpandFileName(Second)));
  Result := (Pos(A, B) = 1) or (Pos(B, A) = 1);
end;

function SeparateFolder(const Target: String; Preview: Boolean): Boolean;
var
  OtherRoot, OtherKey, Other: String;
begin
  Result := False;
  if Preview then OtherRoot := ExpandConstant('{localappdata}\LauncherVI')
  else OtherRoot := ExpandConstant('{localappdata}\LauncherVI-Preview');
  if SharesFolder(Target, OtherRoot) then Exit;
  OtherKey := UninstallKey(not Preview);
  if RegQueryStringValue(HKCU, OtherKey, 'InstallLocation', Other) then
    if (Other <> '') and SharesFolder(Target, Other) then Exit;
  if RegQueryStringValue(HKLM, OtherKey, 'InstallLocation', Other) then
    if (Other <> '') and SharesFolder(Target, Other) then Exit;
  Result := True;
end;

// Alpha 1 used the same file version for both installers. Even if an obsolete
// uninstall entry points here, the published standalone DLL belongs only to Preview.
function MatchingInstallation(const Target: String; Preview, Upgrade: Boolean; var DisplayVersion: String): Boolean;
var
  Registered, Root, Dll: String;
  Existing, Incoming: Int64;
  Standalone: Boolean;
begin
  Result := False;
  if not RegQueryStringValue(HKA, UninstallKey(Preview), 'InstallLocation', Registered) then Exit;
  if (Registered = '') or not SameFolder(Registered, Target) then Exit;
  Root := AddBackslash(Target);
  Dll := Root + 'LauncherVI.dll';
  if not FileExists(Root + 'LauncherVI.exe') or
     not FileExists(Root + 'LauncherVI.deps.json') or
     not FileExists(Root + 'LauncherVI.runtimeconfig.json') then Exit;
  if not GetPackedVersion(Dll, Existing) or (Existing <= 0) then Exit;
  if not StrToVersion('{#AppVersion}', Incoming) then Exit;
  if ComparePackedVersion(Existing, Incoming) > 0 then Exit;
  if Upgrade and ((Existing = Incoming) or (Existing >= PackVersionComponents(2, 0, 0, 0))) then Exit;
  if Preview and (Existing < PackVersionComponents(1, 9, 0, 0)) then Exit;
  if Existing = PackVersionComponents(1, 9, 0, 0) then
  begin
    Standalone := CompareText(GetSHA256OfFile(Dll),
      'db03494c7dbc48fdc8f298bfa8cffe99a6d75d92ad92b96f78c597aac610a33f') = 0;
    if Standalone <> Preview then Exit;
  end;
  DisplayVersion := VersionToStr(Existing);
  Result := True;
end;

function CanInstall(const Target: String; Preview: Boolean): Boolean;
var
  DisplayVersion, Root: String;
begin
  Result := SeparateFolder(Target, Preview);
  if not Result then Exit;
  Root := AddBackslash(Target);
  if FileExists(Root + 'LauncherVI.exe') or FileExists(Root + 'LauncherVI.dll') then
    Result := MatchingInstallation(Target, Preview, False, DisplayVersion);
end;

#ifdef LauncherLegacyUpgrade
var
  ConfirmedFolder, ConfirmedVersion: String;

function LegacyDirectory(Param: String): String;
begin
  Result := ConfirmedFolder;
end;

function LegacyTarget(var Folder, DisplayVersion: String): Boolean;
begin
  Result := False;
  if not RegQueryStringValue(HKA, UninstallKey(False), 'InstallLocation', Folder) then Exit;
  if (Length(Folder) < 4) or (Copy(Folder, 2, 2) <> ':\') then Exit;
  Folder := RemoveBackslashUnlessRoot(ExpandFileName(Folder));
  if (Length(Folder) < 4) or not DirExists(Folder) then Exit;
  if not SeparateFolder(Folder, False) then Exit;
  Result := MatchingInstallation(Folder, False, True, DisplayVersion);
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
function InitializeSetup(): Boolean;
var
  Existing: String;
begin
  Result := True;
  if WizardSilent then Exit;
  if RegQueryStringValue(HKA, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{' + '{#ProductGuid}' + '}_is1',
                         'InstallLocation', Existing) then
    Result := MsgBox(FmtMessage(CustomMessage('OverwriteConfirm'), ['{#ProductName}', Existing]),
                     mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := CustomMessage('FolderConflict');
#ifdef LauncherPreview
  if CanInstall(WizardDirValue, True) then Result := '';
#else
  if CanInstall(WizardDirValue, False) then Result := '';
#endif
end;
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
