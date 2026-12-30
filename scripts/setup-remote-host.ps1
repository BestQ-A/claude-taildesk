#Requires -Version 7.0
<#
.SYNOPSIS
Inspect Windows remote prerequisites and print manual setup steps.
#>
[CmdletBinding()]
param([switch]$DryRun)

$ErrorActionPreference = 'Stop'
function Find-Application([string]$Name, [string]$KnownPath = '') {
    return ($KnownPath -and (Test-Path -LiteralPath $KnownPath -PathType Leaf)) -or
        [bool](Get-Command $Name -CommandType Application -ErrorAction SilentlyContinue)
}

function Get-SessionIndex([string]$Parent, [string]$Relative) {
    if (!$Parent) { return @{exists=$false; indexed=0} }
    $path = Join-Path $Parent $Relative
    if (!(Test-Path -LiteralPath $path -PathType Container)) { return @{exists=$false; indexed=0} }
    try {
        $files = @(Get-ChildItem -LiteralPath $path -Recurse -File -Filter 'local_*.json')
        return @{exists=$true; indexed=$files.Count}
    } catch {
        return @{exists=$true; indexed=$null}
    }
}

function Service-State([string]$Name) {
    $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if ($service) { return $service.Status.ToString() }
    return 'Missing'
}

if (!$IsWindows) { throw 'Run the setup preflight on a Windows remote host.' }
$tailscalePath = Join-Path $env:ProgramFiles 'Tailscale/tailscale.exe'
$source3p = Get-SessionIndex $env:LOCALAPPDATA 'Claude-3p/claude-code-sessions'
$sourceOfficial = Get-SessionIndex $env:APPDATA 'Claude/claude-code-sessions'
$defaultRule = 'Unknown'
$scopedRule = 'Unknown'
if (Get-Command Get-NetFirewallRule -ErrorAction SilentlyContinue) {
    try {
        $effectiveRules = @(Get-NetFirewallRule -PolicyStore ActiveStore -Direction Inbound)
        $stock = @($effectiveRules | Where-Object Name -eq 'OpenSSH-Server-In-TCP')
        $defaultRule = if (!$stock.Count) { 'Missing' } elseif ($stock.Enabled -contains 'True') { 'Enabled' } else { 'Disabled' }
        $candidate = @($effectiveRules | Where-Object Name -eq 'ClaudeTailDesk-Tailnet-SSH')
        if (!$candidate.Count) { $scopedRule = 'Missing' }
        elseif ($candidate.Count -eq 1) {
            $addresses = @($candidate | Get-NetFirewallAddressFilter | ForEach-Object RemoteAddress)
            $ports = @($candidate | Get-NetFirewallPortFilter)
            $scopedRule = if ($addresses.Count -eq 1 -and $addresses[0] -in @('100.64.0.0/10','100.64.0.0/255.192.0.0') -and
                $candidate[0].Enabled -eq 'True' -and $candidate[0].Action -eq 'Allow' -and
                $ports.Count -eq 1 -and $ports[0].Protocol -eq 'TCP' -and $ports[0].LocalPort -eq '22') { 'Scoped' } else { 'Review' }
        } else { $scopedRule = 'Review' }
    } catch {
        $defaultRule = 'Unknown'
        $scopedRule = 'Unknown'
    }
}
[pscustomobject]@{
    mode=if ($DryRun) {'dry_run'} else {'preflight'}
    sshd=Service-State 'sshd'; python=Find-Application 'python.exe'; git=Find-Application 'git.exe'
    powershell=Find-Application 'pwsh.exe'; tailscale=Find-Application 'tailscale.exe' $tailscalePath
    tailscaleService=Service-State 'Tailscale'; claudeThirdPartyIndex=$source3p.exists
    claudeThirdPartyCount=$source3p.indexed; claudeOfficialIndex=$sourceOfficial.exists
    claudeOfficialCount=$sourceOfficial.indexed; defaultSshRule=$defaultRule; tailnetRule=$scopedRule
    changes=0
}

Write-Host @"
Review docs/TAILSCALE_SETUP.md and the effective inbound firewall policy before applying any commands.
For a new TCP 22 installation intended only for Tailnet IPv4, run the following from an elevated local console.
If the named rules already exist, inspect their effective scope before updating them.

Add-WindowsCapability -Online -Name OpenSSH.Server~~~~0.0.1.0
Get-NetFirewallRule -Name OpenSSH-Server-In-TCP -ErrorAction SilentlyContinue | Disable-NetFirewallRule
New-NetFirewallRule -Name ClaudeTailDesk-Tailnet-SSH -DisplayName 'SSH from Tailnet IPv4' -Direction Inbound -Protocol TCP -LocalPort 22 -RemoteAddress '100.64.0.0/10' -Action Allow -Profile Any
Set-Service -Name sshd -StartupType Automatic
Start-Service -Name sshd

Install the SSH user's public key, verify its ACL and have the client independently verify the server fingerprint.
Install Python and run the doctor from the client with the intended SSH account. Git and PowerShell 7 enable the corresponding features.
"@
