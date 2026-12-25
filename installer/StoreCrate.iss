; Inno Setup installer script for StoreCrate.
; Built by GitHub Actions (.github/workflows/release.yml) for both
; self-contained and framework-dependent releases.
;
; Required preprocessor defines:
;   /DAppVersion=<semver>
;   /DSourceDir=<path to published files>
;   /DOutputBaseFilename=<output exe basename without .exe>
; Optional:
;   /DFlavorLabel="Self-contained" or "Framework-dependent (.NET 11)"
;   /DRequireDotNet11=1

#ifndef AppVersion
  #define AppVersion "0.3.0"
#endif

#ifndef SourceDir
  #define SourceDir "..\publish\self-contained"
#endif

#ifndef OutputBaseFilename
  #define OutputBaseFilename "StoreCrate-" + AppVersion + "-win-x64-setup"
#endif

#ifndef FlavorLabel
  #define FlavorLabel "Self-contained"
#endif

[Setup]
AppId={{8F6D72E4-1B3C-4A9E-9D5B-7E4A2C8B1F03}
AppName=StoreCrate
AppVersion={#AppVersion}
AppVerName=StoreCrate {#AppVersion} ({#FlavorLabel})
AppPublisher=Naveen Kumar Yeluri and StoreCrate contributors
AppPublisherURL=https://github.com/NaveenKumarYeluri/StoreCrate
AppSupportURL=https://github.com/NaveenKumarYeluri/StoreCrate/issues
AppUpdatesURL=https://github.com/NaveenKumarYeluri/StoreCrate/releases
DefaultDirName={autopf}\StoreCrate
DefaultGroupName=StoreCrate
DisableProgramGroupPage=yes
LicenseFile=..\LICENSE
OutputDir=..\dist
OutputBaseFilename={#OutputBaseFilename}
SetupIconFile=..\src\StoreCrate.App\Assets\StoreCrate.ico
UninstallDisplayIcon={app}\StoreCrate.exe
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
CloseApplications=yes
MinVersion=10.0.19041

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\StoreCrate"; Filename: "{app}\StoreCrate.exe"
Name: "{autodesktop}\StoreCrate"; Filename: "{app}\StoreCrate.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\StoreCrate.exe"; Description: "{cm:LaunchProgram,StoreCrate}"; Flags: nowait postinstall skipifsilent

#ifdef RequireDotNet11
[Code]
function HasDotNet11Value(RootKey: Integer): Boolean;
var
  Names: TArrayOfString;
  I: Integer;
begin
  Result := False;
  if RegGetValueNames(RootKey, 'SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App', Names) then
  begin
    for I := 0 to GetArrayLength(Names) - 1 do
    begin
      if Pos('11.', Names[I]) = 1 then
      begin
        Result := True;
        Exit;
      end;
    end;
  end;
end;

function HasDotNet11Folder(BaseDir: string): Boolean;
var
  FindRec: TFindRec;
begin
  Result := False;
  if FindFirst(BaseDir + '\11.*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
        begin
          Result := True;
          Exit;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

function IsDotNet11DesktopInstalled(): Boolean;
begin
  // On 64-bit Windows, .NET writes x64 runtime keys under WOW6432Node (HKLM32).
  // Also check HKLM64 and the shared runtime directory as fallbacks.
  Result := HasDotNet11Value(HKLM32)
    or HasDotNet11Value(HKLM64)
    or HasDotNet11Folder(ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App'));
end;

function InitializeSetup(): Boolean;
var
  ErrorCode: Integer;
begin
  Result := True;
  if not IsDotNet11DesktopInstalled() then
  begin
    if MsgBox(
      'This framework-dependent build of StoreCrate requires the .NET 11 Desktop Runtime (x64).' + #13#10 + #13#10 +
      'It was not detected on this computer. Do you want to open the .NET 11 download page now?' + #13#10 +
      '(Or cancel and use the self-contained StoreCrate installer instead.)',
      mbConfirmation, MB_YESNO) = IDYES then
    begin
      ShellExec('open', 'https://dotnet.microsoft.com/download/dotnet/11.0', '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
    end;
  end;
end;
#endif
