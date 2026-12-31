# Read one request from stdin. Send only the fixed, locally bundled UIA script
# to the signed-in user's standard desktop. No password, service or trigger.
$ErrorActionPreference = 'Stop'
$WarningPreference = 'SilentlyContinue'
$ProgressPreference = 'SilentlyContinue'
function Test-InteractiveRequest($inputRequest, [string]$computerName) {
    if ($inputRequest.expectedHost -isnot [string] -or [string]::IsNullOrWhiteSpace($inputRequest.expectedHost)) {
        return @{error='host_unpinned'}
    }
    if (![string]::Equals($inputRequest.expectedHost,$computerName,[StringComparison]::OrdinalIgnoreCase)) {
        return @{error='host'}
    }
    if ($inputRequest.sessionSource -isnot [string] -or $inputRequest.sessionSource -cnotin @('claude-3p','claude-official')) {
        return @{error='invalid_source'}
    }
    if ($null -ne $inputRequest.allowedVersions -and $inputRequest.allowedVersions -isnot [array]) {
        return @{error='invalid_versions'}
    }
    foreach ($version in $inputRequest.allowedVersions) {
        if ($version -isnot [string] -or $version -cnotmatch '\A[0-9]+(?:\.[0-9]+){1,3}\z') {
            return @{error='invalid_versions'}
        }
    }
    if ($inputRequest.action -ceq 'set_model') {
        foreach ($value in @($inputRequest.model,$inputRequest.modelLabel)) {
            if ($value -isnot [string] -or [string]::IsNullOrWhiteSpace($value) -or $value -match '[\x00-\x1f\x7f]') {
                return @{error='invalid_model'}
            }
        }
    }
    if ($inputRequest.action -cnotin @('check','observe','select','draft','clear','prepare','commit','refocus','set_model')) {
        return @{error='unknown'}
    }
}
function New-BridgePipe([string]$Name) {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        $sid = $identity.User.Value
        $isAdmin = [Security.Principal.WindowsPrincipal]::new($identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    } finally { $identity.Dispose() }

    $async = [IO.Pipes.PipeOptions]::Asynchronous
    $ownerOnly = "O:$($sid)G:$($sid)D:P(A;;GA;;;$sid)"
    if ($isAdmin) {
        try {
            $ps = [IO.Pipes.PipeSecurity]::new()
            $sddl = $ownerOnly + 'S:(ML;;NW;;;ME)'
            $ps.SetSecurityDescriptorSddlForm($sddl)
            $factory = 'System.IO.Pipes.NamedPipeServerStreamAcl' -as [type]
            $serialized = [Security.AccessControl.RawSecurityDescriptor]::new($ps.GetSecurityDescriptorBinaryForm(),0)
            if ($serialized.SystemAcl.Count -eq 1) {
                if ($factory) {
                    return [IO.Pipes.NamedPipeServerStreamAcl]::Create($Name, 'InOut', 1, 'Byte', $async, 0, 0, $ps)
                }
                return [IO.Pipes.NamedPipeServerStream]::new($Name, 'InOut', 1, 'Byte', $async, 0, 0, $ps)
            }

            # Some runtimes discard the mandatory ACE in PipeSecurity. Create with the
            # protected DACL, then set only the label on our handle before listening.
            if (!('TailDesk.PipeLabel' -as [type])) {
                Add-Type -Namespace TailDesk -Name PipeLabel -MemberDefinition @"
[System.Runtime.InteropServices.DllImport("advapi32.dll")]
public static extern uint SetSecurityInfo(System.Runtime.InteropServices.SafeHandle handle,
    int type, uint info, System.IntPtr owner, System.IntPtr group, System.IntPtr dacl, byte[] sacl);
"@
            }
            $ps = [IO.Pipes.PipeSecurity]::new()
            $ps.SetSecurityDescriptorSddlForm($ownerOnly)
            $acl = [Security.AccessControl.RawSecurityDescriptor]::new($sddl).SystemAcl
            $bytes = [byte[]]::new($acl.BinaryLength)
            $acl.GetBinaryForm($bytes,0)
            # WRITE_OWNER is required for LABEL_SECURITY_INFORMATION on this handle.
            $pipe = if ($factory) {
                [IO.Pipes.NamedPipeServerStreamAcl]::Create($Name, 'InOut', 1, 'Byte', $async, 0, 0, $ps, 'None', 'TakeOwnership')
            } else {
                [IO.Pipes.NamedPipeServerStream]::new($Name, 'InOut', 1, 'Byte', $async, 0, 0, $ps, 'None', 'TakeOwnership')
            }
            try {
                $zero = [IntPtr]::Zero
                $code = [TailDesk.PipeLabel]::SetSecurityInfo($pipe.SafePipeHandle,6,16,$zero,$zero,$zero,$bytes)
                if ($code -ne 0) { throw [UnauthorizedAccessException]::new() }
                return $pipe
            } catch { $pipe.Dispose(); throw }
        } catch [UnauthorizedAccessException], [Management.Automation.MethodInvocationException] {
            # A restricted token may not set a label. Never broaden the DACL.
        }
    }
    if ([Enum]::IsDefined([IO.Pipes.PipeOptions], 'CurrentUserOnly')) {
        # CurrentUserOnly supplies the single user ACE but leaves inheritance enabled.
        # Request WRITE_DAC on the server handle only, to protect that same DACL.
        $options = [IO.Pipes.PipeOptions]::CurrentUserOnly -bor $async
        $pipe = [IO.Pipes.NamedPipeServerStreamAcl]::Create($Name, 'InOut', 1, 'Byte', $options, 0, 0, $null, 'None', 'ChangePermissions')
        try {
            $acl = [IO.Pipes.PipesAclExtensions]::GetAccessControl($pipe)
            $acl.SetAccessRuleProtection($true,$false)
            [IO.Pipes.PipesAclExtensions]::SetAccessControl($pipe,$acl)
            return $pipe
        } catch { $pipe.Dispose(); throw }
    }
    # .NET Framework (Windows PowerShell 5.1) lacks CurrentUserOnly.
    $ps = [IO.Pipes.PipeSecurity]::new()
    $ps.SetSecurityDescriptorSddlForm($ownerOnly)
    return [IO.Pipes.NamedPipeServerStream]::new($Name, 'InOut', 1, 'Byte', $async, 0, 0, $ps)
}

function Resolve-ClaudeSession {
    $root = "$env:LOCALAPPDATA\AnthropicClaude"
    $sessions = @(Get-Process -Name claude -ErrorAction Ignore | Where-Object {
        $path = $_.Path
        $_.SessionId -gt 0 -and $path -and
            $path.StartsWith("$root\", [StringComparison]::OrdinalIgnoreCase) -and
            $path.Substring($root.Length) -match '^\\app-[0-9]+(?:\.[0-9]+){1,3}\\Claude\.exe$'
    } | Select-Object -ExpandProperty SessionId -Unique)
    if ($sessions.Count -eq 1) { return [int]$sessions[0] }
    return $null
}

[Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$req = [Console]::In.ReadToEnd() | ConvertFrom-Json
$denied = Test-InteractiveRequest $req.input $env:COMPUTERNAME
if ($denied) { $denied | ConvertTo-Json -Compress; return }
$tag = 'KClaude-UI-' + [Guid]::NewGuid().ToString('N')
$tag2 = $tag + '-ui'
$boot = $bridge = $null
$me = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$created = $false
$phase = 'setup'
try {
    $script = $req.script.Replace('__PIPE__', $tag2)
    if ($script.Length -gt 24000) { throw 'length' }
    $boot = New-BridgePipe $tag
    $bridge = New-BridgePipe $tag2
    $service = New-Object -ComObject Schedule.Service
    $service.Connect()
    $folder = $service.GetFolder('\')
    $def = $service.NewTask(0)
    $def.RegistrationInfo.Description = 'Claude Desktop · single same-user window request'
    $def.Principal.UserId = $me
    $def.Principal.LogonType = 3 # InteractiveToken
    $def.Principal.RunLevel = 0 # LeastPrivilege
    $def.Settings.ExecutionTimeLimit = 'PT1M'
    $def.Settings.DisallowStartIfOnBatteries = $false
    $def.Settings.StopIfGoingOnBatteries = $false
    $action = $def.Actions.Create(0)
    $action.Path = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
    $loader = @'
$p=[IO.Pipes.NamedPipeClientStream]::new('.','__BOOT__','InOut')
try {
    $p.Connect(5000)
    $s=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String([IO.StreamReader]::new($p).ReadLine()))
} finally { $p.Dispose() }
& ([ScriptBlock]::Create($s))
'@
    $command = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($loader.Replace('__BOOT__',$tag)))
    if ($command.Length -gt 4000) { throw 'length' }
    $action.Arguments = '-NoLogo -NoProfile -STA -WindowStyle Hidden -NonInteractive -EncodedCommand ' + $command
    $phase = 'register'
    $task = $folder.RegisterTaskDefinition($tag, $def, 2, $me, $null, 3)
    $created = $true
    $phase = 'launch'
    $bootConnect = $boot.WaitForConnectionAsync()
    $uiConnect = $bridge.WaitForConnectionAsync()
    $targetSession = Resolve-ClaudeSession
    if ($null -ne $targetSession) {
        $job = $task.RunEx($null, 4, $targetSession, $null) # TASK_RUN_USE_SESSION_ID
    } else {
        $job = $task.Run($null)
    }
    if (!$bootConnect.Wait(9000)) { throw 'timeout' }
    $folder.DeleteTask($tag, 0)
    $created = $false
    $bootstrap = [IO.StreamWriter]::new($boot,[Text.UTF8Encoding]::new($false))
    $bootstrap.WriteLine([Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($script)))
    $bootstrap.Flush()
    $boot.Dispose()
    $boot = $null
    if (!$uiConnect.Wait(9000)) { throw 'timeout' }
    $phase = 'ui'
    $reader = [IO.StreamReader]::new($bridge,[Text.UTF8Encoding]::new($false))
    $writer = [IO.StreamWriter]::new($bridge,[Text.UTF8Encoding]::new($false))
    $writer.WriteLine(($req.input | ConvertTo-Json -Compress))
    $writer.Flush()
    $read = $reader.ReadLineAsync()
    if (!$read.Wait(35000) -or !$read.Result) { throw 'timeout' }
    $read.Result
} catch {
    @{error="desktop_$phase";code=$_.Exception.HResult;line=$_.InvocationInfo.ScriptLineNumber} | ConvertTo-Json -Compress
} finally {
    try { if ($created) { $folder.DeleteTask($tag, 0) } }
    finally {
        if ($boot) { $boot.Dispose() }
        if ($bridge) { $bridge.Dispose() }
    }
}
