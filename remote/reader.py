"""Windows remote reader. Loaded in memory by the local app via OpenSSH stdin."""
import base64
import hashlib
import heapq
import secrets
import json
import math
import os
import platform
import re
import shutil
import stat
import subprocess
import sys
import threading
import time
import unicodedata
from pathlib import Path

GUID = r"[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}"
CLI = re.compile(GUID)
LOCAL = re.compile("local_" + GUID)
PAGE = 36
MAX_LINE = 8 << 20
MAX_PAGE = 8 << 20
MAX_TEXT = 32000
QUIET_SECONDS = 120
DEFAULT_VERSIONS = ("20.3155.2", "20.10192.1")
VERSION = re.compile(r"[0-9]+(?:\.[0-9]+){1,3}")
SOURCES = {
    "claude-3p": ("LOCALAPPDATA", "Claude-3p"),
    "claude-official": ("APPDATA", "Claude"),
}
ENTRYPOINTS = {
    "claude-3p": ("claude-desktop-3p",),
    "claude-official": ("claude-desktop", "claude-desktop-3p"),
}
# Deliberately omit tool I/O, hidden thinking, attachments and application settings.
SECRETS = [
    re.compile(r"-----BEGIN [^\r\n-]*PRIVATE KEY-----[\s\S]*?(?:-----END [^\r\n-]*PRIVATE KEY-----|\Z)", re.I),
    re.compile(r"(?i)\b(?:sk-|sk_|gh[pousr]_|github_pat_|xox[baprs]-|AKIA|AIza|eyJ)[A-Za-z0-9._~+/=-]{10,}"),
    re.compile(r"(?i)\b(?:Bearer|Basic)\s+[A-Za-z0-9._~+/=-]{6,}"),
    re.compile(r"""(?ix)(?:[\w.-]{0,64}(?:api[_-]?key|access[_-]?key|auth[_-]?token|token|password|passwd|secret|authorization|cookie)|密钥|密码|令牌)["']?\s*[:=：]\s*(?:"[^"\r\n]*"|'[^'\r\n]*'|[^\s,;]+)"""),
    re.compile(r"(?i)https?://[^/\s:]+:[^/\s@]+@"),
    re.compile(r"\b[a-zA-Z0-9+/=_-]{48,}\b"),
]
def clean(s):
    s = re.sub(r"[\x00-\x08\x0b\x0c\x0e-\x1f\u202a-\u202e\u2066-\u2069\ud800-\udfff]", "", s)
    for pattern in SECRETS:
        s = pattern.sub("•••", s)
    return s

def trusted(path, root):
    # Do not follow a session path or project junction outside the expected tree.
    try:
        return path.is_file() and path.resolve(strict=True).is_relative_to(root.resolve(strict=True))
    except (OSError, RuntimeError):
        return False

def body(row):
    msg=row.get("message")
    if not isinstance(msg,dict) or row.get("type")!=msg.get("role"):
        return ""
    content=msg.get("content")
    if isinstance(content,list):
        parts=[]
        for block in content:
            if not isinstance(block,dict) or block.get("type")!="text" or not isinstance(block.get("text"),str):
                continue
            piece=block["text"]
            if row["type"]=="user" and piece.strip().startswith("<system-reminder>"):
                continue
            parts.append(piece)
        content="\n".join(parts)
    return content.replace("\r\n","\n") if isinstance(content,str) else ""

def text_row(row, cli):
    role = row.get("type")
    if role not in ("user", "assistant") or row.get("isSidechain") or row.get("isMeta"):
        return None
    if row.get("sessionId") != cli:
        return "foreign"
    if row.get("isCompactSummary") or row.get("isVisibleInTranscriptOnly"):
        return None
    if role=="user" and (row.get("hostSaysNotTyped") or row.get("turnOrigin") not in (None,"human")):
        return None
    content = body(row).strip()
    if not content or content.startswith(("<local-command-", "<command-name>", "<system-reminder>", "<task-notification>")):
        return None
    text = clean(content)
    return dict(role=role, text=text[:MAX_TEXT], clipped=len(text)>MAX_TEXT,
                stamp=str(row.get("timestamp",""))[:32])

def backward(p, end):
    """Yield complete lines newest first, with a byte position for the next page."""
    with p.open("rb") as stream:
        pos = end
        partial = b""
        too_long = False
        while pos:
            chunk = min(pos, 131072)
            pos -= chunk
            stream.seek(pos)
            data = stream.read(chunk)
            if len(data) != chunk:
                raise ValueError("changed")
            hi = len(data)
            while hi:
                boundary = data.rfind(b"\n", 0, hi)
                part = data[boundary+1:hi]
                if not too_long:
                    if len(part) + len(partial) > MAX_LINE:
                        too_long = True
                        partial = b""
                    else:
                        partial = part + partial
                if boundary < 0:
                    break
                yield pos+boundary+1, (None if too_long else partial)
                partial = b""
                too_long = False
                hi = boundary
        if end:
            yield 0, (None if too_long else partial)

def turn_ok(m, file, now):
    if (m.get("isArchived") or m.get("interruptedAwaitingPerson") or m.get("queuedSideSessionNotes")
            or not m.get("lastAssistantUuid") or m.get("lastAssistantCliSessionId") != m["cliSessionId"]
            or not (m.get("lastTurnEdgeAt") or 0) > (m.get("latestUserFrameAt") or 0)
            or max(file.stat().st_mtime, (m.get("lastActivityAt") or 0)/1000) > now - QUIET_SECONDS):
        return False
    length = file.stat().st_size
    for pos, line in backward(file, length):
        if line is None or length-pos > MAX_PAGE:
            return False
        if not line.strip():
            continue
        try:
            row = json.loads(line)
        except (ValueError, RecursionError):
            return False
        if not isinstance(row, dict):
            return False
        if row.get("isSidechain"):
            continue
        if row.get("type") in ("assistant","user"):
            return (row.get("type") == "assistant" and row.get("sessionId") == m["cliSessionId"]
                    and row.get("uuid") == m["lastAssistantUuid"]
                    and (row.get("message") or {}).get("stop_reason") == "end_turn")
        if row.get("type") in ("progress","queue-operation") or row.get("subtype") in ("api_error", "retry"):
            return False
    return False

def powershell_path():
    root = os.environ.get("SystemRoot")
    if root:
        path = Path(root) / "System32" / "WindowsPowerShell" / "v1.0" / "powershell.exe"
        if path.is_file():
            return str(path)
    return shutil.which("powershell.exe") or shutil.which("pwsh.exe")

def run_powershell_readonly(code, timeout, cwd=None):
    exe = powershell_path()
    if not exe:
        return None
    response = subprocess.run([exe, "-NoProfile", "-NonInteractive", "-Command", code],
                              stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=timeout, cwd=cwd,
                              creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    return json.loads(response.stdout) if response.returncode == 0 else None

CLI_ROOTS = {
    "claude-3p": r"""@("$env:LOCALAPPDATA\Claude-3p\claude-code")""",
    "claude-official": r"""@("$env:APPDATA\Claude\claude-code","$env:LOCALAPPDATA\Claude\claude-code","$env:LOCALAPPDATA\AnthropicClaude\claude-code")""",
}

def running_sources() -> set[str]:
    """Identify CLI processes by installation root, returning only known source keys."""
    roots = ";".join(f"'{key}'={paths}" for key, paths in CLI_ROOTS.items())
    ps = "$roots=@{" + roots + "}\n" + r"""
$active = @(Get-Process -Name claude -ErrorAction Ignore | ForEach-Object {
    $path = $_.Path
    if ($path) {
        foreach ($key in $roots.Keys) {
            foreach ($root in $roots[$key]) {
                if ($path.StartsWith($root+'\',[StringComparison]::OrdinalIgnoreCase)) {
                    $key
                    break
                }
            }
        }
    }
} | Sort-Object -Unique)
ConvertTo-Json -InputObject $active -Compress
"""
    try:
        data = run_powershell_readonly(ps, timeout=5)
        if isinstance(data, list):
            return {key for key in data if isinstance(key, str) and key in SOURCES}
    except (OSError, ValueError, TypeError, subprocess.TimeoutExpired):
        pass
    return set()

def agent_states(source="claude-3p"):
    """Only the official, read-only JSON listing from the running Desktop's CLI."""
    roots = CLI_ROOTS[source]
    ps = "$roots=" + roots + "\n" + r"""
$ErrorActionPreference='Stop'
[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)
$paths=@(Get-Process -Name claude -ErrorAction Ignore | Where-Object {
    $candidate=$_.Path
    $candidate -and @($roots | Where-Object { $candidate.StartsWith($_+'\',[StringComparison]::OrdinalIgnoreCase) }).Count -gt 0
} | Select-Object -ExpandProperty Path -Unique)
if ($paths.Count -ne 1) {exit 2}
$env:CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC='1'
$env:DISABLE_AUTOUPDATER='1'
$env:DISABLE_TELEMETRY='1'
$env:DISABLE_ERROR_REPORTING='1'
$env:DISABLE_INSTALLATION_CHECKS='1'
& $paths[0] agents --json --all
exit $LASTEXITCODE
"""
    try:
        data=run_powershell_readonly(ps, timeout=12, cwd=os.environ.get("LOCALAPPDATA"))
        if not isinstance(data,list):return None
        states={}
        for item in data:
            sid=item.get("sessionId")
            if not sid: continue
            kind=item.get("kind")
            state=item.get("status")
            states[sid]=state if sid not in states and kind=="interactive" and state in ("busy","waiting","idle") else "unknown"
        return states
    except (OSError, ValueError, KeyError, TypeError, AttributeError, subprocess.TimeoutExpired):
        return None

def desktop_versions():
    """Return installation versions without exposing the installation path."""
    local = os.environ.get("LOCALAPPDATA")
    if not local:
        return []
    root = Path(local) / "AnthropicClaude"
    versions = [p.name[4:] for p in root.glob("app-*")
                if VERSION.fullmatch(p.name[4:]) and (p / "claude.exe").is_file()]
    return sorted(set(versions), key=lambda version: tuple(map(int, version.split("."))))

def running_desktop_version():
    """Read process metadata only. Never probe a Desktop window from SSH."""
    ps = r"""
$root = "$env:LOCALAPPDATA\AnthropicClaude"
$versions = @(Get-Process -Name Claude -ErrorAction Ignore | ForEach-Object {
    $path = $_.Path
    if ($path -and $path.StartsWith($root+'\',[StringComparison]::OrdinalIgnoreCase) -and
        $path.Substring($root.Length) -match '^\\app-[0-9]+(?:\.[0-9]+){1,3}\\Claude\.exe$') {
        [string]$_.ProductVersion
    }
} | Sort-Object -Unique)
ConvertTo-Json -InputObject $versions -Compress
"""
    try:
        data = run_powershell_readonly(ps, timeout=5)
        if isinstance(data, list) and len(data) == 1 and isinstance(data[0], str) and VERSION.fullmatch(data[0]):
            return data[0]
    except (OSError, ValueError, TypeError, subprocess.TimeoutExpired):
        pass
    return ""

WORKSPACE_ACTIONS = ("fs_list", "fs_read", "fs_raw", "git_status", "git_diff")
WORKSPACE_TEXT = 256 << 10
# Redact across the visible byte boundary while keeping both reads and responses bounded.
WORKSPACE_REDACTION_LOOKAHEAD = 4096
WORKSPACE_IMAGE = 2 << 20
WORKSPACE_RAW = 8 << 20
WORKSPACE_IMAGES = {
    ".png": "image/png", ".jpg": "image/jpeg", ".jpeg": "image/jpeg", ".gif": "image/gif",
    ".webp": "image/webp", ".bmp": "image/bmp", ".ico": "image/x-icon",
}
WORKSPACE_TYPES = {
    **WORKSPACE_IMAGES, ".html": "text/html", ".htm": "text/html", ".css": "text/css",
    ".js": "text/javascript", ".mjs": "text/javascript", ".cjs": "text/javascript",
    ".json": "application/json", ".map": "application/json", ".svg": "image/svg+xml",
    ".woff": "font/woff", ".woff2": "font/woff2", ".ttf": "font/ttf", ".otf": "font/otf",
    ".txt": "text/plain", ".xml": "application/xml", ".csv": "text/csv", ".md": "text/markdown",
}
LARGE_DIRECTORIES = {"node_modules", "bin", "obj", "__pycache__", "vendor", "dist", "build", "target"}
SECRET_EXTENSIONS = {".pem", ".key", ".p12", ".pfx", ".jks", ".kdbx"}
WINDOWS_DEVICE = re.compile(r"^(?:con|prn|aux|nul|com[1-9¹²³]|lpt[1-9¹²³])(?:\.|$)", re.I)


class WorkspaceError(Exception):
    pass


def workspace_parts(path, allow_root=False):
    if not isinstance(path, str) or len(path) > 4096 or any(
            unicodedata.category(ch) in ("Cc", "Cs") for ch in path):
        raise WorkspaceError("invalid_path")
    if path.startswith(("/", "\\")) or ":" in path:
        raise WorkspaceError("outside_workspace")
    parts = tuple(path.split("/")) if path else ()
    if ".." in parts:
        raise WorkspaceError("outside_workspace")
    if (not parts and not allow_root or "\\" in path or any(
            not name or name.endswith((".", " ")) or WINDOWS_DEVICE.match(name) for name in parts)):
        raise WorkspaceError("invalid_path")
    return parts


def workspace_secret(parts):
    for name in parts:
        name = name.casefold()
        if name in {".env.example", ".env.sample", ".env.template"}:
            continue
        if (name in {".git", ".env", ".npmrc", ".pypirc", ".netrc"}
                or name.startswith((".env.", "id_rsa", "id_ed25519", "id_ecdsa", "credentials"))
                or any(word in name for word in ("secret", "cookie", "passwd"))
                or ("token" in name and name.endswith(".json"))
                or name in SECRET_EXTENSIONS or Path(name).suffix in SECRET_EXTENSIONS):
            return True
    return False


def workspace_resolve(root, target):
    try:
        resolved = target.resolve(strict=True)
    except (FileNotFoundError, NotADirectoryError):
        raise WorkspaceError("missing") from None
    except (OSError, RuntimeError, ValueError):
        raise WorkspaceError("invalid_path") from None
    if not resolved.is_relative_to(root):
        raise WorkspaceError("outside_workspace")
    return resolved


def workspace_target(root, path, directory=False):
    if isinstance(path, str) and len(path) <= 4096 and workspace_secret(path.replace("\\", "/").split("/")):
        raise WorkspaceError("blocked_secret")
    parts = workspace_parts(path, allow_root=directory)
    target = workspace_resolve(root, root.joinpath(*parts))
    if workspace_secret(target.relative_to(root).parts):
        raise WorkspaceError("blocked_secret")
    info = target.stat()
    if directory and not stat.S_ISDIR(info.st_mode):
        raise WorkspaceError("not_dir")
    if not directory and not stat.S_ISREG(info.st_mode):
        raise WorkspaceError("not_file")
    if not directory and info.st_nlink > 1:
        # A hard link has no canonical name through which to check its other paths.
        raise WorkspaceError("blocked_secret")
    return target


def workspace_bytes(root, target, limit):
    expected = target.stat()
    descriptor = os.open(target, os.O_RDONLY | getattr(os, "O_BINARY", 0) |
                         getattr(os, "O_NONBLOCK", 0) | getattr(os, "O_NOFOLLOW", 0))
    with os.fdopen(descriptor, "rb") as source:
        actual = os.fstat(source.fileno())
        if not stat.S_ISREG(actual.st_mode):
            raise WorkspaceError("not_file")
        if actual.st_nlink > 1:
            raise WorkspaceError("blocked_secret")
        # Check the open file's identity and resolve the path again before returning any bytes.
        current = workspace_resolve(root, target)
        if workspace_secret(current.relative_to(root).parts):
            raise WorkspaceError("blocked_secret")
        if not os.path.samestat(expected, actual) or not os.path.samestat(current.stat(), actual):
            raise WorkspaceError("read_failed")
        return source.read(limit + 1), actual.st_size


def workspace_text(data):
    window = data[:WORKSPACE_TEXT + WORKSPACE_REDACTION_LOOKAHEAD]
    bounded = clean(window.decode("utf-8", errors="replace")).encode("utf-8")
    return (bounded[:WORKSPACE_TEXT].decode("utf-8", errors="ignore"),
            max(len(data), len(bounded)) > WORKSPACE_TEXT)


def workspace_image_signature(ext, data):
    if ext == ".webp":
        return data.startswith(b"RIFF") and data[8:12] == b"WEBP"
    return data.startswith({
        ".png": b"\x89PNG\r\n\x1a\n", ".jpg": b"\xff\xd8\xff", ".jpeg": b"\xff\xd8\xff",
        ".gif": (b"GIF87a", b"GIF89a"), ".bmp": b"BM", ".ico": b"\x00\x00\x01\x00",
    }[ext])


def workspace_git_executable():
    candidate = shutil.which("git")
    if candidate:
        return str(Path(candidate).resolve(strict=True))
    program_files = os.environ.get("ProgramFiles")
    if program_files:
        fallback = Path(program_files) / "Git" / "cmd" / "git.exe"
        if fallback.is_file():
            return str(fallback)
    return None


def workspace_git(root, executable, args, limit=WORKSPACE_RAW, config=()):
    # Never inherit redirection to another worktree or index, user-selected helpers,
    # packet tracing paths, or pathspec modes from the SSH environment.
    env = {key: value for key, value in os.environ.items() if not key.upper().startswith("GIT_")}
    env.update(GIT_LITERAL_PATHSPECS="1", GIT_TERMINAL_PROMPT="0", GIT_NO_LAZY_FETCH="1",
               GIT_ALLOW_PROTOCOL="")
    command = [executable, "--no-optional-locks", "--no-pager", "-c", "core.quotepath=false",
               "-c", "core.fsmonitor=false", "-c", "core.untrackedCache=false",
               "-c", "protocol.allow=never", "-c", f"safe.directory={root.as_posix()}", *config, *args]
    with subprocess.Popen(command, cwd=root, env=env, stdout=subprocess.PIPE,
                          stdin=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                          creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0)) as process:
        results = []

        def read_output():
            try:
                results.append(process.stdout.read(limit + 1))
            except OSError:
                pass

        reader = threading.Thread(target=read_output, daemon=True)
        reader.start()
        deadline = time.monotonic() + 8
        reader.join(8)
        try:
            if reader.is_alive() or not results:
                raise WorkspaceError("git_error")
            if len(results[0]) > limit:
                process.kill()
                return results[0][:limit], 0, True
            return results[0], process.wait(max(0, deadline - time.monotonic())), False
        except subprocess.TimeoutExpired:
            raise WorkspaceError("git_error") from None
        finally:
            if process.poll() is None:
                process.kill()
            reader.join()


def workspace_git_filters(root, executable):
    data, result, clipped = workspace_git(root, executable, [
        "config", "--null", "--name-only", "--get-regexp", r"^filter\..*\.(process|clean|required)$"], 65536)
    if result not in (0, 1) or clipped:
        raise WorkspaceError("git_error")
    config = []
    for key in sorted(set(data.decode("utf-8", errors="replace").split("\0")) - {""}):
        if not re.fullmatch(r"filter\.[\w.-]+\.(process|clean|required)", key):
            raise WorkspaceError("git_error")
        config.extend(("-c", key + ("=false" if key.endswith(".required") else "=")))
    return config


def workspace_git_root(root, executable):
    data, result, clipped = workspace_git(root, executable, [
        "rev-parse", "--show-toplevel", "--abbrev-ref", "HEAD"], 16384)
    if result and data:
        # rev-parse with HEAD fails before the first commit. The top level is independently valid.
        data, result, clipped = workspace_git(root, executable, ["rev-parse", "--show-toplevel"], 16384)
    if result or clipped or not data:
        return None
    repo = Path(os.fsdecode(data.splitlines()[0])).resolve(strict=True)
    return repo if root.is_relative_to(repo) else None


def workspace_git_path(root, repo, name, deleted=False):
    try:
        parts = workspace_parts(name.rstrip("/"))
        candidate = repo.joinpath(*parts)
        if not candidate.is_relative_to(root):
            return None
        relative = candidate.relative_to(root)
        sensitive = workspace_secret(relative.parts)
        # A deleted entry has no file to resolve or read. Validate its nearest existing parent.
        target = candidate
        while True:
            try:
                resolved = workspace_resolve(root, target)
                break
            except WorkspaceError as error:
                if str(error) != "missing" or not deleted or target == root or target.is_symlink():
                    raise
                target = target.parent
        if any(part.casefold() == ".git" for part in (*relative.parts, *resolved.relative_to(root).parts)):
            return None
        info = resolved.stat()
        hard_link = stat.S_ISREG(info.st_mode) and info.st_nlink > 1
        return relative.as_posix(), sensitive or hard_link or workspace_secret(resolved.relative_to(root).parts)
    except (WorkspaceError, OSError, ValueError):
        return None


def activity_stamp(record):
    stamp = record.get("lastActivityAt") or record.get("createdAt")
    return int(stamp) if isinstance(stamp, (int, float)) and not isinstance(stamp, bool) and 0 < stamp < 253402300799999 else 0

def model_id(value):
    if not isinstance(value, str) or re.search(r"[\x00-\x1f\x7f]", value):
        return ""
    key = value.strip()
    if not 1 <= len(key) <= 160 or "://" in key or clean(value) != value:
        return ""
    return key

def format_model_label(model_id):
    name = clean(model_id)
    base = name.removesuffix("[1m]")
    match = re.fullmatch(r"claude-(opus|sonnet|haiku|fable)-([0-9]+)(?:-([0-9]+))?", re.sub(r"-[0-9]{8}$", "", base))
    if not match:
        return name[:120]
    family, major, minor = match.groups()
    return (family.title() + " " + major + ("." + minor if minor else "") +
            (" (1M)" if base != name else ""))[:120]

def model_json(root, folder, filename):
    # Anchor both the directory and the file. A redirected library is not a trust root.
    path = root / folder / filename
    limit = 2 << 20
    try:
        expected = root.parent.resolve(strict=True) / root.name / folder / filename
        if path.resolve(strict=True) != expected or not trusted(path, root / folder):
            return {}
        info = path.stat()
        if info.st_nlink != 1 or info.st_size > limit:
            return {}
        with path.open("rb") as stream:
            if not os.path.samestat(info, os.fstat(stream.fileno())):
                return {}
            data = stream.read(limit + 1)
        obj = json.loads(data) if len(data) <= limit else None
        return obj if isinstance(obj, dict) else {}
    except (OSError, ValueError, RuntimeError):
        return {}

def published_models(document, encoded):
    try:
        if encoded:
            data = document.get("documentBytes")
            if not isinstance(data, str) or len(data) > 4 << 20:
                return []
            raw = base64.b64decode(data, validate=True)
            if len(raw) > 4 << 20:
                return []
            document = json.loads(raw)
        models = document["surfaces"]["cc"]["model_selector_config"][0]["models"]
        return models if isinstance(models, list) else []
    except (ValueError, TypeError, KeyError, IndexError, RecursionError):
        return []

def model_entries(items, origin):
    entries = {}
    for item in items:
        if not isinstance(item, dict):
            continue
        if origin == "config":
            key, label, family = item.get("name"), item.get("labelOverride"), item.get("anthropicFamilyTier")
            overflow, effort = False, True
        elif origin == "catalog":
            key, label, family = item.get("id"), item.get("name"), item.get("short_name")
            thinking = item.get("thinking")
            overflow = item.get("section") == "overflow"
            effort = isinstance(thinking, dict) and thinking.get("type") == "effort"
        else:
            key, label, family = item.get("model"), "", ""
            overflow, effort = False, False
        key = model_id(key)
        if not key or key in entries:
            continue
        # Never serialize nested config values or echo gateway addresses.
        label = clean(str(label or "")).strip()[:120] if isinstance(label, (str, int, float)) else ""
        if "://" in label:
            label = ""
        family = clean(family).lower() if isinstance(family, str) else ""
        entries[key] = dict(id=key, label=label or format_model_label(key),
                            family=family if re.fullmatch("[a-z0-9_-]{0,32}", family) else "",
                            section="overflow" if overflow else "main",
                            effort="effort" if effort else "none", source=origin)
        if len(entries) == 64:
            break
    return list(entries.values())

def load_model_catalog(source, records):
    if source not in SOURCES:
        return []
    env, directory = SOURCES[source]
    base = os.environ.get(env)
    if base:
        root = Path(base) / directory
        if source == "claude-3p":
            applied = model_json(root, "configLibrary", "_meta.json").get("appliedId")
            if (isinstance(applied, str) and re.fullmatch(r"[A-Za-z0-9._-]{1,128}", applied)
                    and not applied.startswith(".") and ".." not in applied):
                items = model_json(root, "configLibrary", applied + ".json").get("inferenceModels")
                if isinstance(items, list) and (entries := model_entries(items, "config")):
                    return entries
        for filename in ("published.json", "catalog.json"):
            document = model_json(root, "model-catalog", filename)
            entries = model_entries(published_models(document, filename == "published.json"), "catalog")
            if entries:
                return entries
    if source == "claude-official":
        items = records.values() if isinstance(records, dict) else records
        return model_entries(sorted(items, key=activity_stamp, reverse=True), "observed")
    return []

class Catalog:
    def __init__(self, index, projects, source="claude-3p"):
        self.records, self.paths, self.files = {}, {}, {}
        self.source = source
        self.exists = index is not None and index.is_dir()
        self.latest = self.latest_active = self.latest_activity = 0
        mtimes = {}
        self.invalid, self.duplicates = 0, set()
        for p in index.rglob("local_*.json") if self.exists else ():
            try:
                if not trusted(p,index):
                    raise ValueError()
                info = p.stat()
                if info.st_size > 32*1024*1024:
                    raise ValueError()
                m = json.loads(p.read_bytes())
                sid, cli = m["sessionId"], m.get("cliSessionId")
                if not LOCAL.fullmatch(sid) or sid != p.stem:
                    raise ValueError()
                if (not isinstance(cli, str) or not CLI.fullmatch(cli)):
                    if source != "claude-official" or cli not in (None, ""):
                        raise ValueError()
                if m.get("priorCliSessionIds") is not None and not isinstance(m["priorCliSessionIds"],list):
                    raise ValueError()
                if sid in self.records:
                    self.duplicates.add(sid)
                self.records[sid] = m
                self.paths[sid] = p
                mtimes[sid] = info.st_mtime_ns
            except (ValueError, TypeError, KeyError, OSError, RecursionError):
                self.invalid += 1
        for sid in self.duplicates:
            self.records.pop(sid)
            self.paths.pop(sid)
            self.invalid += 2
        self.owners = {}
        for sid, m in self.records.items():
            # Only surviving records participate, using the original stat snapshot.
            self.latest = max(self.latest, mtimes[sid])
            stamp = activity_stamp(m)
            self.latest_activity = max(self.latest_activity, stamp)
            if not m.get("isArchived"):
                self.latest_active = max(self.latest_active, stamp)
            for cli in self.segments(m):
                self.owners.setdefault(cli,set()).add(sid)
        for p in projects.glob("*/*.jsonl") if projects is not None else ():
            if p.stem in self.owners and trusted(p,projects):
                self.files.setdefault(p.stem,[]).append(p)

    @staticmethod
    def segments(m):
        earlier = m.get("priorCliSessionIds") or []
        current = m.get("cliSessionId")
        return list(dict.fromkeys(([current] if current else []) +
                     [x for x in reversed(earlier) if isinstance(x, str) and CLI.fullmatch(x)]))

    def locate(self, cli):
        candidates = self.files.get(cli, [])
        if len(candidates) != 1 or len(self.owners[cli]) != 1:
            return None
        return candidates[0]

    def guard(self,sid):
        m=self.records.get(sid)
        if not m or not m.get("title") or sum(x.get("title")==m["title"] for x in self.records.values()) != 1:
            return None
        cli=m.get("cliSessionId")
        if not cli:
            return None
        p=self.locate(cli)
        if not p:
            return None
        try:
            st=p.stat()
            if not turn_ok(m,p,time.time()):
                return None
            return dict(id=sid,cli=cli,index=str(self.paths[sid]),file=str(p),size=st.st_size,
                        ms=st.st_mtime_ns//1000000,title=m["title"],last=m["lastAssistantUuid"])
        except (OSError,TypeError,AttributeError,ValueError,OverflowError):
            return None

    def _listing_links(self):
        """Build a forest without mutating source records or exporting spawn metadata."""
        links={}
        for sid,m in self.records.items():
            spawn=m.get("spawnedFrom")
            fork=m.get("forkedFromSessionId")
            if ((spawn is not None and not isinstance(spawn,dict)) or
                    (fork is not None and not isinstance(fork,str))):
                continue
            source=spawn if spawn and isinstance(spawn.get("sessionId"),str) else {}
            parent=source.get("sessionId",fork)
            if not parent or not LOCAL.fullmatch(parent) or parent==sid or parent not in self.records:
                continue
            kind=("handoff" if source.get("handOff") is True else
                  "side" if source.get("sideSession") is True else
                  "fork" if parent==fork else "child")
            links[sid]=(parent,kind)

        # Visit each chain once. Drop every cycle edge, preserving incoming branches
        # and making the result independent of file enumeration order.
        done=set()
        for sid in self.records:
            path=set()
            while sid in links and sid not in done:
                if sid in path:
                    start=sid
                    while True:
                        sid=links.pop(sid)[0]
                        if sid==start:
                            break
                    break
                path.add(sid)
                sid=links[sid][0]
            done.update(path)
        return links

    def listing(self, states=None, model_map=None):
        links=self._listing_links()
        items=[]
        for sid,m in self.records.items():
            cli=m.get("cliSessionId")
            p=self.locate(cli)
            folder=str(m.get("cwd") or "").rstrip("/\\").replace("\\","/").split("/")[-1]
            state="history" if not p and self.source=="claude-official" else (
                states.get(cli,"history") if states is not None else "unknown")
            ready=state=="idle" and bool(self.guard(sid))
            wait=0
            reason="" if ready else state
            if m.get("isArchived"):
                reason="archived"
            elif not p:
                reason="ambiguous_file"
            elif state=="idle" and not ready:
                reason="unfinished"
                if m.get("queuedSideSessionNotes") or m.get("interruptedAwaitingPerson"):
                    reason="queued"
                elif not m.get("title") or sum(x.get("title")==m["title"] for x in self.records.values())!=1:
                    reason="duplicate_title"
                else:
                    try:
                        quiet_since=max(p.stat().st_mtime,(m.get("lastActivityAt") or 0)/1000)
                        elapsed=time.time()-quiet_since
                        if not math.isfinite(elapsed) or elapsed < -60:
                            reason="clock"
                        else:
                            wait=max(0,math.ceil(QUIET_SECONDS-elapsed))
                            if wait:reason="recent"
                    except (TypeError,ValueError,OSError,OverflowError):
                        reason="clock"
            parent,kind=links.get(sid,("",""))
            model = model_id(m.get("model"))
            label = (model_map or {}).get(model, {}).get("label") or format_model_label(model)
            effort = str(m.get("effort") or "").lower()
            if effort not in ("low", "medium", "high", "xhigh", "max", "auto"):
                effort = ""
            items.append(dict(id=sid, parentId=parent, spawnKind=kind, title=clean(str(m.get("title") or "未命名会话"))[:240],state=state,
                              project=clean(folder)[:100],archived=bool(m.get("isArchived")),
                              stamp=activity_stamp(m), model=model, modelLabel=label, effort=effort,
                              readable=bool(p),ready=ready,blockedReason=reason,waitSeconds=wait,
                              segments=len(self.segments(m))))
        return dict(items=sorted(items,key=lambda x:-x["stamp"]),invalid=self.invalid,live=states is not None)

    def page(self, sid, seg=0, end=-1, binding=None):
        m=self.records.get(sid)
        if m is None:
            return dict(error="missing")
        ids=self.segments(m)
        if not ids and seg==0 and end==-1 and not binding:
            return dict(rows=[], foreign=0, skipped=0, next=None, seg=0, missing=True)
        if not 0<=seg<len(ids) or end < -1:
            return dict(error="cursor")
        cli=ids[seg]
        if binding and binding != cli:
            return dict(error="changed")
        p=self.locate(cli)
        result=dict(rows=[], foreign=0, skipped=0, next=None, seg=seg, missing=not p)
        if p:
            size=p.stat().st_size
            if end>size:
                return dict(error="changed")
            start=size if end==-1 else end
            nchars=0
            for pos,line in backward(p,start):
                if line is None:
                    result["skipped"]+=1
                elif line.strip():
                    try:
                        item=text_row(json.loads(line),cli)
                        if item=="foreign":
                            result["foreign"]+=1
                        elif item:
                            # Stable within a particular transcript, including identical consecutive text.
                            item["key"]=digest(cli+":"+str(pos))[:24]
                            result["rows"].append(item)
                            nchars+=len(item["text"])
                    except (ValueError, TypeError, AttributeError, RecursionError):
                        result["skipped"]+=1
                if pos and (len(result["rows"])>=PAGE or start-pos>=MAX_PAGE or nchars>=110000):
                    result["next"]=dict(seg=seg,end=pos,binding=cli)
                    break
            result["rows"].reverse()
        if not result["next"] and seg+1<len(ids):
            result["next"]=dict(seg=seg+1,end=-1,binding=ids[seg+1])
        return result

    def _workspace_root(self, sid):
        if not isinstance(sid, str) or not LOCAL.fullmatch(sid) or sid not in self.records:
            raise WorkspaceError("missing")
        cwd = self.records[sid].get("cwd")
        if not isinstance(cwd, str) or not cwd or not Path(cwd).is_absolute():
            raise WorkspaceError("root_missing")
        try:
            root = Path(cwd).resolve(strict=True)
            if not root.is_dir():
                raise WorkspaceError("root_missing")
            if any(part.casefold() == ".git" for part in (*Path(cwd).parts, *root.parts)):
                raise WorkspaceError("blocked_secret")
        except (OSError, ValueError, RuntimeError):
            raise WorkspaceError("root_missing") from None
        return root

    def workspace(self, action, sid, path=""):
        try:
            root = self._workspace_root(sid)
            if action == "fs_list":
                return self._workspace_list(root, path, self.records[sid]["cwd"])
            if action == "git_status":
                if path != "":
                    raise WorkspaceError("invalid_path")
                return self._workspace_git_status(root)
            target = workspace_target(root, path)
            if action == "fs_read":
                return self._workspace_read(root, target)
            if action == "fs_raw":
                return self._workspace_raw(root, target, path)
            if action == "git_diff":
                return self._workspace_git_diff(root, target, path)
            return dict(error="unknown")
        except WorkspaceError as error:
            code = str(error)
        except (OSError, ValueError, RuntimeError):
            code = "read_failed"
        if action == "fs_list" and code == "root_missing":
            return dict(error=code, rootMissing=True, entries=[], total=0, truncated=False, project="", rootHash="")
        if action == "git_status":
            return dict(error=code, isGit=False, changes=[], total=0, truncated=False)
        return dict(error=code)

    @staticmethod
    def _workspace_list(root, path, cwd):
        directory = workspace_target(root, path, directory=True)
        total = 0

        def visible_entries():
            nonlocal total
            for candidate in directory.iterdir():
                name = candidate.name
                rel = path + "/" + name if path else name
                if name.casefold() == ".git":
                    continue
                try:
                    parts = workspace_parts(rel)
                    resolved = workspace_resolve(root, candidate)
                    canonical = resolved.relative_to(root).parts
                    if any(part.casefold() == ".git" for part in canonical):
                        continue
                    info = resolved.stat()
                except (WorkspaceError, OSError):
                    continue
                if stat.S_ISDIR(info.st_mode):
                    kind, size = "dir", 0
                    group = int(name.startswith(".") or name.casefold() in LARGE_DIRECTORIES)
                elif stat.S_ISREG(info.st_mode):
                    kind, size, group = "file", info.st_size, 2
                else:
                    continue
                total += 1
                yield (group, name.casefold(), name), dict(
                    name=name, path=rel, kind=kind, size=size,
                    sensitive=workspace_secret(parts) or workspace_secret(canonical) or
                    (kind == "file" and info.st_nlink > 1),
                    ext=candidate.suffix.lower() if kind == "file" else "")

        entries = [row for _, row in heapq.nsmallest(200, visible_entries(), key=lambda item: item[0])]
        formatted = cwd.replace("\\", "/").rstrip("/")
        root_hash = digest(formatted.upper())
        project = clean(formatted.rsplit("/", 1)[-1] or root.anchor)[:100]
        return dict(entries=entries, total=total, truncated=total > len(entries), project=project,
                    rootMissing=False, rootHash=root_hash)

    @staticmethod
    def _workspace_read(root, target):
        ext = target.suffix.lower()
        mime = WORKSPACE_IMAGES.get(ext)
        if mime:
            size = target.stat().st_size
            if size > WORKSPACE_IMAGE:
                return dict(kind="too_large", size=size)
            data, size = workspace_bytes(root, target, WORKSPACE_IMAGE)
            if size > WORKSPACE_IMAGE or len(data) > WORKSPACE_IMAGE:
                return dict(kind="too_large", size=max(size, len(data)))
            if workspace_image_signature(ext, data):
                return dict(kind="image", mime=mime, base64=base64.b64encode(data).decode("ascii"), size=len(data))
        else:
            data, size = workspace_bytes(root, target, WORKSPACE_TEXT + WORKSPACE_REDACTION_LOOKAHEAD)
        if b"\0" in data[:4096]:
            return dict(kind="binary", size=size)
        content, clipped = workspace_text(data)
        return dict(kind="text", content=content, size=size, lines=len(content.splitlines()), ext=ext,
                    truncated=clipped or max(size, len(data)) > WORKSPACE_TEXT, isHtml=ext in (".html", ".htm"))

    @staticmethod
    def _workspace_raw(root, target, path):
        mime = WORKSPACE_TYPES.get(Path(path).suffix.lower())
        if not mime or WORKSPACE_TYPES.get(target.suffix.lower()) != mime:
            raise WorkspaceError("unsupported_type")
        if target.stat().st_size > WORKSPACE_RAW:
            raise WorkspaceError("too_large")
        data, size = workspace_bytes(root, target, WORKSPACE_RAW)
        if size > WORKSPACE_RAW or len(data) > WORKSPACE_RAW:
            raise WorkspaceError("too_large")
        return dict(mime=mime, base64=base64.b64encode(data).decode("ascii"), size=len(data))

    @staticmethod
    def _workspace_git_status(root):
        result = dict(isGit=False, branch="", ahead=0, behind=0, changes=[], total=0, truncated=False)
        executable = workspace_git_executable()
        if not executable:
            return dict(result, reason="no_git")
        repo = workspace_git_root(root, executable)
        if repo is None:
            return dict(result, reason="not_git")
        filters = workspace_git_filters(root, executable)
        data, status, clipped = workspace_git(root, executable, [
            "status", "--porcelain=v1", "-z", "-b", "-unormal", "--ignore-submodules=all", "--", "."],
            config=filters)
        if status or clipped:
            raise WorkspaceError("git_error")
        records = iter(data.decode("utf-8", errors="replace").split("\0"))
        header = next(records).removeprefix("## ")
        for value in ("ahead", "behind"):
            count = re.search(rf"\b{value} (\d+)", header[header.rfind(" ["):] if " [" in header else "")
            if count:
                result[value] = int(count.group(1))
        branch = header.split("...", 1)[0]
        for prefix in ("No commits yet on ", "Initial commit on "):
            branch = branch.removeprefix(prefix)
        tracked, untracked = [], []
        total = 0
        for row in records:
            if len(row) < 4:
                continue
            code = row[:2]
            rename = "R" in code or "C" in code
            old = next(records, "") if rename else ""
            entry = workspace_git_path(root, repo, row[3:], deleted="D" in code)
            if entry is None:
                continue
            path, sensitive = entry
            if rename:
                old_entry = workspace_git_path(root, repo, old, deleted=True)
                sensitive |= bool(old_entry and old_entry[1])
            unstaged = code == "??" or code[1] != " "
            staged = code[0] not in ("?", " ")
            total += 1
            group = untracked if code == "??" else tracked
            if len(group) < 250:
                group.append(dict(path=path, code=code, staged=staged, unstaged=unstaged, sensitive=sensitive))
        return dict(result, isGit=True, branch=clean(branch)[:240], changes=(tracked + untracked)[:250],
                    total=total, truncated=total > 250)

    @staticmethod
    def _workspace_git_diff(root, target, path):
        executable = workspace_git_executable()
        if not executable or workspace_git_root(root, executable) is None:
            return dict(error="not_git")
        filters = workspace_git_filters(root, executable)
        args = ["diff", "--no-color", "--no-ext-diff", "--no-textconv", "--no-renames", "--relative",
                "--ignore-submodules=all"]
        head, status, clipped = workspace_git(root, executable, ["rev-parse", "--verify", "HEAD"], 16384)
        if clipped:
            raise WorkspaceError("git_error")
        comparisons = [["HEAD"]] if status == 0 and head else [[], ["--cached"]]
        raw = b""
        for comp in comparisons:
            piece, status, limited = workspace_git(root, executable, [*args, *comp, "--", path],
                                                   WORKSPACE_TEXT + WORKSPACE_REDACTION_LOOKAHEAD, filters)
            if status:
                raise WorkspaceError("git_error")
            raw += piece
            clipped |= limited
            if limited:
                break
        binary = any(line.startswith((b"Binary files ", b"GIT binary patch")) for line in raw.splitlines())
        if not raw:
            _, tracked, limited = workspace_git(root, executable, [
                "ls-files", "--error-unmatch", "--", path], 16384)
            if limited or tracked not in (0, 1):
                raise WorkspaceError("git_error")
            if tracked == 1:
                if target.stat().st_size > WORKSPACE_TEXT:
                    return dict(diff="", truncated=True, binary=False, empty=True)
                data, size = workspace_bytes(root, target, WORKSPACE_TEXT)
                binary = b"\0" in data[:4096]
                if not binary and max(size, len(data)) <= WORKSPACE_TEXT:
                    lines = data.splitlines()
                    header = f"--- /dev/null\n+++ b/{path}\n@@ -0,0 +1,{len(lines)} @@\n"
                    raw = header.encode("utf-8") + b"".join(b"+" + line + b"\n" for line in lines)
                elif max(size, len(data)) > WORKSPACE_TEXT:
                    clipped = True
        diff, redacted_clipped = workspace_text(raw)
        return dict(diff=diff, truncated=clipped or redacted_clipped,
                    binary=binary, empty=not diff and not binary)


DECISION="confirm-original-send-v1"
def digest(value):
    return hashlib.sha256(value.encode("utf8")).hexdigest()

def anchor(p, size):
    with p.open("rb") as f:
        if os.fstat(f.fileno()).st_size<size:
            raise ValueError("truncated")
        n=min(size,4096)
        f.seek(size-n)
        buf=f.read(n)
        if len(buf)!=n or not buf.endswith(b"\n"):
            raise ValueError("incomplete")
        return hashlib.sha256(buf).hexdigest()

def observe(catalog, sid, receipt):
    """Only count new human input and its own assistant descendants."""
    cli=receipt["cli"]
    if catalog.records.get(sid,{}).get("cliSessionId")!=cli:
        return "conflict"
    path=catalog.locate(cli)
    start=receipt["offset"]
    if not path or anchor(path,start)!=receipt["anchor"]:
        return "conflict"
    chain=set()
    status="pending"
    with path.open("rb") as f:
        f.seek(start)
        while True:
            line=f.readline(MAX_LINE+1)
            if not line or not line.endswith(b"\n"):
                return "conflict" if len(line)>MAX_LINE else status
            if f.tell()-start>64*1024*1024:
                return "conflict"
            row=json.loads(line)
            if row.get("isSidechain"):
                continue
            if row.get("sessionId")!=cli:
                if row.get("type") in ("user","assistant"):return "conflict"
                continue
            uuid=row.get("uuid")
            if not uuid:continue
            kind=row.get("type")
            if row.get("isMeta") or row.get("isCompactSummary") or row.get("isVisibleInTranscriptOnly"):
                # An internal, non-rendered event may be a parent in the same turn.
                if row.get("parentUuid") in chain:chain.add(uuid)
                continue
            if kind=="user" and row.get("turnOrigin")=="human" and not row.get("hostSaysNotTyped"):
                if chain:return "conflict"
                if (row.get("entrypoint") not in ENTRYPOINTS[catalog.source] or row.get("userType")!="external"
                        or digest(receipt["salt"]+body(row))!=receipt["body"]):
                    return "conflict"
                chain.add(uuid)
                status="received"
            elif row.get("parentUuid") in chain:
                if kind=="user" and row.get("turnOrigin") not in (None,"human"):
                    continue
                chain.add(uuid)
                if kind=="assistant" and not row.get("isApiErrorMessage") and body(row).strip():
                    if row["message"].get("stop_reason")=="end_turn":return "replied"
                    status="responding"
    return status

def store_receipt(path, data):
    # Only write after a confirmed action. No titles, draft, replies or credentials.
    temp=path.with_suffix("."+secrets.token_hex(8)+".tmp")
    with temp.open("x",encoding="ascii") as f:
        json.dump(data,f)
        f.flush()
        os.fsync(f.fileno())
    os.replace(temp,path)

def read_receipt(catalog,root,sid):
    if not isinstance(sid,str) or not LOCAL.fullmatch(sid):
        return "conflict",{}
    p=root/(digest(sid)+".json")
    try:
        if not p.exists():return "none",{}
        rec=json.loads(p.read_bytes())
        if rec.get("state")=="refused":return "refused",rec
        return observe(catalog,sid,rec),rec
    except (ValueError,TypeError,KeyError,AttributeError,OSError):
        return "conflict",{}

def delivery_status(catalog,root,sid):
    return read_receipt(catalog,root,sid)[0]

def receipt_summary(catalog,root,sid):
    status,rec=read_receipt(catalog,root,sid)
    attempt=rec.get("attempt","")
    return dict(delivery=status,attempt=attempt if isinstance(attempt,str) and
                re.fullmatch(r"[a-f0-9]{32}",attempt) else "")

def dispatch_confirmed(catalog,root,ticket,invoke):
    """Reserve one attempt before touching UIA. Failure after reservation stays unknown."""
    sid=ticket["id"]
    recpath=root/(digest(sid)+".json")
    root.mkdir(parents=True,exist_ok=True)
    # The same baseline is single-use even across two SSH processes. An exclusive
    # create is atomic on the local Windows drive. No stale lock can expire into a retry.
    claim=root/(digest(sid+ticket["guard"]["cli"]+ticket["guard"]["last"])+".once")
    previous=delivery_status(catalog,root,sid)
    if previous not in ("none","refused","replied"):
        return dict(error="unresolved",delivery=previous)
    g=ticket["guard"]
    if catalog.guard(sid)!=g:return dict(error="changed")
    salt=secrets.token_hex(16)
    record=dict(cli=g["cli"],attempt=ticket["attempt"],offset=g["size"],anchor=anchor(Path(g["file"]),g["size"]),
                salt=salt,body=digest(salt+ticket["text"]),created=int(time.time()),state="pending")
    try:
        with claim.open("xb") as reservation:
            reservation.write(b"1")
    except FileExistsError:
        return dict(error="duplicate")
    store_receipt(recpath,record)
    try:
        result=invoke()
    except Exception:
        return dict(delivery="pending")
    if result.get("error") in {"changed","not_idle","concurrent","mismatch","version","window_count",
                                "version_unsupported","host_unpinned","host","invalid_source","invalid_versions",
                                "offscreen","text","secret","expired"}:
        # Only errors proven to precede the one invocation may release this claim.
        record["state"]="refused"
        store_receipt(recpath,record)
        claim.unlink()
        return result
    return dict(delivery="pending",pressed=result.get("pressed") is True)

class Delivery:
    """A ticket lives in one SSH process. Nothing on the read path calls Invoke."""
    def __init__(self,root,ui):
        self.root=root
        self.ui=ui
        self.ticket=None

    def handle(self,catalog,req):
        sid=req.get("id")
        if req["action"]=="track":
            return receipt_summary(catalog,self.root,sid)
        old=self.ticket
        self.ticket=None
        if req["action"]=="cancel":return dict(cancelled=True)
        if req["action"]=="refocus":
            # Opt-in focus operation. A previously acknowledged turn must own the stale text.
            if req.get("current")!=sid or not isinstance(sid,str) or not LOCAL.fullmatch(sid):
                return dict(error="changed")
            state,rec=read_receipt(catalog,self.root,sid)
            g=catalog.guard(sid)
            if state!="replied" or not g or rec.get("cli")!=g["cli"]:
                return dict(error="not_idle")
            return self.ui(catalog,dict(action="refocus",current=sid,id=sid,
                                        salt=rec["salt"],body=rec["body"]),g)
        text=req.get("text")
        if (req.get("current")!=sid or not isinstance(sid,str) or not LOCAL.fullmatch(sid)
                or not isinstance(text,str) or not text or text!=text.strip() or len(text)>12000
                or "\r" in text or text.startswith(("/","!","#","<system-reminder>"))):
            return dict(error="text")
        if clean(text)!=text:return dict(error="secret")
        if req["action"]=="prepare":
            state=delivery_status(catalog,self.root,sid)
            if state not in ("none","refused","replied"):
                return dict(error="unresolved",delivery=state)
            guard=catalog.guard(sid)
            if not guard:return dict(error="not_idle")
            probe=self.ui(catalog,dict(action="prepare",id=sid,current=sid,text=text),guard)
            if probe.get("error"):return probe
            if not probe.get("eligible") or not probe.get("pair") or probe.get("current")!=sid:
                return dict(error="mismatch")
            token=secrets.token_hex(24)
            self.ticket=dict(id=sid,text=text,guard=guard,pair=probe["pair"],token=token,attempt=secrets.token_hex(16),
                             deadline=int(time.time()*1000)+90000)
            return dict(current=sid,ticket=token,attempt=self.ticket["attempt"],eligible=True)
        if (req["action"]!="commit" or not old or req.get("decision")!=DECISION
                or req.get("ticket")!=old["token"] or sid!=old["id"] or text!=old["text"]):
            return dict(error="confirmation")
        if time.time()*1000>=old["deadline"]:
            return dict(error="expired")
        action=dict(action="commit",id=sid,current=sid,text=text,decision=DECISION,
                    pair=old["pair"],deadline=old["deadline"])
        return dispatch_confirmed(catalog,self.root,old,lambda:self.ui(catalog,action,old["guard"]))

def desktop(catalog, req, scripts, expected=None):
    action=req["action"]
    data={"action":action,"expectedHost":getattr(catalog,"expected_host",""),
          "sessionSource":catalog.source,"allowedVersions":getattr(catalog,"allowed_versions",DEFAULT_VERSIONS)}
    if action == "set_model":
        if not data["expectedHost"]:
            return dict(error="host_unpinned")
        if data["expectedHost"].upper() != os.environ.get("COMPUTERNAME", "").upper():
            return dict(error="host")
        if catalog.source not in SOURCES or req.get("sessionSource", catalog.source) != catalog.source:
            return dict(error="invalid_source")
        sid, target = req.get("id"), req.get("model")
        if not isinstance(sid, str) or not LOCAL.fullmatch(sid) or sid != req.get("current"):
            return dict(error="changed")
        if not isinstance(target, str) or not target or model_id(target) != target:
            return dict(error="invalid_model")
        models = load_model_catalog(catalog.source, catalog.records)
        entry = next((m for m in models if m["id"] == target), None)
        if not entry:
            return dict(error="invalid_model")
        running = running_desktop_version()
        if running not in data["allowedVersions"]:
            return dict(error="version_unsupported", version=running)
        data.update(model=entry["id"], modelLabel=entry["label"], modelSection=entry["section"])
    if action not in ("check","observe"):
        states=agent_states(catalog.source)
        guards=[]
        for sid in {req.get("id"),req.get("current")}:
            g=catalog.guard(sid)
            if not g or not states or states.get(g["cli"])!="idle" or (expected is not None and expected!=g):
                return dict(error="not_idle")
            guards.append(g)
        data.update(id=req["id"],current=req["current"],guards=guards)
        if action=="refocus":
            if not expected or req["current"]!=req["id"]:return dict(error="changed")
            data.update(salt=req["salt"],body=req["body"])
        if action in ("draft","clear","prepare","commit"):
            text=req.get("text","")
            if not isinstance(text,str) or not 0<len(text)<=12000 or text!=text.strip() or "\x00" in text or "\r" in text:
                return dict(error="text")
            if action=="draft":
                if text.startswith(("/","!","#","<system-reminder>")):return dict(error="text")
                if clean(text)!=text:return dict(error="secret")
            data["text"]=text
        if action=="commit":
            if not expected or req.get("decision")!=DECISION or req.get("deadline",0)<=time.time()*1000:
                return dict(error="expired")
            data.update(pair=req["pair"],deadline=req["deadline"],decision=DECISION)
    encoded=base64.b64encode(scripts["host"].encode("utf-16-le")).decode("ascii")
    script="\n".join(line.strip() for line in scripts["ui"].splitlines() if not line.lstrip().startswith("#"))
    if action!="commit":
        # A read, draft, clear, navigation or preparation process cannot click Send.
        script=script.replace("$final.invoke.Invoke()","throw 'no commit'")
    message=json.dumps({"input":data,"script":script},ensure_ascii=True).encode("ascii")
    try:
        completed=subprocess.run(["pwsh.exe","-NoProfile","-NonInteractive","-NoLogo","-EncodedCommand",encoded],
            input=message,stdout=subprocess.PIPE,stderr=subprocess.DEVNULL,timeout=60,creationflags=subprocess.CREATE_NO_WINDOW)
        result=json.loads(completed.stdout)
        if result.get("current") and result["current"] not in catalog.records:
            return dict(error="changed")
        if "modelButton" in result:
            button = clean(str(result["modelButton"]))
            result["modelButton"] = "" if "://" in button else button[:160]
        return result
    except (OSError,ValueError,subprocess.TimeoutExpired):
        return dict(error="desktop")

WINDOW_ACTIONS = ("check", "observe", "select", "draft", "clear", "prepare", "commit", "refocus", "set_model")
DELIVERY_ACTIONS = ("prepare", "commit", "cancel", "track", "refocus")

def read_policy(req, host):
    """Validate identities and the client-supplied version policy before any action."""
    expected = req.get("expectedHost")
    action = req.get("action")
    window = action in WINDOW_ACTIONS
    if expected is None:
        expected = ""
    if not isinstance(expected, str):
        return dict(ok=False, error="host", actualHost=host)
    if window and not expected.strip():
        return dict(ok=False, error="host_unpinned")
    if expected and expected.upper() != host.upper():
        return dict(ok=False, error="host", actualHost=host)
    source = req.get("sessionSource", "auto")
    if source not in (*SOURCES, "auto") or (window and source == "auto"):
        return dict(ok=False, error="invalid_source")
    versions = req.get("allowedVersions")
    if versions is None or versions == []:
        versions = DEFAULT_VERSIONS
    elif not isinstance(versions,list) or not all(isinstance(ver,str) and VERSION.fullmatch(ver) for ver in versions):
        return dict(ok=False, error="invalid_versions")
    return dict(expected=expected, source=source, versions=versions)

def source_catalogs(source, projects):
    catalogs = {}
    for key, (appdata, directory) in SOURCES.items():
        if source == "auto" or key == source:
            base = os.environ.get(appdata)
            index = Path(base) / directory / "claude-code-sessions" if base else None
            catalogs[key] = Catalog(index, projects, key)
    return catalogs

def choose_source(catalogs, running=None):
    active = running or set()
    def rank(key):
        cat = catalogs[key]
        return (bool(cat.records), key in active, cat.latest_active, cat.latest_activity,
                cat.latest, len(cat.records), cat.exists, key == "claude-3p")
    return max(catalogs, key=rank)

def resolve_source(catalogs, requested, action):
    if requested != "auto":
        return requested
    probe = action in ("list", "doctor") and sum(bool(cat.records) for cat in catalogs.values()) >= 2
    return choose_source(catalogs, running=running_sources() if probe else None)

def source_summary(catalogs):
    return {key: dict(exists=cat.exists, count=len(cat.records)) for key, cat in catalogs.items()}

def doctor(host, policy):
    catalogs = source_catalogs(policy["source"], None)
    selected = resolve_source(catalogs, policy["source"], "doctor")
    installed = desktop_versions()
    running = running_desktop_version()
    return dict(ok=True, computerName=host, expectedHostMatch=bool(policy["expected"]),
                pythonVersion=platform.python_version(), osPlatform=sys.platform,
                sources=source_summary(catalogs),
                modelCount=len(load_model_catalog(selected, catalogs[selected].records)),
                selectedSource=selected, desktopVersions=installed, runningVersion=running,
                allowedVersionMatch=running in policy["versions"], gitAvailable=bool(workspace_git_executable()),
                powershellAvailable=bool(powershell_path()))

def handle_request(req, scripts, flows):
    host = os.environ.get("COMPUTERNAME", "")
    action = req.get("action")
    policy = read_policy(req, host)
    if "error" in policy:
        # A rejected prepare or commit must not leave a usable confirmation ticket.
        if action in WINDOW_ACTIONS:
            for flow in flows.values():
                flow.ticket = None
        return policy
    if action == "doctor":
        return doctor(host, policy)
    if action not in ("list", "read", *WORKSPACE_ACTIONS, *DELIVERY_ACTIONS, *WINDOW_ACTIONS):
        return dict(error="unknown")
    if action in WORKSPACE_ACTIONS and req.keys() - {"action", "id", "path", "expectedHost", "sessionSource", "allowedVersions"}:
        return dict(error="invalid_path")
    # Validate the target against the source before even the read-only version probe.
    if action in WINDOW_ACTIONS and not (action == "set_model" and "id" in req):
        running = running_desktop_version()
        if running not in policy["versions"]:
            for flow in flows.values():
                flow.ticket = None
            return dict(error="version_unsupported", version=running)
    catalogs = source_catalogs(policy["source"], Path.home()/".claude"/"projects")
    source = resolve_source(catalogs, policy["source"], action)
    catalog = catalogs[source]
    catalog.expected_host = policy["expected"]
    catalog.allowed_versions = policy["versions"]
    if action == "list":
        running = running_desktop_version()
        # The agent registry probe is read-only. It never opens, focuses or invokes a window.
        models = load_model_catalog(source, catalog.records)
        result = catalog.listing(agent_states(source) if catalog.exists else None, {m["id"]: m for m in models})
        result["models"] = models
        return dict(result, host=host, source=source, sourcePath=source, sources=source_summary(catalogs), runningVersion=running,
                    desktopVersions=desktop_versions(), writableDefault=running in DEFAULT_VERSIONS,
                    allowedVersionMatch=running in policy["versions"])
    if action in WORKSPACE_ACTIONS:
        return catalog.workspace(action, req.get("id"), req.get("path", ""))
    local = os.environ.get("LOCALAPPDATA")
    # Keep receipts and one-use reservations separate when session IDs overlap.
    folder = "receipts" if source == "claude-3p" else "receipts-official"
    root = Path(local)/"ClaudeTailDesk"/folder if local else None
    if action == "read":
        result = catalog.page(req.get("id"),**(req.get("cursor") or {}))
        if root is not None and not req.get("cursor") and not result.get("error"):
            result.update(receipt_summary(catalog,root,req.get("id")))
        return result
    if not local:
        return dict(error="source")
    if source not in flows:
        flows[source] = Delivery(root, lambda c,r,g:desktop(c,r,scripts,g))
    flow = flows[source]
    if action in WINDOW_ACTIONS or action == "cancel":
        for key, other in flows.items():
            if key != source:
                other.ticket = None
    if action in DELIVERY_ACTIONS:
        return flow.handle(catalog,req)
    flow.ticket = None
    return desktop(catalog,req,scripts)

def serve():
    scripts = json.loads(sys.stdin.buffer.readline())
    flows = {}
    for raw in sys.stdin.buffer:
        try:
            req=json.loads(raw)
            result=handle_request(req,scripts,flows)
            print(json.dumps(result,ensure_ascii=True,separators=(",",":")),flush=True)
        except (OSError,ValueError,TypeError,AttributeError,KeyError,RuntimeError):
            print('{"error":"source"}',flush=True)

if __name__=="__main__":
    serve()


