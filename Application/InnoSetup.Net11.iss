#define MyAppTitle "Csv Quick Viewer"
#define MyAppName "CsvQuickViewer"
#define MyOutputDir ".\bin\Release\net11.0-windows"
#define MyAppVersion (FileExists(MyOutputDir + "\" + MyAppName + ".exe") ? GetVersionNumbersString(MyOutputDir + "\" + MyAppName + ".exe") : "1.0.0.0")

[Setup]
AppVersion={#MyAppVersion}
OutputBaseFilename={#MyAppName}Installer.Net11
DefaultDirName={localappdata}\{#MyAppName}
AppName={#MyAppName}
OutputDir=..\Setup
CloseApplications=yes
PrivilegesRequiredOverridesAllowed=dialog
PrivilegesRequired=lowest
DisableDirPage=no
DisableProgramGroupPage=yes
SetupIconFile=csv_text.ico

[Tasks]
Name: "desktopicon"; Description: "Create a Desktop icon"; GroupDescription: "Additional icons:"; Flags: unchecked
Name: "startmenuicon"; Description: "Create a Start Menu shortcut"; GroupDescription: "Additional icons:"
Name: "registerext"; Description: "Associate .EIHconf files with {#MyAppTitle}"; GroupDescription: "Optional actions:"

[Files]
Source: "{#MyOutputDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[Registry]
; --- Delimited Text Values ---
Root: HKCU; Subkey: "Software\Classes\.csv"; ValueType: string; ValueName: ""; ValueData: "{#MyAppName}"; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\{#MyAppName}"; ValueType: string; ValueName: ""; ValueData: "Delimited Text File"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\{#MyAppName}\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{app}\{#MyAppName}.exe,0"
Root: HKCU; Subkey: "Software\Classes\{#MyAppName}\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppName}.exe"" ""%1"""

; --- TAB and Delimited Aliases ---
Root: HKCU; Subkey: "Software\Classes\.tab"; ValueType: string; ValueName: ""; ValueData: "{#MyAppName}"; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\.psv"; ValueType: string; ValueName: ""; ValueData: "{#MyAppName}"; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\.ssv"; ValueType: string; ValueName: ""; ValueData: "{#MyAppName}"; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\.dsv"; ValueType: string; ValueName: ""; ValueData: "{#MyAppName}"; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\.txt"; ValueType: string; ValueName: ""; ValueData: "{#MyAppName}"; Flags: uninsdeletevalue

[Icons]
; Start Menu
Name: "{autoprograms}\{#MyAppTitle}\{#MyAppTitle}"; Filename: "{app}\{#MyAppName}.exe"; Tasks: startmenuicon
Name: "{autoprograms}\{#MyAppTitle}\Uninstall {#MyAppTitle}"; Filename: "{uninstallexe}"; Tasks: startmenuicon

; Desktop shortcut
Name: "{autodesktop}\{#MyAppTitle}"; Filename: "{app}\{#MyAppName}.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppName}.exe"; Description: "{cm:LaunchProgram,{#MyAppTitle}}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; Always clean up empty app folder
Type: dirifempty; Name: "{userappdata}\{#MyAppName}"
Type: dirifempty; Name: "{app}"

[Code]
function IsDotNet11DesktopInstalled(): Boolean;
var
  ResultCode: Integer;
  TempFile: string;
  Lines: TStringList;
  i: Integer;
begin
  WizardForm.StatusLabel.Caption := 'Checking for .NET 11 Desktop runtime...';
  WizardForm.Update;
  Result := False;
  TempFile := ExpandConstant('{tmp}\dotnet.txt');
  if Exec('cmd.exe', '/C dotnet --list-runtimes > "' + TempFile + '"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    Lines := TStringList.Create;
    try
      Lines.LoadFromFile(TempFile);
      for i := 0 to Lines.Count - 1 do
        if Pos('Microsoft.WindowsDesktop.App 11.', Lines[i]) > 0 then
        begin
          Result := True;
          Break;
        end;
    finally
      Lines.Free;
    end;
  end;

  if Result then
    WizardForm.StatusLabel.Caption := '.NET 11 Desktop runtime detected.'
  else
    WizardForm.StatusLabel.Caption := '.NET 11 Desktop runtime NOT found!';

  WizardForm.Update;
end;

procedure InitializeWizard();
begin
  if not IsDotNet11DesktopInstalled() then
  begin
    MsgBox('.NET 11 Desktop runtime is not installed. The application will likely not run.' + #13#10 +
      'Please download .NET Desktop Runtime 11 from https://dotnet.microsoft.com/download/dotnet/11.0',
      mbError, MB_OK);
    Abort();
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  RemoveData: Boolean;
begin
  if CurUninstallStep = usUninstall then
  begin
    if UninstallSilent then
    begin
      RemoveData := False;
    end
    else
    begin
      RemoveData := MsgBox(
        'Do you want to remove all local settings and data for {#MyAppTitle}?',
        mbConfirmation, MB_YESNO) = IDYES;
    end;

    if RemoveData then
    begin
      DelTree(ExpandConstant('{userappdata}\{#MyAppName}'), True, True, False);
    end;
  end;
end;