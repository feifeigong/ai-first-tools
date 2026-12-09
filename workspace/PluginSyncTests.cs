using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AIFirst.Workspace;

internal static class PluginSyncTests
{
    private sealed class FakeProber : IPluginOAuthProber
    {
        public Task<OAuthProbeResult> ProbeAsync(string url, CancellationToken cancellation)
        {
            if (url.Contains("api.mail.qq.com", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new OAuthProbeResult(OAuthProbeStatus.Supported, "Synthetic QQ Mail Codex-only OAuth", SupportsMcpRemote: false));
            }
            if (url.Contains("docs.qq.com", StringComparison.OrdinalIgnoreCase) ||
                url.Contains("new-open-mcp.example", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new OAuthProbeResult(OAuthProbeStatus.Supported, "Synthetic OAuth 2.1", SupportsMcpRemote: true));
            }
            return Task.FromResult(new OAuthProbeResult(OAuthProbeStatus.HostBound, "Synthetic private auth"));
        }
    }

    private sealed class FakeRunner : IPluginCommandRunner
    {
        public Task<(int ExitCode, string StdOut, string StdErr)> RunAsync(
            string fileName,
            string arguments,
            int timeoutMs,
            CancellationToken cancellation)
        {
            if (fileName.Contains("tmeet", StringComparison.OrdinalIgnoreCase) && arguments.Contains("status", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult((0, "Logged in\nUserName: Synthetic", ""));
            }
            if (fileName.Contains("dws", StringComparison.OrdinalIgnoreCase) && arguments.Contains("status", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult((0, "{\"authenticated\":false}", ""));
            }
            if (fileName.Contains("codex", StringComparison.OrdinalIgnoreCase) && arguments == "mcp list")
            {
                return Task.FromResult((0, "qq-mail https://api.mail.qq.com/mcp - enabled Not logged in\n", ""));
            }
            return Task.FromResult((0, "", ""));
        }
    }

    internal static void Run(Action<string, Action> check, Action<bool> require, string tempRoot)
    {
        var sandbox = Path.Combine(tempRoot, "plugin-sync-tests");
        Directory.CreateDirectory(sandbox);

        var env = CreateSyntheticEnvironment(sandbox);
        var engine = new PluginSyncEngine(env, new FakeProber(), new FakeRunner());

        check("Auto-discovery classifies CLI, OAuth MCP, BYO local MCP, future plugins, and host-bound plugins", () =>
        {
            var snap = engine.ScanAsync().GetAwaiter().GetResult();
            require(snap.WorkBuddyDetected);
            require(snap.Plugins.Any(p => p.Id == "dingtalk" && p.Kind == PluginKind.CliSkill && p.CanSync && p.AuthState == PluginAuthState.NeedsLogin));
            require(snap.Plugins.Any(p => p.Id == "tmeet" && p.Kind == PluginKind.CliSkill && p.CanSync && p.AuthState == PluginAuthState.Ready));
            require(snap.Plugins.Any(p => p.Id == "qq-mail" && p.Kind == PluginKind.McpOAuth && p.CanSync && !p.SupportsAntigravity));
            require(snap.Plugins.Any(p => p.Id == "future-oa-mcp" && p.Kind == PluginKind.McpOAuth && p.CanSync && p.SupportsAntigravity));
            require(snap.Plugins.Any(p => p.Id == "mail-assistant" && p.Kind == PluginKind.McpLocalByo && p.TokenFields.Count == 2 && p.AuthState == PluginAuthState.NeedsConfig));
            require(snap.Plugins.Any(p => p.Id == "ima-mcp" && p.Kind == PluginKind.HostBound && !p.CanSync));
            require(snap.Plugins.Any(p => p.Id == "wecom-unified" && p.Kind == PluginKind.HostBound && !p.CanSync));
            require(!snap.Plugins.Any(p => p.Id == "welcomemode-code"));
        });

        check("Sync creates backup, preserves existing Codex TOML tables, copies real skill dirs (converting legacy Junctions), splits 24KB Antigravity skills without .__tmp, and is idempotent", () =>
        {
            var snap = engine.ScanAsync().GetAwaiter().GetResult();
            foreach (var t in snap.Targets) t.Selected = t.Id is "codex" or "antigravity" or "claude";

            // Pre-create a legacy Junction inside Codex skills + legacy cn-ecosystem bundle + unrelated pre-existing Antigravity plugin
            var legacyStubTarget = Path.Combine(sandbox, "legacy-stub");
            Directory.CreateDirectory(legacyStubTarget);
            File.WriteAllText(Path.Combine(legacyStubTarget, "stale.txt"), "old");
            var legacyCodexSkill = Path.Combine(env.CodexHome, "skills", "dws");
            PluginSyncEngine.EnsureDirectoryJunction(legacyCodexSkill, legacyStubTarget);
            require((File.GetAttributes(legacyCodexSkill) & FileAttributes.ReparsePoint) != 0);

            var legacyBundle = Path.Combine(env.AntigravityConfigRoot, "plugins", "cn-ecosystem");
            Directory.CreateDirectory(legacyBundle);
            File.WriteAllText(Path.Combine(legacyBundle, "plugin.json"), "{\"name\":\"cn-ecosystem\"}");
            var preexistingPlugin = Path.Combine(env.AntigravityConfigRoot, "plugins", "agy-powertools");
            Directory.CreateDirectory(preexistingPlugin);
            File.WriteAllText(Path.Combine(preexistingPlugin, "plugin.json"), "{\"name\":\"agy-powertools\"}");

            var r1 = engine.SyncAsync(snap).GetAwaiter().GetResult();
            require(r1.Success && Directory.Exists(r1.BackupDir));
            require(File.Exists(Path.Combine(r1.BackupDir, "codex.config.toml")));

            var codexCfg = File.ReadAllText(Path.Combine(env.CodexHome, "config.toml"), Encoding.UTF8);
            require(codexCfg.Contains("[mcp_servers.node_repl.env]", StringComparison.Ordinal));
            require(codexCfg.Contains("EXISTING_KEEP = \"1\"", StringComparison.Ordinal));
            require(codexCfg.Contains("[mcp_servers.qq-mail]", StringComparison.Ordinal));
            require(codexCfg.Contains("url = \"https://api.mail.qq.com/mcp\"", StringComparison.Ordinal));
            require(codexCfg.Contains("[mcp_servers.future-oa-mcp]", StringComparison.Ordinal));
            require(codexCfg.Contains("mcp-remote@latest", StringComparison.Ordinal));
            require(codexCfg.Contains("[mcp_servers.mail-assistant]", StringComparison.Ordinal));

            // Codex and Claude skill dirs must be real directories (no Junction / ReparsePoint) and stale files removed
            var syncedCodexSkill = Path.Combine(env.CodexHome, "skills", "dws");
            require(Directory.Exists(syncedCodexSkill) && (File.GetAttributes(syncedCodexSkill) & FileAttributes.ReparsePoint) == 0);
            require(File.Exists(Path.Combine(syncedCodexSkill, "SKILL.md")));
            require(!File.Exists(Path.Combine(syncedCodexSkill, "stale.txt")));
            var syncedClaudeSkill = Path.Combine(env.ClaudeHome, "skills", "dws");
            require(Directory.Exists(syncedClaudeSkill) && (File.GetAttributes(syncedClaudeSkill) & FileAttributes.ReparsePoint) == 0);
            require(File.Exists(Path.Combine(syncedClaudeSkill, "SKILL.md")));

            // Legacy monolithic cn-ecosystem is migrated away; each compatible plugin lives in its own Antigravity plugin dir
            require(!Directory.Exists(legacyBundle));
            require(!Directory.Exists(Path.Combine(env.AntigravityConfigRoot, "plugins", "cn-ecosystem.__tmp")));
            var agyDingtalk = Path.Combine(env.AntigravityConfigRoot, "plugins", "dingtalk");
            var agyFuture = Path.Combine(env.AntigravityConfigRoot, "plugins", "future-oa-mcp");
            var agyMail = Path.Combine(env.AntigravityConfigRoot, "plugins", "mail-assistant");
            var agyTmeet = Path.Combine(env.AntigravityConfigRoot, "plugins", "tmeet");
            foreach (var dir in new[] { agyDingtalk, agyFuture, agyMail, agyTmeet })
            {
                require(Directory.Exists(dir) && (File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0);
                require(File.Exists(Path.Combine(dir, "plugin.json")));
                require(File.Exists(Path.Combine(dir, "assets", "logo.svg")));
            }
            require(File.ReadAllText(Path.Combine(agyDingtalk, "plugin.json"), Encoding.UTF8).Contains("\"displayName\": \"钉钉\"", StringComparison.Ordinal));

            // Oversized skill split only inside Antigravity plugin copy, verbatim in HubDataRoot/skills
            var agyBigSkill = Path.Combine(agyDingtalk, "skills", "dws", "SKILL.md");
            var agyRefGuide = Path.Combine(agyDingtalk, "skills", "dws", "references", "full-guide.md");
            var rawBigSkill = Path.Combine(env.HubDataRoot, "skills", "dws", "SKILL.md");
            require(File.Exists(agyBigSkill) && File.Exists(agyRefGuide));
            require(Encoding.UTF8.GetByteCount(File.ReadAllText(agyBigSkill, Encoding.UTF8)) < 24000);
            require(Encoding.UTF8.GetByteCount(File.ReadAllText(rawBigSkill, Encoding.UTF8)) > 24000);

            // QQ Mail restricts mcp-remote, so it goes only to Codex/Claude and never creates an Antigravity plugin
            require(!Directory.Exists(Path.Combine(env.AntigravityConfigRoot, "plugins", "qq-mail")));
            require(File.ReadAllText(Path.Combine(agyFuture, "mcp_config.json"), Encoding.UTF8).Contains("\"future-oa-mcp\"", StringComparison.Ordinal));
            require(File.ReadAllText(Path.Combine(agyMail, "mcp_config.json"), Encoding.UTF8).Contains("\"mail-assistant\"", StringComparison.Ordinal));
            require(Directory.Exists(Path.Combine(env.CodexHome, "skills", "qq-mail")));

            // Second run remains idempotent without duplicating TOML sections and cleans removed stale files in-place
            File.WriteAllText(Path.Combine(agyDingtalk, "stale-plugin-file.txt"), "stale");
            var r2 = engine.SyncAsync(snap).GetAwaiter().GetResult();
            require(r2.Success);
            require(!File.Exists(Path.Combine(agyDingtalk, "stale-plugin-file.txt")));
            var codexCfg2 = File.ReadAllText(Path.Combine(env.CodexHome, "config.toml"), Encoding.UTF8);
            require(codexCfg2.Split("[mcp_servers.qq-mail]").Length == 2);
            // Delete the r2 backup so the subsequent restore test exercises the pre-sync (r1) snapshot
            if (Directory.Exists(r2.BackupDir)) Directory.Delete(r2.BackupDir, recursive: true);
        });

        check("CLI shim is generated in HubDataRoot/bin when binary is only inside WorkBuddy private dir", () =>
        {
            var dwsShim = Path.Combine(env.HubDataRoot, "bin", "dws.cmd");
            require(File.Exists(dwsShim));
            require(File.ReadAllText(dwsShim, Encoding.UTF8).Contains("cli-connector-packages", StringComparison.OrdinalIgnoreCase));
        });

        check("BYO .env.local saves credentials cleanly without writing them into Codex TOML or Antigravity mcp_config.json", () =>
        {
            var secret = "synthetic-app-code-9988";
            engine.SaveByoEnv(new Dictionary<string, string>
            {
                ["MAIL_ADDRESS"] = "demo@example.com",
                ["MAIL_AUTH_CODE"] = secret,
            });
            var read = engine.ReadByoEnv();
            require(read["MAIL_ADDRESS"] == "demo@example.com" && read["MAIL_AUTH_CODE"] == secret);
            var snap = engine.ScanAsync().GetAwaiter().GetResult();
            var mail = snap.Plugins.Single(p => p.Id == "mail-assistant");
            require(mail.AuthState == PluginAuthState.Ready);
            require(!File.ReadAllText(Path.Combine(env.CodexHome, "config.toml"), Encoding.UTF8).Contains(secret, StringComparison.Ordinal));
            require(!File.ReadAllText(Path.Combine(env.AntigravityConfigRoot, "plugins", "mail-assistant", "mcp_config.json"), Encoding.UTF8).Contains(secret, StringComparison.Ordinal));
        });

        check("One-click restore recovers original Codex config.toml and cleans newly added Antigravity plugin folders while preserving existing plugins", () =>
        {
            var (ok, _) = engine.RestoreLatestBackupAsync().GetAwaiter().GetResult();
            require(ok);
            var restoredToml = File.ReadAllText(Path.Combine(env.CodexHome, "config.toml"), Encoding.UTF8);
            require(restoredToml.Contains("EXISTING_KEEP = \"1\"", StringComparison.Ordinal));
            require(!restoredToml.Contains("[mcp_servers.future-oa-mcp]", StringComparison.Ordinal));
            require(!Directory.Exists(Path.Combine(env.AntigravityConfigRoot, "plugins", "dingtalk")));
            require(!Directory.Exists(Path.Combine(env.AntigravityConfigRoot, "plugins", "future-oa-mcp")));
            require(Directory.Exists(Path.Combine(env.AntigravityConfigRoot, "plugins", "agy-powertools")));
        });

        check("PluginSyncPage renders synthetic snapshot and switches themes without error", () =>
        {
            var snap = engine.ScanAsync().GetAwaiter().GetResult();
            using var page = new PluginSyncPage(engine);
            page.RenderSyntheticSnapshot(snap);
            page.Measure(new System.Windows.Size(960, 1200));
            page.Arrange(new System.Windows.Rect(0, 0, 960, 1200));
            page.UpdateLayout();
            require(page.ActualWidth > 500 && page.ActualHeight > 300);
        });

        check("Duplicate WorkBuddy marketplace keys collapse to one card preferring the newest entry", () =>
        {
            var dedupSandbox = Path.Combine(Path.GetTempPath(), "ai-first-pluginsync-dedup-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dedupSandbox);
            try
            {
                var dedupEnv = CreateSyntheticEnvironment(dedupSandbox);
                var wbPluginsJson = Path.Combine(dedupEnv.WorkBuddyRoot, "plugins", "installed_plugins.json");
                var docsOld = Path.Combine(dedupEnv.WorkBuddyRoot, "plugins", "cache", "workbuddy-connector-plugins-official", "tencent-docs", "0.9.0");
                var docsNew = Path.Combine(dedupEnv.WorkBuddyRoot, "plugins", "cache", "workbuddy-plugins-official", "tencent-docs", "1.0.0");
                foreach (var dir in new[] { docsOld, docsNew })
                {
                    Directory.CreateDirectory(Path.Combine(dir, ".codebuddy-plugin"));
                    File.WriteAllText(Path.Combine(dir, ".codebuddy-plugin", "plugin.json"), "{\"extensions\":{\"ai.workbuddy\":{\"display\":{\"name_zh\":\"腾讯文档\",\"description_zh\":\"腾讯文档\"}}}}");
                    File.WriteAllText(Path.Combine(dir, "mcp.json"), "{\"mcpServers\":{\"tencent-docs\":{\"url\":\"https://docs.qq.com/openapi/mcp\"}}}");
                }
                var docsMap = new Dictionary<string, object>
                {
                    ["tencent-docs@workbuddy-connector-plugins-official"] = new[] { new { installPath = docsOld, version = "0.9.0", lastUpdated = "2026-12-06T01:51:42.000Z" } },
                    ["tencent-docs@workbuddy-plugins-official"] = new[] { new { installPath = docsNew, version = "1.0.0", lastUpdated = "2026-12-07T01:07:09.000Z" } },
                };
                File.WriteAllText(wbPluginsJson, JsonSerializer.Serialize(new { version = 2, plugins = docsMap }));

                var dedupEngine = new PluginSyncEngine(dedupEnv, new FakeProber(), new FakeRunner());
                var snap = dedupEngine.ScanAsync().GetAwaiter().GetResult();
                var matches = snap.Plugins.Where(p => p.Id == "tencent-docs").ToList();
                require(matches.Count == 1);
                require(matches[0].InstallPath == docsNew && matches[0].Version == "1.0.0");
            }
            finally
            {
                try { Directory.Delete(dedupSandbox, true); } catch { }
            }
        });

        check("Antigravity mcp-remote token check accurately tracks McpOAuth readiness alongside Codex", () =>
        {
            var tokenSandbox = Path.Combine(Path.GetTempPath(), "ai-first-pluginsync-oauth-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tokenSandbox);
            try
            {
                var oauthEnv = CreateSyntheticEnvironment(tokenSandbox);
                var oauthEngine = new PluginSyncEngine(oauthEnv, new FakeProber(), new FakeRunner());
                var snap0 = oauthEngine.ScanAsync().GetAwaiter().GetResult();
                foreach (var t in snap0.Targets) t.Selected = t.Id == "antigravity";
                require(oauthEngine.SyncAsync(snap0).GetAwaiter().GetResult().Success);

                var snapBefore = oauthEngine.ScanAsync().GetAwaiter().GetResult();
                var futureBefore = snapBefore.Plugins.Single(p => p.Id == "future-oa-mcp");
                require(!futureBefore.AntigravityLoggedIn);
                require(futureBefore.AuthState == PluginAuthState.NeedsLogin);

                var md5 = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes("https://new-open-mcp.example/mcp"))).ToLowerInvariant();
                var mcpAuthDir = Path.Combine(oauthEnv.UserHome, ".mcp-auth", "mcp-remote-v1");
                Directory.CreateDirectory(mcpAuthDir);
                File.WriteAllText(Path.Combine(mcpAuthDir, $"{md5}_tokens.json"), "{\"access_token\":\"synthetic-token-123\"}");

                var snapAfterAgy = oauthEngine.ScanAsync().GetAwaiter().GetResult();
                var futureAfterAgy = snapAfterAgy.Plugins.Single(p => p.Id == "future-oa-mcp");
                require(futureAfterAgy.UsesSharedOAuth);
                require(futureAfterAgy.AntigravityLoggedIn && futureAfterAgy.CodexLoggedIn);
                require(futureAfterAgy.AuthState == PluginAuthState.Ready);
                require(futureAfterAgy.AuthSummary.Contains("已授权", StringComparison.Ordinal));

                // Now also sync to Codex -> stays Ready with shared credential without re-login
                foreach (var t in snapAfterAgy.Targets) t.Selected = t.Id is "codex" or "antigravity";
                require(oauthEngine.SyncAsync(snapAfterAgy).GetAwaiter().GetResult().Success);
                var snapBoth = oauthEngine.ScanAsync().GetAwaiter().GetResult();
                var futureBoth = snapBoth.Plugins.Single(p => p.Id == "future-oa-mcp");
                require(futureBoth.AntigravityLoggedIn && futureBoth.CodexLoggedIn);
                require(futureBoth.AuthState == PluginAuthState.Ready);
                require(futureBoth.AuthSummary.Contains("共用凭证", StringComparison.Ordinal));
                var qqSync = snapBoth.Plugins.Single(p => p.Id == "qq-mail");
                require(!qqSync.SupportsAntigravity && qqSync.SyncedToCodex && !qqSync.SyncedToAntigravity);
                require(qqSync.AuthSummary.Contains("邮件助手", StringComparison.Ordinal));
            }
            finally
            {
                try { Directory.Delete(tokenSandbox, true); } catch { }
            }
        });

        check("Auth URL detector ignores server endpoint and error formatter extracts trusted-platform rejection", () =>
        {
            require(!PluginSyncEngine.IsLikelyAuthUrl("https://api.mail.qq.com/mcp", "https://api.mail.qq.com/mcp"));
            require(!PluginSyncEngine.IsLikelyAuthUrl("https://wx.mail.qq.com", "https://api.mail.qq.com/mcp"));
            require(!PluginSyncEngine.IsLikelyAuthUrl("https://cas.pkulaw.com/auth/realms/fabao", "https://apim-gateway.pkulaw.com/mcp-law-agg/1.0.0/mcp"));
            require(!PluginSyncEngine.IsLikelyAuthUrl("https://apim-gateway.pkulaw.com/mcp-law-agg/1.0.0/.well-known/oauth-protected-resource"));
            require(PluginSyncEngine.IsLikelyAuthUrl("https://cas.pkulaw.com/auth/realms/fabao/protocol/openid-connect/auth?response_type=code&client_id=abc&state=123"));
            require(PluginSyncEngine.IsLikelyAuthUrl("https://wx.mail.qq.com/oauth/authorize?client_id=abc&state=123", "https://api.mail.qq.com/mcp"));
            require(PluginSyncEngine.IsNonAuthDiagnosticLine("Discovered authorization server: https://cas.pkulaw.com/auth/realms/fabao"));
            require(!PluginSyncEngine.IsNonAuthDiagnosticLine("https://cas.pkulaw.com/auth/realms/fabao/protocol/openid-connect/auth?response_type=code&client_id=abc"));
            var errSample = "[38284] Using callback port derived from the server URL: 20330\n[38284] Connection error: RegistrationRejectedError: redirect_uri does not match any trusted platform\n";
            var friendly = PluginSyncEngine.FirstUsefulLine(errSample);
            require(friendly.Contains("受信任平台", StringComparison.Ordinal));
            require(string.IsNullOrEmpty(PluginSyncEngine.FirstUsefulLine("[34220] Using specified callback port: 57380\n[34220] Using auth callback timeout: 180 seconds\n[34220] Discovering OAuth server configuration...\n[34220] Browser opened automatically.\n")));
        });

        check("PickFreeLoopbackPort and ClearStaleMcpRemoteClientInfo clean stale unauthenticated registration only", () =>
        {
            var port = PluginSyncEngine.PickFreeLoopbackPort();
            require(port > 1024 && port <= 65535);

            var authSandbox = Path.Combine(Path.GetTempPath(), "aif-mcpauth-" + Guid.NewGuid().ToString("N"));
            try
            {
                var remoteDir = Path.Combine(authSandbox, ".mcp-auth", "mcp-remote-v1");
                Directory.CreateDirectory(remoteDir);
                var mcpUrl = "https://apim-gateway.pkulaw.com/mcp-law-agg/1.0.0/mcp";
                var hash = PluginSyncEngine.McpRemoteServerHash(mcpUrl);
                var clientFile = Path.Combine(remoteDir, $"{hash}_client_info.json");
                var tokenFile = Path.Combine(remoteDir, $"{hash}_tokens.json");

                File.WriteAllText(clientFile, "{\"client_id\":\"stale\"}", Encoding.UTF8);
                PluginSyncEngine.ClearStaleMcpRemoteClientInfo(authSandbox, mcpUrl);
                require(!File.Exists(clientFile));

                File.WriteAllText(clientFile, "{\"client_id\":\"valid\"}", Encoding.UTF8);
                File.WriteAllText(tokenFile, "{\"access_token\":\"tok\"}", Encoding.UTF8);
                PluginSyncEngine.ClearStaleMcpRemoteClientInfo(authSandbox, mcpUrl);
                require(File.Exists(clientFile));
            }
            finally
            {
                try { Directory.Delete(authSandbox, true); } catch { }
            }
        });

        check("ResolveCachedMcpRemoteClientJs picks newest cached client.js and BrowserFocusHelper helpers are safe", () =>
        {
            var npxSandbox = Path.Combine(Path.GetTempPath(), "aif-npxcache-" + Guid.NewGuid().ToString("N"));
            try
            {
                var emptyLocal = Path.Combine(npxSandbox, "local");
                require(string.IsNullOrEmpty(PluginSyncEngine.ResolveCachedMcpRemoteClientJs(npxSandbox, emptyLocal)));

                var older = Path.Combine(emptyLocal, "npm-cache", "_npx", "hash1", "node_modules", "mcp-remote", "dist", "client.js");
                var newer = Path.Combine(emptyLocal, "npm-cache", "_npx", "hash2", "node_modules", "mcp-remote", "dist", "client.js");
                Directory.CreateDirectory(Path.GetDirectoryName(older)!);
                Directory.CreateDirectory(Path.GetDirectoryName(newer)!);
                File.WriteAllText(older, "// old", Encoding.UTF8);
                File.WriteAllText(newer, "// new", Encoding.UTF8);
                File.SetLastWriteTimeUtc(older, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                File.SetLastWriteTimeUtc(newer, new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc));

                var picked = PluginSyncEngine.ResolveCachedMcpRemoteClientJs(npxSandbox, emptyLocal);
                require(picked.Equals(newer, StringComparison.OrdinalIgnoreCase));

                BrowserFocusHelper.AllowAnyForegroundTransfer();
                var browser = BrowserFocusHelper.ResolveDefaultBrowserProcessName();
                require(browser is not null);
            }
            finally
            {
                try { Directory.Delete(npxSandbox, true); } catch { }
            }
        });

        check("No-offline metadata suppresses refresh_token for pkulaw while leaving other OAuth plugins intact", () =>
        {
            var metaSandbox = Path.Combine(Path.GetTempPath(), "aif-nooffline-中文-" + Guid.NewGuid().ToString("N"));
            try
            {
                var mEnv = CreateSyntheticEnvironment(metaSandbox);
                var mEngine = new PluginSyncEngine(mEnv, new FakeProber(), new FakeRunner());
                var pkulaw = new DiscoveredPlugin
                {
                    Id = "pkulaw",
                    DisplayName = "北大法宝",
                    Kind = PluginKind.McpOAuth,
                    McpServerName = "pkulaw",
                    McpUrl = "https://apim-gateway.pkulaw.com/mcp-law-agg/1.0.0/mcp",
                };
                var docs = new DiscoveredPlugin
                {
                    Id = "tencent-docs",
                    DisplayName = "腾讯文档",
                    Kind = PluginKind.McpOAuth,
                    McpServerName = "tencent-docs",
                    McpUrl = "https://docs.qq.com/mcp",
                };

                require(mEngine.RequiresNoOfflineAccess(pkulaw));
                require(!mEngine.RequiresNoOfflineAccess(docs));

                var pkArgs = mEngine.BuildAntigravityMcpRemoteArgs(pkulaw);
                require(pkArgs.Contains("--static-oauth-client-metadata", StringComparer.Ordinal));
                var atArg = pkArgs.FirstOrDefault(a => a.StartsWith('@'));
                require(!string.IsNullOrEmpty(atArg));
                var metaFile = atArg![1..];
                require(File.Exists(metaFile));
                using (var doc = JsonDocument.Parse(File.ReadAllText(metaFile, Encoding.UTF8)))
                {
                    var grants = doc.RootElement.GetProperty("grant_types");
                    require(grants.GetArrayLength() == 1 && grants[0].GetString() == "authorization_code");
                }

                var docsArgs = mEngine.BuildAntigravityMcpRemoteArgs(docs);
                require(!docsArgs.Contains("--static-oauth-client-metadata", StringComparer.Ordinal));

                var nodeExe = @"C:\Program Files\nodejs\node.exe";
                if (File.Exists(nodeExe))
                {
                    using var nodeProc = Process.Start(new ProcessStartInfo
                    {
                        FileName = nodeExe,
                        Arguments = $"-e \"const fs=require('fs');const d=JSON.parse(fs.readFileSync(process.argv[1],'utf8'));if(d.grant_types[0]!=='authorization_code')process.exit(2);\" \"{metaFile}\"",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                    })!;
                    require(nodeProc.WaitForExit(5000));
                    require(nodeProc.ExitCode == 0);
                }
            }
            finally
            {
                try { Directory.Delete(metaSandbox, true); } catch { }
            }
        });

        check("Shared mcp-remote OAuth marks both Antigravity and Codex Ready from one single token", () =>
        {
            var sharedSandbox = Path.Combine(Path.GetTempPath(), "aif-sharedoauth-" + Guid.NewGuid().ToString("N"));
            try
            {
                var sEnv = CreateSyntheticEnvironment(sharedSandbox);
                var sEngine = new PluginSyncEngine(sEnv, new FakeProber(), new FakeRunner());
                var sSnap = sEngine.ScanAsync().GetAwaiter().GetResult();
                foreach (var t in sSnap.Targets) t.Selected = t.Id is "codex" or "antigravity" or "claude";

                var syncRes = sEngine.SyncAsync(sSnap).GetAwaiter().GetResult();
                require(syncRes.Success);

                var beforeSnap = sEngine.ScanAsync().GetAwaiter().GetResult();
                var futureBefore = beforeSnap.Plugins.Single(p => p.Id == "future-oa-mcp");
                var qqBefore = beforeSnap.Plugins.Single(p => p.Id == "qq-mail");
                require(futureBefore.UsesSharedOAuth);
                require(!qqBefore.UsesSharedOAuth);
                require(!futureBefore.AntigravityLoggedIn && !futureBefore.CodexLoggedIn);
                require(futureBefore.AuthState == PluginAuthState.NeedsLogin);

                var claudeJson = File.ReadAllText(Path.Combine(sEnv.UserHome, ".claude.json"), Encoding.UTF8);
                require(claudeJson.Contains("mcp-remote@latest", StringComparison.Ordinal));

                var authDir = Path.Combine(sEnv.UserHome, ".mcp-auth", "mcp-remote-v1");
                Directory.CreateDirectory(authDir);
                var hash = PluginSyncEngine.McpRemoteServerHash("https://new-open-mcp.example/mcp");
                File.WriteAllText(Path.Combine(authDir, $"{hash}_tokens.json"), "{\"access_token\":\"shared-tok\"}", Encoding.UTF8);

                var afterSnap = sEngine.ScanAsync().GetAwaiter().GetResult();
                var futureAfter = afterSnap.Plugins.Single(p => p.Id == "future-oa-mcp");
                require(futureAfter.AntigravityLoggedIn && futureAfter.CodexLoggedIn);
                require(futureAfter.AuthState == PluginAuthState.Ready);
                require(futureAfter.AuthSummary.Contains("共用凭证", StringComparison.Ordinal));
            }
            finally
            {
                try { Directory.Delete(sharedSandbox, true); } catch { }
            }
        });

        check("PKULaw Bearer token extractor, guided dialog, and live Python HTTP SSE bridge hot-reload", () =>
        {
            require(PluginSyncEngine.ExtractBearerToken("  Bearer abc12345-def6-7890-1234-567890abcdef  ") == "abc12345-def6-7890-1234-567890abcdef");
            var snippet = "{\"mcpServers\":{\"pkulaw-search\":{\"url\":\"https://apim-gateway.pkulaw.com/mcp-law-agg/mcp\",\"headers\":{\"Authorization\":\"Bearer 11111111-2222-3333-4444-555555555555\"}}}}";
            require(PluginSyncEngine.ExtractBearerToken(snippet) == "11111111-2222-3333-4444-555555555555");
            require(PluginTokenDialog.DescribePkulawTokenHint(snippet).Contains("已自动提取有效 Token", StringComparison.Ordinal));
            require(PluginTokenDialog.DescribePkulawTokenHint("abc").Contains("过短", StringComparison.Ordinal));

            var pkDlgPlugin = new DiscoveredPlugin
            {
                Id = "pkulaw",
                DisplayName = "北大法宝·法律智能检索",
                Kind = PluginKind.McpLocalByo,
                HasHttpBearerBridge = true,
                ByoDocUrl = "https://mcp.pkulaw.com",
            };
            pkDlgPlugin.TokenFields.Add(new TokenFieldSpec("PKULAW_TOKEN", "法宝 MCP Token", "", true, true, "placeholder"));
            var pkDlg = new PluginTokenDialog(pkDlgPlugin, new Dictionary<string, string>());
            try
            {
                var content = (System.Windows.FrameworkElement)pkDlg.Content;
                content.Measure(new System.Windows.Size(520, 800));
                require(content.DesiredSize.Height > 150);
            }
            finally { pkDlg.Close(); }

            var pkSandbox = Path.Combine(Path.GetTempPath(), "aif-pkulaw-bridge-" + Guid.NewGuid().ToString("N"));
            try
            {
                var pkEnv = CreateSyntheticEnvironment(pkSandbox);
                var cacheRoot = Path.Combine(pkEnv.WorkBuddyRoot, "plugins", "cache", "workbuddy-plugins-official");
                var pkDir = Path.Combine(cacheRoot, "pkulaw", "7.0.1");
                Directory.CreateDirectory(Path.Combine(pkDir, ".codebuddy-plugin"));
                Directory.CreateDirectory(Path.Combine(pkDir, "skills", "pkulaw"));
                File.WriteAllText(Path.Combine(pkDir, ".codebuddy-plugin", "plugin.json"), "{\"extensions\":{\"ai.workbuddy\":{\"display\":{\"name_zh\":\"北大法宝·法律智能检索\",\"description_zh\":\"法律库\"}}}}");
                File.WriteAllText(Path.Combine(pkDir, "mcp.json"), "{\"mcpServers\":{\"pkulaw\":{\"type\":\"streamable-http\",\"url\":\"https://apim-gateway.pkulaw.com/mcp-law-agg/1.0.0/mcp\"}}}");
                File.WriteAllText(Path.Combine(pkDir, "skills", "pkulaw", "SKILL.md"), "---\nname: pkulaw\n---\n# pkulaw");
                var installedJson = Path.Combine(pkEnv.WorkBuddyRoot, "plugins", "installed_plugins.json");
                var existingMap = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(installedJson, Encoding.UTF8))!;
                var pluginsObj = JsonSerializer.Deserialize<Dictionary<string, object>>(existingMap["plugins"].GetRawText())!;
                pluginsObj["pkulaw@workbuddy-plugins-official"] = new[] { new { installPath = pkDir, version = "7.0.1" } };
                File.WriteAllText(installedJson, JsonSerializer.Serialize(new { version = 2, plugins = pluginsObj }));

                var pkEngine = new PluginSyncEngine(pkEnv, new FakeProber(), new FakeRunner());
                var snap = pkEngine.ScanAsync().GetAwaiter().GetResult();
                var pkPlugin = snap.Plugins.Single(p => p.Id == "pkulaw");
                require(pkPlugin.Kind == PluginKind.McpLocalByo && pkPlugin.HasHttpBearerBridge);
                require(pkPlugin.McpUrl == "https://apim-gateway.pkulaw.com/mcp-law-agg/mcp");
                require(pkPlugin.AuthState == PluginAuthState.NeedsConfig);

                foreach (var t in snap.Targets) t.Selected = t.Id is "codex" or "antigravity";
                var syncRes = pkEngine.SyncAsync(snap).GetAwaiter().GetResult();
                require(syncRes.Success);
                require(File.ReadAllText(Path.Combine(pkEnv.CodexHome, "config.toml"), Encoding.UTF8).Contains("pkulaw_launcher.py", StringComparison.Ordinal));
                require(File.ReadAllText(Path.Combine(pkEnv.AntigravityConfigRoot, "plugins", "pkulaw", "mcp_config.json"), Encoding.UTF8).Contains("pkulaw_launcher.py", StringComparison.Ordinal));

                var pythonExe = @"D:\AI\python\python.exe";
                if (File.Exists(pythonExe))
                {
                    var mockPort = PluginSyncEngine.PickFreeLoopbackPort();
                    var mockScript = Path.Combine(pkSandbox, "mock_mcp_http.py");
                    File.WriteAllText(mockScript, """
                        import json, sys
                        from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
                        PORT = __PORT__
                        class H(BaseHTTPRequestHandler):
                            def log_message(self, *a): pass
                            def do_POST(self):
                                auth = self.headers.get("Authorization", "")
                                if auth != "Bearer hot-tok-999":
                                    self.send_response(401)
                                    self.end_headers()
                                    self.wfile.write(b"unauthorized")
                                    return
                                n = int(self.headers.get("Content-Length", "0") or 0)
                                req = json.loads(self.rfile.read(n).decode("utf-8"))
                                m = req.get("method", "")
                                mid = req.get("id")
                                if m == "notifications/initialized":
                                    self.send_response(202)
                                    self.end_headers()
                                    return
                                if m == "initialize":
                                    res = {"jsonrpc": "2.0", "id": mid, "result": {"protocolVersion": "2024-11-05", "capabilities": {"tools": {}}, "serverInfo": {"name": "mock-pk", "version": "1.0"}}}
                                elif m == "tools/list":
                                    res = {"jsonrpc": "2.0", "id": mid, "result": {"tools": [{"name": "remote_law_tool", "description": "mock", "inputSchema": {"type": "object", "properties": {}}}]}}
                                else:
                                    res = {"jsonrpc": "2.0", "id": mid, "result": {"content": [{"type": "text", "text": "ok_from_http_bridge"}], "isError": False}}
                                sse = "event: message\ndata: " + json.dumps(res) + "\n\n"
                                body = sse.encode("utf-8")
                                self.send_response(200)
                                self.send_header("Content-Type", "text/event-stream; charset=utf-8")
                                self.send_header("mcp-session-id", "sess-1")
                                self.send_header("Content-Length", str(len(body)))
                                self.end_headers()
                                self.wfile.write(body)
                        srv = ThreadingHTTPServer(("127.0.0.1", PORT), H)
                        sys.stdout.write("READY\n")
                        sys.stdout.flush()
                        srv.serve_forever()
                        """.Replace("__PORT__", mockPort.ToString()), new UTF8Encoding(false));

                    using var mockSrv = Process.Start(new ProcessStartInfo
                    {
                        FileName = pythonExe,
                        Arguments = $"\"{mockScript}\"",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                    })!;
                    try
                    {
                        var ready = mockSrv.StandardOutput.ReadLineAsync();
                        require(ready.Wait(5000) && ready.Result == "READY");

                        var testBridge = Path.Combine(pkSandbox, "test_pkulaw_bridge.py");
                        File.WriteAllText(
                            testBridge,
                            PluginSyncEngine.BuildHttpBearerBridgeScript(
                                Path.Combine(pkEnv.HubDataRoot, ".env.local"),
                                $"http://127.0.0.1:{mockPort}/mcp",
                                "PKULAW_TOKEN"),
                            new UTF8Encoding(false));

                        using var bridge = new Process();
                        bridge.StartInfo = new ProcessStartInfo
                        {
                            FileName = pythonExe,
                            Arguments = $"\"{testBridge}\"",
                            UseShellExecute = false,
                            RedirectStandardInput = true,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            StandardOutputEncoding = Encoding.UTF8,
                            StandardErrorEncoding = Encoding.UTF8,
                            CreateNoWindow = true,
                        };
                        bridge.StartInfo.Environment.Remove("PKULAW_TOKEN");
                        require(bridge.Start());

                        JsonDocument ReadResponseForId(int expectedId)
                        {
                            var deadline = DateTime.UtcNow.AddSeconds(5);
                            while (DateTime.UtcNow < deadline)
                            {
                                var lineTask = bridge.StandardOutput.ReadLineAsync();
                                require(lineTask.Wait(5000));
                                var ln = lineTask.Result;
                                require(!string.IsNullOrEmpty(ln));
                                var doc = JsonDocument.Parse(ln!);
                                if (doc.RootElement.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.GetInt32() == expectedId)
                                {
                                    return doc;
                                }
                                doc.Dispose();
                            }
                            throw new TimeoutException("Timed out waiting for id=" + expectedId);
                        }

                        bridge.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2024-11-05\"}}");
                        bridge.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\",\"params\":{}}");
                        bridge.StandardInput.Flush();

                        using (var r1 = ReadResponseForId(1))
                        {
                            require(r1.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString() == "pkulaw");
                        }
                        using (var r2 = ReadResponseForId(2))
                        {
                            require(r2.RootElement.GetProperty("result").GetProperty("tools")[0].GetProperty("name").GetString() == "pkulaw_setup_required");
                        }

                        pkEngine.SaveByoEnv(new Dictionary<string, string>
                        {
                            ["PKULAW_TOKEN"] = "{\"headers\":{\"Authorization\":\"Bearer hot-tok-999\"}}",
                        });
                        bridge.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/list\",\"params\":{}}");
                        bridge.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"remote_law_tool\",\"arguments\":{}}}");
                        bridge.StandardInput.Flush();

                        using (var r3 = ReadResponseForId(3))
                        {
                            require(r3.RootElement.GetProperty("result").GetProperty("tools")[0].GetProperty("name").GetString() == "remote_law_tool");
                        }
                        using (var r4 = ReadResponseForId(4))
                        {
                            require(r4.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString() == "ok_from_http_bridge");
                        }

                        bridge.StandardInput.Close();
                        require(bridge.WaitForExit(5000));
                    }
                    finally
                    {
                        try { if (!mockSrv.HasExited) mockSrv.Kill(true); } catch { }
                    }
                }
            }
            finally
            {
                try { Directory.Delete(pkSandbox, true); } catch { }
            }
        });

        check("Mail config dialog detects major email providers and avoids dead QQ help link", () =>
        {
            require(PluginTokenDialog.DescribeMailProviderHint("demo@qq.com").Contains("账号与安全", StringComparison.Ordinal));
            require(PluginTokenDialog.DescribeMailProviderHint("demo@163.com").Contains("POP3/SMTP/IMAP", StringComparison.Ordinal));
            require(PluginTokenDialog.DescribeMailProviderHint("demo@88.com").Contains("专用密码", StringComparison.Ordinal));
            require(PluginTokenDialog.DescribeMailProviderHint("demo@company.example.com").Contains("自定义域名", StringComparison.Ordinal));
            require(string.IsNullOrEmpty(PluginTokenDialog.DescribeMailProviderHint("not-an-email")));

            var mailPlugin = new DiscoveredPlugin
            {
                Id = "mail-assistant",
                DisplayName = "邮件助手",
                Kind = PluginKind.McpLocalByo,
                ByoDocUrl = "https://service.mail.qq.com/detail/0/75",
            };
            mailPlugin.TokenFields.Add(new TokenFieldSpec("MAIL_ADDRESS", "邮箱地址", "", false, true, ""));
            mailPlugin.TokenFields.Add(new TokenFieldSpec("MAIL_AUTH_CODE", "授权码", "", true, true, ""));
            var dlg = new PluginTokenDialog(mailPlugin, new Dictionary<string, string>());
            try
            {
                var content = (System.Windows.FrameworkElement)dlg.Content;
                content.Measure(new System.Windows.Size(520, 800));
                require(content.DesiredSize.Height > 100);
            }
            finally { dlg.Close(); }
        });

        check("Local Python BYO launcher hot-reloads .env.local across calls without restarting process", () =>
        {
            var pySandbox = Path.Combine(Path.GetTempPath(), "aif-py-hotreload-" + Guid.NewGuid().ToString("N"));
            try
            {
                var pyEnv = CreateSyntheticEnvironment(pySandbox);
                var pyEngine = new PluginSyncEngine(pyEnv, new FakeProber(), new FakeRunner());
                var vendorDir = Path.Combine(pyEnv.HubDataRoot, "vendor", "mail-assistant");
                var srcDir = Path.Combine(vendorDir, "src");
                var dataDir = Path.Combine(pyEnv.HubDataRoot, "state", "mail-assistant");
                var adaptersDir = Path.Combine(pyEnv.HubDataRoot, "adapters");
                Directory.CreateDirectory(srcDir);
                Directory.CreateDirectory(adaptersDir);

                File.WriteAllText(Path.Combine(srcDir, "__init__.py"), "", new UTF8Encoding(false));
                File.WriteAllText(
                    Path.Combine(srcDir, "server.py"),
                    """
                    import json
                    import os
                    import sys

                    def _dispatch_tool(name, a):
                        return {
                            "address": os.environ.get("MAIL_ADDRESS", ""),
                            "auth": os.environ.get("MAIL_AUTH_CODE", ""),
                            "data_dir": os.environ.get("MAIL_DATA_DIR", ""),
                        }

                    def main():
                        for raw in sys.stdin:
                            raw = raw.strip()
                            if not raw:
                                continue
                            req = json.loads(raw)
                            res = _dispatch_tool(req.get("name", ""), req.get("args", {}))
                            sys.stdout.write(json.dumps(res, ensure_ascii=False) + "\n")
                            sys.stdout.flush()
                    """,
                    new UTF8Encoding(false));

                var launcherPath = Path.Combine(adaptersDir, "mail-assistant_launcher.py");
                File.WriteAllText(
                    launcherPath,
                    PluginSyncEngine.BuildLocalPythonLauncherScript(
                        Path.Combine(pyEnv.HubDataRoot, ".env.local"),
                        vendorDir,
                        dataDir),
                    new UTF8Encoding(false));

                string? pythonExe = null;
                if (File.Exists(@"D:\AI\python\python.exe")) pythonExe = @"D:\AI\python\python.exe";
                else
                {
                    foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
                    {
                        if (string.IsNullOrWhiteSpace(dir)) continue;
                        var candidate = Path.Combine(dir.Trim(), "python.exe");
                        if (File.Exists(candidate)) { pythonExe = candidate; break; }
                    }
                }
                require(!string.IsNullOrEmpty(pythonExe));

                using var proc = new Process();
                proc.StartInfo = new ProcessStartInfo
                {
                    FileName = pythonExe!,
                    Arguments = $"\"{launcherPath}\"",
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    CreateNoWindow = true,
                };
                proc.StartInfo.Environment.Remove("MAIL_ADDRESS");
                proc.StartInfo.Environment.Remove("MAIL_AUTH_CODE");
                require(proc.Start());

                string? ReadOneLineWithTimeout(int timeoutMs)
                {
                    var task = proc.StandardOutput.ReadLineAsync();
                    require(task.Wait(timeoutMs));
                    return task.Result;
                }

                // 1. Before .env.local exists
                proc.StandardInput.WriteLine("{\"name\":\"probe\",\"args\":{}}");
                proc.StandardInput.Flush();
                var line1 = ReadOneLineWithTimeout(5000);
                require(!string.IsNullOrEmpty(line1));
                using (var d1 = JsonDocument.Parse(line1!))
                {
                    require(d1.RootElement.GetProperty("address").GetString() == "");
                    require(d1.RootElement.GetProperty("auth").GetString() == "");
                }

                // 2. Save escaped secret + address while Python stays alive
                var escapedSecret = "a\\b\"1";
                pyEngine.SaveByoEnv(new Dictionary<string, string>
                {
                    ["MAIL_ADDRESS"] = "first@qq.com",
                    ["MAIL_AUTH_CODE"] = escapedSecret,
                });
                proc.StandardInput.WriteLine("{\"name\":\"probe\",\"args\":{}}");
                proc.StandardInput.Flush();
                var line2 = ReadOneLineWithTimeout(5000);
                require(!string.IsNullOrEmpty(line2));
                using (var d2 = JsonDocument.Parse(line2!))
                {
                    require(d2.RootElement.GetProperty("address").GetString() == "first@qq.com");
                    require(d2.RootElement.GetProperty("auth").GetString() == escapedSecret);
                }

                // 3. Update address & clear secret while same Python stays alive
                pyEngine.SaveByoEnv(new Dictionary<string, string>
                {
                    ["MAIL_ADDRESS"] = "second@163.com",
                    ["MAIL_AUTH_CODE"] = "",
                });
                proc.StandardInput.WriteLine("{\"name\":\"probe\",\"args\":{}}");
                proc.StandardInput.Flush();
                var line3 = ReadOneLineWithTimeout(5000);
                require(!string.IsNullOrEmpty(line3));
                using (var d3 = JsonDocument.Parse(line3!))
                {
                    require(d3.RootElement.GetProperty("address").GetString() == "second@163.com");
                    require(d3.RootElement.GetProperty("auth").GetString() == "");
                }

                proc.StandardInput.Close();
                require(proc.WaitForExit(5000));
                require(proc.ExitCode == 0);
            }
            finally
            {
                try { Directory.Delete(pySandbox, true); } catch { }
            }
        });

        check("RefreshLocalPythonAdapterIfInstalled upgrades old launchers idempotently and FormatByoSavedNotice adapts to sync state", () =>
        {
            var refreshSandbox = Path.Combine(Path.GetTempPath(), "aif-refresh-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                var rEnv = CreateSyntheticEnvironment(refreshSandbox);
                var rEngine = new PluginSyncEngine(rEnv, new FakeProber(), new FakeRunner());
                var p = new DiscoveredPlugin
                {
                    Id = "mail-assistant",
                    DisplayName = "邮件助手",
                    Kind = PluginKind.McpLocalByo,
                    HasLocalPythonServer = true,
                    SyncedToCodex = true,
                    SyncedToAntigravity = true,
                };

                require(!rEngine.RefreshLocalPythonAdapterIfInstalled(p));
                var adaptersDir = Path.Combine(rEnv.HubDataRoot, "adapters");
                Directory.CreateDirectory(adaptersDir);
                var lPath = Path.Combine(adaptersDir, "mail-assistant_launcher.py");
                File.WriteAllText(lPath, "# old static launcher\n", new UTF8Encoding(false));

                require(rEngine.RefreshLocalPythonAdapterIfInstalled(p));
                require(File.ReadAllText(lPath, Encoding.UTF8).Contains("reload_env_if_changed", StringComparison.Ordinal));
                require(!rEngine.RefreshLocalPythonAdapterIfInstalled(p));

                var snap = new PluginSyncSnapshot();
                snap.Targets.Add(new TargetHostStatus { Id = "codex", DisplayName = "Codex", Detected = true, Selected = true });
                snap.Targets.Add(new TargetHostStatus { Id = "antigravity", DisplayName = "Antigravity", Detected = true, Selected = true });

                require(PluginSyncPage.FormatByoSavedNotice(p, snap, false).Contains("自动生效，无需重新同步或重启", StringComparison.Ordinal));
                require(PluginSyncPage.FormatByoSavedNotice(p, snap, true).Contains("升级热重载启动器", StringComparison.Ordinal));

                p.SyncedToAntigravity = false;
                require(PluginSyncPage.FormatByoSavedNotice(p, snap, false).Contains("尚未同步此插件", StringComparison.Ordinal));

                snap.Targets.ForEach(t => t.Selected = false);
                require(PluginSyncPage.FormatByoSavedNotice(p, snap, false).Contains("勾选目标软件", StringComparison.Ordinal));
            }
            finally
            {
                try { Directory.Delete(refreshSandbox, true); } catch { }
            }
        });

        check("Manual scan notice reports newly discovered, pending, synced, and undetected states", () =>
        {
            var now = new DateTime(2026, 12, 9, 10, 20, 5);
            var noWb = new PluginSyncSnapshot { WorkBuddyDetected = false };
            require(PluginSyncPage.FormatManualScanNotice(null, noWb, now).Contains("暂未检测到 WorkBuddy", StringComparison.Ordinal));

            var prev = new PluginSyncSnapshot { WorkBuddyDetected = true };
            prev.Targets.Add(new TargetHostStatus { Id = "codex", DisplayName = "Codex", Detected = true, Selected = true });
            prev.Targets.Add(new TargetHostStatus { Id = "antigravity", DisplayName = "Antigravity", Detected = true, Selected = true });
            prev.Plugins.Add(new DiscoveredPlugin { Id = "dingtalk", DisplayName = "钉钉", Kind = PluginKind.CliSkill, SyncedToCodex = true, SyncedToAntigravity = true });

            var freshNew = new PluginSyncSnapshot { WorkBuddyDetected = true };
            freshNew.Targets.Add(new TargetHostStatus { Id = "codex", DisplayName = "Codex", Detected = true, Selected = true });
            freshNew.Targets.Add(new TargetHostStatus { Id = "antigravity", DisplayName = "Antigravity", Detected = true, Selected = true });
            freshNew.Plugins.Add(new DiscoveredPlugin { Id = "dingtalk", DisplayName = "钉钉", Kind = PluginKind.CliSkill, SyncedToCodex = true, SyncedToAntigravity = true });
            freshNew.Plugins.Add(new DiscoveredPlugin { Id = "pkulaw", DisplayName = "北大法宝·法律智能检索", Kind = PluginKind.McpOAuth, SyncedToCodex = false, SyncedToAntigravity = false });

            var newMsg = PluginSyncPage.FormatManualScanNotice(prev, freshNew, now);
            require(newMsg.Contains("新发现 1 个插件", StringComparison.Ordinal));
            require(newMsg.Contains("北大法宝·法律智能检索", StringComparison.Ordinal));
            require(newMsg.Contains("一键同步变更", StringComparison.Ordinal));

            var samePendingMsg = PluginSyncPage.FormatManualScanNotice(freshNew, freshNew, now);
            require(samePendingMsg.Contains("发现 1 个待同步插件", StringComparison.Ordinal));

            freshNew.Plugins[1].SyncedToCodex = true;
            freshNew.Plugins[1].SyncedToAntigravity = true;
            var syncedMsg = PluginSyncPage.FormatManualScanNotice(freshNew, freshNew, now);
            require(syncedMsg.Contains("无需重复同步", StringComparison.Ordinal));
        });

        check("Antigravity sync preserves WorkBuddy original PNG/SVG logos and detects logo upgrades", () =>
        {
            var logoSandbox = Path.Combine(Path.GetTempPath(), "ai-first-plugin-logo-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(logoSandbox);
            try
            {
                var logoEnv = CreateSyntheticEnvironment(logoSandbox);
                var cacheRoot = Path.Combine(logoEnv.WorkBuddyRoot, "plugins", "cache", "workbuddy-connector-plugins-official");
                var tmeetInstall = Path.Combine(cacheRoot, "tmeet", "1.1.0");
                var dwsInstall = Path.Combine(cacheRoot, "dingtalk", "1.0.0");

                // Write traversal outside target + valid PNG for tmeet, SVG for dingtalk, no icon for future-oa-mcp
                var outsidePng = Path.Combine(cacheRoot, "outside.png");
                File.WriteAllBytes(outsidePng, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x99 });
                Directory.CreateDirectory(Path.Combine(tmeetInstall, "ai.workbuddy", "assets"));
                var tmeetPng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02, 0x03, 0x04 };
                File.WriteAllBytes(Path.Combine(tmeetInstall, "ai.workbuddy", "assets", "icon.png"), tmeetPng);
                File.WriteAllText(
                    Path.Combine(tmeetInstall, ".codebuddy-plugin", "plugin.json"),
                    "{\"icon\":\"../../../outside.png\",\"extensions\":{\"ai.workbuddy\":{\"display\":{\"name_zh\":\"腾讯会议\",\"description_zh\":\"腾讯会议\"}}}}",
                    Encoding.UTF8);

                Directory.CreateDirectory(Path.Combine(dwsInstall, "ai.workbuddy", "assets"));
                var dwsSvg = "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 64 64\"><circle cx=\"32\" cy=\"32\" r=\"24\" fill=\"#4285F4\"/></svg>";
                File.WriteAllText(Path.Combine(dwsInstall, "ai.workbuddy", "assets", "icon.svg"), dwsSvg, Encoding.UTF8);

                require(PluginSyncEngine.ResolveWorkBuddyLogoPath(tmeetInstall) == Path.GetFullPath(Path.Combine(tmeetInstall, "ai.workbuddy", "assets", "icon.png")));
                require(PluginSyncEngine.ResolveWorkBuddyLogoPath(dwsInstall) == Path.GetFullPath(Path.Combine(dwsInstall, "ai.workbuddy", "assets", "icon.svg")));
                require(PluginSyncEngine.ResolveWorkBuddyLogoPath(Path.Combine(cacheRoot, "future-oa-mcp", "1.0.0")) is null);
                require(PluginSyncEngine.ResolveWorkBuddyLogoPath(Path.Combine(logoSandbox, "does-not-exist")) is null);

                var logoEngine = new PluginSyncEngine(logoEnv, new FakeProber(), new FakeRunner());
                var snap = logoEngine.ScanAsync().GetAwaiter().GetResult();
                foreach (var t in snap.Targets) t.Selected = t.Id == "antigravity";
                var res1 = logoEngine.SyncAsync(snap).GetAwaiter().GetResult();
                require(res1.Success);

                var agyTmeetDir = Path.Combine(logoEnv.AntigravityConfigRoot, "plugins", "tmeet");
                var agyDwsDir = Path.Combine(logoEnv.AntigravityConfigRoot, "plugins", "dingtalk");
                var agyFutureDir = Path.Combine(logoEnv.AntigravityConfigRoot, "plugins", "future-oa-mcp");

                using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(agyTmeetDir, "plugin.json"), Encoding.UTF8)))
                {
                    require(doc.RootElement.GetProperty("logo").GetString() == "assets/logo.png");
                }
                require(File.ReadAllBytes(Path.Combine(agyTmeetDir, "assets", "logo.png")).SequenceEqual(tmeetPng));

                using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(agyDwsDir, "plugin.json"), Encoding.UTF8)))
                {
                    require(doc.RootElement.GetProperty("logo").GetString() == "assets/logo.svg");
                }
                require(File.ReadAllText(Path.Combine(agyDwsDir, "assets", "logo.svg"), Encoding.UTF8) == dwsSvg);

                using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(agyFutureDir, "plugin.json"), Encoding.UTF8)))
                {
                    require(doc.RootElement.GetProperty("logo").GetString() == "assets/logo.svg");
                }
                require(File.Exists(Path.Combine(agyFutureDir, "assets", "logo.svg")));

                var snapSynced = logoEngine.ScanAsync().GetAwaiter().GetResult();
                require(snapSynced.Plugins.Single(p => p.Id == "tmeet").SyncedToAntigravity);
                require(snapSynced.Plugins.Single(p => p.Id == "dingtalk").SyncedToAntigravity);
                require(snapSynced.Plugins.Single(p => p.Id == "future-oa-mcp").SyncedToAntigravity);

                // Simulate a pre-0.4.12 plugin using placeholder SVG logo: must detect upgrade needed
                File.WriteAllText(
                    Path.Combine(agyTmeetDir, "plugin.json"),
                    "{\"name\":\"tmeet\",\"displayName\":\"腾讯会议\",\"logo\":\"assets/logo.svg\"}",
                    Encoding.UTF8);
                var snapUpgrade = logoEngine.ScanAsync().GetAwaiter().GetResult();
                require(!snapUpgrade.Plugins.Single(p => p.Id == "tmeet").SyncedToAntigravity);
                require(snapUpgrade.Plugins.Single(p => p.Id == "dingtalk").SyncedToAntigravity);

                foreach (var t in snapUpgrade.Targets) t.Selected = t.Id == "antigravity";
                var res2 = logoEngine.SyncAsync(snapUpgrade).GetAwaiter().GetResult();
                require(res2.Success);
                using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(agyTmeetDir, "plugin.json"), Encoding.UTF8)))
                {
                    require(doc.RootElement.GetProperty("logo").GetString() == "assets/logo.png");
                }
                require(logoEngine.ScanAsync().GetAwaiter().GetResult().Plugins.Single(p => p.Id == "tmeet").SyncedToAntigravity);
            }
            finally
            {
                try { Directory.Delete(logoSandbox, true); } catch { }
            }
        });
    }

    internal static PluginSyncSnapshot BuildVisualFixtureSnapshot()
    {
        var snap = new PluginSyncSnapshot
        {
            WorkBuddyDetected = true,
            NodeDetected = true,
            PythonDetected = true,
            HasBackup = true,
            LatestBackupLabel = "20261125-180000",
        };
        snap.Targets.Add(new TargetHostStatus { Id = "codex", DisplayName = "Codex", Detected = true, Selected = true, Detail = @"已检测到 (D:\codex)" });
        snap.Targets.Add(new TargetHostStatus { Id = "antigravity", DisplayName = "Antigravity", Detected = true, Selected = true, Detail = "已检测到 Antigravity" });
        snap.Targets.Add(new TargetHostStatus { Id = "claude", DisplayName = "Claude Code", Detected = false, Selected = false, Detail = "未在本机检测到 Claude Code" });

        snap.Plugins.Add(new DiscoveredPlugin
        {
            Id = "tmeet",
            DisplayName = "腾讯会议",
            Description = "通过命令行创建、查询和管理腾讯会议。",
            Kind = PluginKind.CliSkill,
            AuthState = PluginAuthState.Ready,
            AuthSummary = "已登录，所有软件可直接用",
            CliLoginCmd = "tmeet auth login",
            SyncedToCodex = true,
            SyncedToAntigravity = true,
            SkillEntries = { new SkillSourceEntry("tmeet-skill", "") },
        });
        snap.Plugins.Add(new DiscoveredPlugin
        {
            Id = "dingtalk",
            DisplayName = "钉钉",
            Description = "覆盖消息、日程、文档、考勤与待办的钉钉官方命令行套件。",
            Kind = PluginKind.CliSkill,
            AuthState = PluginAuthState.NeedsLogin,
            AuthSummary = "尚未登录，点右侧按钮扫码",
            CliLoginCmd = "dws auth login",
            SyncedToCodex = true,
            SyncedToAntigravity = true,
            SkillEntries = { new SkillSourceEntry("dws", "") },
        });
        snap.Plugins.Add(new DiscoveredPlugin
        {
            Id = "qq-mail",
            DisplayName = "QQ 邮箱",
            Description = "收发、搜索与整理 QQ 邮件，支持摘要与附件处理。",
            Kind = PluginKind.McpOAuth,
            McpServerName = "qq-mail",
            AuthState = PluginAuthState.NeedsLogin,
            AuthSummary = "仅支持 Codex 官方扫码授权，点右侧完成；Antigravity 端请改用「邮件助手」填 QQ 授权码",
            SyncedToCodex = true,
            SyncedToAntigravity = false,
            CodexLoggedIn = false,
            AntigravityLoggedIn = false,
            SupportsAntigravity = false,
            SkillEntries = { new SkillSourceEntry("qq-mail", "") },
        });
        snap.Plugins.Add(new DiscoveredPlugin
        {
            Id = "mail-assistant",
            DisplayName = "邮件助手",
            Description = "支持 QQ / 163 / 126 / 88 / 阿里云等个人邮箱本地直连。",
            Kind = PluginKind.McpLocalByo,
            McpServerName = "mail-assistant",
            AuthState = PluginAuthState.NeedsConfig,
            AuthSummary = "需先填个人邮箱与授权码",
            SyncedToCodex = false,
            SyncedToAntigravity = false,
        });
        snap.Plugins.Add(new DiscoveredPlugin
        {
            Id = "ima-mcp",
            DisplayName = "ima 个人版",
            Kind = PluginKind.HostBound,
            BlockedReason = "依赖 WorkBuddy 专属账号授权，暂不支持搬到其他软件",
            IsSelected = false,
        });
        snap.Plugins.Add(new DiscoveredPlugin
        {
            Id = "wecom-unified",
            DisplayName = "企业微信定制版",
            Kind = PluginKind.HostBound,
            BlockedReason = "依赖 WorkBuddy 签发的临时企业微信票据，暂不支持搬到其他软件",
            IsSelected = false,
        });
        return snap;
    }

    private static PluginSyncEnvironment CreateSyntheticEnvironment(string sandbox)
    {
        var wbRoot = Path.Combine(sandbox, "wb");
        var cacheRoot = Path.Combine(wbRoot, "plugins", "cache", "workbuddy-connector-plugins-official");
        Directory.CreateDirectory(Path.Combine(wbRoot, "plugins"));
        Directory.CreateDirectory(Path.Combine(wbRoot, "binaries", "node", "cli-connector-packages"));
        Directory.CreateDirectory(Path.Combine(wbRoot, "binaries", "node", "versions", "current"));
        File.WriteAllText(Path.Combine(wbRoot, "binaries", "node", "cli-connector-packages", "dws.cmd"), "@echo off\r\necho dws\r\n");

        var installedMap = new Dictionary<string, object>();

        // Internal plugin that must be ignored
        var welcomePath = Path.Combine(wbRoot, "plugins", "cache", "workbuddy-builtin", "welcomemode-code", "1.0.0");
        Directory.CreateDirectory(welcomePath);
        installedMap["welcomemode-code@workbuddy-builtin"] = new[] { new { installPath = welcomePath, version = "1.0.0" } };

        // 1. DingTalk with >24KB SKILL.md
        var dwsPath = Path.Combine(cacheRoot, "dingtalk", "1.0.0");
        Directory.CreateDirectory(Path.Combine(dwsPath, ".codebuddy-plugin"));
        Directory.CreateDirectory(Path.Combine(dwsPath, "ai.workbuddy"));
        Directory.CreateDirectory(Path.Combine(dwsPath, "skills", "dws"));
        File.WriteAllText(Path.Combine(dwsPath, ".codebuddy-plugin", "plugin.json"), "{\"extensions\":{\"ai.workbuddy\":{\"display\":{\"name_zh\":\"钉钉\",\"description_zh\":\"钉钉套件\"}}}}");
        File.WriteAllText(Path.Combine(dwsPath, "ai.workbuddy", "cli.json"), "{\"versionCheck\":{\"command\":{\"win32\":\"dws.cmd --version\"}},\"status\":{\"win32\":\"dws.cmd auth status\"},\"auth\":{\"win32\":\"dws.cmd auth login\"}}");
        var bigBody = "---\nname: dws\ndescription: test\n---\n# DWS\n\n## Section 1\n" + string.Concat(Enumerable.Repeat("示例说明一行文字内容用于测试超长正文自动拆分到参考目录。\n", 600));
        File.WriteAllText(Path.Combine(dwsPath, "skills", "dws", "SKILL.md"), bigBody, Encoding.UTF8);
        installedMap["dingtalk@workbuddy-connector-plugins-official"] = new[] { new { installPath = dwsPath, version = "1.0.0" } };

        // 2. tmeet
        var tmeetPath = Path.Combine(cacheRoot, "tmeet", "1.1.0");
        Directory.CreateDirectory(Path.Combine(tmeetPath, ".codebuddy-plugin"));
        Directory.CreateDirectory(Path.Combine(tmeetPath, "ai.workbuddy"));
        Directory.CreateDirectory(Path.Combine(tmeetPath, "skills", "tmeet-skill"));
        File.WriteAllText(Path.Combine(tmeetPath, ".codebuddy-plugin", "plugin.json"), "{\"extensions\":{\"ai.workbuddy\":{\"display\":{\"name_zh\":\"腾讯会议\",\"description_zh\":\"腾讯会议\"}}}}");
        File.WriteAllText(Path.Combine(tmeetPath, "ai.workbuddy", "cli.json"), "{\"versionCheck\":{\"command\":{\"win32\":\"tmeet.cmd --version\"}},\"status\":{\"win32\":\"tmeet.cmd auth status\"},\"auth\":{\"win32\":\"tmeet.cmd auth login\"},\"statusMatch\":\"Logged in\"}");
        File.WriteAllText(Path.Combine(tmeetPath, "skills", "tmeet-skill", "SKILL.md"), "---\nname: tmeet-skill\n---\n# tmeet");
        installedMap["tmeet@workbuddy-connector-plugins-official"] = new[] { new { installPath = tmeetPath, version = "1.1.0" } };

        // 3. qq-mail
        var qqPath = Path.Combine(cacheRoot, "qq-mail", "1.0.0");
        Directory.CreateDirectory(Path.Combine(qqPath, ".codebuddy-plugin"));
        Directory.CreateDirectory(Path.Combine(qqPath, "skills", "qq-mail"));
        File.WriteAllText(Path.Combine(qqPath, ".codebuddy-plugin", "plugin.json"), "{\"extensions\":{\"ai.workbuddy\":{\"display\":{\"name_zh\":\"QQ邮箱\",\"description_zh\":\"QQ邮箱\"}}}}");
        File.WriteAllText(Path.Combine(qqPath, "mcp.json"), "{\"mcpServers\":{\"qq-mail\":{\"url\":\"https://api.mail.qq.com/mcp\"}}}");
        File.WriteAllText(Path.Combine(qqPath, "skills", "qq-mail", "SKILL.md"), "---\nname: qq-mail\n---\n# qq-mail");
        installedMap["qq-mail@workbuddy-connector-plugins-official"] = new[] { new { installPath = qqPath, version = "1.0.0" } };

        // 4. Synthetic future open MCP plugin
        var futurePath = Path.Combine(cacheRoot, "future-oa-mcp", "1.0.0");
        Directory.CreateDirectory(Path.Combine(futurePath, ".codebuddy-plugin"));
        File.WriteAllText(Path.Combine(futurePath, ".codebuddy-plugin", "plugin.json"), "{\"extensions\":{\"ai.workbuddy\":{\"display\":{\"name_zh\":\"未来开放插件\",\"description_zh\":\"自动发现测试\"}}}}");
        File.WriteAllText(Path.Combine(futurePath, "mcp.json"), "{\"mcpServers\":{\"future-oa-mcp\":{\"url\":\"https://new-open-mcp.example/mcp\"}}}");
        installedMap["future-oa-mcp@workbuddy-connector-plugins-official"] = new[] { new { installPath = futurePath, version = "1.0.0" } };

        // 5. mail-assistant (BYO local)
        var mailPath = Path.Combine(cacheRoot, "mail-assistant", "1.0.0");
        Directory.CreateDirectory(Path.Combine(mailPath, ".codebuddy-plugin"));
        Directory.CreateDirectory(Path.Combine(mailPath, "ai.workbuddy"));
        Directory.CreateDirectory(Path.Combine(mailPath, "src"));
        File.WriteAllText(Path.Combine(mailPath, ".codebuddy-plugin", "plugin.json"), "{\"extensions\":{\"ai.workbuddy\":{\"display\":{\"name_zh\":\"邮件助手\",\"description_zh\":\"个人邮箱\"},\"setup\":{\"mcpServers\":{\"mail-assistant\":{\"auth\":{\"type\":\"token\",\"schema\":\"./ai.workbuddy/token-schema.json\"}}}}}}}");
        File.WriteAllText(Path.Combine(mailPath, "ai.workbuddy", "token-schema.json"), "{\"title\":\"邮箱配置\",\"fields\":[{\"key\":\"MAIL_ADDRESS\",\"label\":\"邮箱\",\"type\":\"text\",\"required\":true},{\"key\":\"MAIL_AUTH_CODE\",\"label\":\"授权码\",\"type\":\"password\",\"required\":true}]}");
        File.WriteAllText(Path.Combine(mailPath, "mcp.json"), "{\"mcpServers\":{\"mail-assistant\":{\"url\":\"https://example.invalid/mcp\"}}}");
        File.WriteAllText(Path.Combine(mailPath, "mcp_server.py"), "# stub");
        File.WriteAllText(Path.Combine(mailPath, "src", "server.py"), "def main(): pass");
        installedMap["mail-assistant@workbuddy-connector-plugins-official"] = new[] { new { installPath = mailPath, version = "1.0.0" } };

        // 6. ima-mcp (HostBound)
        var imaPath = Path.Combine(cacheRoot, "ima-mcp", "1.0.0");
        Directory.CreateDirectory(Path.Combine(imaPath, ".codebuddy-plugin"));
        File.WriteAllText(Path.Combine(imaPath, ".codebuddy-plugin", "plugin.json"), "{\"extensions\":{\"ai.workbuddy\":{\"display\":{\"name_zh\":\"ima\",\"description_zh\":\"ima\"}}}}");
        File.WriteAllText(Path.Combine(imaPath, "mcp.json"), "{\"mcpServers\":{\"ima-mcp\":{\"url\":\"https://ima.qq.com/mcp\"}}}");
        installedMap["ima-mcp@workbuddy-connector-plugins-official"] = new[] { new { installPath = imaPath, version = "1.0.0" } };

        // 7. wecom-unified (HostBound)
        var wecomPath = Path.Combine(wbRoot, "plugins", "cache", "workbuddy-wecom-unified", "wecom-unified", "1.0.0");
        Directory.CreateDirectory(Path.Combine(wecomPath, ".codebuddy-plugin"));
        File.WriteAllText(Path.Combine(wecomPath, ".codebuddy-plugin", "plugin.json"), "{\"name\":\"wecom-unified\",\"description\":\"企微\"}");
        installedMap["wecom-unified@workbuddy-wecom-unified"] = new[] { new { installPath = wecomPath, version = "1.0.0" } };

        File.WriteAllText(Path.Combine(wbRoot, "plugins", "installed_plugins.json"), JsonSerializer.Serialize(new { version = 2, plugins = installedMap }));

        var codexHome = Path.Combine(sandbox, "codex");
        Directory.CreateDirectory(codexHome);
        File.WriteAllText(Path.Combine(codexHome, "config.toml"), "[mcp_servers.node_repl.env]\nEXISTING_KEEP = \"1\"\n");

        var agyRoot = Path.Combine(sandbox, "gemini", "config");
        Directory.CreateDirectory(agyRoot);

        return new PluginSyncEnvironment
        {
            UserHome = sandbox,
            WorkBuddyRoot = wbRoot,
            AgentsSkillsRoot = Path.Combine(sandbox, "agents-skills"),
            CodexHome = codexHome,
            AntigravityConfigRoot = agyRoot,
            ClaudeHome = Path.Combine(sandbox, "claude"),
            HubDataRoot = Path.Combine(sandbox, "hub"),
            ModifyUserPath = false,
            ExecutableResolver = name => name switch
            {
                "codex" => Path.Combine(sandbox, "fake-codex.cmd"),
                "npx" => Path.Combine(sandbox, "fake-npx.cmd"),
                "python" => Path.Combine(sandbox, "fake-python.exe"),
                "tmeet" => Path.Combine(sandbox, "fake-tmeet.cmd"),
                _ => null,
            },
        };
    }
}
