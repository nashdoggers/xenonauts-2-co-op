# Offline test of tools/mirror-kit/check.ps1: firewall decisions against made-up rules, the answers for
# each kind of PC, and the two-sided UDP test over loopback. Reads and changes no real setting.
# With -GameDir it also asks the game's own network library, loaded outside the game, for its answer.
[CmdletBinding()]
param([int]$TestPort = 27999, [string]$GameDir)
Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'
$check = Join-Path $PSScriptRoot 'mirror-kit/check.ps1'
$errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($check, [ref]$null, [ref]$errors)
if ($errors.Count) { throw "check.ps1 does not parse: $($errors[0].Message)" }
foreach ($f in $ast.FindAll({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] }, $false)) { . ([scriptblock]::Create($f.Extent.Text)) }
$Port = 27960; $Once = $true; $LocalTest = $false; $HostAddress = ''; $NeedGame = '7.29.0'; $script:Fixes = 0
$Magic = [Text.Encoding]::ASCII.GetBytes('X2CK')
$script:run = 0; $script:bad = 0
function Is($name, $got, $want) { $script:run++; if ("$got" -cne "$want") { $script:bad++; Write-Output "FAIL $name : got '$got', want '$want'" } }

# --- firewall decisions -------------------------------------------------------------------------
$exe = 'C:\Games\Xenonauts2\Xenonauts2.exe'
function Rule([hashtable]$h) {
    $r = @{ Direction = 1; Enabled = $true; Profiles = 7; Protocol = 17; ServiceName = $null; ApplicationName = $exe; LocalPorts = '*'; RemoteAddresses = '*'; InterfaceTypes = 'All'; Action = 1 }
    foreach ($k in $h.Keys) { $r[$k] = $h[$k] }
    [pscustomobject]$r
}
$script:policy = $null
function New-Object { # only the firewall object is replaced
    [CmdletBinding()]param([Parameter(Position = 0)]$TypeName, [Parameter(Position = 1)]$ArgumentList, $ComObject)
    if ($ComObject) { return $script:policy }
    if ($PSBoundParameters.ContainsKey('ArgumentList')) { Microsoft.PowerShell.Utility\New-Object $TypeName $ArgumentList } else { Microsoft.PowerShell.Utility\New-Object $TypeName }
}
function Verdict($rules, $category = 1, $on = $true, $blockAll = $false, $quiet = $false, $default = 0) {
    $p = [pscustomobject]@{ Rules = @($rules) }
    $p | Add-Member ScriptMethod FirewallEnabled { param($b) $on }.GetNewClosure()
    $p | Add-Member ScriptMethod BlockAllInboundTraffic { param($b) $blockAll }.GetNewClosure()
    $p | Add-Member ScriptMethod NotificationsDisabled { param($b) $quiet }.GetNewClosure()
    $p | Add-Member ScriptMethod DefaultInboundAction { param($b) $default }.GetNewClosure()
    $script:policy = $p
    Get-Verdict $exe $category
}
Is 'no rules' (Verdict @()) 'Ask'
Is 'no rules, questions off' (Verdict @() -quiet $true) 'Quiet'
Is 'firewall off' (Verdict @() -on $false) 'Allow'
Is 'default allow' (Verdict @() -default 1) 'Allow'
Is 'allow' (Verdict (Rule @{})) 'Allow'
Is 'allow, block all' (Verdict (Rule @{}) -blockAll $true) 'BlockAll'
Is 'other letter case' (Verdict (Rule @{ ApplicationName = $exe.ToLower() })) 'Allow'
Is 'any protocol' (Verdict (Rule @{ Protocol = 256; LocalPorts = $null })) 'Allow'
Is 'TCP only' (Verdict (Rule @{ Protocol = 6 })) 'Ask'
Is 'switched off' (Verdict (Rule @{ Enabled = $false })) 'Ask'
Is 'outbound' (Verdict (Rule @{ Direction = 2 })) 'Ask'
Is 'other program' (Verdict (Rule @{ ApplicationName = 'C:\x.exe' })) 'Ask'
Is 'private rule, private network' (Verdict (Rule @{ Profiles = 2 }) 1) 'Allow'
Is 'private rule, public network' (Verdict (Rule @{ Profiles = 2 }) 0) 'Ask'
Is 'public rule, public network' (Verdict (Rule @{ Profiles = 4 }) 0) 'Allow'
Is 'block wins, either order' (Verdict @((Rule @{}), (Rule @{ Action = 0 }))) 'Block'
Is 'block wins, either order' (Verdict @((Rule @{ Action = 0 }), (Rule @{}))) 'Block'
Is 'block on another profile' (Verdict @((Rule @{}), (Rule @{ Action = 0; Profiles = 4 })) 1) 'Allow'
Is 'store app rule, no program' (Verdict (Rule @{ ApplicationName = $null; Protocol = 256; LocalPorts = $null })) 'Ask'
Is 'port rule, no program' (Verdict (Rule @{ ApplicationName = $null; LocalPorts = '27960' })) 'Allow'
Is 'port range' (Verdict (Rule @{ LocalPorts = '80,27900-28000' })) 'Allow'
Is 'other port' (Verdict (Rule @{ LocalPorts = '80,28000-28001' })) 'Ask'
Is 'service rule' (Verdict (Rule @{ ServiceName = 'x' })) 'Ask'
Is 'home network only' (Verdict (Rule @{ RemoteAddresses = '192.168.0.0/255.255.0.0' })) 'Ask'
Is 'Radmin range' (Verdict (Rule @{ RemoteAddresses = '26.0.0.0/255.0.0.0' })) 'Allow'
Is 'wireless only' (Verdict (Rule @{ InterfaceTypes = 'Wireless' })) 'Ask'
Remove-Item function:New-Object

# --- what the player is told --------------------------------------------------------------------
function Shown([scriptblock]$body) { $script:Fixes = 0; $o = (& $body 6>&1 | Out-String) -replace '\s+', ' '; "$($script:Fixes)|$o" }
function Has($name, $text, $pattern) { Is $name ($text -match $pattern) 'True' }
Has 'no Radmin' (Shown { Test-Radmin $null }) '^1\|.*not installed'
Has 'Radmin off' (Shown { Test-Radmin @{ Up = $false; Address = $null } }) '^1\|.*switched off'
Has 'Radmin on' (Shown { Test-Radmin @{ Up = $true; Address = [Net.IPAddress]'26.0.0.1' } }) '^0\|.*connected.*26\.0\.0\.1'
Has 'no Steam' (Shown { Test-Game @{ Steam = $null } }) '^1\|.*Steam was not found'
Has 'no game' (Shown { Test-Game @{ Steam = 'x'; Exe = $null } }) '^1\|.*not installed in Steam'
$tmp = Join-Path ([IO.Path]::GetTempPath()) "x2check-$PID"
try {
    [void][IO.Directory]::CreateDirectory($tmp); [IO.File]::WriteAllText("$tmp\Xenonauts2.exe", '')
    foreach ($c in @('7.29.0', 4, '^0\|.*7\.29\.0 is installed'), @('7.29.0', 68, '^0\|'), @('7.28.1', 4, '^1\|.*7\.28\.1.*click Update'), @('7.30.0', 4, '^1\|.*new kit'), @('7.29.0', 6, '^1\|.*not finished updating'), @('7.29.0', 1026, '^1\|.*not finished updating')) {
        [IO.File]::WriteAllText("$tmp\versioning.json", "{`"VERSION`":`"$($c[0])`"}")
        Has "game $($c[0]) flags $($c[1])" (Shown { Test-Game @{ Steam = 'x'; Exe = "$tmp\Xenonauts2.exe"; Dir = $tmp; Flags = $c[1] } }) $c[2]
    }
} finally { Remove-Item -LiteralPath $tmp -Recurse -Force }
function Get-OtherFirewalls { @() }
function Get-Verdict { $script:v }
foreach ($c in @('Allow', 0, '^0\|.*Public.*lets your friend'), @('Ask', 0, '^0\|.*will ask.*tick Public'), @('Block', 1, '^1\|.*Change settings.*under Private.*C:\\Games'), @('Quiet', 0, '^1\|.*under Public'), @('BlockAll', 1, '^1\|.*Untick')) {
    $script:v = $c[0]
    Has "told $($c[0])" (Shown { Test-Firewall $exe @{ Category = $c[1]; Known = $true } }) $c[2]
}
$radmin = @{ Up = $true; Address = [Net.IPAddress]'26.0.0.1' }
foreach ($c in @('26.0.0.2', '26.0.0.2'), @(' 26. 0,0.2 ', '26.0.0.2'), @('026.000.000.002', '26.0.0.2'), @('192.168.1.5', '192.168.1.5'), @('26.0.0.1', ''), @('26.0.0', ''), @('26.0.0.256', ''), @('26.0.0.2.3', ''), @('8.8.8.8', ''), @('172.32.0.1', ''), @('127.0.0.1', ''), @('nash', '')) {
    $HostAddress = $c[0]; Is "address $($c[0])" (Read-Address $radmin 6>$null) $c[1]
}

# --- the two-sided test, both halves on loopback --------------------------------------------------
$ps = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$common = "-NoLogo -NoProfile -ExecutionPolicy Bypass -File `"$check`" -Once -LocalTest -Port $TestPort"
function Start-Half($more) {
    $i = New-Object Diagnostics.ProcessStartInfo $ps, "$common $more"
    $i.UseShellExecute = $false; $i.CreateNoWindow = $true; $i.RedirectStandardOutput = $true; $i.RedirectStandardInput = $true
    $p = [Diagnostics.Process]::Start($i); $p.StandardInput.Close(); $p
}
$alone = (Start-Half '-Role Join -HostAddress 127.0.0.1').StandardOutput.ReadToEnd()
Has 'nobody listening' $alone 'does not answer on port'
$h = Start-Half '-Role Host -Seconds 40'
$until = [DateTime]::Now.AddSeconds(30)
while ([DateTime]::Now -lt $until -and -not @([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveUdpListeners() | Where-Object { $_.Port -eq $TestPort }).Count) { Start-Sleep -Milliseconds 200 }
$g = (Start-Half '-Role Join -HostAddress 127.0.0.1').StandardOutput.ReadToEnd()
Has 'guest half' $g "PASS: the host's PC answered.*[\s\S]*Answers: 10 of 10"
Has 'host half' $h.StandardOutput.ReadToEnd() 'reached this PC on port \d+ \(10 packets\)'
if ($GameDir) {
    $game = [Reflection.Assembly]::LoadFrom((Join-Path (Resolve-Path -LiteralPath $GameDir).ProviderPath 'Xenonauts2_Data\Managed\Assembly-CSharp.dll'))
    $lib = 'FlyingWormConsole3.LiteNetLib'
    $net = $game.GetType("$lib.NetManager", $true).GetConstructors()[0].Invoke([object[]]@([Activator]::CreateInstance($game.GetType("$lib.EventBasedNetListener", $true)), $null))
    try {
        Is 'library started' $net.Start([Net.IPAddress]::Loopback, [Net.IPAddress]::IPv6Loopback, $TestPort) 'True'
        Has 'game library' (Start-Half '-Role Join -HostAddress 127.0.0.1').StandardOutput.ReadToEnd() "PASS: the host's game answered[\s\S]*Answers: 10 of 10"
        Is 'no player was created' $net.ConnectedPeersCount '0'
    } finally { $net.Stop() }
}
"$($script:run - $script:bad)/$($script:run) connection check tests passed"
if ($script:bad) { exit 1 }
