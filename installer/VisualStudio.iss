var
  VsPage: TInputOptionWizardPage;
  ReplaceVsix: TNewCheckBox;
  VsIds, VsPaths: TArrayOfString;
  SelectedVs: Integer;
  VsixTestSuffix: String;

function IsIdentifier(Value: String; AllowDash: Boolean): Boolean;
var Index: Integer;
begin
  Result := False;
  if (Length(Value) = 0) or (Length(Value) > 64) then Exit;
  for Index := 1 to Length(Value) do
    if not ((Value[Index] >= '0') and (Value[Index] <= '9')) and
       not ((Value[Index] >= 'A') and (Value[Index] <= 'Z')) and
       not ((Value[Index] >= 'a') and (Value[Index] <= 'z')) and
       not (AllowDash and (Value[Index] = '-')) then Exit;
  Result := True;
end;

procedure DiscoverVisualStudio;
var
  VsWhere, InstanceId, Path, Line: String;
  Output: TExecOutput;
  Index, Count, ExitCode: Integer;
begin
  VsWhere := ExpandConstant('{pf32}\Microsoft Visual Studio\Installer\vswhere.exe');
  if not FileExists(VsWhere) then Exit;
  if not ExecAndCaptureOutput(VsWhere,
    '-products * -prerelease -version "[18.0,19.0)" -requires Microsoft.VisualStudio.Component.CoreEditor -format text -nologo',
    '', SW_HIDE, ewWaitUntilTerminated, ExitCode, Output) or (ExitCode <> 0) then
    RaiseException('Could not discover Visual Studio installations with vswhere.');

  InstanceId := '';
  for Index := 0 to GetArrayLength(Output.StdOut) - 1 do begin
    Line := Output.StdOut[Index];
    if Pos('instanceId: ', Line) = 1 then
      InstanceId := Trim(Copy(Line, Length('instanceId: ') + 1, MaxInt))
    else if Pos('installationPath: ', Line) = 1 then begin
      Path := Trim(Copy(Line, Length('installationPath: ') + 1, MaxInt));
      if IsIdentifier(InstanceId, True) and FileExists(Path + '\Common7\IDE\VSIXInstaller.exe') then begin
        Count := GetArrayLength(VsIds);
        SetArrayLength(VsIds, Count + 1);
        SetArrayLength(VsPaths, Count + 1);
        VsIds[Count] := InstanceId;
        VsPaths[Count] := Path;
      end;
      InstanceId := '';
    end;
  end;
end;

procedure InitializeVsixPage;
var
  Index: Integer;
  Requested: String;
begin
  SelectedVs := -1;
  VsixTestSuffix := ExpandConstant('{param:VsixTestRootSuffix|}');
  if IsTestInstall then begin
    if VsixTestSuffix = '' then Exit;
    if not IsIdentifier(VsixTestSuffix, False) or (Pos('VsMcp', VsixTestSuffix) <> 1) or
       (Copy(VsixTestSuffix, Length(VsixTestSuffix) - 4, 5) <> 'Tests') then
      RaiseException('VSIX test installation requires a VsMcp...Tests experimental suffix.');
  end else if VsixTestSuffix <> '' then
    RaiseException('An experimental suffix is allowed only for test installations.');

  DiscoverVisualStudio;
  Requested := ExpandConstant('{param:VsInstanceId|}');
  for Index := 0 to GetArrayLength(VsIds) - 1 do
    if CompareText(VsIds[Index], Requested) = 0 then SelectedVs := Index;
  if (Requested <> '') and (SelectedVs < 0) then
    RaiseException('The requested Visual Studio instance is not available.');
  if GetArrayLength(VsIds) = 0 then
    RaiseException('No compatible Visual Studio 2026 installation was found.');
  if (GetArrayLength(VsIds) = 1) then SelectedVs := 0;
  if WizardSilent and (SelectedVs < 0) then
    RaiseException('More than one Visual Studio installation was found. Specify /VsInstanceId or run Setup interactively.');

  if WizardSilent then Exit;
  VsPage := CreateInputOptionPage(wpWelcome, 'Select Visual Studio',
    'Choose the Visual Studio 2026 installation for VS MCP.',
    'Save your work and close the selected Visual Studio before continuing.', True, False);
  for Index := 0 to GetArrayLength(VsPaths) - 1 do VsPage.Add(VsPaths[Index]);
  if SelectedVs >= 0 then VsPage.SelectedValueIndex := SelectedVs;
  ReplaceVsix := TNewCheckBox.Create(WizardForm);
  ReplaceVsix.Parent := VsPage.Surface;
  ReplaceVsix.Top := VsPage.SurfaceHeight - ScaleY(30);
  ReplaceVsix.Width := VsPage.SurfaceWidth;
  ReplaceVsix.Caption := 'Remove the existing VS MCP extension first';
  ReplaceVsix.Checked := ExpandConstant('{param:ReplaceVsix|1}') = '1';
  VsPage.CheckListBox.Height := ReplaceVsix.Top - ScaleY(8);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if (VsPage = nil) or (CurPageID <> VsPage.ID) then Exit;
  SelectedVs := VsPage.SelectedValueIndex;
  if SelectedVs < 0 then begin
    MsgBox('Select the Visual Studio installation to update.', mbInformation, MB_OK);
    Result := False;
  end;
end;

procedure CheckVisualStudioClosed;
var
  Wmi, Processes, Process: Variant;
  Index: Integer;
  Executable, ProcessPath, CommandLine: String;
begin
  Executable := VsPaths[SelectedVs] + '\Common7\IDE\devenv.exe';
  Wmi := CreateOleObject('WbemScripting.SWbemLocator');
  Wmi := Wmi.ConnectServer('.', 'root\CIMV2');
  Processes := Wmi.ExecQuery('SELECT ExecutablePath, CommandLine FROM Win32_Process WHERE Name = ''devenv.exe''');
  for Index := 0 to Processes.Count - 1 do begin
    Process := Processes.ItemIndex(Index);
    ProcessPath := '';
    if not VarIsNull(Process.ExecutablePath) then ProcessPath := Process.ExecutablePath;
    if (ProcessPath = '') or (CompareText(ProcessPath, Executable) = 0) then begin
      if VsixTestSuffix <> '' then begin
        if not VarIsNull(Process.CommandLine) then begin
          CommandLine := Process.CommandLine;
          if Pos('/rootsuffix ' + LowerCase(VsixTestSuffix), LowerCase(CommandLine)) = 0 then Continue;
        end;
      end;
      RaiseException('Save your work and close the selected Visual Studio before retrying Setup.');
    end;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if IsTestInstall then begin
    if not IsTemporaryTestDestination(WizardDirValue) then begin
      Result := 'Test installation must use a destination below the temporary directory.';
      Exit;
    end;
    if VsixTestSuffix = '' then Exit;
  end;
  if SelectedVs < 0 then begin
    Result := 'No Visual Studio installation was selected.';
    Exit;
  end;
  try
    CheckVisualStudioClosed;
  except
    Result := GetExceptionMessage;
  end;
end;

procedure RunVsixInstaller(Action, LogName: String; Removing: Boolean);
var
  Arguments, NativeLog: String;
  ExitCode: Integer;
begin
  NativeLog := ExpandConstant('{app}\') + LogName;
  Arguments := '/quiet /instanceIds:' + VsIds[SelectedVs] + ' /logFile:"' + NativeLog + '"';
  if VsixTestSuffix <> '' then Arguments := Arguments + ' /rootSuffix:' + VsixTestSuffix;
  if not Exec(VsPaths[SelectedVs] + '\Common7\IDE\VSIXInstaller.exe',
    Arguments + ' ' + Action, '', SW_HIDE, ewWaitUntilTerminated, ExitCode) then
    RaiseException('Could not start Visual Studio VSIX Installer. Windows error ' + IntToStr(ExitCode) + '.');
  Log('VSIX Installer exited with code ' + IntToStr(ExitCode) + '. Log: ' + NativeLog);
  { 1002 is VSIXInstaller's NotInstalled result for an uninstall. }
  if (ExitCode <> 0) and not (Removing and (ExitCode = 1002)) then
    RaiseException('Visual Studio VSIX Installer returned ' + IntToStr(ExitCode) + '. See ' + NativeLog + '.');
end;

procedure RefreshVsConfiguration;
var
  Arguments: String;
  ExitCode: Integer;
begin
  Arguments := '/updateconfiguration';
  if VsixTestSuffix <> '' then Arguments := '/rootSuffix ' + VsixTestSuffix + ' ' + Arguments;
  if not Exec(VsPaths[SelectedVs] + '\Common7\IDE\devenv.exe', Arguments,
    '', SW_HIDE, ewWaitUntilTerminated, ExitCode) then
    RaiseException('Could not refresh Visual Studio extension registration. Windows error ' + IntToStr(ExitCode) + '.');
  Log('Visual Studio configuration refresh exited with code ' + IntToStr(ExitCode) + '.');
  if ExitCode <> 0 then
    RaiseException('Visual Studio configuration refresh failed with code ' + IntToStr(ExitCode) + '.');
end;

procedure InstallSelectedVsix;
var
  Vsix, Parameters: String;
  Reinstall: Boolean;
begin
  if IsTestInstall and (VsixTestSuffix = '') then Exit;
  if SelectedVs < 0 then RaiseException('No Visual Studio installation was selected.');
  ShowSetupStage('Preparing the Visual Studio extension', 'Checking the bundled extension before installation.');
  CheckVisualStudioClosed;
  ExtractTemporaryFile('VsMcp.vsix');
  Vsix := ExpandConstant('{tmp}\VsMcp.vsix');
  if GetSHA256OfFile(Vsix) <> '{#VsixSha256}' then
    RaiseException('The bundled VSIX failed verification.');
  Reinstall := ExpandConstant('{param:ReplaceVsix|0}') = '1';
  if ReplaceVsix <> nil then Reinstall := ReplaceVsix.Checked;
  if Reinstall then begin
    ShowSetupStage('Removing the existing VS MCP extension', 'Waiting for the Visual Studio Extension Installer.');
    RunVsixInstaller('/uninstall:{#VsixId}', 'vsix-uninstall.log', True);
  end;
  Parameters := '"' + Vsix + '"';
  ShowSetupStage('Installing VS MCP in Visual Studio', 'Waiting for the Visual Studio Extension Installer.');
  RunVsixInstaller(Parameters, 'vsix-install.log', False);
  ShowSetupStage('Refreshing Visual Studio configuration', 'Waiting for Visual Studio to update its extension registration.');
  RefreshVsConfiguration;
end;
