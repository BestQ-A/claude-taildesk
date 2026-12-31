# Extract only the pure policy functions and Operate. Stub process enumeration and reject all UIA loading.
param([string]$OutDir)
$ErrorActionPreference = 'Stop'
if (!$OutDir) {
    $project = [xml](Get-Content -LiteralPath "$PSScriptRoot/../client/ClaudeTailDesk.csproj" -Raw -Encoding UTF8)
    $OutDir = "$PSScriptRoot/../checks/release-$($project.Project.PropertyGroup.Version)"
}

function Import-TestFunctions([string]$FileName, [string[]]$Names) {
    $file = Join-Path "$PSScriptRoot/../remote" $FileName
    $errors = $null
    $parsed = [Management.Automation.Language.Parser]::ParseInput([IO.File]::ReadAllText($file),[ref]$null,[ref]$errors)
    if ($errors.Count) { throw "Could not parse $FileName" }
    foreach ($name in $Names) {
        $matches = @($parsed.FindAll({
            param($item)
            $item -is [Management.Automation.Language.FunctionDefinitionAst] -and $item.Name -ceq $name
        },$false))
        if ($matches.Count -ne 1) { throw "Expected one $name in $FileName" }
        $matches[0].Extent.Text
    }
}

$guardSource = @(Import-TestFunctions 'window.ps1' @('Test-WindowRequest','Test-WindowVersion','Operate')
                 Import-TestFunctions 'interactive.ps1' @('Test-InteractiveRequest','New-BridgePipe','Resolve-ClaudeSession')
                 Import-TestFunctions '../scripts/doctor.ps1' @('Write-DoctorInput'))
. ([scriptblock]::Create(($guardSource -join [char]10)))

# Exercise the actual asynchronous stdin writer without starting a network process.
$stream = [IO.MemoryStream]::new()
$writer = [IO.StreamWriter]::new($stream,[Text.UTF8Encoding]::new($false))
try {
    $body = '{"action":"doctor"}'
    $extra = @(Write-DoctorInput $writer $body)
    if ($extra.Count -ne 0 -or [Text.Encoding]::UTF8.GetString($stream.ToArray()) -cne ($body + [char]10)) {
        throw 'The doctor writer must send one line and emit no extra JSON object.'
    }
} finally { $writer.Dispose(); $stream.Dispose() }

function Get-Process {
    [CmdletBinding()]
    param([int]$Id,[string]$Name)
    if ($Id) {
        if ($Id -ne $PID) { throw 'Unexpected process ID' }
        return [pscustomobject]@{SessionId=771}
    }
    if ($Name -ne 'claude') { throw 'Unexpected process name' }
    if ($null -ne $sessionFixtures) { return $sessionFixtures }
    if ($syntheticWindow) {
        $fake = [pscustomobject]@{SessionId=771;
                                 Path="$env:LOCALAPPDATA\AnthropicClaude\app-20.1\Claude.exe";ProductVersion='20.1'}
        $fake | Add-Member -MemberType ScriptProperty -Name MainWindowHandle -Value {
            $script:windowOperations++
            throw 'A rejected request tried to obtain a main window handle'
        }
        return $fake
    }
}
$cases = @(
    @{Name='model_pin'; Override=@{action='set_model';expectedHost=''}; Error='host_unpinned'}
    @{Name='model_version'; Override=@{action='set_model';model='custom-model-alpha';modelLabel='Alpha Model'}; Error='version_unsupported'; Window=$true}
    @{Name='model_auto'; Override=@{action='set_model';sessionSource='auto'}; Error='invalid_source'}
    @{Name='model_missing'; Override=@{action='set_model';modelLabel='Alpha Model'}; Error='invalid_model'}
    @{Name='model_control'; Override=@{action='set_model';model='custom-model-alpha';modelLabel="Alpha`nModel"}; Error='invalid_model'}
    @{Name='empty_pin'; Override=@{expectedHost=''}; Error='host_unpinned'}
    @{Name='wrong_host'; Override=@{expectedHost='GPU-NODE-B'}; Error='host'}
    @{Name='source_traversal'; Override=@{sessionSource='../../outside'}; Error='invalid_source'}
    @{Name='version_not_allowed'; Override=@{}; Error='version_unsupported'; Window=$true}
    @{Name='malformed_version'; Override=@{allowedVersions=@('20.3155.2','20.1 -extra')}; Error='invalid_versions'}
    @{Name='legal_reaches_next_guard'; Override=@{sessionSource='claude-official';allowedVersions=@('20.1')}; Error='window_count'}
    @{Name='no_implicit_write_source'; Override=@{sessionSource='auto'}; Error='invalid_source'}
    @{Name='scalar_version'; Override=@{allowedVersions='20.3155.2'}; Error='invalid_versions'}
)
$originalComputerName = $env:COMPUTERNAME
$originalLocalAppData = $env:LOCALAPPDATA
$env:COMPUTERNAME = 'WORKSTATION-A'
$env:LOCALAPPDATA = [IO.Path]::Combine([IO.Path]::GetTempPath(),'window-guard-no-files')
try {
    $tag = 'KClaude-UI-' + [Guid]::NewGuid().ToString('N')
    $server = New-BridgePipe $tag
    $client = [IO.Pipes.NamedPipeClientStream]::new('.', $tag, 'InOut')
    try {
        $waiting = $server.WaitForConnectionAsync()
        $client.Connect(2000)
        if (!$waiting.Wait(2000) -or !$server.IsConnected) { throw 'Same-user pipe did not connect' }
        $buffer = [byte[]]::new(1)
        $read = $server.ReadAsync($buffer,0,1)
        $send = $client.WriteAsync([byte[]]@(42),0,1)
        if (!$send.Wait(2000) -or !$read.Wait(2000) -or $read.Result -ne 1 -or $buffer[0] -ne 42) { throw 'Same-user pipe did not transfer data' }
        $acl = if ('System.IO.Pipes.PipesAclExtensions' -as [type]) {
            [IO.Pipes.PipesAclExtensions]::GetAccessControl($server)
        } else { $server.GetAccessControl() }
        $rules = $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])
        if (!$acl.AreAccessRulesProtected -or $rules.Count -ne 1 -or $rules[0].IdentityReference.Value -ne [Security.Principal.WindowsIdentity]::GetCurrent().User.Value -or
            $rules[0].AccessControlType -ne 'Allow') { throw 'Unexpected pipe DACL' }
    } finally { $client.Dispose(); $server.Dispose() }

    # Exercise the elevated branch without changing the process token. Read the
    # kernel label, since PipeSecurity can silently strip mandatory label ACEs.
    if (!('TailDesk.PipeProbe' -as [type])) {
        Add-Type -Namespace TailDesk -Name PipeProbe -MemberDefinition @"
[System.Runtime.InteropServices.DllImport("advapi32.dll")]
public static extern uint GetSecurityInfo(System.Runtime.InteropServices.SafeHandle handle,
    int type, uint info, System.IntPtr owner, System.IntPtr group, System.IntPtr dacl,
    out System.IntPtr sacl, out System.IntPtr descriptor);
[System.Runtime.InteropServices.DllImport("kernel32.dll")]
public static extern System.IntPtr LocalFree(System.IntPtr memory);
"@
    }
    $testPipe = (Get-Command New-BridgePipe).Definition.Replace('if ($isAdmin) {','if ($true) {')
    $labeled = & ([scriptblock]::Create($testPipe)) ($tag+'-label')
    $zero = $descriptor = $sacl = [IntPtr]::Zero
    try {
        $code = [TailDesk.PipeProbe]::GetSecurityInfo($labeled.SafePipeHandle,6,16,$zero,$zero,$zero,[ref]$sacl,[ref]$descriptor)
        if ($code -ne 0 -or $sacl -eq $zero) { throw 'Missing pipe integrity label' }
        $bytes = [byte[]]::new([Runtime.InteropServices.Marshal]::ReadInt16($sacl,2))
        [Runtime.InteropServices.Marshal]::Copy($sacl,$bytes,0,$bytes.Length)
        $expected = [Security.AccessControl.RawSecurityDescriptor]::new('S:(ML;;NW;;;ME)').SystemAcl
        $label = [byte[]]::new($expected.BinaryLength)
        $expected.GetBinaryForm($label,0)
        if (($bytes -join ',') -ne ($label -join ',')) { throw 'Unexpected pipe integrity label' }
    } finally {
        if ($descriptor -ne $zero) { [void][TailDesk.PipeProbe]::LocalFree($descriptor) }
        $labeled.Dispose()
    }

    $source = Get-Content -Raw -Encoding UTF8 -LiteralPath "$PSScriptRoot/../remote/interactive.ps1"
    $loader = ($source -split '\$loader = @''\r?\n',2)[1] -split '\r?\n''@',2
    $prefix = [regex]::Match($source, '\$action.Arguments = ''([^'']+)'' \+ \$command')
    $stub = $loader[0].Replace('__BOOT__',$tag)
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($stub))
    if (!$prefix.Success -or !$stub.Contains($tag) -or ($prefix.Groups[1].Value + $encoded).Length -ge 4000 -or
        !$source.Contains('$task.RunEx($null, 4, $targetSession, $null)') -or !$source.Contains('$task.Run($null)') -or
        !$source.Contains('S:(ML;;NW;;;ME)') -or !$source.Contains('D:P(A;;GA;;;$sid)') -or
        !$source.Contains('Principal.LogonType = 3') -or !$source.Contains('Principal.RunLevel = 0')) {
        throw 'Unexpected desktop bootstrap or task policy'
    }
    if ((Test-WindowVersion @{} '20.3155.2') -or (Test-WindowVersion @{} '20.10192.1') -or
        (Test-WindowVersion @{} '20.9999.0').error -ne 'version_unsupported') { throw 'Unexpected default policy' }
    $desktop = "$env:LOCALAPPDATA\AnthropicClaude\app-20.10192.1\Claude.exe"
    $sessionFixtures = @(
        [pscustomobject]@{SessionId=0; Path=$desktop}
        [pscustomobject]@{SessionId=1; Path="$env:LOCALAPPDATA\Claude-3p\claude-code\bin\claude.exe"}
        [pscustomobject]@{SessionId=2; Path="$env:LOCALAPPDATA\AnthropicClaude\app-beta\Claude.exe"}
        [pscustomobject]@{SessionId=3; Path=$null}
    )
    if ($null -ne (Resolve-ClaudeSession)) { throw 'No desktop should match' }
    $sessionFixtures += [pscustomobject]@{SessionId=14; Path=$desktop}
    $sessionFixtures += [pscustomobject]@{SessionId=14; Path=$desktop.ToUpperInvariant()}
    if ((Resolve-ClaudeSession) -ne 14) { throw 'Expected exactly session 14' }
    $sessionFixtures += [pscustomobject]@{SessionId=15; Path=$desktop}
    if ($null -ne (Resolve-ClaudeSession)) { throw 'Ambiguous sessions must not be targeted' }
    $sessionFixtures = $null
    function Add-Type {
        param([string[]]$AssemblyName)
        $script:windowOperations++
        throw 'A rejected request reached UI Automation'
    }
    $rows = @(foreach ($case in $cases) {
        $script:windowOperations=0
        $syntheticWindow=[bool]$case.Window
        $req = @{action='draft'; expectedHost='workstation-a';sessionSource='claude-3p'}
        foreach ($key in $case.Override.Keys) { $req[$key]=$case.Override[$key] }
        $bridge = Test-InteractiveRequest $req $env:COMPUTERNAME
        $result = Operate
        if ($result.error -cne $case.Error -or $script:windowOperations -ne 0) {
            throw "Window guard failed for $($case.Name)"
        }
        if ($case.Error -cnotin @('version_unsupported','window_count')) {
            if ($bridge.error -cne $case.Error) { throw "Bridge guard failed for $($case.Name)" }
        } elseif ($bridge) {
            throw "Bridge guard rejected valid parameters for $($case.Name)"
        }
        if ($case.Error -ceq 'version_unsupported' -and $result.version -cne '20.1') {
            throw 'The version guard did not report the running version'
        }
        [pscustomobject]@{case=$case.Name;error=$result.error;windowOperations=$script:windowOperations}
    })
    $rows += foreach ($name in 'bridge_pipe','bridge_label','bridge_stub','default_versions','session_none','session_unique','session_multiple') {
        [pscustomobject]@{case=$name;error=$null;windowOperations=0}
    }
} finally {
    $env:COMPUTERNAME = $originalComputerName
    $env:LOCALAPPDATA = $originalLocalAppData
}
[void][IO.Directory]::CreateDirectory($OutDir)
$rows | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $OutDir 'host-guards.json') -Encoding utf8
$rows | Format-Table -AutoSize
