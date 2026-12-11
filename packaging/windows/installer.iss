[Setup]
AppId={{18826A88-F7BC-48AB-9AA5-64EE67683D2D}
AppName=Yomifold Server
AppVersion={#ReleaseVersion}
AppPublisher=Yomifold Server
AppPublisherURL=https://github.com/desapoint/yomifold-server
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
DefaultDirName={localappdata}\Programs\Manga Organizer
DisableProgramGroupPage=yes
SetupIconFile=yomifold.ico
UninstallDisplayIcon={app}\MangaOrganizer.exe
OutputBaseFilename=MangaOrganizer-Setup-win-x64
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\Yomifold Server"; Filename: "{app}\MangaOrganizer.exe"; WorkingDir: "{app}"
Name: "{userprograms}\Modify Yomifold Server"; Filename: "{app}\MangaOrganizer.Setup.exe"; WorkingDir: "{app}"

[Registry]
Root: HKCU; Subkey: "Software\MangaOrganizer\Install"; Flags: uninsdeletekey

[InstallDelete]
Type: files; Name: "{userprograms}\Manga Organizer.lnk"; Check: IsRegisteredUpgrade
Type: files; Name: "{userprograms}\Modify Manga Organizer.lnk"; Check: IsRegisteredUpgrade

[UninstallDelete]
Type: files; Name: "{app}\MangaOrganizer.Setup.exe"
Type: files; Name: "{app}\.yomifold-payload-cleanup.json"

[Run]
Filename: "{app}\MangaOrganizer.exe"; Description: "Start Yomifold Server"; WorkingDir: "{app}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[Code]
const
  InstallKey = 'Software\MangaOrganizer\Install';
  UninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{18826A88-F7BC-48AB-9AA5-64EE67683D2D}_is1';

var
  NetworkPage: TInputOptionWizardPage;
  PortPage: TInputQueryWizardPage;
  PreviousPath: String;
  PreviousPort: Cardinal;
  PreviousLan: Cardinal;
  NewPort: Integer;
  NewLan: Boolean;
  PreviousManifest: String;

function IsRegisteredUpgrade(): Boolean;
begin
  Result := (PreviousPath <> '') and (CompareText(ExpandConstant('{app}'), PreviousPath) = 0);
end;

function RuleName(): String;
begin
  Result := 'MangaOrganizer.' + GetSHA256OfUnicodeString(Lowercase(ExpandConstant('{localappdata}')));
end;

function PowerShellLiteral(Value: String): String;
begin
  StringChangeEx(Value, #39, #39#39, True);
  Result := #39 + Value + #39;
end;

function ChangeFirewall(Enable: Boolean; ProgramPath: String; Port: Integer): Boolean;
var
  Script, Rule, Properties: String;
  Code: Integer;
begin
  Rule := PowerShellLiteral(RuleName());
  Script := '$ErrorActionPreference = ''Stop''; ' +
    '$rule = Get-NetFirewallRule -Name ' + Rule + ' -ErrorAction SilentlyContinue; ';
  if Enable then
  begin
    Properties := ' -Direction Inbound -Action Allow -Protocol TCP -Enabled True -Profile Private' +
      ' -RemoteAddress LocalSubnet -LocalPort ' + IntToStr(Port) +
      ' -Program ' + PowerShellLiteral(ProgramPath);
    Script := Script + 'if ($rule) { Set-NetFirewallRule -Name ' + Rule + Properties + ' } ' +
      'else { New-NetFirewallRule -Name ' + Rule + ' -DisplayName ''Yomifold Server WebUI (private LAN)''' +
      Properties + ' | Out-Null }';
  end
  else
    Script := Script + 'if ($rule) { Remove-NetFirewallRule -Name ' + Rule + ' }';

  Result := ShellExec('runas', ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -NonInteractive -Command "' + Script + '"', '', SW_HIDE, ewWaitUntilTerminated, Code)
    and (Code = 0);
  if not Result then
    Log('Windows Firewall configuration did not complete. Exit or system code: ' + IntToStr(Code));
end;

procedure InitializeWizard();
var
  PortOverride, LanOverride: String;
begin
  if not RegQueryDWordValue(HKCU, InstallKey, 'Port', PreviousPort) then
    PreviousPort := 8787;
  RegQueryDWordValue(HKCU, InstallKey, 'Lan', PreviousLan);
  RegQueryStringValue(HKCU, InstallKey, 'Path', PreviousPath);

  NetworkPage := CreateInputOptionPage(wpSelectDir, 'WebUI access', 'Choose which devices can connect',
    'Private local network access creates a firewall rule for this server and requires administrator approval.', True, False);
  NetworkPage.Add('Only this computer');
  NetworkPage.Add('Private local network');
  if PreviousLan = 1 then
    NetworkPage.SelectedValueIndex := 1
  else
    NetworkPage.SelectedValueIndex := 0;

  PortPage := CreateInputQueryPage(NetworkPage.ID, 'WebUI port', 'Choose the TCP port',
    'Use this port when opening Yomifold Server in a browser.');
  PortPage.Add('Port:', False);
  PortPage.Values[0] := IntToStr(PreviousPort);

  PortOverride := ExpandConstant('{param:WEBPORT|}');
  LanOverride := ExpandConstant('{param:LANACCESS|}');
  if PortOverride <> '' then
    PortPage.Values[0] := PortOverride;
  if LanOverride = '1' then
    NetworkPage.SelectedValueIndex := 1
  else if LanOverride = '0' then
    NetworkPage.SelectedValueIndex := 0;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := (ExpandConstant('{param:MOUPDATE|0}') = '1') and
    ((PageID = NetworkPage.ID) or (PageID = PortPage.ID));
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  NewPort := StrToIntDef(Trim(PortPage.Values[0]), 0);
  NewLan := NetworkPage.SelectedValueIndex = 1;
  Result := '';
  if (NewPort < 1) or (NewPort > 65535) then
    Result := 'Choose a port between 1 and 65535.'
  else if (ExpandConstant('{param:MOUPDATE|0}') = '1') and
    ((CompareText(ExpandConstant('{app}'), PreviousPath) <> 0) or
     not FileExists(ExpandConstant('{app}\MangaOrganizer.Server.exe')) or
     (NewPort <> PreviousPort) or (NewLan <> (PreviousLan = 1))) then
    Result := 'An unattended update requires the registered installation and its saved network settings.';
  PreviousManifest := '-';
  if (Result = '') and IsRegisteredUpgrade() and FileExists(ExpandConstant('{app}\.manga-organizer-payload')) then
  begin
    PreviousManifest := ExpandConstant('{tmp}\previous-payload.txt');
    if not FileCopy(ExpandConstant('{app}\.manga-organizer-payload'), PreviousManifest, False) then
      Result := 'Could not save the previous installed file manifest.';
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  AppPath, SourceSetup, CachedSetup, FirewallWarning: String;
  UpdateInPlace: Boolean;
  PayloadResult: Integer;
begin
  if CurStep <> ssPostInstall then
    Exit;

  AppPath := ExpandConstant('{app}');
  if not Exec(AppPath + '\MangaOrganizer.Server.exe', '--reconcile-installed-payload "' + PreviousManifest + '"',
    AppPath, SW_HIDE, ewWaitUntilTerminated, PayloadResult) or (PayloadResult <> 0) then
    RaiseException('The installed application files could not be reconciled or verified.');
  UpdateInPlace := (ExpandConstant('{param:MOUPDATE|0}') = '1') and
    (CompareText(AppPath, PreviousPath) = 0) and (NewPort = PreviousPort) and (NewLan = (PreviousLan = 1));

  FirewallWarning := '';
  if not UpdateInPlace and (NewLan or (PreviousLan = 1)) then
  begin
    if not ChangeFirewall(NewLan, AppPath + '\MangaOrganizer.Server.exe', NewPort) then
    begin
      NewLan := (PreviousLan = 1) and (CompareText(AppPath, PreviousPath) = 0);
      if NewLan then
        NewPort := PreviousPort;
      FirewallWarning := 'Windows Firewall could not be changed. Existing network access was kept where available. ' +
        'Run Modify Yomifold Server again to apply the firewall changes.';
    end;
  end;

  if not RegWriteStringValue(HKCU, InstallKey, 'Path', AppPath) or
    not RegWriteDWordValue(HKCU, InstallKey, 'Port', NewPort) or
    not RegWriteDWordValue(HKCU, InstallKey, 'Lan', Ord(NewLan)) then
    RaiseException('Could not save the WebUI listener settings.');

  SourceSetup := ExpandConstant('{srcexe}');
  CachedSetup := AppPath + '\MangaOrganizer.Setup.exe';
  if (CompareText(SourceSetup, CachedSetup) <> 0) and not FileCopy(SourceSetup, CachedSetup, False) then
    RaiseException('Could not save the Modify installer. Close other setup windows and run setup again.');

  if not RegWriteStringValue(HKCU, UninstallKey, 'ModifyPath', '"' + CachedSetup + '"') or
    not RegWriteDWordValue(HKCU, UninstallKey, 'NoModify', 0) then
    RaiseException('Could not register Modify in Windows Installed Apps.');

  if FirewallWarning <> '' then
    SuppressibleMsgBox(FirewallWarning, mbError, MB_OK, IDOK);
end;

function InitializeUninstall(): Boolean;
var
  Lan: Cardinal;
begin
  Result := True;
  if RegQueryDWordValue(HKCU, InstallKey, 'Lan', Lan) and (Lan = 1) then
  begin
    Result := ChangeFirewall(False, '', 0);
    if not Result then
      SuppressibleMsgBox('Approve removal of the Yomifold Server firewall rule to continue uninstalling.', mbError, MB_OK, IDOK);
  end;
end;
