; MyFinder Device Battery - Inno Setup 6 Installer Script
; Dual-track user-mode installer designed to coexist safely with the portable ZIP edition.
; No elevated privileges required (PrivilegesRequired=lowest) and no hardcoded personal paths.

#ifndef AppVersion
  #define AppVersion "2.3.0"
#endif
#ifndef StageDir
  #define StageDir "..\outputs\releases\myfinder-device-battery-v" + AppVersion + "-windows-x64"
#endif
#ifndef OutputDir
  #define OutputDir "..\outputs\installer"
#endif
#ifndef OutputBaseFilename
  #define OutputBaseFilename "MyFinderDeviceBattery-Setup-v" + AppVersion + "-x64"
#endif
#ifndef AppIconPath
  #define AppIconPath "..\assets\app-icon.ico"
#endif

[Setup]
AppId={{7E8A5C3B-9D14-4F62-B31A-84D2C7E91A50}
AppName=MyFinder Device Battery
AppVersion={#AppVersion}
AppVerName=MyFinder Device Battery {#AppVersion}
AppPublisher=MyFinder Device Battery Contributors
AppPublisherURL=https://github.com/wushuai0802/myfinder-device-battery
AppSupportURL=https://github.com/wushuai0802/myfinder-device-battery/issues
AppUpdatesURL=https://github.com/wushuai0802/myfinder-device-battery/releases
PrivilegesRequired=lowest
DefaultDirName={localappdata}\Programs\MyFinderDeviceBattery
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}
SetupIconFile={#AppIconPath}
LicenseFile={#StageDir}\LICENSE
UninstallDisplayIcon={app}\outputs\AtkMouseBattery.exe
UninstallDisplayName=MyFinder Device Battery
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=no
RestartApplications=no

[Languages]
#if FileExists(AddBackslash(CompilerPath) + "Languages\ChineseSimplified.isl")
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
#else
Name: "chinesesimplified"; MessagesFile: "compiler:Default.isl"
#endif
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
chinesesimplified.TaskDesktopIcon=创建桌面快捷方式(&D)
chinesesimplified.TaskAutoStart=开机时自动在后台静默启动(&A)
chinesesimplified.StartMenuComment=打开 MyFinder 设备电量控制面板
chinesesimplified.AutoStartComment=开机静默启动 MyFinder 设备电量
chinesesimplified.LaunchAfterInstall=安装完成后立即启动 MyFinder 设备电量
chinesesimplified.ClosingRunningInstance=正在请求已运行的 MyFinder 设备电量优雅退出...
chinesesimplified.UninstallRemoveDataPrompt=是否同时删除用户配置、电量历史、自定义皮肤和反馈记录？%n%n数据目录：{localappdata}\MyFinderDeviceBattery%n选择“否”将保留全部个人数据，方便以后重装或继续使用便携版。
english.TaskDesktopIcon=Create a &desktop shortcut
english.TaskAutoStart=Start quietly at &login (autostart)
english.StartMenuComment=Open the MyFinder Device Battery panel
english.AutoStartComment=MyFinder Device Battery - start quietly at login
english.LaunchAfterInstall=Launch MyFinder Device Battery now
english.ClosingRunningInstance=Asking the running MyFinder Device Battery instance to exit gracefully...
english.UninstallRemoveDataPrompt=Do you also want to remove your user settings, battery history, custom skins, and feedback records?%n%nData folder: {localappdata}\MyFinderDeviceBattery%nChoose "No" to keep all personal data for future reinstalls or portable use.

[Tasks]
Name: "desktopicon"; Description: "{cm:TaskDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "autostart"; Description: "{cm:TaskAutoStart}"; GroupDescription: "{cm:AdditionalIcons}"; Check: not IsStartupDisabledByWindows

[Icons]
Name: "{userprograms}\MyFinder Device Battery"; Filename: "{app}\outputs\AtkMouseBattery.exe"; Parameters: "--show"; WorkingDir: "{app}\outputs"; IconFilename: "{app}\outputs\AtkMouseBattery.exe"; Comment: "{cm:StartMenuComment}"
Name: "{autodesktop}\MyFinder Device Battery"; Filename: "{app}\outputs\AtkMouseBattery.exe"; Parameters: "--show"; WorkingDir: "{app}\outputs"; IconFilename: "{app}\outputs\AtkMouseBattery.exe"; Comment: "{cm:StartMenuComment}"; Tasks: desktopicon
Name: "{userstartup}\MyFinder 设备电量"; Filename: "{app}\outputs\AtkMouseBattery.exe"; WorkingDir: "{app}\outputs"; IconFilename: "{app}\outputs\AtkMouseBattery.exe"; Comment: "{cm:AutoStartComment}"; Tasks: autostart; Check: ShouldCreateAutoStartShortcut

[Files]
; Required runtime payload and manifest files (no skipifsourcedoesntexist)
Source: "{#StageDir}\MyFinder Device Battery.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\release.json"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\package-manifest.json"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\THIRD_PARTY_NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\outputs\*"; DestDir: "{app}\outputs"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#StageDir}\engine\*"; DestDir: "{app}\engine"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#StageDir}\plugins\transparent-skin-widget\*"; DestDir: "{app}\plugins\transparent-skin-widget"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#StageDir}\assets\ui-v2\*"; DestDir: "{app}\assets\ui-v2"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#StageDir}\lang\*"; DestDir: "{app}\lang"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#StageDir}\scripts\*"; DestDir: "{app}\scripts"; Flags: ignoreversion recursesubdirs createallsubdirs
; Optional companion docs and batch entry scripts
Source: "{#StageDir}\README.md"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist
Source: "{#StageDir}\CHANGELOG.md"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist
Source: "{#StageDir}\*.bat"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist
Source: "{#StageDir}\docs\*"; DestDir: "{app}\docs"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist

[Run]
Filename: "{app}\outputs\AtkMouseBattery.exe"; Parameters: "--show"; WorkingDir: "{app}\outputs"; Description: "{cm:LaunchAfterInstall}"; Flags: nowait postinstall skipifsilent

[Code]
const
  StartupApprovedSubKey = 'Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder';
  StartupShortcutName = 'MyFinder 设备电量.lnk';
  AppIdValue = 'myfinder-device-battery';

function IsStartupDisabledByWindows(): Boolean;
var
  BinVal: AnsiString;
  FirstByte: Integer;
begin
  Result := False;
  if RegQueryBinaryValue(HKCU, StartupApprovedSubKey, StartupShortcutName, BinVal) then
  begin
    if Length(BinVal) >= 1 then
    begin
      FirstByte := Ord(BinVal[1]);
      if (FirstByte = 3) or (FirstByte = 7) then
        Result := True;
    end;
  end;
end;

function ShouldCreateAutoStartShortcut(): Boolean;
begin
  Result := not IsStartupDisabledByWindows();
end;

function EscapeJsonString(const Value: String): String;
var
  S: String;
begin
  S := Value;
  StringChangeEx(S, '\', '\\', True);
  StringChangeEx(S, '"', '\"', True);
  StringChangeEx(S, #13, '', True);
  StringChangeEx(S, #10, '', True);
  Result := S;
end;

procedure RequestGracefulExitForExe(const ExePath: String);
var
  ResultCode: Integer;
begin
  if FileExists(ExePath) then
  begin
    Log(ExpandConstant('{cm:ClosingRunningInstance}') + ' ' + ExePath);
    Exec(ExePath, '--exit', ExtractFileDir(ExePath), SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Sleep(500);
  end;
end;

procedure RequestGracefulExit(const AppDir: String);
var
  TargetExe: String;
  DefaultExe: String;
begin
  TargetExe := AddBackslash(AppDir) + 'outputs\AtkMouseBattery.exe';
  RequestGracefulExitForExe(TargetExe);
  DefaultExe := ExpandConstant('{localappdata}\Programs\MyFinderDeviceBattery\outputs\AtkMouseBattery.exe');
  if CompareText(TargetExe, DefaultExe) <> 0 then
    RequestGracefulExitForExe(DefaultExe);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  RequestGracefulExit(ExpandConstant('{app}'));
  Result := '';
end;

function InitializeUninstall(): Boolean;
begin
  RequestGracefulExit(ExpandConstant('{app}'));
  Result := True;
end;

procedure WriteInstallReceipts(const AppDir: String);
var
  DataDir: String;
  ExePath: String;
  InstallDirJson: String;
  ExePathJson: String;
  AppIdJson: String;
  VersionJson: String;
  ReceiptJson: String;
  InstallJson: String;
begin
  DataDir := ExpandConstant('{localappdata}\MyFinderDeviceBattery');
  ForceDirectories(DataDir);
  ExePath := AddBackslash(AppDir) + 'outputs\AtkMouseBattery.exe';
  InstallDirJson := EscapeJsonString(AppDir);
  ExePathJson := EscapeJsonString(ExePath);
  AppIdJson := EscapeJsonString(AppIdValue);
  VersionJson := EscapeJsonString('{#AppVersion}');

  ReceiptJson :=
    '{' + #13#10 +
    '  "appId": "' + AppIdJson + '",' + #13#10 +
    '  "installer": "inno-setup",' + #13#10 +
    '  "version": "' + VersionJson + '",' + #13#10 +
    '  "installDirectory": "' + InstallDirJson + '",' + #13#10 +
    '  "executablePath": "' + ExePathJson + '"' + #13#10 +
    '}' + #13#10;
  SaveStringToFile(AddBackslash(DataDir) + 'install-receipt.json', ReceiptJson, False);

  InstallJson :=
    '{' + #13#10 +
    '  "AppId": "' + AppIdJson + '",' + #13#10 +
    '  "Schema": 1,' + #13#10 +
    '  "Version": "' + VersionJson + '",' + #13#10 +
    '  "InstallDirectory": "' + InstallDirJson + '",' + #13#10 +
    '  "ExecutablePath": "' + ExePathJson + '"' + #13#10 +
    '}' + #13#10;
  SaveStringToFile(AddBackslash(DataDir) + 'install.json', InstallJson, False);
  SaveStringToFile(AddBackslash(AppDir) + '.myfinder-device-battery-install.json', InstallJson, False);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    WriteInstallReceipts(ExpandConstant('{app}'));
end;

function HasPurgeDataSwitch(): Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
  begin
    if CompareText(ParamStr(I), '/PURGEDATA') = 0 then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

procedure RemoveInstallerReceipts(const AppDir: String; const DataDir: String);
var
  MarkerPath: String;
  ReceiptPath: String;
  CompatReceiptPath: String;
  CompatContent: AnsiString;
begin
  MarkerPath := AddBackslash(AppDir) + '.myfinder-device-battery-install.json';
  if FileExists(MarkerPath) then
    DeleteFile(MarkerPath);

  ReceiptPath := AddBackslash(DataDir) + 'install-receipt.json';
  if FileExists(ReceiptPath) then
    DeleteFile(ReceiptPath);

  CompatReceiptPath := AddBackslash(DataDir) + 'install.json';
  if FileExists(CompatReceiptPath) then
  begin
    if LoadStringFromFile(CompatReceiptPath, CompatContent) then
    begin
      if Pos(Lowercase(EscapeJsonString(AppDir)), Lowercase(String(CompatContent))) > 0 then
        DeleteFile(CompatReceiptPath);
    end;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  AppDir: String;
  DataDir: String;
  RemoveUserData: Boolean;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    AppDir := ExpandConstant('{app}');
    DataDir := ExpandConstant('{localappdata}\MyFinderDeviceBattery');
    RemoveInstallerReceipts(AppDir, DataDir);

    RemoveUserData := HasPurgeDataSwitch();
    if (not RemoveUserData) and (not UninstallSilent) and DirExists(DataDir) then
    begin
      RemoveUserData := SuppressibleMsgBox(
        ExpandConstant('{cm:UninstallRemoveDataPrompt}'),
        mbConfirmation,
        MB_YESNO or MB_DEFBUTTON2,
        IDNO
      ) = IDYES;
    end;

    if RemoveUserData and DirExists(DataDir) then
      DelTree(DataDir, True, True, True);
  end;
end;
