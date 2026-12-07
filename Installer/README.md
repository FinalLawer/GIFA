# GIFA C# Windows x64 installer

From the C# repository root in a Windows PowerShell host that permits local build scripts:

```powershell
.\Build-Installer.ps1 -Output 'D:\release\gifa-csharp-setup'
.\Build-Installer.ps1 -PortablePayload 'D:\release\fresh-portable' -Output 'D:\release\gifa-csharp-test' -TestVariant
```

The output directory must be new. By default it is `..\GIFA-CSharp-artifacts\installer` (`installer-test` for the test variant). Without `-PortablePayload`, the script calls `Build.ps1 -Publish -Portable -Output <new scratch directory>`. Use `-PortablePayload` only with a trusted, fresh x64 portable publish of the matching version. The output is `GIFA-CSharp-<version>-win-x64-Setup.exe` with a SHA-256 sidecar; the test artifact ends in `-InstallerTest.exe` instead. No code-signing certificate is configured by this build.

The script uses a local copy of `nsis-3.0.4.1.7z` from the electron-builder cache, a copy supplied by `-NsisArchive`, or the [pinned release archive](https://github.com/electron-userland/electron-builder-binaries/releases/tag/nsis-3.0.4.1). All three are checked against the SHA-256 pinned by [electron-builder 26.18.0](https://github.com/electron-userland/electron-builder/blob/v26.18.0/packages/app-builder-lib/src/toolsets/windows.ts). The script extracts the verified copy with Windows `tar.exe` and runs its `Bin\makensis.exe` from the C# repository root. It does not install a compiler or change execution policy.

## Install and uninstall

Production installs for the current user at `%LOCALAPPDATA%\Programs\GIFA-CSharp`. The Start Menu entries are `GIFA C#` and `Uninstall GIFA C#`; a desktop shortcut is optional. Installation and removal do not launch the app, change its `%LOCALAPPDATA%\GIFA-CSharp` profile, or touch the Electron edition. The installer updates an owned, closed installation in place when the packaged file list is unchanged. If the file list changes, uninstall the previous version normally before installing the new one. The uninstaller removes only known packaged files and this installer's entries. It does not recursively remove the install directory or remove the shared WebView2 Runtime.

The installer checks the current user and machine registry views for [WebView2 Evergreen](https://learn.microsoft.com/microsoft-edge/webview2/concepts/distribution#detect-if-a-webview2-runtime-is-already-installed). If missing, an interactive production install offers Microsoft's online bootstrapper; silent production setup attempts it without prompting. Setup requires a valid Microsoft Authenticode signature, then checks that the runtime is registered. If the attempt fails, the machine is offline, or Setup was launched elevated, download Microsoft's [Evergreen Standalone Installer (x64)](https://developer.microsoft.com/microsoft-edge/webview2/#download) on a connected PC, install it on the target PC, and rerun Setup. Setup does not lay down app files without the prerequisite.

## Isolated validation

The test variant uses `%LOCALAPPDATA%\Programs\GIFA-CSharp-InstallerTest`, separate `GIFA C# (Installer Test)` shortcuts, and the separate `GIFA-CSharp-InstallerTest` HKCU uninstall key. It only uses an already installed Evergreen Runtime. Its shortcuts pass `--data-dir "%LOCALAPPDATA%\GIFA-CSharp-InstallerTest"`; if manually running the test executable, pass an explicit isolated data directory as well. No installer creates or deletes either profile.

For isolated environments, `-TestVariant -TestRoot '<empty test directory>'` places the test program, profile, shortcuts and registration fixture under an existing empty directory. It exercises payload installation and removal without writing the registry. This option cannot be used when compiling production Setup.

Run Setup with `/S` for unattended installation, `/S /DESKTOP` to select the desktop shortcut, or `/S /NODESKTOP` to clear it. Start the installed `Uninstall.exe` with `/S` for unattended removal; wait for the uninstaller process tree to exit before checking results. Do not specify a different install location. Installer exit codes are `0` on success, `2` for unsupported platform/path/ownership or incompatible layout, `3` for missing WebView2, `4` for a setup in progress or files in use, and `5` for other file/registry write failures.
