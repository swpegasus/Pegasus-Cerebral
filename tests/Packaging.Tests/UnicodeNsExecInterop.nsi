Unicode true
!include "LogicLib.nsh"
!ifndef UNICODE_FIXTURE_OUT
  !error "A private fixture output path is required."
!endif
!ifndef UNICODE_FIXTURE_PWSH
  !error "An exact PowerShell executable is required."
!endif
!ifndef UNICODE_FIXTURE_EMITTER
  !error "An exact fixed path emitter is required."
!endif

Name "Pegasus Unicode nsExec decoder fixture"
OutFile "${UNICODE_FIXTURE_OUT}"
RequestExecutionLevel user
SilentInstall silent

Section "Decode"
  ClearErrors
  nsExec::ExecToStack /TIMEOUT=15000 '"${UNICODE_FIXTURE_PWSH}" -NoProfile -NonInteractive -File "${UNICODE_FIXTURE_EMITTER}"'
  IfErrors decode_failed
  Pop $0
  IfErrors decode_failed
  Pop $1
  IfErrors decode_failed
  ${If} $0 != 0
    Goto decode_failed
  ${EndIf}
  StrCpy $2 $1 1 -1
  ${If} $2 == "$\n"
    StrLen $2 $1
    IntOp $2 $2 - 1
    StrCpy $1 $1 $2
  ${EndIf}
  StrCpy $2 $1 1 -1
  ${If} $2 == "$\r"
    StrLen $2 $1
    IntOp $2 $2 - 1
    StrCpy $1 $1 $2
  ${EndIf}
  StrCmp $1 "C:\Pegasus\é\中文\🚀.CerebralWorker" decode_passed decode_failed
  decode_passed:
    SetErrorLevel 0
    Quit
  decode_failed:
    SetErrorLevel 1603
    Quit
SectionEnd
