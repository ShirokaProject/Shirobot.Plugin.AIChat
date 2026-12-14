"""Run after uploading this directory; creates one bounded container and a user LaunchAgent."""
import json
import os
from pathlib import Path
import plistlib
import secrets
import subprocess

root = Path(__file__).resolve().parent
storage = root / "storage"
assert os.path.ismount(storage), "Attach the dedicated 20 GiB storage image before installation"
docker = "/usr/local/bin/docker"
container = "shirobot-python-sandbox"
image = "shirobot-python-sandbox:1"
for path in (storage / "temporary", storage / "permanent/envs", storage / "permanent/files", storage / "permanent/packages", root / "state"):
    path.mkdir(parents=True, exist_ok=True)
config_path = root / "config.json"
if config_path.exists():
    config = json.loads(config_path.read_text())
else:
    config = {"storage": str(storage), "disk_image": str(root / "storage.sparsebundle"), "state": str(root / "state"),
              "docker": docker, "container": container, "image": image, "worker_user": str(os.getuid()) + ":" + str(os.getgid()),
              "token": secrets.token_urlsafe(48), "port": 17863, "ttl_seconds": 86400,
              "storage_bytes": 20 * 1024 ** 3, "reserve_bytes": 256 * 1024 ** 2, "max_file_bytes": 80 * 1024 ** 2}
    config_path.write_text(json.dumps(config, indent=2))
    config_path.chmod(0o600)
subprocess.run([docker, "build", "--build-arg", "PYTHON_IMAGE=public.ecr.aws/docker/library/python:3.12-slim", "-t", image, str(root)], check=True, timeout=120)
existing = subprocess.run([docker, "inspect", container], capture_output=True)
if existing.returncode == 0:
    raise SystemExit("Container already exists; inspect it before replacing it")
subprocess.run([docker, "run", "-d", "--name", container, "--cpus", "2", "--memory", "1536m", "--memory-swap", "1536m",
                "--pids-limit", "128", "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--read-only", "--init",
                "--user", config["worker_user"], "--tmpfs", "/tmp:rw,nosuid,nodev,size=64m", "--log-opt", "max-size=5m", "--log-opt", "max-file=2",
                "--mount", "type=bind,source=" + str(storage / "temporary") + ",target=/workspace",
                "--mount", "type=bind,source=" + str(storage / "permanent") + ",target=/permanent,readonly", image], check=True)
agent = Path.home() / "Library/LaunchAgents/uk.greepar.shiro-python-sandbox.plist"
agent.parent.mkdir(parents=True, exist_ok=True)
if agent.exists():
    raise SystemExit("LaunchAgent already exists; inspect before changing")
agent.write_bytes(plistlib.dumps({"Label": "uk.greepar.shiro-python-sandbox", "ProgramArguments": [os.sys.executable, str(root / "server.py"), "--config", str(config_path)],
                                "WorkingDirectory": str(root), "RunAtLoad": True, "KeepAlive": True, "ThrottleInterval": 15,
                                "StandardOutPath": str(root / "service.log"), "StandardErrorPath": str(root / "service-error.log")}))
subprocess.run(["/bin/launchctl", "bootstrap", "gui/" + str(os.getuid()), str(agent)], check=True)
print(json.dumps({"container": container, "cpu": 2, "memory_bytes": 1610612736, "storage_bytes": config["storage_bytes"],
                  "permanent": str(storage / "permanent"), "config": str(config_path), "launch_agent": str(agent)}, ensure_ascii=False))
