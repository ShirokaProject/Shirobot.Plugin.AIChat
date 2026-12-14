"""Back up and reload only AIChat; credentials stay on the host. Pass the release DLL SHA-256."""
import copy
import datetime
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import sys
import tomllib
import urllib.request

root = Path(__file__).resolve().parent
plugin = Path("/opt/shirobot/plugins/AiChatPlugin")
dll = plugin / "ShiroBot.AiChatPlugin.dll"
disabled = dll.with_name(dll.name + ".disable")
config_path = plugin / "config.toml"
incoming = root / dll.name
expected_hash = sys.argv[1]
assert hashlib.sha256(incoming.read_bytes()).hexdigest() == expected_hash, "Incoming DLL checksum mismatch"
sandbox = json.loads((root / "config.json").read_text())
host = tomllib.loads(Path("/opt/shirobot/config.toml").read_text(encoding="utf-8-sig"))["api"]
base = host["listen_urls"][0].replace("0.0.0.0", "127.0.0.1").replace("*", "127.0.0.1")


def api(path, post=False):
    request = urllib.request.Request(base + "/api/v1/" + path, data=b"{}" if post else None,
                                    headers={"Authorization": "Bearer " + host["token"], "Content-Type": "application/json"})
    with urllib.request.urlopen(request, timeout=90) as response:
        return json.load(response)


def atomic_write(path, data, mode=0o600):
    temporary = path.with_name(path.name + ".sandbox-deploy-tmp")
    with temporary.open("xb") as stream:
        temporary.chmod(mode)
        stream.write(data)
        stream.flush()
        os.fsync(stream.fileno())
    temporary.replace(path)


def toml(value):
    if isinstance(value, bool):
        return "true" if value else "false"
    if isinstance(value, dict):
        return "{ " + ", ".join(json.dumps(k) + " = " + toml(v) for k, v in value.items()) + " }"
    if isinstance(value, list):
        return "[" + ", ".join(toml(item) for item in value) + "]"
    return json.dumps(value, ensure_ascii=False)


original_bytes = config_path.read_bytes()
original = tomllib.loads(original_bytes.decode("utf-8-sig"))
updated = copy.deepcopy(original)
mcp = updated["tool_use"]["mcp"]
assert updated["tool_use"]["enabled"] and mcp["enabled"], "Enable MCP before deploying"
mcp["timeout_seconds"] = max(mcp.get("timeout_seconds", 60), 330)
python_server = {"name": "python", "enabled": True, "url": "http://127.0.0.1:" + str(sandbox["port"]) + "/mcp",
                       "headers": ["Authorization: Bearer " + sandbox["token"]],
                       "file_transfer_url": "http://127.0.0.1:" + str(sandbox["port"]) + "/files",
                       "admin_only": False, "exclusive": "off"}
existing = [server for server in mcp["servers"] if server["name"] == "python"]
if existing:
    assert len(existing) == 1 and all(existing[0].get(key) == value for key, value in python_server.items()), "Existing Python MCP differs; inspect before replacing"
else:
    mcp["servers"].append(python_server)
text = original_bytes.decode("utf-8-sig")
section = re.search(r"(?ms)^\[tool_use\.mcp\]\s*\n(.*?)(?=^\[|\Z)", text)
assert section, "MCP table missing"
new_text = text[:section.start(1)] + "\n".join(key + " = " + toml(value) for key, value in mcp.items()) + "\n\n" + text[section.end(1):]
assert tomllib.loads(new_text) == updated, "Unrelated config fields changed"
stamp = datetime.datetime.now().strftime("%Y%m%d-%H%M%S")
backup = Path("/opt/shirobot") / ("backup-" + stamp + "-aichat-python-sandbox")
backup.mkdir(mode=0o700)
shutil.copy2(dll, backup / dll.name)
shutil.copy2(config_path, backup / config_path.name)
record = {"backup": str(backup), "sha256": expected_hash, "previous_sha256": hashlib.sha256(dll.read_bytes()).hexdigest(),
          "server": "python", "admin_only": False, "timeout_seconds": mcp["timeout_seconds"]}
(root / "plugin-deployment.json").write_text(json.dumps(record, indent=2))
assert config_path.read_bytes() == original_bytes, "Config changed concurrently"
api("plugins/AiChatPlugin/disable", post=True)
try:
    assert disabled.exists() and not dll.exists(), "Host did not disable the expected DLL"
    assert config_path.read_bytes() == original_bytes, "Config changed concurrently"
    atomic_write(config_path, new_text.encode())
    atomic_write(disabled, incoming.read_bytes(), (backup / dll.name).stat().st_mode & 0o777)
    api("plugins/AiChatPlugin/enable", post=True)
    assert hashlib.sha256(dll.read_bytes()).hexdigest() == expected_hash, "Installed DLL checksum mismatch"
    state = api("plugins/AiChatPlugin/config")
    installed = state["config"]["tool_use"]["mcp"]
    assert any(not server.get("admin_only", False) and server.get("file_transfer_url") for server in installed["servers"] if server["name"] == "python")
    assert "file_transfer_url" in json.dumps(state["schema"]), "New plugin schema was not loaded"
except Exception:
    target = disabled if disabled.exists() else dll
    atomic_write(target, (backup / dll.name).read_bytes())
    atomic_write(config_path, original_bytes)
    api("plugins/AiChatPlugin/enable", post=True)
    raise
print(json.dumps({**record, "enabled": True, "schema_verified": True}, ensure_ascii=False))
