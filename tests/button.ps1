# Local in-memory objects only. Never call Operate, OpenSSH or Windows UI Automation.
param([string]$OutDir)
$ErrorActionPreference = 'Stop'
if (!$OutDir) {
    $project = [xml](Get-Content -LiteralPath "$PSScriptRoot\..\client\ClaudeTailDesk.csproj" -Raw)
    $OutDir = "$PSScriptRoot\..\checks\release-$($project.Project.PropertyGroup.Version)"
}
$source = Get-Content "$PSScriptRoot\..\remote\window.ps1" -Raw -Encoding UTF8
$parsed = [Management.Automation.Language.Parser]::ParseInput($source,[ref]$null,[ref]$null)
$branch = @($parsed.FindAll({param($item) $item -is [Management.Automation.Language.IfStatementAst] -and
    $item.Extent.Text.StartsWith("if ("+'$req.action'+" -in @('prepare','commit'))")},$true))
if($branch.Count -ne 1){throw 'Expected exactly one confirmation branch'}
$onlyGuard = $branch[0].Extent.Text
if ($onlyGuard -match 'AutomationElement|Get-Process|Start-Process|Invoke-Expression|\.exe|SetValue|GetCurrentPattern|Add-Type|[\\/]') {
    # Comment may contain harmless punctuation. Reject any new I/O surface before evaluating.
    throw 'Guard no longer isolated'
}
$exercise=[scriptblock]::Create($onlyGuard)
function Ready($id) {return $scenario -ne 'becameBusy'}
function CurrentId { if($scenario -eq 'pageChanged'){return 'other'} return 'original' }
function Composer { return $mock }
$cases=@('preflight','noConsent','oldButton','editedText','expired','becameBusy','pageChanged','renamed','disabled','controlReplaced','invokeMissing','allowed')
$rows=@()
foreach($scenario in $cases){
    $script:hits=0
    $id='original'
    $text='offline testing only'
    $first='pair'
    $req=@{action='commit';decision='confirm-original-send-v1';pair=$first;deadline=[DateTimeOffset]::UtcNow.AddSeconds(30).ToUnixTimeMilliseconds()}
    $counter=New-Object PSObject
    $counter | Add-Member -MemberType ScriptMethod -Name Invoke -Value {$script:hits++}
    $box=@{text=$text;can=$true;enabled=$true;pair=$first}
    $mock=$box.Clone()
    $mock.button=@{Current=@{Name='Send';IsEnabled=$true}}
    $mock.invoke=$counter
    switch($scenario){
        'preflight' {$req.action='prepare'}
        'noConsent' {$req.decision=''}
        'oldButton' {$req.pair='stale'}
        'editedText' {$mock.text=$text+' '}
        'expired' {$req.deadline=0}
        'renamed' {$mock.button.Current.Name='Stop'}
        'disabled' {$mock.button.Current.IsEnabled=$false}
        'controlReplaced' {$mock.pair='different'}
        'invokeMissing' {$mock.can=$false}
    }
    $out=& $exercise
    if ($script:hits -ne [int]($scenario -eq 'allowed')){throw "unexpected synthetic click $scenario"}
    if ($scenario -eq 'allowed' -and !$out.pressed){throw 'positive path not reached'}
    if ($scenario -eq 'preflight' -and !$out.eligible){throw 'preflight not reached'}
    $rows+=@([PSCustomObject]@{case=$scenario;simulatedClicks=$script:hits;error=$out.error})
}
[void][IO.Directory]::CreateDirectory($OutDir)
$rows | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $OutDir 'button-sim.json') -Encoding utf8
$rows | Format-Table -AutoSize
