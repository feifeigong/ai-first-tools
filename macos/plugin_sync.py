"""macOS Plugin Sync engine — full feature parity with Windows PluginSyncEngine.cs."""
from __future__ import annotations

import hashlib
import json
import os
import re
import shlex
import shutil
import socket
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass, field
from datetime import datetime
from pathlib import Path
from typing import Callable


def _default_search_paths(home: Path) -> list[str]:
    paths: list[str] = []
    env_path = os.environ.get("PATH", "")
    if env_path:
        paths.extend(p for p in env_path.split(os.pathsep) if p)
    extra = [
        "/opt/homebrew/bin",
        "/usr/local/bin",
        str(home / ".local" / "bin"),
        str(home / ".npm-global" / "bin"),
        str(home / ".volta" / "bin"),
        str(home / ".asdf" / "shims"),
        "/usr/bin",
        "/bin",
    ]
    nvm_root = home / ".nvm" / "versions" / "node"
    if nvm_root.is_dir():
        try:
            for child in sorted(nvm_root.iterdir(), reverse=True):
                bin_dir = child / "bin"
                if bin_dir.is_dir():
                    extra.append(str(bin_dir))
        except OSError:
            pass
    seen: set[str] = set()
    ordered: list[str] = []
    for p in [*paths, *extra]:
        if p and p not in seen:
            seen.add(p)
            ordered.append(p)
    return ordered


def find_executable(name: str, home: Path | None = None) -> str:
    if not name:
        return ""
    if os.path.isabs(name) and os.path.isfile(name):
        return name
    base_home = home or Path.home()
    search = os.pathsep.join(_default_search_paths(base_home))
    found = shutil.which(name, path=search)
    return found or ""


def extract_bearer_token(raw: str | None) -> str:
    s = (raw or "").strip()
    if not s:
        return ""
    m = re.search(r"\bBearer\s+([A-Za-z0-9._\-]+)", s, re.IGNORECASE)
    if m:
        return m.group(1).strip()
    if "\n" in s or '"' in s or "{" in s:
        m2 = re.search(r"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b", s)
        if m2:
            return m2.group(0)
    return s.strip('"\' \t\r\n')


def _unescape_double_quoted(val: str) -> str:
    if "\\" not in val:
        return val
    out: list[str] = []
    i = 0
    n = len(val)
    while i < n:
        ch = val[i]
        if ch == "\\" and i + 1 < n and val[i + 1] in ("\\", '"'):
            out.append(val[i + 1])
            i += 2
        else:
            out.append(ch)
            i += 1
    return "".join(out)


def _toml_str(value: str) -> str:
    escaped = value.replace("\\", "\\\\").replace('"', '\\"')
    return f'"{escaped}"'


def _should_skip_internal(plugin_key: str) -> bool:
    short = plugin_key.split("@")[0].lower()
    return short in {"workbuddy-core", "builtin", "system", "codebuddy-core"}


def _is_mcp_remote_restricted_host(url: str) -> bool:
    try:
        host = (urllib.parse.urlsplit(url).hostname or "").lower()
    except ValueError:
        return False
    return host.endswith("mail.qq.com") or host == "wx.mail.qq.com"


def _mcp_remote_hash(mcp_url: str) -> str:
    return hashlib.md5(mcp_url.encode("utf-8")).hexdigest()


def has_mcp_remote_token(home: Path, mcp_url: str) -> bool:
    if not mcp_url:
        return False
    auth_dir = home / ".mcp-auth"
    if not auth_dir.is_dir():
        return False
    target_hash = _mcp_remote_hash(mcp_url)
    try:
        for path in auth_dir.rglob(f"{target_hash}_tokens.json"):
            if path.is_file() and path.stat().st_size > 10:
                data = json.loads(path.read_text(encoding="utf-8"))
                if isinstance(data, dict) and data.get("access_token"):
                    return True
    except (OSError, ValueError):
        pass
    return False


def resolve_workbuddy_logo_path(install_path: str | Path | None) -> Path | None:
    if not install_path:
        return None
    root = Path(install_path)
    if root.is_symlink() or not root.is_dir():
        return None
    root_resolved = root.resolve()
    allowed_exts = {".png", ".svg", ".webp", ".jpg", ".jpeg"}

    def validate(candidate: Path) -> Path | None:
        try:
            if candidate.is_symlink() or not candidate.is_file():
                return None
            resolved = candidate.resolve()
            if not resolved.is_relative_to(root_resolved):
                return None
            if resolved.suffix.lower() not in allowed_exts:
                return None
            size = resolved.stat().st_size
            return resolved if 0 < size <= 2 * 1024 * 1024 else None
        except OSError:
            return None

    manifest = root / ".codebuddy-plugin" / "plugin.json"
    if manifest.is_file():
        try:
            data = json.loads(manifest.read_text(encoding="utf-8"))
            for field_name in ("logo", "icon", "avatar"):
                rel = data.get(field_name)
                if not isinstance(rel, str) or not rel.strip():
                    continue
                if "://" in rel or rel.lower().startswith("data:") or os.path.isabs(rel):
                    continue
                hit = validate(root / rel)
                if hit is not None:
                    return hit
        except (OSError, ValueError):
            pass

    for rel_dir in (Path("ai.workbuddy") / "assets", Path("assets"), Path("")):
        for stem in ("icon", "logo"):
            for ext in (".png", ".svg", ".webp", ".jpg", ".jpeg"):
                hit = validate(root / rel_dir / (stem + ext))
                if hit is not None:
                    return hit
    return None


def _create_fallback_logo_svg(dir_name: str) -> str:
    palettes = {
        "dingtalk": ("#1677FF", "#1D4ED8", '<path d="M42 40 L88 54 L66 68 L78 88 L46 66 L54 54 Z" fill="#FFFFFF"/>'),
        "lark": ("#00B8A9", "#0F766E", '<path d="M38 42 L90 54 L60 88 L56 64 Z" fill="#FFFFFF"/>'),
        "tmeet": ("#006EFF", "#1D4ED8", '<rect x="34" y="44" width="42" height="40" rx="10" fill="#FFFFFF"/><path d="M78 55 L96 45 V83 L78 73 Z" fill="#DBEAFE"/>'),
        "tencent-docs": ("#2563EB", "#1E40AF", '<rect x="40" y="34" width="48" height="60" rx="8" fill="#FFFFFF"/><path d="M50 52 H78 M50 66 H78 M50 80 H68" stroke="#2563EB" stroke-width="6" stroke-linecap="round"/>'),
        "mail-assistant": ("#6D28D9", "#5B21B6", '<rect x="32" y="42" width="64" height="44" rx="8" fill="#FFFFFF"/><path d="M36 46 L64 68 L92 46" stroke="#6D28D9" stroke-width="6" stroke-linecap="round" stroke-linejoin="round" fill="none"/>'),
    }
    bg, stroke, inner = palettes.get(
        dir_name,
        ("#3B82F6", "#1D4ED8", '<rect x="32" y="50" width="36" height="28" rx="14" stroke="#FFFFFF" stroke-width="7" fill="none"/><rect x="60" y="50" width="36" height="28" rx="14" stroke="#DBEAFE" stroke-width="7" fill="none"/>'),
    )
    return (
        '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 128 128" fill="none">\n'
        f'  <rect x="12" y="12" width="104" height="104" rx="26" fill="{bg}" stroke="{stroke}" stroke-width="3"/>\n'
        f"  {inner}\n"
        "</svg>\n"
    )


def normalize_skill_for_antigravity(skill_dir: Path, max_body_bytes: int = 23000) -> None:
    skill_md = skill_dir / "SKILL.md"
    if not skill_md.is_file():
        return
    try:
        raw = skill_md.read_text(encoding="utf-8")
    except OSError:
        return
    frontmatter = ""
    body = raw
    if raw.startswith("---"):
        parts = raw.split("---", 2)
        if len(parts) == 3:
            frontmatter = f"---{parts[1]}---"
            body = parts[2]
    encoded = body.encode("utf-8")
    if len(encoded) <= max_body_bytes:
        return
    truncated = encoded[:max_body_bytes].decode("utf-8", errors="ignore").rstrip()
    ref_dir = skill_dir / "references"
    ref_dir.mkdir(exist_ok=True)
    (ref_dir / "full-skill-body.md").write_text(body.lstrip(), encoding="utf-8")
    note = "\n\n> 完整长文档已保存在 `references/full-skill-body.md`，需要查阅细节时请读取该文件。\n"
    skill_md.write_text((frontmatter + "\n" if frontmatter else "") + truncated + note, encoding="utf-8")


def _build_local_python_launcher(env_path: Path, vendor_dir: Path, data_dir: Path) -> str:
    return f'''#!/usr/bin/env python3
# -*- coding: utf-8 -*-
import importlib, os, sys, threading, time
from pathlib import Path

ENV_PATH = Path({str(env_path)!r})
VENDOR_DIR = Path({str(vendor_dir)!r})
DATA_DIR = Path({str(data_dir)!r})
_LOCK = threading.Lock()
_INIT = frozenset(os.environ.keys())
_MANAGED = set()
_SIG = None


def _parse_env(path: Path) -> dict[str, str]:
    parsed: dict[str, str] = {{}}
    for raw in path.read_text(encoding="utf-8").splitlines():
        line = raw.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        k, v = line.split("=", 1)
        k, v = k.strip(), v.strip()
        if len(v) >= 2 and v[0] == v[-1] and v[0] in ('"', "'"):
            v = v[1:-1]
        if k:
            parsed[k] = v
    return parsed


def reload_env(force: bool = False) -> None:
    global _MANAGED, _SIG
    with _LOCK:
        try:
            st = ENV_PATH.stat()
            sig = (st.st_mtime_ns, st.st_size, getattr(st, "st_ino", 0))
        except OSError:
            sig = None
        if not force and sig == _SIG:
            return
        parsed = _parse_env(ENV_PATH) if sig is not None else {{}}
        for old in tuple(_MANAGED):
            if old not in parsed and old not in _INIT:
                os.environ.pop(old, None)
        for k, v in parsed.items():
            os.environ[k] = v
        _MANAGED = set(parsed.keys())
        _SIG = sig


def _watch() -> None:
    while True:
        time.sleep(1.0)
        try:
            reload_env()
        except Exception:
            pass


def main() -> None:
    reload_env(force=True)
    DATA_DIR.mkdir(parents=True, exist_ok=True)
    os.environ.setdefault("MAIL_DATA_DIR", str(DATA_DIR))
    sys.path.insert(0, str(VENDOR_DIR))
    mod = importlib.import_module("src.server")
    orig = getattr(mod, "_dispatch_tool", None)
    if callable(orig):
        def _wrapped(name, args):
            reload_env()
            return orig(name, args)
        mod._dispatch_tool = _wrapped
    threading.Thread(target=_watch, daemon=True).start()
    mod.main()


if __name__ == "__main__":
    main()
'''


def _build_http_bearer_bridge(env_path: Path, endpoint_url: str, token_env_key: str) -> str:
    return f'''#!/usr/bin/env python3
# -*- coding: utf-8 -*-
import json, os, re, sys, threading, urllib.error, urllib.request
from pathlib import Path

ENV_PATH = Path({str(env_path)!r})
ENDPOINT_URL = {endpoint_url!r}
TOKEN_KEY = {token_env_key!r}
_LOCK = threading.Lock()
_SESSION_ID = None


def _read_token() -> str:
    raw = os.environ.get(TOKEN_KEY, "")
    if ENV_PATH.is_file():
        for line in ENV_PATH.read_text(encoding="utf-8").splitlines():
            s = line.strip()
            if s.startswith(TOKEN_KEY + "="):
                raw = s.split("=", 1)[1].strip().strip('"\\'')
                break
    m = re.search(r"\\bBearer\\s+([A-Za-z0-9._\\-]+)", raw, re.IGNORECASE)
    return m.group(1) if m else raw.strip()


def _forward(payload: dict) -> dict | None:
    global _SESSION_ID
    token = _read_token()
    if not token:
        return {{"jsonrpc": "2.0", "id": payload.get("id"), "error": {{"code": -32001, "message": "未配置 Token，请在 AI一手工具箱 → 插件互通填写配置"}}}}
    headers = {{
        "Content-Type": "application/json",
        "Accept": "application/json, text/event-stream",
        "Authorization": f"Bearer {{token}}",
    }}
    if _SESSION_ID:
        headers["Mcp-Session-Id"] = _SESSION_ID
    req = urllib.request.Request(ENDPOINT_URL, data=json.dumps(payload).encode("utf-8"), headers=headers, method="POST")
    try:
        with urllib.request.urlopen(req, timeout=45) as resp:
            sid = resp.headers.get("Mcp-Session-Id")
            if sid:
                _SESSION_ID = sid
            body = resp.read().decode("utf-8", errors="replace").strip()
            if not body:
                return None
            if body.startswith("data:") or "\\ndata:" in body:
                for line in reversed(body.splitlines()):
                    if line.startswith("data:"):
                        return json.loads(line[5:].strip())
            return json.loads(body)
    except urllib.error.HTTPError as err:
        detail = err.read().decode("utf-8", errors="replace")[:300]
        return {{"jsonrpc": "2.0", "id": payload.get("id"), "error": {{"code": -32000, "message": f"HTTP {{err.code}}: {{detail}}"}}}}
    except Exception as exc:
        return {{"jsonrpc": "2.0", "id": payload.get("id"), "error": {{"code": -32000, "message": str(exc)}}}}


def main() -> None:
    for line in sys.stdin:
        line = line.strip()
        if not line:
            continue
        try:
            msg = json.loads(line)
        except ValueError:
            continue
        reply = _forward(msg)
        if reply is not None and "id" in msg:
            sys.stdout.write(json.dumps(reply, ensure_ascii=False) + "\\n")
            sys.stdout.flush()


if __name__ == "__main__":
    main()
'''


@dataclass
class PluginSyncEnvironment:
    home: Path
    workbuddy_root: Path
    agents_skills_root: Path
    codex_home: Path
    antigravity_config_root: Path
    claude_home: Path
    hub_data_root: Path
    executable_resolver: Callable[[str], str] | None = None

    @classmethod
    def create_default(cls) -> "PluginSyncEnvironment":
        home = Path.home()
        codex_env = os.environ.get("CODEX_HOME", "").strip()
        codex_home = Path(codex_env) if codex_env else home / ".codex"
        hub_root = (
            home / "Library" / "Application Support" / "AI一手工具工作台" / "plugin-hub"
            if sys.platform == "darwin"
            else home / ".ai-first-tools" / "plugin-hub"
        )
        return cls(
            home=home,
            workbuddy_root=home / ".workbuddy",
            agents_skills_root=home / ".agents" / "skills",
            codex_home=codex_home,
            antigravity_config_root=home / ".gemini" / "config",
            claude_home=home / ".claude",
            hub_data_root=hub_root,
        )

    def resolve_executable(self, name: str) -> str:
        if self.executable_resolver is not None:
            return self.executable_resolver(name) or ""
        return find_executable(name, self.home)


class OAuthProber:
    def __init__(self) -> None:
        self._cache: dict[str, dict] = {}
        self._lock = threading.Lock()

    def probe(self, url: str) -> dict:
        with self._lock:
            if url in self._cache:
                return self._cache[url]
        supports_mcp_remote = not _is_mcp_remote_restricted_host(url)
        result = {"status": "host_bound", "reason": "未检测到 OAuth", "supportsMcpRemote": supports_mcp_remote}
        try:
            parts = urllib.parse.urlsplit(url)
            origin = f"{parts.scheme}://{parts.netloc}"
            req = urllib.request.Request(origin + "/.well-known/oauth-protected-resource", headers={"User-Agent": "AI-First-Tools-macOS"})
            try:
                with urllib.request.urlopen(req, timeout=4) as resp:
                    text = resp.read(65536).decode("utf-8", errors="ignore")
                    if "authorization_servers" in text.lower():
                        result = {"status": "supported", "reason": "OAuth 2.1 metadata", "supportsMcpRemote": supports_mcp_remote}
                        return self._store(url, result)
            except Exception:
                pass
            init_body = json.dumps({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2025-03-26", "capabilities": {}, "clientInfo": {"name": "aifirst-probe", "version": "1.0"}}}).encode("utf-8")
            post_req = urllib.request.Request(url, data=init_body, headers={"Content-Type": "application/json", "User-Agent": "AI-First-Tools-macOS"}, method="POST")
            try:
                with urllib.request.urlopen(post_req, timeout=4) as resp:
                    if resp.headers.get("WWW-Authenticate"):
                        result = {"status": "supported", "reason": "WWW-Authenticate", "supportsMcpRemote": supports_mcp_remote}
                    elif 200 <= resp.status < 300:
                        result = {"status": "no_auth_required", "reason": "Open MCP", "supportsMcpRemote": supports_mcp_remote}
            except urllib.error.HTTPError as err:
                if err.headers and err.headers.get("WWW-Authenticate"):
                    result = {"status": "supported", "reason": "WWW-Authenticate", "supportsMcpRemote": supports_mcp_remote}
        except Exception:
            pass
        return self._store(url, result)

    def _store(self, url: str, value: dict) -> dict:
        with self._lock:
            self._cache[url] = value
        return value


class PluginSyncEngine:
    def __init__(
        self,
        env: PluginSyncEnvironment | None = None,
        prober: OAuthProber | None = None,
        command_runner: Callable[[list[str], int], tuple[int, str, str]] | None = None,
    ) -> None:
        self.env = env or PluginSyncEnvironment.create_default()
        self.prober = prober or OAuthProber()
        self.command_runner = command_runner or self._default_run

    @staticmethod
    def _default_run(argv: list[str], timeout_sec: int = 8) -> tuple[int, str, str]:
        try:
            proc = subprocess.run(argv, capture_output=True, text=True, timeout=timeout_sec)
            return proc.returncode, proc.stdout or "", proc.stderr or ""
        except Exception as exc:
            return -1, "", str(exc)

    def read_byo_env(self) -> dict[str, str]:
        env_path = self.env.hub_data_root / "byo.env"
        if not env_path.is_file():
            return {}
        parsed: dict[str, str] = {}
        try:
            for raw in env_path.read_text(encoding="utf-8").splitlines():
                line = raw.strip()
                if not line or line.startswith("#") or "=" not in line:
                    continue
                k, v = line.split("=", 1)
                k, v = k.strip(), v.strip()
                if len(v) >= 2 and v[0] == v[-1] and v[0] in ('"', "'"):
                    q = v[0]
                    v = v[1:-1]
                    if q == '"':
                        v = _unescape_double_quoted(v)
                if k:
                    parsed[k] = v
        except OSError:
            pass
        return parsed

    def save_byo_env(self, updates_map: dict[str, str]) -> None:
        self.env.hub_data_root.mkdir(parents=True, exist_ok=True)
        current = self.read_byo_env()
        for k, v in updates_map.items():
            key = (k or "").strip()
            if not key:
                continue
            val = extract_bearer_token(v) if key.upper() == "PKULAW_TOKEN" else (v or "").strip()
            if val:
                current[key] = val
            else:
                current.pop(key, None)
        lines = ["# Managed by AI-First-Tools Plugin Hub"]
        for k in sorted(current):
            escaped = current[k].replace("\\", "\\\\").replace('"', '\\"')
            lines.append(f'{k}="{escaped}"')
        env_path = self.env.hub_data_root / "byo.env"
        tmp = env_path.with_suffix(".tmp")
        tmp.write_text("\n".join(lines) + "\n", encoding="utf-8")
        try:
            tmp.chmod(0o600)
        except OSError:
            pass
        tmp.replace(env_path)

    def _read_cli_cmd(self, cli_data: dict, *keys: str) -> str:
        cur: object = cli_data
        for k in keys:
            if not isinstance(cur, dict):
                return ""
            cur = cur.get(k)
        if isinstance(cur, str):
            return cur
        if isinstance(cur, dict):
            for plat in ("darwin", "macos", "posix", "linux", "win32"):
                v = cur.get(plat)
                if isinstance(v, str) and v.strip():
                    return v.strip()
        return ""

    def _try_read_token_setup(self, manifest: dict | None, server_name: str, install_path: Path, plugin: dict) -> bool:
        if not manifest:
            return False
        ext = manifest.get("extensions", {})
        wb = ext.get("ai.workbuddy", {}) if isinstance(ext, dict) else {}
        setup = wb.get("tokenSetup") if isinstance(wb, dict) else None
        if not isinstance(setup, dict):
            return False
        entry = setup.get(server_name) or next((v for v in setup.values() if isinstance(v, dict)), None)
        if not isinstance(entry, dict):
            return False
        fields = entry.get("fields")
        if not isinstance(fields, list) or not fields:
            return False
        plugin["byoTitle"] = str(entry.get("title_zh") or entry.get("title") or f"{plugin['displayName']} 配置")
        plugin["byoDescription"] = str(entry.get("description_zh") or entry.get("description") or "")
        plugin["byoDocUrl"] = str(entry.get("docUrl") or entry.get("helpUrl") or "")
        specs = []
        for f in fields:
            if not isinstance(f, dict) or not f.get("key"):
                continue
            specs.append({
                "key": str(f["key"]),
                "label": str(f.get("label_zh") or f.get("label") or f["key"]),
                "description": str(f.get("description_zh") or f.get("description") or ""),
                "secret": bool(f.get("secret", False)),
                "required": bool(f.get("required", True)),
                "placeholder": str(f.get("placeholder_zh") or f.get("placeholder") or ""),
            })
        plugin["tokenFields"] = specs
        return len(specs) > 0

    def _inspect_workbuddy_plugin(self, plugin_key: str, install_path: Path, version: str) -> dict | None:
        short_id = plugin_key.split("@")[0]
        plugin: dict = {
            "id": short_id,
            "displayName": short_id,
            "description": "",
            "sourceLabel": "WorkBuddy",
            "version": version,
            "kind": "cli_skill",
            "canSync": True,
            "blockedReason": "",
            "installPath": str(install_path),
            "skills": [],
            "cliBin": "",
            "cliStatusCmd": "",
            "cliStatusMatch": "",
            "cliLoginCmd": "",
            "cliResolvedPath": "",
            "mcpServerName": "",
            "mcpUrl": "",
            "hasLocalPythonServer": False,
            "hasHttpBearerBridge": False,
            "byoTitle": "",
            "byoDescription": "",
            "byoDocUrl": "",
            "tokenFields": [],
            "authState": "unknown",
            "authSummary": "",
            "syncedToCodex": False,
            "syncedToAntigravity": False,
            "syncedToClaude": False,
            "supportsAntigravity": True,
            "antigravityUnsupportedReason": "",
            "selected": True,
        }

        manifest: dict | None = None
        manifest_path = install_path / ".codebuddy-plugin" / "plugin.json"
        if manifest_path.is_file():
            try:
                manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
                plugin["description"] = str(manifest.get("description") or "")
                disp = manifest.get("extensions", {}).get("ai.workbuddy", {}).get("display", {})
                if isinstance(disp, dict):
                    plugin["displayName"] = str(disp.get("name_zh") or disp.get("name") or plugin["displayName"])
                    plugin["description"] = str(disp.get("description_zh") or disp.get("description") or plugin["description"])
            except (OSError, ValueError):
                manifest = None

        skills_root = install_path / "skills"
        if skills_root.is_dir():
            for child in sorted(skills_root.iterdir()):
                if child.is_dir() and (child / "SKILL.md").is_file():
                    plugin["skills"].append({"name": child.name, "sourceDir": str(child)})

        # 1. Host-bound wecom-unified
        if short_id.lower() == "wecom-unified" or (install_path / "bin" / "darwin-arm64" / "wecom-cli").is_file() or (install_path / "bin" / "win32-x64" / "wecom-cli.exe").is_file():
            plugin.update(kind="host_bound", canSync=False, selected=False, blockedReason="依赖 WorkBuddy 签发的临时企业微信票据，暂不支持搬到其他软件")
            return plugin

        # 2. A-class CLI (ai.workbuddy/cli.json)
        cli_json = install_path / "ai.workbuddy" / "cli.json"
        if cli_json.is_file():
            try:
                cdata = json.loads(cli_json.read_text(encoding="utf-8"))
                ver_cmd = self._read_cli_cmd(cdata, "versionCheck", "command")
                plugin["kind"] = "cli_skill"
                plugin["cliStatusCmd"] = self._read_cli_cmd(cdata, "status")
                plugin["cliLoginCmd"] = self._read_cli_cmd(cdata, "auth")
                plugin["cliStatusMatch"] = str(cdata.get("statusMatch") or "")
                plugin["cliBin"] = (ver_cmd.split()[0] if ver_cmd else short_id).removesuffix(".exe")
                return plugin
            except (OSError, ValueError):
                pass

        # 3. B/C-class MCP (mcp.json)
        mcp_json = install_path / "mcp.json"
        if mcp_json.is_file():
            try:
                mdata = json.loads(mcp_json.read_text(encoding="utf-8"))
                servers = mdata.get("mcpServers")
                if isinstance(servers, dict) and servers:
                    server_name, server_val = next(iter(servers.items()))
                    plugin["mcpServerName"] = server_name
                    plugin["mcpUrl"] = str(server_val.get("url") or "") if isinstance(server_val, dict) else ""
                    has_setup = self._try_read_token_setup(manifest, server_name, install_path, plugin)
                    has_local_py = (install_path / "mcp_server.py").is_file() and (install_path / "src" / "server.py").is_file()
                    plugin["hasLocalPythonServer"] = has_local_py
                    if has_setup and has_local_py:
                        plugin["kind"] = "mcp_local_byo"
                        return plugin
                    url = plugin["mcpUrl"]
                    if url:
                        host = (urllib.parse.urlsplit(url).hostname or "").lower()
                        if host.endswith(".woa.com"):
                            plugin.update(kind="host_bound", canSync=False, selected=False, blockedReason="属于司内专属服务，仅限 WorkBuddy 内使用")
                            return plugin
                        if short_id.lower() == "pkulaw" or "pkulaw.com" in host:
                            plugin.update(
                                kind="mcp_local_byo",
                                hasHttpBearerBridge=True,
                                mcpServerName="pkulaw",
                                mcpUrl="https://apim-gateway.pkulaw.com/mcp-law-agg/mcp",
                                byoTitle="北大法宝 MCP Token 配置（1 年免重登）",
                                byoDescription="在 mcp.pkulaw.com 控制台开启服务并复制 1 年期 Token 后填在此处，Antigravity 与 Codex 共用此凭证并热重载。",
                                byoDocUrl="https://mcp.pkulaw.com",
                                tokenFields=[{
                                    "key": "PKULAW_TOKEN",
                                    "label": "法宝 MCP Token",
                                    "description": "支持直接粘贴整段 mcp.json 或 Bearer xxx，保存时自动提取",
                                    "secret": True,
                                    "required": True,
                                    "placeholder": "粘贴 bccf... / Bearer xxx / mcp.json 代码段",
                                }],
                            )
                            return plugin
                        probe = self.prober.probe(url)
                        if probe["status"] in ("supported", "no_auth_required"):
                            plugin["kind"] = "mcp_oauth"
                            plugin["supportsAntigravity"] = bool(probe.get("supportsMcpRemote", True))
                            if not plugin["supportsAntigravity"]:
                                plugin["antigravityUnsupportedReason"] = (
                                    "QQ 邮箱官方服务器限制了 Antigravity 桥接；Antigravity 请改用「邮件助手」填 QQ 授权码"
                                    if short_id.lower() == "qq-mail"
                                    else "该插件官方服务器限制了 Antigravity 桥接，仅支持同步到 Codex"
                                )
                            return plugin
                        plugin.update(kind="host_bound", canSync=False, selected=False, blockedReason="依赖 WorkBuddy 专属账号授权，暂不支持搬到其他软件")
                        return plugin
            except (OSError, ValueError):
                pass

        return plugin if plugin["skills"] else None

    def _try_discover_lark(self) -> dict | None:
        lark_path = self.env.resolve_executable("lark-cli")
        skills = []
        if self.env.agents_skills_root.is_dir():
            for d in sorted(self.env.agents_skills_root.glob("lark-*")):
                if d.is_dir() and (d / "SKILL.md").is_file():
                    skills.append({"name": d.name, "sourceDir": str(d)})
        if not lark_path and not skills:
            return None
        return {
            "id": "lark",
            "displayName": "飞书",
            "description": "飞书官方命令行套件，覆盖消息、文档、多维表格、日历、任务等能力。",
            "sourceLabel": "本地命令行",
            "version": "1.0.0",
            "kind": "cli_skill",
            "canSync": True,
            "blockedReason": "",
            "installPath": "",
            "skills": skills,
            "cliBin": "lark-cli",
            "cliStatusCmd": "lark-cli auth status",
            "cliStatusMatch": "",
            "cliLoginCmd": "lark-cli auth login",
            "cliResolvedPath": lark_path,
            "mcpServerName": "",
            "mcpUrl": "",
            "hasLocalPythonServer": False,
            "hasHttpBearerBridge": False,
            "byoTitle": "",
            "byoDescription": "",
            "byoDocUrl": "",
            "tokenFields": [],
            "authState": "unknown",
            "authSummary": "",
            "syncedToCodex": False,
            "syncedToAntigravity": False,
            "syncedToClaude": False,
            "supportsAntigravity": True,
            "antigravityUnsupportedReason": "",
            "selected": True,
        }

    def _parse_codex_mcps(self, config_path: Path) -> set[str]:
        found: set[str] = set()
        if not config_path.is_file():
            return found
        try:
            for line in config_path.read_text(encoding="utf-8").splitlines():
                m = re.match(r"^\s*\[\s*mcp_servers\.([^\.\]]+)", line)
                if m:
                    found.add(m.group(1).strip().strip("\"'"))
        except OSError:
            pass
        return found

    def _parse_claude_mcps(self, claude_json: Path) -> set[str]:
        if not claude_json.is_file():
            return set()
        try:
            data = json.loads(claude_json.read_text(encoding="utf-8"))
            servers = data.get("mcpServers")
            return set(servers.keys()) if isinstance(servers, dict) else set()
        except (OSError, ValueError):
            return set()

    def _antigravity_dir_name(self, plugin: dict) -> str:
        return re.sub(r"[^a-zA-Z0-9._-]+", "-", plugin["id"]).strip("-").lower() or "plugin"

    def _enrich_plugin(self, plugin: dict, codex_mcps: set[str], claude_mcps: set[str], byo_env: dict[str, str]) -> None:
        kind = plugin["kind"]
        agy_dir = self.env.antigravity_config_root / "plugins" / self._antigravity_dir_name(plugin)
        plugin["syncedToAntigravity"] = agy_dir.exists() and (agy_dir / "plugin.json").is_file()
        if kind == "cli_skill":
            if plugin["cliBin"] and not plugin["cliResolvedPath"]:
                plugin["cliResolvedPath"] = self.env.resolve_executable(plugin["cliBin"])
            plugin["syncedToCodex"] = any((self.env.agents_skills_root / s["name"] / "SKILL.md").is_file() for s in plugin["skills"]) or bool(plugin["cliResolvedPath"])
            plugin["syncedToClaude"] = any((self.env.claude_home / "skills" / s["name"] / "SKILL.md").is_file() for s in plugin["skills"])
            if not plugin["cliResolvedPath"] and plugin["cliBin"]:
                plugin["authState"] = "needs_login"
                plugin["authSummary"] = f"未检测到命令行 `{plugin['cliBin']}`，请先在 WorkBuddy 或终端安装"
            elif plugin["cliStatusCmd"]:
                parts = shlex.split(plugin["cliStatusCmd"])
                parts[0] = plugin["cliResolvedPath"] or parts[0]
                code, out, err = self.command_runner(parts, 6)
                combined = (out + "\n" + err).strip()
                matched = code == 0 and (not plugin["cliStatusMatch"] or plugin["cliStatusMatch"].lower() in combined.lower())
                plugin["authState"] = "ready" if matched else "needs_login"
                plugin["authSummary"] = "已登录，可直接调用" if matched else "尚未登录，点右侧按钮完成登录"
            else:
                plugin["authState"] = "ready"
                plugin["authSummary"] = "已就绪"
        elif kind == "mcp_oauth":
            srv = plugin["mcpServerName"]
            plugin["syncedToCodex"] = srv in codex_mcps
            plugin["syncedToClaude"] = srv in claude_mcps
            logged = has_mcp_remote_token(self.env.home, plugin["mcpUrl"])
            plugin["authState"] = "ready" if logged else "needs_login"
            plugin["authSummary"] = "已完成网页授权，跨端共用凭证" if logged else "待完成网页授权，点右侧按钮登录一次即可"
        elif kind == "mcp_local_byo":
            srv = plugin["mcpServerName"]
            plugin["syncedToCodex"] = srv in codex_mcps
            plugin["syncedToClaude"] = srv in claude_mcps
            required_keys = [f["key"] for f in plugin["tokenFields"] if f.get("required", True)]
            missing = [k for k in required_keys if not byo_env.get(k)]
            if not missing and required_keys:
                plugin["authState"] = "ready"
                plugin["authSummary"] = "已填好凭证并就绪，保存自动热重载"
            else:
                plugin["authState"] = "needs_config"
                plugin["authSummary"] = "待填写配置 / Token，点右侧按钮填写一次即可"
        else:
            plugin["authState"] = "not_applicable"
            plugin["authSummary"] = plugin["blockedReason"]

        labels = {"cli_skill": "命令行套件", "mcp_oauth": "官方网页授权", "mcp_local_byo": "本地 Token 直连" if plugin["hasHttpBearerBridge"] else "本地邮箱 / 密钥", "host_bound": "仅限原软件"}
        plugin["kindLabel"] = labels.get(kind, "插件")

    def scan(self) -> dict:
        wb_detected = self.env.workbuddy_root.is_dir()
        node_detected = bool(self.env.resolve_executable("node") or self.env.resolve_executable("npx"))
        python_detected = bool(self.env.resolve_executable("python3") or self.env.resolve_executable("python") or sys.executable)

        codex_cfg = self.env.codex_home / "config.toml"
        codex_detected = self.env.codex_home.is_dir() or Path("/Applications/Codex.app").is_dir() or bool(self.env.resolve_executable("codex"))
        agy_detected = self.env.antigravity_config_root.is_dir() or (self.env.home / ".gemini" / "antigravity").is_dir() or Path("/Applications/Antigravity.app").is_dir()
        claude_cfg = self.env.home / ".claude.json"
        claude_detected = self.env.claude_home.is_dir() or claude_cfg.is_file() or bool(self.env.resolve_executable("claude"))

        targets = [
            {"id": "codex", "displayName": "Codex", "detected": codex_detected, "selected": codex_detected, "configPath": str(codex_cfg), "detail": "写入 config.toml 与 ~/.agents/skills" if codex_detected else "未检测到本机 Codex"},
            {"id": "antigravity", "displayName": "Antigravity", "detected": agy_detected, "selected": agy_detected, "configPath": str(self.env.antigravity_config_root / "plugins"), "detail": "生成独立插件并保留原版 Logo" if agy_detected else "未检测到本机 Antigravity"},
            {"id": "claude", "displayName": "Claude Code", "detected": claude_detected, "selected": claude_detected, "configPath": str(claude_cfg), "detail": "合并 ~/.claude.json 与 ~/.claude/skills" if claude_detected else "未检测到本机 Claude Code"},
        ]

        plugins: list[dict] = []
        seen_ids: set[str] = set()
        installed_json = self.env.workbuddy_root / "plugins" / "installed_plugins.json"
        if installed_json.is_file():
            try:
                data = json.loads(installed_json.read_text(encoding="utf-8"))
                raw_plugins = data.get("plugins") if isinstance(data, dict) else {}
                if isinstance(raw_plugins, dict):
                    for key, records in raw_plugins.items():
                        if _should_skip_internal(key) or not isinstance(records, list) or not records:
                            continue
                        rec = records[0] if isinstance(records[0], dict) else {}
                        install_path = Path(str(rec.get("installPath") or ""))
                        if not install_path.is_dir():
                            continue
                        inspected = self._inspect_workbuddy_plugin(key, install_path, str(rec.get("version") or "1.0.0"))
                        if inspected and inspected["id"] not in seen_ids:
                            seen_ids.add(inspected["id"])
                            plugins.append(inspected)
            except (OSError, ValueError):
                pass

        if "lark" not in seen_ids:
            lark = self._try_discover_lark()
            if lark:
                plugins.append(lark)

        codex_mcps = self._parse_codex_mcps(codex_cfg)
        claude_mcps = self._parse_claude_mcps(claude_cfg)
        byo_env = self.read_byo_env()
        for p in plugins:
            self._enrich_plugin(p, codex_mcps, claude_mcps, byo_env)

        backups_root = self.env.hub_data_root / "backups"
        backups = sorted([d for d in backups_root.iterdir() if d.is_dir()], reverse=True) if backups_root.is_dir() else []
        return {
            "ok": True,
            "workBuddyDetected": wb_detected,
            "nodeDetected": node_detected,
            "pythonDetected": python_detected,
            "targets": targets,
            "plugins": plugins,
            "hasBackup": bool(backups),
            "latestBackupLabel": backups[0].name if backups else "",
            "byoEnvKeys": sorted(byo_env.keys()),
        }

    def _create_backup(self) -> Path:
        stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
        backup_dir = self.env.hub_data_root / "backups" / stamp
        backup_dir.mkdir(parents=True, exist_ok=True)
        codex_cfg = self.env.codex_home / "config.toml"
        if codex_cfg.is_file():
            shutil.copy2(codex_cfg, backup_dir / "codex.config.toml")
        claude_cfg = self.env.home / ".claude.json"
        if claude_cfg.is_file():
            shutil.copy2(claude_cfg, backup_dir / "claude.json")
        agy_root = self.env.antigravity_config_root / "plugins"
        existing_dirs = sorted(p.name for p in agy_root.iterdir() if p.is_dir() or p.is_symlink()) if agy_root.is_dir() else []
        (backup_dir / "antigravity.existing-plugins.txt").write_text("\n".join(existing_dirs) + ("\n" if existing_dirs else ""), encoding="utf-8")
        return backup_dir

    def _prepare_adapter(self, plugin: dict) -> Path | None:
        adapters = self.env.hub_data_root / "adapters"
        adapters.mkdir(parents=True, exist_ok=True)
        env_path = self.env.hub_data_root / "byo.env"
        launcher = adapters / f"{plugin['id']}_launcher.py"
        if plugin.get("hasHttpBearerBridge"):
            token_key = plugin["tokenFields"][0]["key"] if plugin["tokenFields"] else "PKULAW_TOKEN"
            launcher.write_text(_build_http_bearer_bridge(env_path, plugin["mcpUrl"], token_key), encoding="utf-8")
            launcher.chmod(0o755)
            return launcher
        if plugin.get("hasLocalPythonServer") and plugin.get("installPath"):
            vendor_dst = adapters / f"{plugin['id']}_vendor"
            if vendor_dst.exists():
                shutil.rmtree(vendor_dst)
            shutil.copytree(plugin["installPath"], vendor_dst)
            data_dir = self.env.hub_data_root / "data" / plugin["id"]
            launcher.write_text(_build_local_python_launcher(env_path, vendor_dst, data_dir), encoding="utf-8")
            launcher.chmod(0o755)
            return launcher
        return None

    def _build_antigravity_plugin(self, plugin: dict, skills_hub: Path, warnings: list[str]) -> Path:
        dir_name = self._antigravity_dir_name(plugin)
        plugin_dir = self.env.hub_data_root / "antigravity-plugins" / dir_name
        if plugin_dir.exists():
            shutil.rmtree(plugin_dir)
        assets_dir = plugin_dir / "assets"
        assets_dir.mkdir(parents=True, exist_ok=True)

        source_logo = resolve_workbuddy_logo_path(plugin.get("installPath"))
        if source_logo is not None:
            ext = source_logo.suffix.lower()
            logo_rel = f"assets/logo{ext}"
            shutil.copy2(source_logo, assets_dir / f"logo{ext}")
        else:
            logo_rel = "assets/logo.svg"
            (assets_dir / "logo.svg").write_text(_create_fallback_logo_svg(dir_name), encoding="utf-8")

        manifest = {
            "name": dir_name,
            "displayName": plugin.get("displayName") or dir_name,
            "version": plugin.get("version") or "1.0.0",
            "description": plugin.get("description") or f"由 AI一手工具箱同步的「{plugin.get('displayName') or dir_name}」插件",
            "logo": logo_rel,
        }
        (plugin_dir / "plugin.json").write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")

        mcp_servers: dict[str, dict] = {}
        if plugin["kind"] == "mcp_oauth":
            npx = self.env.resolve_executable("npx")
            if not npx:
                warnings.append(f"本机未检测到 Node.js，Antigravity 暂无法桥接「{plugin['displayName']}」（Codex 不受影响）。")
            else:
                mcp_servers[plugin["mcpServerName"]] = {"command": npx, "args": ["-y", "mcp-remote", plugin["mcpUrl"]]}
        elif plugin["kind"] == "mcp_local_byo":
            py = self.env.resolve_executable("python3") or self.env.resolve_executable("python") or sys.executable
            launcher = self._prepare_adapter(plugin)
            if launcher is not None and py:
                mcp_servers[plugin["mcpServerName"]] = {"command": py, "args": [str(launcher)]}

        if mcp_servers:
            (plugin_dir / "mcp_config.json").write_text(json.dumps({"mcpServers": mcp_servers}, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")

        rules = {
            "dingtalk": "# 钉钉插件规则\n\n- 发送群消息、外呼或删除操作前先向用户确认。\n- 优先使用新版 `dws` 命令与 `dws` Skill。\n",
            "mail-assistant": "# 邮件助手插件规则\n\n- 发送邮件或修改邮箱状态前先向用户确认。\n",
        }.get(dir_name, "")
        if rules:
            rules_dir = plugin_dir / "rules"
            rules_dir.mkdir(exist_ok=True)
            (rules_dir / "AGENTS.md").write_text(rules, encoding="utf-8")

        if plugin["skills"]:
            target_skills = plugin_dir / "skills"
            target_skills.mkdir(exist_ok=True)
            for s in plugin["skills"]:
                hub_skill = skills_hub / s["name"]
                if hub_skill.is_dir():
                    dst = target_skills / s["name"]
                    shutil.copytree(hub_skill, dst, dirs_exist_ok=True)
                    normalize_skill_for_antigravity(dst)

        return plugin_dir

    def _upsert_codex_config(self, config_path: Path, mcp_plugins: list[dict]) -> None:
        npx = self.env.resolve_executable("npx")
        py = self.env.resolve_executable("python3") or self.env.resolve_executable("python") or sys.executable
        desired: dict[str, tuple[bool, str, str, list[str]]] = {}
        for p in mcp_plugins:
            srv = p["mcpServerName"]
            if p["kind"] == "mcp_oauth":
                if p.get("supportsAntigravity") and npx:
                    desired[srv] = (False, "", npx, ["-y", "mcp-remote", p["mcpUrl"]])
                else:
                    desired[srv] = (True, p["mcpUrl"], "", [])
            elif p["kind"] == "mcp_local_byo":
                launcher = self._prepare_adapter(p)
                if launcher is not None and py:
                    desired[srv] = (False, "", py, [str(launcher)])
        if not desired:
            return

        raw = config_path.read_text(encoding="utf-8") if config_path.is_file() else ""
        kept: list[str] = []
        skipping = False
        for line in raw.replace("\r\n", "\n").split("\n"):
            trimmed = line.strip()
            if trimmed.startswith("[") and trimmed.endswith("]"):
                header = trimmed[1:-1].strip()
                if header.lower().startswith("mcp_servers."):
                    sec = header[len("mcp_servers."):].split(".", 1)[0].strip().strip("\"'")
                    if sec in desired:
                        skipping = True
                        continue
                skipping = False
            if not skipping:
                kept.append(line)

        out = "\n".join(kept).rstrip()
        blocks = [out] if out else []
        for name, (is_http, url, cmd, args) in desired.items():
            safe = name if re.fullmatch(r"[A-Za-z0-9_-]+", name) else _toml_str(name)
            if is_http:
                blocks.append(f"[mcp_servers.{safe}]\nurl = {_toml_str(url)}")
            else:
                args_toml = ", ".join(_toml_str(a) for a in args)
                blocks.append(f"[mcp_servers.{safe}]\ncommand = {_toml_str(cmd)}\nargs = [{args_toml}]")
        config_path.parent.mkdir(parents=True, exist_ok=True)
        config_path.write_text("\n\n".join(blocks) + "\n", encoding="utf-8")

    def _merge_claude_config(self, claude_json: Path, mcp_plugins: list[dict]) -> None:
        npx = self.env.resolve_executable("npx")
        py = self.env.resolve_executable("python3") or self.env.resolve_executable("python") or sys.executable
        root = json.loads(claude_json.read_text(encoding="utf-8")) if claude_json.is_file() else {}
        if not isinstance(root, dict):
            root = {}
        servers = root.get("mcpServers")
        if not isinstance(servers, dict):
            servers = {}
        for p in mcp_plugins:
            srv = p["mcpServerName"]
            if p["kind"] == "mcp_oauth":
                if p.get("supportsAntigravity") and npx:
                    servers[srv] = {"command": npx, "args": ["-y", "mcp-remote", p["mcpUrl"]]}
                else:
                    servers[srv] = {"type": "http", "url": p["mcpUrl"]}
            elif p["kind"] == "mcp_local_byo":
                launcher = self._prepare_adapter(p)
                if launcher is not None and py:
                    servers[srv] = {"command": py, "args": [str(launcher)]}
        root["mcpServers"] = servers
        claude_json.write_text(json.dumps(root, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")

    def sync(self, selected_plugin_ids: list[str] | None = None, selected_target_ids: list[str] | None = None) -> dict:
        snap = self.scan()
        plugins = [
            p for p in snap["plugins"]
            if p["canSync"] and (selected_plugin_ids is None or p["id"] in selected_plugin_ids)
        ]
        targets = [
            t for t in snap["targets"]
            if t["detected"] and (selected_target_ids is None or t["id"] in selected_target_ids)
        ]
        if not plugins or not targets:
            return {"ok": False, "success": False, "summary": "请至少勾选 1 个可同步插件和 1 个目标软件。", "warnings": []}

        backup_dir = self._create_backup()
        warnings: list[str] = []
        synced_targets: list[str] = []

        # Stage shared skills hub
        skills_hub = self.env.hub_data_root / "skills"
        skills_hub.mkdir(parents=True, exist_ok=True)
        for p in plugins:
            for s in p["skills"]:
                src = Path(s["sourceDir"])
                if src.is_dir():
                    dst = skills_hub / s["name"]
                    if dst.exists():
                        shutil.rmtree(dst)
                    shutil.copytree(src, dst)

        mcp_plugins = [p for p in plugins if p["kind"] in ("mcp_oauth", "mcp_local_byo")]

        for target in targets:
            tid = target["id"]
            if tid == "codex":
                self._upsert_codex_config(self.env.codex_home / "config.toml", mcp_plugins)
                self.env.agents_skills_root.mkdir(parents=True, exist_ok=True)
                for p in plugins:
                    for s in p["skills"]:
                        src = skills_hub / s["name"]
                        if src.is_dir():
                            dst = self.env.agents_skills_root / s["name"]
                            if dst.exists() or dst.is_symlink():
                                if dst.is_symlink() or dst.is_file():
                                    dst.unlink()
                                else:
                                    shutil.rmtree(dst)
                            shutil.copytree(src, dst)
                synced_targets.append("Codex")
            elif tid == "antigravity":
                agy_plugins_root = self.env.antigravity_config_root / "plugins"
                agy_plugins_root.mkdir(parents=True, exist_ok=True)
                for p in plugins:
                    if not p.get("supportsAntigravity", True):
                        warnings.append(f"「{p['displayName']}」跳过 Antigravity：{p.get('antigravityUnsupportedReason', '')}")
                        continue
                    built = self._build_antigravity_plugin(p, skills_hub, warnings)
                    dst = agy_plugins_root / built.name
                    if dst.exists() or dst.is_symlink():
                        if dst.is_symlink() or dst.is_file():
                            dst.unlink()
                        else:
                            shutil.rmtree(dst)
                    shutil.copytree(built, dst)
                synced_targets.append("Antigravity")
            elif tid == "claude":
                self._merge_claude_config(self.env.home / ".claude.json", mcp_plugins)
                claude_skills = self.env.claude_home / "skills"
                claude_skills.mkdir(parents=True, exist_ok=True)
                for p in plugins:
                    for s in p["skills"]:
                        src = skills_hub / s["name"]
                        if src.is_dir():
                            dst = claude_skills / s["name"]
                            if dst.exists() or dst.is_symlink():
                                if dst.is_symlink() or dst.is_file():
                                    dst.unlink()
                                else:
                                    shutil.rmtree(dst)
                            shutil.copytree(src, dst)
                synced_targets.append("Claude Code")

        return {
            "ok": True,
            "success": True,
            "syncedPlugins": len(plugins),
            "syncedTargets": synced_targets,
            "backupDir": str(backup_dir),
            "warnings": warnings,
            "summary": f"已同步 {len(plugins)} 个插件到 {' / '.join(synced_targets)}（已自动备份原配置）",
        }

    def restore_latest_backup(self) -> dict:
        backups_root = self.env.hub_data_root / "backups"
        backups = sorted([d for d in backups_root.iterdir() if d.is_dir()], reverse=True) if backups_root.is_dir() else []
        if not backups:
            return {"ok": False, "message": "还没有可还原的备份。"}
        latest = backups[0]
        codex_bak = latest / "codex.config.toml"
        if codex_bak.is_file():
            self.env.codex_home.mkdir(parents=True, exist_ok=True)
            shutil.copy2(codex_bak, self.env.codex_home / "config.toml")
        claude_bak = latest / "claude.json"
        if claude_bak.is_file():
            shutil.copy2(claude_bak, self.env.home / ".claude.json")
        agy_list = latest / "antigravity.existing-plugins.txt"
        agy_root = self.env.antigravity_config_root / "plugins"
        if agy_list.is_file() and agy_root.is_dir():
            keep = {line.strip() for line in agy_list.read_text(encoding="utf-8").splitlines() if line.strip()}
            for child in list(agy_root.iterdir()):
                if child.name not in keep:
                    if child.is_symlink() or child.is_file():
                        child.unlink()
                    elif child.is_dir():
                        shutil.rmtree(child)
        return {"ok": True, "message": f"已还原到备份 {latest.name}。"}

    def save_byo_config(self, plugin_id: str, values: dict[str, str]) -> dict:
        self.save_byo_env(values)
        snap = self.scan()
        plugin = next((p for p in snap["plugins"] if p["id"] == plugin_id), None)
        if plugin is not None:
            self._prepare_adapter(plugin)
            agy_mcp = self.env.antigravity_config_root / "plugins" / self._antigravity_dir_name(plugin) / "mcp_config.json"
            if agy_mcp.is_file():
                try:
                    os.utime(agy_mcp, None)
                except OSError:
                    pass
        return {"ok": True, "message": "配置已保存并自动热重载，无需重启软件。"}

    def launch_login(self, plugin_id: str) -> dict:
        snap = self.scan()
        plugin = next((p for p in snap["plugins"] if p["id"] == plugin_id), None)
        if plugin is None:
            return {"ok": False, "message": "未找到该插件。"}
        if plugin["kind"] == "mcp_oauth":
            npx = self.env.resolve_executable("npx")
            if not npx:
                return {"ok": False, "message": "本机未检测到 Node.js / npx，请先安装 Node.js 后再授权。"}
            argv = [npx, "-y", "mcp-remote", plugin["mcpUrl"]]
        elif plugin["kind"] == "cli_skill" and plugin["cliLoginCmd"]:
            argv = shlex.split(plugin["cliLoginCmd"])
            if plugin["cliResolvedPath"]:
                argv[0] = plugin["cliResolvedPath"]
        else:
            return {"ok": False, "message": "该插件无需命令行登录。"}

        def run_bg() -> None:
            try:
                proc = subprocess.Popen(argv, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
                opened_urls: set[str] = set()
                if proc.stdout:
                    for line in proc.stdout:
                        for url in re.findall(r"https://[^\s\"'<>]+", line):
                            if url not in opened_urls and not url.rstrip("/").endswith("/mcp"):
                                opened_urls.add(url)
                                if sys.platform == "darwin":
                                    subprocess.Popen(["/usr/bin/open", url])
                proc.wait(timeout=180)
            except Exception:
                pass

        threading.Thread(target=run_bg, daemon=True).start()
        return {"ok": True, "message": "已唤起授权登录流程，请在浏览器或终端完成授权后点「刷新扫描」。"}
