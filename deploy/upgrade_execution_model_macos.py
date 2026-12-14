"""Deploy the verified AIChat assembly to the existing homemac installation."""
import datetime
import hashlib
import json
from pathlib import Path
import platform
import shutil
import sys
import time
import tomllib

sys.path.insert(0, '/opt/shirobot/.deploy/playground-recovery-20261207')
import deploy_macos as deploy

root = Path(__file__).resolve().parent
deploy.root = root
plugin = 'AiChatPlugin'
name = 'ShiroBot.AiChatPlugin.dll'
destination = deploy.bot / 'plugins' / plugin
config_path = destination / 'config.toml'
expected = sys.argv[1]


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def manifest(directory):
    return {str(path.relative_to(directory)): digest(path)
            for path in directory.rglob('*') if path.is_file() and not path.is_symlink()}


def durable_data():
    data = destination / 'data'
    paths = [path for directory in ('conversations', 'memory', 'skills')
             for path in (data / directory).rglob('*') if path.is_file() and not path.is_symlink()]
    paths += [data / name for name in ('user_settings.json', 'timers.json', 'timer-deliveries.json') if (data / name).is_file()]
    return {str(path.relative_to(data)): digest(path) for path in paths}


def preserve_existing(before, after, path=''):
    if isinstance(before, dict):
        assert isinstance(after, dict), 'Configuration shape changed: ' + path
        for key, value in before.items():
            key_path = path + '.' + key if path else key
            assert key in after, 'Existing setting removed: ' + key_path
            preserve_existing(value, after[key], key_path)
        for key in after.keys() - before.keys():
            key_path = path + '.' + key if path else key
            assert key_path in new_defaults and after[key] == new_defaults[key_path], 'Unexpected new setting: ' + key_path
            added_settings.append(key_path)
    elif isinstance(before, list):
        assert isinstance(after, list) and len(before) == len(after), 'Configured list changed: ' + path
        for index, (left, right) in enumerate(zip(before, after)):
            preserve_existing(left, right, path + f'[{index}]')
    else:
        assert before == after, 'Existing setting changed: ' + path


def installed_plugins():
    return {item['id']: item for item in deploy.api('plugins/list')}


assert platform.system() == 'Darwin' and platform.node() == 'macsrv', 'Unexpected target host'
assert digest(root / name) == expected, 'Incoming assembly hash mismatch'
for log, groups in (('execution-model.log', 6), ('cache-stability.log', 5), ('upstream-completion.log', 13), ('plugin-tools.log', 7)):
    assert (root / log).read_text().count('PASS:') == groups, 'Missing completed verification evidence: ' + log
plugins = installed_plugins()
assert plugins[plugin]['enable'] and plugins['ShiroBot.Plugin.Playground']['enable']
assert digest(destination / name) != expected, 'Candidate is already installed; inspect deployment evidence instead of reloading again'

original_bytes = config_path.read_bytes()
original = tomllib.loads(original_bytes.decode('utf-8-sig'))
assert not original['tool_use'].get('execution_model'), 'An execution model is already configured; preserve and inspect it before replacing'
new_defaults = {
    'tool_use.execution_model': '',
    'resources.max_audio_bytes': 10 * 1024 * 1024,
    'resources.max_audio_seconds': 180,
    'resources.audio_ffmpeg_path': 'ffmpeg',
    'resources.max_video_bytes': 16 * 1024 * 1024,
}
added_settings = []
playground = deploy.bot / 'plugins/ShiroBot.Plugin.Playground'
playground_hashes = {name: digest(playground / name) for name in ('ShiroBot.Plugin.Playground.dll', 'config.toml')}
playground_config = tomllib.loads((playground / 'config.toml').read_text(encoding='utf-8-sig'))
permanent = Path(playground_config['storage_path']) / 'permanent'
original_baseline = json.loads((deploy.bot / '.deploy/playground-services-final-20261207/permanent-before.json').read_text())
assert manifest(permanent) == original_baseline, 'Permanent baseline differs before deployment'
temporary = Path(playground_config['storage_path']) / 'temporary'
frpc_paths = [temporary / workspace / 'frpc' for workspace in ('ada1ffb69908dd110c9ce3efbdb5c9f2', '7be418c7d38e3648952a37245e8ec152')]
frpc_before = {str(path): digest(path) for path in frpc_paths if path.is_file()}
backup = deploy.bot / ('backup-' + datetime.datetime.now().strftime('%Y%m%d-%H%M%S') + '-aichat-execution-model')
backup.mkdir(mode=0o700)
for filename in (name, 'config.toml', '.shirobot-package-files'):
    if (destination / filename).is_file():
        shutil.copy2(destination / filename, backup / filename)
previous_hash = digest(destination / name)
before_started = time.monotonic()

try:
    assert config_path.read_bytes() == original_bytes, 'Concurrent configuration change'
    deploy.post('plugins/' + plugin + '/disable')
    assert not installed_plugins()[plugin]['enable'], 'Plugin did not stop'
    assert config_path.read_bytes() == original_bytes, 'Concurrent configuration change'
    # The plugin has flushed active state; back up durable data without copying the 1.2 GB disposable media cache.
    data_before = durable_data()
    for relative in data_before:
        target = backup / 'data' / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(destination / 'data' / relative, target)
    (backup / 'durable-data-manifest.json').write_text(json.dumps(data_before, indent=2))
    deploy.install(name, expected)
    plugins = installed_plugins()
    assert plugins[plugin]['enable'] and not plugins[plugin].get('errorMessage'), 'Installed plugin did not load'
    assert digest(destination / name) == expected, 'Installed assembly hash mismatch'
    active = deploy.api('plugins/' + plugin + '/config')
    current = tomllib.loads(config_path.read_text(encoding='utf-8-sig'))
    assert active['config'] == current, 'API and persisted settings differ'
    preserve_existing(original, current)
    tool_fields = next(field['fields'] for field in active['schema'] if field['key'] == 'tool_use')
    field = next(field for field in tool_fields if field['key'] == 'execution_model')
    assert field['type'] == 'string' and field['default_value'] == '' and field['label'] == '工具执行模型'
    assert current['tool_use'].get('execution_model', '') == '', 'Executor was unexpectedly configured'
    assert current['tool_use']['max_rounds'] == original['tool_use']['max_rounds'] == 0
    entries = current['tool_use']['plugin_tools']['entries']
    assert entries == original['tool_use']['plugin_tools']['entries'] and len(entries) == 5
    services = sorted(entry['service'] for entry in entries)
    assert services == sorted('playground.' + action for action in ('exec', 'run', 'install', 'status', 'reset'))
    assert all(entry['enabled'] and not entry['admin_only'] for entry in entries)
    rendered = json.dumps(deploy.post('plugins/' + plugin + '/pages/plugin-tools/render'), ensure_ascii=False)
    assert all(service in rendered for service in services) and '的提供方未加载或接口已移除' not in rendered
    assert durable_data() == data_before, 'Durable conversation/memory/skills/settings/timer files changed during deployment'
    assert manifest(permanent) == original_baseline, 'Permanent files changed during deployment'
    assert all(digest(playground / filename) == value for filename, value in playground_hashes.items()), 'Playground assembly/config changed'
    assert all(Path(path).is_file() and digest(Path(path)) == value for path, value in frpc_before.items()), 'Retained frpc changed'
except Exception as error:
    failure = {'error_type': type(error).__name__, 'reason': str(error) if isinstance(error, AssertionError) else 'Deployment API or filesystem operation failed', 'backup': str(backup)}
    (root / 'deployment-failure.json').write_text(json.dumps(failure, indent=2))
    # Use the host's replacement flow to restore the previous DLL and its exact configuration.
    if installed_plugins().get(plugin, {}).get('enable'):
        deploy.post('plugins/' + plugin + '/disable')
    deploy.write(config_path, original_bytes)
    deploy.root = backup
    deploy.install(name, previous_hash)
    assert installed_plugins()[plugin]['enable'] and digest(destination / name) == previous_hash
    failure['previous_plugin_restored'] = True
    (root / 'deployment-failure.json').write_text(json.dumps(failure, indent=2))
    raise

evidence = {
    'host': platform.node(), 'ssh_profile': 'home', 'plugin': plugin,
    'version': plugins[plugin]['version'], 'enabled': True, 'sha256': expected,
    'previous_sha256': previous_hash, 'backup': str(backup),
    'seconds': round(time.monotonic() - before_started, 3),
    'execution_model': '', 'execution_model_schema_verified': True, 'unconfigured_original_path': True,
    'existing_settings_preserved': True, 'added_default_settings': sorted(added_settings),
    'default_model_and_provider_settings_preserved': True, 'history_and_cache_settings_preserved': True,
    'registered_services': services, 'max_rounds': 0,
    'durable_data_files_unchanged': len(data_before),
    'conversation_files_unchanged': sum(path.startswith('conversations/') for path in data_before),
    'memory_files_unchanged': sum(path.startswith('memory/') for path in data_before),
    'skill_files_unchanged': sum(path.startswith('skills/') for path in data_before),
    'original_permanent_files_unchanged': len(original_baseline),
    'playground_dll_and_config_unchanged': True, 'retained_frpc_files_unchanged': len(frpc_before),
    'completed_local_checks': 31, 'repeated_acceptance': False,
    'external_model_test_requests': 0, 'chat_test_messages_sent': 0,
}
(root / 'deployment.json').write_text(json.dumps(evidence, indent=2))
print(json.dumps(evidence, ensure_ascii=False))
