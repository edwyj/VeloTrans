#ifndef MyAppVersion
  #define MyAppVersion "0.2.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\dist\VeloTrans-win-x64-lite"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif

#define MyAppName "VeloTrans"
#define MyAppPublisher "Andy233"
#define MyAppURL "https://github.com/edwyj/VeloTrans"
#define MyAppExeName "VeloTrans.App.exe"

[Setup]
AppId={{B8F6C2D4-9E3A-4F1E-8C2D-7A5B4E3F1092}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=VeloTrans-Setup-{#MyAppVersion}-x64
SetupIconFile=..\src\VeloTrans.App\Assets\velotrans.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern dynamic
AppMutex=Local\VeloTrans.App.Instance
CloseApplications=force
RestartApplications=no
ShowLanguageDialog=no
LanguageDetectionMethod=uilanguage

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "chinesesimplified"; MessagesFile: "Languages\ChineseSimplified.isl"

[CustomMessages]
english.AutoStartTask=Start VeloTrans automatically when Windows starts
english.StartupGroup=Startup:
english.RemoveDataPrompt=Do you also want to remove your VeloTrans settings and downloaded offline models?
chinesesimplified.AutoStartTask=开机自动启动 VeloTrans
chinesesimplified.StartupGroup=启动项：
chinesesimplified.RemoveDataPrompt=是否同时删除 VeloTrans 的本地配置及已下载的离线模型？

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "autostart"; Description: "{cm:AutoStartTask}"; GroupDescription: "{cm:StartupGroup}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "portable.flag,config.json"
Source: "installed.flag"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "VeloTrans"; ValueData: """{app}\{#MyAppExeName}"""; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[Code]
procedure InitializeWizard();
begin
  // Inno Setup 默认 PageNameLabel 高度仅约 14 DIP，中文粗体在高 DPI 下底部易被裁剪约 2px
  WizardForm.PageNameLabel.Top := ScaleY(8);
  WizardForm.PageNameLabel.Height := ScaleY(22);
  WizardForm.PageDescriptionLabel.Top := WizardForm.PageNameLabel.Top + ScaleY(24);
  WizardForm.PageDescriptionLabel.Height := ScaleY(26);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    DataDir := ExpandConstant('{localappdata}\VeloTrans');
    if DirExists(DataDir) then
    begin
      if MsgBox(ExpandConstant('{cm:RemoveDataPrompt}') + #13#10 + #13#10 + DataDir, mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      begin
        DelTree(DataDir, True, True, True);
      end;
    end;
  end;
end;
