Unicode true
SetCompressor /SOLID lzma
CRCCheck force
RequestExecutionLevel user
ManifestDPIAware true

!include MUI2.nsh
!include LogicLib.nsh
!include FileFunc.nsh
!include Sections.nsh
!include WinVer.nsh
!include x64.nsh

!ifdef TEST_VARIANT
  !define PRODUCT_ID "GIFA-CSharp-InstallerTest"
  !define PRODUCT_TITLE "GIFA C# (Installer Test)"
  !ifdef TEST_ROOT
    !define APP_ARGS '--data-dir "${TEST_ROOT}\Profile"'
  !else
    !define APP_ARGS '--data-dir "$LOCALAPPDATA\GIFA-CSharp-InstallerTest"'
  !endif
!else
  !ifdef TEST_ROOT
    !error "TEST_ROOT is only supported with TEST_VARIANT."
  !endif
  !define PRODUCT_ID "GIFA-CSharp"
  !define PRODUCT_TITLE "GIFA C#"
  !define APP_ARGS ''
!endif

!ifdef TEST_ROOT
  !define PROGRAM_BASE "${TEST_ROOT}\Programs"
  !define START_MENU "${TEST_ROOT}\StartMenu"
  !define DESKTOP_FOLDER "${TEST_ROOT}\Desktop"
  !define TEST_REGISTRATION "${TEST_ROOT}\install-registration.ini"
!else
  !define PROGRAM_BASE "$LOCALAPPDATA\Programs"
  !define START_MENU "$SMPROGRAMS"
  !define DESKTOP_FOLDER "$DESKTOP"
!endif
!define ARP_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\${PRODUCT_ID}"
!define MAIN_LINK "${START_MENU}\${PRODUCT_TITLE}.lnk"
!define REMOVE_LINK "${START_MENU}\Uninstall ${PRODUCT_TITLE}.lnk"
!define DESKTOP_LINK "${DESKTOP_FOLDER}\${PRODUCT_TITLE}.lnk"
!define MARKER "$INSTDIR\.gifa-csharp-install.ini"
!define UNINSTALLER "$INSTDIR\Uninstall.exe"

Name "${PRODUCT_TITLE}"
OutFile "${SETUP_PATH}"
InstallDir "${PROGRAM_BASE}\${PRODUCT_ID}"
VIProductVersion "${PRODUCT_VERSION}.0"
VIAddVersionKey /LANG=1033 "ProductName" "${PRODUCT_TITLE}"
VIAddVersionKey /LANG=1033 "FileDescription" "${PRODUCT_TITLE} Setup"
VIAddVersionKey /LANG=1033 "FileVersion" "${PRODUCT_VERSION}"
VIAddVersionKey /LANG=1033 "ProductVersion" "${PRODUCT_VERSION}"
VIAddVersionKey /LANG=1033 "CompanyName" "FinalLawer"
VIAddVersionKey /LANG=1033 "LegalCopyright" "GIFA contributors"

!define MUI_ICON "${APP_ICON}"
!define MUI_UNICON "${APP_ICON}"
!define MUI_ABORTWARNING
!define MUI_UNABORTWARNING
!define MUI_WELCOMEPAGE_TEXT "$(WelcomeText)"
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_LICENSE "${PAYLOAD_DIR}\runtime\LICENSE"
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_UNPAGE_FINISH
!insertmacro MUI_LANGUAGE "English"
!insertmacro MUI_LANGUAGE "SimpChinese"

!include "${__FILEDIR__}\Strings.nsh"
!include "${PAYLOAD_INCLUDE}"

Var ExpectedDir
Var SetupMutex
Var Candidate
Var Attributes
Var ExistingInstall
Var HadDesktopLink
Var WantsDesktopLink
Var WebViewFound

!macro Fail CODE TEXT
  DetailPrint "${TEXT}"
  MessageBox MB_OK|MB_ICONSTOP "${TEXT}" /SD IDOK
  SetErrorLevel ${CODE}
  Quit
!macroend

!macro CheckDirectory PREFIX PATH
  StrCpy $Candidate "${PATH}"
  Call ${PREFIX}CheckDirectory
!macroend

!macro CheckFile PREFIX PATH
  StrCpy $Candidate "${PATH}"
  Call ${PREFIX}CheckFile
!macroend

!macro CheckShortcut PREFIX PATH
  StrCpy $Candidate "${PATH}"
  Call ${PREFIX}CheckRegularFile
!macroend

!macro ReadInstallProperty KIND OUTPUT PROPERTY
!ifdef TEST_ROOT
  ReadINIStr ${OUTPUT} "${TEST_REGISTRATION}" "GIFA" "${PROPERTY}"
!else
  ReadReg${KIND} ${OUTPUT} HKCU "${ARP_KEY}" "${PROPERTY}"
!endif
!macroend

Section "$(CoreSection)" SEC_CORE
  SectionIn RO
SectionEnd

Section /o "$(DesktopSection)" SEC_DESKTOP
SectionEnd

Section -Install
  StrCpy $WantsDesktopLink 0
  SectionGetFlags ${SEC_DESKTOP} $0
  IntOp $0 $0 & ${SF_SELECTED}
  ${If} $0 != 0
    StrCpy $WantsDesktopLink 1
  ${EndIf}
  Call ValidateInstall
  Call RequireWebView2
  Call ValidateInstall

  ClearErrors
  SetOutPath "$INSTDIR"
  IfErrors install_failed
  WriteUninstaller "${UNINSTALLER}"
  IfErrors install_failed
  WriteINIStr "${MARKER}" "GIFA" "Product" "${PRODUCT_ID}"
  IfErrors install_failed
!ifdef TEST_ROOT
  WriteINIStr "${TEST_REGISTRATION}" "GIFA" "InstallIdentity" "${PRODUCT_ID}"
  WriteINIStr "${TEST_REGISTRATION}" "GIFA" "InstallLocation" "$INSTDIR"
  WriteINIStr "${TEST_REGISTRATION}" "GIFA" "PayloadLayout" "${PAYLOAD_LAYOUT}"
!else
  WriteRegStr HKCU "${ARP_KEY}" "InstallIdentity" "${PRODUCT_ID}"
  WriteRegStr HKCU "${ARP_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${ARP_KEY}" "PayloadLayout" "${PAYLOAD_LAYOUT}"
  WriteRegStr HKCU "${ARP_KEY}" "DisplayName" "${PRODUCT_TITLE}"
  WriteRegStr HKCU "${ARP_KEY}" "DisplayVersion" "${PRODUCT_VERSION}"
  WriteRegStr HKCU "${ARP_KEY}" "Publisher" "FinalLawer"
  WriteRegStr HKCU "${ARP_KEY}" "DisplayIcon" "$INSTDIR\GIFA-CSharp.exe,0"
  WriteRegStr HKCU "${ARP_KEY}" "UninstallString" '"${UNINSTALLER}"'
  WriteRegStr HKCU "${ARP_KEY}" "QuietUninstallString" '"${UNINSTALLER}" /S'
  WriteRegDWORD HKCU "${ARP_KEY}" "NoModify" 1
  WriteRegDWORD HKCU "${ARP_KEY}" "NoRepair" 1
  WriteRegDWORD HKCU "${ARP_KEY}" "EstimatedSize" ${PAYLOAD_SIZE_KB}
!endif
  IfErrors install_failed

  SetOverwrite on
  !insertmacro InstallPayload
  SetOutPath "$INSTDIR"
  IfErrors install_failed
!ifdef TEST_ROOT
  CreateDirectory "${START_MENU}"
  IfErrors install_failed
  ${If} $WantsDesktopLink == 1
    CreateDirectory "${DESKTOP_FOLDER}"
    IfErrors install_failed
  ${EndIf}
!endif
  CreateShortCut "${MAIN_LINK}" "$INSTDIR\GIFA-CSharp.exe" '${APP_ARGS}'
  CreateShortCut "${REMOVE_LINK}" "${UNINSTALLER}"
  IfErrors install_failed
  ${If} $WantsDesktopLink == 1
    CreateShortCut "${DESKTOP_LINK}" "$INSTDIR\GIFA-CSharp.exe" '${APP_ARGS}'
  ${ElseIf} $HadDesktopLink == 1
    ${If} ${FileExists} "${DESKTOP_LINK}"
      Delete "${DESKTOP_LINK}"
    ${EndIf}
  ${EndIf}
!ifdef TEST_ROOT
  WriteINIStr "${TEST_REGISTRATION}" "GIFA" "DesktopShortcut" "$WantsDesktopLink"
!else
  WriteRegDWORD HKCU "${ARP_KEY}" "DesktopShortcut" $WantsDesktopLink
!endif
  IfErrors install_failed
  Goto install_done
install_failed:
  !insertmacro Fail 5 "$(InstallFailed)"
install_done:
SectionEnd

!insertmacro MUI_FUNCTION_DESCRIPTION_BEGIN
  !insertmacro MUI_DESCRIPTION_TEXT ${SEC_CORE} "$(CoreDescription)"
  !insertmacro MUI_DESCRIPTION_TEXT ${SEC_DESKTOP} "$(DesktopDescription)"
!insertmacro MUI_FUNCTION_DESCRIPTION_END

Section "Uninstall"
  Call un.RequireOwner
  !insertmacro CheckPayload un.
  !insertmacro CheckDirectory un. "${START_MENU}"
  !insertmacro CheckShortcut un. "${MAIN_LINK}"
  !insertmacro CheckShortcut un. "${REMOVE_LINK}"
  !insertmacro ReadInstallProperty DWORD $HadDesktopLink "DesktopShortcut"
  ${If} $HadDesktopLink == 1
    !insertmacro CheckDirectory un. "${DESKTOP_FOLDER}"
    !insertmacro CheckShortcut un. "${DESKTOP_LINK}"
  ${EndIf}

  ClearErrors
  SetOutPath "${PROGRAM_BASE}"
  IfErrors uninstall_failed
  !insertmacro DeletePayload
  ${If} ${FileExists} "${MAIN_LINK}"
    Delete "${MAIN_LINK}"
  ${EndIf}
  ${If} ${FileExists} "${REMOVE_LINK}"
    Delete "${REMOVE_LINK}"
  ${EndIf}
  ${If} $HadDesktopLink == 1
  ${AndIf} ${FileExists} "${DESKTOP_LINK}"
    Delete "${DESKTOP_LINK}"
  ${EndIf}
  IfErrors uninstall_failed
  Delete "${UNINSTALLER}"
  IfErrors uninstall_failed
  Delete "${MARKER}"
  IfErrors uninstall_failed
!ifdef TEST_ROOT
  Delete "${TEST_REGISTRATION}"
!else
  DeleteRegKey HKCU "${ARP_KEY}"
!endif
  IfErrors uninstall_failed
  RMDir "$INSTDIR"
  ClearErrors
  Goto uninstall_done
uninstall_failed:
  !insertmacro Fail 5 "$(UninstallFailed)"
uninstall_done:
SectionEnd

!macro CommonFunctions PREFIX
Function ${PREFIX}Initialize
  SetShellVarContext current
  ${IfNot} ${IsNativeAMD64}
    !insertmacro Fail 2 "$(UnsupportedOS)"
  ${EndIf}
  ${IfNot} ${AtLeastBuild} 19041
    !insertmacro Fail 2 "$(UnsupportedOS)"
  ${EndIf}
  SetRegView 64
  GetFullPathName $ExpectedDir "${PROGRAM_BASE}\${PRODUCT_ID}"
  GetFullPathName $0 "$INSTDIR"
  ${If} $ExpectedDir == ""
  ${OrIf} $0 != $ExpectedDir
    !insertmacro Fail 2 "$(WrongInstallDir)"
  ${EndIf}
  StrCpy $INSTDIR $ExpectedDir
  System::Call 'kernel32::CreateMutexW(p 0, i 0, w "Local\${PRODUCT_ID}-NSIS") p.r0 ?e'
  Pop $1
  StrCpy $SetupMutex $0
  ${If} $SetupMutex == 0
  ${OrIf} $1 == 183
    !insertmacro Fail 4 "$(SetupBusy)"
  ${EndIf}
FunctionEnd

Function ${PREFIX}CheckProgramRoot
!ifdef TEST_ROOT
  !insertmacro CheckDirectory "${PREFIX}" "${TEST_ROOT}"
  !insertmacro CheckShortcut "${PREFIX}" "${TEST_REGISTRATION}"
!else
  !insertmacro CheckDirectory "${PREFIX}" "$LOCALAPPDATA"
!endif
  !insertmacro CheckDirectory "${PREFIX}" "${PROGRAM_BASE}"
  !insertmacro CheckDirectory "${PREFIX}" "$INSTDIR"
FunctionEnd

Function ${PREFIX}ReadAttributes
  System::Call 'kernel32::GetFileAttributesW(w "$Candidate") i.r0 ?e'
  Pop $1
  StrCpy $Attributes $0
  ${If} $Attributes == -1
    ${If} $1 != 2
    ${AndIf} $1 != 3
      !insertmacro Fail 2 "$(UnsafePath)"
    ${EndIf}
  ${Else}
    IntOp $0 $Attributes & 0x400
    ${If} $0 != 0
      !insertmacro Fail 2 "$(UnsafePath)"
    ${EndIf}
  ${EndIf}
FunctionEnd

Function ${PREFIX}CheckDirectory
  Call ${PREFIX}ReadAttributes
  ${If} $Attributes != -1
    IntOp $0 $Attributes & 0x10
    ${If} $0 == 0
      !insertmacro Fail 2 "$(UnsafePath)"
    ${EndIf}
  ${EndIf}
FunctionEnd

Function ${PREFIX}CheckRegularFile
  Call ${PREFIX}ReadAttributes
  ${If} $Attributes != -1
    IntOp $0 $Attributes & 0x10
    ${If} $0 != 0
      !insertmacro Fail 2 "$(UnsafePath)"
    ${EndIf}
  ${EndIf}
FunctionEnd

Function ${PREFIX}CheckFile
  Call ${PREFIX}CheckRegularFile
  ${If} $Attributes == -1
    Return
  ${EndIf}
  System::Call 'kernel32::CreateFileW(w "$Candidate", i 0x40010000, i 7, p 0, i 3, i 0x80, p 0) p.r0'
  ${If} $0 == -1
    !insertmacro Fail 4 "$(FileBusy)"
  ${EndIf}
  System::Call 'kernel32::CloseHandle(p r0)'
FunctionEnd

Function ${PREFIX}RequireOwner
  Call ${PREFIX}CheckProgramRoot
  !insertmacro CheckFile "${PREFIX}" "${MARKER}"
  ReadINIStr $0 "${MARKER}" "GIFA" "Product"
  !insertmacro ReadInstallProperty Str $1 "InstallIdentity"
  !insertmacro ReadInstallProperty Str $2 "InstallLocation"
  ${If} $0 != "${PRODUCT_ID}"
  ${OrIf} $1 != "${PRODUCT_ID}"
  ${OrIf} $2 != $INSTDIR
    !insertmacro Fail 2 "$(ForeignInstall)"
  ${EndIf}
  !insertmacro ReadInstallProperty Str $0 "PayloadLayout"
  ${If} $0 != "${PAYLOAD_LAYOUT}"
    !insertmacro Fail 2 "$(DifferentLayout)"
  ${EndIf}
FunctionEnd
!macroend

!insertmacro CommonFunctions ""
!insertmacro CommonFunctions "un."

Function .onInit
  Call Initialize
  !insertmacro ReadInstallProperty DWORD $HadDesktopLink "DesktopShortcut"
  ${If} $HadDesktopLink == 1
    !insertmacro SelectSection ${SEC_DESKTOP}
  ${EndIf}
  ${GetParameters} $R0
  ${GetOptions} $R0 "/DESKTOP" $R1
  ${IfNot} ${Errors}
    !insertmacro SelectSection ${SEC_DESKTOP}
  ${EndIf}
  ${GetOptions} $R0 "/NODESKTOP" $R1
  ${IfNot} ${Errors}
    !insertmacro UnselectSection ${SEC_DESKTOP}
  ${EndIf}
FunctionEnd

Function un.onInit
  Call un.Initialize
FunctionEnd

Function ValidateInstall
  StrCpy $ExistingInstall 0
  Call CheckProgramRoot
  ClearErrors
!ifdef TEST_ROOT
  ${If} ${FileExists} "${TEST_REGISTRATION}"
    StrCpy $ExistingInstall 1
  ${EndIf}
!else
  EnumRegValue $2 HKCU "${ARP_KEY}" 0
  ${IfNot} ${Errors}
    StrCpy $ExistingInstall 1
  ${EndIf}
!endif
  ${If} $ExistingInstall == 1
    Call RequireOwner
    !insertmacro CheckFile "" "${UNINSTALLER}"
  ${ElseIf} $Attributes != -1
    ClearErrors
    FindFirst $R0 $R1 "$INSTDIR\*"
    ${If} ${Errors}
      !insertmacro Fail 2 "$(ForeignInstall)"
    ${EndIf}
    ${Do}
      ${If} $R1 != "."
      ${AndIf} $R1 != ".."
        FindClose $R0
        !insertmacro Fail 2 "$(ForeignInstall)"
      ${EndIf}
      FindNext $R0 $R1
      ${If} ${Errors}
        ${ExitDo}
      ${EndIf}
    ${Loop}
    FindClose $R0
  ${EndIf}
  !insertmacro ReadInstallProperty DWORD $HadDesktopLink "DesktopShortcut"
  !insertmacro CheckPayload ""
  !insertmacro CheckDirectory "" "${START_MENU}"
  !insertmacro CheckShortcut "" "${MAIN_LINK}"
  ${If} $ExistingInstall == 0
  ${AndIf} $Attributes != -1
    !insertmacro Fail 2 "$(ForeignShortcut)"
  ${EndIf}
  !insertmacro CheckShortcut "" "${REMOVE_LINK}"
  ${If} $ExistingInstall == 0
  ${AndIf} $Attributes != -1
    !insertmacro Fail 2 "$(ForeignShortcut)"
  ${EndIf}
  ${If} $WantsDesktopLink == 1
  ${OrIf} $HadDesktopLink == 1
    !insertmacro CheckDirectory "" "${DESKTOP_FOLDER}"
    !insertmacro CheckShortcut "" "${DESKTOP_LINK}"
    ${If} $HadDesktopLink != 1
    ${AndIf} $Attributes != -1
      !insertmacro Fail 2 "$(ForeignShortcut)"
    ${EndIf}
  ${EndIf}
FunctionEnd

!include "${__FILEDIR__}\WebView2.nsh"
