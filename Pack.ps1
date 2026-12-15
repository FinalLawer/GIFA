param([Parameter(Mandatory = $true)][string]$PublishDirectory, [Parameter(Mandatory = $true)][string]$Archive)
$ErrorActionPreference = 'Stop'
$Source = (Resolve-Path -LiteralPath $PublishDirectory).Path
$Destination = [IO.Path]::GetFullPath($Archive)
if ((Test-Path -LiteralPath $Destination) -or $Destination.StartsWith($Source + '\', [StringComparison]::OrdinalIgnoreCase)) {
  throw 'Use a new ZIP path outside the publish directory.'
}
if ((Get-Item -LiteralPath $Source -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
  throw 'Publish directory must not be a link.'
}
$App = Join-Path $Source 'GIFA.exe'
$Runtime = Join-Path $Source 'runtime'
$Payload = $Source
if (Test-Path -LiteralPath $Runtime -PathType Container) {
  $Payload = $Runtime
  if (@(Get-ChildItem -LiteralPath $Source -Force | Where-Object { $_.Name -notin @('GIFA.exe','runtime') }).Count) {
    throw 'The portable directory must contain only the launcher and runtime directory.'
  }
  if (-not (Test-Path -LiteralPath (Join-Path $Runtime 'coreclr.dll') -PathType Leaf)) { throw 'The portable runtime is missing.' }
}
$Helper = Join-Path $Payload 'Assets\GIFA-GamepadPoller.exe'
if (-not (Test-Path -LiteralPath $App -PathType Leaf) -or -not (Test-Path -LiteralPath (Join-Path $Payload 'GIFA.dll') -PathType Leaf) -or
    -not (Test-Path -LiteralPath $Helper -PathType Leaf)) {
  throw 'An independent publish directory with the app and hardware helper is required.'
}
foreach ($Item in Get-ChildItem -LiteralPath $Source -Recurse -Force) {
  if (($Item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $Item.Name -like 'lan-v1.dat*' -or $Item.Name -in @('data','WebView2','WebView2Profile','settings.json','bearing.json','.gifa-csharp-data','Cookies','Preferences','gamepad.json')) {
    throw 'Publish directory contains a link or a runtime profile and cannot be archived.'
  }
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($Source, $Destination, [IO.Compression.CompressionLevel]::Optimal, $false)
$Hash = Get-FileHash -LiteralPath $Destination -Algorithm SHA256
Write-Output ("{0}  {1}" -f $Hash.Hash.ToLowerInvariant(), [IO.Path]::GetFileName($Destination))
