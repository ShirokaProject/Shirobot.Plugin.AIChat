import importlib.util
import json
from pathlib import Path
import tempfile
import time
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("sandbox_server", Path(__file__).with_name("server.py"))
server = importlib.util.module_from_spec(spec)
spec.loader.exec_module(server)


class SandboxLifecycleTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        root = Path(self.temporary.name)
        self.sandbox = server.Sandbox({"storage": str(root / "disk"), "state": str(root / "state"),
                                      "ttl_seconds": 10, "reserve_bytes": 100, "container": "test"})

    def tearDown(self):
        self.temporary.cleanup()

    def create(self, scope, turn, age=0):
        with self.sandbox.job(scope * 32, turn * 32) as (directory, record):
            (directory / "output.txt").write_text("temporary")
            (directory / ".packages").mkdir()
            (directory / ".packages/dependency.py").write_text("x=1")
            record["created"] -= age
        return directory

    def test_expiration_preserves_permanent_environments_and_files(self):
        permanent = self.sandbox.permanent / "envs/science"
        permanent.mkdir()
        (permanent / "installed.txt").write_text("keep")
        (self.sandbox.permanent / "files/input.csv").write_text("keep input")
        recent = self.create("c", "d")
        old = self.create("a", "b", age=20)
        removed = self.sandbox.cleanup()
        self.assertIn(old.name, removed)
        self.assertFalse(old.exists())
        self.assertTrue(recent.exists())
        self.assertEqual((permanent / "installed.txt").read_text(), "keep")
        self.assertEqual((self.sandbox.permanent / "files/input.csv").read_text(), "keep input")

    def test_storage_pressure_evicts_oldest_completed_task_and_keeps_active(self):
        old = self.create("a", "b")
        newer = self.create("c", "d")
        record = json.loads(self.sandbox.metadata(old.name).read_text())
        record["last_used"] = 1
        server.atomic_json(self.sandbox.metadata(old.name), record)
        with self.sandbox.job("e" * 32, "f" * 32) as (active, _):
            def usage(_):
                return type("Usage", (), {"free": 500 if old.exists() else 10000})()
            with patch.object(server.shutil, "disk_usage", side_effect=usage):
                removed = self.sandbox.cleanup(required=1000)
            self.assertEqual(removed, [old.name])
            self.assertTrue(active.exists())
            self.assertTrue(newer.exists())

    def test_permanent_full_does_not_delete_permanent_content(self):
        path = self.sandbox.permanent / "packages/keep.py"
        path.write_text("permanent")
        with patch.object(server.shutil, "disk_usage", return_value=type("Usage", (), {"free": 0})()):
            with self.assertRaisesRegex(ValueError, "permanent environments are preserved"):
                self.sandbox.cleanup(required=1)
        self.assertEqual(path.read_text(), "permanent")

    def test_configured_storage_budget_evicts_before_physical_disk_is_full(self):
        old = self.create("a", "b")
        self.sandbox.config["storage_bytes"] = 1000
        def usage(_):
            return type("Usage", (), {"free": 10000, "used": 950 if old.exists() else 100})()
        with patch.object(server.shutil, "disk_usage", side_effect=usage):
            self.assertEqual(self.sandbox.cleanup(required=200), [old.name])
        self.assertFalse(old.exists())

    def test_full_storage_rejects_new_execution_without_deleting_permanent_files(self):
        permanent = self.sandbox.permanent / "files/keep"
        permanent.write_text("keep")
        with patch.object(server.shutil, "disk_usage", return_value=type("Usage", (), {"free": 0})()):
            with self.assertRaisesRegex(ValueError, "permanent environments are preserved"):
                with self.sandbox.job("a" * 32, "b" * 32):
                    self.fail("Execution should not start on a full filesystem")
        self.assertEqual(permanent.read_text(), "keep")

    def test_reset_only_removes_current_task(self):
        current = self.create("a", "b")
        other = self.create("c", "d")
        permanent = self.sandbox.permanent / "files/keep"
        permanent.write_text("keep")
        result = self.sandbox.run("reset_task", {}, "a" * 32, "b" * 32)
        self.assertTrue(result["permanent_preserved"])
        self.assertFalse(current.exists())
        self.assertTrue(other.exists())
        self.assertTrue(permanent.exists())

    def test_export_rejects_traversal_symlinks_and_hidden_environment(self):
        with self.sandbox.job("a" * 32, "b" * 32) as (directory, _):
            (directory / "escape").symlink_to(self.sandbox.permanent, target_is_directory=True)
            for path in ("../permanent/files/keep", "/etc/passwd", ".packages/package.py", "escape/files/keep"):
                with self.subTest(path=path), self.assertRaises(ValueError):
                    self.sandbox.safe_file(directory, path)
        with self.assertRaises(ValueError):
            self.sandbox.identity("model supplied scope", "b" * 32)


if __name__ == "__main__":
    unittest.main()
