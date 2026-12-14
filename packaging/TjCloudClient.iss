#ifndef AppVersion
  #error Build with scripts/Package.ps1 to supply repository metadata.
#endif

[Setup]
AppId={{12ca27e9-70d7-48f0-b0ac-350146b5578a}
AppName={#ProductName}
AppVersion={#AppVersion}
AppPublisher={#Publisher}
AppPublisherURL={#RepositoryUrl}
AppSupportURL={#RepositoryUrl}/issues
AppUpdatesURL={#RepositoryUrl}/releases
VersionInfoVersion={#AppVersion}.0
VersionInfoProductName={#ProductName}
VersionInfoProductVersion={#AppVersion}
DefaultDirName={autopf}\TJCloudClient
DefaultGroupName={#ProductName}
DisableProgramGroupPage=yes
AllowNoIcons=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#OutputDirectory}
OutputBaseFilename={#ArtifactStem}-setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=no
RestartApplications=no
AlwaysRestart=no
RestartIfNeededByRun=no
UninstallDisplayName={#ProductName}
UninstallDisplayIcon={app}\TjCloudClient.exe
ShowLanguageDialog=no
LicenseFile=LICENSE.ru.txt

[Languages]
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"

[Messages]
SetupWindowTitle=Установка - %1
UninstallAppFullTitle=Удаление - %1
ButtonOK=ОК

[Files]
Source: "{#PublishDirectory}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#ProductName}"; Filename: "{app}\TjCloudClient.exe"

[Run]
Filename: "{app}\TjCloudClient.exe"; WorkingDir: "{app}"; Flags: nowait runasoriginaluser; Check: ShouldRestartClient; StatusMsg: "Запуск TJ Cloud Client..."

[Code]
type
  TWinPoint = record
    X, Y: LongInt;
  end;
  TWinMsg = record
    hwnd: HWND;
    message: Cardinal;
    wParam: WPARAM;
    lParam: LPARAM;
    time: DWORD;
    pt: TWinPoint;
  end;

function OpenProcess(DesiredAccess: DWORD; InheritHandle: BOOL; ProcessId: DWORD): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function GetProcessTimes(Process: THandle; var Creation, ExitTime, Kernel, User: TFileTime): BOOL;
  external 'GetProcessTimes@kernel32.dll stdcall';
function WaitForSingleObject(Handle: THandle; Milliseconds: DWORD): DWORD;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function OpenEvent(DesiredAccess: DWORD; InheritHandle: BOOL; Name: String): THandle;
  external 'OpenEventW@kernel32.dll stdcall';
function SetEvent(Handle: THandle): BOOL;
  external 'SetEvent@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): BOOL;
  external 'CloseHandle@kernel32.dll stdcall';
function PeekMessage(var Msg: TWinMsg; Wnd: HWND; MsgFilterMin, MsgFilterMax, RemoveMsg: Cardinal): BOOL;
  external 'PeekMessageW@user32.dll stdcall';
function TranslateMessage(const Msg: TWinMsg): BOOL;
  external 'TranslateMessage@user32.dll stdcall';
function DispatchMessage(const Msg: TWinMsg): LRESULT;
  external 'DispatchMessageW@user32.dll stdcall';

procedure PumpMessages;
var
  Msg: TWinMsg;
begin
  while PeekMessage(Msg, 0, 0, 0, $0001) do
  begin
    if Msg.message = $0012 then Exit;
    TranslateMessage(Msg);
    DispatchMessage(Msg);
  end;
end;

var
  ParentProcess, ParentReady, ParentAbort, ParentStopped: THandle;
  ParentWaitChecked: Boolean;
  ParentWaitResult: String;
  RestartBlockedByReboot: Boolean;

const
  UninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{12ca27e9-70d7-48f0-b0ac-350146b5578a}_is1';
  LegacyMessage = 'Закройте клиент и удалите прежнюю версию для текущего пользователя через параметры Windows. Профиль и очередь сохранятся. Затем снова запустите этот установщик.';

function IsVerySilent: Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
  begin
    if CompareText(ParamStr(I), '/VERYSILENT') = 0 then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

function IsRestartClientRequested: Boolean;
var
  I, Requests: Integer;
begin
  Result := False;
  Requests := 0;
  for I := 1 to ParamCount do
  begin
    if ParamStr(I) = '/RESTARTCLIENT=1' then
      Requests := Requests + 1
    else if Pos('/RESTARTCLIENT', Uppercase(ParamStr(I))) = 1 then
      Exit;
  end;
  Result := Requests = 1;
end;

function NormalizePendingPath(Value: String): String;
begin
  Result := Trim(Value);
  if (Length(Result) > 0) and (Copy(Result, 1, 1) = '!') then
    Delete(Result, 1, 1);
  StringChangeEx(Result, '/', '\', True);
  if (Copy(Result, 1, 4) = '\??\') or (Copy(Result, 1, 4) = '\\?\') then
    Delete(Result, 1, 4);
  Result := Uppercase(RemoveBackslashUnlessRoot(Result));
end;

function PendingValueTargetsApp(ValueName, AppDir, AppPrefix: String): Boolean;
var
  Pending, Entry, Normalized: String;
  NullPos: Integer;
begin
  Result := False;
  if not RegQueryMultiStringValue(HKLM, 'SYSTEM\CurrentControlSet\Control\Session Manager', ValueName, Pending) then
    Exit;
  while Length(Pending) > 0 do
  begin
    NullPos := Pos(#0, Pending);
    if NullPos > 0 then
    begin
      Entry := Copy(Pending, 1, NullPos - 1);
      Delete(Pending, 1, NullPos);
    end
    else
    begin
      Entry := Pending;
      Pending := '';
    end;
    Normalized := NormalizePendingPath(Entry);
    if (Normalized <> '') and ((Normalized = AppDir) or (Pos(AppPrefix, Normalized) = 1)) then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

function AppHasPendingFileRename: Boolean;
var
  AppDir, AppPrefix: String;
begin
  Result := False;
  AppDir := Uppercase(RemoveBackslashUnlessRoot(ExpandConstant('{app}')));
  if AppDir = '' then Exit;
  AppPrefix := AddBackslash(AppDir);
  Result := PendingValueTargetsApp('PendingFileRenameOperations', AppDir, AppPrefix) or
            PendingValueTargetsApp('PendingFileRenameOperations2', AppDir, AppPrefix);
end;

procedure CancelButtonClick(CurPageID: Integer; var Cancel, Confirm: Boolean);
begin
  if Cancel and Confirm and not WizardSilent then
  begin
    Confirm := False;
    Cancel := TaskDialogMsgBox('Выйти из программы установки?',
      'Установка ещё не завершена. Вы можете продолжить сейчас или запустить установщик позже.',
      mbConfirmation, MB_YESNO, ['Да, выйти', 'Нет, продолжить установку'], 0) = IDYES;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  I, PidCount, StartCount, Pid, Waited: Integer;
  PidText, StartText, Value, EventPrefix: String;
  Started, ActualStarted: Int64;
  Creation, ExitTime, Kernel, User: TFileTime;
  WaitResult: DWORD;
begin
  if ParentWaitChecked then
  begin
    Result := ParentWaitResult;
    Exit;
  end;
  ParentWaitChecked := True;
  ParentWaitResult := 'Клиент не подтвердил готовность к обновлению. Закройте клиент и запустите установщик ещё раз.';
  Result := ParentWaitResult;
  PidCount := 0;
  StartCount := 0;
  for I := 1 to ParamCount do
  begin
    Value := ParamStr(I);
    if Pos('/WAITPID', Uppercase(Value)) = 1 then
    begin
      PidCount := PidCount + 1;
      if Pos('/WAITPID=', Value) <> 1 then Exit;
      PidText := Copy(Value, 10, Length(Value));
    end;
    if Pos('/WAITSTART', Uppercase(Value)) = 1 then
    begin
      StartCount := StartCount + 1;
      if Pos('/WAITSTART=', Value) <> 1 then Exit;
      StartText := Copy(Value, 12, Length(Value));
    end;
  end;
  { Manual and WinGet installs without the updater flags retain their existing behavior. }
  if (PidCount = 0) and (StartCount = 0) then
  begin
    if RegKeyExists(HKCU, UninstallKey) then ParentWaitResult := LegacyMessage
    else ParentWaitResult := '';
    Result := ParentWaitResult;
    Exit;
  end;
  if (PidCount <> 1) or (StartCount <> 1) then Exit;
  Pid := StrToIntDef(PidText, 0);
  Started := StrToInt64Def(StartText, 0);
  if (Pid <= 0) or (IntToStr(Pid) <> PidText) or
     (Started <= 0) or (IntToStr(Started) <> StartText) then Exit;
  EventPrefix := 'Local\TJCloudClient.Update.' + PidText + '.' + StartText + '.';
  ParentReady := OpenEvent($100002, False, EventPrefix + 'Ready');
  ParentAbort := OpenEvent($100000, False, EventPrefix + 'Abort');
  ParentStopped := OpenEvent($100002, False, EventPrefix + 'Stopped');
  try
    if (ParentReady = 0) or (ParentAbort = 0) or (ParentStopped = 0) then Exit;
    if not RegKeyExists(HKLM, UninstallKey) or RegKeyExists(HKCU, UninstallKey) then
    begin
      ParentWaitResult := LegacyMessage;
      Result := ParentWaitResult;
      Exit;
    end;
    ParentProcess := OpenProcess($101000, False, Pid);
    if ParentProcess = 0 then Exit;
    if not GetProcessTimes(ParentProcess, Creation, ExitTime, Kernel, User) then Exit;
    ActualStarted := (Int64(Creation.dwHighDateTime) shl 32) or Creation.dwLowDateTime;
    if ActualStarted <> Started then Exit;
    if WaitForSingleObject(ParentAbort, 0) <> $102 then Exit;
    if (WizardForm <> nil) and not IsVerySilent then
    begin
      WizardForm.PreparingLabel.Visible := True;
      WizardForm.PreparingLabel.Caption := 'Завершение предыдущей версии TJ Cloud Client...';
      WizardForm.StatusLabel.Caption := 'Завершение предыдущей версии TJ Cloud Client...';
      WizardForm.Refresh;
      PumpMessages;
    end;
    if not SetEvent(ParentReady) then Exit;
    Waited := 0;
    while Waited < 60000 do
    begin
      if WaitForSingleObject(ParentAbort, 0) <> $102 then Exit;
      WaitResult := WaitForSingleObject(ParentProcess, 100);
      if not IsVerySilent then PumpMessages;
      if WaitForSingleObject(ParentAbort, 0) <> $102 then Exit;
      if WaitResult = 0 then
      begin
        ParentWaitResult := '';
        Result := '';
        Exit;
      end;
      if WaitResult <> $102 then Exit;
      Waited := Waited + 100;
    end;
  finally
    { Latch rejection before acknowledgement. A second PrepareToInstall cannot retry an aborted handoff. }
    if (ParentWaitResult <> '') and (ParentStopped <> 0) then SetEvent(ParentStopped);
  end;
end;

procedure DeinitializeSetup;
begin
  if ParentProcess <> 0 then CloseHandle(ParentProcess);
  if ParentReady <> 0 then CloseHandle(ParentReady);
  if ParentAbort <> 0 then CloseHandle(ParentAbort);
  if ParentStopped <> 0 then CloseHandle(ParentStopped);
end;

function NeedRestart: Boolean;
begin
  Result := False;
end;

function ShouldRestartClient: Boolean;
begin
  Result := False;
  RestartBlockedByReboot := False;
  if not IsRestartClientRequested then
    Exit;
  if AppHasPendingFileRename then
  begin
    RestartBlockedByReboot := True;
    Exit;
  end;
  Result := True;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssDone) and RestartBlockedByReboot and not IsVerySilent then
  begin
    TaskDialogMsgBox(
      'Требуется перезагрузка Windows',
      'Обновление TJ Cloud Client установлено, но часть файлов в папке программы заменится только после перезагрузки Windows. Поэтому клиент сейчас не открыт. Перезагрузите компьютер в удобное время и затем запустите TJ Cloud Client. Автоматическая перезагрузка не выполняется.',
      mbInformation, MB_OK, ['Понятно, перезагружу позже'], 0);
  end;
end;
