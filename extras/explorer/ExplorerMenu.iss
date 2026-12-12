; Plans D7 and D1 (owner decision 2026-12-12): Explorer's right-click menu entries of Winhance-FS, and package
; identity for Winhance.exe, in the Setup install. Included by the setup script the release workflow writes
; (.github/workflows/build-release.yml, installer-build), which puts in app-files: Winhance.exe, winhance_shell.dll
; (src/nexus_shell) and ExplorerPackage\Winhance-FS.Explorer.msix (extras/explorer/AppxManifest.xml, unsigned).
;
; 1. Classic menu, every Windows version (on Windows 11 under "Show more options"): HKLM\Software\Classes for every
;    user, removed at uninstall. The same entries Settings writes for a portable copy (ExplorerMenuEntry in
;    Winhance.Core; ExplorerLaunchTests checks that both agree).
; 2. Windows 11 new menu, and identity for the newer text recognition: the sparse package. At install: remove an older
;    registration (every user); "Winhance.exe --explorer-package prepare" makes a self-signed certificate on this PC,
;    signs a copy of the package with it, trusts it (LocalMachine\TrustedPeople) and keeps no private key; then the
;    package is registered for the user who ran the setup (runasoriginaluser), the install folder as its external
;    location. At uninstall: the package is removed for every user, then "--explorer-package remove" takes the
;    certificate out of TrustedPeople. Log: ProgramData\Winhance\Logs\ExplorerPackage.txt.

[Files]
; Explorer's Windows 11 menu runs this DLL in a COM surrogate (dllhost.exe): replaced at the next restart when in use.
Source: "app-files\winhance_shell.dll"; DestDir: "{app}"; Flags: ignoreversion restartreplace uninsrestartdelete

[Registry]
Root: HKLM; Subkey: "Software\Classes\Directory\shell\WinhanceFS.Open"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Open in Winhance-FS"; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\Directory\shell\WinhanceFS.Open"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\Winhance.exe"",0"
Root: HKLM; Subkey: "Software\Classes\Directory\shell\WinhanceFS.Open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\Winhance.exe"" --open ""%V"""
Root: HKLM; Subkey: "Software\Classes\Directory\shell\WinhanceFS.SearchInside"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Search inside with Winhance-FS"; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\Directory\shell\WinhanceFS.SearchInside"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\Winhance.exe"",0"
Root: HKLM; Subkey: "Software\Classes\Directory\shell\WinhanceFS.SearchInside\command"; ValueType: string; ValueName: ""; ValueData: """{app}\Winhance.exe"" --search-inside ""%V"""
Root: HKLM; Subkey: "Software\Classes\Directory\shell\WinhanceFS.WhatChanged"; ValueType: string; ValueName: "MUIVerb"; ValueData: "What changed here"; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\Directory\shell\WinhanceFS.WhatChanged"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\Winhance.exe"",0"
Root: HKLM; Subkey: "Software\Classes\Directory\shell\WinhanceFS.WhatChanged\command"; ValueType: string; ValueName: ""; ValueData: """{app}\Winhance.exe"" --what-changed ""%V"""
Root: HKLM; Subkey: "Software\Classes\Directory\Background\shell\WinhanceFS.Open"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Open in Winhance-FS"; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\Directory\Background\shell\WinhanceFS.Open"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\Winhance.exe"",0"
Root: HKLM; Subkey: "Software\Classes\Directory\Background\shell\WinhanceFS.Open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\Winhance.exe"" --open ""%V"""
Root: HKLM; Subkey: "Software\Classes\Directory\Background\shell\WinhanceFS.SearchInside"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Search inside with Winhance-FS"; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\Directory\Background\shell\WinhanceFS.SearchInside"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\Winhance.exe"",0"
Root: HKLM; Subkey: "Software\Classes\Directory\Background\shell\WinhanceFS.SearchInside\command"; ValueType: string; ValueName: ""; ValueData: """{app}\Winhance.exe"" --search-inside ""%V"""
Root: HKLM; Subkey: "Software\Classes\Directory\Background\shell\WinhanceFS.WhatChanged"; ValueType: string; ValueName: "MUIVerb"; ValueData: "What changed here"; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\Directory\Background\shell\WinhanceFS.WhatChanged"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\Winhance.exe"",0"
Root: HKLM; Subkey: "Software\Classes\Directory\Background\shell\WinhanceFS.WhatChanged\command"; ValueType: string; ValueName: ""; ValueData: """{app}\Winhance.exe"" --what-changed ""%V"""
Root: HKLM; Subkey: "Software\Classes\Drive\shell\WinhanceFS.Open"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Open in Winhance-FS"; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Classes\Drive\shell\WinhanceFS.Open"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\Winhance.exe"",0"
Root: HKLM; Subkey: "Software\Classes\Drive\shell\WinhanceFS.Open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\Winhance.exe"" --open ""%V"""

[Run]
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command ""Get-AppxPackage -AllUsers -Name 'Winhance-FS.Explorer' | Remove-AppxPackage -AllUsers -ErrorAction SilentlyContinue"""; Flags: runhidden waituntilterminated; MinVersion: 10.0.22000; StatusMsg: "Adding Winhance-FS to Explorer's right-click menu..."
Filename: "{app}\Winhance.exe"; Parameters: "--explorer-package prepare"; Flags: runhidden waituntilterminated; MinVersion: 10.0.22000; StatusMsg: "Adding Winhance-FS to Explorer's right-click menu..."
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command ""Add-AppxPackage -Path '{app}\ExplorerPackage\Winhance-FS.Explorer.signed.msix' -ExternalLocation '{app}'"""; Flags: runhidden waituntilterminated runasoriginaluser; MinVersion: 10.0.22000; StatusMsg: "Adding Winhance-FS to Explorer's right-click menu..."

[UninstallRun]
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command ""Get-AppxPackage -AllUsers -Name 'Winhance-FS.Explorer' | Remove-AppxPackage -AllUsers -ErrorAction SilentlyContinue"""; Flags: runhidden waituntilterminated; MinVersion: 10.0.22000; RunOnceId: "RemoveExplorerPackage"
Filename: "{app}\Winhance.exe"; Parameters: "--explorer-package remove"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveExplorerCertificate"

[UninstallDelete]
Type: files; Name: "{app}\ExplorerPackage\Winhance-FS.Explorer.signed.msix"
