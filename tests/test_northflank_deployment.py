import fnmatch
import json
import os
import pathlib
import tempfile
import unittest

from scripts.json_state_backup import main as run_json_state_cli
from util.json_state import (
    JSON_STATE_INVENTORY,
    ensure_json_templates,
    export_json_state_bundle,
    restore_json_state_bundle,
)


def _matches_dockerignore(rel_posix_path: str, patterns: list[str]) -> bool:
    """
    Evaluates ordered `.dockerignore` rules (including `!` negations and directory prefixes)
    against a relative POSIX path to verify inclusion/exclusion rules offline.
    """
    excluded = False
    parts = rel_posix_path.split("/")
    for raw in patterns:
        rule = raw.strip()
        if not rule or rule.startswith("#"):
            continue
        negate = rule.startswith("!")
        pat = rule[1:].strip() if negate else rule
        is_dir_rule = pat.endswith("/")
        pat_clean = pat.rstrip("/")

        matched = False
        if pat_clean.startswith("**/"):
            sub = pat_clean[3:]
            matched = any(fnmatch.fnmatch(p, sub) for p in parts) or fnmatch.fnmatch(rel_posix_path, sub)
        elif "/" in pat_clean:
            if is_dir_rule:
                matched = rel_posix_path == pat_clean or rel_posix_path.startswith(pat_clean + "/")
            else:
                matched = fnmatch.fnmatch(rel_posix_path, pat_clean)
        else:
            if is_dir_rule:
                matched = parts[0] == pat_clean
            else:
                matched = fnmatch.fnmatch(rel_posix_path, pat_clean) or (
                    len(parts) == 1 and fnmatch.fnmatch(parts[0], pat_clean)
                )

        if matched:
            excluded = not negate
    return excluded


class NorthflankDeploymentAndJsonStateTests(unittest.TestCase):
    def setUp(self):
        self.repo_root = pathlib.Path(__file__).resolve().parent.parent

    def test_bot_dockerfile_and_web_dockerfile_conventions(self):
        bot_dockerfile = (self.repo_root / "Dockerfile").read_text(encoding="utf-8")
        self.assertIn("FROM python:3.11-slim", bot_dockerfile)
        self.assertIn("pip install --no-cache-dir -r requirements.txt", bot_dockerfile)
        self.assertIn("ensure_json_templates()", bot_dockerfile)
        self.assertIn("COPY i18n/ ./i18n/", bot_dockerfile)
        self.assertIn("USER appuser", bot_dockerfile)
        self.assertIn("HEALTHCHECK", bot_dockerfile)
        self.assertIn('CMD ["python", "main.py"]', bot_dockerfile)

        web_dockerfile = (self.repo_root / "web" / "Dockerfile").read_text(encoding="utf-8")
        self.assertIn("ASPNETCORE_HTTP_PORTS=8080", web_dockerfile)
        self.assertIn("EXPOSE 8080", web_dockerfile)
        self.assertIn("USER app", web_dockerfile)

    def test_dockerignore_excludes_secrets_venv_and_user_state_while_keeping_templates(self):
        rules = (self.repo_root / ".dockerignore").read_text(encoding="utf-8").splitlines()

        # Must exclude .env, venv, C# web build context, and mutable local user JSON state
        self.assertTrue(_matches_dockerignore(".env", rules))
        self.assertTrue(_matches_dockerignore(".env.local", rules))
        self.assertTrue(_matches_dockerignore("venv/pyvenv.cfg", rules))
        self.assertTrue(_matches_dockerignore(".venv/bin/python", rules))
        self.assertTrue(_matches_dockerignore("web/SuDoBot.Web/Program.cs", rules))
        self.assertTrue(_matches_dockerignore("json/bank.json", rules))
        self.assertTrue(_matches_dockerignore("json/member_welcome.json", rules))
        self.assertTrue(_matches_dockerignore("json/msg_manage_setting.json", rules))
        self.assertTrue(_matches_dockerignore("json/reminder.json", rules))
        self.assertTrue(_matches_dockerignore("json/role_msg.json", rules))
        self.assertTrue(_matches_dockerignore("json/setting.json", rules))

        # Must retain Bot source, static image asset map, and startup JSON templates
        self.assertFalse(_matches_dockerignore("main.py", rules))
        self.assertFalse(_matches_dockerignore("keep_alive.py", rules))
        self.assertFalse(_matches_dockerignore("requirements.txt", rules))
        self.assertFalse(_matches_dockerignore("json/item.json", rules))
        self.assertFalse(_matches_dockerignore("json/templates/bank.json", rules))
        self.assertFalse(_matches_dockerignore("json/templates/reminder.json", rules))
        self.assertFalse(_matches_dockerignore("img/gura_a.jpg", rules))
        self.assertFalse(_matches_dockerignore("i18n/locales/zh-TW.json", rules))
        self.assertFalse(_matches_dockerignore("i18n/locales/en-US.json", rules))
        self.assertFalse(_matches_dockerignore("i18n/command_catalog.json", rules))

    def test_template_bootstrap_and_redeploy_backup_restore_retention(self):
        templates_dir = str(self.repo_root / "json" / "templates")

        with tempfile.TemporaryDirectory() as tmp_root:
            container1_json = os.path.join(tmp_root, "container1_json")
            backup_file = os.path.join(tmp_root, "backup", "json_state_bundle.json")

            # 1. Initialize clean startup templates in empty container1_json
            created = ensure_json_templates(json_dir=container1_json, templates_dir=templates_dir)
            self.assertEqual(len(created), len(JSON_STATE_INVENTORY))
            self.assertEqual(run_json_state_cli(["verify", "--dir", container1_json]), 0)

            # 2. Simulate runtime user data written to bank, reminder, role_msg, msg_manage_setting, and setting
            sample_state = {
                "bank.json": {"100001": {"wallet": 350, "bank": 1200, "bag": [{"item": "Cat", "amount": 1}]}},
                "reminder.json": [["測試提醒事項", 1999999999, 100001, 200002]],
                "role_msg.json": {"300003": {"400004": {"✅": 500005}}},
                "msg_manage_setting.json": {"300003": {"log_channel": "600006", "ignore_channels": ["600007"]}},
                "setting.json": {"debug": {"debug_guild": "300003", "debug_channel": "600008"}},
                "member_welcome.json": {"300003": {"member_join_channel": "600009", "member_remove_channel": ""}},
            }
            for fname, payload in sample_state.items():
                with open(os.path.join(container1_json, fname), "w", encoding="utf-8") as f:
                    json.dump(payload, f, ensure_ascii=False)

            # Calling ensure_json_templates again must NEVER overwrite existing runtime data
            second_created = ensure_json_templates(json_dir=container1_json, templates_dir=templates_dir)
            self.assertEqual(second_created, [])
            with open(os.path.join(container1_json, "bank.json"), "r", encoding="utf-8") as f:
                self.assertEqual(json.load(f), sample_state["bank.json"])

            # 3. Export pre-redeploy backup via CLI
            self.assertEqual(
                run_json_state_cli(["backup", "--dir", container1_json, "--output", backup_file]),
                0,
            )
            self.assertTrue(os.path.exists(backup_file))

            # 4. Simulate ephemeral container redeploy (brand-new container2_json with only clean templates)
            container2_json = os.path.join(tmp_root, "container2_json")
            ensure_json_templates(json_dir=container2_json, templates_dir=templates_dir)

            # Dry-run restore must validate checksums without modifying container2_json
            self.assertEqual(
                run_json_state_cli(
                    ["restore", "--input", backup_file, "--dir", container2_json, "--templates", templates_dir, "--dry-run"]
                ),
                0,
            )
            with open(os.path.join(container2_json, "bank.json"), "r", encoding="utf-8") as f:
                self.assertEqual(json.load(f), {})

            # Actual restore brings back all mutable user state while keeping static item.json intact
            self.assertEqual(
                run_json_state_cli(
                    ["restore", "--input", backup_file, "--dir", container2_json, "--templates", templates_dir]
                ),
                0,
            )
            self.assertEqual(run_json_state_cli(["verify", "--dir", container2_json]), 0)

            for fname, expected in sample_state.items():
                with open(os.path.join(container2_json, fname), "r", encoding="utf-8") as f:
                    self.assertEqual(json.load(f), expected)

            with open(os.path.join(container2_json, "item.json"), "r", encoding="utf-8") as f:
                self.assertEqual(json.load(f), {"A": "./img/gura_a.jpg"})

            # Tampered checksum must be rejected before writing
            bundle = export_json_state_bundle(container2_json)
            bundle["files"]["bank.json"]["data"]["100001"]["wallet"] = 999999
            with self.assertRaises(ValueError):
                restore_json_state_bundle(bundle, json_dir=container2_json, templates_dir=templates_dir)


if __name__ == "__main__":
    unittest.main()
