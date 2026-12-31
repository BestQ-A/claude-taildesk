# Extract only the pure policy functions and Operate. Stub process enumeration and reject all UIA loading.
param([string]$OutDir)
$ErrorActionPreference = 'Stop'
if (!$OutDir) {
    $project = [xml](Get-Content -LiteralPath "$PSScriptRoot/../client/ClaudeTailDesk.csproj" -Raw)
    $OutDir = "$PSScriptRoot/../checks/release-$($project.Project.PropertyGroup.Version)"
}

function Import-TestFunctions([string]$FileName, [string[]]$Names) {
    $file = Join-Path "$PSScriptRoot/../remote" $FileName
    $errors = $null
    $parsed = [Management.Automation.Language.Parser]::ParseFile($file,[ref]$null,[ref]$errors)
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
                 Import-TestFunctions 'interactive.ps1' @('Test-InteractiveRequest')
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
function Add-Type {
    param([string[]]$AssemblyName)
    $script:windowOperations++
    throw 'A rejected request reached UI Automation'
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
} finally {
    $env:COMPUTERNAME = $originalComputerName
    $env:LOCALAPPDATA = $originalLocalAppData
}
[void][IO.Directory]::CreateDirectory($OutDir)
$rows | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $OutDir 'host-guards.json') -Encoding utf8
$rows | Format-Table -AutoSize
