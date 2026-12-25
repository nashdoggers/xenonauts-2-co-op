# Build only: compiles mirror/ against a local game install. Downloads, installs and changes nothing.
[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$GameDir, [Parameter(Mandatory=$true)][string]$OutputRoot, [string]$CscPath)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$mirror = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../mirror'))
$managed = Join-Path (Resolve-Path -LiteralPath $GameDir).ProviderPath 'Xenonauts2_Data/Managed'
if (-not $CscPath) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
    if (Test-Path -LiteralPath $vswhere) { $CscPath = & $vswhere -latest -products '*' -find 'MSBuild\**\Roslyn\csc.exe' | Select-Object -First 1 }
}
if (-not $CscPath) { throw 'Install Visual Studio Build Tools (C#) or pass -CscPath.' }
$manifest = Join-Path $mirror 'pack/manifest.json'
$asset = (Get-Content -Raw -LiteralPath $manifest | ConvertFrom-Json).asset
# The first "version" is the game's file format, not the mod's: with any other number the game does not load the mod.
if ((Get-Content -Raw -LiteralPath $manifest | ConvertFrom-Json).version -ne '0.1.0') { throw 'The manifest format version must stay 0.1.0.' }
if ("$($asset.Description) $($asset.Credits)" -notmatch 'chuanman2707' -or $asset.Website -notmatch 'chuanman2707/Xenonauts-2-Multiplayer') { throw 'The manifest must credit chuanman2707 and link to the original repository.' }
$pack = Join-Path ([IO.Path]::GetFullPath($OutputRoot)) 'x2coop'
if (Test-Path -LiteralPath $pack) { throw "Not overwriting an existing pack: $pack" }
$bin = Join-Path $pack 'assembly/common'
$refs = foreach ($n in 'mscorlib','netstandard','System','System.Core','Assembly-CSharp','Assembly-CSharp-firstpass','0Harmony','UnityEngine','UnityEngine.CoreModule','UnityEngine.IMGUIModule','UnityEngine.TextRenderingModule','UnityEngine.InputLegacyModule','UnityEngine.UIModule','UnityEngine.UI','UnityEngine.AnimationModule','UnityEngine.AudioModule','UnityEngine.PhysicsModule','log4net','Sirenix.OdinInspector.Attributes') { "/reference:$(Join-Path $managed "$n.dll")" }
$sources = Get-ChildItem -LiteralPath (Join-Path $mirror 'src') -Recurse -Filter *.cs | Sort-Object FullName | ForEach-Object FullName
$research = Join-Path (Split-Path $mirror) 'src/Chungus.Coop.Game.StrategyCommands/GuestResearch'
$sources += 'ResearchProtocol.cs','ResearchHost.cs','Native/ProjectQueueAuthority.cs' | ForEach-Object { Join-Path $research $_ }
[void][IO.Directory]::CreateDirectory($bin)
& $CscPath /noconfig /nologo /nostdlib+ /target:library /optimize+ /deterministic+ /langversion:latest "/pathmap:$mirror=/_/mirror" "/out:$(Join-Path $bin 'X2Coop.dll')" @refs @sources
if ($LASTEXITCODE -ne 0) { throw "Compilation failed ($LASTEXITCODE)." }
Copy-Item -LiteralPath $manifest -Destination $pack
Write-Output "Built $pack"
