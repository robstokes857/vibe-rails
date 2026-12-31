; The stock updater terminates everything under the install directory, including
; another session's vb mcp and git helpers. Never kill those processes or force
; an open project to close. An automatic update follows a normal app exit.
!macro customCheckAppRunning
  Push $0
  Push $1
  studioCheckRunning:
  StrCpy $1 10
  ${Do}
    ${nsProcess::FindProcess} "${APP_EXECUTABLE_FILENAME}" $0
    ${If} $0 != 0
      ${ExitDo}
    ${EndIf}
    Sleep 500
    IntOp $1 $1 - 1
  ${LoopUntil} $1 == 0
  ${if} $0 == 0
    MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "Close VibeStudio before continuing." /SD IDCANCEL IDRETRY studioCheckRunning
    Pop $1
    Pop $0
    Abort
  ${endIf}
  Pop $1
  Pop $0
!macroend
