# Read-only: looks at files, processes, adapters and firewall rules, and sends a few small packets to
# the address the player types. Writes no file and changes no setting. Exit 0 = fine, 3 = something to fix.
# -Role, -HostAddress, -Port, -Once, -Seconds and -LocalTest exist for testing on one PC.
[CmdletBinding()]
param([ValidateSet('', 'Host', 'Join')][string]$Role = '', [string]$HostAddress = '', [int]$Port = 27960,
    [switch]$Once, [int]$Seconds = 600, [switch]$LocalTest)
Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'
$Root = Split-Path $PSScriptRoot
$NeedGame = '7.29.0'
$Magic = [Text.Encoding]::ASCII.GetBytes('X2CK')
$script:Fixes = 0

function Ok($text) { Write-Host '[ OK ] ' -ForegroundColor Green -NoNewline; Write-Host $text }
function Info($text, [string[]]$more = @()) { Write-Host '[NOTE] ' -ForegroundColor Yellow -NoNewline; Write-Host $text; foreach ($m in $more) { Write-Host "       $m" } }
function Fix($text, [string[]]$steps = @()) {
    $script:Fixes++
    Write-Host '[FIX ] ' -ForegroundColor Red -NoNewline; Write-Host $text
    $n = 0; foreach ($s in $steps) { $n++; Write-Host "       $n. $s" -ForegroundColor White }
}
function Try-Check($what, [scriptblock]$body) { try { . $body } catch { Info "Could not check $what. This is not a pass or a fail. ($($_.Exception.GetType().Name))" } }
function Ask($prompt) { if ($Once) { return '' }; "$(Read-Host $prompt)".Trim() }

function Get-Sha256($path) {
    $sha = New-Object Security.Cryptography.SHA256CryptoServiceProvider
    $in = [IO.File]::Open($path, 'Open', 'Read', 'ReadWrite')
    try { [BitConverter]::ToString($sha.ComputeHash($in)).Replace('-', '') } finally { $in.Dispose() }
}

function Test-Kit {
    $pack = Join-Path $Root 'Profile\Mods\@PACK@'
    $dll = Join-Path $pack 'assembly\common\@DLL@'
    # certutil in the launcher, and maybe the game, cannot open paths over 260 characters.
    if ($dll.Length -gt 200) { Fix 'This folder is too deep, so its full name is too long for the game.' 'Extract the zip again, to C:\X2Coop.'; return }
    $good = $true
    foreach ($f in @((Join-Path $pack 'manifest.json'), '@MANIFEST_SHA256@'), @($dll, '@DLL_SHA256@')) {
        if (-not [IO.File]::Exists($f[0]) -or (Get-Sha256 $f[0]) -ne $f[1]) { $good = $false }
    }
    if (-not $good) {
        Fix 'The mod files in this folder are missing or changed.' 'Do not delete this folder: your co-op campaign is saved in it, in Profile\Saves.', 'Right-click the zip you downloaded, choose Extract All, pick the same place as before and let Windows replace the files.',
            'If they go missing again, your antivirus removed them. Download the zip again from github.com/nashdoggers/chungus-xenonauts-2-coop/releases, or ask on the Issues page there.'
        return
    }
    $hash = Get-Sha256 $dll
    Ok "Mod files are complete: @LABEL@."
    Write-Host "       Kit code: $($hash.Substring(0,3))-$($hash.Substring(3,3))   (only if your friend uses this same zip: their code must be the same)" -ForegroundColor Cyan
    if ($env:OneDrive -and $Root.StartsWith($env:OneDrive, 'OrdinalIgnoreCase')) { Info 'This folder is inside OneDrive, which can lock files. Extract the zip to C:\X2Coop instead.' 'Played before? Copy Profile\Saves from this folder into the new one.' }
}

function Find-Game {
    $steam = $null
    foreach ($k in @('HKCU:\Software\Valve\Steam', 'SteamPath'), @('HKLM:\SOFTWARE\WOW6432Node\Valve\Steam', 'InstallPath')) {
        $p = Get-ItemProperty -LiteralPath $k[0] -Name $k[1] -ErrorAction SilentlyContinue
        if ($p -and [IO.Directory]::Exists($p.($k[1]))) { $steam = [IO.Path]::GetFullPath($p.($k[1])); break }
    }
    if (-not $steam) { return @{ Steam = $null } }
    $libs = @($steam)
    foreach ($f in 'steamapps\libraryfolders.vdf', 'config\libraryfolders.vdf') {
        $f = Join-Path $steam $f
        if ([IO.File]::Exists($f)) { $libs += [regex]::Matches([IO.File]::ReadAllText($f), '"path"\s+"([^"]+)"') | ForEach-Object { $_.Groups[1].Value.Replace('\\', '\') } }
    }
    foreach ($lib in $libs) {
        $acf = [IO.Path]::Combine($lib, 'steamapps\appmanifest_538030.acf')
        if (-not [IO.File]::Exists($acf)) { continue }
        $text = [IO.File]::ReadAllText($acf)
        $dir = [IO.Path]::Combine($lib, 'steamapps\common', [regex]::Match($text, '"installdir"\s+"([^"]+)"').Groups[1].Value)
        $exe = [IO.Path]::GetFullPath([IO.Path]::Combine($dir, 'Xenonauts2.exe'))
        return @{ Steam = $steam; Exe = $exe; Dir = $dir; Flags = [int][regex]::Match($text, '"StateFlags"\s+"(\d+)"').Groups[1].Value }
    }
    @{ Steam = $steam; Exe = $null }
}

function Test-Game($game) {
    if (-not $game.Steam) { Fix 'Steam was not found for this Windows user.' 'Install Steam, or sign in to Windows as the person who plays.'; return }
    if (-not $game.Exe -or -not [IO.File]::Exists($game.Exe)) { Fix 'Xenonauts 2 is not installed in Steam on this PC.' 'Open Steam, open Library, click Xenonauts 2, click Install.'; return }
    # Steam's flags: 4 installed; 2 needs an update; 32 and 128 missing or damaged files; 256, 512, 1024 updating.
    if (-not ($game.Flags -band 4) -or ($game.Flags -band (2 + 32 + 128 + 256 + 512 + 1024))) { Fix 'Steam has not finished updating Xenonauts 2.' 'Open Steam, open Library, then Downloads (bottom of the window).', 'Let Xenonauts 2 finish.' }
    $found = "$(([IO.File]::ReadAllText([IO.Path]::Combine($game.Dir, 'versioning.json')) | ConvertFrom-Json).VERSION)"
    if ($found -eq $NeedGame) { Ok "Xenonauts 2 version $found is installed." }
    elseif ([version]$found -gt [version]$NeedGame) { Fix "Xenonauts 2 is version $found. This kit needs $NeedGame." 'The game has been updated and this kit is too old for it. Look for a new kit at github.com/nashdoggers/chungus-xenonauts-2-coop/releases' }
    else {
        Fix "Xenonauts 2 is version $found. This kit needs $NeedGame." 'Open Steam, open Library, right-click Xenonauts 2, choose Properties.',
            'If there is a "Betas" or "Game Versions & Betas" page, choose the normal version there.', 'Go back to Library and click Update.'
    }
}

function Get-Radmin {
    $found = $null
    foreach ($n in [Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces()) {
        if ($n.Description -notmatch 'Famatech Radmin VPN') { continue }
        $r = @{ Up = ($n.OperationalStatus -eq 'Up'); Address = $null; Category = 0; Known = $false }
        $props = $n.GetIPProperties()
        foreach ($a in $props.UnicastAddresses) { if ($a.Address.AddressFamily -eq 'InterNetwork' -and $a.Address.GetAddressBytes()[0] -eq 26) { $r.Address = $a.Address } }
        if ($r.Up) {
            $p = @(Get-NetConnectionProfile -InterfaceIndex $props.GetIPv4Properties().Index -ErrorAction SilentlyContinue)
            if ($p.Count) { $r.Category = [int]$p[0].NetworkCategory; $r.Known = $true } # 0 public, 1 private, 2 domain
        }
        if ($r.Up -and $r.Address) { return $r }
        $found = $r
    }
    $found
}

function Test-Radmin($radmin) {
    if (-not $radmin) { Fix 'Radmin VPN is not installed.' 'Install it from www.radmin-vpn.com.', 'The host opens it, clicks Network, Create network, and chooses a name and a password.', 'The friend clicks Network, Join network, and types the same name and password.'; return }
    if (-not $radmin.Up -or -not $radmin.Address) { Fix 'Radmin VPN is switched off.' 'Open the Radmin VPN app.', 'Click its power button, so your name shows as online.'; return }
    Ok 'Radmin VPN is connected.'
    Write-Host "       Your Radmin address: $($radmin.Address)   (tell only your friend)" -ForegroundColor Cyan
}

# What Windows Firewall does with a UDP packet from Radmin for this program: Allow, Block, BlockAll, Ask or Quiet.
function Get-Verdict($exe, $category) {
    $bit = @(4, 2, 1)[$category]
    $fw = New-Object -ComObject HNetCfg.FwPolicy2
    if (-not $fw.FirewallEnabled($bit)) { return 'Allow' }
    if ($fw.BlockAllInboundTraffic($bit)) { return 'BlockAll' }
    $allow = $fw.DefaultInboundAction($bit) -eq 1
    foreach ($r in $fw.Rules) {
        if ($r.Direction -ne 1 -or -not $r.Enabled -or -not ($r.Profiles -band $bit) -or @(17, 256) -notcontains $r.Protocol -or $r.ServiceName) { continue }
        $app = "$($r.ApplicationName)"
        if ($app -and [Environment]::ExpandEnvironmentVariables($app) -ne $exe) { continue }
        $ports = "$($r.LocalPorts)"
        $portHit = $false
        foreach ($p in $ports.Split(',')) { if ($p -match '^\s*(\d+)(?:-(\d+))?\s*$') { $hi = if ($Matches[2]) { $Matches[2] } else { $Matches[1] }; if ($Port -ge [int]$Matches[1] -and $Port -le [int]$hi) { $portHit = $true } } }
        # Store apps' rules also have no program name here, so a rule without one must name the port.
        if (-not $portHit -and -not ($app -and ($ports -eq '' -or $ports -eq '*'))) { continue }
        if ("$($r.RemoteAddresses)" -notmatch '\*|LocalSubnet|(^|,)26\.') { continue }
        if ("$($r.InterfaceTypes)" -notmatch 'All|Lan') { continue }
        if ($r.Action -eq 0) { return 'Block' }
        $allow = $true
    }
    if ($allow) { 'Allow' } elseif ($fw.NotificationsDisabled($bit)) { 'Quiet' } else { 'Ask' }
}

# A second firewall, such as one from an antivirus suite, has its own list of allowed programs.
function Get-OtherFirewalls {
    @(Get-CimInstance -Namespace root/SecurityCenter2 -ClassName FirewallProduct -ErrorAction SilentlyContinue | Where-Object { (([int]$_.productState -shr 8) -band 0xF0) -eq 0x10 } | ForEach-Object { $_.displayName })
}

function Test-Firewall($exe, $radmin) {
    $kind = @('Public', 'Private', 'Domain')[$radmin.Category]
    if ($radmin.Known) { Ok "Windows treats Radmin VPN as a $kind network." } else { Info 'Windows has not said whether Radmin VPN is Public or Private. This check assumes Public.' }
    if (-not $exe) { return }
    $admin = "$(& "$env:SystemRoot\System32\whoami.exe" /groups)" -match 'S-1-5-32-544'
    $noAdmin = if ($admin) { @() } else { @('This Windows account is not an administrator, so someone who knows the administrator password must do this.') }
    switch (Get-Verdict $exe $radmin.Category) {
        'Allow' { Ok "Windows Firewall lets your friend reach the game ($kind network)." }
        'Ask' {
            Info 'Windows will ask about Xenonauts 2 the first time you click Host in the game.' (@('Click Allow. Do not click Cancel or close the question.', "If it shows tick boxes, tick $kind networks.", 'It can hide behind the game: press Alt+Tab to look.') + $noAdmin)
        }
        'BlockAll' {
            Fix 'Windows Firewall is set to block every incoming connection.' (@('Press the Windows key, type: firewall   and open "Firewall & network protection".',
                "Click $kind network.", 'Untick "Blocks all incoming connections, including those in the list of allowed apps".') + $noAdmin)
        }
        default {
            Fix 'Windows Firewall blocks your friend from reaching the game.' (@('Press the Windows key, type: allow an app   and open "Allow an app through Windows Firewall".',
                'Click "Change settings".', "Find Xenonauts 2 in the list. Tick the box on its left and the box under $kind, then click OK.",
                "Not in the list? Click `"Allow another app`", Browse, choose $exe, Add. Then do step 3.") + $noAdmin)
        }
    }
    foreach ($name in (Get-OtherFirewalls)) { Info "$name has its own firewall. If your friend cannot connect, allow Xenonauts 2 there too." }
}

# Free, Game or the name of the program that has the port.
function Get-PortUser {
    $used = @([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveUdpListeners() | Where-Object { $_.Port -eq $Port })
    if (-not $used.Count) { return 'Free' }
    $owner = @(Get-NetUDPEndpoint -LocalPort $Port -ErrorAction SilentlyContinue)
    $name = if ($owner.Count) { (Get-Process -Id $owner[0].OwningProcess -ErrorAction SilentlyContinue).ProcessName } else { $null }
    if ($name -eq 'Xenonauts2') { 'Game' } elseif ($name) { $name } else { 'another program' }
}

# The game's network library answers a request with an unknown protocol number with one byte, 15, before
# the mod sees it. So one packet finds both a hosting game and this script's own listener.
function New-Probe { $b = New-Object byte[] 32; $b[0] = 5; $Magic.CopyTo($b, 1); , $b }
function Test-Magic($b, $n) { $n -ge 5 -and $b[1] -eq $Magic[0] -and $b[2] -eq $Magic[1] -and $b[3] -eq $Magic[2] -and $b[4] -eq $Magic[3] }

function Wait-Friend($own) {
    $s = New-Object Net.Sockets.Socket([Net.Sockets.AddressFamily]::InterNetwork, [Net.Sockets.SocketType]::Dgram, [Net.Sockets.ProtocolType]::Udp)
    try {
        $s.ExclusiveAddressUse = $true
        $s.ReceiveTimeout = 500
        $s.Bind((New-Object Net.IPEndPoint($own, $Port)))
        Write-Host ''
        Write-Host 'WAITING FOR YOUR FRIEND. Leave this window open.' -ForegroundColor Cyan
        Write-Host 'If your friend has this zip too: they now run Check-Connection.cmd, pick J and type your Radmin address.'
        Write-Host 'If your friend has the Friend zip: skip this. They just join from the game.'
        Write-Host 'Press any key to stop waiting.'
        $answer = [byte[]](@([byte]15) + $Magic)
        $buf = New-Object byte[] 64
        $all = [Diagnostics.Stopwatch]::StartNew(); $last = $null; $count = 0
        while ($all.Elapsed.TotalSeconds -lt $Seconds) {
            if ($last -and $last.Elapsed.TotalSeconds -gt 3) { break }
            if (-not [Console]::IsInputRedirected -and [Console]::KeyAvailable) { [void][Console]::ReadKey($true); break }
            $from = [Net.EndPoint](New-Object Net.IPEndPoint([Net.IPAddress]::Any, 0))
            try { $n = $s.ReceiveFrom($buf, [ref]$from) } catch [Net.Sockets.SocketException] { continue }
            if ($n -ne 32 -or $buf[0] -ne 5 -or -not (Test-Magic $buf $n)) { continue }
            if (@(26, $own.GetAddressBytes()[0]) -notcontains $from.Address.GetAddressBytes()[0]) { continue }
            [void]$s.SendTo($answer, $from); $count++; $last = [Diagnostics.Stopwatch]::StartNew()
        }
    } finally { $s.Dispose() }
    Write-Host ''
    if ($count) { Ok "Your friend's PC reached this PC on port $Port ($count packets). Ready to start the game." }
    else { Info 'Nobody reached this PC. If your friend did try, look at what their window says.' }
}

function Test-HostSide($radmin, $exe) {
    $user = Get-PortUser
    if ($user -eq 'Game') { Ok "Your game is hosting on port $Port." }
    elseif ($user -eq 'Free') { Ok "Port $Port is free for the game." }
    else { Fix "Port $Port is used by $user." "Close $user. If you do not know what it is, restart the PC."; return }
    if ($LocalTest) { Wait-Friend ([Net.IPAddress]::Loopback); return }
    if (-not $radmin -or -not $radmin.Address -or $script:Fixes) { return }
    if ($user -eq 'Free') {
        # Listening from PowerShell where Windows has no rule for it makes Windows ask, and either answer
        # leaves a firewall rule behind. So listen only where nothing will be asked.
        $me = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
        if ((Get-Verdict $me $radmin.Category) -eq 'Allow' -and -not @(Get-OtherFirewalls).Count) { Wait-Friend $radmin.Address; return }
    }
    Write-Host ''
    Write-Host 'NOW TEST IT WITH YOUR FRIEND' -ForegroundColor Cyan
    $steps = @()
    if ($user -eq 'Free') { $steps += 'Run Start-Coop-Test.cmd and wait for the main menu.', 'Press F6 and click Host a game. If Windows asks a question, click Allow.', "The line at the top left must start with: Co-op: Hosting on port $Port" }
    $steps += 'Your friend has the Friend zip: they start the game, press F6, type your Radmin address and click Join.', 'Your friend has this zip too: before starting the game they run Check-Connection.cmd, pick J and type your Radmin address. Their window says PASS or what is wrong.'
    $n = 0; foreach ($s in $steps) { $n++; Write-Host "  $n. $s" }
}

function Read-Address($radmin) {
    while ($true) {
        $t = if ($HostAddress) { $HostAddress } else { Ask "Type the host's Radmin address (26.x.x.x), then press Enter" }
        if (-not $t) { return $null }
        $t = $t.Replace(',', '.') -replace '\s', ''
        $b = @($t.Split('.') | Where-Object { $_ -match '^\d{1,3}$' -and [int]$_ -le 255 } | ForEach-Object { [byte][int]$_ })
        if ($b.Count -ne 4 -or $t.Split('.').Count -ne 4) { Write-Host 'That is not an address. It is four numbers with dots, like 26.1.2.3.' -ForegroundColor Yellow }
        else {
            $ip = New-Object Net.IPAddress(, [byte[]]$b)
            if (-not $LocalTest -and $radmin -and $ip.Equals($radmin.Address)) { Write-Host "That is YOUR address. Type the host's address." -ForegroundColor Yellow }
            # The mod refuses anything outside Radmin and home networks, so there is no point in sending there.
            elseif ($b[0] -eq 26 -or $b[0] -eq 10 -or ($b[0] -eq 192 -and $b[1] -eq 168) -or ($b[0] -eq 172 -and $b[1] -ge 16 -and $b[1] -le 31) -or ($LocalTest -and $b[0] -eq 127)) { return $ip }
            else { Write-Host 'That is not a Radmin address. They start with 26. Look next to the host''s name in the Radmin VPN app.' -ForegroundColor Yellow }
        }
        if ($HostAddress) { return $null }
    }
}

function Test-GuestSide($radmin) {
    $ip = Read-Address $radmin
    if (-not $ip) { Info 'No address to test, so the connection was NOT tested.'; return }
    Write-Host 'Testing. This takes a few seconds.'
    $pings = 0
    $ping = New-Object Net.NetworkInformation.Ping
    foreach ($i in 1..4) { try { if ($ping.Send($ip, 1000).Status -eq 'Success') { $pings++ } } catch [Net.NetworkInformation.PingException] { } }
    $u = New-Object Net.Sockets.UdpClient([Net.Sockets.AddressFamily]::InterNetwork)
    $who = ''; $got = 0; $sent = 0; $ms = 0; $buf = New-Object byte[] 64; $probe = New-Probe
    try {
        $u.Client.ReceiveTimeout = 1000
        $u.Connect($ip, $Port)
        while ($sent -lt 10 -and ($got -or $sent -lt 5)) {
            $sent++; $t = [Diagnostics.Stopwatch]::StartNew()
            try {
                [void]$u.Send($probe, $probe.Length)
                $n = $u.Client.Receive($buf)
                $w = if ($n -eq 1 -and $buf[0] -eq 15) { 'game' } elseif ($buf[0] -eq 15 -and (Test-Magic $buf $n)) { 'check' } else { 'other' }
                if (-not $who -or $who -eq 'other') { $who = $w }
                $got++; $ms += $t.ElapsedMilliseconds
            } catch [Net.Sockets.SocketException] { }
            Start-Sleep -Milliseconds 200
        }
    } finally { $u.Close() }
    Write-Host ''
    if ($who -eq 'other') { Fix "Another program answered on port $Port on the host's PC." 'The host closes that program or restarts the PC.', 'Then test again.'; return }
    if ($got) {
        if ($who -eq 'game') {
            Write-Host "PASS: the host's game answered." -ForegroundColor Green
            Write-Host 'Now run Start-Coop-Test.cmd. When the host is on the world map, press F6, type the same address and click Join.'
        } else {
            Write-Host "PASS: the host's PC answered on the game's port." -ForegroundColor Green
            Write-Host 'The game itself is not running there yet. When the host has clicked Host in the game, you can test once more.'
        }
        Write-Host "Answers: $got of $sent, about $([int]($ms / $got)) ms each."
        if ($got -lt $sent - 1) { Info 'Some packets were lost. It should work, but may stutter. A network cable is better than Wi-Fi.' }
        return
    }
    if ($pings) {
        Fix "The host's PC is there, but the game does not answer on port $Port." "Ask the host: does the line at the top left of the game start with `"Co-op: Hosting`" or `"Co-op: Waiting for a friend`"? If not, the host presses F6 and clicks Host a game.",
            'If it does, the host''s firewall is in the way. The host runs Check-Connection.cmd, picks H and does what the red lines say.', 'Then test again.'
    } else {
        Fix "Nothing answers at that address." "Read the address again with the host. It is next to the host's name in the Radmin VPN app.",
            'In the Radmin VPN app you must both be in the same network, and the host must show as online.', 'If it still fails, the host switches Radmin VPN off and on with its power button. Then test again.'
    }
}

function Invoke-Check($role) {
    $script:Fixes = 0
    Write-Host ''
    Write-Host "CHECKING THIS PC ($(if ($role -eq 'Host') { 'you are hosting' } else { 'you are joining' }))" -ForegroundColor Cyan
    $game = @{ Steam = $null; Exe = $null }; $radmin = $null
    Try-Check 'the mod files' { Test-Kit }
    Try-Check 'the game' { $script:g = Find-Game; Test-Game $script:g }
    if (Test-Path variable:script:g) { $game = $script:g }
    Try-Check 'Steam' {
        if (@(Get-Process -Name steam -ErrorAction SilentlyContinue).Count) { Ok 'Steam is running. Make sure you are signed in.' }
        elseif ($game.Steam) { Fix 'Steam is not running.' 'Open Steam and sign in.' }
    }
    Try-Check 'Radmin VPN' { $script:r = Get-Radmin; Test-Radmin $script:r }
    if (Test-Path variable:script:r) { $radmin = $script:r }
    if ($role -eq 'Host') {
        if ($radmin -and $radmin.Up) { Try-Check 'Windows Firewall' { Test-Firewall $game.Exe $radmin } }
        Try-Check 'the port' { Test-HostSide $radmin $game.Exe }
    }
    elseif ($LocalTest -or ($radmin -and $radmin.Up)) { Write-Host ''; Try-Check 'the connection' { Test-GuestSide $radmin } }
    Write-Host ''
    if ($script:Fixes) { Write-Host "$($script:Fixes) thing(s) to fix. Start with the first red line, then check again." -ForegroundColor Red }
    else { Write-Host 'Nothing to fix on this PC.' -ForegroundColor Green }
}

Write-Host 'CO-OP CONNECTION CHECK   (looks only, changes nothing on your PC)' -ForegroundColor Cyan
while ($true) {
    if (-not $Role) {
        Write-Host ''
        Write-Host 'H = I am hosting (my friend joins me)'
        Write-Host 'J = I am joining my friend'
        $a = Ask 'Type H or J and press Enter (just Enter closes)'
        if (-not $a) { break }
        $Role = switch -Regex ($a) { '^h' { 'Host' } '^j' { 'Join' } default { '' } }
        if (-not $Role) { continue }
    }
    Invoke-Check $Role
    if ($Once) { break }
    Write-Host ''
    $a = Ask 'R = check again, M = back to hosting or joining, just Enter closes'
    if ($a -match '^m') { $Role = '' } elseif ($a -notmatch '^r') { break }
}
if ($script:Fixes) { exit 3 }
exit 0
