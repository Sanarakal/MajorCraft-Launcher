; MajorCraft Windows Launcher — Per-User Inno Setup Installer (No UAC required)
; Compiles cleanly on local Windows or GitHub Actions (windows-latest with preinstalled ISCC).
; Usage:
;   iscc /DAppVersion=2.2.0 /DSignedExe="path\to\MajorCraft.exe" /DConfigDir="path\to\config" /DOutputDir="path\to\out" MajorCraft.iss

#ifndef AppVersion
  #define AppVersion "2.2.0"
#endif
#ifndef SignedExe
  #define SignedExe "..\bin\Release\MajorCraft.exe"
#endif
#ifndef ConfigDir
  #define ConfigDir "..\..\..\voxelgate"
#endif
#ifndef OutputDir
  #define OutputDir "..\..\..\dist"
#endif

[Setup]
AppId={{8E74A2C4-31D8-4C76-A9D2-5F0B9E4A1C22}
AppName=МайорКрафт
AppVersion={#AppVersion}
AppVerName=МайорКрафт Лаунчер {#AppVersion}
AppPublisher=МайорКрафт
AppPublisherURL=https://world404.ru
AppSupportURL=https://world404.ru/start
AppUpdatesURL=https://github.com/Sanarakal/MajorCraft-Launcher/releases
DefaultDirName={localappdata}\MajorCraft
DisableDirPage=no
DefaultGroupName=МайорКрафт
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=MajorCraft-Setup-{#AppVersion}
SetupIconFile=..\Assets\MajorCraft.ico
UninstallDisplayIcon={app}\MajorCraft.exe
UninstallDisplayName=МайорКрафт — Лаунчер
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=force
RestartApplications=no
VersionInfoVersion={#AppVersion}.0
VersionInfoCompany=МайорКрафт
VersionInfoDescription=Установщик лаунчера МайорКрафт для Minecraft 1.21.1 Fabric
VersionInfoProductName=МайорКрафт

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; GroupDescription: "Ярлыки:"
Name: "protocol"; Description: "Включить запуск в 1 клик с сайта world404.ru (majorcraft://)"; GroupDescription: "Интеграция:"

[Files]
Source: "{#SignedExe}"; DestDir: "{app}"; DestName: "MajorCraft.exe"; Flags: ignoreversion
Source: "{#ConfigDir}\launcher.json"; DestDir: "{app}"; Flags: ignoreversion; Check: FileExists(ExpandConstant('{#ConfigDir}\launcher.json'))
Source: "{#ConfigDir}\catalog.json"; DestDir: "{app}"; Flags: ignoreversion; Check: FileExists(ExpandConstant('{#ConfigDir}\catalog.json'))

[Icons]
Name: "{autoprograms}\МайорКрафт\МайорКрафт"; Filename: "{app}\MajorCraft.exe"; WorkingDir: "{app}"; Comment: "Лаунчер МайорКрафт — Minecraft 1.21.1 Fabric"
Name: "{autodesktop}\МайорКрафт"; Filename: "{app}\MajorCraft.exe"; WorkingDir: "{app}"; Comment: "Лаунчер МайорКрафт — Minecraft 1.21.1 Fabric"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Classes\majorcraft"; ValueType: string; ValueName: ""; ValueData: "URL:MajorCraft Launcher Protocol"; Flags: uninsdeletekey; Tasks: protocol
Root: HKCU; Subkey: "Software\Classes\majorcraft"; ValueType: string; ValueName: "URL Protocol"; ValueData: ""; Tasks: protocol
Root: HKCU; Subkey: "Software\Classes\majorcraft\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\MajorCraft.exe"",0"; Tasks: protocol
Root: HKCU; Subkey: "Software\Classes\majorcraft\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\MajorCraft.exe"" ""%1"""; Tasks: protocol

[Run]
Filename: "{app}\MajorCraft.exe"; Description: "Запустить лаунчер МайорКрафт"; Flags: nowait postinstall skipifsilent

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: string;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    if not UninstallSilent then
    begin
      if MsgBox('Удалить также загруженные файлы игры, кэш, скриншоты и настройки из %LOCALAPPDATA%\MajorCraft?' + #13#10 +
                'Нажми «Нет», чтобы сохранить миры, скриншоты и настройки.', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      begin
        DataDir := ExpandConstant('{app}');
        DelTree(DataDir + '\instances', True, True, True);
        DelTree(DataDir + '\assets', True, True, True);
        DelTree(DataDir + '\libraries', True, True, True);
        DelTree(DataDir + '\versions', True, True, True);
        DelTree(DataDir + '\runtime', True, True, True);
        DelTree(DataDir + '\packs', True, True, True);
        DelTree(DataDir + '\logs', True, True, True);
        DelTree(DataDir + '\updates', True, True, True);
        DeleteFile(DataDir + '\accounts.json');
        DeleteFile(DataDir + '\session.json');
        DeleteFile(DataDir + '\preferences.json');
        DeleteFile(DataDir + '\catalog-cache.json');
      end;
    end;
  end;
end;
