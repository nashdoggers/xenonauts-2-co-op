# Packages an already built pack as the host's zip. Both players must use the SAME built pack:
# the handshake compares the DLL's build identity, so separately built copies may not match.
[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$PackDir, [Parameter(Mandatory=$true)][string]$OutputRoot, [ValidateSet('Mirror')][string]$Kind = 'Mirror')
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$pack = (Resolve-Path -LiteralPath $PackDir).ProviderPath
$manifest = Join-Path $pack 'manifest.json'
$dllName = 'X2Coop.dll'
$dll = Join-Path $pack "assembly/common/$dllName"
if (@(Get-ChildItem -LiteralPath $pack -Recurse -File).Count -ne 2) { throw 'Expected exactly the manifest and the adapter DLL.' }
$asset = (Get-Content -Raw -LiteralPath $manifest | ConvertFrom-Json).asset
$version = $asset.Version
if ([Reflection.AssemblyName]::GetAssemblyName($dll).Version.ToString(3) -cne $version) { throw 'Manifest and DLL versions differ.' }
# The numeric versions cannot tell two test builds apart, so use the one the handshake compares.
$modVersion = [IO.File]::ReadAllText((Join-Path $PSScriptRoot '../mirror/src/ModVersion.cs'))
$version = [regex]::Match($modVersion, 'ModVersion = "([^"]+)"').Groups[1].Value
if (-not $version) { throw 'Could not read the mirror version.' }
# The source may have moved on since the pack was built. String constants are UTF-16 at any byte offset.
$needle = [BitConverter]::ToString([Text.Encoding]::Unicode.GetBytes($version))
if (-not [BitConverter]::ToString([IO.File]::ReadAllBytes($dll)).Contains($needle)) { throw "The pack was not built from version $version. Rebuild it." }
if ("$($asset.Description)" -notmatch 'chuanman2707') { throw 'The mirror pack must credit chuanman2707.' }
$packName = 'x2coop'
$label = "Xenonauts 2 Co-op $version"
$name = "Xenonauts-2-Co-op-HOST-$version"
$templates = @('playtest-kit/Start-Coop-Test.cmd', 'mirror-kit/READ-ME-FIRST.txt', 'mirror-kit/Check-Connection.cmd', 'mirror-kit/check.ps1')
$kit = Join-Path ([IO.Path]::GetFullPath($OutputRoot)) $name
$zip = "$kit.zip"
if ((Test-Path -LiteralPath $kit) -or (Test-Path -LiteralPath $zip)) { throw "Not overwriting an existing kit: $kit" }
$mods = Join-Path $kit 'Profile/Mods'
[void][IO.Directory]::CreateDirectory($mods)
Copy-Item -LiteralPath $pack -Destination (Join-Path $mods $packName) -Recurse
foreach ($template in $templates) {
    $file = Split-Path $template -Leaf
    # Explorer hides extensions, so a script beside the .cmd would look like a second copy of it.
    if ($file -like '*.ps1') { $file = "Tools/$file"; [void][IO.Directory]::CreateDirectory((Join-Path $kit 'Tools')) }
    $text = [IO.File]::ReadAllText((Join-Path $PSScriptRoot $template))
    $text = $text.Replace('@PACK@',$packName).Replace('@DLL@',$dllName).Replace('@LABEL@',$label).Replace('@UID@',$asset.UID)
    $text = $text.Replace('@VERSION@',$version).Replace('@MANIFEST_SHA256@',(Get-FileHash -LiteralPath $manifest).Hash).Replace('@DLL_SHA256@',(Get-FileHash -LiteralPath $dll).Hash)
    $text = $text.Replace("`r`n","`n").Replace("`n","`r`n")
    [IO.File]::WriteAllText((Join-Path $kit $file), $text, [Text.Encoding]::ASCII)
    if ($text -cmatch '@[A-Z_0-9]+@') { throw "Unfilled value in $file." }
}
Compress-Archive -LiteralPath $kit -DestinationPath $zip
Write-Output "Built $zip"
Write-Output "SHA256 $((Get-FileHash -LiteralPath $zip).Hash)"
