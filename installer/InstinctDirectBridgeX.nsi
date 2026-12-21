; Instinct Direct Bridge X - installer
; Per-user install: no administrator rights are needed to install or to run the bridge.
; The elevated helper raises its own UAC prompt only when an elevated tool is actually used.
Unicode true
!include "MUI2.nsh"
!include "LogicLib.nsh"

; Where the three published binaries live. Overridable so CI can build the same installer from
; a publish directory of its own: makensis /DPUBDIR="C:\...\pub" installer/InstinctDirectBridgeX.nsi
!ifndef PUBDIR
  !define PUBDIR "/tmp/pub"
!endif

; Release version. Overridable so one script builds any pre-release:
;   makensis -DVERSION=0.2.0-pre installer/InstinctDirectBridgeX.nsi
; The tunnel client the bridge starts when the user turns internet access on. Shipped, not downloaded
; at run time, so the file that leaves this machine is the file that was hashed into the release.
!ifndef CLOUDFLARED_EXE
  !define CLOUDFLARED_EXE "/tmp/pub/cloudflared.exe"
!endif

!ifndef VERSION
  !define VERSION "0.1.0-pre"
!endif

Name "Instinct Direct Bridge X"
OutFile "InstinctDirectBridgeX-${VERSION}-setup.exe"
InstallDir "$LOCALAPPDATA\InstinctDirectBridgeX"
InstallDirRegKey HKCU "Software\InstinctDirectBridgeX" "InstallDir"
RequestExecutionLevel user
; zlib rather than LZMA: LZMA on a ~425 MB payload takes many minutes on a single vCPU,
; which makes the build impractical to reproduce. zlib is bigger and much faster.
SetCompressor /SOLID zlib

!define MUI_ABORTWARNING
!define MUI_FINISHPAGE_RUN "$INSTDIR\InstinctBridgeXDashboard.exe"
!define MUI_FINISHPAGE_RUN_TEXT "Open the dashboard now"
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

Section "Bridge" SecBridge
  ; Upgrade in place. If an earlier version is registered, install over that same directory instead
  ; of creating a second copy somewhere else, so one installer run replaces the old build.
  ReadRegStr $0 HKCU "Software\InstinctDirectBridgeX" "InstallDir"
  ${If} $0 != ""
    StrCpy $INSTDIR $0
  ${EndIf}

  ; The files cannot be replaced while they are running. Stop both, then give Windows a moment to
  ; release the file handles. The data directory is not touched: config, token, pairing state,
  ; tasks and logs stay exactly where they are.
  nsExec::ExecToLog 'taskkill /f /im InstinctBridgeX.exe'
  nsExec::ExecToLog 'taskkill /f /im InstinctBridgeXDashboard.exe'
  ; The bridge kills its tunnel client when it exits. This is the second line of defence for an
  ; upgrade over a build that was killed rather than closed, so no upgrade can leave a public
  ; address alive while the binaries are swapped.
  nsExec::ExecToLog 'taskkill /f /im cloudflared.exe'
  Sleep 1500

  SetOutPath "$INSTDIR"

  File "${SERVER_EXE}"
  File "${DASHBOARD_EXE}"
  File "${ELEVATED_EXE}"
  File "${INSTALL_MD}"
  File "${CLOUDFLARED_EXE}"

  ; A visible console window is deliberate in this pre-release: it shows the MCP endpoint and the
  ; dashboard token path, and closing it stops the bridge.
  CreateDirectory "$SMPROGRAMS\Instinct Direct Bridge X"
  CreateShortCut "$SMPROGRAMS\Instinct Direct Bridge X\Start bridge.lnk" "$INSTDIR\InstinctBridgeX.exe" "" "$INSTDIR\InstinctBridgeX.exe" 0
  CreateShortCut "$SMPROGRAMS\Instinct Direct Bridge X\Dashboard.lnk" "$INSTDIR\InstinctBridgeXDashboard.exe"
  CreateShortCut "$SMPROGRAMS\Instinct Direct Bridge X\Install guide.lnk" "$INSTDIR\INSTALL.md"
  CreateShortCut "$DESKTOP\Instinct Bridge.lnk" "$INSTDIR\InstinctBridgeX.exe" "" "$INSTDIR\InstinctBridgeX.exe" 0
  CreateShortCut "$DESKTOP\Instinct Bridge Dashboard.lnk" "$INSTDIR\InstinctBridgeXDashboard.exe"

  WriteRegStr HKCU "Software\InstinctDirectBridgeX" "InstallDir" "$INSTDIR"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\InstinctDirectBridgeX" "DisplayName" "Instinct Direct Bridge X (pre-release)"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\InstinctDirectBridgeX" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\InstinctDirectBridgeX" "Publisher" "Instinct"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\InstinctDirectBridgeX" "UninstallString" "$INSTDIR\Uninstall.exe"
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\InstinctDirectBridgeX" "NoModify" 1
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\InstinctDirectBridgeX" "NoRepair" 1

  WriteUninstaller "$INSTDIR\Uninstall.exe"
SectionEnd

Section "Uninstall"
  ; Kill switch on removal: stop the bridge, then make sure the tunnel client is gone before the
  ; files disappear. Without this an uninstall could leave the machine reachable with no dashboard
  ; left to turn it off.
  nsExec::ExecToLog 'taskkill /f /im InstinctBridgeX.exe'
  nsExec::ExecToLog 'taskkill /f /im cloudflared.exe'
  Sleep 800

  Delete "$INSTDIR\cloudflared.exe"
  Delete "$INSTDIR\InstinctBridgeX.exe"
  Delete "$INSTDIR\InstinctBridgeXDashboard.exe"
  Delete "$INSTDIR\Bridge.Elevated.exe"
  Delete "$INSTDIR\INSTALL.md"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"

  Delete "$SMPROGRAMS\Instinct Direct Bridge X\Start bridge.lnk"
  Delete "$SMPROGRAMS\Instinct Direct Bridge X\Dashboard.lnk"
  Delete "$SMPROGRAMS\Instinct Direct Bridge X\Install guide.lnk"
  RMDir "$SMPROGRAMS\Instinct Direct Bridge X"
  Delete "$DESKTOP\Instinct Bridge.lnk"
  Delete "$DESKTOP\Instinct Bridge Dashboard.lnk"

  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\InstinctDirectBridgeX"
  DeleteRegKey HKCU "Software\InstinctDirectBridgeX"

  ; The data directory is deliberately left in place: it holds the audit journal and task history.
  ; The install guide tells the user where it is and that deleting it is manual.
  ; Skipped in silent mode, where a modal box would hang an unattended uninstall.
  IfSilent silent_done
  MessageBox MB_OK "Instinct Direct Bridge X has been removed.$\r$\n$\r$\nYour data directory was kept at:%$\r$\n$LOCALAPPDATA\InstinctBridgeX$\r$\n$\r$\nDelete it by hand if you also want to remove the audit log, the task history and the bridge certificate. If you used internet access, the tunnel client has been stopped; no public address is left running."
  silent_done:
SectionEnd
