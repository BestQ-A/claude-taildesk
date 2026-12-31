# Runs once in the existing Windows user session. All UIA operations are rooted
# in one running Claude Desktop window. Never press keys or use the clipboard.
$ErrorActionPreference = 'Stop'
$pipe = [IO.Pipes.NamedPipeClientStream]::new('.','__PIPE__','InOut')
$pipe.Connect(5000)
$r = [IO.StreamReader]::new($pipe,[Text.UTF8Encoding]::new($false))
$w = [IO.StreamWriter]::new($pipe,[Text.UTF8Encoding]::new($false))

function Nodes($base,$type) {
    $cond=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,$type)
    $base.FindAll([Windows.Automation.TreeScope]::Descendants,$cond)
}
function ValueOf($el) {
    $el.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
}
function CurrentId {
    $ids=@(foreach($doc in (Nodes $win ([Windows.Automation.ControlType]::Document))) {
        $pattern=$null
        if (!$doc.Current.IsOffscreen -and $doc.TryGetCurrentPattern([Windows.Automation.ValuePattern]::Pattern,[ref]$pattern)) {
            $url=$pattern.Current.Value
            if ($url -cmatch '^app://[^?#]+/(local_[0-9a-f-]{36})$') {$Matches[1]}
        }
    })
    if ($ids.Count -eq 1){return $ids[0]}
    return ''
}
function Composer([bool]$allowPreview=$false) {
    $edits=@(Nodes $win ([Windows.Automation.ControlType]::Edit) | Where-Object {
        !$_.Current.IsOffscreen -and $_.Current.IsEnabled -and !$_.Current.IsPassword
    })
    if ($allowPreview -and $edits.Count -eq 2) {
        $edits=@($edits|Where-Object {$walk.GetParent($walk.GetParent($_)).Current.ClassName -notmatch 'preview'})
    }
    if ($edits.Count -ne 1) {return}
    $ed=$edits[0]
    $v=ValueOf $ed
    if ($v.Current.IsReadOnly) {return}
    $box=$ed
    for($n=0;$n -lt 3;$n++){$box=$walk.GetParent($box)}
    $buttons=@(Nodes $box ([Windows.Automation.ControlType]::Button) | Where-Object {!$_.Current.IsOffscreen})
    if ($buttons.Current.Name -match '^(Stop|Cancel|Interrupt|停止|中断|取消)') {return}
    $send=@($buttons | Where-Object {$_.Current.Name -cin @('Send','发送')})
    if ($send.Count -ne 1) {return}
    $text=$v.Current.Value.Replace([Environment]::NewLine,[string][char]10)
    if ($text.EndsWith([string][char]10)) {$text=$text.Substring(0,$text.Length-1)}
    $control=$send[0]
    $inv=$null
    $can=$control.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern,[ref]$inv)
    $pair=(@($win,$box,$ed,$control)|ForEach-Object {$_.GetRuntimeId() -join '.'}) -join '/'
    return @{editor=$ed;value=$v;text=$text;enabled=$control.Current.IsEnabled;button=$control;invoke=$inv;can=$can;pair=$pair}
}
function ModelTrigger {
    $triggers=@(foreach ($btn in (Nodes $win ([Windows.Automation.ControlType]::Button))) {
        $exp=$null
        if (!$btn.Current.IsOffscreen -and $btn.Current.IsEnabled -and $btn.Current.Name -cmatch '^(Model:|模型[:：])\s*' -and
            $btn.TryGetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern,[ref]$exp)) {
            @{button=$btn;expand=$exp;name=$btn.Current.Name.Trim()}
        }
    })
    if ($triggers.Count -eq 1) {return $triggers[0]}
    return $null
}
function ModelButton($mt) {
    if ($mt) {return $mt.name.Substring(0,[Math]::Min($mt.name.Length,160))}
    return ''
}
function Close-ModelMenu($mt) {
    try {
        if ($mt -and $mt.expand.Current.ExpandCollapseState -eq 'Expanded') {$mt.expand.Collapse()}
    } catch {}
}
function ModelItems {
    Nodes $win ([Windows.Automation.ControlType]::MenuItem) | Where-Object {
        !$_.Current.IsOffscreen -and $_.Current.IsEnabled
    }
}
function Find-ModelOption($label) {
    $exact=@()
    $prefix=@()
    foreach ($el in (ModelItems)) {
        $n=$el.Current.Name.Trim()
        if ([string]::Equals($n,$label,[StringComparison]::OrdinalIgnoreCase)) {$exact+=$el}
        elseif ($n.StartsWith($label,[StringComparison]::OrdinalIgnoreCase) -and
                $n.Substring($label.Length) -match '^[\s·(（—-]') {$prefix+=$el}
    }
    if ($exact.Count) {return $exact}
    return $prefix
}
function Switch-Model($id,$box) {
    if (!$box -or $box.text -or $box.enabled) {return @{error='occupied'}}
    $targetModel=$req.model
    $targetLabel=$req.modelLabel
    $entry=$req.guards | Where-Object {$_.id -ceq $id}
    $raw=Get-Content -LiteralPath $entry.index -Encoding UTF8 -Raw | ConvertFrom-Json
    $mt=ModelTrigger
    if ($raw.model -is [string] -and $raw.model -ceq $targetModel) {
        return @{current=$id;model=$targetModel;switched=$true;unchanged=$true;modelButton=(ModelButton $mt)}
    }
    if (!$mt) {return @{error='model_unavailable'}}
    try {
        if ($mt.expand.Current.ExpandCollapseState -eq 'Collapsed') {$mt.expand.Expand()}
        $timer=[Diagnostics.Stopwatch]::StartNew()
        while ($timer.ElapsedMilliseconds -lt 2500 -and !(ModelItems)) {Start-Sleep -Milliseconds 100}
        $hits=@(Find-ModelOption $targetLabel)
        if (!$hits.Count -and $req.modelSection -ceq 'overflow') {
            $more=@(Find-ModelOption 'More models'; Find-ModelOption '更多模型')
            if ($more.Count -gt 1) {return @{error='model_ambiguous'}}
            if ($more.Count -eq 1) {
                $p=$null
                if ($more[0].TryGetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern,[ref]$p)) {$p.Expand()}
                elseif ($more[0].TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern,[ref]$p)) {$p.Invoke()}
                else {return @{error='model_unavailable'}}
                $timer.Restart()
                do {
                    Start-Sleep -Milliseconds 100
                    $hits=@(Find-ModelOption $targetLabel)
                } while (!$hits.Count -and $timer.ElapsedMilliseconds -lt 1500)
            }
        }
        if (!$hits.Count) {return @{error='model_not_found'}}
        if ($hits.Count -ne 1) {return @{error='model_ambiguous'}}
        $p=$null
        $invoke=$hits[0].TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern,[ref]$p)
        if (!$invoke -and !$hits[0].TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern,[ref]$p)) {
            return @{error='model_unavailable'}
        }
        $box=Composer
        if ($box -and ($box.text -or $box.enabled)) {return @{error='occupied'}}
        if (!(Ready $id) -or (CurrentId) -cne $id) {return @{error='changed'}}
        if ($invoke) {$p.Invoke()} else {$p.Select()}
        for ($i=0;$i -lt 22;$i++) {
            Start-Sleep -Milliseconds 350
            try {
                $after=Get-Content -LiteralPath $entry.index -Encoding UTF8 -Raw | ConvertFrom-Json
                if ($after.sessionId -ceq $id -and $after.model -is [string] -and $after.model -ceq $targetModel -and (CurrentId) -ceq $id) {
                    Close-ModelMenu (ModelTrigger)
                    $afterBtn=ModelButton (ModelTrigger)
                    return @{current=$id;model=$targetModel;switched=$true;modelButton=$afterBtn}
                }
            } catch {continue}
        }
        return @{error='model_unverified';current=$id}
    } finally {Close-ModelMenu $mt}
}
function Links {
    foreach($link in (Nodes $win ([Windows.Automation.ControlType]::Hyperlink))) {
        if (!$link.Current.IsEnabled -or (ValueOf $link).Current.Value -cne '') {continue}
        $next=$walk.GetNextSibling($link)
        if (!$next -or $next.Current.ControlType -ne [Windows.Automation.ControlType]::Button) {continue}
        $name=$next.Current.Name
        if (!$name.StartsWith('More options for ')) {continue}
        $title=$name.Substring(17)
        if (!$title -or !$link.Current.Name.StartsWith($title,[StringComparison]::Ordinal)) {continue}
        $row=@($meta | Where-Object {$_.title -ceq $title})
        if ($row.Count -eq 1 -and !$row[0].isArchived) {
            @{id=$row[0].sessionId;node=$link;title=$title}
        }
    }
}
function Preview($id) {
    $row=@($meta | Where-Object {$_.sessionId -ceq $id})
    if ($row.Count -ne 1) {return}
    $buttons=@(Nodes $win ([Windows.Automation.ControlType]::Button) | Where-Object {
        $_.Current.Name -cin @('Go to question','Go to session','Go to task') -and
        !$_.Current.IsOffscreen -and $_.Current.IsEnabled
    })
    foreach ($button in $buttons) {
        $panel=$walk.GetParent($walk.GetParent($button))
        if ($panel.Current.ClassName -notmatch 'preview' -or $panel.Current.ClassName -notmatch 'popover' -or
            $panel.Current.Name -cne $row[0].title) {continue}
        $edits=@(Nodes $panel ([Windows.Automation.ControlType]::Edit))
        if ($edits.Count -gt 1 -or ($edits.Count -and (ValueOf $edits[0]).Current.Value -notmatch '^[\r\n]*$')) {continue}
        $button
    }
}
function Ready($id) {
    $entry=@($req.guards | Where-Object {$_.id -ceq $id})
    if ($entry.Count -ne 1) {return $false}
    $g=$entry[0]
    $raw=Get-Content -LiteralPath $g.index -Encoding UTF8 -Raw | ConvertFrom-Json
    if ($raw.sessionId -cne $id -or $raw.cliSessionId -cne $g.cli -or $raw.title -cne $g.title -or
        $raw.isArchived -or $raw.interruptedAwaitingPerson -or $raw.queuedSideSessionNotes -or
        $raw.lastAssistantUuid -cne $g.last -or $raw.lastTurnEdgeAt -le $raw.latestUserFrameAt) {return $false}
    $f=Get-Item -LiteralPath $g.file
    $reg=@(Get-ChildItem "$HOME\.claude\sessions" -Filter *.json -File | ForEach-Object {
        Get-Content $_.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
    } | Where-Object {$_.sessionId -ceq $g.cli})
    return ($reg.Count -eq 1 -and $reg[0].status -ceq 'idle' -and $reg[0].kind -ceq 'interactive' -and
        $reg[0].entrypoint -cin $entrypoints -and $reg[0].hostSessionId -ceq $id -and
        $f.Length -eq $g.size -and [DateTimeOffset]::new($f.LastWriteTimeUtc).ToUnixTimeMilliseconds() -eq $g.ms)
}
function See($id,$expected) {
    for ($n=0;$n -lt 32;$n++) {
        Start-Sleep -Milliseconds 380
        if ((CurrentId) -cne $id) {return $false}
        $box=Composer
        if ($box -and [string]::Equals($box.text,$expected,[StringComparison]::Ordinal) -and $box.enabled -eq [bool]$expected) {
            Start-Sleep -Milliseconds 740
            $box=Composer
            return ((CurrentId) -ceq $id -and $box -and [string]::Equals($box.text,$expected,[StringComparison]::Ordinal) -and $box.enabled -eq [bool]$expected)
        }
    }
    return $false
}
function Test-WindowRequest($request, [string]$computerName) {
    if ($request.expectedHost -isnot [string] -or [string]::IsNullOrWhiteSpace($request.expectedHost)) {
        return @{error='host_unpinned'}
    }
    if (![string]::Equals($request.expectedHost,$computerName,[StringComparison]::OrdinalIgnoreCase)) {
        return @{error='host'}
    }
    if ($request.sessionSource -isnot [string] -or $request.sessionSource -cnotin @('claude-3p','claude-official')) {
        return @{error='invalid_source'}
    }
    if ($null -ne $request.allowedVersions -and $request.allowedVersions -isnot [array]) {
        return @{error='invalid_versions'}
    }
    foreach ($version in $request.allowedVersions) {
        if ($version -isnot [string] -or $version -cnotmatch '\A[0-9]+(?:\.[0-9]+){1,3}\z') {
            return @{error='invalid_versions'}
        }
    }
    if ($request.action -ceq 'set_model') {
        foreach ($value in @($request.model,$request.modelLabel)) {
            if ($value -isnot [string] -or [string]::IsNullOrWhiteSpace($value) -or $value -match '[\x00-\x1f\x7f]') {
                return @{error='invalid_model'}
            }
        }
    }
}
function Test-WindowVersion($request, [string]$version) {
    $versions=$request.allowedVersions
    if (!$versions -or !$versions.Count) { $versions=@('20.3155.2','20.10192.1') }
    if ($version -cnotmatch '\A[0-9]+(?:\.[0-9]+){1,3}\z') { $version='' }
    if ($version -cnotin $versions) { return @{error='version_unsupported';version=$version} }
}
function Operate {
    $denied=Test-WindowRequest $req $env:COMPUTERNAME
    if ($denied) {return $denied}
    if ($req.action -cnotin @('check','observe','select','draft','clear','prepare','commit','refocus','set_model')) {
        return @{error='unknown'}
    }
    $here=(Get-Process -Id $PID).SessionId
    $install="$env:LOCALAPPDATA\AnthropicClaude"
    $processes=@(Get-Process -Name claude -ErrorAction Ignore | Where-Object {
        $_.SessionId -eq $here -and $_.Path -and
        $_.Path.StartsWith($install+'\',[StringComparison]::OrdinalIgnoreCase) -and
        $_.Path.Substring($install.Length) -match '^\\app-[0-9]+(?:\.[0-9]+){1,3}\\Claude\.exe$'
    })
    if (!$processes.Count) {return @{error='window_count'}}
    # Process images are checked before querying any main window handles.
    $versions=@($processes | ForEach-Object { [string]$_.ProductVersion } | Sort-Object -Unique)
    $version=if ($versions.Count -eq 1) { $versions[0] } else { '' }
    $denied=Test-WindowVersion $req $version
    if ($denied) {return $denied}
    $wins=@($processes | Where-Object { $_.MainWindowHandle -ne 0 })
    if ($wins.Count -ne 1) {return @{error='window_count'}}
    Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
    $win=[Windows.Automation.AutomationElement]::FromHandle($wins[0].MainWindowHandle)
    if ($win.Current.IsOffscreen) {return @{error='offscreen'}}
    if ($req.sessionSource -ceq 'claude-3p') {
        $root="$env:LOCALAPPDATA\Claude-3p\claude-code-sessions"
        $entrypoints=@('claude-desktop-3p')
    } else {
        $root="$env:APPDATA\Claude\claude-code-sessions"
        $entrypoints=@('claude-desktop','claude-desktop-3p')
    }
    $meta=@(Get-ChildItem $root -File -Recurse -Filter local_*.json | ForEach-Object {
        Get-Content -LiteralPath $_.FullName -Encoding UTF8 -Raw | ConvertFrom-Json
    })
    $walk=[Windows.Automation.TreeWalker]::ControlViewWalker
    $current=CurrentId
    $preview=@()
    if ($req.action -eq 'select') { $preview=@(Preview $req.id) }
    $box=Composer ($preview.Count -eq 1)
    if ($req.action -cin @('check','observe')){
        $all=@(Links)
        $mt=ModelTrigger
        return @{modelButton=(ModelButton $mt);modelCallable=[bool]$mt;current=$current;links=@($all|ForEach-Object {$_.id});composer=[bool]$box;
            blank=($box -and !$box.text -and !$box.enabled);version=$version;
            callable=[bool]$box.can;enabled=[bool]$box.enabled;pair=$box.pair;
            logon=(@(Get-Process LogonUI -ErrorAction Ignore|Where-Object SessionId -eq $here).Count -gt 0)}
    }
    $id=$req.id
    if ($req.action -ceq 'set_model') {
        if (!$current -or $id -cne $current -or $current -cne $req.current) {return @{error='changed'}}
        if (!(Ready $id)) {return @{error='not_idle'}}
        return Switch-Model $id $box
    }
    if (!$current -or !$box -or $current -cne $req.current) {return @{error='changed'}}
    if (!(Ready $current) -or !(Ready $id)) {return @{error='not_idle'}}
    if ($req.action -eq 'select'){
        if ($id -ceq $current) {return @{current=$current;selected=$true}}
        $candidates=@(Links | Where-Object {$_.id -ceq $id})
        if ($candidates.Count -ne 1) {return @{error='ambiguous'}}
        $it=$candidates[0]
        $sibling=$walk.GetNextSibling($it.node)
        $box=Composer ($preview.Count -eq 1)
        if (!$box -or $box.enabled -or $box.text) {return @{error='occupied'}}
        if ($sibling.Current.Name -cne ('More options for '+$it.title) -or
            !(Ready $id) -or !(Ready $current) -or (CurrentId) -cne $current) {return @{error='changed'}}
        if (!$preview.Count) {
            $it.node.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
            Start-Sleep -Milliseconds 500
        }
        $followed=$false
        for ($n=0;$n -lt 62;$n++){
            Start-Sleep -Milliseconds 250
            if ((CurrentId) -ceq $id) {
                Start-Sleep -Milliseconds 350
                if ((CurrentId) -ceq $id){return @{current=$id;selected=$true}}
            }
            if (!$followed -and $n -in @(0,3,8) -and (CurrentId) -ceq $current) {
                $go=@(Preview $id)
                if ($go.Count -eq 1) {
                    $box=Composer $true
                    if (!$box -or $box.enabled -or $box.text -or !(Ready $current) -or !(Ready $id) -or (CurrentId) -cne $current) {
                        return @{error='changed'}
                    }
                    $go[0].GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
                    $followed=$true
                }
            }
        }
        return @{error='select_unverified'}
    }
    if ($id -cne $current -or $req.action -notin @('draft','clear','prepare','commit','refocus')) {return @{error='changed'}}
    if ($req.action -eq 'refocus') {
        if (!$box.text -or !$box.enabled -or !$req.salt -or !$req.body) {return @{error='occupied'}}
        $sha=[Security.Cryptography.SHA256]::Create()
        try {$h=[BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($req.salt+$box.text))).Replace('-','').ToLowerInvariant()} finally {$sha.Dispose()}
        if ($h -cne $req.body -or (CurrentId) -cne $id -or !(Ready $id)) {return @{error='occupied'}}
        $box.editor.SetFocus()
        Start-Sleep -Milliseconds 1100
        if ((CurrentId) -cne $id) {return @{error='changed'}}
        return @{current=$id}
    }
    $text=$req.text
    if (!$text -or $text.Length -gt 12000 -or $text.Trim() -cne $text) {return @{error='text'}}
    $clear=($req.action -eq 'clear')
    $first=$box.pair
    if ($req.action -ne 'commit') {
        $box.editor.SetFocus()
        Start-Sleep -Milliseconds 330
    }
    $box=Composer
    if ($box.pair -cne $first) {return @{error='changed'}}
    if (!$box -or (CurrentId) -cne $id -or !(Ready $id)) {return @{error='changed'}}
    if ($req.action -in @('prepare','commit')) {
        if (!$box.can -or !$box.enabled -or ![string]::Equals($box.text,$text,[StringComparison]::Ordinal)) {
            return @{error='mismatch'}
        }
        if ($req.action -eq 'prepare') {return @{current=$id;pair=$first;eligible=$true}}
        if ($req.pair -cne $first -or $req.decision -cne 'confirm-original-send-v1') {return @{error='changed'}}
        if (!(Ready $id) -or (CurrentId) -cne $id) {return @{error='not_idle'}}
        $final=Composer
        if (!$final -or !$final.can -or !$final.enabled -or $final.pair -cne $first -or
            ![string]::Equals($final.text,$text,[StringComparison]::Ordinal) -or
            (CurrentId) -cne $id -or !$final.button.Current.IsEnabled -or
            $final.button.Current.Name -cnotin @('Send','发送') -or
            [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() -ge $req.deadline) {return @{error='changed'}}
        # Sole irreversible action. A successful UIA call alone is not a delivery receipt.
        $final.invoke.Invoke()
        return @{current=$id;pressed=$true}
    }
    if ($clear) {
        if (![string]::Equals($box.text,$text,[StringComparison]::Ordinal)) {return @{error='occupied'}}
        # The validated control reports a blank editor as a single LF.
        $box.value.SetValue([string][char]10)
        $box.editor.SetFocus()
        if (See $id '') {return @{current=$id;cleared=$true}}
        return @{error='clear_unverified'}
    }
    if ($box.text -or $box.enabled) {return @{error='occupied'}}
    $box.value.SetValue($text)
    $box.editor.SetFocus()
    if (!(See $id $text)) {return @{error='draft_unverified'}}
    return @{current=$id;staged=$true}
}
try {
    $req=$r.ReadLine() | ConvertFrom-Json
    $lock=[Threading.Mutex]::new($false,'Local\KClaude.OriginalWindow.v1')
    if (!$lock.WaitOne(0)) {$answer=@{error='concurrent'}} else {
        try {$answer=Operate} finally {$lock.ReleaseMutex()}
    }
    $w.WriteLine(($answer|ConvertTo-Json -Compress -Depth 5))
} catch {
    $w.WriteLine((@{error='ui_read';line=$_.InvocationInfo.ScriptLineNumber;code=$_.Exception.HResult}|ConvertTo-Json -Compress))
} finally {
    $w.Flush()
    $pipe.Dispose()
}
