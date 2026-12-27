[CmdletBinding()]
param(
  [string]$Output = '',
  [string]$Dotnet = 'dotnet',
  [string]$PortablePayload = '',
  [string]$NsisArchive = '',
  [switch]$Beta,
  [switch]$TestVariant,
  [string]$TestRoot = '',
  [ValidateRange(1, 999)][int]$BetaRevision
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) { throw 'The GIFA installer must be built on Windows.' }
$Version = ([xml][IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Gifa.Desktop.csproj'))).SelectSingleNode('/Project/PropertyGroup/VersionPrefix').InnerText
if ($Version -notmatch '^\d{1,5}\.\d{1,5}\.\d{1,5}$' -or ($Version.Split('.') | Where-Object { [int]$_ -gt 65535 })) {
  throw 'The project version must be three numeric Windows version components.'
}
if ($BetaRevision -and !$Beta) { throw '-BetaRevision requires -Beta.' }
$VersionLabel = if ($BetaRevision) { "$Version-beta.$BetaRevision" } elseif ($Beta) { "$Version-beta" } else { $Version }
$Artifact = if ($TestVariant) { "GIFA-$VersionLabel-win-x64-InstallerTest.exe" } else { "GIFA-$VersionLabel-win-x64-Setup.exe" }
if (-not $Output) { $Output = Join-Path (Split-Path -Parent $PSScriptRoot) $(if ($TestVariant) { 'GIFA-artifacts\installer-test' } else { 'GIFA-artifacts\installer' }) }
$Destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
if (Test-Path -LiteralPath $Destination) { throw 'Use a new installer output directory.' }
if ($TestRoot) {
  if (!$TestVariant) { throw '-TestRoot requires -TestVariant.' }
  $TestRoot = (Resolve-Path -LiteralPath $TestRoot).ProviderPath.TrimEnd('\')
  if (!(Test-Path -LiteralPath $TestRoot -PathType Container) -or
      ((Get-Item -LiteralPath $TestRoot -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
      @(Get-ChildItem -LiteralPath $TestRoot -Force).Count -ne 0) {
    throw 'Use an existing empty directory for -TestRoot.'
  }
}

$NsisRelease = 'nsis-3.0.4.1'
$NsisHash = '9877df902530f96357d13a7a31ae2b9df67f48b11ffc9a1700a7c961574ec5fa'
$NsisUrl = "https://github.com/electron-userland/electron-builder-binaries/releases/download/$NsisRelease/$NsisRelease.7z"
$WorkDir = Join-Path ([IO.Path]::GetTempPath()) ('gifa-csharp-installer-' + [Guid]::NewGuid().ToString('N'))
if (Test-Path -LiteralPath $WorkDir) { throw 'Installer scratch directory already exists.' }

function Assert-X64Image([string]$Path) {
  $Reader = [IO.BinaryReader]::new([IO.File]::OpenRead($Path))
  try {
    if ($Reader.ReadUInt16() -ne 0x5a4d) { throw "Not a Windows executable: $Path" }
    $Reader.BaseStream.Position = 0x3c
    $Reader.BaseStream.Position = $Reader.ReadUInt32()
    if ($Reader.ReadUInt32() -ne 0x4550 -or $Reader.ReadUInt16() -ne 0x8664) { throw "Not a Windows x64 image: $Path" }
  } finally {
    $Reader.Dispose()
  }
}

function Add-PayloadEntries([string]$Directory, [string]$Relative, [Collections.Generic.List[string]]$Directories, [Collections.Generic.List[string]]$Files) {
  foreach ($Entry in (Get-ChildItem -LiteralPath $Directory -Force | Sort-Object Name)) {
    if (($Entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $Entry.Name -in @('data','WebView2','WebView2Profile','User Data','settings.json','bearing.json','.gifa-csharp-data','Cookies','Preferences','Local State') -or
        $Entry.Name -like '*.WebView2') {
      throw "Refusing to package a link or runtime profile: $($Entry.FullName)"
    }
    if ($Entry.Name -notmatch '^[A-Za-z0-9_+.-]+$' -or $Entry.Name.EndsWith('.')) { throw "Unsupported payload name: $($Entry.Name)" }
    $Name = if ($Relative) { "$Relative\$($Entry.Name)" } else { $Entry.Name }
    if ($Entry.PSIsContainer) {
      $Directories.Add($Name)
      Add-PayloadEntries $Entry.FullName $Name $Directories $Files
    } else {
      $Files.Add($Name)
    }
  }
}

function Get-PayloadLayout([string[]]$Files) {
  $Hasher = [Security.Cryptography.SHA256]::Create()
  try {
    [BitConverter]::ToString($Hasher.ComputeHash([Text.Encoding]::UTF8.GetBytes(($Files -join "`n").ToLowerInvariant()))).Replace('-','')
  } finally {
    $Hasher.Dispose()
  }
}

function Write-PayloadInclude([string]$Payload, [string]$IncludePath) {
  $LegacyNames = [ordered]@{
    'GIFA.exe' = 'GIFA-CSharp.exe'
    'runtime\GIFA.dll' = 'runtime\GIFA-CSharp.dll'
    'runtime\GIFA.deps.json' = 'runtime\GIFA-CSharp.deps.json'
    'runtime\GIFA.runtimeconfig.json' = 'runtime\GIFA-CSharp.runtimeconfig.json'
  }
  $Required = @($LegacyNames.Keys) + @('runtime\coreclr.dll', 'runtime\hostfxr.dll', 'runtime\WebView2Loader.dll',
    'runtime\Assets\GIFA-GamepadPoller.exe', 'runtime\LICENSE', 'runtime\NOTICE')
  if (-not (Test-Path -LiteralPath $Payload -PathType Container) -or
      (Get-Item -LiteralPath $Payload -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
    throw 'A real, self-contained portable publish directory is required.'
  }
  $Directories = [Collections.Generic.List[string]]::new()
  $Files = [Collections.Generic.List[string]]::new()
  Add-PayloadEntries $Payload '' $Directories $Files
  if (@(Get-ChildItem -LiteralPath $Payload -Force).Count -ne 2 -or -not $Directories.Contains('runtime')) {
    throw 'The portable root must contain only GIFA.exe and runtime.'
  }
  foreach ($Name in $Required) {
    if (-not $Files.Contains($Name)) { throw "Missing required portable payload: $Name" }
  }
  foreach ($Name in $LegacyNames.Values) {
    if ($Files -contains $Name -or $Directories -contains $Name) { throw "Unexpected legacy path in portable payload: $Name" }
  }
  foreach ($Name in @('LICENSE','NOTICE')) {
    if ((Get-FileHash -LiteralPath (Join-Path $Payload "runtime\$Name")).Hash -ne
        (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot $Name)).Hash) { throw "The portable $Name does not match the repository." }
  }
  Assert-X64Image (Join-Path $Payload 'GIFA.exe')
  Assert-X64Image (Join-Path $Payload 'runtime\coreclr.dll')
  Assert-X64Image (Join-Path $Payload 'runtime\WebView2Loader.dll')
  $ProductVersion = (Get-Item -LiteralPath (Join-Path $Payload 'runtime\GIFA.dll')).VersionInfo.ProductVersion
  if (($ProductVersion -split '\+', 2)[0] -cne $VersionLabel) {
    throw "The portable payload version '$ProductVersion' does not match '$VersionLabel'."
  }

  $Layout = Get-PayloadLayout $Files
  $LegacyFiles = foreach ($Name in $Files) {
    if ($LegacyNames.Contains($Name)) { $LegacyNames[$Name] } else { $Name }
  }
  $LegacyLayout = Get-PayloadLayout $LegacyFiles
  $PayloadBytes = ($Files | ForEach-Object { (Get-Item -LiteralPath (Join-Path $Payload $_)).Length } | Measure-Object -Sum).Sum
  $Lines = [Collections.Generic.List[string]]::new()
  $Lines.Add("!define PAYLOAD_LAYOUT $Layout")
  $Lines.Add("!define PAYLOAD_SIZE_KB $([math]::Ceiling($PayloadBytes / 1KB))")
  $OpenCvFiles = 'runtime\LICENSES\Apache-2.0.txt','runtime\OpenCvSharp.dll','runtime\OpenCvSharpExtern.dll'
  $PreviousLayout = Get-PayloadLayout @($Files | Where-Object { $_ -notin $OpenCvFiles })
  if ($Layout -ne $PreviousLayout -and $PreviousLayout -eq 'BE676DFDD5619102347C4D9A9DF3E33049CA31E272B5412BEF0D5F236DE6C58C') {
    $Lines.Add("!define PREVIOUS_PAYLOAD_LAYOUT $PreviousLayout")
  }
  if ($LegacyLayout -eq '7083D24723C14A0AA5F393A30BC3F001352BCBBE72DBAA8A5C3A32977B893406') {
    $Lines.Add("!define LEGACY_PAYLOAD_LAYOUT $LegacyLayout")
    $Lines.Add('!macro CheckLegacyPayload PREFIX')
    foreach ($Name in $LegacyNames.Values) {
      $Lines.Add(('  !insertmacro CheckFile "${{PREFIX}}" "$INSTDIR\{0}"' -f $Name))
      $Lines.Add('  ${If} $RenameUpgrade == 1')
      $Lines.Add('  ${AndIf} $Attributes == -1')
      $Lines.Add('    !insertmacro Fail 2 "$(DifferentLayout)"')
      $Lines.Add('  ${EndIf}')
    }
    $Lines.Add('!macroend')
    $Lines.Add('!macro CheckRenamedTargets')
    foreach ($Name in $LegacyNames.Keys) {
      $Lines.Add(('  !insertmacro CheckShortcut "" "$INSTDIR\{0}"' -f $Name))
      $Lines.Add('  ${If} $Attributes != -1')
      $Lines.Add('    !insertmacro Fail 2 "$(RenamePathOccupied)"')
      $Lines.Add('  ${EndIf}')
    }
    $Lines.Add('!macroend')
    $Lines.Add('!macro DeleteLegacyPayload FAIL_LABEL')
    foreach ($Name in $LegacyNames.Values) {
      $Lines.Add(('  IfFileExists "$INSTDIR\{0}" 0 +4' -f $Name))
      $Lines.Add(('  StrCpy $InstallStep "$(RemoveLegacyFileStep)$\r$\n$INSTDIR\{0}"' -f $Name))
      $Lines.Add(('  Delete "$INSTDIR\{0}"' -f $Name))
      $Lines.Add('  IfErrors ${FAIL_LABEL}')
    }
    $Lines.Add('!macroend')
  }
  $Lines.Add('!macro CheckPayload PREFIX')
  foreach ($Name in $Directories) { $Lines.Add(('  !insertmacro CheckDirectory "${{PREFIX}}" "$INSTDIR\{0}"' -f $Name)) }
  foreach ($Name in $Files) { $Lines.Add(('  !insertmacro CheckFile "${{PREFIX}}" "$INSTDIR\{0}"' -f $Name)) }
  $Lines.Add('!macroend')
  $Lines.Add('!macro InstallPayload')
  $InstallParent = $null
  foreach ($Name in $Files) {
    $Parent = [IO.Path]::GetDirectoryName($Name)
    if ($InstallParent -ne $Parent) {
      $RelativeFolder = if ($Parent) { "\$Parent" } else { '' }
      $Lines.Add(('  StrCpy $InstallStep "$(InstallDirectoryStep)$\r$\n$INSTDIR{0}"' -f $RelativeFolder))
      $Lines.Add(('  SetOutPath "$INSTDIR{0}"' -f $RelativeFolder))
      $Lines.Add('  IfErrors install_failed')
      $InstallParent = $Parent
    }
    $Lines.Add(('  StrCpy $InstallStep "$(InstallFileStep)$\r$\n$INSTDIR\{0}"' -f $Name))
    $Lines.Add(('  File "${{PAYLOAD_DIR}}\{0}"' -f $Name))
    $Lines.Add('  IfErrors install_failed')
  }
  $Lines.Add('!macroend')
  $Lines.Add('!macro DeletePayload')
  foreach ($Name in $Files) {
    $Lines.Add(('  IfFileExists "$INSTDIR\{0}" 0 +3' -f $Name))
    $Lines.Add(('  Delete "$INSTDIR\{0}"' -f $Name))
    $Lines.Add('  IfErrors uninstall_failed')
  }
  for ($Index = $Directories.Count - 1; $Index -ge 0; $Index--) {
    $Lines.Add(('  RMDir "$INSTDIR\{0}"' -f $Directories[$Index]))
  }
  $Lines.Add('  ClearErrors')
  $Lines.Add('!macroend')
  [IO.File]::WriteAllLines($IncludePath, $Lines, [Text.UTF8Encoding]::new($true))
}

$null = New-Item -ItemType Directory -Path $WorkDir
try {
  if ($PortablePayload) {
    $Payload = (Resolve-Path -LiteralPath $PortablePayload).ProviderPath
    if ($Destination.StartsWith($Payload.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Installer output must be outside the portable payload.' }
  } else {
    $Payload = Join-Path $WorkDir 'portable'
    $BuildOptions = @{ Publish = $true; Portable = $true; Output = $Payload; Dotnet = $Dotnet; Beta = $Beta }
    if ($BetaRevision) { $BuildOptions.BetaRevision = $BetaRevision }
    & (Join-Path $PSScriptRoot 'Build.ps1') @BuildOptions
    if ($LASTEXITCODE -ne 0) { throw "Portable build failed ($LASTEXITCODE)." }
  }
  $PayloadInclude = Join-Path $WorkDir 'Payload.nsh'
  Write-PayloadInclude $Payload $PayloadInclude

  $Archive = Join-Path $WorkDir "$NsisRelease.7z"
  if (-not $NsisArchive) {
    $CacheRoot = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'electron-builder\Cache'
    $Cached = Join-Path $CacheRoot "$NsisRelease\$NsisRelease.7z"
    if (Test-Path -LiteralPath $Cached -PathType Leaf) { $NsisArchive = $Cached }
  }
  if ($NsisArchive) {
    Copy-Item -LiteralPath $NsisArchive -Destination $Archive
  } else {
    Write-Host "Downloading the locked NSIS archive: $NsisUrl"
    Invoke-WebRequest -UseBasicParsing -Uri $NsisUrl -OutFile $Archive -TimeoutSec 120
  }
  if ((Get-FileHash -LiteralPath $Archive -Algorithm SHA256).Hash -ne $NsisHash) { throw 'NSIS archive failed the locked electron-builder SHA-256 check.' }

  $CompilerRoot = Join-Path $WorkDir 'nsis'
  $null = New-Item -ItemType Directory -Path $CompilerRoot
  $Tar = Join-Path $env:SystemRoot 'System32\tar.exe'
  if (-not (Test-Path -LiteralPath $Tar -PathType Leaf)) { throw 'Windows tar.exe is required to extract the verified NSIS .7z archive.' }
  & $Tar -xf $Archive -C $CompilerRoot
  if ($LASTEXITCODE -ne 0) { throw "NSIS archive extraction failed ($LASTEXITCODE)." }
  $Compiler = Join-Path $CompilerRoot 'Bin\makensis.exe'
  if (-not (Test-Path -LiteralPath $Compiler -PathType Leaf)) { throw 'makensis.exe is missing from the verified NSIS archive.' }

  $SetupPath = Join-Path $WorkDir $Artifact
  $Icon = Join-Path $PSScriptRoot 'Assets\icon.ico'
  foreach ($Path in @($Payload,$PayloadInclude,$SetupPath,$Icon,$TestRoot)) {
    if ($Path -match '["`$]') { throw "Path cannot be represented by an NSIS build define: $Path" }
  }
  $CompilerArgs = @('/NOCONFIG','/WX','/V2','/INPUTCHARSET','UTF8',"/DPRODUCT_VERSION=$Version", "/DVERSION_LABEL=$VersionLabel", "/DPAYLOAD_DIR=$Payload",
    "/DPAYLOAD_INCLUDE=$PayloadInclude", "/DSETUP_PATH=$SetupPath", "/DAPP_ICON=$Icon")
  if ($TestVariant) { $CompilerArgs += '/DTEST_VARIANT' }
  if ($TestRoot) { $CompilerArgs += "/DTEST_ROOT=$TestRoot" }
  Write-Host "Invoking verified compiler $Compiler from $PSScriptRoot"
  $PreviousNsisDir = [Environment]::GetEnvironmentVariable('NSISDIR','Process')
  Push-Location -LiteralPath $PSScriptRoot
  try {
    $env:NSISDIR = $CompilerRoot
    & $Compiler @CompilerArgs (Join-Path $PSScriptRoot 'Installer\Gifa.nsi')
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $SetupPath -PathType Leaf)) { throw "NSIS compilation failed ($LASTEXITCODE)." }
  } finally {
    [Environment]::SetEnvironmentVariable('NSISDIR', $PreviousNsisDir, 'Process')
    Pop-Location
  }

  $null = New-Item -ItemType Directory -Path $Destination
  $Result = Join-Path $Destination $Artifact
  [IO.File]::Copy($SetupPath, $Result)
  $Hash = (Get-FileHash -LiteralPath $Result -Algorithm SHA256).Hash.ToLowerInvariant()
  [IO.File]::WriteAllText("$Result.sha256", "$Hash  $Artifact`r`n", [Text.Encoding]::ASCII)
  Write-Output $Result
} finally {
  $Scratch = Get-Item -LiteralPath $WorkDir -Force
  if ($Scratch.FullName -eq $WorkDir -and -not ($Scratch.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    Remove-Item -LiteralPath $Scratch.FullName -Recurse -Force
  }
}
