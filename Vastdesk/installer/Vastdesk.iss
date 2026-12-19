; Установщик Vastdesk (Inno Setup 6.3+). Сборка: build-installer.ps1
#define AppName "Vastdesk"
#define AppVersion "0.2.0-alpha"
#define AppExe "Vastdesk.exe"
#define Src "..\bin\Release\net8.0-windows\win-x64\publish"

[Setup]
AppId={{B7C1E0A4-5D0B-4E43-9A57-2F6B0C7D41A9}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=xworldcat5507-eng
AppPublisherURL=https://github.com/xworldcat5507-eng/Vastdesk
AppSupportURL=https://github.com/xworldcat5507-eng/Vastdesk/issues
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
OutputDir=output
OutputBaseFilename=Vastdesk-Setup-{#AppVersion}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
SetupIconFile=..\Assets\vastdesk.ico
UninstallDisplayIcon={app}\{#AppExe}
; для портативной версии запись об удалении не создаётся
Uninstallable=not IsPortable
CreateUninstallRegKey=not IsPortable

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Check: not IsPortable; Flags: unchecked
Name: "autostart"; Description: "Запускать вместе с Windows / Start with Windows"; Check: not IsPortable; Flags: unchecked

[Files]
Source: "{#Src}\{#AppExe}"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"; Check: not IsPortable
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon; Check: not IsPortable

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Vastdesk"; ValueData: """{app}\{#AppExe}"""; Tasks: autostart; Flags: uninsdeletevalue

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[Code]
var
  TypePage: TInputOptionWizardPage;
  LastKind: Integer;

function IsPortable: Boolean;
begin
  Result := (TypePage <> nil) and TypePage.Values[1];
end;

function T(const Ru, En: String): String;
begin
  if ActiveLanguage = 'russian' then Result := Ru else Result := En;
end;

procedure InitializeWizard;
begin
  LastKind := -1;
  TypePage := CreateInputOptionPage(wpWelcome,
    T('Тип установки', 'Installation type'),
    T('Как вы хотите установить Vastdesk?', 'How do you want to install Vastdesk?'),
    T('Выберите вариант и нажмите «Далее».', 'Choose an option and click Next.'),
    True, False);
  TypePage.Add(T('Обычная установка: ярлыки, удаление через «Приложения», автозапуск по желанию',
                 'Regular install: shortcuts, uninstaller, optional autostart'));
  TypePage.Add(T('Портативная версия: просто папка с программой, ничего не пишется в систему, настройки хранятся рядом',
                 'Portable: just a folder, nothing written to the system, settings stored next to the exe'));
  TypePage.Values[0] := True;
end;

procedure CurPageChanged(CurPageID: Integer);
var
  Kind: Integer;
begin
  if CurPageID = wpSelectDir then
  begin
    if IsPortable then Kind := 1 else Kind := 0;
    if Kind <> LastKind then
    begin
      LastKind := Kind;
      if Kind = 1 then
        WizardForm.DirEdit.Text := ExpandConstant('{userdocs}\Vastdesk Portable')
      else
        WizardForm.DirEdit.Text := ExpandConstant('{autopf}\Vastdesk');
    end;
  end;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := False;
  if (PageID = wpSelectTasks) and IsPortable then Result := True;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and IsPortable then
    SaveStringToFile(ExpandConstant('{app}\portable.flag'), 'portable', False);
end;
