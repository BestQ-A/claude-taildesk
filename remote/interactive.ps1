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
[Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$req = [Console]::In.ReadToEnd() | ConvertFrom-Json
$denied = Test-InteractiveRequest $req.input $env:COMPUTERNAME
if ($denied) { $denied | ConvertTo-Json -Compress; return }
$tag = 'KClaude-UI-' + [Guid]::NewGuid().ToString('N')
$bridge = [IO.Pipes.NamedPipeServerStream]::new($tag, 'InOut', 1, 'Byte', [IO.Pipes.PipeOptions]::CurrentUserOnly -bor [IO.Pipes.PipeOptions]::Asynchronous)
$me = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$created = $false
$phase = 'setup'
try {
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
    $script = $req.script.Replace('__PIPE__',$tag)
    # Compress the bundled script to stay comfortably below the Windows command-line limit.
    if ($script.Length -gt 24000) { throw 'length' }
    $memory = [IO.MemoryStream]::new()
    try {
        $gzip = [IO.Compression.GZipStream]::new($memory,[IO.Compression.CompressionMode]::Compress,$true)
        try {
            $bytes = [Text.Encoding]::UTF8.GetBytes($script)
            $gzip.Write($bytes,0,$bytes.Length)
        } finally { $gzip.Dispose() }
        $payload = [Convert]::ToBase64String($memory.ToArray())
    } finally { $memory.Dispose() }
    $loader = @'
$mem=[IO.MemoryStream]::new([Convert]::FromBase64String('__PAYLOAD__'))
$zip=[IO.Compression.GZipStream]::new($mem,[IO.Compression.CompressionMode]::Decompress)
$source=[IO.StreamReader]::new($zip,[Text.Encoding]::UTF8)
try { $script=$source.ReadToEnd() } finally { $source.Dispose() }
& ([ScriptBlock]::Create($script))
'@
    $command = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($loader.Replace('__PAYLOAD__',$payload)))
    if ($command.Length -gt 28000) { throw 'length' }
    $action.Arguments = '-NoLogo -NoProfile -STA -WindowStyle Hidden -NonInteractive -EncodedCommand ' + $command
    $phase = 'register'
    $task = $folder.RegisterTaskDefinition($tag, $def, 2, $me, $null, 3)
    $created = $true
    $phase = 'launch'
    $connect = $bridge.WaitForConnectionAsync()
    $job = $task.Run($null)
    if (!$connect.Wait(9000)) { throw 'timeout' }
    $folder.DeleteTask($tag,0)
    $created = $false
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
    if ($created) { $folder.DeleteTask($tag,0) }
    $bridge.Dispose()
}
