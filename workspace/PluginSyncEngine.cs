using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AIFirst.Workspace;

internal enum PluginKind
{
    CliSkill,
    McpOAuth,
    McpLocalByo,
    HostBound,
}

internal enum PluginAuthState
{
    Ready,
    NeedsLogin,
    NeedsConfig,
    NotApplicable,
    Unknown,
}

internal enum OAuthProbeStatus
{
    Supported,
    NoAuthRequired,
    HostBound,
}

internal sealed record OAuthProbeResult(OAuthProbeStatus Status, string Reason = "", bool SupportsMcpRemote = true);

internal interface IPluginOAuthProber
{
    Task<OAuthProbeResult> ProbeAsync(string url, CancellationToken cancellation);
}

internal interface IPluginCommandRunner
{
    Task<(int ExitCode, string StdOut, string StdErr)> RunAsync(
        string fileName,
        string arguments,
        int timeoutMs,
        CancellationToken cancellation);
}

internal sealed record TokenFieldSpec(
    string Key,
    string Label,
    string Description,
    bool Secret,
    bool Required,
    string Placeholder);

internal sealed record SkillSourceEntry(string Name, string SourceDirectory);

internal sealed class DiscoveredPlugin
{
    public string Id { get; init; } = "";
    public string DisplayName { get; set; } = "";
    public string Description { get; set; } = "";
    public string SourceLabel { get; set; } = "WorkBuddy";
    public string Version { get; set; } = "";
    public PluginKind Kind { get; set; }
    public bool CanSync => Kind != PluginKind.HostBound;
    public string BlockedReason { get; set; } = "";
    public string InstallPath { get; set; } = "";
    public List<SkillSourceEntry> SkillEntries { get; } = new();

    // A-class CLI fields
    public string CliBin { get; set; } = "";
    public string CliStatusCmd { get; set; } = "";
    public string CliStatusMatch { get; set; } = "";
    public string CliLoginCmd { get; set; } = "";
    public string CliWorkBuddyCmd { get; set; } = "";
    public string CliResolvedPath { get; set; } = "";

    // B/C-class MCP fields
    public string McpServerName { get; set; } = "";
    public string McpUrl { get; set; } = "";
    public bool HasLocalPythonServer { get; set; }
    public bool HasHttpBearerBridge { get; set; }
    public bool UsesPythonBridge => HasLocalPythonServer || HasHttpBearerBridge;
    public string ByoTitle { get; set; } = "";
    public string ByoDescription { get; set; } = "";
    public string ByoDocUrl { get; set; } = "";
    public List<TokenFieldSpec> TokenFields { get; } = new();

    // Runtime & sync states
    public PluginAuthState AuthState { get; set; } = PluginAuthState.Unknown;
    public string AuthSummary { get; set; } = "";
    public bool SyncedToCodex { get; set; }
    public bool SyncedToAntigravity { get; set; }
    public bool SyncedToClaude { get; set; }
    public bool CodexLoggedIn { get; set; }
    public bool AntigravityLoggedIn { get; set; }
    public bool UsesSharedOAuth { get; set; }
    public bool SupportsAntigravity { get; set; } = true;
    public string AntigravityUnsupportedReason { get; set; } = "";
    public bool IsSelected { get; set; } = true;

    public string KindLabel => Kind switch
    {
        PluginKind.CliSkill => "命令行套件",
        PluginKind.McpOAuth => "官方网页授权",
        PluginKind.McpLocalByo => HasHttpBearerBridge ? "本地 Token 直连" : "本地邮箱 / 密钥",
        PluginKind.HostBound => "仅限原软件",
        _ => "插件",
    };
}

internal sealed class TargetHostStatus
{
    public string Id { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public bool Detected { get; set; }
    public string Detail { get; set; } = "";
    public string ConfigPath { get; set; } = "";
    public bool Selected { get; set; }
}

internal sealed class PluginSyncSnapshot
{
    public bool WorkBuddyDetected { get; set; }
    public bool NodeDetected { get; set; }
    public bool PythonDetected { get; set; }
    public List<TargetHostStatus> Targets { get; } = new();
    public List<DiscoveredPlugin> Plugins { get; } = new();
    public bool HasBackup { get; set; }
    public string LatestBackupLabel { get; set; } = "";
}

internal sealed class PluginSyncResult
{
    public bool Success { get; set; }
    public int SyncedPlugins { get; set; }
    public List<string> SyncedTargets { get; } = new();
    public string BackupDir { get; set; } = "";
    public List<string> Warnings { get; } = new();
    public string Summary { get; set; } = "";
}

internal sealed class PluginSyncEnvironment
{
    public string UserHome { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public string WorkBuddyRoot { get; init; } = "";
    public string AgentsSkillsRoot { get; init; } = "";
    public string CodexHome { get; init; } = "";
    public string AntigravityConfigRoot { get; init; } = "";
    public string ClaudeHome { get; init; } = "";
    public string HubDataRoot { get; init; } = "";
    public bool ModifyUserPath { get; init; } = true;
    public Func<string, string?>? ExecutableResolver { get; init; }

    public static PluginSyncEnvironment CreateDefault()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var codexEnv = Environment.GetEnvironmentVariable("CODEX_HOME");
        var codexHome = string.IsNullOrWhiteSpace(codexEnv) ? Path.Combine(home, ".codex") : codexEnv.Trim();
        return new PluginSyncEnvironment
        {
            UserHome = home,
            WorkBuddyRoot = Path.Combine(home, ".workbuddy"),
            AgentsSkillsRoot = Path.Combine(home, ".agents", "skills"),
            CodexHome = codexHome,
            AntigravityConfigRoot = Path.Combine(home, ".gemini", "config"),
            ClaudeHome = Path.Combine(home, ".claude"),
            HubDataRoot = Path.Combine(App.UserDataRoot, "plugin-hub"),
            ModifyUserPath = true,
        };
    }

    public string ResolveExecutable(string name)
    {
        if (ExecutableResolver is not null)
        {
            return ExecutableResolver(name) ?? "";
        }
        return PluginSyncEngine.FindOnPath(name) ?? "";
    }
}

internal sealed class HttpPluginOAuthProber : IPluginOAuthProber
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(4) };
    private static readonly Dictionary<string, OAuthProbeResult> Cache = new(StringComparer.OrdinalIgnoreCase);

    public async Task<OAuthProbeResult> ProbeAsync(string url, CancellationToken cancellation)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(url, out var cached)) return cached;
        }

        OAuthProbeResult result;
        try
        {
            var uri = new Uri(url);
            var supportsMcpRemote = !IsMcpRemoteRestrictedHost(uri);
            var origin = uri.GetLeftPart(UriPartial.Authority);
            var wellKnown = origin + "/.well-known/oauth-protected-resource";
            using (var resp = await Client.GetAsync(wellKnown, cancellation).ConfigureAwait(false))
            {
                if (resp.IsSuccessStatusCode)
                {
                    var text = await resp.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
                    if (text.Contains("authorization_servers", StringComparison.OrdinalIgnoreCase))
                    {
                        var reason = supportsMcpRemote
                            ? "OAuth 2.1 metadata"
                            : "OAuth 2.1 metadata (Codex supported; server restricts mcp-remote)";
                        result = new OAuthProbeResult(OAuthProbeStatus.Supported, reason, supportsMcpRemote);
                        return Store(url, result);
                    }
                }
            }

            using var initReq = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(
                    "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{},\"clientInfo\":{\"name\":\"aifirst-probe\",\"version\":\"1.0\"}}}",
                    Encoding.UTF8,
                    "application/json"),
            };
            using var postResp = await Client.SendAsync(initReq, cancellation).ConfigureAwait(false);
            if (HasOAuthHeader(postResp.Headers))
            {
                result = new OAuthProbeResult(OAuthProbeStatus.Supported, "WWW-Authenticate discovery", supportsMcpRemote);
            }
            else if (postResp.IsSuccessStatusCode)
            {
                result = new OAuthProbeResult(OAuthProbeStatus.NoAuthRequired, "Open MCP", supportsMcpRemote);
            }
            else
            {
                result = new OAuthProbeResult(OAuthProbeStatus.HostBound, $"HTTP {(int)postResp.StatusCode} without OAuth discovery");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
        {
            result = new OAuthProbeResult(OAuthProbeStatus.HostBound, ex.Message);
        }

        return Store(url, result);
    }

    private static bool IsMcpRemoteRestrictedHost(Uri uri) =>
        uri.Host.Equals("api.mail.qq.com", StringComparison.OrdinalIgnoreCase) ||
        uri.Host.Equals("wx.mail.qq.com", StringComparison.OrdinalIgnoreCase);

    private static bool HasOAuthHeader(HttpResponseHeaders headers)
    {
        if (!headers.TryGetValues("WWW-Authenticate", out var values)) return false;
        foreach (var v in values)
        {
            if (v.Contains("resource_metadata", StringComparison.OrdinalIgnoreCase) ||
                v.Contains("Bearer", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static OAuthProbeResult Store(string url, OAuthProbeResult result)
    {
        lock (Cache) { Cache[url] = result; }
        return result;
    }
}

internal sealed class ProcessPluginCommandRunner : IPluginCommandRunner
{
    public async Task<(int ExitCode, string StdOut, string StdErr)> RunAsync(
        string fileName,
        string arguments,
        int timeoutMs,
        CancellationToken cancellation)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            },
        };
        process.Start();
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellation);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellation);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeoutCts.CancelAfter(timeoutMs);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            return (-1, await SafeRead(stdoutTask), "Command timed out");
        }
        return (process.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }

    private static async Task<string> SafeRead(Task<string> task)
    {
        try { return await task.ConfigureAwait(false); }
        catch { return ""; }
    }
}

internal sealed class PluginSyncEngine
{
    private static readonly HashSet<string> IgnoredDirNames = new(StringComparer.OrdinalIgnoreCase) { "__pycache__", ".in_use", "__MACOSX", ".git", "node_modules" };
    private static readonly HashSet<string> IgnoredFileNames = new(StringComparer.OrdinalIgnoreCase) { ".orphaned_at", ".DS_Store" };

    private static readonly HashSet<string> InternalPluginNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "prompt-common", "subscription-gate", "ardot", "mcp-miora", "mcp-ardot-mcp-app",
        "tencent-docs-plugin", "tencent-xmind", "weixinpay", "wecom-a2a-auth",
        "workbuddy-creative", "workbuddy-docx", "workbuddy-pptx", "workbuddy-sheetagent",
        "find-skills", "playwright-cli", "document-skills", "agent-sdk-dev",
        "codebuddy-chat-web", "finance-data", "modern-webapp",
    };

    private static readonly string[] InternalPrefixes =
    {
        "welcomemode-", "interactionmode-", "skill-",
    };

    private readonly PluginSyncEnvironment env;
    private readonly IPluginOAuthProber prober;
    private readonly IPluginCommandRunner runner;

    public PluginSyncEngine() : this(PluginSyncEnvironment.CreateDefault(), new HttpPluginOAuthProber(), new ProcessPluginCommandRunner()) { }

    internal PluginSyncEngine(PluginSyncEnvironment env, IPluginOAuthProber prober, IPluginCommandRunner runner)
    {
        this.env = env;
        this.prober = prober;
        this.runner = runner;
    }

    internal PluginSyncEnvironment EnvironmentConfig => env;

    public async Task<PluginSyncSnapshot> ScanAsync(CancellationToken cancellation = default)
    {
        var snapshot = new PluginSyncSnapshot();
        var installedJson = Path.Combine(env.WorkBuddyRoot, "plugins", "installed_plugins.json");
        snapshot.WorkBuddyDetected = File.Exists(installedJson);
        snapshot.NodeDetected = !string.IsNullOrEmpty(ResolveNodeOrNpx("npx"));
        snapshot.PythonDetected = !string.IsNullOrEmpty(ResolvePythonExecutable());

        var codexCfgPath = Path.Combine(env.CodexHome, "config.toml");
        var codexDetected = Directory.Exists(env.CodexHome) || !string.IsNullOrEmpty(env.ResolveExecutable("codex"));
        var agyConfigExists = Directory.Exists(env.AntigravityConfigRoot) || !string.IsNullOrEmpty(env.ResolveExecutable("agy"));
        var claudeDetected = Directory.Exists(env.ClaudeHome) || File.Exists(Path.Combine(env.UserHome, ".claude.json")) || !string.IsNullOrEmpty(env.ResolveExecutable("claude"));

        snapshot.Targets.Add(new TargetHostStatus
        {
            Id = "codex",
            DisplayName = "Codex",
            Detected = codexDetected,
            Selected = codexDetected,
            ConfigPath = codexCfgPath,
            Detail = codexDetected ? $"已检测到 ({env.CodexHome})" : "未在本机检测到 Codex",
        });
        snapshot.Targets.Add(new TargetHostStatus
        {
            Id = "antigravity",
            DisplayName = "Antigravity",
            Detected = agyConfigExists,
            Selected = agyConfigExists,
            Detail = agyConfigExists ? "已检测到 Antigravity" : "未在本机检测到 Antigravity",
            ConfigPath = Path.Combine(env.AntigravityConfigRoot, "plugins"),
        });
        snapshot.Targets.Add(new TargetHostStatus
        {
            Id = "claude",
            DisplayName = "Claude Code",
            Detected = claudeDetected,
            Selected = false,
            ConfigPath = Path.Combine(env.UserHome, ".claude.json"),
            Detail = claudeDetected ? "已检测到 Claude Code（可选）" : "未在本机检测到 Claude Code",
        });

        var codexBin = env.ResolveExecutable("codex");
        var codexMcpListTask = (codexDetected && !string.IsNullOrEmpty(codexBin))
            ? runner.RunAsync(codexBin, "mcp list", 8000, cancellation)
            : Task.FromResult((0, "", ""));

        var codexConfiguredMcps = ParseCodexMcpNames(codexCfgPath);
        var claudeConfiguredMcps = ParseClaudeMcps(Path.Combine(env.UserHome, ".claude.json"));
        var envValues = ReadByoEnv();

        if (snapshot.WorkBuddyDetected)
        {
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(installedJson, cancellation).ConfigureAwait(false));
            if (doc.RootElement.TryGetProperty("plugins", out var pluginsObj) && pluginsObj.ValueKind == JsonValueKind.Object)
            {
                // WorkBuddy upgraded its marketplace namespace (@workbuddy-connector-plugins-official -> @workbuddy-plugins-official)
                // leaving two keys per plugin; collapse by shortId and prefer the newest installation entry.
                var bestByShortId = new Dictionary<string, (string Key, string InstallPath, string Version, DateTimeOffset Updated, int Rank)>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in pluginsObj.EnumerateObject())
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (ShouldSkipInternalPlugin(prop.Name)) continue;
                    if (prop.Value.ValueKind != JsonValueKind.Array || prop.Value.GetArrayLength() == 0) continue;

                    var atIdx = prop.Name.IndexOf('@');
                    var shortId = atIdx > 0 ? prop.Name[..atIdx] : prop.Name;
                    var namespaceName = atIdx >= 0 ? prop.Name[(atIdx + 1)..] : "";
                    var rank = namespaceName.Equals("workbuddy-plugins-official", StringComparison.OrdinalIgnoreCase) ? 2
                        : namespaceName.Equals("workbuddy-connector-plugins-official", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

                    foreach (var entry in prop.Value.EnumerateArray())
                    {
                        var installPath = entry.TryGetProperty("installPath", out var ip) ? ip.GetString() ?? "" : "";
                        var version = entry.TryGetProperty("version", out var vp) ? vp.GetString() ?? "" : "";
                        if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath)) continue;

                        var updatedRaw = entry.TryGetProperty("lastUpdated", out var lu) && lu.ValueKind == JsonValueKind.String ? lu.GetString() : null;
                        var updated = DateTimeOffset.TryParse(updatedRaw, out var parsedTime)
                            ? parsedTime.ToUniversalTime()
                            : new DateTimeOffset(Directory.GetLastWriteTimeUtc(installPath), TimeSpan.Zero);

                        if (!bestByShortId.TryGetValue(shortId, out var current)
                            || updated > current.Updated
                            || (updated == current.Updated && rank > current.Rank))
                        {
                            bestByShortId[shortId] = (prop.Name, installPath, version, updated, rank);
                        }
                    }
                }

                var seenMcpServers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var seenCliBins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in bestByShortId.Values)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var parsed = await InspectWorkBuddyPluginAsync(item.Key, item.InstallPath, item.Version, cancellation).ConfigureAwait(false);
                    if (parsed is null) continue;
                    if (!string.IsNullOrWhiteSpace(parsed.McpServerName) && !seenMcpServers.Add(parsed.McpServerName)) continue;
                    if (parsed.Kind == PluginKind.CliSkill && !string.IsNullOrWhiteSpace(parsed.CliBin) && !seenCliBins.Add(parsed.CliBin)) continue;
                    snapshot.Plugins.Add(parsed);
                }
            }
        }

        // Also discover Feishu / Lark CLI + ~/.agents/skills/lark-* if present and not already discovered
        if (!snapshot.Plugins.Any(p => p.Id.Equals("lark", StringComparison.OrdinalIgnoreCase)))
        {
            var larkPlugin = TryDiscoverLark();
            if (larkPlugin is not null) snapshot.Plugins.Add(larkPlugin);
        }

        var (_, codexMcpListText, _) = await codexMcpListTask.ConfigureAwait(false);

        // Enrich auth & sync status for every plugin concurrently
        await Task.WhenAll(snapshot.Plugins.Select(plugin =>
            EnrichPluginStatusAsync(plugin, envValues, codexConfiguredMcps, claudeConfiguredMcps, codexMcpListText, cancellation))).ConfigureAwait(false);

        snapshot.Plugins.Sort((a, b) =>
        {
            var canCmp = b.CanSync.CompareTo(a.CanSync);
            return canCmp != 0 ? canCmp : string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
        });

        var backupsRoot = Path.Combine(env.HubDataRoot, "backups");
        if (Directory.Exists(backupsRoot))
        {
            var latest = Directory.GetDirectories(backupsRoot).OrderByDescending(Path.GetFileName).FirstOrDefault();
            if (latest is not null)
            {
                snapshot.HasBackup = true;
                snapshot.LatestBackupLabel = Path.GetFileName(latest);
            }
        }

        return snapshot;
    }

    public async Task<PluginSyncResult> SyncAsync(
        PluginSyncSnapshot snapshot,
        CancellationToken cancellation = default)
    {
        var result = new PluginSyncResult();
        var selectedTargets = snapshot.Targets.Where(t => t.Selected).ToList();
        var selectedPlugins = snapshot.Plugins.Where(p => p.CanSync && p.IsSelected).ToList();
        if (selectedTargets.Count == 0)
        {
            result.Summary = "请先勾选至少一个目标软件（如 Codex 或 Antigravity）。";
            return result;
        }
        if (selectedPlugins.Count == 0)
        {
            result.Summary = "请先勾选至少一个可互通的插件。";
            return result;
        }

        Directory.CreateDirectory(env.HubDataRoot);
        var backupStamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        var backupDir = Path.Combine(env.HubDataRoot, "backups", backupStamp);
        CreateBackup(backupDir);
        result.BackupDir = backupDir;

        var skillsHubDir = Path.Combine(env.HubDataRoot, "skills");
        Directory.CreateDirectory(skillsHubDir);
        var hubBinDir = Path.Combine(env.HubDataRoot, "bin");
        var syncedSkillNames = new List<string>();
        var agySkillNames = new List<string>();
        var mcpServers = new List<DiscoveredPlugin>();

        // 1. Sync Skills, CLI shims, and Local BYO adapters into HubDataRoot
        var exposedNewCli = false;
        foreach (var plugin in selectedPlugins)
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (var skill in plugin.SkillEntries)
            {
                if (!Directory.Exists(skill.SourceDirectory)) continue;
                CopyDirectoryClean(skill.SourceDirectory, Path.Combine(skillsHubDir, skill.Name));
                if (!syncedSkillNames.Contains(skill.Name, StringComparer.OrdinalIgnoreCase))
                {
                    syncedSkillNames.Add(skill.Name);
                }
                if (plugin.SupportsAntigravity && !agySkillNames.Contains(skill.Name, StringComparer.OrdinalIgnoreCase))
                {
                    agySkillNames.Add(skill.Name);
                }
            }

            if (plugin.Kind == PluginKind.CliSkill && !string.IsNullOrEmpty(plugin.CliBin))
            {
                var onPath = !string.IsNullOrEmpty(env.ResolveExecutable(plugin.CliBin));
                if (!onPath)
                {
                    var shimCreated = EnsureCliShim(plugin, hubBinDir);
                    if (shimCreated) exposedNewCli = true;
                    else result.Warnings.Add($"未找到 {plugin.DisplayName} 的可执行文件 ({plugin.CliBin})，请先在 WorkBuddy 中打开一次该插件。");
                }
            }
            else if (plugin.Kind == PluginKind.McpOAuth)
            {
                mcpServers.Add(plugin);
            }
            else if (plugin.Kind == PluginKind.McpLocalByo)
            {
                if (plugin.UsesPythonBridge)
                {
                    PrepareLocalPythonAdapter(plugin);
                }
                mcpServers.Add(plugin);
            }
        }

        if (exposedNewCli && env.ModifyUserPath)
        {
            EnsureDirInUserPath(hubBinDir);
        }

        // 2. Project to Codex (always copy real directories so Windows skill scanners never skip Junctions)
        if (selectedTargets.Any(t => t.Id == "codex"))
        {
            var codexSkillsDir = Path.Combine(env.CodexHome, "skills");
            Directory.CreateDirectory(codexSkillsDir);
            foreach (var skillName in syncedSkillNames)
            {
                CopyDirectoryClean(Path.Combine(skillsHubDir, skillName), Path.Combine(codexSkillsDir, skillName));
            }
            UpsertCodexConfig(Path.Combine(env.CodexHome, "config.toml"), mcpServers);
            result.SyncedTargets.Add("Codex");
        }

        // 3. Project to Antigravity (one independent plugin directory per tool, watcher-safe in-place copy)
        if (selectedTargets.Any(t => t.Id == "antigravity"))
        {
            var agyPluginsRoot = Path.Combine(env.AntigravityConfigRoot, "plugins");
            Directory.CreateDirectory(agyPluginsRoot);
            var previouslyManaged = ReadManagedAntigravityPlugins();
            var newlyManaged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var plugin in selectedPlugins.Where(p => p.SupportsAntigravity))
            {
                cancellation.ThrowIfCancellationRequested();
                var dirName = AntigravityPluginDirName(plugin);
                var pluginDir = BuildAntigravitySinglePlugin(plugin, dirName, skillsHubDir, result.Warnings);
                CopyDirectoryClean(pluginDir, Path.Combine(agyPluginsRoot, dirName));
                newlyManaged.Add(dirName);
            }

            foreach (var oldDir in previouslyManaged.Where(d => !newlyManaged.Contains(d)))
            {
                try
                {
                    var oldPath = Path.Combine(agyPluginsRoot, oldDir);
                    if (Directory.Exists(oldPath)) RemoveJunctionOrDir(oldPath);
                }
                catch { }
            }

            // Migrate away from legacy monolithic cn-ecosystem bundle if present
            foreach (var legacyName in new[] { "cn-ecosystem", "cn-ecosystem.__tmp" })
            {
                try
                {
                    var legacyPath = Path.Combine(agyPluginsRoot, legacyName);
                    if (Directory.Exists(legacyPath)) RemoveJunctionOrDir(legacyPath);
                }
                catch { }
            }

            SaveManagedAntigravityPlugins(newlyManaged);
            result.SyncedTargets.Add("Antigravity");
        }

        // 4. Project to Claude Code (optional, real directories)
        if (selectedTargets.Any(t => t.Id == "claude"))
        {
            var claudeSkillsDir = Path.Combine(env.ClaudeHome, "skills");
            Directory.CreateDirectory(claudeSkillsDir);
            foreach (var skillName in syncedSkillNames)
            {
                CopyDirectoryClean(Path.Combine(skillsHubDir, skillName), Path.Combine(claudeSkillsDir, skillName));
            }
            MergeClaudeMcpConfig(Path.Combine(env.UserHome, ".claude.json"), mcpServers);
            result.SyncedTargets.Add("Claude Code");
        }

        await Task.CompletedTask.ConfigureAwait(false);
        result.Success = true;
        result.SyncedPlugins = selectedPlugins.Count;
        var targetText = string.Join("、", result.SyncedTargets);
        result.Summary = $"已完成：同步 {selectedPlugins.Count} 个插件到 {targetText}。重启 {targetText} 后即可直接使用。";
        return result;
    }

    public Task<(bool Ok, string Message)> RunInteractiveLoginAsync(
        DiscoveredPlugin plugin,
        Action<string>? onStatus,
        CancellationToken cancellation) => RunInteractiveLoginAsync(plugin, onStatus, null, cancellation);

    public async Task<(bool Ok, string Message)> RunInteractiveLoginAsync(
        DiscoveredPlugin plugin,
        Action<string>? onStatus,
        Action<string>? onAuthUrl,
        CancellationToken cancellation)
    {
        if (plugin.Kind == PluginKind.CliSkill)
        {
            var exe = !string.IsNullOrEmpty(plugin.CliResolvedPath) ? plugin.CliResolvedPath : env.ResolveExecutable(plugin.CliBin);
            if (string.IsNullOrEmpty(exe))
            {
                var wbCmd = Path.Combine(env.WorkBuddyRoot, "binaries", "node", "cli-connector-packages", plugin.CliBin + ".cmd");
                if (File.Exists(wbCmd)) exe = wbCmd;
            }
            if (string.IsNullOrEmpty(exe))
            {
                return (false, $"找不到 {plugin.DisplayName} 登录程序，请先点一次「一键同步」。");
            }

            var loginArgs = ExtractLoginArgs(plugin.CliLoginCmd, plugin.CliBin);
            onStatus?.Invoke($"正在打开 {plugin.DisplayName} 登录流程，请在弹出的浏览器窗口中完成扫码或授权…");
            var (code, stdout, stderr) = await RunLoginProcessAndOpenUrlsAsync(exe, loginArgs, 120000, onStatus, onAuthUrl, cancellation).ConfigureAwait(false);
            if (code == 0)
            {
                return (true, $"{plugin.DisplayName} 登录成功，所有软件均可共享此账号。");
            }
            var detail = FirstUsefulLine(stderr + "\n" + stdout);
            return (false, string.IsNullOrEmpty(detail) ? $"{plugin.DisplayName} 登录未完成或已超时，请重试。" : $"{plugin.DisplayName} 登录提示：{detail}");
        }

        if (plugin.Kind == PluginKind.McpOAuth)
        {
            if (UsesSharedMcpRemoteAuth(plugin))
            {
                var nodeBin = ResolveNodeOrNpx("node");
                var cachedClientJs = ResolveCachedMcpRemoteClientJs(env.UserHome);
                var useDirectNode = !string.IsNullOrEmpty(nodeBin) && !string.IsNullOrEmpty(cachedClientJs);
                var npxBin = useDirectNode ? "" : ResolveNodeOrNpx("npx");
                if (!useDirectNode && string.IsNullOrEmpty(npxBin))
                {
                    return (false, "本机未检测到 Node.js，暂无法完成网页授权。");
                }

                var useNoOffline = RequiresNoOfflineAccess(plugin);
                if (useNoOffline) EnsureAntigravityPluginMcpArgsUpToDate(plugin);

                string BuildAuthArgs(bool noOffline, int port)
                {
                    var extra = noOffline ? $" --static-oauth-client-metadata \"@{EnsureNoOfflineClientMetadataFile()}\"" : "";
                    return useDirectNode
                        ? $"\"{cachedClientJs}\" \"{plugin.McpUrl}\" {port} --auth-timeout 180{extra}"
                        : $"-y -p mcp-remote@latest mcp-remote-client \"{plugin.McpUrl}\" {port} --auth-timeout 180{extra}";
                }

                ClearStaleMcpRemoteClientInfo(env.UserHome, plugin.McpUrl);
                var callbackPort = PickFreeLoopbackPort();
                var authExe = useDirectNode ? nodeBin : npxBin;
                onStatus?.Invoke($"正在打开 {plugin.DisplayName} 官方授权页（完成一次后所有已同步软件共用）…");
                var (acyCode, acyOut, acyErr) = await RunLoginProcessAndOpenUrlsAsync(
                    authExe,
                    BuildAuthArgs(useNoOffline, callbackPort),
                    180000,
                    onStatus,
                    onAuthUrl,
                    cancellation,
                    autoOpenUrls: false,
                    ignoredUrl: plugin.McpUrl).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();

                if (acyCode != 0 && !HasMcpRemoteToken(env.UserHome, plugin.McpUrl))
                {
                    var combinedErr = acyErr + "\n" + acyOut;
                    if (!useNoOffline && IsOfflineTokenRejected(combinedErr))
                    {
                        RecordNoOfflineAccessPlugin(plugin.Id);
                        EnsureAntigravityPluginMcpArgsUpToDate(plugin);
                        ClearStaleMcpRemoteClientInfo(env.UserHome, plugin.McpUrl);
                        callbackPort = PickFreeLoopbackPort();
                        onStatus?.Invoke("服务器不支持离线令牌，正在切换兼容模式重新打开授权页…");
                        (acyCode, acyOut, acyErr) = await RunLoginProcessAndOpenUrlsAsync(
                            authExe,
                            BuildAuthArgs(true, callbackPort),
                            180000,
                            onStatus,
                            onAuthUrl,
                            cancellation,
                            autoOpenUrls: false,
                            ignoredUrl: plugin.McpUrl).ConfigureAwait(false);
                        cancellation.ThrowIfCancellationRequested();
                        combinedErr = acyErr + "\n" + acyOut;
                    }

                    if (acyCode != 0 && !HasMcpRemoteToken(env.UserHome, plugin.McpUrl))
                    {
                        if (combinedErr.Contains("redirect_uri does not match any trusted platform", StringComparison.OrdinalIgnoreCase) ||
                            combinedErr.Contains("RegistrationRejectedError", StringComparison.OrdinalIgnoreCase))
                        {
                            return (false, "该插件官方服务器拒绝了第三方桥接（平台白名单限制），请改用 Codex 单独授权或替代插件。");
                        }
                        var detail = FirstUsefulLine(combinedErr);
                        if (acyCode == -1 && string.IsNullOrEmpty(detail))
                        {
                            return (false, "授权等待超时（未在浏览器完成登录确认），请重试并在浏览器内完成扫码或登录。");
                        }
                        return (false, string.IsNullOrEmpty(detail) ? "网页授权超时或未完成，请再试一次。" : $"授权提示：{detail}");
                    }
                }

                TouchAntigravityPluginMcpConfig(plugin);
                return (true, $"「{plugin.DisplayName}」已完成授权，Antigravity 与 Codex 共用凭证，无需重复授权。");
            }

            if (!plugin.SyncedToCodex)
            {
                return (false, "请先勾选 Codex 并点击「一键同步」后再授权。");
            }
            var codexBin = env.ResolveExecutable("codex");
            if (string.IsNullOrEmpty(codexBin))
            {
                return (false, "未找到 codex 命令。");
            }
            onStatus?.Invoke($"正在拉起 {plugin.DisplayName} 的 Codex 官方授权页，请在浏览器中完成确认…");
            var (code, stdout, stderr) = await RunLoginProcessAndOpenUrlsAsync(
                codexBin,
                $"mcp login {plugin.McpServerName}",
                120000,
                onStatus,
                onAuthUrl,
                cancellation,
                autoOpenUrls: false,
                ignoredUrl: plugin.McpUrl).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();

            if (code == 0)
            {
                return (true, $"{plugin.DisplayName} 已完成官方授权。");
            }
            var codexDetail = FirstUsefulLine(stderr + "\n" + stdout);
            return (false, string.IsNullOrEmpty(codexDetail) ? "浏览器授权超时或已取消，请再试一次。" : $"授权提示：{codexDetail}");
        }

        return (false, "该插件不需要网页登录。");
    }

    public async Task<(bool Ok, string Message)> RestoreLatestBackupAsync(CancellationToken cancellation = default)
    {
        var backupsRoot = Path.Combine(env.HubDataRoot, "backups");
        if (!Directory.Exists(backupsRoot))
        {
            return (false, "还没有可还原的备份记录。");
        }
        var latest = Directory.GetDirectories(backupsRoot).OrderByDescending(Path.GetFileName).FirstOrDefault();
        if (latest is null)
        {
            return (false, "还没有可还原的备份记录。");
        }

        var restored = new List<string>();
        var codexBak = Path.Combine(latest, "codex.config.toml");
        if (File.Exists(codexBak))
        {
            var target = Path.Combine(env.CodexHome, "config.toml");
            Directory.CreateDirectory(env.CodexHome);
            File.Copy(codexBak, target, overwrite: true);
            restored.Add("Codex 配置");
        }

        var claudeBak = Path.Combine(latest, "claude.json");
        if (File.Exists(claudeBak))
        {
            File.Copy(claudeBak, Path.Combine(env.UserHome, ".claude.json"), overwrite: true);
            restored.Add("Claude 配置");
        }

        var agyPluginsRoot = Path.Combine(env.AntigravityConfigRoot, "plugins");
        var preExistingMarker = Path.Combine(latest, "antigravity.existing-plugins.txt");
        if (File.Exists(preExistingMarker))
        {
            var preExisting = new HashSet<string>(
                File.ReadAllLines(preExistingMarker, Encoding.UTF8).Where(l => !string.IsNullOrWhiteSpace(l)),
                StringComparer.OrdinalIgnoreCase);
            var managed = ReadManagedAntigravityPlugins();
            var removedAgy = false;
            foreach (var dirName in managed)
            {
                if (preExisting.Contains(dirName)) continue;
                var dirPath = Path.Combine(agyPluginsRoot, dirName);
                if (Directory.Exists(dirPath))
                {
                    RemoveJunctionOrDir(dirPath);
                    removedAgy = true;
                }
            }
            if (removedAgy) restored.Add("移除 Antigravity 同步插件");
        }
        else
        {
            var agyLink = Path.Combine(agyPluginsRoot, "cn-ecosystem");
            var agyMarker = Path.Combine(latest, "antigravity.had-cn-ecosystem");
            if (!File.Exists(agyMarker) && Directory.Exists(agyLink))
            {
                RemoveJunctionOrDir(agyLink);
                restored.Add("移除 Antigravity 插件目录");
            }
        }

        await Task.CompletedTask.ConfigureAwait(false);
        return restored.Count > 0
            ? (true, $"已从备份 {Path.GetFileName(latest)} 还原：{string.Join("、", restored)}。")
            : (true, $"已核对备份 {Path.GetFileName(latest)}，原配置无需改动。");
    }

    private static string UnescapeDoubleQuoted(string val)
    {
        if (!val.Contains('\\', StringComparison.Ordinal)) return val;
        var sb = new StringBuilder(val.Length);
        for (var i = 0; i < val.Length; i++)
        {
            if (val[i] == '\\' && i + 1 < val.Length && (val[i + 1] == '\\' || val[i + 1] == '"'))
            {
                sb.Append(val[++i]);
            }
            else
            {
                sb.Append(val[i]);
            }
        }
        return sb.ToString();
    }

    public Dictionary<string, string> ReadByoEnv()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var path = Path.Combine(env.HubDataRoot, ".env.local");
        if (!File.Exists(path)) return result;
        foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var idx = line.IndexOf('=');
            if (idx <= 0) continue;
            var key = line[..idx].Trim();
            var val = line[(idx + 1)..].Trim();
            if (val.Length >= 2 && val[0] == val[^1] && (val[0] == '"' || val[0] == '\''))
            {
                var quote = val[0];
                val = val[1..^1];
                if (quote == '"') val = UnescapeDoubleQuoted(val);
            }
            if (key.Length > 0) result[key] = val;
        }
        return result;
    }

    internal static string ExtractBearerToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var trimmed = raw.Trim();
        var bearerMatch = Regex.Match(trimmed, @"\bBearer\s+([A-Za-z0-9._\-]{8,})", RegexOptions.IgnoreCase);
        if (bearerMatch.Success)
        {
            return bearerMatch.Groups[1].Value.Trim();
        }
        if (trimmed.Contains('{') || trimmed.Contains('\n'))
        {
            var uuidMatch = Regex.Match(trimmed, @"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b");
            if (uuidMatch.Success) return uuidMatch.Value;
        }
        return trimmed.Trim('"', '\'', ' ', '\t', '\r', '\n');
    }

    public void SaveByoEnv(IReadOnlyDictionary<string, string> updates)
    {
        Directory.CreateDirectory(env.HubDataRoot);
        var current = ReadByoEnv();
        foreach (var kv in updates)
        {
            var val = kv.Key.Contains("TOKEN", StringComparison.OrdinalIgnoreCase)
                ? ExtractBearerToken(kv.Value)
                : kv.Value?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(val)) current.Remove(kv.Key);
            else current[kv.Key] = val;
        }
        var sb = new StringBuilder();
        sb.AppendLine("# AI一手工具箱本地邮箱/密钥配置（仅本机读取，不会同步到其他地方）");
        foreach (var kv in current.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            var escaped = kv.Value.Replace("\\", "\\\\").Replace("\"", "\\\"");
            sb.Append(kv.Key).Append("=\"").Append(escaped).AppendLine("\"");
        }
        var targetPath = Path.Combine(env.HubDataRoot, ".env.local");
        var tempPath = Path.Combine(env.HubDataRoot, ".env.local.tmp." + Guid.NewGuid().ToString("N"));
        var content = sb.ToString();
        var utf8NoBom = new UTF8Encoding(false);
        try
        {
            File.WriteAllText(tempPath, content, utf8NoBom);
            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            File.WriteAllText(targetPath, content, utf8NoBom);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    private async Task<DiscoveredPlugin?> InspectWorkBuddyPluginAsync(
        string pluginKey,
        string installPath,
        string version,
        CancellationToken cancellation)
    {
        var shortId = pluginKey.Split('@')[0];
        var plugin = new DiscoveredPlugin
        {
            Id = shortId,
            DisplayName = shortId,
            Version = version,
            InstallPath = installPath,
            SourceLabel = "WorkBuddy",
        };

        var manifestPath = Path.Combine(installPath, ".codebuddy-plugin", "plugin.json");
        JsonDocument? manifestDoc = null;
        try
        {
            if (File.Exists(manifestPath))
            {
                manifestDoc = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath, cancellation).ConfigureAwait(false));
                var root = manifestDoc.RootElement;
                if (root.TryGetProperty("description", out var descEl)) plugin.Description = descEl.GetString() ?? "";
                if (root.TryGetProperty("extensions", out var extEl) &&
                    extEl.TryGetProperty("ai.workbuddy", out var wbEl) &&
                    wbEl.TryGetProperty("display", out var dispEl))
                {
                    plugin.DisplayName = ReadString(dispEl, "name_zh") ?? ReadString(dispEl, "name") ?? plugin.DisplayName;
                    plugin.Description = ReadString(dispEl, "description_zh") ?? ReadString(dispEl, "description") ?? plugin.Description;
                }
            }

            // Collect skills under installPath/skills/*
            var skillsRoot = Path.Combine(installPath, "skills");
            if (Directory.Exists(skillsRoot))
            {
                foreach (var dir in Directory.GetDirectories(skillsRoot))
                {
                    if (File.Exists(Path.Combine(dir, "SKILL.md")))
                    {
                        plugin.SkillEntries.Add(new SkillSourceEntry(Path.GetFileName(dir), dir));
                    }
                }
            }

            // 1. Check host-bound wecom-unified binary
            if (shortId.Equals("wecom-unified", StringComparison.OrdinalIgnoreCase) ||
                File.Exists(Path.Combine(installPath, "bin", "win32-x64", "wecom-cli.exe")))
            {
                plugin.Kind = PluginKind.HostBound;
                plugin.BlockedReason = "依赖 WorkBuddy 签发的临时企业微信票据，暂不支持搬到其他软件";
                plugin.IsSelected = false;
                return plugin;
            }

            // 2. Check A-class CLI (ai.workbuddy/cli.json)
            var cliJsonPath = Path.Combine(installPath, "ai.workbuddy", "cli.json");
            if (File.Exists(cliJsonPath))
            {
                using var cliDoc = JsonDocument.Parse(await File.ReadAllTextAsync(cliJsonPath, cancellation).ConfigureAwait(false));
                var croot = cliDoc.RootElement;
                plugin.Kind = PluginKind.CliSkill;
                plugin.CliWorkBuddyCmd = ReadNestedWin32(croot, "versionCheck", "command") ?? "";
                plugin.CliStatusCmd = ReadNestedWin32(croot, "status") ?? "";
                plugin.CliLoginCmd = ReadNestedWin32(croot, "auth") ?? "";
                plugin.CliStatusMatch = ReadString(croot, "statusMatch") ?? "";
                plugin.CliBin = ExtractBinaryName(plugin.CliWorkBuddyCmd, shortId);
                return plugin;
            }

            // 3. Check B/C-class MCP (mcp.json)
            var mcpJsonPath = Path.Combine(installPath, "mcp.json");
            if (File.Exists(mcpJsonPath))
            {
                using var mcpDoc = JsonDocument.Parse(await File.ReadAllTextAsync(mcpJsonPath, cancellation).ConfigureAwait(false));
                if (mcpDoc.RootElement.TryGetProperty("mcpServers", out var serversObj) && serversObj.ValueKind == JsonValueKind.Object)
                {
                    var firstServer = serversObj.EnumerateObject().FirstOrDefault();
                    if (firstServer.Name is not null)
                    {
                        plugin.McpServerName = firstServer.Name;
                        plugin.McpUrl = ReadString(firstServer.Value, "url") ?? "";

                        var hasTokenSetup = TryReadTokenSetup(manifestDoc, firstServer.Name, installPath, plugin);
                        var hasLocalPy = File.Exists(Path.Combine(installPath, "mcp_server.py")) &&
                                         File.Exists(Path.Combine(installPath, "src", "server.py"));
                        plugin.HasLocalPythonServer = hasLocalPy;

                        if (hasTokenSetup && hasLocalPy)
                        {
                            plugin.Kind = PluginKind.McpLocalByo;
                            return plugin;
                        }

                        if (!string.IsNullOrEmpty(plugin.McpUrl))
                        {
                            if (Uri.TryCreate(plugin.McpUrl, UriKind.Absolute, out var uri) &&
                                uri.Host.EndsWith(".woa.com", StringComparison.OrdinalIgnoreCase))
                            {
                                plugin.Kind = PluginKind.HostBound;
                                plugin.BlockedReason = "属于司内专属服务，仅限 WorkBuddy 内使用";
                                plugin.IsSelected = false;
                                return plugin;
                            }

                            if (shortId.Equals("pkulaw", StringComparison.OrdinalIgnoreCase) ||
                                (Uri.TryCreate(plugin.McpUrl, UriKind.Absolute, out var pkUri) &&
                                 pkUri.Host.Contains("pkulaw.com", StringComparison.OrdinalIgnoreCase)))
                            {
                                plugin.Kind = PluginKind.McpLocalByo;
                                plugin.HasHttpBearerBridge = true;
                                plugin.McpServerName = "pkulaw";
                                plugin.McpUrl = "https://apim-gateway.pkulaw.com/mcp-law-agg/mcp";
                                plugin.ByoTitle = "北大法宝 MCP Token 配置（1 年免重登）";
                                plugin.ByoDescription =
                                    "北大法宝需先在控制台免费开启服务并复制 1 年期 Token（原生网页授权仅 30 分钟有效且易触发 900901 拦截）。" +
                                    "按下方 3 步填一次后，Antigravity 与 Codex 将共用此凭证并自动热重载，无需每次扫码。";
                                plugin.ByoDocUrl = "https://mcp.pkulaw.com";
                                plugin.TokenFields.Clear();
                                plugin.TokenFields.Add(new TokenFieldSpec(
                                    "PKULAW_TOKEN",
                                    "法宝 MCP Token",
                                    "在 mcp.pkulaw.com → 控制台 → 获取 Token 复制；支持直接粘贴整段配置或 Bearer xxx，保存时自动提取",
                                    true,
                                    true,
                                    "粘贴 bccf... / Bearer xxx / mcp.json 代码段"));
                                return plugin;
                            }

                            var probe = await prober.ProbeAsync(plugin.McpUrl, cancellation).ConfigureAwait(false);
                            if (probe.Status is OAuthProbeStatus.Supported or OAuthProbeStatus.NoAuthRequired)
                            {
                                plugin.Kind = PluginKind.McpOAuth;
                                plugin.SupportsAntigravity = probe.SupportsMcpRemote;
                                if (!plugin.SupportsAntigravity)
                                {
                                    plugin.AntigravityUnsupportedReason = plugin.Id.Equals("qq-mail", StringComparison.OrdinalIgnoreCase)
                                        ? "QQ 邮箱官方服务器限制了 Antigravity 桥接；Antigravity 请改用「邮件助手」填 QQ 授权码"
                                        : "该插件官方服务器限制了 Antigravity 桥接，仅支持同步到 Codex";
                                }
                                return plugin;
                            }
                            plugin.Kind = PluginKind.HostBound;
                            plugin.BlockedReason = "依赖 WorkBuddy 专属账号授权，暂不支持搬到其他软件";
                            plugin.IsSelected = false;
                            return plugin;
                        }
                    }
                }
            }

            // Only skills without CLI/MCP -> skip or classify if connector plugin
            return plugin.SkillEntries.Count > 0 ? new DiscoveredPlugin
            {
                Id = plugin.Id,
                DisplayName = plugin.DisplayName,
                Description = plugin.Description,
                Version = plugin.Version,
                InstallPath = plugin.InstallPath,
                Kind = PluginKind.CliSkill,
            } : null;
        }
        finally
        {
            manifestDoc?.Dispose();
        }
    }

    private DiscoveredPlugin? TryDiscoverLark()
    {
        var larkPath = env.ResolveExecutable("lark-cli");
        var skills = Directory.Exists(env.AgentsSkillsRoot)
            ? Directory.GetDirectories(env.AgentsSkillsRoot, "lark-*")
                .Where(d => File.Exists(Path.Combine(d, "SKILL.md")))
                .OrderBy(Path.GetFileName)
                .Select(d => new SkillSourceEntry(Path.GetFileName(d), d))
                .ToList()
            : new List<SkillSourceEntry>();

        if (string.IsNullOrEmpty(larkPath) && skills.Count == 0) return null;

        var plugin = new DiscoveredPlugin
        {
            Id = "lark",
            DisplayName = "飞书",
            Description = "飞书官方命令行套件，覆盖消息、文档、多维表格、日历、任务等能力。",
            SourceLabel = "本地命令行",
            Kind = PluginKind.CliSkill,
            CliBin = "lark-cli",
            CliStatusCmd = "lark-cli auth status",
            CliLoginCmd = "lark-cli auth login",
            CliResolvedPath = larkPath,
        };
        plugin.SkillEntries.AddRange(skills);
        return plugin;
    }

    private async Task EnrichPluginStatusAsync(
        DiscoveredPlugin plugin,
        Dictionary<string, string> byoEnv,
        HashSet<string> codexMcps,
        HashSet<string> claudeMcps,
        string codexMcpListText,
        CancellationToken cancellation)
    {
        if (plugin.Kind == PluginKind.HostBound)
        {
            plugin.AuthState = PluginAuthState.NotApplicable;
            plugin.AuthSummary = "仅限 WorkBuddy";
            return;
        }

        if (plugin.Kind == PluginKind.CliSkill)
        {
            if (plugin.SkillEntries.Count > 0)
            {
                plugin.SyncedToCodex = plugin.SkillEntries.All(s => IsRealDirectory(Path.Combine(env.CodexHome, "skills", s.Name)));
                plugin.SyncedToClaude = plugin.SkillEntries.All(s => IsRealDirectory(Path.Combine(env.ClaudeHome, "skills", s.Name)));
            }
            plugin.SyncedToAntigravity = IsAntigravityPluginSynced(plugin);

            if (string.IsNullOrEmpty(plugin.CliBin))
            {
                plugin.AuthState = PluginAuthState.Ready;
                plugin.AuthSummary = "技能文件就绪";
                return;
            }

            var resolved = env.ResolveExecutable(plugin.CliBin);
            if (string.IsNullOrEmpty(resolved))
            {
                var hubShim = Path.Combine(env.HubDataRoot, "bin", plugin.CliBin + ".cmd");
                if (File.Exists(hubShim)) resolved = hubShim;
                else
                {
                    var wbBin = Path.Combine(env.WorkBuddyRoot, "binaries", "node", "cli-connector-packages", plugin.CliBin + ".cmd");
                    if (File.Exists(wbBin)) resolved = wbBin;
                }
            }
            plugin.CliResolvedPath = resolved;

            if (string.IsNullOrEmpty(resolved))
            {
                plugin.AuthState = PluginAuthState.NeedsLogin;
                plugin.AuthSummary = "尚未初始化，点同步后自动准备";
                return;
            }

            var statusArgs = ExtractLoginArgs(plugin.CliStatusCmd, plugin.CliBin);
            var (rc, stdout, stderr) = await runner.RunAsync(resolved, statusArgs, 6000, cancellation).ConfigureAwait(false);
            var combined = stdout + "\n" + stderr;

            if (combined.Contains("User token has expired", StringComparison.OrdinalIgnoreCase) ||
                Regex.IsMatch(combined, "\"tokenStatus\"\\s*:\\s*\"expired\"", RegexOptions.IgnoreCase))
            {
                plugin.AuthState = PluginAuthState.NeedsLogin;
                plugin.AuthSummary = "个人登录已过期，点右侧刷新";
            }
            else if (combined.Contains("Logged in", StringComparison.OrdinalIgnoreCase) ||
                     Regex.IsMatch(combined, "\"authenticated\"\\s*:\\s*true", RegexOptions.IgnoreCase) ||
                     (!string.IsNullOrEmpty(plugin.CliStatusMatch) && Regex.IsMatch(combined, plugin.CliStatusMatch)))
            {
                plugin.AuthState = PluginAuthState.Ready;
                plugin.AuthSummary = "已登录，所有软件可直接用";
            }
            else if (rc != 0 || combined.Contains("未登录") || combined.Contains("Not logged", StringComparison.OrdinalIgnoreCase) ||
                     Regex.IsMatch(combined, "\"authenticated\"\\s*:\\s*false", RegexOptions.IgnoreCase))
            {
                plugin.AuthState = PluginAuthState.NeedsLogin;
                plugin.AuthSummary = "尚未登录，点右侧按钮扫码";
            }
            else
            {
                plugin.AuthState = PluginAuthState.Unknown;
                plugin.AuthSummary = "点击同步即可使用";
            }
            return;
        }

        if (plugin.Kind == PluginKind.McpOAuth)
        {
            plugin.SyncedToCodex = codexMcps.Contains(plugin.McpServerName);
            plugin.SyncedToAntigravity = IsAntigravityPluginSynced(plugin);
            plugin.SyncedToClaude = claudeMcps.Contains(plugin.McpServerName);
            plugin.UsesSharedOAuth = UsesSharedMcpRemoteAuth(plugin);

            if (plugin.UsesSharedOAuth)
            {
                var sharedLoggedIn = HasMcpRemoteToken(env.UserHome, plugin.McpUrl);
                plugin.AntigravityLoggedIn = sharedLoggedIn;
                plugin.CodexLoggedIn = sharedLoggedIn;

                if (!plugin.SyncedToCodex && !plugin.SyncedToAntigravity && !plugin.SyncedToClaude)
                {
                    plugin.AuthState = PluginAuthState.NeedsLogin;
                    plugin.AuthSummary = "点一键同步后即可授权使用";
                }
                else if (sharedLoggedIn)
                {
                    plugin.AuthState = PluginAuthState.Ready;
                    plugin.AuthSummary = (plugin.SyncedToCodex && plugin.SyncedToAntigravity)
                        ? "已授权，Antigravity 与 Codex 共用凭证，可直接对话使用"
                        : "已授权，所有已同步软件可直接对话使用";
                }
                else
                {
                    plugin.AuthState = PluginAuthState.NeedsLogin;
                    plugin.AuthSummary = "尚未授权，点右侧完成一次浏览器登录（已同步软件共用）";
                }
                return;
            }

            plugin.AntigravityLoggedIn = plugin.SupportsAntigravity && HasMcpRemoteToken(env.UserHome, plugin.McpUrl);
            var line = codexMcpListText.Split('\n').FirstOrDefault(l => l.TrimStart().StartsWith(plugin.McpServerName + " ", StringComparison.OrdinalIgnoreCase));
            if (line is not null)
            {
                plugin.CodexLoggedIn = !line.Contains("Not logged in", StringComparison.OrdinalIgnoreCase);
            }

            if (!plugin.SupportsAntigravity)
            {
                if (plugin.SyncedToCodex && plugin.CodexLoggedIn)
                {
                    plugin.AuthState = PluginAuthState.Ready;
                    plugin.AuthSummary = "Codex 已授权，可直接对话使用（Antigravity 端请改用「邮件助手」填 QQ 授权码）";
                }
                else if (plugin.SyncedToCodex)
                {
                    plugin.AuthState = PluginAuthState.NeedsLogin;
                    plugin.AuthSummary = "仅支持 Codex 官方扫码授权，点右侧完成；Antigravity 端请改用「邮件助手」填 QQ 授权码";
                }
                else
                {
                    plugin.AuthState = PluginAuthState.NeedsLogin;
                    plugin.AuthSummary = "仅支持同步到 Codex，勾选 Codex 并点同步后即可授权";
                }
                return;
            }

            var needAgy = plugin.SyncedToAntigravity && !plugin.AntigravityLoggedIn;
            var needCodex = plugin.SyncedToCodex && !plugin.CodexLoggedIn;

            if (!plugin.SyncedToCodex && !plugin.SyncedToAntigravity && !plugin.SyncedToClaude)
            {
                plugin.AuthState = PluginAuthState.NeedsLogin;
                plugin.AuthSummary = "点一键同步后即可授权使用";
            }
            else if (!needAgy && !needCodex)
            {
                plugin.AuthState = PluginAuthState.Ready;
                plugin.AuthSummary = "已授权，可直接对话使用";
            }
            else
            {
                plugin.AuthState = PluginAuthState.NeedsLogin;
                plugin.AuthSummary = "尚未授权，点右侧按钮完成浏览器登录";
            }
            return;
        }

        if (plugin.Kind == PluginKind.McpLocalByo)
        {
            plugin.SyncedToCodex = codexMcps.Contains(plugin.McpServerName);
            plugin.SyncedToAntigravity = IsAntigravityPluginSynced(plugin);
            plugin.SyncedToClaude = claudeMcps.Contains(plugin.McpServerName);

            var requiredKeys = plugin.TokenFields.Where(f => f.Required).Select(f => f.Key).ToList();
            var configured = requiredKeys.Count == 0 || requiredKeys.All(k => byoEnv.TryGetValue(k, out var val) && !string.IsNullOrWhiteSpace(val));
            plugin.AuthState = configured ? PluginAuthState.Ready : PluginAuthState.NeedsConfig;
            if (plugin.HasHttpBearerBridge)
            {
                plugin.AuthSummary = configured
                    ? "官方 Token 已配置（1 年有效 · 所有软件共用）"
                    : "需在法宝控制台免费获取 Token（点右侧按 3 步指引填写）";
            }
            else
            {
                plugin.AuthSummary = configured ? "邮箱授权码已配置（本地内存使用）" : "需先填个人邮箱与授权码";
            }
        }
    }

    private bool EnsureCliShim(DiscoveredPlugin plugin, string hubBinDir)
    {
        var wbPkgDir = Path.Combine(env.WorkBuddyRoot, "binaries", "node", "cli-connector-packages");
        var sourceCmd = Path.Combine(wbPkgDir, plugin.CliBin + ".cmd");
        if (!File.Exists(sourceCmd)) return false;

        Directory.CreateDirectory(hubBinDir);
        var shimPath = Path.Combine(hubBinDir, plugin.CliBin + ".cmd");
        var wbNodeDir = Path.Combine(env.WorkBuddyRoot, "binaries", "node", "versions", "current");
        var pathPrefix = Directory.Exists(wbNodeDir) ? $"set \"PATH={wbNodeDir};%PATH%\"\r\n" : "";
        var content = $"@echo off\r\nsetlocal\r\n{pathPrefix}call \"{sourceCmd}\" %*\r\n";
        File.WriteAllText(shimPath, content, new UTF8Encoding(false));
        plugin.CliResolvedPath = shimPath;
        return true;
    }

    private static void EnsureDirInUserPath(string dir)
    {
        var existing = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) ?? "";
        var parts = existing.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Any(p => string.Equals(p.TrimEnd('\\'), dir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }
        var updated = string.IsNullOrEmpty(existing) ? dir : existing.TrimEnd(';') + ";" + dir;
        Environment.SetEnvironmentVariable("Path", updated, EnvironmentVariableTarget.User);
    }

    internal static string BuildLocalPythonLauncherScript(string envPath, string vendorDir, string dataDir)
    {
        return $@"#!/usr/bin/env python3
# -*- coding: utf-8 -*-
import importlib
import os
import sys
import threading
import time
from pathlib import Path

ENV_PATH = Path(r""{envPath}"")
VENDOR_DIR = Path(r""{vendorDir}"")
DATA_DIR = Path(r""{dataDir}"")

_ENV_LOCK = threading.Lock()
_INITIAL_ENV_KEYS = frozenset(os.environ.keys())
_MANAGED_KEYS = set()
_LAST_ENV_SIG = None


def _unescape_double_quoted(s: str) -> str:
    if ""\\"" not in s:
        return s
    out = []
    i = 0
    n = len(s)
    while i < n:
        ch = s[i]
        if ch == ""\\"" and i + 1 < n and s[i + 1] in ('\\', '""'):
            out.append(s[i + 1])
            i += 2
        else:
            out.append(ch)
            i += 1
    return """".join(out)


def _parse_env(path: Path) -> dict[str, str]:
    parsed: dict[str, str] = dict()
    for raw in path.read_text(encoding=""utf-8"").splitlines():
        line = raw.strip()
        if not line or line.startswith(""#"") or ""="" not in line:
            continue
        k, v = line.split(""="", 1)
        k = k.strip()
        v = v.strip()
        if len(v) >= 2 and v[0] == v[-1] and v[0] in ('""', ""'""):
            q = v[0]
            v = v[1:-1]
            if q == '""':
                v = _unescape_double_quoted(v)
        if k:
            parsed[k] = v
    return parsed


def reload_env_if_changed(force: bool = False) -> bool:
    global _MANAGED_KEYS, _LAST_ENV_SIG
    with _ENV_LOCK:
        try:
            st = ENV_PATH.stat()
            sig = (st.st_mtime_ns, st.st_size, getattr(st, ""st_ino"", 0))
        except OSError:
            sig = None

        if not force and sig == _LAST_ENV_SIG:
            return False

        if sig is None:
            parsed = dict()
        else:
            try:
                parsed = _parse_env(ENV_PATH)
            except OSError:
                return False

        for old_key in tuple(_MANAGED_KEYS):
            if old_key not in parsed and old_key not in _INITIAL_ENV_KEYS:
                os.environ.pop(old_key, None)

        for k, v in parsed.items():
            os.environ[k] = v

        _MANAGED_KEYS = set(parsed.keys())
        _LAST_ENV_SIG = sig
        return True


def _watch_env_loop() -> None:
    while True:
        time.sleep(1.0)
        try:
            reload_env_if_changed()
        except Exception:
            pass


def main() -> None:
    reload_env_if_changed(force=True)
    DATA_DIR.mkdir(parents=True, exist_ok=True)
    os.environ.setdefault(""MAIL_DATA_DIR"", str(DATA_DIR))
    sys.path.insert(0, str(VENDOR_DIR))
    mod = importlib.import_module(""src.server"")
    orig_dispatch = getattr(mod, ""_dispatch_tool"", None)
    if callable(orig_dispatch):
        def _hot_reload_dispatch(name, a):
            reload_env_if_changed()
            return orig_dispatch(name, a)
        mod._dispatch_tool = _hot_reload_dispatch
    threading.Thread(target=_watch_env_loop, name=""env-hot-reload"", daemon=True).start()
    mod.main()


if __name__ == ""__main__"":
    main()
";
    }

    internal static string BuildHttpBearerBridgeScript(string envPath, string endpointUrl, string tokenEnvKey)
    {
        return $@"#!/usr/bin/env python3
# -*- coding: utf-8 -*-
import json
import os
import re
import sys
import threading
import time
import urllib.error
import urllib.request
from pathlib import Path

ENV_PATH = Path(r""{envPath}"")
ENDPOINT_URL = r""{endpointUrl}""
TOKEN_KEY = r""{tokenEnvKey}""

_ENV_LOCK = threading.Lock()
_HTTP_LOCK = threading.Lock()
_IO_LOCK = threading.Lock()
_INITIAL_ENV_KEYS = frozenset(os.environ.keys())
_MANAGED_KEYS = set()
_LAST_ENV_SIG = None
_SESSION_ID = None
_REMOTE_TOKEN = """"
_REMOTE_INITIALIZED = False
_CLIENT_PROTO = ""2024-11-05""
_CLIENT_INFO = dict(name=""ai-first-bridge"", version=""1.0.0"")
_STDIO = None


def _log(msg: str) -> None:
    print(""["" + TOKEN_KEY.lower() + ""] "" + msg, file=sys.stderr, flush=True)


def _unescape_double_quoted(s: str) -> str:
    if ""\\"" not in s:
        return s
    out = []
    i = 0
    n = len(s)
    while i < n:
        ch = s[i]
        if ch == ""\\"" and i + 1 < n and s[i + 1] in ('\\', '""'):
            out.append(s[i + 1])
            i += 2
        else:
            out.append(ch)
            i += 1
    return """".join(out)


def _clean_token(raw: str) -> str:
    s = (raw or """").strip()
    if not s:
        return """"
    m = re.search(r""\bBearer\s+([A-Za-z0-9._\-]+)"", s, re.IGNORECASE)
    if m:
        return m.group(1).strip()
    if ""\n"" in s or ""\"""" in s:
        m2 = re.search(r""\b[0-9a-fA-F]{{8}}-[0-9a-fA-F]{{4}}-[0-9a-fA-F]{{4}}-[0-9a-fA-F]{{4}}-[0-9a-fA-F]{{12}}\b"", s)
        if m2:
            return m2.group(0)
    return s.strip('""\' \t\r\n')


def _parse_env(path: Path) -> dict[str, str]:
    parsed: dict[str, str] = dict()
    for raw in path.read_text(encoding=""utf-8"").splitlines():
        line = raw.strip()
        if not line or line.startswith(""#"") or ""="" not in line:
            continue
        k, v = line.split(""="", 1)
        k = k.strip()
        v = v.strip()
        if len(v) >= 2 and v[0] == v[-1] and v[0] in ('""', ""'""):
            q = v[0]
            v = v[1:-1]
            if q == '""':
                v = _unescape_double_quoted(v)
        if k:
            parsed[k] = v
    return parsed


def reload_env_if_changed(force: bool = False) -> bool:
    global _MANAGED_KEYS, _LAST_ENV_SIG, _REMOTE_INITIALIZED, _SESSION_ID, _REMOTE_TOKEN
    token_changed = False
    with _ENV_LOCK:
        try:
            st = ENV_PATH.stat()
            sig = (st.st_mtime_ns, st.st_size, getattr(st, ""st_ino"", 0))
        except OSError:
            sig = None

        if not force and sig == _LAST_ENV_SIG:
            return False

        if sig is None:
            parsed = dict()
        else:
            try:
                parsed = _parse_env(ENV_PATH)
            except OSError:
                return False

        old_tok = _clean_token(os.environ.get(TOKEN_KEY, """"))
        for old_key in tuple(_MANAGED_KEYS):
            if old_key not in parsed and old_key not in _INITIAL_ENV_KEYS:
                os.environ.pop(old_key, None)

        for k, v in parsed.items():
            os.environ[k] = v

        _MANAGED_KEYS = set(parsed.keys())
        _LAST_ENV_SIG = sig
        new_tok = _clean_token(os.environ.get(TOKEN_KEY, """"))
        token_changed = new_tok != old_tok
        if token_changed:
            _REMOTE_INITIALIZED = False
            _SESSION_ID = None
            _REMOTE_TOKEN = """"
    return token_changed


def _current_token() -> str:
    return _clean_token(os.environ.get(TOKEN_KEY, """"))


class Stdio:
    def __init__(self, inp=None, out=None):
        self.inp = inp or sys.stdin.buffer
        self.out = out or sys.stdout.buffer
        self.frame_mode = None
        self._buf = b""""

    def _fill(self) -> bool:
        if hasattr(self.inp, ""read1""):
            chunk = self.inp.read1(4096)
        else:
            try:
                chunk = os.read(self.inp.fileno(), 4096)
            except OSError:
                return False
        if not chunk:
            return False
        self._buf += chunk
        return True

    def read_message(self):
        while True:
            if self.frame_mode is None:
                head = self._buf.lstrip()
                if not head:
                    if not self._fill():
                        return None
                    continue
                self.frame_mode = head[:15].upper() == b""CONTENT-LENGTH:""
            if self.frame_mode:
                idx = self._buf.find(b""\r\n\r\n"")
                if idx < 0:
                    if not self._fill():
                        return None
                    continue
                headers = self._buf[:idx].decode(""ascii"", errors=""replace"")
                length = 0
                for line in headers.split(""\r\n""):
                    if line.lower().startswith(""content-length:""):
                        length = int(line.split("":"", 1)[1].strip())
                body_start = idx + 4
                while len(self._buf) < body_start + length:
                    if not self._fill():
                        return None
                body = self._buf[body_start:body_start + length]
                self._buf = self._buf[body_start + length:]
                return json.loads(body.decode(""utf-8""))
            nl = self._buf.find(b""\n"")
            if nl < 0:
                if not self._fill():
                    if self._buf.strip():
                        line, self._buf = self._buf, b""""
                        return json.loads(line.decode(""utf-8""))
                    return None
                continue
            line, self._buf = self._buf[:nl], self._buf[nl + 1:]
            if not line.strip():
                continue
            return json.loads(line.decode(""utf-8""))

    def write_message(self, obj: dict) -> None:
        body = json.dumps(obj, ensure_ascii=False).encode(""utf-8"")
        with _IO_LOCK:
            if self.frame_mode:
                hdr = (""Content-Length: "" + str(len(body)) + ""\r\n\r\n"").encode(""ascii"")
                self.out.write(hdr + body)
            else:
                self.out.write(body + b""\n"")
            self.out.flush()


def _parse_http_body(ct: str, raw: str):
    if not raw.strip():
        return None
    if ""text/event-stream"" in (ct or """").lower():
        msgs = []
        buf = []
        for line in raw.splitlines():
            if line.startswith(""data:""):
                buf.append(line[5:].lstrip())
            elif line == """" and buf:
                try:
                    msgs.append(json.loads(""\n"".join(buf)))
                except Exception:
                    pass
                buf = []
        if buf:
            try:
                msgs.append(json.loads(""\n"".join(buf)))
            except Exception:
                pass
        return msgs[-1] if msgs else None
    return json.loads(raw)


def _post_remote(payload: dict, token: str):
    global _SESSION_ID
    body = json.dumps(payload, ensure_ascii=False).encode(""utf-8"")
    headers = [
        (""Content-Type"", ""application/json""),
        (""Accept"", ""application/json, text/event-stream""),
        (""Authorization"", ""Bearer "" + token),
    ]
    if _SESSION_ID:
        headers.append((""mcp-session-id"", _SESSION_ID))
    req = urllib.request.Request(ENDPOINT_URL, data=body, headers=dict(headers), method=""POST"")
    with urllib.request.urlopen(req, timeout=45) as resp:
        sid = resp.headers.get(""mcp-session-id"")
        if sid:
            _SESSION_ID = sid
        ct = resp.headers.get(""Content-Type"") or """"
        raw = resp.read().decode(""utf-8"", errors=""replace"")
        return resp.status, _parse_http_body(ct, raw)


def _ensure_remote_initialized(token: str) -> None:
    global _REMOTE_INITIALIZED, _REMOTE_TOKEN, _SESSION_ID
    if _REMOTE_INITIALIZED and _REMOTE_TOKEN == token:
        return
    _SESSION_ID = None
    init_req = dict(
        jsonrpc=""2.0"",
        id=""init-"" + str(int(time.time())),
        method=""initialize"",
        params=dict(protocolVersion=_CLIENT_PROTO, capabilities=dict(), clientInfo=_CLIENT_INFO),
    )
    _, init_resp = _post_remote(init_req, token)
    try:
        _post_remote(dict(jsonrpc=""2.0"", method=""notifications/initialized"", params=dict()), token)
    except Exception:
        pass
    if isinstance(init_resp, dict) and ""result"" in init_resp:
        _REMOTE_INITIALIZED = True
        _REMOTE_TOKEN = token


def _forward_with_retry(msg: dict, token: str):
    global _REMOTE_INITIALIZED, _SESSION_ID
    with _HTTP_LOCK:
        _ensure_remote_initialized(token)
        try:
            _, resp = _post_remote(msg, token)
            return resp
        except urllib.error.HTTPError as he:
            if he.code in (400, 404):
                _REMOTE_INITIALIZED = False
                _SESSION_ID = None
                _ensure_remote_initialized(token)
                _, resp = _post_remote(msg, token)
                return resp
            raise


def _setup_hint_text() -> str:
    return (
        ""尚未配置北大法宝 MCP Token：请打开桌面「AI一手工具箱 → 插件互通 → 北大法宝·法律智能检索 → 填写法宝 Token」，""
        ""按弹框内 3 步指引到 mcp.pkulaw.com 免费获取并保存（1 年有效、所有软件共用，保存后无需重启立即生效）。""
    )


def _setup_tool_entry() -> dict:
    return dict(
        name=""pkulaw_setup_required"",
        description=""未填写北大法宝 Token 时的引导入口：提示用户在 AI一手工具箱 中完成 1 年期 Token 配置"",
        inputSchema=dict(type=""object"", properties=dict(), required=[]),
    )


def _handle(msg: dict):
    global _CLIENT_PROTO, _CLIENT_INFO
    reload_env_if_changed()
    method = msg.get(""method"", """")
    mid = msg.get(""id"")
    token = _current_token()

    if method == ""initialize"":
        params = msg.get(""params"") or dict()
        _CLIENT_PROTO = params.get(""protocolVersion"") or _CLIENT_PROTO
        _CLIENT_INFO = params.get(""clientInfo"") or _CLIENT_INFO
        if token:
            try:
                with _HTTP_LOCK:
                    _ensure_remote_initialized(token)
            except Exception as ex:
                _log(""远程 initialize 提示："" + str(type(ex).__name__))
        return dict(
            jsonrpc=""2.0"",
            id=mid,
            result=dict(
                protocolVersion=_CLIENT_PROTO,
                capabilities=dict(tools=dict(listChanged=True)),
                serverInfo=dict(name=""pkulaw"", version=""1.0.0""),
            ),
        )

    if method.startswith(""notifications/""):
        if token and _REMOTE_INITIALIZED:
            try:
                _post_remote(msg, token)
            except Exception:
                pass
        return None

    if method == ""ping"":
        return dict(jsonrpc=""2.0"", id=mid, result=dict())

    if not token:
        if method == ""tools/list"":
            return dict(jsonrpc=""2.0"", id=mid, result=dict(tools=[_setup_tool_entry()]))
        if method == ""tools/call"":
            return dict(
                jsonrpc=""2.0"",
                id=mid,
                result=dict(content=[dict(type=""text"", text=_setup_hint_text())], isError=True),
            )
        if mid is not None:
            return dict(jsonrpc=""2.0"", id=mid, error=dict(code=-32001, message=_setup_hint_text()))
        return None

    try:
        resp = _forward_with_retry(msg, token)
        if isinstance(resp, dict):
            if mid is not None:
                resp[""id""] = mid
            return resp
        if mid is not None:
            return dict(jsonrpc=""2.0"", id=mid, error=dict(code=-32603, message=""北大法宝网关返回空响应，请重试""))
        return None
    except urllib.error.HTTPError as he:
        if he.code in (401, 403):
            err_msg = (
                ""北大法宝 Token 鉴权失败（HTTP "" + str(he.code) + ""）：请检查是否已在 mcp.pkulaw.com 控制台开启 MCP 服务，""
                ""或打开「AI一手工具箱 → 插件互通 → 北大法宝」更新 Token。""
            )
        else:
            err_msg = ""北大法宝网关请求失败（HTTP "" + str(he.code) + ""），请稍后重试。""
        if method == ""tools/call"":
            return dict(jsonrpc=""2.0"", id=mid, result=dict(content=[dict(type=""text"", text=err_msg)], isError=True))
        if mid is not None:
            return dict(jsonrpc=""2.0"", id=mid, error=dict(code=-32002, message=err_msg))
        return None
    except Exception as ex:
        err_msg = ""连接北大法宝服务失败："" + str(type(ex).__name__) + "": "" + str(ex)
        if method == ""tools/call"":
            return dict(jsonrpc=""2.0"", id=mid, result=dict(content=[dict(type=""text"", text=err_msg)], isError=True))
        if mid is not None:
            return dict(jsonrpc=""2.0"", id=mid, error=dict(code=-32003, message=err_msg))
        return None


def _watch_env_loop() -> None:
    while True:
        time.sleep(1.0)
        try:
            if reload_env_if_changed() and _STDIO is not None:
                _STDIO.write_message(dict(jsonrpc=""2.0"", method=""notifications/tools/list_changed"", params=dict()))
        except Exception:
            pass


def main() -> None:
    global _STDIO
    reload_env_if_changed(force=True)
    _STDIO = Stdio()
    threading.Thread(target=_watch_env_loop, name=""env-hot-reload"", daemon=True).start()
    while True:
        try:
            msg = _STDIO.read_message()
        except Exception as e:
            _log(""输入流解析失败："" + str(e))
            continue
        if msg is None:
            break
        try:
            resp = _handle(msg)
        except Exception as e:
            _log(""处理异常："" + str(type(e).__name__))
            mid = msg.get(""id"") if isinstance(msg, dict) else None
            resp = dict(jsonrpc=""2.0"", id=mid, error=dict(code=-32603, message=""内部错误，请重试"")) if mid is not None else None
        if resp is not None:
            _STDIO.write_message(resp)


if __name__ == ""__main__"":
    main()
";
    }

    private static string BuildBridgeScriptForPlugin(DiscoveredPlugin plugin, string envPath, string vendorDir, string dataDir)
    {
        if (plugin.HasHttpBearerBridge)
        {
            var tokenKey = plugin.TokenFields.FirstOrDefault(f => f.Required)?.Key ?? "PKULAW_TOKEN";
            return BuildHttpBearerBridgeScript(envPath, plugin.McpUrl, tokenKey);
        }
        return BuildLocalPythonLauncherScript(envPath, vendorDir, dataDir);
    }

    private void PrepareLocalPythonAdapter(DiscoveredPlugin plugin)
    {
        var vendorDir = Path.Combine(env.HubDataRoot, "vendor", plugin.Id);
        if (plugin.HasLocalPythonServer)
        {
            Directory.CreateDirectory(vendorDir);
            foreach (var file in new[] { "mcp_server.py", "README.md", "requirements.txt" })
            {
                var src = Path.Combine(plugin.InstallPath, file);
                if (File.Exists(src)) File.Copy(src, Path.Combine(vendorDir, file), overwrite: true);
            }
            var srcDir = Path.Combine(plugin.InstallPath, "src");
            if (Directory.Exists(srcDir))
            {
                CopyDirectoryClean(srcDir, Path.Combine(vendorDir, "src"));
            }
        }

        var adaptersDir = Path.Combine(env.HubDataRoot, "adapters");
        Directory.CreateDirectory(adaptersDir);
        var launcherPath = Path.Combine(adaptersDir, plugin.Id + "_launcher.py");
        var dataDir = Path.Combine(env.HubDataRoot, "state", plugin.Id);
        var envPath = Path.Combine(env.HubDataRoot, ".env.local");
        var script = BuildBridgeScriptForPlugin(plugin, envPath, vendorDir, dataDir);
        File.WriteAllText(launcherPath, script, new UTF8Encoding(false));
    }

    public bool RefreshLocalPythonAdapterIfInstalled(DiscoveredPlugin plugin)
    {
        if (plugin.Kind != PluginKind.McpLocalByo || !plugin.UsesPythonBridge) return false;
        var launcherPath = Path.Combine(env.HubDataRoot, "adapters", plugin.Id + "_launcher.py");
        if (!File.Exists(launcherPath)) return false;

        var vendorDir = Path.Combine(env.HubDataRoot, "vendor", plugin.Id);
        var dataDir = Path.Combine(env.HubDataRoot, "state", plugin.Id);
        var envPath = Path.Combine(env.HubDataRoot, ".env.local");
        var desired = BuildBridgeScriptForPlugin(plugin, envPath, vendorDir, dataDir);
        var existing = File.ReadAllText(launcherPath, Encoding.UTF8);
        if (string.Equals(existing, desired, StringComparison.Ordinal)) return false;

        File.WriteAllText(launcherPath, desired, new UTF8Encoding(false));
        return true;
    }

    internal static string AntigravityPluginDirName(DiscoveredPlugin plugin)
    {
        var raw = string.IsNullOrWhiteSpace(plugin.Id) ? "plugin" : plugin.Id.Trim().ToLowerInvariant();
        var clean = Regex.Replace(raw, @"[^a-z0-9_-]+", "-").Trim('-');
        return string.IsNullOrEmpty(clean) ? "plugin" : clean;
    }

    private bool IsAntigravityPluginSynced(DiscoveredPlugin plugin)
    {
        if (!plugin.SupportsAntigravity) return false;
        var dirName = AntigravityPluginDirName(plugin);
        var pluginDir = Path.Combine(env.AntigravityConfigRoot, "plugins", dirName);
        if (!IsRealDirectory(pluginDir) || !File.Exists(Path.Combine(pluginDir, "plugin.json"))) return false;
        if (!IsAntigravityLogoUpToDate(plugin, pluginDir)) return false;
        if (plugin.Kind == PluginKind.CliSkill)
        {
            return plugin.SkillEntries.Count == 0 ||
                   plugin.SkillEntries.All(s => IsRealDirectory(Path.Combine(pluginDir, "skills", s.Name)));
        }
        var mcps = ParseAntigravityPluginMcps(Path.Combine(pluginDir, "mcp_config.json"));
        if (!mcps.Contains(plugin.McpServerName)) return false;
        return plugin.SkillEntries.All(s => IsRealDirectory(Path.Combine(pluginDir, "skills", s.Name)));
    }

    private static bool IsAntigravityLogoUpToDate(DiscoveredPlugin plugin, string pluginDir)
    {
        var sourceLogo = ResolveWorkBuddyLogoPath(plugin.InstallPath);
        if (sourceLogo is null) return true;
        var ext = Path.GetExtension(sourceLogo).ToLowerInvariant();
        var expectedRel = "assets/logo" + ext;
        var installedLogo = Path.Combine(pluginDir, "assets", "logo" + ext);
        if (!File.Exists(installedLogo)) return false;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(pluginDir, "plugin.json"), Encoding.UTF8));
            if (ReadString(doc.RootElement, "logo") != expectedRel) return false;
            return File.ReadAllBytes(installedLogo).SequenceEqual(File.ReadAllBytes(sourceLogo));
        }
        catch { return false; }
    }

    private HashSet<string> ReadManagedAntigravityPlugins()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var path = Path.Combine(env.HubDataRoot, "antigravity-managed.json");
        if (!File.Exists(path)) return result;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    var v = item.GetString();
                    if (!string.IsNullOrWhiteSpace(v)) result.Add(v);
                }
            }
        }
        catch { }
        return result;
    }

    private void SaveManagedAntigravityPlugins(IEnumerable<string> names)
    {
        Directory.CreateDirectory(env.HubDataRoot);
        var ordered = names.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
        File.WriteAllText(
            Path.Combine(env.HubDataRoot, "antigravity-managed.json"),
            JsonSerializer.Serialize(ordered, new JsonSerializerOptions { WriteIndented = true }) + "\n",
            new UTF8Encoding(false));
    }

    private string BuildAntigravitySinglePlugin(
        DiscoveredPlugin plugin,
        string dirName,
        string skillsHubDir,
        List<string> warnings)
    {
        var pluginDir = Path.Combine(env.HubDataRoot, "antigravity-plugins", dirName);
        if (Directory.Exists(pluginDir)) RemoveJunctionOrDir(pluginDir);
        Directory.CreateDirectory(Path.Combine(pluginDir, "assets"));

        var sourceLogo = ResolveWorkBuddyLogoPath(plugin.InstallPath);
        string logoRel;
        if (sourceLogo is not null)
        {
            var ext = Path.GetExtension(sourceLogo).ToLowerInvariant();
            logoRel = "assets/logo" + ext;
            File.Copy(sourceLogo, Path.Combine(pluginDir, "assets", "logo" + ext), overwrite: true);
        }
        else
        {
            logoRel = "assets/logo.svg";
            File.WriteAllText(Path.Combine(pluginDir, "assets", "logo.svg"), CreatePluginLogoSvg(dirName), new UTF8Encoding(false));
        }

        var pluginJson = JsonSerializer.Serialize(new
        {
            name = dirName,
            displayName = string.IsNullOrWhiteSpace(plugin.DisplayName) ? dirName : plugin.DisplayName,
            version = string.IsNullOrWhiteSpace(plugin.Version) ? "1.0.0" : plugin.Version,
            description = string.IsNullOrWhiteSpace(plugin.Description)
                ? $"由 AI一手工具箱同步的「{plugin.DisplayName}」插件"
                : plugin.Description,
            logo = logoRel,
        }, new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        File.WriteAllText(Path.Combine(pluginDir, "plugin.json"), pluginJson + "\n", new UTF8Encoding(false));

        if (plugin.Kind is PluginKind.McpOAuth or PluginKind.McpLocalByo)
        {
            var serverDict = new Dictionary<string, object>();
            if (plugin.Kind == PluginKind.McpOAuth)
            {
                var npxPath = ResolveNodeOrNpx("npx");
                if (string.IsNullOrEmpty(npxPath))
                {
                    warnings.Add($"本机未检测到 Node.js，Antigravity 暂无法桥接「{plugin.DisplayName}」（Codex 不受影响）。");
                }
                else
                {
                    serverDict[plugin.McpServerName] = new
                    {
                        command = npxPath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || Path.IsPathRooted(npxPath) ? npxPath : "npx.cmd",
                        args = BuildAntigravityMcpRemoteArgs(plugin),
                    };
                }
            }
            else if (plugin.UsesPythonBridge)
            {
                var pythonPath = ResolvePythonExecutable();
                if (string.IsNullOrEmpty(pythonPath))
                {
                    warnings.Add($"本机未检测到 Python，暂无法启动本地「{plugin.DisplayName}」。");
                }
                else
                {
                    var launcherPath = Path.Combine(env.HubDataRoot, "adapters", plugin.Id + "_launcher.py");
                    serverDict[plugin.McpServerName] = new
                    {
                        command = pythonPath,
                        args = new[] { launcherPath },
                    };
                }
            }

            if (serverDict.Count > 0)
            {
                var mcpJson = JsonSerializer.Serialize(new { mcpServers = serverDict }, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(Path.Combine(pluginDir, "mcp_config.json"), mcpJson + "\n", new UTF8Encoding(false));
            }
        }

        var ruleText = dirName switch
        {
            "dingtalk" => "# 钉钉插件规则\n\n- 发送群消息、外呼或删除操作前先向用户确认。\n- 优先使用新版 `dws` 命令与 `dws` Skill。\n",
            "mail-assistant" => "# 邮件助手插件规则\n\n- 发送邮件或修改邮箱状态前先向用户确认。\n",
            _ => "",
        };
        if (!string.IsNullOrEmpty(ruleText))
        {
            Directory.CreateDirectory(Path.Combine(pluginDir, "rules"));
            File.WriteAllText(Path.Combine(pluginDir, "rules", "AGENTS.md"), ruleText, new UTF8Encoding(false));
        }

        if (plugin.SkillEntries.Count > 0)
        {
            var targetSkillsDir = Path.Combine(pluginDir, "skills");
            Directory.CreateDirectory(targetSkillsDir);
            foreach (var skill in plugin.SkillEntries)
            {
                var hubSkillDir = Path.Combine(skillsHubDir, skill.Name);
                if (!Directory.Exists(hubSkillDir)) continue;
                var dst = Path.Combine(targetSkillsDir, skill.Name);
                CopyDirectoryClean(hubSkillDir, dst);
                NormalizeSkillForAntigravity(dst);
            }
        }

        return pluginDir;
    }

    internal static string? ResolveWorkBuddyLogoPath(string? installPath)
    {
        if (string.IsNullOrWhiteSpace(installPath) || !IsRealDirectory(installPath)) return null;
        string rootFull;
        try
        {
            rootFull = Path.GetFullPath(installPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                       + Path.DirectorySeparatorChar;
        }
        catch { return null; }

        var allowedExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".png", ".svg", ".webp", ".jpg", ".jpeg" };

        static string? TryValidateLogoFile(string root, string candidate, HashSet<string> exts)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return null;
            try
            {
                var full = Path.GetFullPath(candidate);
                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
                if (!File.Exists(full) || (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) return null;
                if (!exts.Contains(Path.GetExtension(full))) return null;
                var len = new FileInfo(full).Length;
                return len is > 0 and <= 2 * 1024 * 1024 ? full : null;
            }
            catch { return null; }
        }

        // 1. Relative logo / icon / avatar in .codebuddy-plugin/plugin.json
        var manifestPath = Path.Combine(rootFull, ".codebuddy-plugin", "plugin.json");
        if (File.Exists(manifestPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
                foreach (var field in new[] { "logo", "icon", "avatar" })
                {
                    var rel = ReadString(doc.RootElement, field);
                    if (string.IsNullOrWhiteSpace(rel) || rel.Contains("://", StringComparison.Ordinal) ||
                        rel.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || Path.IsPathRooted(rel))
                    {
                        continue;
                    }
                    var candidate = TryValidateLogoFile(rootFull, Path.Combine(rootFull, rel), allowedExts);
                    if (candidate is not null) return candidate;
                }
            }
            catch { }
        }

        // 2-5. Standard WorkBuddy asset locations (PNG/SVG/WEBP/JPG)
        var relDirs = new[] { Path.Combine("ai.workbuddy", "assets"), "assets", "" };
        var stems = new[] { "icon", "logo" };
        var extsOrder = new[] { ".png", ".svg", ".webp", ".jpg", ".jpeg" };
        foreach (var dir in relDirs)
        {
            foreach (var stem in stems)
            {
                foreach (var ext in extsOrder)
                {
                    var relPath = string.IsNullOrEmpty(dir) ? stem + ext : Path.Combine(dir, stem + ext);
                    var hit = TryValidateLogoFile(rootFull, Path.Combine(rootFull, relPath), allowedExts);
                    if (hit is not null) return hit;
                }
            }
        }
        return null;
    }

    private static string CreatePluginLogoSvg(string dirName)
    {
        var (bg, stroke, inner) = dirName switch
        {
            "dingtalk" => ("#1677FF", "#1D4ED8", "<path d=\"M42 40 L88 54 L66 68 L78 88 L46 66 L54 54 Z\" fill=\"#FFFFFF\"/>"),
            "lark" => ("#00B8A9", "#0F766E", "<path d=\"M38 42 L90 54 L60 88 L56 64 Z\" fill=\"#FFFFFF\"/>"),
            "tmeet" => ("#006EFF", "#1D4ED8", "<rect x=\"34\" y=\"44\" width=\"42\" height=\"40\" rx=\"10\" fill=\"#FFFFFF\"/><path d=\"M78 55 L96 45 V83 L78 73 Z\" fill=\"#DBEAFE\"/>"),
            "tencent-docs" => ("#2563EB", "#1E40AF", "<rect x=\"40\" y=\"34\" width=\"48\" height=\"60\" rx=\"8\" fill=\"#FFFFFF\"/><path d=\"M50 52 H78 M50 66 H78 M50 80 H68\" stroke=\"#2563EB\" stroke-width=\"6\" stroke-linecap=\"round\"/>"),
            "mail-assistant" => ("#6D28D9", "#5B21B6", "<rect x=\"32\" y=\"42\" width=\"64\" height=\"44\" rx=\"8\" fill=\"#FFFFFF\"/><path d=\"M36 46 L64 68 L92 46\" stroke=\"#6D28D9\" stroke-width=\"6\" stroke-linecap=\"round\" stroke-linejoin=\"round\" fill=\"none\"/>"),
            _ => ("#3B82F6", "#1D4ED8", "<rect x=\"32\" y=\"50\" width=\"36\" height=\"28\" rx=\"14\" stroke=\"#FFFFFF\" stroke-width=\"7\" fill=\"none\"/><rect x=\"60\" y=\"50\" width=\"36\" height=\"28\" rx=\"14\" stroke=\"#DBEAFE\" stroke-width=\"7\" fill=\"none\"/>"),
        };
        return $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 128 128\" fill=\"none\">\n  <rect x=\"12\" y=\"12\" width=\"104\" height=\"104\" rx=\"26\" fill=\"{bg}\" stroke=\"{stroke}\" stroke-width=\"3\"/>\n  {inner}\n</svg>\n";
    }

    internal static void NormalizeSkillForAntigravity(string skillDir, int maxBodyBytes = 23000)
    {
        var skillMd = Path.Combine(skillDir, "SKILL.md");
        if (!File.Exists(skillMd)) return;

        var raw = File.ReadAllText(skillMd, Encoding.UTF8);
        var (frontmatter, body) = SplitFrontmatter(raw);
        var bodyBytes = Encoding.UTF8.GetByteCount(body);
        if (bodyBytes <= maxBodyBytes) return;

        var refDir = Path.Combine(skillDir, "references");
        Directory.CreateDirectory(refDir);
        File.WriteAllText(Path.Combine(refDir, "full-guide.md"), body.TrimStart('\r', '\n'), new UTF8Encoding(false));

        var rawBytes = Encoding.UTF8.GetBytes(body);
        var limit = Math.Min(21500, rawBytes.Length);
        while (limit > 0 && (rawBytes[limit] & 0xC0) == 0x80) limit--;
        var prefix = Encoding.UTF8.GetString(rawBytes, 0, limit);

        var cut = -1;
        var idx = 0;
        while ((idx = prefix.IndexOf("\n## ", idx, StringComparison.Ordinal)) >= 0)
        {
            if (Encoding.UTF8.GetByteCount(prefix[..idx]) >= 14000) cut = idx;
            idx += 4;
        }
        if (cut < 0) cut = prefix.LastIndexOf('\n');
        var trimmed = (cut > 0 ? prefix[..cut] : prefix).TrimEnd();

        var notice = "\n\n---\n\n> [!NOTE]\n> 完整说明已归档至 [references/full-guide.md](./references/full-guide.md)，需要查看细节时请按需读取。\n";
        File.WriteAllText(skillMd, frontmatter + trimmed + notice, new UTF8Encoding(false));
    }

    private static (string Frontmatter, string Body) SplitFrontmatter(string raw)
    {
        if (!raw.StartsWith("---\n", StringComparison.Ordinal) && !raw.StartsWith("---\r\n", StringComparison.Ordinal))
        {
            return ("", raw);
        }
        var firstNewline = raw.IndexOf('\n');
        if (firstNewline < 0) return ("", raw);
        var pos = firstNewline + 1;
        while (pos < raw.Length)
        {
            var next = raw.IndexOf('\n', pos);
            var lineEnd = next >= 0 ? next : raw.Length;
            var line = raw[pos..lineEnd].TrimEnd('\r');
            if (line == "---")
            {
                var fmEnd = next >= 0 ? next + 1 : raw.Length;
                return (raw[..fmEnd], raw[fmEnd..]);
            }
            if (next < 0) break;
            pos = next + 1;
        }
        return ("", raw);
    }

    internal bool UsesSharedMcpRemoteAuth(DiscoveredPlugin plugin) =>
        plugin.Kind == PluginKind.McpOAuth &&
        plugin.SupportsAntigravity &&
        !string.IsNullOrEmpty(ResolveNodeOrNpx("npx"));

    internal void UpsertCodexConfig(string configPath, List<DiscoveredPlugin> mcpServers)
    {
        var pythonPath = ResolvePythonExecutable();
        var npxPath = ResolveNodeOrNpx("npx");
        var npxCmd = !string.IsNullOrEmpty(npxPath) && (npxPath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || Path.IsPathRooted(npxPath))
            ? npxPath : "npx.cmd";
        var desired = new Dictionary<string, (bool IsHttp, string Url, string Command, string[] Args)>(StringComparer.OrdinalIgnoreCase);

        foreach (var mcp in mcpServers)
        {
            if (mcp.Kind == PluginKind.McpOAuth)
            {
                if (UsesSharedMcpRemoteAuth(mcp))
                {
                    desired[mcp.McpServerName] = (false, "", npxCmd, BuildAntigravityMcpRemoteArgs(mcp));
                }
                else
                {
                    desired[mcp.McpServerName] = (true, mcp.McpUrl, "", Array.Empty<string>());
                }
            }
            else if (mcp.Kind == PluginKind.McpLocalByo && mcp.UsesPythonBridge && !string.IsNullOrEmpty(pythonPath))
            {
                var launcherPath = Path.Combine(env.HubDataRoot, "adapters", mcp.Id + "_launcher.py");
                desired[mcp.McpServerName] = (false, "", pythonPath, new[] { launcherPath });
            }
        }
        if (desired.Count == 0) return;

        var raw = File.Exists(configPath) ? File.ReadAllText(configPath, Encoding.UTF8) : "";
        var lines = raw.Replace("\r\n", "\n").Split('\n');
        var kept = new List<string>();
        var skipping = false;

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                var header = trimmed[1..^1].Trim();
                if (header.StartsWith("mcp_servers.", StringComparison.OrdinalIgnoreCase))
                {
                    var rest = header["mcp_servers.".Length..];
                    var secName = rest.Split('.', 2)[0].Trim().Trim('"', '\'');
                    if (desired.ContainsKey(secName))
                    {
                        skipping = true;
                        continue;
                    }
                }
                skipping = false;
            }
            if (!skipping) kept.Add(line);
        }

        var sb = new StringBuilder();
        var baseText = string.Join("\n", kept).TrimEnd();
        if (baseText.Length > 0) sb.Append(baseText).Append("\n\n");

        foreach (var kv in desired)
        {
            var safeHeader = kv.Key.All(c => char.IsLetterOrDigit(c) || c == '_' || c == '-') ? kv.Key : TomlStr(kv.Key);
            sb.Append($"[mcp_servers.{safeHeader}]\n");
            if (kv.Value.IsHttp)
            {
                sb.Append($"url = {TomlStr(kv.Value.Url)}\n\n");
            }
            else
            {
                var argsToml = string.Join(", ", kv.Value.Args.Select(TomlStr));
                sb.Append($"command = {TomlStr(kv.Value.Command)}\n");
                sb.Append($"args = [{argsToml}]\n\n");
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        File.WriteAllText(configPath, sb.ToString().TrimEnd() + "\n", new UTF8Encoding(false));
    }

    private void MergeClaudeMcpConfig(string claudeJsonPath, List<DiscoveredPlugin> mcpServers)
    {
        var pythonPath = ResolvePythonExecutable();
        var npxPath = ResolveNodeOrNpx("npx");
        var npxCmd = !string.IsNullOrEmpty(npxPath) && (npxPath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || Path.IsPathRooted(npxPath))
            ? npxPath : "npx.cmd";
        Dictionary<string, object> root;
        if (File.Exists(claudeJsonPath))
        {
            root = JsonSerializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(claudeJsonPath, Encoding.UTF8)) ?? new();
        }
        else
        {
            root = new();
        }

        Dictionary<string, object> servers;
        if (root.TryGetValue("mcpServers", out var existingObj) && existingObj is JsonElement el && el.ValueKind == JsonValueKind.Object)
        {
            servers = JsonSerializer.Deserialize<Dictionary<string, object>>(el.GetRawText()) ?? new();
        }
        else
        {
            servers = new();
        }

        foreach (var mcp in mcpServers)
        {
            if (mcp.Kind == PluginKind.McpOAuth)
            {
                if (UsesSharedMcpRemoteAuth(mcp))
                {
                    servers[mcp.McpServerName] = new
                    {
                        command = npxCmd,
                        args = BuildAntigravityMcpRemoteArgs(mcp),
                    };
                }
                else
                {
                    servers[mcp.McpServerName] = new { type = "http", url = mcp.McpUrl };
                }
            }
            else if (mcp.Kind == PluginKind.McpLocalByo && mcp.UsesPythonBridge && !string.IsNullOrEmpty(pythonPath))
            {
                servers[mcp.McpServerName] = new
                {
                    command = pythonPath,
                    args = new[] { Path.Combine(env.HubDataRoot, "adapters", mcp.Id + "_launcher.py") },
                };
            }
        }

        root["mcpServers"] = servers;
        File.WriteAllText(claudeJsonPath, JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true }) + "\n", new UTF8Encoding(false));
    }

    private void CreateBackup(string backupDir)
    {
        Directory.CreateDirectory(backupDir);
        var codexCfg = Path.Combine(env.CodexHome, "config.toml");
        if (File.Exists(codexCfg)) File.Copy(codexCfg, Path.Combine(backupDir, "codex.config.toml"), overwrite: true);

        var claudeCfg = Path.Combine(env.UserHome, ".claude.json");
        if (File.Exists(claudeCfg)) File.Copy(claudeCfg, Path.Combine(backupDir, "claude.json"), overwrite: true);

        var agyPluginsRoot = Path.Combine(env.AntigravityConfigRoot, "plugins");
        var existingDirs = Directory.Exists(agyPluginsRoot)
            ? Directory.GetDirectories(agyPluginsRoot).Select(Path.GetFileName).Where(n => !string.IsNullOrEmpty(n)).ToArray()
            : Array.Empty<string>();
        File.WriteAllLines(Path.Combine(backupDir, "antigravity.existing-plugins.txt"), existingDirs!, new UTF8Encoding(false));
    }

    private async Task<(int ExitCode, string StdOut, string StdErr)> RunLoginProcessAndOpenUrlsAsync(
        string fileName,
        string arguments,
        int timeoutMs,
        Action<string>? onStatus,
        Action<string>? onAuthUrl,
        CancellationToken cancellation,
        bool autoOpenUrls = true,
        string? ignoredUrl = null)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            },
        };

        var outBuf = new StringBuilder();
        var errBuf = new StringBuilder();
        var openedUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void HandleLine(string? line, StringBuilder buf)
        {
            if (line is null) return;
            buf.AppendLine(line);
            if (IsNonAuthDiagnosticLine(line)) return;
            foreach (Match m in Regex.Matches(line, @"https://[^\s""'<>]+"))
            {
                var url = m.Value.TrimEnd('.', ',', ')', ']', '"', '\'');
                if (IsLikelyAuthUrl(url, ignoredUrl) && openedUrls.Add(url))
                {
                    onAuthUrl?.Invoke(url);
                    onStatus?.Invoke("已为您打开浏览器授权页；若浏览器未弹出或被关闭，可点右侧「重新打开授权页 ↗」。");
                    if (autoOpenUrls)
                    {
                        try
                        {
                            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                        }
                        catch { }
                    }
                }
            }
        }

        process.OutputDataReceived += (_, e) => HandleLine(e.Data, outBuf);
        process.ErrorDataReceived += (_, e) => HandleLine(e.Data, errBuf);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeoutCts.CancelAfter(timeoutMs);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            if (cancellation.IsCancellationRequested) throw;
            return (-1, outBuf.ToString(), errBuf.ToString());
        }
        cancellation.ThrowIfCancellationRequested();
        return (process.ExitCode, outBuf.ToString(), errBuf.ToString());
    }

    internal static string ResolveCachedMcpRemoteClientJs(string userHome, string? localAppData = null)
    {
        var roots = new List<string>();
        var envLocal = string.IsNullOrWhiteSpace(localAppData)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : localAppData;
        if (!string.IsNullOrWhiteSpace(envLocal))
        {
            roots.Add(Path.Combine(envLocal, "npm-cache", "_npx"));
        }
        if (!string.IsNullOrWhiteSpace(userHome))
        {
            roots.Add(Path.Combine(userHome, "AppData", "Local", "npm-cache", "_npx"));
        }

        string bestPath = "";
        var bestTime = DateTime.MinValue;
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (var sub in Directory.GetDirectories(root))
                {
                    var candidate = Path.Combine(sub, "node_modules", "mcp-remote", "dist", "client.js");
                    if (!File.Exists(candidate)) continue;
                    var mtime = File.GetLastWriteTimeUtc(candidate);
                    if (mtime >= bestTime)
                    {
                        bestTime = mtime;
                        bestPath = candidate;
                    }
                }
            }
            catch { }
        }
        return bestPath;
    }

    private string ResolveNodeOrNpx(string tool)
    {
        var found = env.ResolveExecutable(tool);
        if (!string.IsNullOrEmpty(found)) return found;
        var ext = tool.Equals("node", StringComparison.OrdinalIgnoreCase) ? ".exe" : ".cmd";
        var wbBin = Path.Combine(env.WorkBuddyRoot, "binaries", "node", "versions", "current", tool + ext);
        return File.Exists(wbBin) ? wbBin : "";
    }

    private string ResolvePythonExecutable()
    {
        var found = env.ResolveExecutable("python");
        if (!string.IsNullOrEmpty(found) && !found.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase)) return found;
        var wbPy = Path.Combine(env.WorkBuddyRoot, "binaries", "python", "versions", "current", "python.exe");
        return File.Exists(wbPy) ? wbPy : found;
    }

    internal static string? FindOnPath(string name)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        var candidates = name.Contains('.')
            ? new[] { name }
            : new[] { name + ".exe", name + ".cmd", name + ".bat", name };

        foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var cand in candidates)
            {
                try
                {
                    var full = Path.Combine(dir, cand);
                    if (File.Exists(full)) return full;
                }
                catch { }
            }
        }
        return null;
    }

    private static bool ShouldSkipInternalPlugin(string pluginKey)
    {
        var name = pluginKey.Split('@')[0];
        if (InternalPluginNames.Contains(name)) return true;
        return InternalPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryReadTokenSetup(JsonDocument? manifestDoc, string serverName, string installPath, DiscoveredPlugin plugin)
    {
        if (manifestDoc is null) return false;
        var root = manifestDoc.RootElement;
        if (!root.TryGetProperty("extensions", out var ext) ||
            !ext.TryGetProperty("ai.workbuddy", out var wb) ||
            !wb.TryGetProperty("setup", out var setup) ||
            !setup.TryGetProperty("mcpServers", out var servers) ||
            !servers.TryGetProperty(serverName, out var srv) ||
            !srv.TryGetProperty("auth", out var auth))
        {
            return false;
        }

        if (ReadString(auth, "type") != "token") return false;
        var schemaRel = ReadString(auth, "schema");
        if (!string.IsNullOrEmpty(schemaRel))
        {
            var schemaFull = Path.GetFullPath(Path.Combine(installPath, schemaRel));
            if (File.Exists(schemaFull))
            {
                using var schemaDoc = JsonDocument.Parse(File.ReadAllText(schemaFull, Encoding.UTF8));
                var sroot = schemaDoc.RootElement;
                plugin.ByoTitle = ReadString(sroot, "title") ?? plugin.DisplayName + " 配置";
                plugin.ByoDescription = ReadString(sroot, "description") ?? "";
                plugin.ByoDocUrl = ReadString(sroot, "docUrl") ?? "";
                if (sroot.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Array)
                {
                    foreach (var f in fields.EnumerateArray())
                    {
                        var key = ReadString(f, "key") ?? "";
                        if (string.IsNullOrEmpty(key)) continue;
                        plugin.TokenFields.Add(new TokenFieldSpec(
                            key,
                            ReadString(f, "label") ?? key,
                            ReadString(f, "description") ?? "",
                            string.Equals(ReadString(f, "type"), "password", StringComparison.OrdinalIgnoreCase),
                            f.TryGetProperty("required", out var rq) && rq.ValueKind == JsonValueKind.True,
                            ReadString(f, "placeholder") ?? ""));
                    }
                    return plugin.TokenFields.Count > 0;
                }
            }
        }

        if (auth.TryGetProperty("headers", out var headers) && headers.ValueKind == JsonValueKind.Object)
        {
            foreach (var h in headers.EnumerateObject())
            {
                var fieldKey = ReadString(h.Value, "field");
                if (!string.IsNullOrEmpty(fieldKey))
                {
                    plugin.TokenFields.Add(new TokenFieldSpec(fieldKey, fieldKey, "", true, true, ""));
                }
            }
        }
        return plugin.TokenFields.Count > 0;
    }

    private static HashSet<string> ParseCodexMcpNames(string configPath)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(configPath)) return names;
        foreach (var raw in File.ReadAllLines(configPath, Encoding.UTF8))
        {
            var t = raw.Trim();
            if (t.StartsWith("[mcp_servers.", StringComparison.OrdinalIgnoreCase) && t.EndsWith(']'))
            {
                var header = t[1..^1]["mcp_servers.".Length..];
                var name = header.Split('.', 2)[0].Trim().Trim('"', '\'');
                if (name.Length > 0) names.Add(name);
            }
        }
        return names;
    }

    private static HashSet<string> ParseAntigravityPluginMcps(string mcpConfigPath)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(mcpConfigPath)) return names;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(mcpConfigPath, Encoding.UTF8));
            if (doc.RootElement.TryGetProperty("mcpServers", out var servers) && servers.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in servers.EnumerateObject()) names.Add(p.Name);
            }
        }
        catch { }
        return names;
    }

    private static HashSet<string> ParseClaudeMcps(string claudeJsonPath)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(claudeJsonPath)) return names;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(claudeJsonPath, Encoding.UTF8));
            if (doc.RootElement.TryGetProperty("mcpServers", out var servers) && servers.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in servers.EnumerateObject()) names.Add(p.Name);
            }
        }
        catch { }
        return names;
    }

    internal static string McpRemoteServerHash(string mcpUrl) =>
        Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(mcpUrl.Trim()))).ToLowerInvariant();

    internal static int PickFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    internal static void ClearStaleMcpRemoteClientInfo(string userHome, string mcpUrl)
    {
        if (string.IsNullOrWhiteSpace(userHome) || string.IsNullOrWhiteSpace(mcpUrl)) return;
        if (HasMcpRemoteToken(userHome, mcpUrl)) return;
        var authRoot = Path.Combine(userHome, ".mcp-auth");
        if (!Directory.Exists(authRoot)) return;
        try
        {
            var hash = McpRemoteServerHash(mcpUrl);
            foreach (var dir in Directory.GetDirectories(authRoot, "mcp-remote-*"))
            {
                var clientFile = Path.Combine(dir, $"{hash}_client_info.json");
                if (!File.Exists(clientFile)) continue;
                try { File.Delete(clientFile); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsOfflineTokenRejected(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return text.Contains("Offline tokens not allowed", StringComparison.OrdinalIgnoreCase) ||
               (text.Contains("offline_access", StringComparison.OrdinalIgnoreCase) &&
                (text.Contains("invalid_scope", StringComparison.OrdinalIgnoreCase) ||
                 text.Contains("not allowed", StringComparison.OrdinalIgnoreCase)));
    }

    internal string EnsureNoOfflineClientMetadataFile()
    {
        var adaptersDir = Path.Combine(env.HubDataRoot, "adapters");
        Directory.CreateDirectory(adaptersDir);
        var path = Path.Combine(adaptersDir, "no-offline-client-metadata.json");
        const string desired = "{\"grant_types\":[\"authorization_code\"]}";
        if (!File.Exists(path) || !string.Equals(File.ReadAllText(path, Encoding.UTF8), desired, StringComparison.Ordinal))
        {
            File.WriteAllText(path, desired, new UTF8Encoding(false));
        }
        return path;
    }

    internal bool RequiresNoOfflineAccess(DiscoveredPlugin plugin)
    {
        if (!string.IsNullOrWhiteSpace(plugin.McpUrl) &&
            plugin.McpUrl.Contains("pkulaw.com", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var markerPath = Path.Combine(env.HubDataRoot, "adapters", "no-offline-plugins.txt");
        if (!File.Exists(markerPath) || string.IsNullOrWhiteSpace(plugin.Id)) return false;
        try
        {
            return File.ReadAllLines(markerPath, Encoding.UTF8)
                .Any(l => l.Trim().Equals(plugin.Id.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    private void RecordNoOfflineAccessPlugin(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) return;
        var adaptersDir = Path.Combine(env.HubDataRoot, "adapters");
        Directory.CreateDirectory(adaptersDir);
        var markerPath = Path.Combine(adaptersDir, "no-offline-plugins.txt");
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(markerPath))
        {
            try
            {
                foreach (var l in File.ReadAllLines(markerPath, Encoding.UTF8))
                {
                    if (!string.IsNullOrWhiteSpace(l)) set.Add(l.Trim());
                }
            }
            catch { }
        }
        if (set.Add(pluginId.Trim()))
        {
            File.WriteAllLines(markerPath, set.OrderBy(s => s, StringComparer.OrdinalIgnoreCase), new UTF8Encoding(false));
        }
    }

    internal string[] BuildAntigravityMcpRemoteArgs(DiscoveredPlugin plugin)
    {
        if (!RequiresNoOfflineAccess(plugin))
        {
            return new[] { "-y", "mcp-remote@latest", plugin.McpUrl };
        }
        return new[]
        {
            "-y",
            "mcp-remote@latest",
            plugin.McpUrl,
            "--static-oauth-client-metadata",
            "@" + EnsureNoOfflineClientMetadataFile(),
        };
    }

    private void EnsureAntigravityPluginMcpArgsUpToDate(DiscoveredPlugin plugin)
    {
        if (plugin.Kind != PluginKind.McpOAuth || string.IsNullOrWhiteSpace(plugin.McpServerName)) return;
        try
        {
            var cfgPath = Path.Combine(env.AntigravityConfigRoot, "plugins", AntigravityPluginDirName(plugin), "mcp_config.json");
            if (!File.Exists(cfgPath)) return;
            var raw = File.ReadAllText(cfgPath, Encoding.UTF8);
            if (raw.Contains("--static-oauth-client-metadata", StringComparison.Ordinal)) return;

            var npxPath = ResolveNodeOrNpx("npx");
            var cmd = !string.IsNullOrEmpty(npxPath) && (npxPath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || Path.IsPathRooted(npxPath))
                ? npxPath : "npx.cmd";
            var serverDict = new Dictionary<string, object>
            {
                [plugin.McpServerName] = new
                {
                    command = cmd,
                    args = BuildAntigravityMcpRemoteArgs(plugin),
                },
            };
            var updatedJson = JsonSerializer.Serialize(new { mcpServers = serverDict }, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(cfgPath, updatedJson + "\n", new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void TouchAntigravityPluginMcpConfig(DiscoveredPlugin plugin)
    {
        try
        {
            var cfgPath = Path.Combine(env.AntigravityConfigRoot, "plugins", AntigravityPluginDirName(plugin), "mcp_config.json");
            if (File.Exists(cfgPath))
            {
                File.SetLastWriteTimeUtc(cfgPath, DateTime.UtcNow);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static bool HasMcpRemoteToken(string userHome, string mcpUrl)
    {
        if (string.IsNullOrWhiteSpace(userHome) || string.IsNullOrWhiteSpace(mcpUrl)) return false;
        var authRoot = Path.Combine(userHome, ".mcp-auth");
        if (!Directory.Exists(authRoot)) return false;
        try
        {
            var hash = McpRemoteServerHash(mcpUrl);
            foreach (var dir in Directory.GetDirectories(authRoot, "mcp-remote-*").OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                var tokenFile = Path.Combine(dir, $"{hash}_tokens.json");
                if (!File.Exists(tokenFile)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(tokenFile, Encoding.UTF8));
                    var root = doc.RootElement;
                    if ((root.TryGetProperty("access_token", out var at) && at.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(at.GetString())) ||
                        (root.TryGetProperty("refresh_token", out var rt) && rt.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(rt.GetString())))
                    {
                        return true;
                    }
                }
                catch { }
            }
        }
        catch { }
        return false;
    }

    private static bool IsRealDirectory(string path)
    {
        if (!Directory.Exists(path)) return false;
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
        }
        catch
        {
            return false;
        }
    }

    private static void CopyDirectoryClean(string sourceDir, string destDir)
    {
        // Convert any legacy Junction cleanly first without removing/recreating live real directories
        if (Directory.Exists(destDir))
        {
            var info = new DirectoryInfo(destDir);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                info.Delete(recursive: false);
            }
        }
        Directory.CreateDirectory(destDir);

        var desiredFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var name = Path.GetFileName(file);
            if (IgnoredFileNames.Contains(name) ||
                name.EndsWith(".pyc", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            desiredFiles.Add(name);
            File.Copy(file, Path.Combine(destDir, name), overwrite: true);
        }

        var desiredDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sub in Directory.GetDirectories(sourceDir))
        {
            var name = Path.GetFileName(sub);
            if (IgnoredDirNames.Contains(name)) continue;
            desiredDirs.Add(name);
            CopyDirectoryClean(sub, Path.Combine(destDir, name));
        }

        // Remove stale entries inside destDir in-place (never creates a .__tmp sibling)
        foreach (var existingFile in Directory.GetFiles(destDir))
        {
            if (!desiredFiles.Contains(Path.GetFileName(existingFile)))
            {
                try { File.Delete(existingFile); } catch { }
            }
        }
        foreach (var existingDir in Directory.GetDirectories(destDir))
        {
            if (!desiredDirs.Contains(Path.GetFileName(existingDir)))
            {
                try { RemoveJunctionOrDir(existingDir); } catch { }
            }
        }
    }

    internal static void EnsureDirectoryJunction(string linkPath, string targetPath)
    {
        var fullTarget = Path.GetFullPath(targetPath);
        if (Directory.Exists(linkPath))
        {
            var info = new DirectoryInfo(linkPath);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                var resolved = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                if (string.Equals(resolved?.TrimEnd('\\'), fullTarget.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
            RemoveJunctionOrDir(linkPath);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);
        var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{linkPath}\" \"{fullTarget}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            throw new IOException($"无法创建目录链接 {linkPath} -> {fullTarget}: {proc.StandardError.ReadToEnd()}");
        }
    }

    private static void RemoveJunctionOrDir(string path)
    {
        if (!Directory.Exists(path)) return;
        var info = new DirectoryInfo(path);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            info.Delete(recursive: false);
        }
        else
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private static string TomlStr(string value)
    {
        var escaped = value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t");
        return $"\"{escaped}\"";
    }

    private static string? ReadString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string? ReadNestedWin32(JsonElement root, params string[] path)
    {
        var cur = root;
        foreach (var p in path)
        {
            if (!cur.TryGetProperty(p, out cur)) return null;
        }
        return ReadString(cur, "win32") ?? ReadString(cur, "linux") ?? ReadString(cur, "darwin");
    }

    private static string ExtractBinaryName(string commandLine, string fallback)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return fallback;
        var first = commandLine.Trim().Split(' ', 2)[0];
        return Path.GetFileNameWithoutExtension(first);
    }

    private static string ExtractLoginArgs(string fullCommand, string binName)
    {
        if (string.IsNullOrWhiteSpace(fullCommand)) return "auth status";
        var parts = fullCommand.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 1 ? parts[1] : "";
    }

    internal static bool IsNonAuthDiagnosticLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return true;
        foreach (var marker in new[]
        {
            "Discovered authorization server",
            "Starting mcp-remote",
            "Connecting to remote server",
            "Probing MCP server",
            "Using authorization server",
            "Fetching Protected Resource Metadata",
            "Fetching authorization server metadata",
            "metadataUrl",
            "/.well-known/",
        })
        {
            if (line.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    internal static bool IsLikelyAuthUrl(string url, string? ignoredUrl = null)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!string.IsNullOrWhiteSpace(ignoredUrl) &&
            url.TrimEnd('/').Equals(ignoredUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (url.Contains("/.well-known/", StringComparison.OrdinalIgnoreCase)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var path = uri.AbsolutePath;
        var query = uri.Query;
        if (path.Contains("/auth/realms/", StringComparison.OrdinalIgnoreCase) &&
            !path.Contains("/protocol/", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrEmpty(query))
        {
            return false;
        }

        foreach (var qMarker in new[] { "client_id=", "response_type=", "code_challenge=", "redirect_uri=", "state=" })
        {
            if (query.Contains(qMarker, StringComparison.OrdinalIgnoreCase)) return true;
        }

        foreach (var pMarker in new[]
        {
            "/authorize", "/openid-connect/auth", "/oauth/authorize", "/oauth2/authorize",
            "/login", "/signin", "/sso", "qrcode", "/device",
            "open.weixin", "open.feishu", "open.dingtalk",
        })
        {
            if (url.Contains(pMarker, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool IsInformationalMcpRemoteLine(string line)
    {
        foreach (var marker in new[]
        {
            "Using callback port",
            "Using specified callback port",
            "Using auth callback timeout",
            "Discovering OAuth",
            "Discovered authorization server",
            "Connecting to remote server",
            "Using transport strategy",
            "Authorizing with the scope",
            "Initializing auth coordination",
            "Please authorize this client",
            "Browser opened automatically",
        })
        {
            if (line.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    internal static string FirstUsefulLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        if (text.Contains("redirect_uri does not match any trusted platform", StringComparison.OrdinalIgnoreCase))
        {
            return "官方服务器限制了第三方回调地址（仅限受信任平台）";
        }

        var lines = text.Replace("\r\n", "\n").Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();

        foreach (var t in lines)
        {
            if (t.StartsWith("at ", StringComparison.Ordinal) || IsInformationalMcpRemoteLine(t)) continue;
            if (t.Contains("Fatal error", StringComparison.OrdinalIgnoreCase) ||
                t.Contains("RegistrationRejectedError", StringComparison.OrdinalIgnoreCase) ||
                t.Contains("Error:", StringComparison.OrdinalIgnoreCase) ||
                t.Contains("403", StringComparison.Ordinal) ||
                t.Contains("401", StringComparison.Ordinal) ||
                t.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                t.Contains("rejected", StringComparison.OrdinalIgnoreCase) ||
                t.Contains("denied", StringComparison.OrdinalIgnoreCase) ||
                t.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
                t.Contains("timeout", StringComparison.OrdinalIgnoreCase))
            {
                return t;
            }
        }

        foreach (var t in lines)
        {
            if (t.StartsWith("http", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("at ", StringComparison.Ordinal) ||
                IsInformationalMcpRemoteLine(t))
            {
                continue;
            }
            return t;
        }
        return "";
    }
}
