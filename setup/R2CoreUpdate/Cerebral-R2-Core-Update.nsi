Unicode True
; SECURITY_ATTRIBUTES below is the x86 ABI (12 bytes); pin the stub explicitly.
Target x86-unicode
!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "x64.nsh"
!ifndef PAO_OUT
!define PAO_OUT "Cerebral-R2-Core-Update.exe"
!endif
OutFile "${PAO_OUT}"
Name "Pegasus Cerebral - approved R2 core update"
Caption "Pegasus Cerebral R2 core update"
RequestExecutionLevel admin
ManifestDPIAware True
SetCompressor zlib
SetDatablockOptimize on
ShowInstDetails show
AutoCloseWindow false
Icon "..\..\assets\branding\cerebral-integrator.ico"
VIProductVersion "0.2.22.2"
VIAddVersionKey "ProductName" "Pegasus Cerebral R2 Core Update"
VIAddVersionKey "FileDescription" "Approved R2 core updater; preserves plugins and data"
VIAddVersionKey "FileVersion" "R2-20261109"
VIAddVersionKey "LegalCopyright" "Pegasus"
!define MUI_ABORTWARNING
!define MUI_WELCOMEPAGE_TITLE "Install the approved Cerebral R2 core"
!define MUI_WELCOMEPAGE_TEXT "This update replaces only Applications and Resources in C:\Program Files\Pegasus\Cerebral.$\r$\n$\r$\nPlugins, existing data, service registration and Cortex are preserved. Close Cerebral Main and Configuration normally before continuing.$\r$\n$\r$\nThe updater checks protected staging, current service identity, work state and recovery backups before replacement. If a gate fails, it reports where it stopped. Do not retry an uncertain update.$\r$\n$\r$\nYour existing R2 approval applies. Windows requests administrator access for this updater."
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_TITLE "R2 core update result"
!define MUI_FINISHPAGE_TEXT "Read the result shown in the details above. A held or recovery-required result is not installation success.$\r$\n$\r$\nCerebral is not launched with administrator privileges. Keep protected staging and recovery files until installed acceptance is complete."
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_LANGUAGE "English"
Var StageRoot
Var PackageRoot
Var RecoveryRoot
Var ControllerExit
Var DirectorySecurity

Function .onInit
  System::Call 'kernel32::SetDllDirectoryW(w "") i .r0'
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "This reviewed R2 update is for Windows x64 only."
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
    MessageBox MB_ICONSTOP "The approved installed root is C:\Program Files\Pegasus\Cerebral. This machine has a different Program Files root."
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

Section "Approved R2 core"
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
  StrCpy $StageRoot "C:\Program Files\PegasusCerebral-R2Update-$2"
  StrCpy $DirectorySecurity "O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;;GRGX;;;S-1-5-21-1064206094-724938797-970556320-1001)"
  Push $StageRoot
  Call CreateProtectedDirectory
  StrCpy $DirectorySecurity "O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)"
  StrCpy $PackageRoot "$StageRoot\Package"
  StrCpy $RecoveryRoot "$StageRoot\Recovery"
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
  File /oname=source-core.files.json "..\..\build\CerebralSingleInstance-20261108\InstalledControl-01\FinalCandidateR2\source-core.files.json"
  IfErrors extraction_fail
  File /oname=Install-CerebralCore.ps1 "..\Install-CerebralCore.ps1"
  IfErrors extraction_fail
  File "Apply-R2CoreUpdate.ps1"
  IfErrors extraction_fail
  File "R2CoreUpdate.Core.psm1"
  IfErrors extraction_fail
  File "package-custody.generated.json"
  IfErrors extraction_fail
  !include "R2CorePayload.generated.nsh"
  IfErrors extraction_fail
  IfErrors extraction_fail
  DetailPrint "Exact approved R2 extracted into protected transaction stage."
  DetailPrint "Running core-only controller. No desktop app launches as administrator."
  ClearErrors
  ExecWait '"C:\Program Files\PowerShell\7\pwsh.exe" -NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File "$PackageRoot\Apply-R2CoreUpdate.ps1" -PackageRoot "$PackageRoot" -RecoveryRoot "$RecoveryRoot" -ExpectedTaskOwnerSid "S-1-5-21-1064206094-724938797-970556320-1001"' $ControllerExit
  IfErrors launch_fail
  DetailPrint "Core-only controller exit: $ControllerExit"
  DetailPrint "Sanitized result: $StageRoot\Public\result.json"
  DetailPrint "Protected recovery result: $RecoveryRoot\result.protected.json"
  StrCmp $ControllerExit 0 update_success
  MessageBox MB_ICONEXCLAMATION "R2 did not report success (exit $ControllerExit). Read updater details and $StageRoot\Public\result.json. Preserve staging and recovery; do not retry or start another installer."
  SetErrorLevel $ControllerExit
  Goto section_end
update_success:
  DetailPrint "Installed R2 core checks completed. Scheduler hold retained for normal-user acceptance."
  SetErrorLevel 0
  Goto section_end
extraction_fail:
  DetailPrint "Extraction failed before controller launch. The service was not changed."
  Goto bootstrap_fail
launch_fail:
  DetailPrint "Controller launch failed. Preserve protected stage; no automatic cleanup or retry."
bootstrap_fail:
  MessageBox MB_ICONSTOP "R2 stopped before a successful controller result. No automatic retry or recovery evidence removal."
  SetErrorLevel 20
section_end:
SectionEnd
