!include WordFunc.nsh
!define WEBVIEW_KEY "Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}"
!define WEBVIEW_BOOTSTRAPPER_URL "https://go.microsoft.com/fwlink/p/?LinkId=2124703"
!define WEBVIEW_MINIMUM_VERSION "102.0.1245.22"

Function CheckWebViewVersion
  StrCpy $1 0
  StrCpy $2 0
  StrCpy $3 0
  StrCpy $4 0
  ${Do}
    StrCpy $5 $0 1 $1
    ${If} $5 == ""
      ${If} $2 == 3
      ${AndIf} $3 == 1
      ${AndIf} $4 == 1
        ${VersionCompare} "$0" "${WEBVIEW_MINIMUM_VERSION}" $6
        ${If} $6 != 2
          StrCpy $WebViewFound 1
        ${EndIf}
      ${EndIf}
      Return
    ${ElseIf} $5 == "."
      ${If} $3 != 1
        Return
      ${EndIf}
      IntOp $2 $2 + 1
      StrCpy $3 0
    ${Else}
      IntFmt $6 "%d" $5
      ${If} $6 != $5
        Return
      ${EndIf}
      StrCpy $3 1
      ${If} $5 != 0
        StrCpy $4 1
      ${EndIf}
    ${EndIf}
    IntOp $1 $1 + 1
  ${Loop}
FunctionEnd

!macro ReadWebView ROOT
  ${If} $WebViewFound == 0
    ReadRegStr $0 ${ROOT} "${WEBVIEW_KEY}" "pv"
    Call CheckWebViewVersion
  ${EndIf}
!macroend

Function DetectWebView2
  StrCpy $WebViewFound 0
  SetRegView 32
  !insertmacro ReadWebView HKCU
  !insertmacro ReadWebView HKLM
  SetRegView 64
  !insertmacro ReadWebView HKCU
  !insertmacro ReadWebView HKLM
FunctionEnd

Function OfferWebView2
  Call DetectWebView2
  ${If} $WebViewFound == 1
    Return
  ${EndIf}
!ifndef TEST_VARIANT
  System::Call 'shell32::IsUserAnAdmin() i.r0'
  ${If} $0 != 0
    Goto offline
  ${EndIf}
  IfSilent download
  MessageBox MB_YESNO|MB_DEFBUTTON1|MB_ICONQUESTION "$(WebViewPrompt)" IDYES download
  Goto offline
download:
  DetailPrint "$(WebViewDownloading)"
  InitPluginsDir
  SetOutPath "$PLUGINSDIR"
  nsExec::ExecToLog '"$SYSDIR\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -NonInteractive -Command "$$ErrorActionPreference = $\'Stop$\'; $$exe = [IO.Path]::GetFullPath($\'MicrosoftEdgeWebview2Setup.exe$\'); try { Invoke-WebRequest -UseBasicParsing -TimeoutSec 60 -Uri $\'${WEBVIEW_BOOTSTRAPPER_URL}$\' -OutFile $$exe; $$sig = Get-AuthenticodeSignature -LiteralPath $$exe; if ($$sig.Status -ne $\'Valid$\' -or $$null -eq $$sig.SignerCertificate -or $$sig.SignerCertificate.GetNameInfo([Security.Cryptography.X509Certificates.X509NameType]::SimpleName,$$false) -cne $\'Microsoft Corporation$\') { throw $\'Unexpected WebView2 bootstrapper signature.$\' }; $$process = Start-Process -FilePath $$exe -ArgumentList $\'/silent$\',$\'/install$\' -WindowStyle Hidden -PassThru; if (!$$process.WaitForExit(90000)) { exit 1460 }; exit $$process.ExitCode } finally { Remove-Item -LiteralPath $$exe -Force -ErrorAction SilentlyContinue }"'
  Pop $0
  DetailPrint "WebView2 installer exit status: $0"
  Call DetectWebView2
  ${If} $WebViewFound == 1
    Return
  ${EndIf}
offline:
!endif
  DetailPrint "$(WebViewOffline)"
!ifndef TEST_VARIANT
  MessageBox MB_OK|MB_ICONINFORMATION "$(WebViewOffline)" /SD IDOK
!endif
FunctionEnd
