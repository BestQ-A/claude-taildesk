#Requires -Version 7.0
[CmdletBinding(DefaultParameterSetName = 'Export')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Check')][switch]$CheckOnly,
    [Parameter(ParameterSetName = 'Export')][Alias('OutDir')][string]$OutputDirectory,
    [Parameter(ParameterSetName = 'Export')][string]$Version
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$required = @(
    '.gitignore','LICENSE','README.md','CHANGELOG.md','CONTRIBUTING.md','SECURITY.md','CODE_OF_CONDUCT.md',
    'docs/TAILSCALE_SETUP.md','docs/ARCHITECTURE.md','.github/workflows/ci.yml',
    '.github/ISSUE_TEMPLATE/bug_report.md','.github/ISSUE_TEMPLATE/feature_request.md',
    '.github/PULL_REQUEST_TEMPLATE.md','client/ClaudeTailDesk.csproj','client/app.ico','remote/reader.py',
    'scripts/setup-remote-host.ps1','scripts/doctor.ps1','scripts/export-oss-repo.ps1',
    'scripts/verify-release.ps1','tests/button.ps1','tests/host-guards.ps1','tests/model-menu.ps1'
)
$textExtensions = @('.cs','.csproj','.xaml','.ps1','.py','.md','.yml','.yaml','.json','.txt','.props','.targets')
$utf8 = [Text.UTF8Encoding]::new($false, $true)
$icon = 'client/app.ico'

function Assert-RegularItem($Item) {
    if ($Item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'A symbolic link or junction was found in a public source path.'
    }
}

function Get-PublicTree([string]$Relative) {
    $directory = Get-Item -LiteralPath (Join-Path $root $Relative) -Force
    Assert-RegularItem $directory
    foreach ($item in Get-ChildItem -LiteralPath $directory.FullName -Force) {
        if ($item.PSIsContainer -and $item.Name -cin @('bin','obj','__pycache__')) { continue }
        Assert-RegularItem $item
        $child = "$Relative/$($item.Name)"
        if ($item.PSIsContainer) { Get-PublicTree $child; continue }
        if ($child -ceq $icon -or $item.Extension -cin $textExtensions) { $child; continue }
        if ($item.Extension -cin @('.tmp','.pyc')) { continue }
        throw 'An unexpected file type was found in a public source directory.'
    }
}

function Assert-PublicText([string]$Content, [string]$Relative) {
    $patterns = [ordered]@{
        'legacy host name' = '(?i)(?:ke[m]ove|pc4[0]90)'
        'legacy brand name' = '(?i)claude[-_ ]?re[m]ote'
        'private tailnet DNS' = '(?i)(?:[a-z0-9-]+\.)+ts\.net\b'
        'personal home directory' = '(?i)/(?:home|Users|mnt/[a-z]/Users|root)/[a-z0-9._-]+'
        'private network share' = '(?i)(?<![.:/\\\w^])(?:\\\\){1,2}[a-z0-9_-]{2,}(?:\.[a-z0-9_-]+)*\\{1,2}[a-z0-9_$-][a-z0-9_$.-]*'
        'private IPv4 address' = '(?<![\w.])(?:10\.\d{1,3}|192\.168|172\.(?:1[6-9]|2[0-9]|3[01])|169\.254|100\.(?:6[4-9]|[7-9][0-9]|1[01][0-9]|12[0-7]))(?:\.\d{1,3}){2}(?![\w.])'
        'private IPv6 address' = '(?i)(?<![\w:])(?:f[cd][a-f0-9]{2}|fe[89ab][a-f0-9]):[a-f0-9:]*:[a-f0-9]+(?![\w:])'
        'credential' = '(?i)(?:g[h]p_[a-z0-9]{20,}|g[h][ousr]_[a-z0-9]{20,}|github_[p]at_[a-z0-9_]{20,}|s[k]-(?:proj-|ant-)?[a-z0-9_-]{20,}|(?:A[K]IA|A[S]IA)[A-Z0-9]{16}|x[o]x[baprs]-[a-z0-9-]{16,}|ts[k]ey-(?:auth|api|client)-[a-z0-9_-]{12,}|A[I]za[a-z0-9_-]{30,}|-----BE[G]IN [A-Z ]*PRIVATE KEY-----|ey[J][a-z0-9_-]{10,}\.[a-z0-9_-]{10,}\.[a-z0-9_-]{10,}|Bearer[ \t]+[a-z0-9._~-]{20,})'
        'credential assignment' = '(?i)(?:api[_-]?key|access[_-]?token|client[_-]?secret|password|secret|token)["'']?[ \t]*[:=][ \t]*["''][a-z0-9+_.~@/=-]{16,}["'']'
        'URL credentials' = '(?i)\bhttps?://[^/ \t:"'']+:[^/ \t@"'']+@'
    }
    $lineNo = 0
    foreach ($line in $Content -split '\r?\n') {
        $lineNo++
        $checked = $line -replace '(?<![\w.])100\.64\.0\.0/(?:10|255\.192\.0\.0)(?![\w.])','[overlay CIDR]'
        if ($Relative -ceq 'client/WorkspaceWebChecks.cs') {
            $checked = $checked.Replace(('https://user:' + 'password@example.invalid'),'[synthetic URL]')
        }
        foreach ($item in $patterns.GetEnumerator()) {
            if ([regex]::IsMatch($checked, $item.Value)) { throw "$($item.Key) in $($Relative):$lineNo" }
        }

        # Existing path-related regression tests contain only these synthetic paths.
        $drivePath = '(?i)(?<![a-z0-9])(?<drive>[a-z]):(?:/(?!/)|\\+)(?<path>[\p{L}\p{N}_.% -]+(?:[/\\]+[\p{L}\p{N}_.% -]+)*[/\\]*)'
        foreach ($match in [regex]::Matches($checked, $drivePath)) {
            $suffix = $match.Groups['path'].Value.Trim().ToLowerInvariant() -replace '[/\\]+','|'
            $pathKey = "$($match.Groups['drive'].Value.ToUpperInvariant())|$suffix"
            $fixture = switch -CaseSensitive ($Relative) {
                'client/InteractionChecks.cs' {
                    @('C|program files|app','C|program files|sample.toml','C|program%20files|sample.toml',
                      'C|private.png','C|src|app.ts','C|app.ts','C|a%0ab','C|foo|bar.txt','D|docs|spec.md',
                      'D|private|project','E|proj|a.md')
                }
                'client/WorkspaceWebChecks.cs' { @('C|x') }
                'client/WorkspaceChecks.cs' { @('E|elsewhere|render-kit|readme.md','E|projects|render-kit|src|app.ts') }
                'client/Simulate.cs' { @('E|projects|') }
                default { @() }
            }
            if ($pathKey -cnotin $fixture) { throw "absolute drive path in $($Relative):$lineNo" }
        }
    }
}

$files = @('.gitignore','LICENSE','README.md','CHANGELOG.md','CONTRIBUTING.md','SECURITY.md','CODE_OF_CONDUCT.md')
foreach ($directory in 'client','remote','tests','scripts','.github') { $files += @(Get-PublicTree $directory) }
Assert-RegularItem (Get-Item -LiteralPath (Join-Path $root 'docs') -Force)
$files += @(Get-ChildItem -LiteralPath (Join-Path $root 'docs') -File -Force -Filter '*.md' | ForEach-Object { "docs/$($_.Name)" })
$files = @($files | Sort-Object -CaseSensitive -Unique)
foreach ($name in $required) {
    if ($name -cnotin $files) { throw "Required public file missing: $name" }
}
$bytesByName = [ordered]@{}
$hashByName = [ordered]@{}
foreach ($name in $files) {
    Assert-PublicText $name '[file name]'
    if ($name -notmatch '^[A-Za-z0-9._/-]+$') { throw 'Unexpected character in public file name.' }
    $filePath = Join-Path $root $name
    $item = Get-Item -LiteralPath $filePath -Force
    Assert-RegularItem $item
    if ($item.PSIsContainer -or $item.Length -gt 8MB) { throw "Invalid source file: $name" }
    $payload = [IO.File]::ReadAllBytes($filePath)
    if ($name -cin $required -and !$payload.Length) { throw "Empty required public file: $name" }
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($payload)).ToLowerInvariant()
    if ($name -ceq $icon) {
        if ($hash -cne 'baaf4ccce7bf7aa467263b9a9d0d1f33a2ec78ae4ad96061574a1ff480c7a1ee') {
            throw 'Project icon fingerprint changed. Audit the asset and update its expected fingerprint.'
        }
    } else {
        $content = $utf8.GetString($payload)
        if ($content -match '[\x00-\x08\x0B\x0C\x0E-\x1F]') { throw "Non-text public file: $name" }
        if ($name -cin $required -and [string]::IsNullOrWhiteSpace($content.TrimStart([char]0xFEFF))) { throw "Empty required public file: $name" }
        Assert-PublicText $content $name
    }
    $bytesByName[$name] = $payload
    $hashByName[$name] = $hash
}

if ($CheckOnly) {
    [pscustomobject]@{result='ok'; privacy_scan='ok'; files=$files.Count; required=$required.Count}
    return
}

$project = [xml]($utf8.GetString($bytesByName['client/ClaudeTailDesk.csproj']).TrimStart([char]0xFEFF))
$projectVersion = $project.Project.PropertyGroup.Version
if ($PSBoundParameters.ContainsKey('Version') -and $Version -cne $projectVersion) {
    throw 'Export version does not match the project version.'
}
$version = $projectVersion
if ($version -cnotmatch '^[0-9]+\.[0-9]+\.[0-9]+$') { throw 'Invalid release version in the project file.' }
$defaultParent = Join-Path $root 'releases'
if (!$OutputDirectory) { $OutputDirectory = Join-Path $defaultParent "oss-$version" }
$destination = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($OutputDirectory))
$relativeDestination = [IO.Path]::GetRelativePath($root, $destination).Replace('\','/')
if ($relativeDestination -ne '..' -and !$relativeDestination.StartsWith('../') -and
    $relativeDestination -cne "releases/oss-$version" -and ![IO.Path]::IsPathRooted($relativeDestination)) {
    throw 'In-repo export is restricted to the versioned public export directory.'
}
if (Test-Path -LiteralPath $destination) { throw 'Export directory already exists.' }
$parent = [IO.DirectoryInfo]::new((Split-Path -Parent $destination))
for ($ancestor = $parent; $ancestor; $ancestor = $ancestor.Parent) {
    if ($ancestor.Exists) { Assert-RegularItem $ancestor }
}
[void][IO.Directory]::CreateDirectory($parent.FullName)
$staging = Join-Path $parent.FullName ('.oss-stage-' + [guid]::NewGuid().ToString('N'))
$tree = Join-Path $staging 'source'
$zipName = "claude-taildesk-$version-source.zip"
$archivePath = Join-Path $staging $zipName
[void][IO.Directory]::CreateDirectory($tree)
try {
    foreach ($name in $files) {
        $targetPath = Join-Path $tree $name
        [void][IO.Directory]::CreateDirectory((Split-Path -Parent $targetPath))
        [IO.File]::WriteAllBytes($targetPath, $bytesByName[$name])
    }
    $lines = foreach ($name in $files) { "$($hashByName[$name])  $name" }
    $manifestPath = Join-Path $tree 'SHA256SUMS.txt'
    [IO.File]::WriteAllText($manifestPath, (($lines -join [char]10) + [char]10), $utf8)
    [IO.Compression.ZipFile]::CreateFromDirectory($tree, $archivePath, [IO.Compression.CompressionLevel]::Optimal, $false)
    $archive = [IO.Compression.ZipFile]::OpenRead($archivePath)
    try {
        if ($archive.Entries.Count -ne ($files.Count + 1)) { throw 'ZIP file count mismatch.' }
        $hashByName['SHA256SUMS.txt'] = (Get-FileHash -Algorithm SHA256 -LiteralPath $manifestPath).Hash.ToLowerInvariant()
        $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($entry in $archive.Entries) {
            $name = $entry.FullName
            if (!$seen.Add($name) -or $name -cnotin $hashByName.Keys) { throw 'Unexpected entry in public ZIP.' }
            $stream = $entry.Open()
            try {
                $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)).ToLowerInvariant()
            } finally { $stream.Dispose() }
            if ($hash -cne $hashByName[$name]) { throw "ZIP fingerprint mismatch: $name" }
        }
    } finally { $archive.Dispose() }
    [IO.Directory]::Move($staging, $destination)
    [pscustomobject]@{result='ok'; privacy_scan='ok'; files=$files.Count; archive=$zipName; manifest='source/SHA256SUMS.txt'}
} finally {
    if (Test-Path -LiteralPath $staging) {
        $stageItem = Get-Item -LiteralPath $staging -Force
        Assert-RegularItem $stageItem
        if ($stageItem.FullName -cne $staging -or $stageItem.Parent.FullName -cne $parent.FullName -or
            $stageItem.Name -cnotmatch '^\.oss-stage-[0-9a-f]{32}$') { throw 'Invalid export staging path.' }
        Remove-Item -LiteralPath $staging -Recurse -Force
    }
}

