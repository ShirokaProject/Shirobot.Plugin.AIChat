"""Administrator-only permanent environment management. Never exposed as an MCP tool."""
import argparse
import json
import os
from pathlib import Path
import re
import subprocess

parser = argparse.ArgumentParser()
parser.add_argument("--config", default=str(Path(__file__).with_name("config.json")))
parser.add_argument("action", choices=["create-env", "install", "list"])
parser.add_argument("environment", nargs="?")
parser.add_argument("packages", nargs="*")
args = parser.parse_args()
config = json.loads(Path(args.config).read_text())
if not os.path.ismount(config["storage"]):
    raise SystemExit("The dedicated storage image must be mounted before maintaining permanent environments")
root = Path(config["storage"]) / "permanent"
if args.action == "list":
    print(json.dumps({"environments": [p.name for p in (root / "envs").iterdir() if p.is_dir()],
                      "permanent_files": str(root / "files")}, ensure_ascii=False))
    raise SystemExit()
if not re.fullmatch(r"[A-Za-z0-9_-]{1,64}", args.environment or ""):
    parser.error("An environment name is required")
environment = "/permanent/envs/" + args.environment
command = ["python", "-m", "venv", environment] if args.action == "create-env" else [
    environment + "/bin/python", "-m", "pip", "install", "--no-cache-dir", "--", *args.packages]
subprocess.run([config["docker"], "run", "--rm", "--cpus", "2", "--memory", "1536m", "--memory-swap", "1536m",
                "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--user", config["worker_user"],
                "--mount", "type=bind,source=" + str(root) + ",target=/permanent", config["image"], *command], check=True)
print("Permanent environment updated; automatic cleanup never deletes this directory.")
