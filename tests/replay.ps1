# Read-only replay of the last two human inputs in the last 8 MiB of each active transcript.
param(
    [Parameter(Mandatory)][ValidatePattern('\A(?:[a-zA-Z0-9][a-zA-Z0-9._-]*@)?[a-zA-Z0-9][a-zA-Z0-9._-]*\z')][string]$Target,
    [ValidatePattern('\A[a-zA-Z0-9][a-zA-Z0-9._-]*\z')][string]$ExpectedHost,
    [ValidateSet('claude-3p','claude-official')][string]$SessionSource = 'claude-3p'
)
$ErrorActionPreference='Stop'
$src=(Get-Content -LiteralPath "$PSScriptRoot\..\remote\reader.py" -Raw).Split('def store_receipt(')[0]
if ($src.Contains('def dispatch_confirmed') -or $src.Contains('def desktop(')) { throw 'Unexpected reader layout' }
$params = @{host=$ExpectedHost;source=$SessionSource} | ConvertTo-Json -Compress
$encodedParams = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($params))
$src+=@'

from collections import Counter
options=json.loads(base64.b64decode("__OPTIONS__"))
if options["host"] and options["host"].upper()!=os.environ.get("COMPUTERNAME","").upper():
    print('{"error":"host"}')
    sys.exit(0)
source=options["source"]
env,directory=SOURCES[source]
appdata=os.environ.get(env)
idx=Path(appdata)/directory/"claude-code-sessions" if appdata else None
cat=Catalog(idx,Path.home()/".claude"/"projects",source)
summary=Counter()
for sid,m in cat.records.items():
    if m.get('isArchived'):continue
    cli=m.get('cliSessionId')
    p=cat.locate(cli)
    if not p:continue
    with p.open("rb") as f:
        size=p.stat().st_size
        f.seek(max(0,size-8*1024*1024))
        if f.tell():f.readline()
        samples=[]
        while True:
            start=f.tell();line=f.readline()
            if not line:break
            try: row=json.loads(line)
            except ValueError: continue
            if not row.get("isMeta") and not row.get("isVisibleInTranscriptOnly") and not row.get("isCompactSummary") and row.get('type')=="user" and row.get("turnOrigin")=="human" and row.get("sessionId")==cli and row.get("entrypoint") in ENTRYPOINTS[source] and not row.get("isSidechain") and body(row) and start:
                samples.append(dict(offset=start,cli=cli,salt="replay",body=digest("replay"+body(row))))
        for sample in samples[-2:]:
            sample["anchor"]=anchor(p,sample["offset"])
            status=observe(cat,sid,sample)
            summary[status]+=1
        if samples:summary["sessions_with_sample"]+=1
        summary["sessions_scanned"]+=1
print(json.dumps(dict(summary)))

'@
$src = $src.Replace('__OPTIONS__',$encodedParams)
$ssh = [Diagnostics.ProcessStartInfo]::new('ssh.exe')
$ssh.UseShellExecute = $false
$ssh.CreateNoWindow = $true
$ssh.RedirectStandardInput = $true
$ssh.RedirectStandardOutput = $true
$ssh.RedirectStandardError = $true
$ssh.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
$ssh.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
foreach ($arg in @('-T','-o','BatchMode=yes','-o','ConnectTimeout=10','-o','ServerAliveInterval=10',
                   '-o','ServerAliveCountMax=2','-o','StrictHostKeyChecking=yes','-o','ClearAllForwardings=yes',
                   '-o','ForwardAgent=no','-o','ForwardX11=no','--',$Target,'python.exe -I -X utf8 -')) {
    [void]$ssh.ArgumentList.Add($arg)
}
$process = [Diagnostics.Process]::Start($ssh)
try {
    $read = $process.StandardOutput.ReadToEndAsync()
    $drain = $process.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
    $process.StandardInput.WriteLine($src)
    $process.StandardInput.Close()
    if (!$process.WaitForExit(120000)) {
        $process.Kill()
        throw 'SSH replay timed out'
    }
    $drain.GetAwaiter().GetResult()
    if ($process.ExitCode -ne 0) { throw 'SSH replay failed' }
    $read.GetAwaiter().GetResult() | ConvertFrom-Json | ConvertTo-Json
} finally {
    $process.Dispose()
}
