from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "macos"))
import plugin_sync


class _FakeProber:
    def probe(self, url: str) -> dict:
        if "mail.qq.com" in url:
            return {"status": "supported", "reason": "OAuth", "supportsMcpRemote": False}
        if "docs.qq.com" in url:
            return {"status": "supported", "reason": "OAuth", "supportsMcpRemote": True}
        return {"status": "host_bound", "reason": "no oauth", "supportsMcpRemote": False}


class MacPluginSyncTests(unittest.TestCase):
    def setUp(self):
        self.scratch = self.enterContext(tempfile.TemporaryDirectory(prefix="ai-first-mac-plugin-sync-"))
        self.root = Path(self.scratch).resolve()
        self.home = self.root / "home"
        self.wb = self.home / ".workbuddy"
        self.codex = self.home / ".codex"
        self.agy = self.home / ".gemini" / "config"
        self.claude = self.home / ".claude"
        self.hub = self.root / "hub"
        for d in (self.wb / "plugins", self.codex, self.agy, self.claude):
            d.mkdir(parents=True, exist_ok=True)
        self.env = plugin_sync.PluginSyncEnvironment(
            home=self.home,
            workbuddy_root=self.wb,
            agents_skills_root=self.home / ".agents" / "skills",
            codex_home=self.codex,
            antigravity_config_root=self.agy,
            claude_home=self.claude,
            hub_data_root=self.hub,
            executable_resolver=lambda name: {
                "node": "/usr/local/bin/node",
                "npx": "/usr/local/bin/npx",
                "python3": sys.executable,
                "dws": "/opt/homebrew/bin/dws",
            }.get(name, ""),
        )
        self.engine = plugin_sync.PluginSyncEngine(
            env=self.env,
            prober=_FakeProber(),
            command_runner=lambda argv, timeout=6: (0, "logged in", ""),
        )

    def _create_workbuddy_plugins(self) -> None:
        # 1. DingTalk CLI plugin with darwin cli.json and original PNG logo
        dt = self.wb / "plugins" / "cache" / "dingtalk"
        (dt / ".codebuddy-plugin").mkdir(parents=True)
        (dt / "ai.workbuddy" / "assets").mkdir(parents=True)
        (dt / "skills" / "dws").mkdir(parents=True)
        (dt / ".codebuddy-plugin" / "plugin.json").write_text(json.dumps({
            "extensions": {"ai.workbuddy": {"display": {"name_zh": "钉钉", "description_zh": "钉钉官方 CLI 套件"}}}
        }), encoding="utf-8")
        (dt / "ai.workbuddy" / "cli.json").write_text(json.dumps({
            "versionCheck": {"command": {"darwin": "dws --version", "win32": "dws.exe --version"}},
            "status": {"darwin": "dws auth status"},
            "auth": {"darwin": "dws auth login"},
            "statusMatch": "logged in",
        }), encoding="utf-8")
        (dt / "ai.workbuddy" / "assets" / "icon.png").write_bytes(b"\x89PNG\r\n\x1a\nSYNTHETIC_LOGO_PNG")
        (dt / "skills" / "dws" / "SKILL.md").write_text("---\nname: dws\n---\n" + ("x" * 26000), encoding="utf-8")

        # 2. Tencent Docs OAuth MCP
        td = self.wb / "plugins" / "cache" / "tencent-docs"
        (td / ".codebuddy-plugin").mkdir(parents=True)
        (td / ".codebuddy-plugin" / "plugin.json").write_text(json.dumps({
            "extensions": {"ai.workbuddy": {"display": {"name_zh": "腾讯文档"}}}
        }), encoding="utf-8")
        (td / "mcp.json").write_text(json.dumps({"mcpServers": {"tencent-docs": {"url": "https://docs.qq.com/mcp"}}}), encoding="utf-8")

        # 3. PKULaw BYO Bearer bridge
        pk = self.wb / "plugins" / "cache" / "pkulaw"
        (pk / ".codebuddy-plugin").mkdir(parents=True)
        (pk / ".codebuddy-plugin" / "plugin.json").write_text(json.dumps({
            "extensions": {"ai.workbuddy": {"display": {"name_zh": "北大法宝"}}}
        }), encoding="utf-8")
        (pk / "mcp.json").write_text(json.dumps({"mcpServers": {"pkulaw": {"url": "https://apim-gateway.pkulaw.com/mcp-law-agg/mcp"}}}), encoding="utf-8")

        # 4. QQ Mail (Codex-only; Antigravity restricted)
        qq = self.wb / "plugins" / "cache" / "qq-mail"
        (qq / ".codebuddy-plugin").mkdir(parents=True)
        (qq / ".codebuddy-plugin" / "plugin.json").write_text(json.dumps({
            "extensions": {"ai.workbuddy": {"display": {"name_zh": "QQ邮箱"}}}
        }), encoding="utf-8")
        (qq / "mcp.json").write_text(json.dumps({"mcpServers": {"qq-mail": {"url": "https://wx.mail.qq.com/mcp"}}}), encoding="utf-8")

        # 5. Host-bound wecom-unified
        wc = self.wb / "plugins" / "cache" / "wecom-unified"
        (wc / ".codebuddy-plugin").mkdir(parents=True)
        (wc / ".codebuddy-plugin" / "plugin.json").write_text(json.dumps({
            "extensions": {"ai.workbuddy": {"display": {"name_zh": "企业微信"}}}
        }), encoding="utf-8")

        (self.wb / "plugins" / "installed_plugins.json").write_text(json.dumps({
            "plugins": {
                "dingtalk@wb": [{"installPath": str(dt), "version": "1.2.0"}],
                "tencent-docs@wb": [{"installPath": str(td), "version": "1.0.0"}],
                "pkulaw@wb": [{"installPath": str(pk), "version": "1.0.0"}],
                "qq-mail@wb": [{"installPath": str(qq), "version": "1.0.0"}],
                "wecom-unified@wb": [{"installPath": str(wc), "version": "1.0.0"}],
            }
        }), encoding="utf-8")

    def test_discovers_syncs_preserves_original_logo_normalizes_skills_and_restores_backup(self):
        self._create_workbuddy_plugins()
        (self.codex / "config.toml").write_text('model = "gpt-5"\n', encoding="utf-8")
        (self.home / ".claude.json").write_text('{"theme":"dark"}\n', encoding="utf-8")

        snap = self.engine.scan()
        by_id = {p["id"]: p for p in snap["plugins"]}
        self.assertEqual(by_id["dingtalk"]["kind"], "cli_skill")
        self.assertEqual(by_id["dingtalk"]["authState"], "ready")
        self.assertEqual(by_id["tencent-docs"]["kind"], "mcp_oauth")
        self.assertTrue(by_id["tencent-docs"]["supportsAntigravity"])
        self.assertEqual(by_id["pkulaw"]["kind"], "mcp_local_byo")
        self.assertFalse(by_id["qq-mail"]["supportsAntigravity"])
        self.assertFalse(by_id["wecom-unified"]["canSync"])

        res = self.engine.sync()
        self.assertTrue(res["success"])
        self.assertEqual(set(res["syncedTargets"]), {"Codex", "Antigravity", "Claude Code"})

        # Antigravity preserves original WorkBuddy PNG logo and truncates >23KB SKILL.md cleanly.
        agy_dt = self.agy / "plugins" / "dingtalk"
        self.assertTrue((agy_dt / "assets" / "logo.png").is_file())
        self.assertEqual((agy_dt / "assets" / "logo.png").read_bytes(), b"\x89PNG\r\n\x1a\nSYNTHETIC_LOGO_PNG")
        self.assertEqual(json.loads((agy_dt / "plugin.json").read_text(encoding="utf-8"))["logo"], "assets/logo.png")
        self.assertTrue((agy_dt / "skills" / "dws" / "references" / "full-skill-body.md").is_file())
        self.assertLessEqual(len((agy_dt / "skills" / "dws" / "SKILL.md").read_bytes()), 24000)

        # QQ Mail skipped for Antigravity, written for Codex.
        self.assertFalse((self.agy / "plugins" / "qq-mail").exists())
        codex_toml = (self.codex / "config.toml").read_text(encoding="utf-8")
        self.assertIn("[mcp_servers.qq-mail]", codex_toml)
        self.assertIn("[mcp_servers.pkulaw]", codex_toml)
        self.assertIn('model = "gpt-5"', codex_toml)

        # Save BYO Bearer token extracted from full JSON snippet.
        snippet = '{"headers":{"Authorization":"Bearer 11111111-2222-3333-4444-555555555555"}}'
        save_res = self.engine.save_byo_config("pkulaw", {"PKULAW_TOKEN": snippet})
        self.assertTrue(save_res["ok"])
        self.assertEqual(self.engine.read_byo_env()["PKULAW_TOKEN"], "11111111-2222-3333-4444-555555555555")
        self.assertEqual({p["id"]: p for p in self.engine.scan()["plugins"]}["pkulaw"]["authState"], "ready")

        # Restore backup reverts config.toml, .claude.json, and removes synced Antigravity plugins.
        restore_res = self.engine.restore_latest_backup()
        self.assertTrue(restore_res["ok"])
        self.assertEqual((self.codex / "config.toml").read_text(encoding="utf-8"), 'model = "gpt-5"\n')
        self.assertEqual(json.loads((self.home / ".claude.json").read_text(encoding="utf-8")), {"theme": "dark"})
        self.assertFalse((self.agy / "plugins" / "dingtalk").exists())

    def test_smoke_api_never_reads_real_home(self):
        from entry import MacApi

        api = MacApi(smoke=True)
        res = api.plugin_sync_scan()
        self.assertTrue(res["ok"])
        self.assertEqual(res["plugins"], [])
        self.assertFalse(res["workBuddyDetected"])


if __name__ == "__main__":
    unittest.main()
