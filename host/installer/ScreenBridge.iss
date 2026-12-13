; ScreenBridge Windows Setup Script (Inno Setup 6)
; Per-user installer aligned with ScreenBridge's user-scoped DPAPI credentials, Run registry key, and in-app shortcuts.
; The root apphost keeps the 0.4.x updater and shortcut path, but loads ScreenBridge.Desktop.dll.
#ifndef AppVersion
  #error AppVersion is required
#endif
#ifndef AppDir
  #error AppDir must point to a self-contained desktop publish directory
#endif
#if !FileExists(AppDir + "\ScreenBridge.Desktop.exe") || !FileExists(AppDir + "\ScreenBridge.Desktop.dll") || !FileExists(AppDir + "\WindowsHost\ScreenBridge.exe")
  #error Incomplete ScreenBridge desktop publish directory
#endif
#ifndef OutputDir
  #define OutputDir "..\..\work\installer"
#endif

[Setup]
AppId={{6D4B8C4F-2A7E-4E91-9C3A-8F2E6B1D4A50}}
AppName=屏桥 ScreenBridge
AppVerName=屏桥 ScreenBridge {#AppVersion}
AppVersion={#AppVersion}
AppPublisher=ScreenBridge
AppPublisherURL=https://github.com/myucxy/ScreenBridge
AppSupportURL=https://github.com/myucxy/ScreenBridge/issues
AppUpdatesURL=https://github.com/myucxy/ScreenBridge/releases
DefaultDirName={localappdata}\Programs\ScreenBridge
DefaultGroupName=屏桥 ScreenBridge
DisableDirPage=no
DisableProgramGroupPage=yes
UsePreviousAppDir=yes
UsePreviousGroup=yes
UsePreviousTasks=yes
AllowNoIcons=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupIconFile=..\ScreenBridge\ScreenBridge.ico
UninstallDisplayIcon={app}\ScreenBridge.exe
UninstallDisplayName=屏桥 ScreenBridge
OutputDir={#OutputDir}
OutputBaseFilename=ScreenBridge-{#AppVersion}-Setup-x64
Compression=lzma2/normal
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
CloseApplicationsFilter=ScreenBridge.exe,ScreenBridge.Desktop.dll
RestartApplications=no

[Languages]
#if FileExists(CompilerPath + "Languages\ChineseSimplified.isl")
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
#endif
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
english.TaskDesktop=Create desktop shortcut (创建桌面快捷方式)
english.TaskStartMenu=Create Start Menu shortcut (创建开始菜单快捷方式)
english.TaskAutoStart=Start ScreenBridge at Windows sign-in, minimized to tray (登录 Windows 时自动启动并静默进托盘)
english.TaskPrepareEnv=Prepare built-in Sunshine, virtual display driver, and LAN firewall rules (自动准备内置 Sunshine、虚拟显示驱动与局域网防火墙)
english.StatusPrepareEnv=Preparing built-in Sunshine and virtual display driver (approve Windows Security prompt if shown)…
english.LaunchAfter=Launch ScreenBridge now (立即启动屏桥 ScreenBridge)
english.RemoveUserData=Also delete saved ScreenBridge pairings, display plans, and settings?%n%n是否同时删除本机保存的接收端配对记录与设置？
#if FileExists(CompilerPath + "Languages\ChineseSimplified.isl")
chinesesimplified.TaskDesktop=创建桌面快捷方式
chinesesimplified.TaskStartMenu=创建开始菜单快捷方式
chinesesimplified.TaskAutoStart=登录 Windows 时自动启动（静默进托盘）
chinesesimplified.TaskPrepareEnv=自动准备内置 Sunshine 串流组件、虚拟显示驱动与局域网防火墙（首次安装推荐）
chinesesimplified.StatusPrepareEnv=正在准备内置 Sunshine 与虚拟显示驱动（若弹出 Windows 安全窗口请点击“安装”）…
chinesesimplified.LaunchAfter=立即启动 屏桥 ScreenBridge
chinesesimplified.RemoveUserData=是否同时删除本机保存的接收端配对记录、选屏方案与设置？
#endif

[Tasks]
Name: "desktopicon"; Description: "{cm:TaskDesktop}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "startmenuicon"; Description: "{cm:TaskStartMenu}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "autostart"; Description: "{cm:TaskAutoStart}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "prepareenv"; Description: "{cm:TaskPrepareEnv}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#AppDir}\ScreenBridge.Desktop.exe"; DestDir: "{app}"; DestName: "ScreenBridge.exe"; Flags: ignoreversion
Source: "{#AppDir}\*"; Excludes: "ScreenBridge.Desktop.exe,*.pdb"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\..\assets\windows-setup\VDD-LICENSE.txt"; DestDir: "{app}\deps"; Flags: ignoreversion

[InstallDelete]
Type: files; Name: "{app}\deps\capture.zip"
Type: files; Name: "{app}\deps\driver.zip"

[Icons]
Name: "{userdesktop}\屏桥 ScreenBridge"; Filename: "{app}\ScreenBridge.exe"; WorkingDir: "{app}"; Comment: "ScreenBridge LAN Display · 屏桥局域网扩展屏"; Tasks: desktopicon
Name: "{userprograms}\屏桥 ScreenBridge"; Filename: "{app}\ScreenBridge.exe"; WorkingDir: "{app}"; Comment: "ScreenBridge LAN Display · 屏桥局域网扩展屏"; Tasks: startmenuicon

[UninstallDelete]
; Clean up shortcuts that may have been created inside ScreenBridge Settings as well.
Type: files; Name: "{userdesktop}\屏桥 ScreenBridge.lnk"
Type: files; Name: "{userprograms}\屏桥 ScreenBridge.lnk"
Type: files; Name: "{userprograms}\ScreenBridge\屏桥 ScreenBridge.lnk"
Type: dirifempty; Name: "{userprograms}\ScreenBridge"

[Registry]
; Persist install directory cleanly for upgrades and remove value + empty key on uninstall.
Root: HKCU; Subkey: "Software\ScreenBridge"; ValueType: string; ValueName: "InstallDir"; ValueData: "{app}"; Flags: uninsdeletevalue uninsdeletekeyifempty
; Register sign-in startup when task is selected (explicitly synced with startup.json in [Code]).
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "ScreenBridge"; ValueData: """{app}\ScreenBridge.exe"" --sign-in"; Tasks: autostart

[Run]
Filename: "{app}\WindowsHost\ScreenBridge.exe"; Parameters: "--setup-environment"; StatusMsg: "{cm:StatusPrepareEnv}"; Flags: waituntilterminated skipifsilent; Tasks: prepareenv
Filename: "{app}\ScreenBridge.exe"; Description: "{cm:LaunchAfter}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\ScreenBridge.exe"; Flags: nowait skipifnotsilent; Check: HasRelaunchParam

[Code]
const
  EVENT_MODIFY_STATE = $0002;
  SYNCHRONIZE = $00100000;

function OpenEventW(dwDesiredAccess: LongWord; bInheritHandle: Boolean; lpName: string): THandle;
  external 'OpenEventW@kernel32.dll stdcall';
function SetEvent(hEvent: THandle): Boolean;
  external 'SetEvent@kernel32.dll stdcall';
function OpenMutexW(dwDesiredAccess: LongWord; bInheritHandle: Boolean; lpName: string): THandle;
  external 'OpenMutexW@kernel32.dll stdcall';
function CloseHandle(hObject: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';

function IsNamedMutexAlive(Name: string): Boolean;
var
  H: THandle;
begin
  H := OpenMutexW(SYNCHRONIZE, False, Name);
  Result := H <> 0;
  if H <> 0 then
    CloseHandle(H);
end;

procedure StopInstalledScreenBridge(TargetDir: string);
var
  Evt: THandle;
  Attempt, ResultCode: Integer;
  NormalizedDir, ExitEventName, EscapedDir, Script: string;
begin
  // 1. Ask only the Avalonia controller installed in TargetDir to exit gracefully so it stops streams and releases receiver leases.
  NormalizedDir := LowerCase(RemoveBackslashUnlessRoot(TargetDir));
  ExitEventName := 'Local\ScreenBridge-Desktop-Exit-' + LowerCase(GetSHA1OfString(Utf8Encode(NormalizedDir)));
  Evt := OpenEventW(EVENT_MODIFY_STATE, False, ExitEventName);
  if Evt <> 0 then
  begin
    SetEvent(Evt);
    CloseHandle(Evt);
    for Attempt := 1 to 120 do
    begin
      if (not IsNamedMutexAlive('Local\ScreenBridge-Avalonia')) and (not IsNamedMutexAlive('Local\ScreenBridge')) then
        break;
      Sleep(150);
    end;
  end;

  // 2. Scoped fallback: only stop processes belonging to the current user whose executable lives under TargetDir.
  if (TargetDir <> '') and DirExists(TargetDir) then
  begin
    EscapedDir := TargetDir;
    StringChangeEx(EscapedDir, '''', '''''', True);
    Script :=
      '$root = [IO.Path]::GetFullPath(''' + EscapedDir + ''').TrimEnd(''\'') + ''\''; ' +
      '$me = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value; ' +
      'Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Where-Object { $_.Name -eq ''ScreenBridge.exe'' } | ForEach-Object { ' +
      '  $p = $_.ExecutablePath; if ($p -and $p.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) { ' +
      '    $sid = (Invoke-CimMethod -InputObject $_ -MethodName GetOwnerSid -ErrorAction SilentlyContinue).Sid; ' +
      '    if ($sid -eq $me) { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue } ' +
      '  } ' +
      '}';
    Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
      '-NoProfile -NonInteractive -WindowStyle Hidden -Command "' + Script + '"',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Sleep(250);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): string;
begin
  StopInstalledScreenBridge(ExpandConstant('{app}'));
  Result := '';
end;

function InitializeUninstall(): Boolean;
begin
  StopInstalledScreenBridge(ExpandConstant('{app}'));
  Result := True;
end;

function HasRelaunchParam(): Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
  begin
    if Uppercase(ParamStr(I)) = '/RELAUNCH' then
    begin
      Result := True;
      exit;
    end;
  end;
end;
function HasDirCommandLineParam(): Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
  begin
    if Pos('/DIR=', Uppercase(ParamStr(I))) = 1 then
    begin
      Result := True;
      exit;
    end;
  end;
end;

function ExtractExePathFromRunCmd(Cmd: String): String;
var
  S: String;
  P: Integer;
begin
  Result := '';
  S := Trim(Cmd);
  if Length(S) = 0 then exit;
  if S[1] = '"' then
  begin
    Delete(S, 1, 1);
    P := Pos('"', S);
    if P > 1 then
      S := Copy(S, 1, P - 1);
  end
  else
  begin
    // Strip known --sign-in suffix cleanly even when an unquoted path contains spaces.
    P := Pos(' --sign-in', Lowercase(S));
    if P > 1 then
      S := Trim(Copy(S, 1, P - 1));
  end;
  Result := S;
end;

function ReadStartupJsonEnabled(var HasFile: Boolean): Boolean;
var
  JsonPath: String;
  Content: AnsiString;
begin
  HasFile := False;
  Result := False;
  JsonPath := ExpandConstant('{localappdata}\ScreenBridge\startup.json');
  if not FileExists(JsonPath) then exit;
  HasFile := True;
  if LoadStringFromFile(JsonPath, Content) then
    Result := Pos('true', Lowercase(String(Content))) > 0;
end;

procedure InitializeWizard();
var
  PrevDir, RunVal, LegacyExe, LegacyDir: String;
  HasStartupFile, StartupEnabled: Boolean;
  I: Integer;
begin
  // Never override an explicit /DIR= command-line argument.
  if not HasDirCommandLineParam() then
  begin
    if RegQueryStringValue(HKCU, 'Software\ScreenBridge', 'InstallDir', PrevDir) and (PrevDir <> '') then
    begin
      WizardForm.DirEdit.Text := PrevDir;
    end
    else if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'ScreenBridge', RunVal) then
    begin
      LegacyExe := ExtractExePathFromRunCmd(RunVal);
      if (LegacyExe <> '') and FileExists(LegacyExe) then
      begin
        LegacyDir := ExtractFileDir(LegacyExe);
        // Keep the managed executable out of %LOCALAPPDATA%\ScreenBridge data directory,
        // while honoring custom portable directories (e.g. D:\Tools\ScreenBridge).
        if CompareText(RemoveBackslash(LegacyDir), RemoveBackslash(ExpandConstant('{localappdata}\ScreenBridge'))) <> 0 then
          WizardForm.DirEdit.Text := LegacyDir;
      end;
    end;
  end;

  // Sync autostart checkbox with live startup.json so upgrading respects in-app toggles.
  StartupEnabled := ReadStartupJsonEnabled(HasStartupFile);
  if HasStartupFile then
  begin
    for I := 0 to WizardForm.TasksList.Items.Count - 1 do
    begin
      if (Pos('sign-in', Lowercase(WizardForm.TasksList.ItemCaption[I])) > 0) or
         (Pos('自动启动', WizardForm.TasksList.ItemCaption[I]) > 0) then
        WizardForm.TasksList.Checked[I] := StartupEnabled;
    end;
  end;
end;

procedure SyncStartupPreference(Enabled: Boolean);
var
  DataDir, JsonPath, Content: String;
begin
  DataDir := ExpandConstant('{localappdata}\ScreenBridge');
  ForceDirectories(DataDir);
  JsonPath := DataDir + '\startup.json';
  if Enabled then
    Content := '{ "launchAtSignIn": true }' + #13#10
  else
    Content := '{ "launchAtSignIn": false }' + #13#10;
  SaveStringToFile(JsonPath, Content, False);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  RunVal: String;
begin
  if CurStep = ssPostInstall then
  begin
    if WizardIsTaskSelected('autostart') then
    begin
      SyncStartupPreference(True);
    end
    else
    begin
      // Explicitly record disabled global autostart and clear stale Run entry
      // (if any receiver still has per-receiver auto-connect enabled, ScreenBridge will re-sync it on next launch).
      SyncStartupPreference(False);
      if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'ScreenBridge', RunVal) then
        RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'ScreenBridge');
    end;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  RunVal, RunExe, InstalledExe, DataDir: String;
  ErrorCode: Integer;
begin
  if (CurUninstallStep = usUninstall) and (not UninstallSilent) and
     RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\ScreenBridgeCapture') then
  begin
    InstalledExe := ExpandConstant('{app}\WindowsHost\ScreenBridge.exe');
    if FileExists(InstalledExe) then
      ShellExec('runas', InstalledExe, '--uninstall-capture-service', '', SW_HIDE, ewWaitUntilTerminated, ErrorCode);
  end;
  if CurUninstallStep = usPostUninstall then
  begin
    InstalledExe := ExpandConstant('{app}\ScreenBridge.exe');
    if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'ScreenBridge', RunVal) then
    begin
      RunExe := ExtractExePathFromRunCmd(RunVal);
      if CompareText(RemoveBackslash(RunExe), RemoveBackslash(InstalledExe)) = 0 then
        RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'ScreenBridge');
    end;
    DataDir := ExpandConstant('{localappdata}\ScreenBridge');
    if (not UninstallSilent) and DirExists(DataDir) then
    begin
      if MsgBox(ExpandConstant('{cm:RemoveUserData}'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
        DelTree(DataDir, True, True, True);
    end;
  end;
end;
