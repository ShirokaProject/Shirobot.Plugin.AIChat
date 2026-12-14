"""Local MCP and binary file bridge; only this trusted process controls Docker.

All persistent state outside the data volume is management state, not executable
user input. The permanent tree is never a cleanup target and is mounted read-only.
"""
from contextlib import contextmanager
import argparse
import hashlib
import hmac
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import mimetypes
import os
from pathlib import Path
import re
import shutil
import subprocess
import threading
import time
from urllib.parse import parse_qs, urlsplit
import uuid


def atomic_json(path, value):
    temporary = path.with_suffix(".tmp")
    temporary.write_text(json.dumps(value, ensure_ascii=False, indent=2))
    temporary.chmod(0o600)
    temporary.replace(path)


class Sandbox:
    def __init__(self, config):
        self.config = config
        self.root = Path(config["storage"])
        self.jobs = self.root / "temporary"
        self.permanent = self.root / "permanent"
        for directory in (self.jobs, self.permanent / "envs", self.permanent / "files", self.permanent / "packages"):
            directory.mkdir(parents=True, exist_ok=True)
        self.state = Path(config["state"])
        self.state.mkdir(parents=True, exist_ok=True)
        self.lock = threading.RLock()
        self.execution = threading.Lock()
        self.active = set()
        self.stop = threading.Event()

    def docker(self, *args, timeout=20, data=None):
        completed = subprocess.run([self.config["docker"], *args], input=data, capture_output=True, timeout=timeout)
        if completed.returncode:
            raise RuntimeError(completed.stderr.decode(errors="replace")[-1500:] or "Container execution failed")
        return completed.stdout

    @staticmethod
    def identity(scope, turn):
        if not re.fullmatch(r"[a-f0-9]{32,64}", scope or "") or not re.fullmatch(r"[a-f0-9]{32}", turn or ""):
            raise ValueError("Missing trusted AIChat scope/turn metadata")
        return hashlib.sha256((scope + ":" + turn).encode()).hexdigest()[:32]

    def metadata(self, job):
        return self.state / (job + ".json")

    def records(self):
        for path in self.state.glob("*.json"):
            if re.fullmatch(r"[a-f0-9]{32}\.json", path.name):
                try:
                    yield path, json.loads(path.read_text())
                except (ValueError, OSError):
                    continue

    def _remove(self, job):
        if not re.fullmatch(r"[a-f0-9]{32}", job) or job in self.active:
            raise ValueError("Refusing to remove an active or invalid job")
        directory = self.jobs / job
        # The only cleanup root is temporary/. Never follow a replaced symlink.
        if directory.is_symlink():
            directory.unlink()
        elif directory.exists():
            shutil.rmtree(directory)
        self.metadata(job).unlink(missing_ok=True)

    def available_space(self):
        usage = shutil.disk_usage(self.root)
        budget = self.config.get("storage_bytes")
        return usage.free if budget is None else min(usage.free, max(0, budget - usage.used))

    def cleanup(self, required=0, exclude=None):
        removed = []
        with self.lock:
            records = sorted(self.records(), key=lambda item: item[1].get("last_used", 0))
            now = time.time()
            for _, record in records:
                job = record["job"]
                if job in self.active or job == exclude:
                    continue
                expired = now - record["created"] >= self.config.get("ttl_seconds", 86400)
                full = self.available_space() < required + self.config.get("reserve_bytes", 268435456)
                if expired or full:
                    self._remove(job)
                    removed.append(job)
            if self.available_space() < required + self.config.get("reserve_bytes", 268435456):
                raise ValueError("Storage full after temporary cleanup; permanent environments are preserved. Remove old files or increase storage.")
        return removed

    @contextmanager
    def job(self, scope, turn, required=0):
        job = self.identity(scope, turn)
        with self.lock:
            self.cleanup(required, exclude=job)
            directory = self.jobs / job
            metadata = self.metadata(job)
            if metadata.exists() and job not in self.active:
                previous = json.loads(metadata.read_text())
                if time.time() - previous["created"] >= self.config.get("ttl_seconds", 86400):
                    self._remove(job)
            if directory.is_symlink():
                raise ValueError("Invalid workspace")
            directory.mkdir(mode=0o700, exist_ok=True)
            path = self.metadata(job)
            record = json.loads(path.read_text()) if path.exists() else {
                "job": job, "scope": scope, "turn": turn, "created": time.time(), "artifacts": {}}
            record["last_used"] = time.time()
            atomic_json(path, record)
            self.active.add(job)
        try:
            yield directory, record
        finally:
            with self.lock:
                record["last_used"] = time.time()
                atomic_json(path, record)
                self.active.discard(job)

    @staticmethod
    def safe_file(directory, relative, existing=False):
        if not isinstance(relative, str) or not relative or len(relative) > 512 or "\x00" in relative:
            raise ValueError("Invalid workspace-relative file path")
        path = Path(relative)
        if path.is_absolute() or ".." in path.parts or any(part.startswith(".") for part in path.parts):
            raise ValueError("Files must be inside the current task; hidden environment files cannot be exported")
        candidate = directory / path
        # No links in any component, including the final component.
        for parent in [candidate, *candidate.parents]:
            if parent == directory:
                break
            if parent.is_symlink():
                raise ValueError("Symlinks cannot be uploaded or exported")
        if not candidate.resolve().is_relative_to(directory.resolve()):
            raise ValueError("File escaped the workspace")
        if existing and not candidate.is_file():
            raise ValueError("File not found in the current task")
        return candidate

    def environment(self, name):
        if name in (None, "", "default"):
            return "/usr/local/bin/python"
        if not re.fullmatch(r"[A-Za-z0-9_-]{1,64}", name):
            raise ValueError("Invalid permanent environment name")
        python = self.permanent / "envs" / name / "bin/python"
        if not python.exists() and not python.is_symlink():
            raise ValueError("Unknown permanent environment; an administrator must create it first")
        return "/permanent/envs/" + name + "/bin/python"

    def run(self, name, args, scope, turn):
        # One dedicated execution slot keeps the total compute budget at 2 CPUs / 1.5 GiB.
        with self.execution:
            if name == "sandbox_status":
                return self.status()
            if name == "reset_task":
                job = self.identity(scope, turn)
                with self.lock:
                    self._remove(job)
                return {"reset": True, "permanent_preserved": True}
            with self.job(scope, turn, 64 * 1024 * 1024 if name == "install_packages" else 0) as (directory, record):
                if name in ("run_python", "install_packages"):
                    timeout = int(args.get("timeout_seconds", 120 if name == "run_python" else 240))
                    timeout = max(1, min(timeout, 300))
                    request = {"action": "run" if name == "run_python" else "install",
                               "work": "/workspace/" + directory.name, "timeout": timeout,
                               "python": self.environment(args.get("environment")), "permanent_packages": "/permanent/packages"}
                    if name == "run_python":
                        code = args.get("code")
                        if not isinstance(code, str) or not 0 < len(code) <= 200000:
                            raise ValueError("code must contain 1 to 200000 characters")
                        request["code"] = code
                    else:
                        packages = args.get("packages")
                        if not isinstance(packages, list) or not 0 < len(packages) <= 30 or any(
                            not isinstance(p, str) or len(p) > 200 or not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_.\[\],<>=!~+; -]*", p) for p in packages):
                            raise ValueError("Use package requirement names, not pip options, URLs or local paths")
                        request["packages"] = packages
                    output = self.docker("exec", "-i", "--user", self.config["worker_user"], self.config["container"],
                                         "python", "/sandbox_runner.py", data=json.dumps(request).encode(), timeout=timeout + 15)
                    result = json.loads(output)
                    result["files"] = self.list_files(directory)
                    result["permanent_environments"] = ["default", *sorted(p.name for p in (self.permanent / "envs").iterdir() if p.is_dir())]
                    self.cleanup(exclude=directory.name)
                    return result
                if name == "list_files":
                    return {"files": self.list_files(directory)}
                if name == "export_file":
                    path = self.safe_file(directory, args.get("path"), existing=True)
                    size = path.stat().st_size
                    if size > self.config.get("max_file_bytes", 83886080):
                        raise ValueError("File exceeds transfer limit (80 MiB)")
                    artifact = uuid.uuid4().hex
                    record["artifacts"][artifact] = {"path": str(path.relative_to(directory)), "name": path.name,
                                                      "mime": mimetypes.guess_type(path.name)[0] or "application/octet-stream", "bytes": size}
                    return {"artifact": artifact, **record["artifacts"][artifact]}
                raise ValueError("Unknown tool")

    def list_files(self, directory):
        result = []
        for root, dirs, names in os.walk(directory, followlinks=False):
            dirs[:] = [d for d in dirs if not d.startswith(".") and not (Path(root) / d).is_symlink()]
            for name in names:
                if name.startswith("."):
                    continue
                path = Path(root) / name
                if path.is_file() and not path.is_symlink():
                    result.append({"path": str(path.relative_to(directory)), "bytes": path.stat().st_size})
                if len(result) >= 100:
                    return result
        return result

    def status(self):
        usage = shutil.disk_usage(self.root)
        return {"container": self.config["container"], "cpu_limit": 2, "memory_bytes": 1610612736,
                "storage_total_bytes": usage.total, "storage_free_bytes": usage.free,
                 "storage_budget_bytes": self.config.get("storage_bytes", 21474836480),
                 "storage_available_bytes": self.available_space(),
                "ttl_seconds": self.config.get("ttl_seconds", 86400), "temporary_tasks": len(list(self.records())),
                "permanent_read_only_in_sandbox": True,
                "environments": ["default", *sorted(p.name for p in (self.permanent / "envs").iterdir() if p.is_dir())]}

    def maintenance(self):
        while not self.stop.wait(30):
            try:
                with self.execution:
                    self.cleanup()
            except Exception as error:
                print("cleanup: " + str(error), file=__import__("sys").stderr, flush=True)


def tool(name, description, properties=None, required=None):
    return {"name": name, "description": description, "inputSchema": {"type": "object", "additionalProperties": False,
            "properties": properties or {}, "required": required or []}}


TOOLS = [
    tool("run_python", "Execute Python in the task workspace. Temporary packages and files persist for this task only. Permanent envs/packages are read-only. Files under /permanent/files are available as inputs. Use export_file to return outputs to AIChat.",
         {"code": {"type": "string"}, "environment": {"type": "string", "description": "default or an administrator-created permanent environment"}, "timeout_seconds": {"type": "integer"}}, ["code"]),
    tool("install_packages", "pip install into this task's temporary package directory; permanent environments are never modified. Prefer wheels for large native packages.",
         {"packages": {"type": "array", "items": {"type": "string"}}, "environment": {"type": "string"}, "timeout_seconds": {"type": "integer"}}, ["packages"]),
    tool("list_files", "List this task's non-hidden files."),
    tool("export_file", "Return a task file, image, audio or video to AIChat as a file_id. This does not send it to the user; call send_file afterward.", {"path": {"type": "string"}}, ["path"]),
    tool("sandbox_status", "Show resource usage, retention and permanent environments."),
    tool("reset_task", "Delete only this task's temporary files and installed packages. Permanent environments are preserved."),
]


class Handler(BaseHTTPRequestHandler):
    server_version = "ShiroPythonSandbox/1"

    @property
    def sandbox(self):
        return self.server.sandbox

    def log_message(self, format, *args):
        pass

    def authorized(self):
        return hmac.compare_digest(self.headers.get("Authorization", ""), "Bearer " + self.sandbox.config["token"])

    def send_json(self, status, value):
        body = json.dumps(value, ensure_ascii=False).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def scope(self):
        scope, turn = self.headers.get("X-AiChat-Scope", ""), self.headers.get("X-AiChat-Turn", "")
        self.sandbox.identity(scope, turn)
        return scope, turn

    def do_GET(self):
        if not self.authorized():
            return self.send_json(401, {"error": "Unauthorized"})
        try:
            parsed = urlsplit(self.path)
            if parsed.path == "/health":
                return self.send_json(200, self.sandbox.status())
            match = re.fullmatch(r"/files/([a-f0-9]{32})", parsed.path)
            if not match:
                return self.send_json(404, {"error": "Not found"})
            scope, turn = self.scope()
            with self.sandbox.execution, self.sandbox.job(scope, turn) as (directory, record):
                entry = record["artifacts"].get(match[1])
                if entry is None:
                    return self.send_json(404, {"error": "Unknown artifact in this task"})
                path = self.sandbox.safe_file(directory, entry["path"], existing=True)
                # Open without following a link swapped in between validation and open.
                descriptor = os.open(path, os.O_RDONLY | os.O_NOFOLLOW)
                with os.fdopen(descriptor, "rb") as stream:
                    length = os.fstat(stream.fileno()).st_size
                    if length > self.sandbox.config.get("max_file_bytes", 83886080):
                        raise ValueError("File exceeds transfer limit")
                    self.send_response(200)
                    self.send_header("Content-Type", entry["mime"])
                    self.send_header("Content-Length", str(length))
                    self.end_headers()
                    shutil.copyfileobj(stream, self.wfile, 65536)
        except (ValueError, OSError) as error:
            self.send_json(400, {"error": str(error)})

    def do_POST(self):
        if not self.authorized():
            return self.send_json(401, {"error": "Unauthorized"})
        rpc_id = None
        try:
            parsed = urlsplit(self.path)
            length = int(self.headers.get("Content-Length", "-1"))
            if parsed.path == "/files":
                maximum = self.sandbox.config.get("max_file_bytes", 83886080)
                if not 0 <= length <= maximum:
                    raise ValueError("Upload exceeds transfer limit")
                scope, turn = self.scope()
                name = parse_qs(parsed.query).get("name", ["input.bin"])[0]
                if Path(name).name != name or name in ("", ".", "..") or len(name) > 120:
                    raise ValueError("Upload requires a simple filename")
                with self.sandbox.execution, self.sandbox.job(scope, turn, required=length) as (directory, _):
                    path = self.sandbox.safe_file(directory, name)
                    with path.open("xb") as stream:
                        remaining = length
                        try:
                            while remaining:
                                chunk = self.rfile.read(min(65536, remaining))
                                if not chunk:
                                    raise ValueError("Incomplete upload")
                                stream.write(chunk)
                                remaining -= len(chunk)
                        except Exception:
                            path.unlink(missing_ok=True)
                            raise
                    return self.send_json(200, {"path": name, "bytes": length})
            if parsed.path != "/mcp" or not 0 <= length <= 1048576:
                raise ValueError("Invalid MCP request")
            request = json.loads(self.rfile.read(length))
            rpc_id = request.get("id")
            method = request.get("method", "")
            params = request.get("params") or {}
            if method == "initialize":
                result = {"protocolVersion": "2025-06-18", "capabilities": {"tools": {}},
                          "serverInfo": {"name": "shiro-python-sandbox", "version": "1.0.0"}}
            elif method.startswith("notifications/"):
                self.send_response(202)
                self.send_header("Content-Length", "0")
                self.end_headers()
                return
            elif method == "ping":
                result = {}
            elif method == "tools/list":
                result = {"tools": TOOLS}
            elif method == "tools/call":
                meta = params.get("_meta", {}).get("aichat", {})
                value = self.sandbox.run(params["name"], params.get("arguments") or {}, meta.get("scope"), meta.get("turn"))
                if "artifact" in value:
                    result = {"content": [{"type": "resource_link", "uri": "aichat-file://" + value["artifact"],
                              "name": value["name"], "mimeType": value["mime"], "size": value["bytes"]}]}
                else:
                    result = {"content": [{"type": "text", "text": json.dumps(value, ensure_ascii=False)}]}
            else:
                return self.send_json(200, {"jsonrpc": "2.0", "id": rpc_id, "error": {"code": -32601, "message": "Method not found"}})
            self.send_json(200, {"jsonrpc": "2.0", "id": rpc_id, "result": result})
        except Exception as error:
            if urlsplit(self.path).path == "/mcp":
                self.send_json(200, {"jsonrpc": "2.0", "id": rpc_id, "result": {
                    "content": [{"type": "text", "text": str(error)}], "isError": True}})
            else:
                self.send_json(400, {"error": str(error)})


def serve(config):
    sandbox = Sandbox(config)
    sandbox.cleanup()
    threading.Thread(target=sandbox.maintenance, daemon=True).start()
    server = ThreadingHTTPServer(("127.0.0.1", config.get("port", 17863)), Handler)
    server.sandbox = sandbox
    server.serve_forever()


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--config", required=True)
    args = parser.parse_args()
    config = json.loads(Path(args.config).read_text())
    if not os.path.ismount(config["storage"]):
        subprocess.run(["/usr/bin/hdiutil", "attach", config["disk_image"], "-mountpoint", config["storage"],
                        "-nobrowse", "-owners", "on"], check=True, timeout=30)
    subprocess.run([config["docker"], "start", config["container"]], check=True, timeout=30, stdout=subprocess.DEVNULL)
    serve(config)
