Function ReadInstallerUserSid
  StrCpy $InstallerUserSid ""
  System::Call 'advapi32::OpenProcessToken(p -1, i 8, *p .r0) i.r1'
  ${If} $1 == 0
    Return
  ${EndIf}
  System::Call 'advapi32::GetTokenInformation(p r0, i 1, p 0, i 0, *i .r2) i.r1'
  ${If} $2 > 0
    System::Alloc $2
    Pop $3
    ${If} $3 != 0
      System::Call 'advapi32::GetTokenInformation(p r0, i 1, p r3, i r2, *i .r2) i.r1'
      ${If} $1 != 0
        System::Call '*$3(p .r4)'
        System::Call 'advapi32::ConvertSidToStringSidW(p r4, *p .r5) i.r1'
        ${If} $1 != 0
          System::Call 'kernel32::lstrcpynW(w .r7, p r5, i ${NSIS_MAX_STRLEN}) p'
          StrCpy $InstallerUserSid $7
          System::Call 'kernel32::LocalFree(p r5) p'
        ${EndIf}
      ${EndIf}
      System::Free $3
    ${EndIf}
  ${EndIf}
  System::Call 'kernel32::CloseHandle(p r0)'
FunctionEnd

Function ValidateElevationResume
  ${GetOptions} $R0 "/GIFA-UAC-USER=" $R1
  ${If} ${Errors}
    Return
  ${EndIf}
  System::Call 'shell32::IsUserAnAdmin() i.r0'
  ${If} $0 == 0
    !insertmacro Fail 5 "$(ElevationNotGranted)"
  ${EndIf}
  Call ReadInstallerUserSid
  ${If} $InstallerUserSid == ""
  ${OrIf} $InstallerUserSid != $R1
    !insertmacro Fail 5 "$(ElevationAccountMismatch)"
  ${EndIf}
  StrCpy $ElevationResumed 1
FunctionEnd

Function SkipConsentedInstallPage
  ${If} $ElevationResumed == 1
    Abort
  ${EndIf}
FunctionEnd

Function OfferElevationRetry
  ${If} $OnDirectoryPage != 1
  ${OrIf} $DirectoryError != 5
    Return
  ${EndIf}
  System::Call 'shell32::IsUserAnAdmin() i.r0'
  ${If} $0 != 0
    Return
  ${EndIf}

  MessageBox MB_YESNO|MB_ICONQUESTION|MB_DEFBUTTON2 "$(ElevationRetryPrompt)" /SD IDNO IDYES retry_with_permission
  Goto stay_on_directory_page

retry_with_permission:
  Call ReadInstallerUserSid
  ${If} $InstallerUserSid == ""
    MessageBox MB_OK|MB_ICONEXCLAMATION "$(ElevationNotGranted)" /SD IDOK
    Goto stay_on_directory_page
  ${EndIf}
  SectionGetFlags ${SEC_DESKTOP} $0
  IntOp $0 $0 & ${SF_SELECTED}
  ${If} $0 == 0
    StrCpy $ElevationArguments '/GIFA-UAC-USER=$InstallerUserSid /NODESKTOP /D=$INSTDIR'
  ${Else}
    StrCpy $ElevationArguments '/GIFA-UAC-USER=$InstallerUserSid /DESKTOP /D=$INSTDIR'
  ${EndIf}
  StrLen $0 "$EXEPATH $ElevationArguments"
  IntOp $0 $0 + 4
  ${If} $0 >= ${NSIS_MAX_STRLEN}
    MessageBox MB_OK|MB_ICONEXCLAMATION "$(ElevationNotGranted)" /SD IDOK
    Goto stay_on_directory_page
  ${EndIf}
  System::Call 'shell32::ShellExecuteW(p $HWNDPARENT, w "runas", w "$EXEPATH", w "$ElevationArguments", w "$SYSDIR", i 1) p.r0'
  ${If} $0 > 32
    SetErrorLevel 0
    Quit
  ${EndIf}
  MessageBox MB_OK|MB_ICONINFORMATION "$(ElevationNotGranted)" /SD IDOK

stay_on_directory_page:
  StrCpy $OnDirectoryPage 0
  Abort
FunctionEnd
