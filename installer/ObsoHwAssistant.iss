; Inno Setup script for OBSO HW Assistant.
; Build:  ISCC.exe /DAppVersion=0.2.0 installer\ObsoHwAssistant.iss
; Input:  the `dotnet publish src/ObsoHwAssistant -c Release -o publish` folder (override with /DPublishDir=...).
; Output: installer\Output\ObsoHwAssistant-Setup-<version>.exe

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\publish"
#endif

#define AppName "OBSO HW Assistant"
#define AppExe "ObsoHwAssistant.exe"
#define DotNetUrl "https://dotnet.microsoft.com/download/dotnet/10.0"

[Setup]
; Fixed GUID: identifies this app across upgrades. Never change it.
AppId={{6B2F5C1E-3D74-4A8B-9E0A-5C7D1F2A9B43}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=OBSO Digital s.r.o.
AppPublisherURL=https://github.com/obsoHD/OBSO-HW-Assistant
AppSupportURL=https://github.com/obsoHD/OBSO-HW-Assistant/issues
; Program Files only: the app runs elevated, so its folder must not be user-writable (see SECURITY.md).
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupIconFile=..\src\ObsoHwAssistant\Assets\app.ico
UninstallDisplayIcon={app}\{#AppExe}
LicenseFile=..\LICENSE.md
OutputDir=Output
OutputBaseFilename=ObsoHwAssistant-Setup-{#AppVersion}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
; The app holds this mutex (App.xaml.cs); Setup asks the user to close it before install/uninstall.
AppMutex=Local\ObsoHwAssistant.App
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"

[Run]
Filename: "{app}\{#AppExe}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent runascurrentuser

[UninstallRun]
; First give other RGB software back what OBSO took over (services' original start types, services
; restarted, Windows Dynamic Lighting switched back on), from the record in the user's settings.
; Must run before anything else here and while the app's files still exist.
Filename: "{app}\{#AppExe}"; Parameters: "--hand-back-all"; Flags: runhidden waituntilterminated; RunOnceId: "HandBackRgbTakeovers"
; "Start with Windows" is a scheduled task created by the app itself (StartupTask.cs, name "ObsoHwAssistant").
; The app has no cleanup command, so remove the task here. Failure (task absent) is ignored.
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""ObsoHwAssistant"" /F"; Flags: runhidden; RunOnceId: "DeleteStartupTask"
; Legacy task name from before the rename (StartupTask.LegacyTaskName).
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""CpuMode"" /F"; Flags: runhidden; RunOnceId: "DeleteLegacyStartupTask"

[Code]
function DesktopRuntimeInstalled: Boolean;
var
  FindRec: TFindRec;
begin
  Result := False;
  if FindFirst(ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App\10.*'), FindRec) then
  begin
    try
      repeat
        if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
        begin
          Result := True;
          Break;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

function InitializeSetup: Boolean;
var
  ErrCode: Integer;
begin
  Result := True;
  if not DesktopRuntimeInstalled then
  begin
    if SuppressibleMsgBox(
      '{#AppName} needs the .NET 10 Desktop Runtime (x64), which was not found on this PC.' + #13#10#13#10 +
      'Download it from:' + #13#10 + '{#DotNetUrl}' + #13#10#13#10 +
      'Choose Yes to open the download page and cancel setup, then run setup again after installing the runtime.' + #13#10 +
      'Choose No to continue anyway (the app will not start until the runtime is installed).',
      mbConfirmation, MB_YESNO, IDYES) = IDYES then
    begin
      ShellExec('open', '{#DotNetUrl}', '', '', SW_SHOWNORMAL, ewNoWait, ErrCode);
      Result := False;
    end;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  SettingsDir: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    SettingsDir := ExpandConstant('{userappdata}\ObsoHwAssistant');
    // Default is to keep settings; silent uninstalls always keep them.
    if DirExists(SettingsDir) and (not UninstallSilent) then
      if MsgBox('Also remove your settings and logs in' + #13#10 + SettingsDir + '?',
                mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
        DelTree(SettingsDir, True, True, True);
  end;
end;
