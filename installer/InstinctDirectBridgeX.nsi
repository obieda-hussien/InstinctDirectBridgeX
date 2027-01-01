; Instinct Direct Bridge X - installer
; Per-user install: no administrator rights are needed to install or to run the bridge.
; The elevated helper raises its own UAC prompt only when an elevated tool is actually used.
Unicode true
!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"
!include "StrFunc.nsh"
; Declare the string helper once at global scope, as StrFunc requires.
${StrStr}

; Where the three published binaries live. Overridable so CI can build the same installer from
; a publish directory of its own: makensis /DPUBDIR="C:\...\pub" installer/InstinctDirectBridgeX.nsi
!ifndef PUBDIR
  !define PUBDIR "/tmp/pub"
!endif

; Release version. Overridable so one script builds any pre-release:
;   makensis -DVERSION=0.2.0-pre installer/InstinctDirectBridgeX.nsi
!ifndef VERSION
  !define VERSION "0.1.0-pre"
!endif

; The assembly version the shipped binaries must carry after the copy, as three parts with no
; pre-release suffix (FileVersion reads 0.7.1.0). CI passes it from <Version> in
; Directory.Build.props. If it is wrong the install fails loudly instead of leaving a mixed build.
!ifndef ASSEMBLYVERSION
  !define ASSEMBLYVERSION "0.0.0"
!endif

; The Rust core. It goes beside the host because that is where the host looks for it: the bridge starts it from its own
; folder, and a build without it is a bridge whose conversation is served by nothing. Default is where a local release
; build leaves it, relative to this script.
!ifndef CORE_EXE
  !define CORE_EXE "..\core\target\release\bridge-core.exe"
!endif

; The one entry this product has ever been listed under in Apps and Features, and the name it used
; before 1.2.0. The key path has not changed since 0.7.x, so the old name is a value inside the same
; key - but a machine that upgraded has to end up with one clean entry, not an entry that still calls
; itself a pre-release because nothing rewrote it.
!define UNINSTALL_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\InstinctDirectBridgeX"
!define PRODUCT_NAME "Instinct Direct Bridge X"
!define LEGACY_PRODUCT_NAME "Instinct Direct Bridge X (pre-release)"

; The OmniLink sidecar and the Java runtime it runs on, built by scripts/build-omni-runtime.ps1.
; Empty means "no OmniLink in this build", which keeps the installer buildable without a JDK on the
; build machine - but a release is always built with it, so the feature is never a thing the user has
; to install himself.
!ifndef OMNI_DIR
  !define OMNI_DIR ""
!endif

; Every stage, one line, in a file that survives the run - silent included.
;
; A silent install with no record is unfalsifiable. Three silent runs on the owner's machine stopped the bridge,
; installed nothing, never exited and left nothing to read: no window, no error file, no exit code. Whatever the
; cause was, the next run has to say where it stopped, and this is how.
!define INSTALL_LOG "$TEMP\InstinctDirectBridgeX-install.log"

Function LogLine
  Exch $0
  Push $1
  ; A log that cannot be opened must not become the failure it is meant to record. FileWrite on a handle that was
  ; never opened is an NSIS error, and in silent mode that error has no window to appear in - which is the same trap
  ; as the file-in-use dialog. ClearErrors, write only on a real handle, and carry on either way.
  ClearErrors
  FileOpen $1 "${INSTALL_LOG}" a
  ${If} ${Errors}
    Pop $1
    Pop $0
    Return
  ${EndIf}
  FileWrite $1 "$0$\r$\n"
  FileClose $1
  Pop $1
  Pop $0
FunctionEnd

!macro Log TEXT
  Push "${TEXT}"
  Call LogLine
!macroend

; Stop a process and prove it stopped. taskkill returns 128 when the process was not running, which
; is the normal case on a first install; anything else, or a process still listed afterwards, means
; the copy would silently leave the old binary in place, so the install stops before touching
; anything. That silent half-update is the defect this exists to prevent.
!macro StopBridgeProcess IMAGENAME FRIENDLY
  ; /t kills the process tree. The OmniLink sidecar is a java process the bridge starts, so without the
  ; tree it outlives a bridge killed by image name and keeps the old jar and runtime open while the new
  ; files are copied.
  nsExec::ExecToStack /TIMEOUT=20000 '"$SYSDIR\taskkill.exe" /f /t /im "${IMAGENAME}"'
  Pop $R9
  Pop $R8
  !insertmacro Log "taskkill ${IMAGENAME}: exit $R9"
  Sleep 400
  nsExec::ExecToStack /TIMEOUT=15000 '"$SYSDIR\tasklist.exe" /fi "IMAGENAME eq ${IMAGENAME}" /nh'
  Pop $R9
  Pop $R8
  ${StrStr} $R7 $R8 "${IMAGENAME}"
  ${If} $R7 != ""
    Push "${FRIENDLY} (${IMAGENAME}) is still running and could not be closed.$\r$\n$\r$\nIf it is running as administrator, an installer started normally cannot close it: close it by hand, or start this installer as administrator. Nothing has been changed."
    Call FailInstall
  ${EndIf}
!macroend


; Fail the install loudly. In interactive mode the user gets a dialog; in silent mode a dialog would
; hang an unattended run, so the message goes to a file and the process exits non-zero instead.
Function FailInstall
  Exch $0
  Push $0
  Call LogLine
  Pop $0
  IfSilent silent_failure
    MessageBox MB_ICONSTOP|MB_OK "$0"
    Abort
  silent_failure:
    FileOpen $1 "$TEMP\\InstinctDirectBridgeX-install-error.txt" w
    FileWrite $1 "$0"
    FileClose $1
    SetErrorLevel 1
    Quit
FunctionEnd

; Every shipped binary must report the release's file version. A locked file that could not be
; replaced leaves the old version behind, and that is what made a 0.7.0 host run a 0.2.4 dashboard.
Function VerifyShippedBinary
  Exch $0
  StrCpy $R2 $0
  ${GetFileVersion} "$INSTDIR\$R2" $R3
  ${If} $R3 == ""
    Push "Installation incomplete.$\r$\n$\r$\n$R2 is missing from $INSTDIR.$\r$\n$\r$\nYour data directory and pairing are untouched."
    Call FailInstall
  ${EndIf}
  ${If} $R3 != "${ASSEMBLYVERSION}.0"
  ${AndIf} $R3 != "${ASSEMBLYVERSION}"
    Push "Installation incomplete.$\r$\n$\r$\n$R2 is version $R3 but this installer ships ${ASSEMBLYVERSION}. The file could not be replaced, most likely because it was still running.$\r$\n$\r$\nClose the dashboard and the bridge, then run this installer again. Your data directory and pairing are untouched."
    Call FailInstall
  ${EndIf}
  Pop $0
FunctionEnd

; The OmniLink runtime has no release version of its own, so the file that can prove a copy is checked by
; its file version - the same evidence VerifyShippedBinary uses for the three binaries. java.exe carries
; one; a copy that did not happen leaves the previous runtime behind.
; $0 = the shipped copy, $1 = the path under $INSTDIR.
Function VerifyShippedFileVersion
  Pop $1
  Pop $0
  ${GetFileVersion} "$0" $R8
  ${GetFileVersion} "$INSTDIR\$1" $R9
  ${If} $R8 != ""
  ${AndIf} $R9 != ""
  ${AndIf} $R8 != $R9
    Push "Installation incomplete.$\r$\n$\r$\n$1 is version $R9 but this installer ships $R8. The file could not be replaced, most likely because it was still running.$\r$\n$\r$\nClose the bridge, then run this installer again. Your data directory and pairing are untouched."
    Call FailInstall
  ${EndIf}
FunctionEnd

; The browser half's source: the extension the owner loads once, and the id Chrome will pin it to. Defaulted
; relative to this script so a local build needs no extra switch, and overridden by CI so the path is explicit.
!ifndef EXTENSION_DIR
  !define EXTENSION_DIR "..\browser-extension"
!endif

Name "Instinct Direct Bridge X"
; Overridable so a deliberate-failure build cannot overwrite the real installer in the same directory.
!ifndef OUTFILE
  !define OUTFILE "InstinctDirectBridgeX-${VERSION}-setup.exe"
!endif
OutFile "${OUTFILE}"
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
  StrCpy $R0 "interactive"
  IfSilent 0 +2
  StrCpy $R0 "silent"
  !insertmacro Log "=== install ${VERSION} starting, $R0, from $EXEDIR ==="

  ; Upgrade in place. If an earlier version is registered, install over that same directory instead
  ; of creating a second copy somewhere else, so one installer run replaces the old build.
  ReadRegStr $0 HKCU "Software\InstinctDirectBridgeX" "InstallDir"
  ${If} $0 != ""
    StrCpy $INSTDIR $0
  ${EndIf}

  ; The files cannot be replaced while they are running. Stop both, then give Windows a moment to
  ; release the file handles. The data directory is not touched: config, token, pairing state,
  ; tasks and logs stay exactly where they are.
  ; What was running when the installer arrived, so the same thing can be running when it leaves. An update
  ; applied by an agent over the bridge's own connection kills the only line it has; a silent install that
  ; stopped a bridge and did not start it again left the machine with no bridge until a person opened it,
  ; which is exactly what an agent cannot do from outside. $R5 = the bridge was up, $R4 = the dashboard was up.
  StrCpy $R5 "0"
  StrCpy $R4 "0"
  nsExec::ExecToStack '"$SYSDIR\tasklist.exe" /fi "IMAGENAME eq InstinctBridgeX.exe" /nh'
  Pop $R9
  Pop $R8
  ${StrStr} $R6 $R8 "InstinctBridgeX.exe"
  ${If} $R6 != ""
    StrCpy $R5 "1"
  ${EndIf}
  nsExec::ExecToStack '"$SYSDIR\tasklist.exe" /fi "IMAGENAME eq InstinctBridgeXDashboard.exe" /nh'
  Pop $R9
  Pop $R8
  ${StrStr} $R6 $R8 "InstinctBridgeXDashboard.exe"
  ${If} $R6 != ""
    StrCpy $R4 "1"
  ${EndIf}

  !insertmacro StopBridgeProcess "InstinctBridgeXDashboard.exe" "The dashboard"
  !insertmacro StopBridgeProcess "InstinctBridgeX.exe" "The bridge"
  !insertmacro StopBridgeProcess "bridge-core.exe" "The Rust core"
  !insertmacro StopBridgeProcess "Bridge.Elevated.exe" "The elevated helper"
  ; The tunnel agent is not bundled (ngrok's terms require their written consent to redistribute it to
  ; people who keep their own account; the dashboard downloads and hash-checks it instead). It dies with
  ; the bridge through the Windows job object, so there is no blanket kill of ngrok.exe here: that would
  ; also kill any ngrok session the user runs for something else.
  Sleep 800

  SetOutPath "$INSTDIR"

  !insertmacro Log "install directory: $INSTDIR"
  SetOverwrite on
  ; /nonfatal on every copy: a file still held by a running process makes NSIS show its "Error opening file for
  ; writing" dialog with Retry, and in silent mode that dialog has nowhere to appear - the install waits on an
  ; invisible box for ever. That is what three silent runs on the owner's machine did, and what his by-hand run
  ; showed as the same dialog on InstinctBridgeX.exe. With /nonfatal the copy fails quietly, VerifyShippedBinary
  ; below catches the stale version, and FailInstall writes the sentence and the exit code.
  File /nonfatal "${SERVER_EXE}"
  File /nonfatal "${CORE_EXE}"
  File /nonfatal "${DASHBOARD_EXE}"
  File /nonfatal "${ELEVATED_EXE}"
  File /nonfatal "${INSTALL_MD}"

  ; The browser half. The extension is copied, not registered with Chrome: installing an unpacked extension is
  ; the browser's own decision, and the one step the owner takes. What is done here is everything around that
  ; step - the files in their final place, the native-host manifest naming this executable, and the registry
  ; values that tell Chrome and Edge where that manifest is.
  RMDir /r "$INSTDIR\browser-extension"
  SetOutPath "$INSTDIR\browser-extension"
  File /r "${EXTENSION_DIR}\*.*"
  SetOutPath "$INSTDIR"

  ; The bridge writes its own manifest: it is JSON containing Windows paths, and a path quoted by hand in a
  ; script is the kind of thing that fails on someone else's machine and not on mine. A non-zero exit here
  ; fails the install loudly, because a browser card that never turns green is worse than an install that says
  ; what went wrong.
  !insertmacro Log "registering the browser half"
  nsExec::ExecToLog /TIMEOUT=60000 '"$INSTDIR\InstinctBridgeX.exe" --register-browser-host'
  Pop $0
  !insertmacro Log "browser half registration: exit $0"
  ${If} $0 != 0
    Push "Installation incomplete.$\r$\n$\r$\nThe browser half could not be registered (exit code $0). The bridge itself is installed and will run; the browser extension will not be able to reach it. Run this installer again, and if it fails the same way, the log above says why."
    Call FailInstall
  ${EndIf}

  ; OmniLink: the sidecar jar and the runtime it needs. Copied as a directory so the runtime's own layout
  ; is preserved; the bridge looks for it under omni\ before it looks for a Java on the machine.
  !if "${OMNI_DIR}" != ""
    ; A java sidecar from the previous install does not die with the bridge by name, and NSIS File skips a
    ; file it cannot replace without saying so. Ask before copying: if the old jar cannot be opened for
    ; writing, something still holds it and the copy below would be a silent no-op.
    ${If} ${FileExists} "$INSTDIR\omni\omni-sidecar.jar"
      ClearErrors
      FileOpen $9 "$INSTDIR\omni\omni-sidecar.jar" a
      ${If} ${Errors}
        Push "The OmniLink sidecar from the previous install is still running and holding omni\omni-sidecar.jar.$\r$\n$\r$\nClose the bridge, then run this installer again. Your data directory and pairing are untouched."
        Call FailInstall
      ${EndIf}
      FileClose $9
    ${EndIf}

    ; The runtime file this installer carries, kept apart so it can be compared with what lands in $INSTDIR.
    InitPluginsDir
    SetOutPath "$PLUGINSDIR"
    File /oname=shipped-omni-java.exe "${OMNI_DIR}\omni-runtime\bin\java.exe"

    ; The jar arrives under a temporary name and is renamed into place: a rename cannot leave half a file
    ; behind, and it fails when a running java still holds the old jar - the state a previous sidecar
    ; leaves. The temporary file surviving the rename is the proof that it did not happen.
    SetOutPath "$INSTDIR\omni"
    File /oname=omni-sidecar.jar.new "${OMNI_DIR}\omni-sidecar.jar"
    Delete "$INSTDIR\omni\omni-sidecar.jar"
    ClearErrors
    Rename "$INSTDIR\omni\omni-sidecar.jar.new" "$INSTDIR\omni\omni-sidecar.jar"
    ${If} ${Errors}
    ${OrIf} ${FileExists} "$INSTDIR\omni\omni-sidecar.jar.new"
      Push "Installation incomplete.$\r$\n$\r$\nThe OmniLink sidecar could not be replaced: omni\omni-sidecar.jar is still held by a running java process, so the new bridge would start the previous sidecar.$\r$\n$\r$\nClose the bridge, then run this installer again. Your data directory and pairing are untouched."
      Call FailInstall
    ${EndIf}
    SetOutPath "$INSTDIR\omni\omni-runtime"
    File /r "${OMNI_DIR}\omni-runtime\*.*"
    SetOutPath "$INSTDIR"
  !endif

  !insertmacro Log "files copied"
  ; Prove the copy, file by file, before anything is registered or a shortcut points at it.
  Push "InstinctBridgeX.exe"
  Call VerifyShippedBinary
  Push "InstinctBridgeXDashboard.exe"
  Call VerifyShippedBinary
  Push "Bridge.Elevated.exe"
  Call VerifyShippedBinary

  ; The runtime's java.exe is the file a running sidecar holds, so its version is read back from the
  ; install the way the three binaries are. The jar was proved by the rename above.
  !if "${OMNI_DIR}" != ""
    Push "$PLUGINSDIR\shipped-omni-java.exe"
    Push "omni\omni-runtime\bin\java.exe"
    Call VerifyShippedFileVersion
  !endif

  ; A visible console window is deliberate: it shows the MCP endpoint and the
  ; dashboard token path, and closing it stops the bridge.
  CreateDirectory "$SMPROGRAMS\Instinct Direct Bridge X"
  CreateShortCut "$SMPROGRAMS\Instinct Direct Bridge X\Start bridge.lnk" "$INSTDIR\InstinctBridgeX.exe" "" "$INSTDIR\InstinctBridgeX.exe" 0
  CreateShortCut "$SMPROGRAMS\Instinct Direct Bridge X\Dashboard.lnk" "$INSTDIR\InstinctBridgeXDashboard.exe"
  CreateShortCut "$SMPROGRAMS\Instinct Direct Bridge X\Install guide.lnk" "$INSTDIR\INSTALL.md"
  CreateShortCut "$DESKTOP\Instinct Bridge.lnk" "$INSTDIR\InstinctBridgeX.exe" "" "$INSTDIR\InstinctBridgeX.exe" 0
  CreateShortCut "$DESKTOP\Instinct Bridge Dashboard.lnk" "$INSTDIR\InstinctBridgeXDashboard.exe"

  WriteRegStr HKCU "Software\InstinctDirectBridgeX" "InstallDir" "$INSTDIR"
  ; Renamed from "Instinct Direct Bridge X (pre-release)". The old key is removed first rather than
  ; overwritten in place: an upgrade that only rewrote DisplayName would leave whatever else the old
  ; version put there (an UninstallString, NoModify/NoRepair flags, a stale EstimatedSize) and the
  ; machine would carry two generations of the same entry's values. Delete, then write one entry.
  ReadRegStr $0 HKCU "${UNINSTALL_KEY}" "DisplayName"
  ${If} $0 == "${LEGACY_PRODUCT_NAME}"
    DeleteRegKey HKCU "${UNINSTALL_KEY}"
  ${EndIf}

  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayName" "${PRODUCT_NAME}"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "Publisher" "Instinct"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "UninstallString" "$INSTDIR\Uninstall.exe"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoRepair" 1

  WriteUninstaller "$INSTDIR\Uninstall.exe"

  ; Started again, in the order the install guide tells a person to use: the bridge first, then the
  ; dashboard. Only what was already running is restarted - an installer that launches things nobody asked
  ; for is its own surprise - and the bridge is given a moment to open its door before the dashboard polls it.
  ; Launched through the shell, not as a child of the installer. A child would be part of the installer's process
  ; tree, and PowerShell's `Start-Process -Wait` - which is how an agent runs a silent update - waits for the whole
  ; tree: the installer would never look finished, which is the same hang as a dialog, one layer out. ExecShell
  ; starts it detached, so the installer exits and the bridge keeps running.
  ; Detached through `cmd /c start`, which is the form that reliably leaves the installer's process tree: the
  ; installer runs cmd, cmd starts the bridge and exits, and the bridge's parent is gone. Both `Exec` (a plain child)
  ; and `ExecShell` left `Start-Process -Wait` waiting on the tree in CI - twenty minutes of nothing - and that wait is
  ; exactly how an agent runs a silent update.
  ; ShellExecute, because it is the only launch here that does not hand our stdio to the child. Exec and
  ; `cmd /c start` both pass the installer's own stdout handle down, the bridge holds that handle for as long as it
  ; runs, and a caller that waits on the installer with PowerShell's Start-Process -Wait waits on the pipe as well -
  ; which is a silent update that never looks finished.
  ${If} $R5 == "1"
    ExecShell "open" "$INSTDIR\InstinctBridgeX.exe"
    Sleep 1500
  ${EndIf}
  ${If} $R4 == "1"
    ExecShell "open" "$INSTDIR\InstinctBridgeXDashboard.exe"
  ${EndIf}
  !insertmacro Log "=== install ${VERSION} complete; restarted bridge=$R5 dashboard=$R4 ==="
SectionEnd

Section "Uninstall"
  ; A process cannot remove the directory it is working in, and Start-Process leaves the working directory
  ; at the executable's own folder. That is what run 51109251831 showed: nothing left behind, nothing still
  ; running, and the install directory still there - empty and undeletable. Move out of it first.
  SetOutPath "$PLUGINSDIR"

  ; Kill switch on removal: stop the bridge, which takes its tunnel agent and its OmniLink sidecar with
  ; it. /t kills the process tree, and the bridge puts both children in a kill-on-close job object as
  ; well, so the tree is already gone when this runs even if the bridge itself died first. Without that
  ; the sidecar's java.exe kept omni\omni-runtime open, RMDir /r failed on the open files, and the
  ; install directory survived every uninstall.
  nsExec::ExecToLog 'taskkill /f /t /im InstinctBridgeX.exe'
  ; The dashboard is a separate process and nothing used to stop it, so an uninstall with it open left
  ; InstinctBridgeXDashboard.exe behind for the same reason. The elevated helper holds its own binary
  ; while it works, so it goes too.
  nsExec::ExecToLog 'taskkill /f /t /im InstinctBridgeXDashboard.exe'
  nsExec::ExecToLog 'taskkill /f /t /im Bridge.Elevated.exe'

  ; The bundled runtime is the one thing a hard kill of the bridge can leave holding files: the sidecar is a java
  ; process, and Windows will not delete jvm.dll or lib\modules while it has them mapped. The job object normally
  ; takes it with the bridge, but "normally" is what left eighteen files behind on an upgrade (run 53074246838,
  ; step "upgrade over an existing install": exit code 0 and the whole of omni\ still there). So the uninstaller
  ; stops it itself - and stops only the java that lives inside its own runtime folder. A java anywhere else on
  ; the machine is the owner's and is not this uninstaller's to kill; the e2e proves that with a second java
  ; running from another folder that has to survive.
  nsExec::ExecToLog 'powershell -NoProfile -NonInteractive -Command "Get-Process -Name java -ErrorAction SilentlyContinue | Where-Object { $$_.Path -ieq \"$INSTDIR\omni\omni-runtime\bin\java.exe\" } | ForEach-Object { Stop-Process -Id $$_.Id -Force }"'
  Sleep 900

  ; The browser half goes first, while the executable that knows how to unregister it is still on disk. Doing
  ; this after the deletes would leave a manifest pointing at a program that is no longer there, and Chrome
  ; would keep starting a host that cannot exist.
  nsExec::ExecToLog /TIMEOUT=60000 '"$INSTDIR\InstinctBridgeX.exe" --unregister-browser-host'
  Delete "$INSTDIR\com.instinct.bridge.json"
  RMDir /r "$INSTDIR\browser-extension"

  ; Deletion is retried: a file that is still closing fails the first Delete silently, and an NSIS Delete
  ; that fails leaves the directory in place with no error. Eight passes, then the directory is checked.
  ${For} $0 1 8
    Delete "$INSTDIR\bridge-core.exe"
    Delete "$INSTDIR\InstinctBridgeX.exe"
    Delete "$INSTDIR\InstinctBridgeXDashboard.exe"
    Delete "$INSTDIR\Bridge.Elevated.exe"
    Delete "$INSTDIR\INSTALL.md"
    Delete "$INSTDIR\Uninstall.exe"
    RMDir /r "$INSTDIR\omni"
    ${IfNot} ${FileExists} "$INSTDIR\*.*"
      RMDir "$INSTDIR"
      ${ExitFor}
    ${EndIf}
    Sleep 800
  ${Next}

  Delete "$SMPROGRAMS\Instinct Direct Bridge X\Start bridge.lnk"
  Delete "$SMPROGRAMS\Instinct Direct Bridge X\Dashboard.lnk"
  Delete "$SMPROGRAMS\Instinct Direct Bridge X\Install guide.lnk"
  RMDir "$SMPROGRAMS\Instinct Direct Bridge X"
  Delete "$DESKTOP\Instinct Bridge.lnk"
  Delete "$DESKTOP\Instinct Bridge Dashboard.lnk"

  ; Start with Windows is opt-in and per-user; removing it here means an uninstall cannot leave a
  ; machine that keeps launching a program that is no longer installed.
  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "InstinctDirectBridgeX"
  DeleteRegKey HKCU "${UNINSTALL_KEY}"
  DeleteRegKey HKCU "Software\InstinctDirectBridgeX"

  ; The uninstaller cannot remove the directory it is running from: Windows keeps its own executable open
  ; until the process exits, so the directory outlives every retry inside this section. Run 51112253834
  ; proved the rest is done - the listing was empty, nothing was running, and an rmdir issued one second
  ; after the uninstaller exited succeeded. So the last step goes to a detached command that waits for us
  ; to exit and then removes the directory. Without /s it can only remove an empty directory: if anything
  ; really was left behind, this does nothing and the directory stays for the report to name.
  ${If} ${FileExists} "$INSTDIR"
    ExecShell "open" "$SYSDIR\cmd.exe" '/c ping -n 2 127.0.0.1 >nul & rmdir /q "$INSTDIR"' SW_HIDE
  ${EndIf}

  ; The data directory is deliberately left in place: it holds the audit journal and task history.
  ; The install guide tells the user where it is and that deleting it is manual.
  ; Skipped in silent mode, where a modal box would hang an unattended uninstall.
  IfSilent silent_done
  MessageBox MB_OK "Instinct Direct Bridge X has been removed.$\r$\n$\r$\nYour data directory was kept at:%$\r$\n$LOCALAPPDATA\InstinctBridgeX$\r$\n$\r$\nDelete it by hand if you also want to remove the audit log, the task history and the bridge certificate. If you used internet access, the tunnel client has been stopped; no public address is left running."
  silent_done:
SectionEnd
