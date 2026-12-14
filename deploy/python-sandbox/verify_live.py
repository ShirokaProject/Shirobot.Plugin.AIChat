"""Read credentials locally and print only test results, never tokens or user data."""
import json
from pathlib import Path
import struct
import subprocess
import urllib.error
import urllib.request

root = Path(__file__).resolve().parent
config = json.loads((root / "config.json").read_text())
scope, turn = "a" * 64, "b" * 32
base = "http://127.0.0.1:" + str(config["port"])
headers = {"Authorization": "Bearer " + config["token"], "X-AiChat-Scope": scope, "X-AiChat-Turn": turn}


def tool(name, arguments=None, allow_failure=False):
    request = {"jsonrpc": "2.0", "id": name, "method": "tools/call", "params": {
        "name": name, "arguments": arguments or {}, "_meta": {"aichat": {"scope": scope, "turn": turn}}}}
    with urllib.request.urlopen(urllib.request.Request(base + "/mcp", data=json.dumps(request).encode(),
                               headers={**headers, "Content-Type": "application/json"}), timeout=290) as response:
        result = json.load(response)["result"]
        if result.get("isError"):
            raise RuntimeError(result)
        if result["content"][0]["type"] == "text":
            result = json.loads(result["content"][0]["text"])
            if not allow_failure and (result.get("exit_code", 0) != 0 or result.get("error")):
                raise RuntimeError(result)
        return result


inspect = json.loads(subprocess.check_output([config["docker"], "inspect", config["container"]]))[0]
host = inspect["HostConfig"]
assert host["NanoCpus"] == 2000000000 and host["Memory"] == 1610612736 and host["MemorySwap"] == 1610612736
assert host["ReadonlyRootfs"] and host["Privileged"] is False
assert next(m for m in inspect["Mounts"] if m["Destination"] == "/permanent")["RW"] is False
assert all(m["Destination"] != "/var/run/docker.sock" for m in inspect["Mounts"])
print("PASS: dedicated container has 2 CPUs, 1.5 GiB memory, no swap, read-only permanent tree/root, no Docker socket", flush=True)
status = tool("sandbox_status")
assert 19 * 1024 ** 3 < status["storage_total_bytes"] <= 20 * 1024 ** 3
print("PASS: 20 GiB filesystem quota, TTL=" + str(status["ttl_seconds"]), flush=True)
tool("reset_task")
output = tool("run_python", {"code": "from pathlib import Path\nPath('result.txt').write_text('sandbox-file-roundtrip')\nprint(6*7)"})
assert output["stdout"].strip() == "42"
print("PASS: actual Python execution and generated file", flush=True)
installed = tool("install_packages", {"packages": ["humanize==4.15.0"], "timeout_seconds": 120})
output = tool("run_python", {"code": "import humanize\nprint(humanize.intcomma(1234567))"})
assert output["stdout"].strip() == "1,234,567"
print("PASS: pip installation and reuse across tool calls", flush=True)
data = b"x,y\n1,2\n"
request = urllib.request.Request(base + "/files?name=input.csv", data=data, headers={**headers, "Content-Type": "text/csv"})
with urllib.request.urlopen(request, timeout=10) as response:
    assert json.load(response)["bytes"] == len(data)
output = tool("run_python", {"code": "from pathlib import Path\nassert Path('input.csv').read_bytes()==b'x,y\\n1,2\\n'\nprint('uploaded')"})
assert output["stdout"].strip() == "uploaded"
artifact = tool("export_file", {"path": "result.txt"})["content"][0]
artifact_id = artifact["uri"].removeprefix("aichat-file://")
with urllib.request.urlopen(urllib.request.Request(base + "/files/" + artifact_id, headers=headers), timeout=10) as response:
    assert response.read() == b"sandbox-file-roundtrip"
try:
    urllib.request.urlopen(urllib.request.Request(base + "/files/" + artifact_id, headers={**headers, "X-AiChat-Scope": "c" * 64}), timeout=10)
    raise AssertionError("Cross-scope download succeeded")
except urllib.error.HTTPError as error:
    assert error.code == 404
print("PASS: authenticated binary upload/download, original bytes, cross-scope artifact rejection", flush=True)
output = tool("run_python", {"code": "from pathlib import Path\ntry:\n Path('/permanent/not-allowed').write_text('x')\nexcept OSError as e:\n print('read-only',e.errno)\nelse:\n raise Exception('permanent writable')"})
assert "read-only" in output["stdout"]
print("PASS: scripts cannot change permanent files", flush=True)
output = tool("run_python", {"code": "import subprocess,sys,time\nfrom pathlib import Path\np=subprocess.Popen([sys.executable,'-c','import time; time.sleep(120)'])\nPath('child.pid').write_text(str(p.pid))\ntime.sleep(120)", "timeout_seconds": 1}, allow_failure=True)
assert output["timed_out"] and output["exit_code"] != 0
output = tool("run_python", {"code": "import os\nfrom pathlib import Path\npid=int(Path('child.pid').read_text())\np=Path('/proc')/str(pid)/'stat'\nassert not p.exists() or p.read_text().split()[2]=='Z'\nprint('child terminated')"})
assert output["stdout"].strip() == "child terminated"
print("PASS: timeout terminates the script and its subprocess", flush=True)
output = tool("run_python", {"environment": "main", "code": "import humanize,sys\nfrom pathlib import Path\nassert sys.prefix=='/permanent/envs/main'\nassert Path('/permanent/files/retention-check.txt').read_text()=='permanent-content'\nprint(humanize.intcomma(1234567))"})
assert output["stdout"].strip() == "1,234,567"
tool("reset_task")
output = tool("run_python", {"environment": "main", "code": "import humanize\nfrom pathlib import Path\nassert not Path('.packages/humanize').exists()\nassert not Path('input.csv').exists()\nassert Path('/permanent/files/retention-check.txt').read_text()=='permanent-content'\nprint(humanize.intcomma(1234567))"})
assert output["stdout"].strip() == "1,234,567"
print("PASS: task reset deletes temporary files and pip packages", flush=True)
from server import Sandbox, atomic_json
sandbox = Sandbox(config)
job = sandbox.identity(scope, turn)
record = json.loads(sandbox.metadata(job).read_text())
record["created"] -= config["ttl_seconds"] + 1
atomic_json(sandbox.metadata(job), record)
assert job in sandbox.cleanup() and not (sandbox.jobs / job).exists()
assert (sandbox.permanent / 'envs/main/bin/python').is_symlink()
assert (sandbox.permanent / 'files/retention-check.txt').read_text() == 'permanent-content'
print("PASS: expiry cleanup preserves the administrator-created permanent environment and files", flush=True)
