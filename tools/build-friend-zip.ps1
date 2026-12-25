# The zip for the player who joins: one folder to copy and a text file, nothing to run.
# tools/build-friend-zip.ps1 -PackDir <built x2coop folder> -OutputRoot <new folder>
param([Parameter(Mandatory)][string]$PackDir, [Parameter(Mandatory)][string]$OutputRoot)
$ErrorActionPreference = 'Stop'
$dll = Join-Path $PackDir 'assembly\common\X2Coop.dll'
foreach ($f in $dll, (Join-Path $PackDir 'manifest.json')) { if (-not [IO.File]::Exists($f)) { throw "Missing: $f" } }
if (Test-Path -LiteralPath $OutputRoot) { throw "Already there: $OutputRoot" }
$version = [regex]::Match([IO.File]::ReadAllText((Join-Path $PSScriptRoot '..\mirror\src\ModVersion.cs')), '"(\d+\.\d+\.\d+(-\w+)?)"').Groups[1].Value
if (-not $version) { throw 'No version in ModVersion.cs' }
if ([Text.Encoding]::Unicode.GetString([IO.File]::ReadAllBytes($dll)).IndexOf($version) -lt 0 -and [Text.Encoding]::Unicode.GetString([IO.File]::ReadAllBytes($dll), 1, (Get-Item -LiteralPath $dll).Length - 1).IndexOf($version) -lt 0) { throw "The pack was not built as $version" }
$stage = Join-Path $OutputRoot 'stage'
[void][IO.Directory]::CreateDirectory("$stage\Mods\x2coop\assembly\common")
Copy-Item -LiteralPath (Join-Path $PackDir 'manifest.json') "$stage\Mods\x2coop\manifest.json"
Copy-Item -LiteralPath $dll "$stage\Mods\x2coop\assembly\common\X2Coop.dll"
$text = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'friend-kit\HOW-TO-INSTALL.txt')).Replace('@VERSION@', $version)
[IO.File]::WriteAllText("$stage\HOW-TO-INSTALL.txt", $text, (New-Object Text.ASCIIEncoding))
$zip = Join-Path $OutputRoot "Xenonauts-2-Co-op-FRIEND-$version.zip"
Compress-Archive -Path "$stage\*" -DestinationPath $zip
"Built $zip"
