param([switch]$Publish, [string]$Dotnet = 'dotnet', [string]$Output = '', [switch]$Portable, [switch]$Beta,
  [ValidateRange(1, 999)][int]$BetaRevision, [switch]$DisableCetCompat)
$ErrorActionPreference = 'Stop'
$Project = Join-Path $PSScriptRoot 'Gifa.Desktop.csproj'
$Config = Join-Path $PSScriptRoot 'NuGet.Config'
$Properties = @()
if ($Portable) {
  if (-not $Publish) { throw '-Portable requires -Publish.' }
  $Properties = @('-p:SelfContained=true', '-p:GifaPortableLayout=true', '-p:DebugType=None', '-p:DebugSymbols=false')
}
if ($BetaRevision -and !$Beta) { throw '-BetaRevision requires -Beta.' }
if ($Beta) {
  $Suffix = if ($BetaRevision) { "beta.$BetaRevision" } else { 'beta' }
  $Properties += "-p:VersionSuffix=$Suffix"
}
if ($DisableCetCompat) { $Properties += '-p:CetCompat=false' }
if ($Publish) {
  if (-not $Output) { $Output = Join-Path $PSScriptRoot $(if ($Portable) { 'output\portable' } else { 'output' }) }
  $Output = [IO.Path]::GetFullPath($Output)
  if ($Portable -and (Test-Path -LiteralPath $Output)) { throw 'Use a new publish directory for the portable build.' }
}
& $Dotnet msbuild $Project -nologo -t:Restore -p:RestoreUseStaticGraphEvaluation=true "-p:RestoreConfigFile=$Config" -nr:false @Properties
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
if ($Publish) {
  & $Dotnet publish $Project -c Release --no-restore --disable-build-servers -p:UseSharedCompilation=false @Properties -o $Output
} else {
  & $Dotnet build $Project -c Release --no-restore --disable-build-servers -p:UseSharedCompilation=false @Properties
  $Output = Join-Path $PSScriptRoot 'bin\Release\net10.0-windows10.0.19041.0\win-x64'
}
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$Compiler = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $Compiler -PathType Leaf)) { throw '.NET Framework 4.x compiler not found (required by the hardware helper).' }
$Sources = 'GamepadPoller.cs','RawGamepadInput.cs','SonyGamepad.cs' | ForEach-Object { Join-Path $PSScriptRoot "Tools\Gamepad\$_" }
$Payload = if ($Portable) { Join-Path $Output 'runtime' } else { $Output }
$HardwareHelper = Join-Path $Payload 'Assets\GIFA-GamepadPoller.exe'
& $Compiler /nologo /noconfig /target:winexe /platform:anycpu /optimize+ /codepage:65001 /reference:System.dll "/out:$HardwareHelper" @Sources
exit $LASTEXITCODE
