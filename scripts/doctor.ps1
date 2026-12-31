#Requires -Version 7.0
<#
.SYNOPSIS
Read-only Windows remote health check. Runs one SSH process and one doctor request.
#>
[CmdletBinding()]
param(
    [string]$Target,
    [string]$ExpectedHost,
    [string]$User,
    [ValidateRange(1,65535)][int]$Port,
    [ValidateSet('auto','claude-3p','claude-official')][string]$SessionSource = 'auto',
    [string[]]$AllowedVersions,
    [switch]$Json,
    [switch]$Offline
)

$ErrorActionPreference = 'Stop'
$script:doctorError = $null
$reader = Join-Path (Split-Path -Parent $PSScriptRoot) 'remote/reader.py'
$name = '[A-Za-z0-9_][A-Za-z0-9_.-]{0,252}'
$account = '[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}'
$versionPattern = '\A[0-9]+(?:\.[0-9]+){1,3}\z'
$computerPattern = '\A[A-Za-z0-9][A-Za-z0-9-]{0,62}\z'
$ssh = Get-Command ssh.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
$sshPath = $ssh.Source
foreach ($base in $env:ProgramFiles, [Environment]::SystemDirectory) {
    if (!$base) { continue }
    $candidate = Join-Path $base 'OpenSSH/ssh.exe'
    if (Test-Path -LiteralPath $candidate -PathType Leaf) {
        $sshPath = $candidate
        break
    }
}
$tailscale = Get-Command tailscale.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
$tailscaleInstalled = [bool]$tailscale -or ($env:ProgramFiles -and
    (Test-Path -LiteralPath (Join-Path $env:ProgramFiles 'Tailscale/tailscale.exe') -PathType Leaf))
$python = Get-Command python.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1

function Stop-Doctor([string]$Code) {
    $script:doctorError = $Code
    throw [InvalidOperationException]::new($Code)
}

function Write-DoctorInput([IO.TextWriter]$Writer, [string]$Body) {
    # Task.GetResult can emit VoidTaskResult to the PowerShell success stream.
    # Only the health report may reach ConvertTo-Json.
    [void]$Writer.WriteAsync($Body + [char]10).WaitAsync([timespan]::FromSeconds(12)).GetAwaiter().GetResult()
    $Writer.Close()
}

function Get-HealthReport {
    if ((!$Offline -or $Target) -and $Target -cnotmatch "\A(?:$account@)?$name\z") { Stop-Doctor 'invalid_target' }
    if ($User -and ($User -cnotmatch "\A$account\z" -or $Target.Contains('@'))) { Stop-Doctor 'invalid_user' }
    if ($ExpectedHost -and $ExpectedHost -cnotmatch $computerPattern) { Stop-Doctor 'invalid_expected_host' }
    if ($AllowedVersions.Count -gt 64 -or ($AllowedVersions -and @($AllowedVersions | Where-Object {
        !$_.Length -or $_.Length -gt 40 -or $_ -cnotmatch $versionPattern
    }).Count)) { Stop-Doctor 'invalid_versions' }
    if (!(Test-Path -LiteralPath $reader -PathType Leaf)) { Stop-Doctor 'reader_missing' }
    if ($Offline) {
        return [ordered]@{
            ok=$true; mode='offline'; sshAvailable=[bool]$sshPath; tailscaleAvailable=$tailscaleInstalled
            localPythonAvailable=[bool]$python; readerAvailable=$true; sshConnections=0; windowOperations=0
        }
    }
    if (!$sshPath) { Stop-Doctor 'ssh_missing' }
    $destination = if ($User) { "$User@$Target" } else { $Target }
    $bootstrap = 'python.exe -I -u -X utf8 -c "import sys,base64;exec(compile(base64.b64decode(sys.stdin.buffer.readline()),''reader.py'',''exec''))"'
    $start = [Diagnostics.ProcessStartInfo]::new($sshPath)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
    $start.StandardOutputEncoding = [Text.Encoding]::UTF8
    foreach ($argument in '-T','-o','BatchMode=yes','-o','ConnectTimeout=10',
        '-o','ServerAliveInterval=10','-o','ServerAliveCountMax=2','-o','StrictHostKeyChecking=yes',
        '-o','ClearAllForwardings=yes','-o','ForwardAgent=no','-o','ForwardX11=no') { $start.ArgumentList.Add($argument) }
    if ($Port) {
        $start.ArgumentList.Add('-p')
        $start.ArgumentList.Add([string]$Port)
    }
    foreach ($argument in '--', $destination, $bootstrap) { $start.ArgumentList.Add($argument) }
    $request = @{action='doctor'; expectedHost=$ExpectedHost; sessionSource=$SessionSource.ToLowerInvariant()}
    if ($AllowedVersions) { $request.allowedVersions = $AllowedVersions }
    $entry = [Convert]::ToBase64String([IO.File]::ReadAllBytes($reader))
    $body = @($entry, '{"host":"","ui":""}', ($request | ConvertTo-Json -Compress)) -join [char]10
    $process = [Diagnostics.Process]::Start($start)
    try {
        $out = $process.StandardOutput.ReadToEndAsync()
        $err = $process.StandardError.ReadToEndAsync()
        try {
            Write-DoctorInput $process.StandardInput $body
        } catch {
            $cause = $_.Exception.GetBaseException()
            if ($cause -is [TimeoutException]) { Stop-Doctor 'timeout' }
            if ($cause -isnot [IO.IOException]) { throw }
        }
        if (!$process.WaitForExit(25000)) { Stop-Doctor 'timeout' }
        $output = $out.GetAwaiter().GetResult().Trim()
        if ($process.ExitCode -ne 0) {
            $diagnostic = $err.GetAwaiter().GetResult()
            if ($diagnostic -match 'host key verification failed|host identification has changed') { Stop-Doctor 'host_key' }
            if ($diagnostic -match 'permission denied|authentication failed') { Stop-Doctor 'auth' }
            if ($diagnostic -match '(?s)(?:python\.exe.{0,100}not recognized|python was not found|cannot find.{0,100}python)') { Stop-Doctor 'python_missing' }
            if ($diagnostic -match 'timed out') { Stop-Doctor 'timeout' }
            if ($diagnostic -match 'could not resolve|connection refused|no route|network is unreachable') { Stop-Doctor 'unreachable' }
            Stop-Doctor 'connection'
        }
        if (!$output -or $output.Length -gt 16384) { Stop-Doctor 'protocol' }
        try { $response = $output | ConvertFrom-Json -AsHashtable -Depth 8 }
        catch { Stop-Doctor 'protocol' }
        if ($response.error -ceq 'host') { Stop-Doctor 'host' }
        if ($response.error -ceq 'source') { Stop-Doctor 'source' }
        if ($response.ok -isnot [bool] -or !$response.ok -or $response.computerName -cnotmatch $computerPattern -or
            $response.pythonVersion -cnotmatch $versionPattern -or $response.osPlatform -cne 'win32' -or
            $response.selectedSource -cnotin @('claude-3p','claude-official')) { Stop-Doctor 'protocol' }
        foreach ($field in 'expectedHostMatch','allowedVersionMatch','gitAvailable','powershellAvailable') {
            if ($response[$field] -isnot [bool]) { Stop-Doctor 'protocol' }
        }
        if ($response.modelCount -isnot [long] -or $response.modelCount -lt 0 -or $response.modelCount -gt 64) {
            Stop-Doctor 'protocol'
        }
        $versions = @($response.desktopVersions)
        if ($versions.Count -gt 64 -or @($versions | Where-Object { $_ -cnotmatch $versionPattern }).Count -or
            ($response.runningVersion -and $response.runningVersion -cnotmatch $versionPattern)) { Stop-Doctor 'protocol' }
        $counts = [ordered]@{}
        $expectedSources = if ($SessionSource -eq 'auto') { 'claude-3p','claude-official' } else { $SessionSource.ToLowerInvariant() }
        foreach ($source in $expectedSources) {
            $detail = $response.sources[$source]
            if ($detail['exists'] -isnot [bool] -or $detail['count'] -isnot [long] -or $detail['count'] -lt 0) { Stop-Doctor 'protocol' }
            $counts[$source] = @{exists=$detail['exists']; count=$detail['count']}
        }
        return [ordered]@{
            ok=$true; mode='live'; computerName=$response.computerName; expectedHostMatch=$response.expectedHostMatch
            pythonVersion=$response.pythonVersion; osPlatform=$response.osPlatform; sources=$counts
            selectedSource=$response.selectedSource; modelCount=$response.modelCount; desktopVersions=$versions; runningVersion=$response.runningVersion
            allowedVersionMatch=$response.allowedVersionMatch; gitAvailable=$response.gitAvailable
            powershellAvailable=$response.powershellAvailable; sshConnections=1; windowOperations=0
        }
    } finally {
        if (!$process.HasExited) {
            try { $process.Kill() } catch [InvalidOperationException] { }
        }
        $process.Dispose()
    }
}

try {
    $report = Get-HealthReport
    if ($report -isnot [Collections.IDictionary]) { Stop-Doctor 'protocol' }
}
catch {
    $code = if ($script:doctorError) { $script:doctorError } else { 'connection' }
    $report = [ordered]@{ok=$false; error=$code; windowOperations=0}
}
if ($Json) { $report | ConvertTo-Json -Depth 5 }
else { [pscustomobject]$report }
if (!$report.ok) { exit 1 }

