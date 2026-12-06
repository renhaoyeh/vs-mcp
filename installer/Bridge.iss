#ifndef AppVersion
  #error AppVersion is required
#endif
#ifndef BuildId
  #error BuildId is required
#endif

[Setup]
AppId={{13710E01-3D60-4F54-8C60-9D94A824BBA9}
AppName=VS MCP
AppVersion={#AppVersion}
AppPublisher=VS MCP
DefaultDirName={localappdata}\Programs\VsMcp
DefaultGroupName=VS MCP Bridge
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#OutputDir}
OutputBaseFilename=VsMcp.Setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
DisableProgramGroupPage=yes
DisableDirPage=yes
; Restart Manager only considers our launcher, never the MCP client or Visual Studio.
CloseApplications=force
CloseApplicationsFilter=VsMcp.Launcher.exe
RestartApplications=no
UninstallDisplayIcon={app}\VsMcp.Launcher.exe
SetupLogging=yes
CreateUninstallRegKey=not IsTestInstall

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "{#Launcher}"; DestDir: "{app}"; Flags: ignoreversion; Check: LauncherNeedsUpdate
; An immutable content-addressed payload never overwrites a running Bridge, even on reinstall.
Source: "{#Payload}\*"; DestDir: "{app}\versions\{#BuildId}"; Flags: onlyifdoesntexist recursesubdirs createallsubdirs
Source: "{#Manifest}"; Flags: dontcopy
Source: "{#Vsix}"; DestName: "VsMcp.vsix"; Flags: dontcopy
; Inno tracks the shipped files for uninstall and preserves other skills.
; Claude Code reads only <skills>\<name>\SKILL.md, so SKILL.md sits directly in vs-mcp.
Source: "..\skills\vs-mcp\*"; DestDir: "{code:CodexSkillsDir}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\skills\vs-mcp\*"; DestDir: "{code:ClaudeSkillsDir}"; Flags: ignoreversion recursesubdirs createallsubdirs

[InstallDelete]
; 0.6.3 and 0.6.4 nested the skill one level deeper, which Claude Code never loaded.
Type: files; Name: "{code:CodexSkillsDir}\visual-studio\SKILL.md"
Type: files; Name: "{code:CodexSkillsDir}\.claude-plugin\plugin.json"
Type: dirifempty; Name: "{code:CodexSkillsDir}\visual-studio"
Type: dirifempty; Name: "{code:CodexSkillsDir}\.claude-plugin"
Type: files; Name: "{code:ClaudeSkillsDir}\visual-studio\SKILL.md"
Type: files; Name: "{code:ClaudeSkillsDir}\.claude-plugin\plugin.json"
Type: dirifempty; Name: "{code:ClaudeSkillsDir}\visual-studio"
Type: dirifempty; Name: "{code:ClaudeSkillsDir}\.claude-plugin"

[Icons]
Name: "{group}\Configure VS MCP with an agent"; Filename: "{sys}\notepad.exe"; Parameters: """{app}\configure-mcp-agent.txt"""; Check: not IsTestInstall
Name: "{group}\Uninstall VS MCP Bridge"; Filename: "{uninstallexe}"; Check: not IsTestInstall

[Run]
Filename: "{sys}\notepad.exe"; Parameters: """{app}\configure-mcp-agent.txt"""; Description: "Open the prompt to paste into your MCP agent"; Flags: postinstall nowait skipifsilent; Check: InstallationVerified

[UninstallDelete]
Type: files; Name: "{app}\current.txt"
Type: files; Name: "{app}\mcp-config.json"
Type: files; Name: "{app}\configure-mcp-agent.txt"

[Code]
var
  VerificationFailed: Boolean;
  FinalizingPage: TOutputMarqueeProgressWizardPage;

function InstallationVerified: Boolean;
begin
  Result := not VerificationFailed;
end;

function GetCustomSetupExitCode: Integer;
begin
  Result := 0;
  if VerificationFailed then Result := 1;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID = wpFinished) and VerificationFailed then
    WizardForm.FinishedLabel.Caption := 'VS MCP setup did not complete. The previous Bridge selection has been preserved. Review the Setup error and log before retrying.';
end;

function IsTestInstall: Boolean;
begin
  { Isolated smoke tests must not change the user's installed-app registration. }
  Result := ExpandConstant('{param:TestInstall|0}') = '1';
end;

function GetLongPathName(ShortPath, LongPath: String; BufferLength: Cardinal): Cardinal;
  external 'GetLongPathNameW@kernel32.dll stdcall';

function IsBelowDirectory(Target, Parent: String): Boolean;
begin
  Parent := AddBackslash(Parent);
  Result := (Length(Target) > Length(Parent)) and
    (CompareText(Copy(Target, 1, Length(Parent)), Parent) = 0);
end;

function IsTemporaryTestDestination(Path: String): Boolean;
var
  TempParent, LongTempParent, Target: String;
  LongLength: Cardinal;
begin
  Result := False;
  if Path = '' then Exit;
  TempParent := ExtractFileDir(ExpandConstant('{tmp}'));
  Target := ExpandFileName(Path);
  Result := IsBelowDirectory(Target, TempParent);
  if Result then Exit;
  { Inno can create its protected temp directory using an 8.3 path. }
  SetLength(LongTempParent, 32768);
  LongLength := GetLongPathName(TempParent, LongTempParent, Length(LongTempParent));
  if (LongLength = 0) or (LongLength >= Length(LongTempParent)) then Exit;
  SetLength(LongTempParent, LongLength);
  Result := IsBelowDirectory(Target, LongTempParent);
end;

procedure ShowSetupStage(Stage, Detail: String);
begin
  Log('Setup stage: ' + Stage);
  if FinalizingPage <> nil then
    FinalizingPage.SetText(Stage, Detail);
end;

#include "VisualStudio.iss"

function SkillUserHome: String;
begin
  if IsTestInstall then begin
    Result := ExpandConstant('{app}\test-user');
    Exit;
  end;
  Result := GetEnv('USERPROFILE');
  if (Result = '') or (ExtractFileDrive(Result) = '') then
    RaiseException('Cannot locate the current user profile (USERPROFILE).');
end;

function CodexSkillsDir(Param: String): String;
begin
  Result := SkillUserHome + '\.agents\skills\vs-mcp';
end;

function ClaudeSkillsDir(Param: String): String;
begin
  Result := SkillUserHome + '\.claude\skills\vs-mcp';
end;

function MoveFileEx(ExistingFileName, NewFileName: String; Flags: Cardinal): Boolean;
  external 'MoveFileExW@kernel32.dll stdcall';

function LauncherNeedsUpdate: Boolean;
var Target: String;
begin
  Target := ExpandConstant('{app}\VsMcp.Launcher.exe');
  Result := True;
  if FileExists(Target) then
    Result := GetSHA256OfFile(Target) <> '{#LauncherSha256}';
end;

procedure WriteMcpConnectionFiles;
var
  LauncherPath, Config, AgentPrompt: String;
begin
  LauncherPath := ExpandConstant('{app}\VsMcp.Launcher.exe');
  Config := LauncherPath;
  StringChangeEx(Config, '\', '\\', True);
  Config := '{' + #13#10 + '  "mcpServers": {' + #13#10 + '    "visual-studio": {' + #13#10 +
    '      "command": "' + Config + '"' + #13#10 + '    }' + #13#10 + '  }' + #13#10 + '}' + #13#10;
  if not SaveStringToFile(ExpandConstant('{app}\mcp-config.json'), UTF8Encode(Config), False) then
    RaiseException('MCP configuration could not be written.');

  AgentPrompt :=
    'Register VS MCP in this client. Add or update only the visual-studio entry.' + #13#10#13#10 +
    'Name: visual-studio' + #13#10 +
    'Transport: stdio' + #13#10 +
    'Command: %LOCALAPPDATA%\Programs\VsMcp\VsMcp.Launcher.exe' + #13#10 +
    'Arguments: none' + #13#10#13#10 +
    'Expand %LOCALAPPDATA% before saving the command. For a custom install, use the command from the mcp-config.json generated in the install folder.' + #13#10;
  if not SaveStringToFile(ExpandConstant('{app}\configure-mcp-agent.txt'), UTF8Encode(AgentPrompt), False) then
    RaiseException('The setup instructions for the MCP agent could not be written.');
end;

procedure FinalizeInstallation;
var
  Lines: TArrayOfString;
  Index, Separator: Integer;
  RelativeName, Expected, Target, PointerTemp: String;
begin
  ExtractTemporaryFile('payload.sha256');
  if not LoadStringsFromFile(ExpandConstant('{tmp}\payload.sha256'), Lines) then
    RaiseException('Cannot read the Bridge payload manifest.');
  for Index := 0 to GetArrayLength(Lines) - 1 do begin
    Separator := Pos('|', Lines[Index]);
    if Separator <> 65 then RaiseException('Invalid Bridge payload manifest.');
    Expected := Copy(Lines[Index], 1, 64);
    RelativeName := Copy(Lines[Index], 66, MaxInt);
    Target := ExpandConstant('{app}\versions\{#BuildId}\') + RelativeName;
    if not FileExists(Target) then RaiseException('Missing Bridge file: ' + RelativeName);
    if GetSHA256OfFile(Target) <> Expected then
      RaiseException('Bridge verification failed: ' + RelativeName + '. The previously selected Bridge has been preserved.');
  end;
  InstallSelectedVsix;
  ShowSetupStage('Preparing MCP connection files', 'Writing the configuration instructions for your MCP client.');
  WriteMcpConnectionFiles;
  ShowSetupStage('Activating the verified Bridge', 'Selecting the installed Bridge version.');
  { Same-volume rename is the final commit, after every payload file is verified. }
  PointerTemp := ExpandConstant('{app}\current-') + '{#BuildId}' + '.tmp';
  if not SaveStringToFile(PointerTemp, '{#BuildId}' + #13#10, False) then
    RaiseException('Cannot prepare the Bridge version pointer.');
  if not MoveFileEx(PointerTemp, ExpandConstant('{app}\current.txt'), 1 or 8) then
    RaiseException('Cannot select the new Bridge version. The previous selection has been preserved.');
  VerificationFailed := False;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep <> ssPostInstall then Exit;
  VerificationFailed := True;
  ShowSetupStage('Verifying Bridge files', 'Checking the installed files before enabling the Bridge.');
  try
    if FinalizingPage <> nil then begin
      FinalizingPage.Show;
      FinalizingPage.Animate;
    end;
    FinalizeInstallation;
  finally
    if FinalizingPage <> nil then FinalizingPage.Hide;
  end;
end;

procedure InitializeWizard;
begin
  if IsTestInstall and not IsTemporaryTestDestination(ExpandConstant('{param:DIR|}')) then
    RaiseException('Test installation requires an explicit /DIR below the temporary directory.');
  InitializeVsixPage;
  if not WizardSilent then
    FinalizingPage := CreateOutputMarqueeProgressPage('Finishing VS MCP setup',
      'Please keep Visual Studio closed until Setup finishes.');
  WizardForm.FinishedLabel.Caption :=
    'VS MCP and the vs-mcp skill for Codex and Claude Code are installed.' + #13#10#13#10 +
    'Paste the prompt from configure-mcp-agent.txt into your agent to add VS MCP to your client. For manual setup, use mcp-config.json.';
end;
