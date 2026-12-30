"""Read-only SSH smoke check. Reports aggregate counts without session content."""
import argparse
import base64
import json
import re
import subprocess
import sys
import threading
import time
from datetime import datetime
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SCRIPTS = ROOT / "remote"
COMMAND = ('python.exe -I -u -X utf8 -c "import sys,base64;'
           "exec(compile(base64.b64decode(sys.stdin.buffer.readline()),'reader.py','exec'))\"")
HOST = r"[a-zA-Z0-9][a-zA-Z0-9._-]*"
TARGET = re.compile(rf"(?:{HOST}@)?{HOST}")


def category(stderr):
    prefix = stderr.lower()
    if b"remote host identification has changed" in prefix:
        return "host_key_changed"
    if b"host key is known" in prefix and b"strict checking" in prefix:
        return "host_key_missing"
    if b"host key verification failed" in prefix:
        return "host_key_untrusted"
    if b"permission denied" in prefix:
        return "auth"
    if b"could not resolve hostname" in prefix:
        return "unresolved_target"
    if b"timed out" in prefix:
        return "timeout"
    if b"connection refused" in prefix or b"no route" in prefix:
        return "unreachable"
    if b"python.exe" in prefix and (b"not recognized" in prefix or b"not found" in prefix):
        return "python_missing"
    return "disconnected"


def run(target, expected_host, source):
    args = ["ssh.exe", "-T", "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
            "-o", "ConnectTimeout=10", "-o", "ClearAllForwardings=yes", "-o", "ForwardAgent=no",
            "-o", "ForwardX11=no", "-o", "ServerAliveInterval=10", "-o", "ServerAliveCountMax=2",
            "--", target, COMMAND]
    with subprocess.Popen(args, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE) as ssh:
        diagnostic = bytearray()

        def drain():
            while chunk := ssh.stderr.read(2048):
                diagnostic.extend(chunk[:max(0, 2048 - len(diagnostic))])

        drain_task = threading.Thread(target=drain, daemon=True)
        drain_task.start()

        def send(value):
            ssh.stdin.write(value + b"\n")
            ssh.stdin.flush()

        def request(action, **fields):
            send(json.dumps(dict(action=action, expectedHost=expected_host, sessionSource=source,
                                 **fields)).encode("ascii"))
            line = ssh.stdout.readline()
            if not line:
                raise EOFError
            result = json.loads(line)
            if result.get("error"):
                raise RuntimeError("host_mismatch" if result["error"] == "host" else "read_rejected")
            return result

        try:
            send(base64.b64encode((SCRIPTS / "reader.py").read_bytes()))
            send(b"{}")
            report = {"time": datetime.now().astimezone().isoformat(timespec="seconds")}
            report["doctor_live_ok"] = request("doctor").get("ok", False)
            start = time.monotonic()
            data = request("list")
            items = data["items"]
            source = data["source"]
            report["list"] = dict(count=len(items), invalid=data["invalid"], ready=sum(x["ready"] for x in items),
                                  idle=sum(r["state"] == "idle" for r in items),
                                  linked=sum(r["readable"] for r in items), archived=sum(r["archived"] for r in items),
                                  segments=sum(r["segments"] for r in items),
                                  latency_ms=round((time.monotonic()-start)*1000))
            start = time.monotonic()
            rows = [request("read", id=item["id"]) for item in items]
            report["recent"] = dict(pages=len(rows), with_text=sum(bool(r["rows"]) for r in rows),
                                    archived_foreign=sum(r["foreign"] for i,r in zip(items, rows) if i["archived"]),
                                    unmatched=sum(r["foreign"] for r in rows), skipped=sum(r["skipped"] for r in rows),
                                    messages=sum(len(r["rows"]) for r in rows), with_more=sum(bool(r["next"]) for r in rows),
                                    elapsed_ms=round((time.monotonic()-start)*1000))
            return report
        except (BrokenPipeError, EOFError):
            drain_task.join(timeout=2)
            raise RuntimeError(category(diagnostic)) from None
        finally:
            try:
                ssh.stdin.close()
            except BrokenPipeError:
                pass
            try:
                ssh.wait(timeout=12)
            except subprocess.TimeoutExpired:
                ssh.kill()
            drain_task.join(timeout=2)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--host", required=True, help="trusted SSH target")
    parser.add_argument("--expected-host", default="", help="optional remote Windows computer name")
    parser.add_argument("--source", choices=("auto", "claude-3p", "claude-official"), default="auto")
    args = parser.parse_args()
    if not TARGET.fullmatch(args.host) or (args.expected_host and not re.fullmatch(HOST, args.expected_host)):
        parser.error("invalid SSH target or computer name")
    try:
        print(json.dumps(run(args.host, args.expected_host, args.source), indent=2))
    except RuntimeError as error:
        print(f"read-only smoke check failed ({error})", file=sys.stderr)
        return 1
    except (OSError, ValueError, KeyError, TypeError):
        print("read-only smoke check could not complete", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
