# Offline only. Extract menu helpers, substituting inert pattern identifiers.
# No pipe initialization, process discovery, desktop handles or UIA assemblies.
$ErrorActionPreference='Stop'
$source=Get-Content -Raw -Encoding UTF8 -LiteralPath "$PSScriptRoot/../remote/window.ps1"
# Measure the same stripped script, gzip payload and Unicode wrapper as the bridge.
$bridge=Get-Content -Raw -Encoding UTF8 -LiteralPath "$PSScriptRoot/../remote/interactive.ps1"
$loader=($bridge -split '\$loader = @''\r?\n',2)[1] -split '\r?\n''@',2
if (!$loader[0].Contains('__PAYLOAD__')) {throw 'Unexpected loader'}
$lines=$source -split '\r?\n' | Where-Object {!$_.TrimStart().StartsWith('#')} | ForEach-Object {$_.Trim()}
$scriptText=($lines -join [char]10).TrimEnd([char]10).Replace('__PIPE__','KClaude-UI-0123456789abcdef0123456789abcdef')
foreach ($mode in 'commit','set_model') {
    $text=if ($mode -eq 'commit') {$scriptText} else {$scriptText.Replace('$final.invoke.Invoke()', "throw 'no commit'")}
    $buffer=[IO.MemoryStream]::new()
    $gzip=[IO.Compression.GZipStream]::new($buffer,[IO.Compression.CompressionMode]::Compress,$true)
    try {
        $bytes=[Text.Encoding]::UTF8.GetBytes($text)
        $gzip.Write($bytes,0,$bytes.Length)
    } finally {$gzip.Dispose()}
    $payload=[Convert]::ToBase64String($buffer.ToArray())
    $buffer.Dispose()
    $command=[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($loader[0].Replace('__PAYLOAD__',$payload)))
    if ($text.Length -ge 21000 -or $command.Length -ge 28000) {throw 'Script too large'}
    "$mode script=$($text.Length) command=$($command.Length)"
}

$errors=$null
$ast=[Management.Automation.Language.Parser]::ParseInput($source,[ref]$null,[ref]$errors)
if ($errors.Count) {throw 'Window syntax'}
$names='ModelTrigger','ModelButton','Close-ModelMenu','ModelItems','Find-ModelOption','Switch-Model'
$functions=$ast.FindAll({param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -cin $names
},$false)
if ($functions.Count -ne $names.Count) {throw 'Missing menu helpers'}
$body=($functions.Extent.Text -join [char]10) -replace '\[Windows\.Automation\.(\w+Pattern)\]::Pattern','''$1'''
$body=$body -replace '\[Windows\.Automation\.ControlType\]::(\w+)','''$1'''
if ($body -match 'Windows\.Automation|Get-Process|Add-Type|SetValue') {throw 'Unexpected desktop access'}
. ([scriptblock]::Create($body))

function New-Element($name,$pattern) {
    $el=[pscustomobject]@{Current=@{Name=$name;IsOffscreen=$false;IsEnabled=$true;ExpandCollapseState='Collapsed'};pattern=$pattern}
    $el | Add-Member ScriptMethod TryGetCurrentPattern {
        param($type,$value)
        if ($type -ne $this.pattern) {return $false}
        $value.Value=$this
        return $true
    }
    $el | Add-Member ScriptMethod Expand {
        $this.Current.ExpandCollapseState='Expanded'
        $script:expands++
    }
    $el | Add-Member ScriptMethod Collapse {
        $this.Current.ExpandCollapseState='Collapsed'
        $script:collapses++
    }
    $el | Add-Member ScriptMethod Invoke {
        if ($this.Current.Name -eq '更多模型') {$script:items=@($option);return}
        $script:clicks++
    }
    $el | Add-Member ScriptMethod Select {$script:selections++}
    return $el
}
function Nodes($base,$type) {
    if ($type -eq 'Button') {return $buttons}
    if ($type -eq 'MenuItem') {return $items}
    throw 'Unexpected control type'
}
function Start-Sleep {}
function Composer {
    if ($expands -gt 0 -and $case -eq 'modal_hidden') {return $null}
    if ($expands -gt 0 -and $case -eq 'late_occupied') {return @{text='typed';enabled=$true}}
    return @{text='';enabled=$false}
}
function CurrentId {if ($case -eq 'moved') {return 'other'};return $id}
function Ready {return $case -ne 'busy'}
function Get-Content($LiteralPath,$Encoding,[switch]$Raw) {
    if ($LiteralPath -ne 'fixture') {throw 'Unexpected index'}
    $script:reads++
    $value='old'
    if ($case -eq 'unchanged' -or (($clicks -or $selections) -and $case -ne 'timeout')) {
        $value=$req.model
        $trigger.Current.Name='模型：Opus 5'
    }
    return (@{sessionId=$id;model=$value} | ConvertTo-Json)
}
$id='fixture-id'
$req=@{guards=@(@{id=$id;index='fixture'});model='claude-opus-5';modelLabel='Opus 5';modelSection='main'}
$cases=@{
    exact='';prefix='';overflow='';select='';unchanged='';modal_hidden='';duplicate='model_ambiguous'
    decimal='model_not_found';missing='model_unavailable';multiple='model_unavailable'
    timeout='model_unverified';busy='changed';moved='changed';occupied='occupied';late_occupied='occupied';unsupported='model_unavailable'
}
foreach ($case in $cases.Keys) {
    $clicks=$selections=$expands=$collapses=$reads=0
    $box=Composer
    $trigger=New-Element 'Model: Alpha' 'ExpandCollapsePattern'
    $buttons=@($trigger)
    $option=New-Element ' opus 5 ' 'InvokePattern'
    $items=@($option)
    $req.modelSection='main'
    switch ($case) {
        'exact' {$items+=New-Element 'Opus 5 (extended)' 'InvokePattern'}
        'prefix' {$option.Current.Name='Opus 5·High'}
        'overflow' {$req.modelSection='overflow';$items=@(New-Element '更多模型' 'InvokePattern')}
        'select' {$option.pattern='SelectionItemPattern'}
        'duplicate' {$items+=New-Element 'Opus 5' 'InvokePattern'}
        'decimal' {$option.Current.Name='Opus 5.6'}
        'missing' {$trigger.Current.IsOffscreen=$true}
        'multiple' {$buttons+=New-Element '模型: Beta' 'ExpandCollapsePattern'}
        'occupied' {$box.text='fixture'}
        'unsupported' {$option.pattern='none'}
    }
    $answer=Switch-Model $id $box
    $expected=$cases[$case]
    $success=$expected -eq ''
    if ([string]$answer.error -cne $expected -or [bool]$answer.switched -ne $success -or
        $clicks -ne [int]($case -in 'exact','prefix','overflow','modal_hidden','timeout') -or
        $selections -ne [int]($case -eq 'select') -or $expands -ne $collapses -or
        ($case -eq 'unchanged' -and (!$answer.unchanged -or $expands)) -or
        ($case -eq 'late_occupied' -and $expands -ne 1) -or
        ($case -eq 'timeout' -and $reads -ne 23) -or
        ($success -and ($answer.modelButton -cne '模型：Opus 5' -or $answer.current -cne $id))) {
        throw "Menu scenario failed: $case"
    }
}
"PASS $($cases.Count) synthetic menu cases"
