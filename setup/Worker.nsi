Unicode true
!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"
!include "x64.nsh"
!include "nsDialogs.nsh"
!include "WinMessages.nsh"
!include "StrFunc.nsh"
${Using:StrFunc} StrStr
!ifndef CEREBRAL_BOOTSTRAP_GUARD_PLUGIN_DIR
  !error "The standalone Worker installer requires one explicit PegasusBootstrap.dll directory."
!endif
!if ! /FileExists "${CEREBRAL_BOOTSTRAP_GUARD_PLUGIN_DIR}\PegasusBootstrap.dll"
  !error "The declared standalone Worker bootstrap guard is missing."
!endif
!addplugindir /x86-unicode "${CEREBRAL_BOOTSTRAP_GUARD_PLUGIN_DIR}"
!searchparse /file "..\Directory.Build.props" "<Version>" CEREBRAL_VERSION "</Version>"

Name "Pegasus Cerebral Worker"
!ifndef PAO_OUT
  !error "The guarded standalone Worker inner installer requires one explicit private output path."
!endif
OutFile "${PAO_OUT}"
RequestExecutionLevel admin
InstallDir "$PROGRAMFILES\Pegasus\Cerebral Worker"
SetCompressor lzma
CRCCheck on
ShowInstDetails show
ShowUninstDetails show
VIProductVersion "${CEREBRAL_VERSION}.0"
VIAddVersionKey "ProductName" "Pegasus Cerebral Worker"
VIAddVersionKey "FileDescription" "Pegasus Cerebral standalone Worker installer"
VIAddVersionKey "FileVersion" "${CEREBRAL_VERSION}"
VIAddVersionKey "LegalCopyright" "Pegasus"

!define MUI_ICON "..\assets\branding\cerebral-setup.ico"
!define MUI_UNICON "..\assets\branding\cerebral-setup.ico"
!define MUI_WELCOMEFINISHPAGE_BITMAP "..\assets\branding\cerebral\cerebral-installer-sidebar.bmp"
!define MUI_WELCOMEFINISHPAGE_BITMAP_STRETCH FitControl
!define MUI_ABORTWARNING
!define MUI_WELCOMEPAGE_TITLE "Install Pegasus Cerebral Worker ${CEREBRAL_VERSION}"
!define MUI_WELCOMEPAGE_TEXT "This installs only the background Worker used by another Pegasus Cerebral computer.$\r$\n$\r$\nSetup selects the native Windows payload for this computer. The Cerebral desktop remains an x64 application and is not included."
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
Page custom WorkerProvisioningPageCreate WorkerProvisioningPageLeave
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_NOAUTOCLOSE
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

Var WorkerRid
Var WorkerSource
Var KitSourceRoot
Var NativePowerShell
Var StateDir
Var UserDataDir
Var ExistingWorkerDir
Var ExistingWorkerMode
Var RemoteSelected
Var AutoPort
Var WorkerName
Var WorkerPort
Var AdvertisedHost
Var InvitationPath
Var SetupSummary
Var RemoteRadio
Var LocalRadio
Var StateInput
Var WorkerNameInput
Var WorkerPortInput
Var AutoPortCheckbox
Var AdvertisedHostInput
Var InvitationPathInput
Var InvitationDestinationLabel
Var InvitationPreviewInput
Var InvitationPreviewPath
Var InvitationPreviewReady
Var InvitationPreviewDirty
Var InvitationPreviousPreviewPath
Var InvitationWasDirty
Var RemoteFieldLabel

Function AdmitBootstrapSource
  StrCpy $KitSourceRoot ""
  ClearErrors
  PegasusBootstrap::Admit
  IfErrors bootstrap_source_refused
  Pop $KitSourceRoot
  IfErrors bootstrap_source_refused
  StrCmp $KitSourceRoot "" bootstrap_source_refused bootstrap_source_admitted
  bootstrap_source_refused:
    MessageBox MB_ICONSTOP "The signed standalone Worker source could not be admitted." /SD IDOK
    SetErrorLevel 1603
    Quit
  bootstrap_source_admitted:
FunctionEnd

Function ResolveWorkerSource
  ${If} ${IsNativeARM64}
    StrCpy $WorkerRid "win-arm64"
    ${If} $ExistingWorkerDir == ""
      StrCpy $INSTDIR "$PROGRAMFILES64\Pegasus\Cerebral Worker"
    ${EndIf}
    StrCpy $NativePowerShell "$WINDIR\Sysnative\WindowsPowerShell\v1.0\powershell.exe"
  ${ElseIf} ${IsNativeAMD64}
    StrCpy $WorkerRid "win-x64"
    ${If} $ExistingWorkerDir == ""
      StrCpy $INSTDIR "$PROGRAMFILES64\Pegasus\Cerebral Worker"
    ${EndIf}
    StrCpy $NativePowerShell "$WINDIR\Sysnative\WindowsPowerShell\v1.0\powershell.exe"
  ${ElseIf} ${IsNativeIA32}
    MessageBox MB_ICONSTOP "The standalone Worker requires Windows x64 or Windows ARM64. Windows x86 is unsupported." /SD IDOK
    SetErrorLevel 1603
    Abort
  ${Else}
    MessageBox MB_ICONSTOP "This Worker installer supports Windows x64 and Windows ARM64." /SD IDOK
    SetErrorLevel 1603
    Abort
  ${EndIf}
  StrCpy $WorkerSource "$KitSourceRoot\Workers\$WorkerRid"
  IfFileExists "$WorkerSource\Cerebral.Worker.exe" +3 0
    MessageBox MB_ICONSTOP "The admitted $WorkerRid Worker payload is missing from this kit." /SD IDOK
    Abort
  IfFileExists "$KitSourceRoot\Support\Install-CerebralWorker.ps1" +3 0
    MessageBox MB_ICONSTOP "The standalone Worker installation helper is missing from this kit." /SD IDOK
    Abort
  IfFileExists "$KitSourceRoot\Support\Register-CerebralOwnerPipe.ps1" +3 0
    MessageBox MB_ICONSTOP "The protected owner-pipe helper is missing from this kit." /SD IDOK
    Abort
FunctionEnd

Function PublishWorkerFiles
  # nsExec /TIMEOUT kills an output-idle child; mutating helpers must exit naturally.
  nsExec::ExecToLog '"$NativePowerShell" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "$KitSourceRoot\Support\Install-CerebralWorker.ps1" -SourceRoot "$WorkerSource" -DestinationRoot "$INSTDIR" -ReceiptPath "$StateDir\worker-installation.json"'
  Pop $0
FunctionEnd

Function .onInit
  Call AdmitBootstrapSource
  Call ResolveWorkerSource
  # The protected launcher deliberately omits caller environment variables.
  System::Call 'kernel32::GetComputerNameW(w .r1, *i 64) i.r0'
  ${If} $0 == 0
    SetErrorLevel 1603
    Quit
  ${EndIf}
  StrCpy $WorkerName "$1"
  ${GetParameters} $0
  ClearErrors
  ${GetOptions} $0 "/VERIFY" $1
  ${IfNot} ${Errors}
    # Exercise the real file transaction under the launcher's protected
    # disposable stage. Never use an installed or caller-selected destination.
    StrCpy $INSTDIR "$EXEDIR\worker-check"
    StrCpy $StateDir "$EXEDIR"
    IfFileExists "$INSTDIR\*" worker_check_failed
    Call PublishWorkerFiles
    StrCmp $0 "0" 0 worker_check_failed
    IfFileExists "$INSTDIR\Cerebral.Worker.exe" 0 worker_check_failed
    IfFileExists "$StateDir\worker-installation.json" 0 worker_check_failed
    SetErrorLevel 774
    Quit
    worker_check_failed:
    SetErrorLevel 1603
    Quit
  ${EndIf}
  SetShellVarContext all
  # With the all-users shell context, $APPDATA resolves to ProgramData.
  StrCpy $StateDir "$APPDATA\Pegasus\Cerebral Worker"
  StrCpy $UserDataDir "$APPDATA\Pegasus\Cerebral\Users"
  StrCpy $AdvertisedHost "$WorkerName"
  StrCpy $WorkerPort "2667"
  StrCpy $RemoteSelected 1
  StrCpy $AutoPort 1
  # A fresh remote invitation contains a bearer credential. Never default its
  # output to the immutable public kit or the private bootstrap stage.
  StrCpy $InvitationPath ""
  # NSIS is 32-bit even on x64. Read the desktop's native registration.
  SetRegView 64
  ReadRegStr $0 HKLM "Software\Pegasus\Cerebral" "InstallDir"
  ${If} $0 != ""
    MessageBox MB_ICONSTOP "The full Pegasus Cerebral x64 product already owns this computer's Worker. Use Cerebral Setup to update it." /SD IDOK
    SetErrorLevel 1638
    Quit
  ${EndIf}
  ReadRegStr $ExistingWorkerDir HKLM "Software\Pegasus\CerebralWorker" "InstallDir"
  SetRegView 32
  ReadRegStr $0 HKLM "Software\Pegasus\CerebralWorker" "InstallDir"
  ${If} $0 != ""
    ${If} $ExistingWorkerDir != ""
      MessageBox MB_ICONSTOP "Two standalone Worker registrations were found. Repair the registration before updating." /SD IDOK
      SetErrorLevel 1638
      Quit
    ${EndIf}
    # Preserve the original registration view during a legacy update.
    StrCpy $ExistingWorkerDir "$0"
  ${Else}
    SetRegView 64
  ${EndIf}
  ${If} $ExistingWorkerDir != ""
    StrCpy $INSTDIR $ExistingWorkerDir
    ReadRegStr $0 HKLM "Software\Pegasus\CerebralWorker" "DataDir"
    ${If} $0 != ""
      StrCpy $StateDir $0
    ${EndIf}
    ReadRegStr $ExistingWorkerMode HKLM "Software\Pegasus\CerebralWorker" "Mode"
    ${If} $ExistingWorkerMode == ""
      StrCpy $ExistingWorkerMode "LocalOwner"
    ${EndIf}
    ${If} $ExistingWorkerMode == "RemoteManaged"
      StrCpy $RemoteSelected 1
      ReadRegStr $0 HKLM "Software\Pegasus\CerebralWorker" "WorkerName"
      ${If} $0 != ""
        StrCpy $WorkerName $0
      ${EndIf}
      ReadRegStr $0 HKLM "Software\Pegasus\CerebralWorker" "StartingPort"
      ${If} $0 != ""
        StrCpy $WorkerPort $0
      ${EndIf}
      ReadRegStr $0 HKLM "Software\Pegasus\CerebralWorker" "AdvertisedHost"
      ${If} $0 != ""
        StrCpy $AdvertisedHost $0
      ${EndIf}
      ReadRegStr $0 HKLM "Software\Pegasus\CerebralWorker" "InvitationPath"
      ${If} $0 != ""
        StrCpy $InvitationPath $0
      ${EndIf}
      ClearErrors
      ReadRegDWORD $0 HKLM "Software\Pegasus\CerebralWorker" "AutoPort"
      ${IfNot} ${Errors}
        StrCpy $AutoPort $0
      ${EndIf}
    ${Else}
      StrCpy $RemoteSelected 0
    ${EndIf}
  ${EndIf}
FunctionEnd

Function InspectInvitationOutput
  StrCpy $InvitationPreviewReady 0
  StrCpy $InvitationPreviewPath ""
  ${If} $RemoteSelected != 1
    Return
  ${EndIf}
  ${If} $StateDir == ""
    Return
  ${EndIf}
  ${If} $WorkerName == ""
    Return
  ${EndIf}
  # These values become quoted argv; never let a quote split one selected path
  # into another management option. The Worker checks the full path policy.
  ${StrStr} $0 $StateDir '$\"'
  ${If} $0 != ""
    Return
  ${EndIf}
  ${StrStr} $0 $WorkerName '$\"'
  ${If} $0 != ""
    Return
  ${EndIf}
  ${StrStr} $0 $InvitationPath '$\"'
  ${If} $0 != ""
    Return
  ${EndIf}
  StrCpy $0 $StateDir 1 -1
  ${If} $0 == "\"
    Return
  ${EndIf}
  StrCpy $0 $WorkerName 1 -1
  ${If} $0 == "\"
    Return
  ${EndIf}
  ${If} $InvitationPath != ""
    StrCpy $0 $InvitationPath 1 -1
    ${If} $0 == "\"
      Return
    ${EndIf}
  ${EndIf}
  ClearErrors
  ${If} $InvitationPath == ""
    nsExec::ExecToStack /TIMEOUT=30000 '"$WorkerSource\Cerebral.Worker.exe" manage inspect-invitation-output --data "$StateDir" --name "$WorkerName" --format nsis-path'
  ${Else}
    nsExec::ExecToStack /TIMEOUT=30000 '"$WorkerSource\Cerebral.Worker.exe" manage inspect-invitation-output --data "$StateDir" --name "$WorkerName" --output "$InvitationPath" --format nsis-path'
  ${EndIf}
  IfErrors invitation_preview_done
  Pop $0
  IfErrors invitation_preview_done
  Pop $InvitationPreviewPath
  IfErrors invitation_preview_done
  ${If} $0 == 0
    # nsExec may retain Console.WriteLine's terminator. The path used as the
    # later equality pin must be the exact path, without CR or LF suffix.
    StrCpy $1 $InvitationPreviewPath 1 -1
    ${If} $1 == "$\n"
      StrLen $1 $InvitationPreviewPath
      IntOp $1 $1 - 1
      StrCpy $InvitationPreviewPath $InvitationPreviewPath $1
    ${EndIf}
    StrCpy $1 $InvitationPreviewPath 1 -1
    ${If} $1 == "$\r"
      StrLen $1 $InvitationPreviewPath
      IntOp $1 $1 - 1
      StrCpy $InvitationPreviewPath $InvitationPreviewPath $1
    ${EndIf}
    ${StrStr} $1 $InvitationPreviewPath '$\r'
    ${If} $1 != ""
      Return
    ${EndIf}
    ${StrStr} $1 $InvitationPreviewPath '$\n'
    ${If} $1 != ""
      Return
    ${EndIf}
    ${If} $InvitationPreviewPath != ""
      StrCpy $InvitationPreviewReady 1
    ${EndIf}
  ${EndIf}
  invitation_preview_done:
FunctionEnd

Function InvitationPreviewChanged
  StrCpy $InvitationPreviewDirty 1
  ${NSD_SetText} $InvitationPreviewInput "Review destination with Next"
FunctionEnd

Function RefreshInvitationPreview
  Call InspectInvitationOutput
  ${If} $RemoteSelected != 1
    ${NSD_SetText} $InvitationDestinationLabel "Invitation destination (remote mode)"
    ${NSD_SetText} $InvitationPreviewInput "No invitation for local owner mode"
  ${ElseIf} $InvitationPreviewReady == 1
    ${If} $InvitationPath == ""
      ${NSD_SetText} $InvitationDestinationLabel "Automatic invitation destination"
    ${Else}
      ${NSD_SetText} $InvitationDestinationLabel "Selected invitation destination"
    ${EndIf}
    ${NSD_SetText} $InvitationPreviewInput "$InvitationPreviewPath"
  ${Else}
    ${NSD_SetText} $InvitationDestinationLabel "Invitation destination unavailable"
    ${NSD_SetText} $InvitationPreviewInput "Private destination unavailable; choose another location"
  ${EndIf}
  StrCpy $InvitationPreviewDirty 0
FunctionEnd

Function WorkerProvisioningPageCreate
  !insertmacro MUI_HEADER_TEXT "Worker role and provisioning" "Choose how this Worker is reached and where its durable state is stored."
  nsDialogs::Create 1018
  Pop $0
  ${If} $0 == error
    Abort
  ${EndIf}
  ${NSD_CreateLabel} 0 0 100% 22u "A remote Worker is claimed once by Pegasus Cerebral Configuration. After assignment, setup preserves the controller and Configuration owns every mutable Worker setting."
  Pop $SetupSummary
  ${NSD_CreateRadioButton} 0 24u 100% 12u "Remote managed Worker — LAN service with one-time .CerebralWorker invitation"
  Pop $RemoteRadio
  ${NSD_OnClick} $RemoteRadio WorkerProvisioningRefresh
  ${NSD_CreateRadioButton} 0 39u 100% 12u "Local owner Worker — protected same-machine pipe with no network listener"
  Pop $LocalRadio
  ${NSD_OnClick} $LocalRadio WorkerProvisioningRefresh
  ${If} $RemoteSelected == 1
    ${NSD_SetState} $RemoteRadio ${BST_CHECKED}
  ${Else}
    ${NSD_SetState} $LocalRadio ${BST_CHECKED}
  ${EndIf}
  ${NSD_CreateLabel} 0 56u 25% 12u "Durable Worker data:"
  Pop $0
  ${NSD_CreateDirRequest} 26% 53u 74% 14u "$StateDir"
  Pop $StateInput
  ${NSD_OnChange} $StateInput InvitationPreviewChanged
  ${NSD_CreateLabel} 0 76u 25% 12u "Worker name:"
  Pop $RemoteFieldLabel
  ${NSD_CreateText} 26% 73u 74% 14u "$WorkerName"
  Pop $WorkerNameInput
  ${NSD_OnChange} $WorkerNameInput InvitationPreviewChanged
  ${NSD_CreateLabel} 0 96u 25% 12u "Starting port:"
  Pop $0
  ${NSD_CreateNumber} 26% 93u 20% 14u "$WorkerPort"
  Pop $WorkerPortInput
  ${NSD_CreateCheckbox} 49% 94u 51% 12u "Use next available port"
  Pop $AutoPortCheckbox
  ${NSD_SetState} $AutoPortCheckbox $AutoPort
  ${NSD_CreateLabel} 0 116u 25% 12u "LAN name or IPv4:"
  Pop $0
  ${NSD_CreateText} 26% 113u 74% 14u "$AdvertisedHost"
  Pop $AdvertisedHostInput
  ${NSD_CreateLabel} 0 136u 25% 12u "Custom output:"
  Pop $0
  ${NSD_CreateText} 26% 133u 74% 14u "$InvitationPath"
  Pop $InvitationPathInput
  ${NSD_OnChange} $InvitationPathInput InvitationPreviewChanged
  ${NSD_CreateLabel} 0 149u 100% 12u "Automatic invitation destination"
  Pop $InvitationDestinationLabel
  ${NSD_CreateText} 0 163u 100% 14u ""
  Pop $InvitationPreviewInput
  SendMessage $InvitationPreviewInput ${EM_SETREADONLY} 1 0
  ${NSD_CreateLabel} 0 179u 100% 14u "The invitation contains a short-lived credential. Import it in Configuration after setup."
  Pop $0
  ${If} $ExistingWorkerDir != ""
    EnableWindow $RemoteRadio 0
    EnableWindow $LocalRadio 0
    EnableWindow $StateInput 0
    ${NSD_SetText} $SetupSummary "Upgrade detected. The installed Worker role, durable data location, controller assignment and management credential are preserved. Use Pegasus Cerebral Configuration for later Worker changes."
  ${EndIf}
  Call WorkerProvisioningRefresh
  Call RefreshInvitationPreview
  ${If} $ExistingWorkerDir != ""
    ${If} $RemoteSelected == 1
      ${If} $InvitationPreviewReady != 1
        EnableWindow $InvitationPathInput 1
        ${NSD_SetText} $SetupSummary "The registered invitation output is unavailable or unsafe. Choose a private custom location; existing Worker data and controller remain unchanged."
      ${EndIf}
    ${EndIf}
  ${EndIf}
  nsDialogs::Show
FunctionEnd

Function WorkerProvisioningRefresh
  ${NSD_GetState} $RemoteRadio $RemoteSelected
  ${If} $RemoteSelected == ${BST_CHECKED}
    StrCpy $RemoteSelected 1
    EnableWindow $WorkerNameInput 1
    EnableWindow $WorkerPortInput 1
    EnableWindow $AutoPortCheckbox 1
    EnableWindow $AdvertisedHostInput 1
    EnableWindow $InvitationPathInput 1
  ${Else}
    StrCpy $RemoteSelected 0
    EnableWindow $WorkerNameInput 0
    EnableWindow $WorkerPortInput 0
    EnableWindow $AutoPortCheckbox 0
    EnableWindow $AdvertisedHostInput 0
    EnableWindow $InvitationPathInput 0
  ${EndIf}
  ${If} $ExistingWorkerDir != ""
    EnableWindow $WorkerNameInput 0
    EnableWindow $WorkerPortInput 0
    EnableWindow $AutoPortCheckbox 0
    EnableWindow $AdvertisedHostInput 0
    EnableWindow $InvitationPathInput 0
  ${EndIf}
  Call InvitationPreviewChanged
FunctionEnd

Function WorkerProvisioningPageLeave
  ${NSD_GetText} $StateInput $StateDir
  ${If} $StateDir == ""
    MessageBox MB_ICONEXCLAMATION "Choose a product-specific durable Worker data folder."
    Abort
  ${EndIf}
  ${GetRoot} "$StateDir" $0
  ${If} $StateDir == $0
    MessageBox MB_ICONEXCLAMATION "Choose a Worker data folder, not a drive root."
    Abort
  ${EndIf}
  ${If} $RemoteSelected == 1
    ${NSD_GetText} $WorkerNameInput $WorkerName
    ${NSD_GetText} $WorkerPortInput $WorkerPort
    ${NSD_GetState} $AutoPortCheckbox $AutoPort
    ${NSD_GetText} $AdvertisedHostInput $AdvertisedHost
    ${NSD_GetText} $InvitationPathInput $InvitationPath
    ${If} $WorkerName == ""
      MessageBox MB_ICONEXCLAMATION "Enter a name for this Worker."
      Abort
    ${EndIf}
    ${StrStr} $0 $WorkerName '$\"'
    ${If} $0 != ""
      MessageBox MB_ICONEXCLAMATION "Worker names cannot contain quotation marks."
      Abort
    ${EndIf}
    IntCmp $WorkerPort 1 port_too_low port_minimum_ok port_minimum_ok
    port_too_low:
      MessageBox MB_ICONEXCLAMATION "The starting port must be between 1 and 65535."
      Abort
    port_minimum_ok:
    IntCmp $WorkerPort 65535 port_valid port_valid port_too_high
    port_too_high:
      MessageBox MB_ICONEXCLAMATION "The starting port must be between 1 and 65535."
      Abort
    port_valid:
    ${If} $AdvertisedHost == ""
      MessageBox MB_ICONEXCLAMATION "Enter this computer's LAN DNS name or IPv4 address."
      Abort
    ${EndIf}
    ${If} $InvitationPath != ""
      ${GetFileExt} "$InvitationPath" $0
      ${If} $0 != "CerebralWorker"
        StrCpy $InvitationPath "$InvitationPath.CerebralWorker"
        ${NSD_SetText} $InvitationPathInput "$InvitationPath"
      ${EndIf}
    ${EndIf}
    StrCpy $InvitationPreviousPreviewPath $InvitationPreviewPath
    StrCpy $InvitationWasDirty $InvitationPreviewDirty
    Call RefreshInvitationPreview
    ${If} $InvitationPreviewReady != 1
      MessageBox MB_ICONEXCLAMATION "The Worker could not qualify a private invitation destination. Choose a safe custom location or data folder, then review the destination."
      Abort
    ${EndIf}
    ${If} $InvitationWasDirty == 1
      MessageBox MB_ICONINFORMATION "The invitation destination was updated. Review it, then select Next again."
      Abort
    ${EndIf}
    ${If} $InvitationPreviousPreviewPath != $InvitationPreviewPath
      MessageBox MB_ICONINFORMATION "The invitation destination changed. Review it, then select Next again."
      Abort
    ${EndIf}
  ${EndIf}
FunctionEnd

Section "Worker" SecWorker
  SectionIn RO
  SetShellVarContext all
  ${If} $RemoteSelected == 1
    ${StrStr} $0 $AdvertisedHost '$\"'
    ${If} $0 != ""
      Abort "The Worker LAN name cannot contain quotation marks. No Worker files were changed."
    ${EndIf}
    StrCpy $0 $AdvertisedHost 1 -1
    ${If} $0 == "\"
      Abort "The Worker LAN name cannot end with a path separator. No Worker files were changed."
    ${EndIf}
    StrCpy $InvitationPreviousPreviewPath $InvitationPreviewPath
    Call InspectInvitationOutput
    ${If} $InvitationPreviewReady != 1
      Abort "The one-time Worker invitation output could not be admitted. No Worker files were changed."
    ${EndIf}
    IfSilent invitation_source_checked
    ${If} $InvitationPreviousPreviewPath != $InvitationPreviewPath
      Abort "The invitation destination changed after review. Restart setup and review the selected location."
    ${EndIf}
    invitation_source_checked:
  ${EndIf}
  ${If} $INSTDIR == ""
    Abort "Select a Worker installation directory."
  ${EndIf}
  ${GetRoot} "$INSTDIR" $0
  ${If} $INSTDIR == $0
    Abort "Select a product installation directory, not a drive root."
  ${EndIf}

  IfFileExists "$INSTDIR\Cerebral.Worker.exe" 0 worker_stopped
    nsExec::ExecToLog '"$INSTDIR\Cerebral.Worker.exe" manage stop'
    Pop $0
    ${If} $0 != 0
      Abort "The existing Worker could not stop. No files were replaced."
    ${EndIf}
  worker_stopped:

  CreateDirectory "$StateDir"
  Call PublishWorkerFiles
  ${If} $0 != 0
    Abort "Worker file replacement failed. The prior generation was restored when possible."
  ${EndIf}

  ${If} $RemoteSelected == 1
    ${If} $AutoPort == ${BST_CHECKED}
      nsExec::ExecToLog '"$INSTDIR\Cerebral.Worker.exe" manage provision-standalone --data "$StateDir" --name "$WorkerName" --listen-url "http://0.0.0.0:$WorkerPort" --auto-port'
    ${Else}
      nsExec::ExecToLog '"$INSTDIR\Cerebral.Worker.exe" manage provision-standalone --data "$StateDir" --name "$WorkerName" --listen-url "http://0.0.0.0:$WorkerPort"'
    ${EndIf}
    Pop $0
    ${If} $0 != 0
      Abort "Remote Worker provisioning failed before service registration. The service remains stopped; review setup details and retry."
    ${EndIf}
    nsExec::ExecToLog '"$INSTDIR\Cerebral.Worker.exe" manage register-http-service --data "$StateDir"'
    Pop $0
    ${If} $0 != 0
      Abort "Remote Worker service registration failed. The service remains stopped; review setup details and retry."
    ${EndIf}
  ${Else}
    CreateDirectory "$UserDataDir"
    # Keep the registration helper alive until its original child finishes.
    nsExec::ExecToLog '"$NativePowerShell" -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File "$KitSourceRoot\Support\Register-CerebralOwnerPipe.ps1" -WorkerPath "$INSTDIR\Cerebral.Worker.exe" -DataDirectory "$StateDir" -UserDataRoot "$UserDataDir" -ReceiptPath "$StateDir\worker-owner-pipe.json"'
    Pop $0
    ${If} $0 != 0
      Abort "Protected Worker registration failed. The service remains stopped; review setup details and retry."
    ${EndIf}
    nsExec::ExecToLog '"$INSTDIR\Cerebral.Worker.exe" manage remove-firewall'
    Pop $0
    ${If} $0 != 0
      Abort "The local owner-pipe Worker was registered, but a prior remote Worker firewall rule could not be removed."
    ${EndIf}
  ${EndIf}
  nsExec::ExecToLog '"$INSTDIR\Cerebral.Worker.exe" manage start'
  Pop $0
  ${If} $0 != 0
    Abort "The Worker service did not start. Review setup details and retry."
  ${EndIf}
  nsExec::ExecToLog '"$INSTDIR\Cerebral.Worker.exe" manage verify --data "$StateDir" --expected-version "${CEREBRAL_VERSION}"'
  Pop $0
  ${If} $0 != 0
    nsExec::ExecToLog '"$INSTDIR\Cerebral.Worker.exe" manage stop'
    Pop $1
    Abort "The Worker started but its protected local health/version check failed."
  ${EndIf}
  ${If} $RemoteSelected == 1
    nsExec::ExecToLog '"$INSTDIR\Cerebral.Worker.exe" manage configure-firewall --data "$StateDir"'
    Pop $0
    ${If} $0 != 0
      nsExec::ExecToLog '"$INSTDIR\Cerebral.Worker.exe" manage stop'
      Pop $1
      ${If} $1 == 0
        Abort "The Worker is healthy, but setup could not create its private-network firewall rule. Worker stop was confirmed; setup may be partially applied."
      ${EndIf}
      Abort "The Worker is healthy, but setup could not create its private-network firewall rule. Worker stop was not confirmed; setup is partial or uncertain."
    ${EndIf}
    ${If} $InvitationPath == ""
      nsExec::ExecToLog '"$INSTDIR\Cerebral.Worker.exe" manage finalize-standalone --data "$StateDir" --advertised-host "$AdvertisedHost" --expected-output "$InvitationPreviewPath"'
    ${Else}
      nsExec::ExecToLog '"$INSTDIR\Cerebral.Worker.exe" manage finalize-standalone --data "$StateDir" --advertised-host "$AdvertisedHost" --output "$InvitationPath" --expected-output "$InvitationPreviewPath"'
    ${EndIf}
    Pop $0
    ${If} $0 != 0
      nsExec::ExecToLog '"$INSTDIR\Cerebral.Worker.exe" manage remove-firewall'
      Pop $1
      nsExec::ExecToLog '"$INSTDIR\Cerebral.Worker.exe" manage stop'
      Pop $2
      ${If} $1 == 0
        ${If} $2 == 0
          Abort "The one-time invitation could not be finalized. The firewall rule was removed and the Worker stopped; setup may be partially applied."
        ${EndIf}
      ${EndIf}
      Abort "The one-time invitation could not be finalized. Firewall removal or Worker stop was not confirmed; setup is partial or uncertain."
    ${EndIf}
  ${EndIf}

  WriteUninstaller "$INSTDIR\Uninstall.exe"
  WriteINIStr "$INSTDIR\worker-installation.ini" "Worker" "Product" "PegasusCerebralWorker"
  WriteINIStr "$INSTDIR\worker-installation.ini" "Worker" "Version" "${CEREBRAL_VERSION}"
  WriteINIStr "$INSTDIR\worker-installation.ini" "Worker" "Runtime" "$WorkerRid"
  WriteRegStr HKLM "Software\Pegasus\CerebralWorker" "InstallDir" "$INSTDIR"
  WriteRegStr HKLM "Software\Pegasus\CerebralWorker" "DataDir" "$StateDir"
  WriteRegStr HKLM "Software\Pegasus\CerebralWorker" "Version" "${CEREBRAL_VERSION}"
  WriteRegStr HKLM "Software\Pegasus\CerebralWorker" "Runtime" "$WorkerRid"
  ${If} $RemoteSelected == 1
    WriteRegStr HKLM "Software\Pegasus\CerebralWorker" "Mode" "RemoteManaged"
    WriteRegStr HKLM "Software\Pegasus\CerebralWorker" "WorkerName" "$WorkerName"
    WriteRegStr HKLM "Software\Pegasus\CerebralWorker" "StartingPort" "$WorkerPort"
    WriteRegDWORD HKLM "Software\Pegasus\CerebralWorker" "AutoPort" $AutoPort
    WriteRegStr HKLM "Software\Pegasus\CerebralWorker" "AdvertisedHost" "$AdvertisedHost"
    WriteRegStr HKLM "Software\Pegasus\CerebralWorker" "InvitationPath" "$InvitationPreviewPath"
  ${Else}
    WriteRegStr HKLM "Software\Pegasus\CerebralWorker" "Mode" "LocalOwner"
  ${EndIf}
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\PegasusCerebralWorker" "DisplayName" "Pegasus Cerebral Worker"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\PegasusCerebralWorker" "DisplayVersion" "${CEREBRAL_VERSION}"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\PegasusCerebralWorker" "Publisher" "Pegasus"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\PegasusCerebralWorker" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegDWORD HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\PegasusCerebralWorker" "NoModify" 1
  WriteRegDWORD HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\PegasusCerebralWorker" "NoRepair" 1
SectionEnd

Section "Uninstall"
  SetShellVarContext all
  SetRegView 64
  ReadRegStr $0 HKLM "Software\Pegasus\CerebralWorker" "InstallDir"
  ${If} $0 == ""
    SetRegView 32
    ReadRegStr $0 HKLM "Software\Pegasus\CerebralWorker" "InstallDir"
  ${EndIf}
  ${If} $0 != "$INSTDIR"
    Abort "The registered standalone Worker directory does not match this uninstaller."
  ${EndIf}
  IfFileExists "$INSTDIR\Cerebral.Worker.exe" 0 remove_files
  nsExec::ExecToLog '"$INSTDIR\Cerebral.Worker.exe" manage stop'
  Pop $0
  nsExec::ExecToLog '"$INSTDIR\Cerebral.Worker.exe" manage remove-firewall'
  Pop $0
  ${If} $0 != 0
    Abort "The Worker firewall rule could not be removed. Uninstall stopped before deleting its owner executable."
  ${EndIf}
  nsExec::ExecToLog '"$INSTDIR\Cerebral.Worker.exe" manage remove-service'
  Pop $0
  remove_files:
  DeleteRegKey HKLM "Software\Pegasus\CerebralWorker"
  DeleteRegKey HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\PegasusCerebralWorker"
  RMDir /r "$INSTDIR"
  # Service data and models are deliberately preserved for repair or a later Worker generation.
SectionEnd
