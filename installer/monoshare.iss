; Inno Setup 6 script. build.ps1 passes /DVersion=<csproj version>.
#ifndef Version
  #define Version "0.0.0"
#endif

[Setup]
AppId=MonoShare
AppName=MonoShare
AppVersion={#Version}
AppPublisher=Fridoodle
AppPublisherURL=https://github.com/Fridoodle/monoshare
DefaultDirName={autopf}\MonoShare
DisableProgramGroupPage=yes
DisableDirPage=yes
; The Explorer verb lives under HKLM, so the installer needs administrator rights anyway.
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\dist
OutputBaseFilename=MonoShare-{#Version}-setup
SetupIconFile=..\src\Monoshare\monoshare.ico
UninstallDisplayIcon={app}\monoshare.exe
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern

[Files]
Source: "..\dist\monoshare\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[Run]
Filename: "{app}\monoshare.exe"; Parameters: "--register"; Flags: runhidden waituntilterminated; StatusMsg: "Adding Share with MonoShare to the right-click menu..."

[UninstallRun]
Filename: "{app}\monoshare.exe"; Parameters: "--unregister"; Flags: runhidden waituntilterminated; RunOnceId: "Unregister"
