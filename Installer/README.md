# GIFA Windows x64 installer

From the repository root in a Windows PowerShell host that permits local build scripts:

```powershell
.\Build-Installer.ps1 -Output 'D:\release\gifa-setup'
.\Build-Installer.ps1 -PortablePayload 'D:\release\fresh-portable' -Output 'D:\release\gifa-test' -TestVariant
```

The output directory must be new. By default it is `..\GIFA-artifacts\installer` (`installer-test` for the test variant). Without `-PortablePayload`, the script calls `Build.ps1 -Publish -Portable -Output <new scratch directory>`. Use `-PortablePayload` only with a trusted, fresh x64 portable publish of the matching version. The output is `GIFA-<version>-win-x64-Setup.exe` or `GIFA-<version>-win-x64-InstallerTest.exe` for the test variant, with a SHA-256 sidecar. No code-signing certificate is configured by this build.

The script uses a local copy of `nsis-3.0.4.1.7z` from the electron-builder cache, a copy supplied by `-NsisArchive`, or the [pinned release archive](https://github.com/electron-userland/electron-builder-binaries/releases/tag/nsis-3.0.4.1). All three are checked against the SHA-256 pinned by [electron-builder 26.18.0](https://github.com/electron-userland/electron-builder/blob/v26.18.0/packages/app-builder-lib/src/toolsets/windows.ts). The script extracts the verified copy with Windows `tar.exe` and runs its `Bin\makensis.exe` from the repository root. It does not install a compiler or change execution policy.

## Install and uninstall

Production installs for the current user. The location page defaults to `%LOCALAPPDATA%\Programs\GIFA` on a first install; you can browse to or type a new or empty folder on a writable local drive. Drive roots, junctions, and user-data directories are not install destinations. The Start Menu entries are `GIFA` and `Uninstall GIFA`; a `GIFA` desktop shortcut is optional. The existing `GIFA-CSharp` Windows uninstall key and `%LOCALAPPDATA%\GIFA-CSharp` profile stay in use. Installation and removal do not launch the app, change that profile, or touch the separate 原神跟跑助手 (Electron) edition.

Open Setup normally. Before copying program files, it checks write access in the selected folder or its nearest existing parent. If Windows denies access while selecting the folder, Setup can ask for administrator approval and retry in the same location with the same shortcut choice. The retry must use the same Windows account; if you decline or cancel approval, you can choose another folder without restarting. Unattended Setup does not prompt for elevation. Setup does not change folder permissions, and the installed app still starts without administrator rights by default.

The installer defaults to the Windows-registered folder on upgrade and updates it in place if the app is closed and the packaged file list is unchanged. An exception covers the previous `GIFA C#` installer when the recorded layout matches the known package and the only packaged path changes are the four renamed application files. Setup requires the previous local record to match the edition and program folder and, if a Windows registration exists, requires it to match as well. If the old install was not registered, select its program folder manually. Setup will not overwrite an existing file at a newly renamed path. It removes the four superseded program files and replaces only shortcuts that belong to this installation.

To change the installation folder or install a different file layout, uninstall the previous version normally before running Setup again. The uninstaller uses the recorded program location and removes only known packaged files and this installer's entries. It preserves user data, unrelated files, and the shared WebView2 Runtime.

If Windows does not allow an uninstall entry or shortcut to be created, Setup reports a warning after installing the program. Open the selected folder and run `GIFA.exe` to launch or `Uninstall.exe` to remove it. If the installer was unable to register the location with Windows, choose the same folder when reinstalling. An unrelated shortcut is not replaced or removed.

The installer checks the current user and machine registry views for [WebView2 Evergreen](https://learn.microsoft.com/microsoft-edge/webview2/concepts/distribution#detect-if-a-webview2-runtime-is-already-installed). If missing, an interactive production install offers Microsoft's online bootstrapper; silent production setup attempts it without prompting. Setup requires a valid Microsoft Authenticode signature, then checks that the runtime is registered. If the attempt fails, the machine is offline, or Setup was launched elevated, download Microsoft's [Evergreen Standalone Installer (x64)](https://developer.microsoft.com/microsoft-edge/webview2/#download) on a connected PC, install it on the target PC, and rerun Setup. Setup does not lay down app files without the prerequisite.

## Isolated validation

The test variant uses `%LOCALAPPDATA%\Programs\GIFA-CSharp-InstallerTest`, separate `GIFA (Installer Test)` shortcuts, and the separate `GIFA-CSharp-InstallerTest` HKCU uninstall key. It only uses an already installed Evergreen Runtime. Its shortcuts pass `--data-dir "%LOCALAPPDATA%\GIFA-CSharp-InstallerTest"`; if manually running the test executable, pass an explicit isolated data directory as well. No installer creates or deletes either profile.

For isolated environments, `-TestVariant -TestRoot '<empty test directory>'` places the test program, profile, shortcuts and registration fixture under an existing empty directory. It exercises payload installation and removal without writing the registry. This option cannot be used when compiling production Setup.

Run Setup with `/S` for unattended installation, `/S /DESKTOP` to select the desktop shortcut, or `/S /NODESKTOP` to clear it. To specify a custom folder for a first silent install, add `/D=D:\Apps\GIFA` as the last argument, without quotes. With `-TestRoot`, the custom test destination must remain within that test directory. Start the installed `Uninstall.exe` with `/S` for unattended removal; wait for the uninstaller process tree to exit before checking results. Installer exit codes are `0` when program files are installed (including optional Windows integration warnings), `2` for unsupported platform/path/ownership or incompatible layout, `3` for missing WebView2, `4` for a setup in progress or files in use, and `5` if required files could not be written or removed.
