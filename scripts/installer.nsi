!ifndef VERSION
  !define VERSION "0.3.0"
!endif

Unicode true
RequestExecutionLevel admin

Name "McloudClient ${VERSION}"
OutFile "..\target\installer\McloudClient-Setup-${VERSION}.exe"
InstallDir "$PROGRAMFILES64\McloudClient"
InstallDirRegKey HKLM "Software\McloudClient" "InstallDir"

VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "McloudClient"
VIAddVersionKey "FileDescription" "McloudClient installer"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "Mcloud136"

!include "MUI2.nsh"
!define MUI_ABORTWARNING
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"
!insertmacro MUI_LANGUAGE "English"

Section "Install"
  SetRegView 64
  nsExec::ExecToLog 'taskkill /IM McloudClient.exe /F'
  nsExec::ExecToLog 'taskkill /IM client-core.exe /F'
  Sleep 1000

  CreateDirectory "$INSTDIR\previous"
  ${If} ${FileExists} "$INSTDIR\McloudClient.exe"
    CopyFiles /SILENT "$INSTDIR\McloudClient.exe" "$INSTDIR\previous\McloudClient.exe"
  ${EndIf}
  ${If} ${FileExists} "$INSTDIR\client-core.exe"
    CopyFiles /SILENT "$INSTDIR\client-core.exe" "$INSTDIR\previous\client-core.exe"
  ${EndIf}

  SetOutPath "$INSTDIR"
  File /r "..\target\release\winui-payload\*.*"

  ReadEnvStr $R9 PROGRAMDATA
  CreateDirectory "$R9\McloudClient\logs"
  CreateDirectory "$R9\McloudClient\snapshots"
  CreateDirectory "$R9\McloudClient\geo"

  CreateDirectory "$SMPROGRAMS\McloudClient"
  CreateShortcut "$SMPROGRAMS\McloudClient\McloudClient.lnk" "$INSTDIR\McloudClient.exe" "" "$INSTDIR\icon.ico"
  CreateShortcut "$SMPROGRAMS\McloudClient\Uninstall.lnk" "$INSTDIR\Uninstall.exe"
  CreateShortcut "$DESKTOP\McloudClient.lnk" "$INSTDIR\McloudClient.exe" "" "$INSTDIR\icon.ico"

  WriteUninstaller "$INSTDIR\Uninstall.exe"
  WriteRegStr HKLM "Software\McloudClient" "InstallDir" "$INSTDIR"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\McloudClient" "DisplayName" "McloudClient"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\McloudClient" "UninstallString" '$\"$INSTDIR\Uninstall.exe$\"'
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\McloudClient" "DisplayIcon" "$INSTDIR\icon.ico"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\McloudClient" "DisplayVersion" "${VERSION}"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\McloudClient" "Publisher" "Mcloud136"
  WriteRegDWORD HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\McloudClient" "NoModify" 1
  WriteRegDWORD HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\McloudClient" "NoRepair" 1

  Exec '"$INSTDIR\McloudClient.exe"'
SectionEnd

Section "Uninstall"
  SetRegView 64
  nsExec::ExecToLog 'taskkill /IM McloudClient.exe /F'
  nsExec::ExecToLog 'taskkill /IM client-core.exe /F'
  Sleep 1000

  Delete "$DESKTOP\McloudClient.lnk"
  Delete "$SMPROGRAMS\McloudClient\McloudClient.lnk"
  Delete "$SMPROGRAMS\McloudClient\Uninstall.lnk"
  RMDir "$SMPROGRAMS\McloudClient"
  DeleteRegKey HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\McloudClient"
  DeleteRegKey HKLM "Software\McloudClient"

  RMDir /r "$INSTDIR"
  ; Preserve %PROGRAMDATA%\McloudClient logs, snapshots and protected secrets.
SectionEnd
