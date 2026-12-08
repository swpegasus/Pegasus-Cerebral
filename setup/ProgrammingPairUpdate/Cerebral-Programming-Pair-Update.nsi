Unicode True
; SECURITY_ATTRIBUTES below is the x86 ABI (12 bytes); pin the stub explicitly.
Target x86-unicode
!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "x64.nsh"
!ifndef PAO_OUT
!define PAO_OUT "Cerebral-Programming-Pair-Update.exe"
!endif
OutFile "${PAO_OUT}"
Name "Pegasus Cerebral - reviewed Programming pair update"
Caption "Pegasus Cerebral Programming pair update"
RequestExecutionLevel admin
ManifestDPIAware True
SetCompressor zlib
SetDatablockOptimize on
ShowInstDetails show
AutoCloseWindow false
Icon "..\..\assets\branding\cerebral-integrator.ico"
VIProductVersion "0.2.22.2"
VIAddVersionKey "ProductName" "Pegasus Cerebral Programming Pair Update"
VIAddVersionKey "FileDescription" "Review-held Programming plugin pair updater"
VIAddVersionKey "FileVersion" "ProgrammingPair-20261109"
VIAddVersionKey "LegalCopyright" "Pegasus"
!define MUI_ABORTWARNING
Var StageRoot
Var PackageRoot
Var RecoveryRoot
Var ControllerExit
Var DirectorySecurity
Var PublicStateHandle
Var PublicState
Var FinishTitle
Var FinishText
Var FinishOutcome
Var PublicResultPath
Var RecoveryLocation
!define MUI_WELCOMEPAGE_TITLE "Install the reviewed Cerebral Programming pair"
!define MUI_WELCOMEPAGE_TEXT "This update replaces only the Programming Service and Desktop plugin folders in C:\Program Files\Pegasus\Cerebral.$\r$\n$\r$\nClose Cerebral Main and Configuration normally before continuing. The updater checks protected custody, the current owner Hold and full recovery preimages before publication.$\r$\n$\r$\nA held or uncertain result requires review. This plugin update needs its own explicit approval; the R2 Core approval does not apply."
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_TITLE "$FinishTitle"
!define MUI_FINISHPAGE_TEXT "$FinishText"
!define MUI_FINISHPAGE_TEXT_LARGE
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_LANGUAGE "English"
Function .onInit
  StrCpy $ControllerExit "not launched"
  StrCpy $PublicState ""
  StrCpy $PublicResultPath "not created"
  StrCpy $RecoveryLocation "not created"
  StrCpy $FinishTitle "Programming pair outcome unverified"
  StrCpy $FinishText "No validated controller result is available. Preserve any stage and recovery before review."
  System::Call 'kernel32::SetDllDirectoryW(w "") i .r0'
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "This reviewed Programming pair update is for Windows x64 only."
    SetErrorLevel 20
    Quit
  ${EndIf}
  ${If} ${Silent}
    MessageBox MB_ICONSTOP "Launch this updater interactively. Silent updates are not supported."
    SetErrorLevel 20
    Quit
  ${EndIf}
  SetRegView 64
  StrCmp $PROGRAMFILES64 "C:\Program Files" +4
    MessageBox MB_ICONSTOP "The reviewed installed root is C:\Program Files\Pegasus\Cerebral. This machine has a different Program Files root."
    SetErrorLevel 20
    Quit
  IfFileExists "C:\Program Files\PowerShell\7\pwsh.exe" +4
    MessageBox MB_ICONSTOP "PowerShell 7 is required. No service or installed files have been changed."
    SetErrorLevel 20
    Quit
FunctionEnd

; Supply security to CreateDirectory itself; no executable is extracted into a
; user-writable directory. Existing directories are never reused or re-ACL'd.
Function CreateProtectedDirectory
  Exch $0
  Push $1
  Push $2
  Push $3
  Push $4
  System::Call 'advapi32::ConvertStringSecurityDescriptorToSecurityDescriptorW(w "$DirectorySecurity", i 1, *p .r1, *i .r2) i .r3'
  StrCmp $3 0 protected_directory_fail
  System::Call '*(i 12, p r1, i 0) p .r2'
  StrCmp $2 0 protected_directory_free_sd
  System::Call 'kernel32::CreateDirectoryW(w r0, p r2) i .r3'
  System::Free $2
  System::Call 'kernel32::LocalFree(p r1) p .r4'
  StrCmp $3 0 protected_directory_fail
  Pop $4
  Pop $3
  Pop $2
  Pop $1
  Pop $0
  Return
protected_directory_free_sd:
  System::Call 'kernel32::LocalFree(p r1) p .r4'
protected_directory_fail:
  DetailPrint "Protected directory creation failed or target already exists. No service operation was requested."
  MessageBox MB_ICONSTOP "Protected staging could not be created safely. The installed service was not changed. Do not reuse or edit this updater's stage."
  SetErrorLevel 20
  Quit
FunctionEnd


; A protected parent does not force a new leaf's owner. Query the elevated
; token's default owner BEFORE extraction; an implicit user-owner WRITE_DAC
; grant must not permit replacement of the controller before its own check.
; This queries TokenOwner only and never adjusts token privileges or ownership.
Function RequireAdministratorFileOwner
  Push $0
  Push $1
  Push $2
  Push $3
  Push $4
  Push $5
  Push $6
  Push $7
  Push $8
  Push $9
  StrCpy $1 0
  StrCpy $3 0
  StrCpy $6 0
  StrCpy $9 0
  System::Call 'kernel32::GetCurrentProcess() p .r0'
  System::Call 'advapi32::OpenProcessToken(p r0, i 8, *p .r1) i .r8'
  StrCmp $8 0 token_owner_cleanup
  System::Call 'advapi32::GetTokenInformation(p r1, i 4, p 0, i 0, *i .r2) i .r8'
  IntCmp $2 4 +1 token_owner_cleanup +1
  IntCmp $2 4096 +1 +1 token_owner_cleanup
  System::Alloc $2
  Pop $3
  StrCmp $3 0 token_owner_cleanup
  System::Call 'advapi32::GetTokenInformation(p r1, i 4, p r3, i r2, *i .r5) i .r8'
  StrCmp $8 0 token_owner_cleanup
  System::Call '*$3(p .r4)'
  System::Call 'advapi32::ConvertStringSidToSidW(w "S-1-5-32-544", *p .r6) i .r8'
  StrCmp $8 0 token_owner_cleanup
  System::Call 'advapi32::EqualSid(p r4, p r6) i .r9'
token_owner_cleanup:
  StrCmp $6 0 +2
    System::Call 'kernel32::LocalFree(p r6) p .r7'
  StrCmp $3 0 +2
    System::Free $3
  StrCmp $1 0 +2
    System::Call 'kernel32::CloseHandle(p r1) i .r8'
  StrCmp $9 1 token_owner_pass
  MessageBox MB_ICONSTOP "The updater could not prove protected default file ownership. No payload was extracted and the installed service was not changed."
  SetErrorLevel 20
  Quit
token_owner_pass:
  Pop $9
  Pop $8
  Pop $7
  Pop $6
  Pop $5
  Pop $4
  Pop $3
  Pop $2
  Pop $1
  Pop $0
FunctionEnd

; The controller writes one closed, one-line public state after its sanitized
; JSON receipt. Never display the JSON body or exception text on the finish page.
Function ReadPublicState
  StrCpy $PublicState ""
  IfFileExists "$StageRoot\Public\result.json" 0 read_state_done
  IfFileExists "$StageRoot\Public\result.state.txt" 0 read_state_done
  ClearErrors
  FileOpen $PublicStateHandle "$StageRoot\Public\result.state.txt" r
  IfErrors read_state_done
  FileRead $PublicStateHandle $PublicState
  FileClose $PublicStateHandle
read_state_done:
FunctionEnd

Function BuildFinishSummary
  StrCpy $FinishTitle "Programming pair outcome unverified"
  StrCpy $FinishOutcome "Unverified: no validated public result state."
  StrCmp $PublicState "service-installed-held-desktop-pending" 0 finish_preflight
    StrCmp $ControllerExit "0" 0 finish_inconsistent
    StrCpy $FinishTitle "Service installed; Desktop pending"
    StrCpy $FinishOutcome "Service installed with owner Hold; Desktop awaits normal Main startup."
    Goto finish_mapped
finish_preflight:
  StrCmp $PublicState "preflight-refused" 0 finish_intent
    StrCpy $FinishTitle "Programming pair refused"
    StrCpy $FinishOutcome "Preflight refused; no service transition was accepted."
    Goto finish_mapped
finish_intent:
  StrCmp $PublicState "held-after-intent-before-stop" 0 finish_held
    StrCpy $FinishTitle "Programming pair intent retained"
    StrCpy $FinishOutcome "Intent was recorded before Stop; preserve recovery and review before another attempt."
    Goto finish_mapped
finish_held:
  StrCmp $PublicState "held-after-stop-or-attempt" 0 finish_before_start
    StrCpy $FinishTitle "Programming pair held"
    StrCpy $FinishOutcome "Held after a Stop attempt; inspect recovery before further action."
    Goto finish_mapped
finish_before_start:
  StrCmp $PublicState "recovery-required-before-start" 0 finish_after_start
    StrCpy $FinishTitle "Recovery required before Start"
    StrCpy $FinishOutcome "Prestart publication or restoration is uncertain."
    Goto finish_mapped
finish_after_start:
  StrCmp $PublicState "recovery-required-after-start" 0 finish_uncertain
    StrCpy $FinishTitle "Recovery required after Start"
    StrCpy $FinishOutcome "Candidate startup or acceptance needs review."
    Goto finish_mapped
finish_uncertain:
  StrCmp $PublicState "outcome-uncertain-after-intent" 0 finish_inconsistent
    StrCpy $FinishTitle "Programming pair outcome uncertain"
    StrCpy $FinishOutcome "Controller outcome uncertain after intent; preserve the stage."
    Goto finish_mapped
finish_inconsistent:
  StrCpy $FinishTitle "Programming pair outcome unverified"
  StrCpy $FinishOutcome "Missing or inconsistent public result; preserve the stage."
finish_mapped:
  StrCmp $PublicState "service-installed-held-desktop-pending" finish_display
  StrCmp $ControllerExit 0 0 finish_display
    StrCpy $FinishTitle "Programming pair outcome unverified"
    StrCpy $FinishOutcome "Public state and controller exit disagree; preserve the stage."
finish_display:
  StrCpy $FinishText "Outcome: $FinishOutcome$\r$\nController exit: $ControllerExit$\r$\nPublic result: $PublicResultPath$\r$\nRecovery: $RecoveryLocation$\r$\nPreserve stage and recovery until reviewed. No Main or Configuration app was launched elevated."
FunctionEnd

Section "Reviewed Programming pair"
  Call RequireAdministratorFileOwner
  ; Reject reparse redirection in fixed OS parents before atomic stage creation.
  System::Call 'kernel32::GetFileAttributesW(w "C:\") i .r0'
  IntOp $1 $0 & 0x410
  IntCmp $1 16 +1 bootstrap_fail bootstrap_fail
  System::Call 'kernel32::GetFileAttributesW(w "C:\Program Files") i .r0'
  IntOp $1 $0 & 0x410
  IntCmp $1 16 +1 bootstrap_fail bootstrap_fail
  System::Call 'ole32::CoCreateGuid(g .r0) i .r1'
  StrCmp $1 0 0 bootstrap_fail
  StrCpy $2 ""
  StrCpy $3 0
guid_char:
  StrCpy $4 $0 1 $3
  StrCmp $4 "" guid_done
  StrCmp $4 "-" guid_next
  StrCmp $4 "{" guid_next
  StrCmp $4 "}" guid_next
  StrCpy $2 "$2$4"
guid_next:
  IntOp $3 $3 + 1
  Goto guid_char
guid_done:
  StrLen $3 $2
  StrCmp $3 32 0 bootstrap_fail
  StrCpy $StageRoot "C:\Program Files\PegasusCerebral-ProgrammingPairUpdate-$2"
  StrCpy $DirectorySecurity "O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;;GRGX;;;S-1-5-21-1064206094-724938797-970556320-1001)"
  Push $StageRoot
  Call CreateProtectedDirectory
  StrCpy $DirectorySecurity "O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)"
  StrCpy $PackageRoot "$StageRoot\Package"
  StrCpy $RecoveryRoot "$StageRoot\Recovery"
  StrCpy $PublicResultPath "$StageRoot\Public\result.json"
  StrCpy $RecoveryLocation "$RecoveryRoot"
  Push $PackageRoot
  Call CreateProtectedDirectory
  Push $RecoveryRoot
  Call CreateProtectedDirectory
  StrCpy $DirectorySecurity "O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;GRGX;;;S-1-5-21-1064206094-724938797-970556320-1001)"
  Push "$StageRoot\Public"
  Call CreateProtectedDirectory
  SetOverwrite off
  ClearErrors
  SetOutPath "$PackageRoot"
  IfErrors extraction_fail
  ; The sealed release packet supplies these exact generated files. Until the
  ; corrected pair and custody pins exist, this source cannot produce a release.
  !ifndef APPROVED_PAIR_PACKET
    !error "APPROVED_PAIR_PACKET is unbound; do not compile this review-held updater"
  !endif
  File /oname=pair.manifest.json "${APPROVED_PAIR_PACKET}\pair.manifest.json"
  IfErrors extraction_fail
  File "Apply-ProgrammingPairUpdate.ps1"
  IfErrors extraction_fail
  File "ProgrammingPairUpdate.Core.psm1"
  IfErrors extraction_fail
  File "ProgrammingPairUpdate.Windows.psm1"
  IfErrors extraction_fail
  File "Publish-ProgrammingPair.ps1"
  IfErrors extraction_fail
  File /oname=R2CoreUpdate.Core.psm1 "..\R2CoreUpdate\R2CoreUpdate.Core.psm1"
  IfErrors extraction_fail
  File /oname=package-custody.generated.json "${APPROVED_PAIR_PACKET}\package-custody.generated.json"
  IfErrors extraction_fail
  !include "${APPROVED_PAIR_PACKET}\PairPayload.generated.nsh"
  IfErrors extraction_fail
  DetailPrint "Reviewed Programming pair extracted into protected transaction stage."
  DetailPrint "Running Programming pair controller. No desktop app launches as administrator."
  ClearErrors
  ExecWait '"C:\Program Files\PowerShell\7\pwsh.exe" -NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File "$PackageRoot\Apply-ProgrammingPairUpdate.ps1" -PackageRoot "$PackageRoot" -RecoveryRoot "$RecoveryRoot" -ExpectedTaskOwnerSid "S-1-5-21-1064206094-724938797-970556320-1001"' $ControllerExit
  IfErrors launch_fail
  DetailPrint "Programming pair controller exit: $ControllerExit"
  DetailPrint "Sanitized result: $StageRoot\Public\result.json"
  DetailPrint "Protected recovery result: $RecoveryRoot\result.protected.json"
  Call ReadPublicState
  Call BuildFinishSummary
  StrCmp $ControllerExit 0 0 update_failure
  StrCmp $PublicState "service-installed-held-desktop-pending" update_success update_failure
update_failure:
  StrCmp $ControllerExit 0 0 mismatch_exit_done
    StrCpy $ControllerExit 40
    StrCpy $PublicState ""
mismatch_exit_done:
  MessageBox MB_ICONEXCLAMATION "$FinishOutcome$\r$\nController exit: $ControllerExit$\r$\nPublic result: $PublicResultPath$\r$\nRecovery: $RecoveryLocation"
  SetErrorLevel $ControllerExit
  Goto section_end
update_success:
  DetailPrint "Service Programming pair checks completed under owner Hold. Desktop adoption awaits normal-user Main startup."
  SetErrorLevel 0
  Goto section_end
extraction_fail:
  DetailPrint "Extraction failed before controller launch. The service was not changed."
  Goto bootstrap_fail
launch_fail:
  DetailPrint "Controller launch failed. Preserve protected stage; no automatic cleanup or retry."
bootstrap_fail:
  MessageBox MB_ICONSTOP "Programming pair stopped before a successful controller result. No automatic retry or recovery evidence removal."
  SetErrorLevel 20
section_end:
  Call BuildFinishSummary
  DetailPrint "Finish-page outcome: $FinishOutcome"
SectionEnd
