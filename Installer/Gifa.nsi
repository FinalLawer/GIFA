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
  !define PRODUCT_TITLE "GIFA (Installer Test)"
  !define INSTALL_FOLDER "${PRODUCT_ID}"
  !define LEGACY_PRODUCT_TITLE "GIFA C# (Installer Test)"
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
  !define PRODUCT_TITLE "GIFA"
  !define INSTALL_FOLDER "GIFA"
  !define LEGACY_PRODUCT_TITLE "GIFA C#"
  !define APP_ARGS ''
!endif

!ifdef TEST_ROOT
  !define PROGRAM_BASE "${TEST_ROOT}\Programs"
  !define START_MENU "${TEST_ROOT}\StartMenu"
  !define DESKTOP_FOLDER "${TEST_ROOT}\Desktop"
  !define PROFILE_DIR "${TEST_ROOT}\Profile"
  !define TEST_REGISTRATION "${TEST_ROOT}\install-registration.ini"
!else
  !define PROGRAM_BASE "$LOCALAPPDATA\Programs"
  !define START_MENU "$SMPROGRAMS"
  !define DESKTOP_FOLDER "$DESKTOP"
  !define PROFILE_DIR "$LOCALAPPDATA\${PRODUCT_ID}"
!endif
!define DEFAULT_INSTDIR "${PROGRAM_BASE}\${INSTALL_FOLDER}"
!define ARP_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\${PRODUCT_ID}"
!define MAIN_LINK "$StartMenuFolder\${PRODUCT_TITLE}.lnk"
!define REMOVE_LINK "$StartMenuFolder\Uninstall ${PRODUCT_TITLE}.lnk"
!define DESKTOP_LINK "$DesktopFolder\${PRODUCT_TITLE}.lnk"
!define MARKER "$INSTDIR\.gifa-csharp-install.ini"
!define UNINSTALLER "$INSTDIR\Uninstall.exe"
!define APP_EXE "$INSTDIR\GIFA.exe"

Name "${PRODUCT_TITLE}"
OutFile "${SETUP_PATH}"
InstallDir "${DEFAULT_INSTDIR}"
VIProductVersion "${PRODUCT_VERSION}.0"
VIAddVersionKey /LANG=1033 "ProductName" "${PRODUCT_TITLE}"
VIAddVersionKey /LANG=1033 "FileDescription" "${PRODUCT_TITLE} ${VERSION_LABEL} Setup"
VIAddVersionKey /LANG=1033 "FileVersion" "${PRODUCT_VERSION}"
VIAddVersionKey /LANG=1033 "ProductVersion" "${VERSION_LABEL}"
VIAddVersionKey /LANG=1033 "CompanyName" "FinalLawer"
VIAddVersionKey /LANG=1033 "LegalCopyright" "GIFA contributors"

!define MUI_ICON "${APP_ICON}"
!define MUI_UNICON "${APP_ICON}"
!define MUI_ABORTWARNING
!define MUI_UNABORTWARNING
!define MUI_WELCOMEPAGE_TEXT "$(WelcomeText)"
!ifndef TEST_VARIANT
  !define MUI_PAGE_CUSTOMFUNCTION_PRE SkipConsentedInstallPage
!endif
!insertmacro MUI_PAGE_WELCOME
!ifndef TEST_VARIANT
  !define MUI_PAGE_CUSTOMFUNCTION_PRE SkipConsentedInstallPage
!endif
!insertmacro MUI_PAGE_LICENSE "${PAYLOAD_DIR}\runtime\LICENSE"
!ifndef TEST_VARIANT
  !define MUI_PAGE_CUSTOMFUNCTION_PRE SkipConsentedInstallPage
!endif
!insertmacro MUI_PAGE_COMPONENTS
!define MUI_DIRECTORYPAGE_TEXT_TOP "$(DirectoryText)"
!ifndef TEST_VARIANT
  !define MUI_PAGE_CUSTOMFUNCTION_PRE SkipConsentedInstallPage
!endif
!define MUI_PAGE_CUSTOMFUNCTION_LEAVE VerifyDirectoryPage
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_UNPAGE_FINISH
!insertmacro MUI_LANGUAGE "English"
!insertmacro MUI_LANGUAGE "SimpChinese"

!include "${PAYLOAD_INCLUDE}"
!include "${__FILEDIR__}\Strings.nsh"

Var RegisteredDir
Var AncestorDir
Var WritableParent
Var WriteProbeDir
Var DirectoryError
Var ElevationResumed
!ifndef TEST_VARIANT
Var InstallerUserSid
Var ElevationArguments
!endif
Var HasRegistration
Var OwnRegistration
Var RecordedProduct
Var RecordedLayout
!ifdef LEGACY_PAYLOAD_LAYOUT
Var RenameUpgrade
!endif
Var InstallStep
Var IntegrationWarning
Var StartMenuFolder
Var DesktopFolder
Var ShortcutTarget
Var ShortcutMatches
Var OnDirectoryPage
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
  ${If} $OnDirectoryPage == 1
    StrCpy $OnDirectoryPage 0
    Abort
  ${EndIf}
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

!macro IntegrationFailed TEXT
  DetailPrint "${TEXT}"
  StrCpy $IntegrationWarning 1
  ClearErrors
!macroend

!macro CheckShortcutOwnership PREFIX FIELD LINK TARGET
  StrCpy $Candidate "${LINK}"
  Call ${PREFIX}GetShortcutAttributes
  ReadINIStr $R2 "${MARKER}" "Links" "${FIELD}"
  StrCpy $ShortcutMatches 0
  ${If} $Attributes == 0
  ${AndIf} $R2 == $Candidate
    StrCpy $ShortcutTarget "${TARGET}"
    Call ${PREFIX}ShortcutTargetMatches
  ${EndIf}
!macroend

!macro CreateOwnedShortcut FIELD LINK TARGET ARGS
  !insertmacro CheckShortcutOwnership "" "${FIELD}" "${LINK}" "${TARGET}"
  ${If} $Attributes == -1
  ${OrIf} $ShortcutMatches == 1
    ClearErrors
    CreateShortCut "${LINK}" "${TARGET}" '${ARGS}'
    ${IfNot} ${Errors}
      WriteINIStr "${MARKER}" "Links" "${FIELD}" "${LINK}"
    ${EndIf}
    ${If} ${Errors}
      !insertmacro IntegrationFailed "$(ShortcutWriteFailed) ${LINK}"
    ${EndIf}
  ${ElseIf} $Attributes == 0
    !insertmacro IntegrationFailed "$(ForeignShortcut)"
  ${Else}
    !insertmacro IntegrationFailed "$(ShortcutWriteFailed) ${LINK}"
  ${EndIf}
!macroend

!macro RemoveOwnedShortcut PREFIX FIELD LINK TARGET
  !insertmacro CheckShortcutOwnership "${PREFIX}" "${FIELD}" "${LINK}" "${TARGET}"
  ${If} $ShortcutMatches == 1
    ClearErrors
    Delete "${LINK}"
    ${If} ${Errors}
      !insertmacro IntegrationFailed "$(ShortcutWriteFailed) ${LINK}"
    ${Else}
      StrCpy $Attributes -1
    ${EndIf}
  ${EndIf}
  ${If} $Attributes == -1
  ${AndIf} $R2 == $Candidate
    DeleteINIStr "${MARKER}" "Links" "${FIELD}"
  ${EndIf}
  ClearErrors
!macroend

!ifdef LEGACY_PAYLOAD_LAYOUT
!macro RemoveLegacyShortcuts PREFIX
  ${If} $StartMenuFolder != ""
    !insertmacro RemoveOwnedShortcut "${PREFIX}" "StartMenu" "$StartMenuFolder\${LEGACY_PRODUCT_TITLE}.lnk" "$INSTDIR\GIFA-CSharp.exe"
    !insertmacro RemoveOwnedShortcut "${PREFIX}" "Uninstall" "$StartMenuFolder\Uninstall ${LEGACY_PRODUCT_TITLE}.lnk" "${UNINSTALLER}"
  ${EndIf}
  ${If} $DesktopFolder != ""
    !insertmacro RemoveOwnedShortcut "${PREFIX}" "Desktop" "$DesktopFolder\${LEGACY_PRODUCT_TITLE}.lnk" "$INSTDIR\GIFA-CSharp.exe"
  ${EndIf}
!macroend
!endif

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
  Call CheckDestinationWritable

  ClearErrors
  StrCpy $InstallStep "$(InstallDirectoryStep)$\r$\n$INSTDIR"
  SetOutPath "$INSTDIR"
  IfErrors install_failed
  StrCpy $InstallStep "$(InstallMetadataStep)$\r$\n${MARKER}"
!ifdef LEGACY_PAYLOAD_LAYOUT
  ${If} $RenameUpgrade == 1
    WriteINIStr "${MARKER}" "GIFA" "RenamedFrom" "${LEGACY_PAYLOAD_LAYOUT}"
    IfErrors install_failed
  ${EndIf}
!endif
  WriteINIStr "${MARKER}" "GIFA" "Product" "${PRODUCT_ID}"
  WriteINIStr "${MARKER}" "GIFA" "InstallLocation" "$INSTDIR"
  WriteINIStr "${MARKER}" "GIFA" "PayloadLayout" "${PAYLOAD_LAYOUT}"
  IfErrors install_failed
  StrCpy $InstallStep "$(InstallMetadataStep)$\r$\n${UNINSTALLER}"
  WriteUninstaller "${UNINSTALLER}"
  IfErrors install_failed

  SetOverwrite on
  !insertmacro InstallPayload
  StrCpy $InstallStep "$(InstallDirectoryStep)$\r$\n$INSTDIR"
  SetOutPath "$INSTDIR"
  IfErrors install_failed

  StrCpy $IntegrationWarning 0
!ifdef LEGACY_PAYLOAD_LAYOUT
  ${If} $RenameUpgrade != 0
    !insertmacro RemoveLegacyShortcuts ""
    ClearErrors
    !insertmacro DeleteLegacyPayload install_failed
  ${EndIf}
!endif
  Call InstallShortcuts
  Call RegisterWithWindows
  ${If} $IntegrationWarning == 1
    DetailPrint "$(IntegrationWarningText)"
    MessageBox MB_OK|MB_ICONEXCLAMATION "$(IntegrationWarningText)" /SD IDOK
  ${EndIf}
  Call OfferWebView2
  Goto install_done
install_failed:
  !insertmacro Fail 5 "$(InstallFailed)"
install_done:
SectionEnd

!insertmacro MUI_FUNCTION_DESCRIPTION_BEGIN
  !insertmacro MUI_DESCRIPTION_TEXT ${SEC_CORE} "$(CoreDescription)"
  !insertmacro MUI_DESCRIPTION_TEXT ${SEC_DESKTOP} "$(DesktopDescription)"
!insertmacro MUI_FUNCTION_DESCRIPTION_END

Function InstallShortcuts
  ${If} $StartMenuFolder != ""
!ifdef TEST_ROOT
    CreateDirectory "$StartMenuFolder"
!endif
    !insertmacro CreateOwnedShortcut "StartMenu" "${MAIN_LINK}" "${APP_EXE}" '${APP_ARGS}'
    !insertmacro CreateOwnedShortcut "Uninstall" "${REMOVE_LINK}" "${UNINSTALLER}" ''
  ${Else}
    !insertmacro IntegrationFailed "$(ShortcutFolderUnavailable)"
  ${EndIf}
  ${If} $WantsDesktopLink == 1
    ${If} $DesktopFolder != ""
!ifdef TEST_ROOT
      CreateDirectory "$DesktopFolder"
!endif
      !insertmacro CreateOwnedShortcut "Desktop" "${DESKTOP_LINK}" "${APP_EXE}" '${APP_ARGS}'
    ${Else}
      !insertmacro IntegrationFailed "$(ShortcutFolderUnavailable)"
    ${EndIf}
  ${ElseIf} $DesktopFolder != ""
    !insertmacro RemoveOwnedShortcut "" "Desktop" "${DESKTOP_LINK}" "${APP_EXE}"
  ${EndIf}
  StrCpy $HadDesktopLink 0
  ${If} $DesktopFolder != ""
    !insertmacro CheckShortcutOwnership "" "Desktop" "${DESKTOP_LINK}" "${APP_EXE}"
    ${If} $ShortcutMatches == 1
      StrCpy $HadDesktopLink 1
    ${EndIf}
  ${EndIf}
FunctionEnd

Function RegisterWithWindows
  ClearErrors
!ifdef TEST_ROOT
  WriteINIStr "${TEST_REGISTRATION}" "GIFA" "InstallIdentity" "${PRODUCT_ID}"
  WriteINIStr "${TEST_REGISTRATION}" "GIFA" "InstallLocation" "$INSTDIR"
  WriteINIStr "${TEST_REGISTRATION}" "GIFA" "PayloadLayout" "${PAYLOAD_LAYOUT}"
  WriteINIStr "${TEST_REGISTRATION}" "GIFA" "DisplayVersion" "${VERSION_LABEL}"
  WriteINIStr "${TEST_REGISTRATION}" "GIFA" "DesktopShortcut" "$HadDesktopLink"
!else
  WriteRegStr HKCU "${ARP_KEY}" "InstallIdentity" "${PRODUCT_ID}"
  WriteRegStr HKCU "${ARP_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${ARP_KEY}" "PayloadLayout" "${PAYLOAD_LAYOUT}"
  WriteRegStr HKCU "${ARP_KEY}" "DisplayName" "${PRODUCT_TITLE}"
  WriteRegStr HKCU "${ARP_KEY}" "DisplayVersion" "${VERSION_LABEL}"
  WriteRegStr HKCU "${ARP_KEY}" "Publisher" "FinalLawer"
  WriteRegStr HKCU "${ARP_KEY}" "DisplayIcon" "${APP_EXE},0"
  WriteRegStr HKCU "${ARP_KEY}" "UninstallString" '"${UNINSTALLER}"'
  WriteRegStr HKCU "${ARP_KEY}" "QuietUninstallString" '"${UNINSTALLER}" /S'
  WriteRegDWORD HKCU "${ARP_KEY}" "NoModify" 1
  WriteRegDWORD HKCU "${ARP_KEY}" "NoRepair" 1
  WriteRegDWORD HKCU "${ARP_KEY}" "EstimatedSize" ${PAYLOAD_SIZE_KB}
  WriteRegDWORD HKCU "${ARP_KEY}" "DesktopShortcut" $HadDesktopLink
!endif
  ${If} ${Errors}
    !insertmacro IntegrationFailed "$(RegistrationWriteFailed)"
!ifdef LEGACY_PAYLOAD_LAYOUT
  ${ElseIf} $RenameUpgrade != 0
    DeleteINIStr "${MARKER}" "GIFA" "RenamedFrom"
    ClearErrors
!endif
  ${EndIf}
FunctionEnd

Section "Uninstall"
  Call un.RequireOwner
  !insertmacro CheckPayload un.
!ifdef LEGACY_PAYLOAD_LAYOUT
  ${If} $RenameUpgrade == 2
    !insertmacro CheckLegacyPayload "un."
  ${EndIf}
!endif
  ${GetParent} "$INSTDIR" $0
  StrLen $1 $0
  ${If} $1 == 2
    StrCpy $0 "$0\"
  ${EndIf}
  ClearErrors
  SetOutPath "$0"
  IfErrors uninstall_failed
  StrCpy $IntegrationWarning 0
!ifdef LEGACY_PAYLOAD_LAYOUT
  ${If} $RenameUpgrade == 2
    !insertmacro RemoveLegacyShortcuts "un."
    ClearErrors
    !insertmacro DeleteLegacyPayload uninstall_failed
  ${EndIf}
!endif
  ${If} $StartMenuFolder != ""
    !insertmacro RemoveOwnedShortcut un. "StartMenu" "${MAIN_LINK}" "${APP_EXE}"
    !insertmacro RemoveOwnedShortcut un. "Uninstall" "${REMOVE_LINK}" "${UNINSTALLER}"
  ${EndIf}
  ${If} $DesktopFolder != ""
    !insertmacro RemoveOwnedShortcut un. "Desktop" "${DESKTOP_LINK}" "${APP_EXE}"
  ${EndIf}
  ${If} $IntegrationWarning == 1
    Goto uninstall_failed
  ${EndIf}
  !insertmacro DeletePayload
  ${If} $OwnRegistration == 1
!ifdef TEST_ROOT
    Delete "${TEST_REGISTRATION}"
!else
    DeleteRegKey HKCU "${ARP_KEY}"
!endif
    IfErrors uninstall_failed
  ${EndIf}
  Delete "${UNINSTALLER}"
  IfErrors uninstall_failed
  Delete "${MARKER}"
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
!ifndef TEST_ROOT
  ${If} $LOCALAPPDATA == ""
    !insertmacro Fail 2 "$(InvalidInstallDir)"
  ${EndIf}
!endif
  Call ${PREFIX}LockSetup
  StrCpy $StartMenuFolder "${START_MENU}"
  StrCpy $DesktopFolder "${DESKTOP_FOLDER}"
  StrCpy $0 "$StartMenuFolder" 2 1
  StrLen $1 "$StartMenuFolder"
  ${If} $0 != ":\"
  ${OrIf} $1 <= 3
    StrCpy $StartMenuFolder ""
  ${EndIf}
  StrCpy $0 "$DesktopFolder" 2 1
  StrLen $1 "$DesktopFolder"
  ${If} $0 != ":\"
  ${OrIf} $1 <= 3
    StrCpy $DesktopFolder ""
  ${EndIf}
FunctionEnd

Function ${PREFIX}LockSetup
  StrCpy $2 0
  ${Do}
    System::Call 'kernel32::CreateMutexW(p 0, i 0, w "Local\${PRODUCT_ID}-NSIS") p.r0 ?e'
    Pop $1
    ${If} $0 == 0
      !insertmacro Fail 4 "$(SetupBusy)"
    ${EndIf}
    ${If} $1 != 183
      StrCpy $SetupMutex $0
      Return
    ${EndIf}
    System::Call 'kernel32::CloseHandle(p r0)'
    ${If} $ElevationResumed != 1
    ${OrIf} $2 >= 20
      !insertmacro Fail 4 "$(SetupBusy)"
    ${EndIf}
    IntOp $2 $2 + 1
    Sleep 100
  ${Loop}
FunctionEnd

Function ${PREFIX}CheckProgramRoot
  StrCpy $0 "$INSTDIR" 2 1
  ${If} $0 != ":\"
    !insertmacro Fail 2 "$(InvalidInstallDir)"
  ${EndIf}
  System::Call 'kernel32::GetFullPathNameW(w "$INSTDIR", i ${NSIS_MAX_STRLEN}, w .r1, p 0) i.r0'
  ${If} $0 <= 3
  ${OrIf} $0 >= ${NSIS_MAX_STRLEN}
    !insertmacro Fail 2 "$(InvalidInstallDir)"
  ${EndIf}
  StrCpy $INSTDIR $1
  ${Do}
    StrCpy $0 "$INSTDIR" 1 -1
    ${If} $0 != "\"
      ${ExitDo}
    ${EndIf}
    StrCpy $INSTDIR "$INSTDIR" -1
  ${Loop}
  StrLen $0 "$INSTDIR"
  ${If} $0 <= 3
    !insertmacro Fail 2 "$(InvalidInstallDir)"
  ${EndIf}
  StrCpy $0 "$INSTDIR" 3
  System::Call 'kernel32::GetDriveTypeW(w r0) i.r1'
  ${If} $1 != 2
  ${AndIf} $1 != 3
    !insertmacro Fail 2 "$(InvalidInstallDir)"
  ${EndIf}
!ifdef TEST_ROOT
  StrLen $0 "${TEST_ROOT}\"
  StrCpy $1 "$INSTDIR" $0
  ${If} $1 != "${TEST_ROOT}\"
    !insertmacro Fail 2 "$(InvalidInstallDir)"
  ${EndIf}
  !insertmacro CheckShortcut "${PREFIX}" "${TEST_REGISTRATION}"
!endif
  StrLen $0 "${PROFILE_DIR}\"
  StrCpy $1 "$INSTDIR\" $0
  ${If} $1 == "${PROFILE_DIR}\"
    !insertmacro Fail 2 "$(ProfileInstallDir)"
  ${EndIf}
  StrCpy $WritableParent ""
  StrCpy $AncestorDir "$INSTDIR"
  ${Do}
    !insertmacro CheckDirectory "${PREFIX}" "$AncestorDir"
    ${If} $WritableParent == ""
    ${AndIf} $Attributes != -1
      StrCpy $WritableParent "$AncestorDir"
    ${EndIf}
    ${If} ${FileExists} "$AncestorDir\.gifa-csharp-data"
      !insertmacro Fail 2 "$(ProfileInstallDir)"
    ${EndIf}
    StrLen $0 "$AncestorDir"
    ${If} $0 <= 3
      ${ExitDo}
    ${EndIf}
    ${GetParent} "$AncestorDir" $AncestorDir
    StrLen $0 "$AncestorDir"
    ${If} $0 == 2
      StrCpy $AncestorDir "$AncestorDir\"
    ${EndIf}
  ${Loop}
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
  System::Call 'kernel32::CreateFileW(w "$Candidate", i 0x40010000, i 7, p 0, i 3, i 0x80, p 0) p.r0 ?e'
  Pop $DirectoryError
  ${If} $0 == -1
    ${If} $DirectoryError == 5
!ifndef TEST_VARIANT
  !if "${PREFIX}" == ""
      Call OfferElevationRetry
  !endif
!endif
      !insertmacro Fail 5 "$(FileAccessDenied)"
    ${EndIf}
    !insertmacro Fail 4 "$(FileBusy)"
  ${EndIf}
  System::Call 'kernel32::CloseHandle(p r0)'
FunctionEnd

Function ${PREFIX}GetShortcutAttributes
  StrCpy $Attributes -2
  ${GetParent} "$Candidate" $R4
  System::Call 'kernel32::GetFileAttributesW(w "$R4") i.r0'
  ${If} $0 == -1
    Return
  ${EndIf}
  IntOp $0 $0 & 0x410
  ${If} $0 != 16
    Return
  ${EndIf}
  System::Call 'kernel32::GetFileAttributesW(w "$Candidate") i.r0 ?e'
  Pop $1
  ${If} $0 == -1
    ${If} $1 == 2
    ${OrIf} $1 == 3
      StrCpy $Attributes -1
    ${EndIf}
  ${Else}
    IntOp $0 $0 & 0x410
    ${If} $0 == 0
      StrCpy $Attributes 0
    ${EndIf}
  ${EndIf}
FunctionEnd

Function ${PREFIX}ShortcutTargetMatches
  StrCpy $ShortcutMatches 0
  System::Call 'ole32::CoInitialize(p 0) i.r0'
  ${If} $0 < 0
    Return
  ${EndIf}
  System::Call 'ole32::CoCreateInstance(g "{00021401-0000-0000-C000-000000000046}", p 0, i 1, g "{000214F9-0000-0000-C000-000000000046}", *p .r2) i.r1'
  ${If} $1 == 0
    System::Call '$2->0(g "{0000010B-0000-0000-C000-000000000046}", *p .r3) i.r1'
    ${If} $1 == 0
      System::Call '$3->5(w "$Candidate", i 0) i.r1'
      ${If} $1 == 0
        System::Call '$2->3(w .r4, i ${NSIS_MAX_STRLEN}, p 0, i 4) i.r1'
        ${If} $1 == 0
          ${If} $4 != $ShortcutTarget
            ExpandEnvStrings $4 $4
          ${EndIf}
          ${If} $4 == $ShortcutTarget
            StrCpy $ShortcutMatches 1
          ${EndIf}
        ${EndIf}
      ${EndIf}
      System::Call '$3->2() i'
    ${EndIf}
    System::Call '$2->2() i'
  ${EndIf}
  System::Call 'ole32::CoUninitialize()'
FunctionEnd

Function ${PREFIX}ReadRegistration
  StrCpy $HasRegistration 0
  StrCpy $RegisteredDir ""
  StrCpy $RecordedProduct ""
  StrCpy $RecordedLayout ""
!ifdef TEST_ROOT
  ${If} ${FileExists} "${TEST_REGISTRATION}"
    StrCpy $HasRegistration 1
  ${EndIf}
!else
  System::Call 'advapi32::RegOpenKeyExW(p 0x80000001, w "${ARP_KEY}", i 0, i 0x101, *p .r2) i.r0'
  ${If} $0 == 0
    System::Call 'advapi32::RegCloseKey(p r2)'
    StrCpy $HasRegistration 1
  ${ElseIf} $0 != 2
  ${AndIf} $0 != 3
    !insertmacro Fail 2 "$(RegistrationReadFailed)"
  ${EndIf}
!endif
  ${If} $HasRegistration == 1
    !insertmacro ReadInstallProperty Str $RecordedProduct "InstallIdentity"
    !insertmacro ReadInstallProperty Str $RegisteredDir "InstallLocation"
    !insertmacro ReadInstallProperty Str $RecordedLayout "PayloadLayout"
  ${EndIf}
FunctionEnd

Function ${PREFIX}RequireOwner
  Call ${PREFIX}CheckProgramRoot
  !insertmacro CheckFile "${PREFIX}" "${MARKER}"
  Call ${PREFIX}ReadRegistration
  ReadINIStr $0 "${MARKER}" "GIFA" "Product"
  ${If} $0 != "${PRODUCT_ID}"
    !insertmacro Fail 2 "$(ForeignInstall)"
  ${EndIf}
  StrCpy $OwnRegistration 0
!ifdef LEGACY_PAYLOAD_LAYOUT
  StrCpy $RenameUpgrade 0
!endif
  ${If} $HasRegistration == 1
    ${If} $RecordedProduct != "${PRODUCT_ID}"
      !insertmacro Fail 2 "$(ForeignInstall)"
    ${EndIf}
    ${If} $RegisteredDir != ""
    ${AndIf} $RegisteredDir != $INSTDIR
      !insertmacro Fail 2 "$(DifferentInstallDir)"
    ${EndIf}
    ${If} $RegisteredDir == $INSTDIR
      StrCpy $OwnRegistration 1
    ${EndIf}
  ${EndIf}
  ReadINIStr $0 "${MARKER}" "GIFA" "InstallLocation"
  ReadINIStr $1 "${MARKER}" "GIFA" "PayloadLayout"
!ifdef LEGACY_PAYLOAD_LAYOUT
  ${If} $0 == $INSTDIR
    StrCpy $2 0
    ${If} $HasRegistration == 0
      StrCpy $2 1
    ${ElseIf} $OwnRegistration == 1
    ${AndIf} $RecordedLayout == "${LEGACY_PAYLOAD_LAYOUT}"
      StrCpy $2 1
    ${EndIf}
    ${If} $2 == 1
!if "${PREFIX}" == ""
      ${If} $1 == "${LEGACY_PAYLOAD_LAYOUT}"
        StrCpy $RenameUpgrade 1
        Return
      ${EndIf}
!endif
      ${If} $1 == "${PAYLOAD_LAYOUT}"
        ReadINIStr $2 "${MARKER}" "GIFA" "RenamedFrom"
        ${If} $2 == "${LEGACY_PAYLOAD_LAYOUT}"
          StrCpy $RenameUpgrade 2
          Return
        ${EndIf}
      ${EndIf}
    ${EndIf}
  ${EndIf}
!endif
!if "${PREFIX}" == ""
!ifdef PREVIOUS_PAYLOAD_LAYOUT
  ${If} $0 == $INSTDIR
    ${If} $HasRegistration == 0
    ${AndIf} $1 == "${PREVIOUS_PAYLOAD_LAYOUT}"
      Return
    ${EndIf}
    ${If} $OwnRegistration == 1
    ${AndIf} $RecordedLayout == "${PREVIOUS_PAYLOAD_LAYOUT}"
      ${If} $1 == "${PREVIOUS_PAYLOAD_LAYOUT}"
      ${OrIf} $1 == "${PAYLOAD_LAYOUT}"
        Return
      ${EndIf}
    ${EndIf}
  ${EndIf}
!endif
!endif
  ${If} $RecordedLayout != ""
  ${AndIf} $RecordedLayout != "${PAYLOAD_LAYOUT}"
    !insertmacro Fail 2 "$(DifferentLayout)"
  ${EndIf}
  ${If} $0 == ""
  ${AndIf} $1 == ""
  ${AndIf} $OwnRegistration == 1
  ${AndIf} $RecordedLayout == "${PAYLOAD_LAYOUT}"
    Return
  ${EndIf}
  ${If} $0 != $INSTDIR
    !insertmacro Fail 2 "$(ForeignInstall)"
  ${EndIf}
  ${If} $1 != "${PAYLOAD_LAYOUT}"
    !insertmacro Fail 2 "$(DifferentLayout)"
  ${EndIf}
FunctionEnd
!macroend

!insertmacro CommonFunctions ""
!insertmacro CommonFunctions "un."

Function .onInit
  StrCpy $ElevationResumed 0
  ${GetParameters} $R0
!ifndef TEST_VARIANT
  Call ValidateElevationResume
!endif
  Call Initialize
  ${If} $ElevationResumed != 1
    ${If} $INSTDIR == ""
      StrCpy $INSTDIR "${DEFAULT_INSTDIR}"
    ${EndIf}
    !insertmacro ReadInstallProperty Str $RegisteredDir "InstallLocation"
    ${If} $RegisteredDir != ""
    ${AndIf} $INSTDIR == "${DEFAULT_INSTDIR}"
      StrCpy $INSTDIR "$RegisteredDir"
    ${EndIf}
  ${EndIf}
  !insertmacro ReadInstallProperty DWORD $HadDesktopLink "DesktopShortcut"
  ${If} $HadDesktopLink == 1
    !insertmacro SelectSection ${SEC_DESKTOP}
  ${EndIf}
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

Function VerifyDirectoryPage
  StrCpy $OnDirectoryPage 1
  Call ValidateInstall
  Call CheckDestinationWritable
  StrCpy $OnDirectoryPage 0
FunctionEnd

Function CheckDestinationWritable
  ${If} $WritableParent == ""
    StrCpy $DirectoryError 3
    Goto write_probe_failed
  ${EndIf}
  System::Call 'ole32::CoCreateGuid(g .r0) i.r1'
  ${If} $1 != 0
    StrCpy $DirectoryError $1
    Goto write_probe_failed
  ${EndIf}
  StrCpy $WriteProbeDir "$WritableParent"
  StrCpy $1 "$WriteProbeDir" 1 -1
  ${If} $1 != "\"
    StrCpy $WriteProbeDir "$WriteProbeDir\"
  ${EndIf}
  StrCpy $WriteProbeDir "$WriteProbeDir.gifa-setup-check-$0"
  System::Call 'kernel32::CreateDirectoryW(w "$WriteProbeDir", p 0) i.r0 ?e'
  Pop $DirectoryError
  ${If} $0 == 0
    Goto write_access_failed
  ${EndIf}
  System::Call 'kernel32::CreateFileW(w "$WriteProbeDir\write-test.tmp", i 0x40010000, i 7, p 0, i 1, i 0x04000100, p 0) p.r0 ?e'
  Pop $DirectoryError
  ${If} $0 == -1
    System::Call 'kernel32::RemoveDirectoryW(w "$WriteProbeDir") i'
    Goto write_access_failed
  ${EndIf}
  System::Call 'kernel32::CloseHandle(p r0)'
  System::Call 'kernel32::RemoveDirectoryW(w "$WriteProbeDir") i.r0 ?e'
  Pop $DirectoryError
  ${If} $0 == 0
    Goto write_probe_failed
  ${EndIf}
  ClearErrors
  Return

write_access_failed:
!ifndef TEST_VARIANT
  Call OfferElevationRetry
!endif
write_probe_failed:
  !insertmacro Fail 5 "$(InstallDirNotWritable)"
FunctionEnd

Function RequirePortableFile
  Call CheckRegularFile
  ${If} $Attributes == -1
    !insertmacro Fail 2 "$(ForeignInstall)"
  ${EndIf}
  StrCpy $7 0
  System::Call 'version::GetFileVersionInfoSizeW(w "$Candidate", *i .r0) i.r1'
  ${If} $1 > 0
    System::Alloc $1
    Pop $2
    ${If} $2 != 0
      System::Call 'version::GetFileVersionInfoW(w "$Candidate", i 0, i r1, p r2) i.r0'
      ${If} $0 != 0
        System::Call 'version::VerQueryValueW(p r2, w "\VarFileInfo\Translation", *p .r3, *i .r4) i.r0'
        ${If} $0 != 0
        ${AndIf} $4 >= 4
          System::Call '*$3(&i2 .r5, &i2 .r6)'
          IntFmt $5 "%04x" $5
          IntFmt $6 "%04x" $6
          System::Call 'version::VerQueryValueW(p r2, w "\StringFileInfo\$5$6\ProductName", *p .r3, *i .r4) i.r0'
          ${If} $0 != 0
            System::Call 'kernel32::lstrcpynW(w .r0, p r3, i ${NSIS_MAX_STRLEN}) p'
            ${If} $0 == "GIFA"
              System::Call 'version::VerQueryValueW(p r2, w "\StringFileInfo\$5$6\OriginalFilename", *p .r3, *i .r4) i.r0'
              ${If} $0 != 0
                System::Call 'kernel32::lstrcpynW(w .r0, p r3, i ${NSIS_MAX_STRLEN}) p'
                ${If} $0 == "GIFA.dll"
                  StrCpy $7 1
                ${EndIf}
              ${EndIf}
            ${EndIf}
          ${EndIf}
        ${EndIf}
      ${EndIf}
      System::Free $2
    ${EndIf}
  ${EndIf}
  ${If} $7 != 1
    !insertmacro Fail 2 "$(ForeignInstall)"
  ${EndIf}
FunctionEnd

Function RequirePortablePayload
  !insertmacro CheckShortcut "" "${UNINSTALLER}"
  ${If} $Attributes != -1
    !insertmacro Fail 2 "$(RenamePathOccupied)"
  ${EndIf}
  !insertmacro CheckDirectory "" "$INSTDIR\runtime"
  StrCpy $Candidate "${APP_EXE}"
  Call RequirePortableFile
  StrCpy $Candidate "$INSTDIR\runtime\GIFA.dll"
  Call RequirePortableFile
FunctionEnd

Function ValidateInstall
  StrCpy $ExistingInstall 0
!ifdef LEGACY_PAYLOAD_LAYOUT
  StrCpy $RenameUpgrade 0
!endif
  Call CheckProgramRoot
  StrCpy $R3 $Attributes
  Call ReadRegistration
  ${If} $RegisteredDir != ""
  ${AndIf} $RegisteredDir != $INSTDIR
    !insertmacro Fail 2 "$(DifferentInstallDir)"
  ${EndIf}
  !insertmacro CheckFile "" "${MARKER}"
  StrCpy $R2 0
  ${If} $Attributes != -1
    ReadINIStr $0 "${MARKER}" "GIFA" "Product"
    ReadINIStr $1 "${MARKER}" "GIFA" "InstallLocation"
    ReadINIStr $2 "${MARKER}" "GIFA" "PayloadLayout"
    ${If} $0 == "${PRODUCT_ID}"
    ${AndIf} $1 == ""
    ${AndIf} $2 == ""
    ${AndIf} $HasRegistration == 0
      StrCpy $R2 1
    ${Else}
      StrCpy $ExistingInstall 1
    ${EndIf}
  ${ElseIf} $HasRegistration == 1
    !insertmacro Fail 2 "$(ForeignInstall)"
  ${EndIf}
  ${If} $ExistingInstall == 1
    Call RequireOwner
  ${ElseIf} $R3 != -1
    ClearErrors
    FindFirst $R0 $R1 "$INSTDIR\*"
    ${If} ${Errors}
      !insertmacro Fail 2 "$(ForeignInstall)"
    ${EndIf}
    ${Do}
      ${If} $R1 != "."
      ${AndIf} $R1 != ".."
        ${If} $R2 != 1
          FindClose $R0
          Call RequirePortablePayload
          Goto check_payload
        ${ElseIf} $R1 != ".gifa-csharp-install.ini"
        ${AndIf} $R1 != "Uninstall.exe"
          FindClose $R0
          !insertmacro Fail 2 "$(ForeignInstall)"
        ${EndIf}
      ${EndIf}
      FindNext $R0 $R1
      ${If} ${Errors}
        ${ExitDo}
      ${EndIf}
    ${Loop}
    FindClose $R0
  ${EndIf}
check_payload:
  !insertmacro CheckFile "" "${UNINSTALLER}"
!ifdef LEGACY_PAYLOAD_LAYOUT
  ${If} $RenameUpgrade == 1
    ${If} $Attributes == -1
      !insertmacro Fail 2 "$(DifferentLayout)"
    ${EndIf}
    !insertmacro CheckRenamedTargets
  ${EndIf}
  ${If} $RenameUpgrade != 0
    !insertmacro CheckLegacyPayload ""
  ${EndIf}
!endif
  !insertmacro CheckPayload ""
FunctionEnd

!ifndef TEST_VARIANT
  !include "${__FILEDIR__}\Elevation.nsh"
!endif
!include "${__FILEDIR__}\WebView2.nsh"
