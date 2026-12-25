using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AIFirst.Workspace;

internal static class UpdateSelfTests
{
    internal static async Task HandoffAsync(string fixtureDirectory, string configuration, string report)
    {
        var existing = UpdatePackage.Read(AppContext.BaseDirectory, UpdateClient.CurrentVersion);
        if (UpdateRunner.IsInstalled(AppContext.BaseDirectory) || !existing.Files.Any(file => file.Path.EndsWith("/WorkspaceWindowFixture.dll", StringComparison.Ordinal))) throw new InvalidDataException("更新交接测试仅允许隔离的 WindowFixture 工具包。");
        using var client = FixtureClient(fixtureDirectory);
        var release = await client.CheckAsync(CancellationToken.None) ?? throw new InvalidDataException("隔离测试包没有更高版本。");
        var job = await UpdateRunner.PrepareAsync(client, release, new Progress<double>(), CancellationToken.None, configuration);
        await UpdateRunner.StartAsync(job);
        File.WriteAllText(report, JsonSerializer.Serialize(new { handedOff = true, job, target = AppContext.BaseDirectory, previousVersion = existing.Version, version = release.Version }, UpdatePackage.Json));
    }

    internal static UpdateClient FixtureClient(string directory)
    {
        var manifest = UpdatePackage.Read(directory);
        var version = manifest.Version;
        var files = new Dictionary<string, string>
        {
            ["AI-First-Tools-Setup-" + version + ".exe"] = Path.Combine(directory, "..", "fixture-setup.exe"),
            ["AI-First-Tools-Portable-" + version + "-win-x64.zip"] = Path.Combine(directory, "..", "fixture-portable.zip"),
            ["SHA256SUMS.txt"] = Path.Combine(directory, "..", "fixture-checksums.txt")
        };
        var metadata = new[] { new { tag_name = "v" + version, published_at = "2026-10-12T00:00:00Z", draft = false, prerelease = true, assets = files.Select(entry =>
        {
            using var stream = File.OpenRead(entry.Value);
            return new { name = entry.Key, state = "uploaded", browser_download_url = UpdateClient.Repository + "/releases/download/v" + version + "/" + entry.Key, size = new FileInfo(entry.Value).Length, digest = "sha256:" + Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant() };
        }).ToArray() } };
        return new UpdateClient(new FakeHttp(address =>
        {
            if (address == UpdateClient.ReleasesApi) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(metadata)) };
            var name = Path.GetFileName(new Uri(address).AbsolutePath);
            return files.TryGetValue(name, out var path) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(File.OpenRead(path)) } : new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
    }

    internal static void Run(Action<string, Action> check, Action<bool> require, string root)
    {
        string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var digest = Hash(Encoding.UTF8.GetBytes("fixture"));
        object Release(string version, bool draft = false, bool preview = false, bool incomplete = false, string? source = null)
        {
            var names = new[] { "AI-First-Tools-Setup-" + version + ".exe", "AI-First-Tools-Portable-" + version + "-win-x64.zip", "SHA256SUMS.txt" };
            return new { tag_name = "v" + version, published_at = "2026-10-12T00:00:00Z", draft, prerelease = preview, assets = names.Take(incomplete ? 2 : 3).Select(name => new { name, state = "uploaded", browser_download_url = (source ?? UpdateClient.Repository) + "/releases/download/v" + version + "/" + name, size = 7, digest = "sha256:" + digest }) };
        }
        UpdateRelease? Select(params object[] releases) => UpdateClient.SelectRelease(JsonSerializer.Serialize(releases), "0.3.7");
        void Reject(Action action)
        {
            var rejected = false;
            try { action(); }
            catch (Exception exception) when (exception is InvalidDataException or ArgumentException or IOException or JsonException) { rejected = true; }
            require(rejected);
        }
        check("Updater compares numeric versions instead of text order", () => require(Select(Release("0.3.8"), Release("0.3.10"))?.Version == "0.3.10"));
        check("Updater detects published preview releases as well as stable releases", () => require(Select(Release("0.3.8", preview: true))?.Version == "0.3.8"));
        check("Updater ignores drafts, same versions, older versions and incomplete uploads", () => require(Select(Release("0.3.6"), Release("0.3.7"), Release("0.3.9", draft: true), Release("0.3.10", incomplete: true)) is null));
        check("Updater rejects release assets from another repository", () => require(Select(Release("0.3.8", source: "https://github.com/other/project")) is null));
        check("Updater skips malformed tags and missing release properties", () => require(Select(Release("1.0.0-beta.1"), Release("00.3.9"), new { tag_name = (string?)null, draft = false, published_at = "today" }) is null));
        check("Updater rejects non-array metadata without installing anything", () => Reject(() => UpdateClient.SelectRelease("{}", "0.3.7")));
        check("Updater ignores duplicate assets and missing SHA256 digests", () =>
        {
            var release = JsonSerializer.SerializeToNode(Release("0.3.8"))!;
            var assets = release["assets"]!.AsArray();
            assets.Add(assets[0]!.DeepClone());
            require(UpdateClient.SelectRelease("[" + release.ToJsonString() + "]", "0.3.7") is null);
            assets.RemoveAt(3);
            assets[0]!["digest"] = null;
            require(UpdateClient.SelectRelease("[" + release.ToJsonString() + "]", "0.3.7") is null);
        });
        check("Updater only follows HTTPS GitHub release download redirects", () =>
        {
            require(UpdateClient.AllowedAddress(new Uri("https://release-assets.githubusercontent.com/file?token=fixture"), true));
            foreach (var address in new[] { "http://github.com/feifeigong/ai-first-tools/releases/download/test", "https://evil.example/file", "https://github.com:8443/feifeigong/ai-first-tools/releases/download/test", "https://user:password@github.com/feifeigong/ai-first-tools/releases/download/test", "https://github.com/other/project/releases/download/test" }) require(!UpdateClient.AllowedAddress(new Uri(address), true));
        });
        check("Updater verifies checksum names and values without accepting duplicates", () =>
        {
            var asset = new UpdateAsset("fixture.zip", "", 7, digest);
            UpdateClient.ValidateChecksums(digest + "  fixture.zip\r\n", asset);
            Reject(() => UpdateClient.ValidateChecksums(digest + "  another.zip", asset));
            Reject(() => UpdateClient.ValidateChecksums(digest + "  fixture.zip\n" + digest + "  fixture.zip", asset));
        });
        var downloads = Path.Combine(root, "update-downloads");
        Directory.CreateDirectory(downloads);
        var payload = Encoding.UTF8.GetBytes("synthetic release payload");
        var version = "0.3.8";
        var portableName = "AI-First-Tools-Portable-" + version + "-win-x64.zip";
        var setupName = "AI-First-Tools-Setup-" + version + ".exe";
        var payloadHash = Hash(payload);
        var checksumBytes = Encoding.UTF8.GetBytes(payloadHash + "  " + portableName + "\n" + payloadHash + "  " + setupName + "\n");
        UpdateAsset Asset(string name, byte[] bytes) => new(name, UpdateClient.Repository + "/releases/download/v" + version + "/" + name, bytes.Length, Hash(bytes));
        var downloadable = new UpdateRelease(version, Asset(setupName, payload), Asset(portableName, payload), Asset("SHA256SUMS.txt", checksumBytes));
        FakeHttp Handler(byte[] data) => new(address => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(address.EndsWith("SHA256SUMS.txt", StringComparison.Ordinal) ? checksumBytes : data) });
        void Download(UpdateClient client, string filename, CancellationToken cancellation = default) => Task.Run(() => client.DownloadAsync(downloadable, downloadable.Portable, Path.Combine(downloads, filename), null, cancellation)).GetAwaiter().GetResult();
        check("Updater streams and verifies both checksum file and downloaded package", () =>
        {
            using var client = new UpdateClient(Handler(payload));
            Download(client, "good.zip");
            require(File.ReadAllBytes(Path.Combine(downloads, "good.zip")).SequenceEqual(payload));
        });
        check("Updater removes a partial download after a size or hash mismatch", () =>
        {
            using var client = new UpdateClient(Handler(new byte[payload.Length]));
            Reject(() => Download(client, "bad.zip"));
            require(!File.Exists(Path.Combine(downloads, "bad.zip")) && !File.Exists(Path.Combine(downloads, "bad.zip.partial")));
            using var shortClient = new UpdateClient(Handler(payload[..^1]));
            Reject(() => Download(shortClient, "short.zip"));
        });
        check("Updater does not trust a tampered checksum file", () =>
        {
            using var client = new UpdateClient(new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[checksumBytes.Length]) }));
            Reject(() => Download(client, "checksums-tampered.zip"));
        });
        check("Updater cancellation never leaves an installable package", () =>
        {
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            using var client = new UpdateClient(Handler(payload));
            var stopped = false;
            try { Download(client, "cancelled.zip", cancelled.Token); } catch (OperationCanceledException) { stopped = true; }
            require(stopped && !File.Exists(Path.Combine(downloads, "cancelled.zip")));
        });
        check("Updater refuses a redirect to an unrelated download host", () =>
        {
            using var client = new UpdateClient(new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://evil.example/download") } }));
            Reject(() => Download(client, "redirect.zip"));
        });
        check("Updater reports unavailable and rate limited metadata without downloading", () =>
        {
            using var client = new UpdateClient(new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)));
            var rejected = false;
            try { Task.Run(() => client.CheckAsync(CancellationToken.None)).GetAwaiter().GetResult(); } catch (HttpRequestException) { rejected = true; }
            require(rejected);
        });
        check("Automatic checks repeat after ten minutes and wake checks are throttled", () =>
        {
            var now = DateTimeOffset.UtcNow;
            var schedule = new UpdateCheckSchedule();
            require(schedule.IsDue(now));
            schedule.Started(now); schedule.Succeeded(now);
            require(!schedule.IsDue(now.AddMinutes(9)) && schedule.IsDue(now.AddMinutes(10)));
            require(!schedule.IsDue(now.AddSeconds(119), true) && schedule.IsDue(now.AddMinutes(2), true));
            require(new UpdateCheckSchedule().IsDue(now.AddSeconds(1)));
        });
        check("Automatic failures retry with backoff and wake never bypasses rate limits", () =>
        {
            var now = DateTimeOffset.UtcNow;
            var schedule = new UpdateCheckSchedule();
            foreach (var minutes in new[] { 1, 5, 15, 60, 60 })
            {
                schedule.Started(now); schedule.Failed(now, false);
                require(!schedule.IsDue(now.AddMinutes(minutes).AddSeconds(-1), true));
                now = now.AddMinutes(minutes);
                require(schedule.IsDue(now));
            }
            schedule.Started(now); schedule.Failed(now, true);
            require(!schedule.IsDue(now.AddMinutes(59), true) && schedule.IsDue(now.AddHours(1)));
            schedule.Succeeded(now); schedule.Started(now); schedule.Failed(now, false);
            require(schedule.IsDue(now.AddMinutes(1)));
        });
        void Wait(Task task)
        {
            if (!task.IsCompleted)
            {
                var frame = new System.Windows.Threading.DispatcherFrame();
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                _ = task.ContinueWith(_ => dispatcher.BeginInvoke(() => frame.Continue = false));
                System.Windows.Threading.Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
        }
        check("New release published while open only lights up the top pill, and one click starts the download", () =>
        {
            var area = Path.Combine(root, "automatic-release");
            Directory.CreateDirectory(Path.Combine(area, "updates"));
            var now = DateTimeOffset.UtcNow;
            File.WriteAllText(Path.Combine(area, "updates", "checked-at.txt"), now.ToString("O"));
            File.WriteAllText(Path.Combine(area, "updates", "latest-release.json"), "null");
            var requests = 0;
            var window = new MainWindow(Path.Combine(area, "tools.json"), null, null, true,
                new UpdateClient(new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(++requests == 1 ? "[]" : JsonSerializer.Serialize(new[] { Release("9.9.9") })) })), () => now, allowSyntheticUpdates: true);
            try
            {
                Wait(window.CheckUpdatesAsync(false));
                require(requests == 1);
                now = now.AddMinutes(10);
                Wait(window.CheckUpdatesAsync(false));
                require(requests == 2);
                System.Windows.FrameworkElement Named(string name) => (System.Windows.FrameworkElement)window.FindName(name);
                System.Windows.Controls.TextBlock Text(string name) => (System.Windows.Controls.TextBlock)window.FindName(name);
                // 自动检查只露出顶栏胶囊，不再同时弹一个底部横条
                if (Named("UpdatePillButton").Visibility != System.Windows.Visibility.Visible || Named("UpdateBanner").Visibility != System.Windows.Visibility.Collapsed)
                    throw new InvalidOperationException($"requests={requests} pill={Named("UpdatePillButton").Visibility} banner={Named("UpdateBanner").Visibility} title={Text("UpdateTitle").Text} desc={Text("UpdateDescription").Text}");
                var pill = (System.Windows.Controls.Button)Named("UpdatePillButton");
                require(pill.Height == 28 && pill.VerticalAlignment == System.Windows.VerticalAlignment.Center && pill.Cursor == System.Windows.Input.Cursors.Hand);
                require(System.Windows.Shell.WindowChrome.GetIsHitTestVisibleInChrome(pill));
                // 底部横条里不再有第二个「下载并更新」入口
                require(window.FindName("InstallUpdateButton") is null);
                require(window.FindName("DismissUpdateButton") is null);
                // 点胶囊就是开始下载：不需要再确认一次，失败也只在同一条横条里说明
                Wait(window.StartUpdateAsync());
                require(Text("UpdateTitle").Text == "更新没有开始");
                require(((System.Windows.Controls.Button)window.FindName("UpdateActionButton")).Content.ToString() == "知道了");
                require(Named("UpdateBanner").Visibility == System.Windows.Visibility.Visible);
                require(Named("UpdatePillButton").Visibility == System.Windows.Visibility.Visible);
            }
            finally { window.ReleaseTools(); }
        });
        check("Automatic network failure recovers and shows the update entry without a click", () =>
        {
            var now = DateTimeOffset.UtcNow;
            var requests = 0;
            var window = new MainWindow(Path.Combine(root, "automatic-retry", "tools.json"), null, null, true,
                new UpdateClient(new FakeHttp(_ => ++requests == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new[] { Release("9.9.9") })) })), () => now, allowSyntheticUpdates: true);
            try
            {
                Wait(window.CheckUpdatesAsync(false));
                require(((System.Windows.Controls.TextBlock)window.FindName("UpdateDescription")).Text.Contains("将自动重试"));
                now = now.AddSeconds(59); Wait(window.CheckUpdatesAsync(false, true)); require(requests == 1);
                now = now.AddSeconds(2); Wait(window.CheckUpdatesAsync(false));
                require(requests == 2);
                require(((System.Windows.FrameworkElement)window.FindName("UpdatePillButton")).Visibility == System.Windows.Visibility.Visible);
                require(((System.Windows.FrameworkElement)window.FindName("UpdateBanner")).Visibility == System.Windows.Visibility.Collapsed);
            }
            finally { window.ReleaseTools(); }
        });

        if (App.IsDevelopmentPreview) check("Development preview keeps real update requests disabled", () =>
        {
            var requests = 0;
            var window = new MainWindow(Path.Combine(root, "preview-updates-disabled", "tools.json"), null, null, true,
                new UpdateClient(new FakeHttp(_ => { requests++; return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") }; })));
            try { Wait(window.CheckUpdatesAsync(true)); require(requests == 0); }
            finally { window.ReleaseTools(); }
        });

        PackageManifest Fixture(string directory, string fixtureVersion, params (string Name, string Text)[] files)
        {
            Directory.CreateDirectory(directory);
            var manifest = new PackageManifest(fixtureVersion, new List<PackageFile>());
            foreach (var file in files.Prepend((Name: UpdatePackage.AppExecutable, Text: "synthetic exe " + fixtureVersion)))
            {
                var path = UpdatePackage.Resolve(directory, file.Name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, file.Text);
                var data = File.ReadAllBytes(path);
                manifest.Files.Add(new PackageFile(file.Name, data.Length, Hash(data)));
            }
            File.WriteAllText(Path.Combine(directory, UpdatePackage.ManifestName), JsonSerializer.Serialize(manifest, UpdatePackage.Json));
            return manifest;
        }
        string Area(string name) => Path.Combine(root, "update-" + name);
        check("Portable update replaces publisher files, adds tools and preserves user files", () =>
        {
            var target = Area("replace"); var staged = Area("replace-staged"); var backup = Area("replace-backup");
            Fixture(target, "0.3.7", ("tools/old.txt", "old"));
            Fixture(staged, "0.3.8", ("tools/new.txt", "new"));
            File.WriteAllText(Path.Combine(target, "my-notes.txt"), "user file");
            UpdatePackage.Apply(target, staged, backup);
            require(UpdatePackage.Read(target).Version == "0.3.8" && File.Exists(Path.Combine(target, "tools", "new.txt")) && !File.Exists(Path.Combine(target, "tools", "old.txt")));
            require(File.ReadAllText(Path.Combine(target, "my-notes.txt")) == "user file" && UpdatePackage.Read(backup).Version == "0.3.7");
        });
        check("Portable update rolls back interrupted writes and removes only newly written files", () =>
        {
            var target = Area("rollback"); var staged = Area("rollback-staged"); var backup = Area("rollback-backup");
            Fixture(target, "0.3.7", ("tool.txt", "original"));
            Fixture(staged, "0.3.8", ("new.txt", "new"), ("tool.txt", "changed"));
            File.WriteAllText(Path.Combine(target, "user.txt"), "untouched");
            Reject(() => UpdatePackage.Apply(target, staged, backup, count => { if (count == 3) throw new IOException("synthetic interruption"); }));
            require(UpdatePackage.Read(target).Version == "0.3.7" && File.ReadAllText(Path.Combine(target, "tool.txt")) == "original" && !File.Exists(Path.Combine(target, "new.txt")) && File.ReadAllText(Path.Combine(target, "user.txt")) == "untouched");
        });
        check("Updater replaces an unlisted program file when the new release ships that same path", () =>
        {
            var target = Area("adopt"); var staged = Area("adopt-staged"); var backup = Area("adopt-backup");
            Fixture(target, "0.3.7");
            Fixture(staged, "0.3.8", ("tools/auto-resume/_internal/libssl-3.dll", "shipped"));
            var leftover = UpdatePackage.Resolve(target, "tools/auto-resume/_internal/libssl-3.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(leftover)!);
            File.WriteAllText(leftover, "leftover runtime");
            UpdatePackage.Apply(target, staged, backup);
            require(File.ReadAllText(leftover) == "shipped" && File.ReadAllText(Path.Combine(backup, "tools", "auto-resume", "_internal", "libssl-3.dll")) == "leftover runtime");
        });
        check("Portable updater refuses to overwrite an added user file with a newly introduced name", () =>
        {
            var target = Area("collision"); var staged = Area("collision-staged");
            Fixture(target, "0.3.7"); Fixture(staged, "0.3.8", ("notes.txt", "publisher"));
            File.WriteAllText(Path.Combine(target, "notes.txt"), "user notes");
            Reject(() => UpdatePackage.Apply(target, staged, Area("collision-backup")));
            require(UpdatePackage.Read(target).Version == "0.3.7" && File.ReadAllText(Path.Combine(target, "notes.txt")) == "user notes");
        });
        check("Updater leaves byte-identical runtime files untouched and repairs altered copies", () =>
        {
            var target = Area("incremental"); var staged = Area("incremental-staged"); var backup = Area("incremental-backup");
            Fixture(target, "0.3.7", ("runtime.bin", "stable payload"), ("damaged.bin", "good payload"));
            Fixture(staged, "0.3.8", ("runtime.bin", "stable payload"), ("damaged.bin", "good payload"));
            var runtime = Path.Combine(target, "runtime.bin");
            File.SetLastWriteTimeUtc(runtime, new DateTime(2020, 1, 1));
            File.WriteAllText(Path.Combine(target, "damaged.bin"), "damaged copy");
            var changed = UpdatePackage.Apply(target, staged, backup);
            require(!changed.Contains("runtime.bin") && !File.Exists(Path.Combine(backup, "runtime.bin")) && File.GetLastWriteTimeUtc(runtime) == new DateTime(2020, 1, 1));
            require(changed.Contains("damaged.bin") && File.ReadAllText(Path.Combine(target, "damaged.bin")) == "good payload" && File.ReadAllText(Path.Combine(backup, "damaged.bin")) == "damaged copy");
        });
        check("Installed staged update replaces and rolls back its uninstaller with the package", () =>
        {
            var target = Area("installed-stage"); var staged = Area("installed-stage-next"); var backup = Area("installed-stage-backup");
            Fixture(target, "0.3.7", ("stable.bin", "same"));
            Fixture(staged, "0.3.8", ("stable.bin", "same"), ("Uninstall.exe", "next uninstaller"));
            File.WriteAllText(Path.Combine(target, "Uninstall.exe"), "previous uninstaller");
            Reject(() => UpdatePackage.Apply(target, staged, backup, count => { if (count == 3) throw new IOException("synthetic interruption"); }, installed: true));
            require(UpdatePackage.Read(target).Version == "0.3.7" && File.ReadAllText(Path.Combine(target, "Uninstall.exe")) == "previous uninstaller" && File.ReadAllText(Path.Combine(target, "stable.bin")) == "same");
        });
        check("Updater does not delete obsolete publisher files modified by the user", () =>
        {
            var target = Area("modified"); var staged = Area("modified-staged");
            Fixture(target, "0.3.7", ("custom.txt", "original")); Fixture(staged, "0.3.8");
            File.WriteAllText(Path.Combine(target, "custom.txt"), "modified by user");
            UpdatePackage.Apply(target, staged, Area("modified-backup"));
            require(File.ReadAllText(Path.Combine(target, "custom.txt")) == "modified by user");
        });
        check("Updater detects altered staged files before touching the existing program", () =>
        {
            var target = Area("tampered"); var staged = Area("tampered-staged");
            Fixture(target, "0.3.7"); Fixture(staged, "0.3.8");
            File.WriteAllText(Path.Combine(staged, UpdatePackage.AppExecutable), "tampered");
            Reject(() => UpdatePackage.Apply(target, staged, Area("tampered-backup")));
            require(UpdatePackage.Read(target).Version == "0.3.7");
        });
        check("Updater rejects downgrade and same-version replacement", () =>
        {
            var target = Area("downgrade"); var staged = Area("downgrade-staged");
            Fixture(target, "0.3.7"); Fixture(staged, "0.3.6");
            Reject(() => UpdatePackage.Apply(target, staged, Area("downgrade-backup")));
        });
        check("Updater rejects path traversal, Windows reserved names, alternate streams and UNC targets", () =>
        {
            foreach (var path in new[] { "../outside.txt", "tools/../../outside.txt", "C:/file", "tools\\file", "tools/file:stream", "tools/CON.txt", "tools/file.", "tools/file ", "tools//file" }) Reject(() => UpdatePackage.Resolve(root, path));
            Reject(() => UpdatePackage.EnsureNoLinks(@"\\server\share\file"));
        });
        check("Updater rejects duplicate and oversized package manifest entries", () =>
        {
            var manifest = Fixture(Area("manifest"), "0.3.8");
            manifest.Files.Add(manifest.Files[0] with { Path = UpdatePackage.AppExecutable.ToUpperInvariant() });
            Reject(() => UpdatePackage.Validate(root, manifest));
            manifest.Files.RemoveAt(1);
            manifest.Files[0] = manifest.Files[0] with { Size = 2L * 1024 * 1024 * 1024 };
            Reject(() => UpdatePackage.Validate(root, manifest));
        });
        check("Updater extracts only complete verified ZIP packages", () =>
        {
            var staged = Area("zip-source"); Fixture(staged, "0.3.8", ("tools/example.txt", "safe"));
            var zip = Area("good.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
                foreach (var file in Directory.GetFiles(staged, "*", SearchOption.AllDirectories)) archive.CreateEntryFromFile(file, "AI-First-Tools/" + Path.GetRelativePath(staged, file).Replace('\\', '/'));
            require(UpdatePackage.Extract(zip, Area("zip-out"), "0.3.8", CancellationToken.None).Version == "0.3.8");
        });
        check("Updater rejects ZIP traversal and case-insensitive duplicate entries before extraction", () =>
        {
            foreach (var kind in new[] { "traversal", "duplicate", "link" })
            {
                var zip = Area(kind + ".zip");
                using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
                {
                    var entry = archive.CreateEntry(kind == "traversal" ? "AI-First-Tools/../outside.txt" : "AI-First-Tools/file.txt");
                    if (kind == "duplicate") archive.CreateEntry("AI-First-Tools/FILE.txt");
                    if (kind == "link") entry.ExternalAttributes = 0xA000 << 16;
                }
                Reject(() => UpdatePackage.Extract(zip, Area(kind + "-out"), "0.3.8", CancellationToken.None));
                require(!Directory.Exists(Area(kind + "-out")));
            }
        });
        check("Updater runner copies its runtime and brand but not tools or conversations", () =>
        {
            foreach (var name in new[] { UpdatePackage.AppExecutable, "System.dll", "cs/PresentationFramework.resources.dll", "AI一手工具工作台.runtimeconfig.json", "assets/ai-first-logo.ico" }) require(UpdateRunner.IsRunnerFile(new PackageFile(name, 1, digest)));
            foreach (var name in new[] { "tools/dialog-mover/_internal/python.dll", "auth.json", "sessions/conversation.jsonl", "tools.json" }) require(!UpdateRunner.IsRunnerFile(new PackageFile(name, 1, digest)));
        });
        check("Updater refuses helper instructions outside its private cache", () => Reject(() => UpdateRunner.ValidatePlan(Path.Combine(root, "plan.json"), root)));
        check("Update guard is per installation and blocks relaunch without taking over another directory", () =>
        {
            var target = Area("guard");
            using var guard = new Mutex(false, UpdateRunner.GuardName(target));
            require(UpdateRunner.IsUpdating(target) && !UpdateRunner.IsUpdating(Area("other-guard")));
        });
        check("Update progress remains responsive and shows the actual stage and elapsed seconds", () =>
        {
            var job = Area("progress"); Directory.CreateDirectory(job);
            using var progress = new UpdateProgressWindow(job);
            progress.Show();
            progress.SetStage(3, "备份当前版本");
            Wait(Task.Delay(1100));
            require(progress.Window.IsVisible && progress.ElapsedSeconds >= 1 && progress.StageText == "备份当前版本（3/6）");
            progress.SetStage(4, "安装新版本");
            using var status = JsonDocument.Parse(File.ReadAllText(Path.Combine(job, "progress.json")));
            require(status.RootElement.GetProperty("step").GetInt32() == 4 && status.RootElement.GetProperty("elapsedSeconds").GetInt64() >= 1);
        });
        check("Launching during an update activates its existing progress window for the same installation", () =>
        {
            var job = Area("progress-activation"); Directory.CreateDirectory(job);
            using var progress = new UpdateProgressWindow(job);
            progress.Show(); progress.Window.WindowState = System.Windows.WindowState.Minimized;
            using var activation = new InstanceActivation(UpdateRunner.ActivationKey(job), () => progress.Window.Dispatcher.BeginInvoke(progress.Activate));
            var shown = InstanceActivation.ShowExistingAsync(UpdateRunner.ActivationKey(job));
            Wait(shown); Wait(Task.Delay(100));
            require(shown.Result && progress.Window.WindowState == System.Windows.WindowState.Normal);
            require(UpdateRunner.ActivationKey(job) != UpdateRunner.ActivationKey(Area("other-progress")));
        });
        check("A successful update reopens while its complete backup is retained for later housekeeping", () =>
        {
            var job = Area("reopen-before-cleanup"); var backup = Path.Combine(job, "backup"); Directory.CreateDirectory(backup);
            var preserved = Path.Combine(backup, "previous-program.txt"); File.WriteAllText(preserved, "original program");
            var opened = false;
            UpdateRunner.CompleteAndOpen(job, () =>
            {
                require(File.Exists(Path.Combine(job, "completed")) && File.ReadAllText(preserved) == "original program");
                opened = true;
            });
            require(opened && File.Exists(preserved));
        });
        check("Updater retries a gateway timeout and keeps the verified package", () =>
        {
            var version = "0.3.8";
            var payload = Encoding.UTF8.GetBytes("package-bytes");
            var digest = Hash(payload);
            var sums = Encoding.UTF8.GetBytes(digest + "  AI-First-Tools-Setup-" + version + ".exe\n");
            var packageUrl = UpdateClient.Repository + "/releases/download/v" + version + "/AI-First-Tools-Setup-" + version + ".exe";
            var sumsUrl = UpdateClient.Repository + "/releases/download/v" + version + "/SHA256SUMS.txt";
            var packageAttempts = 0;
            using var client = new UpdateClient(new FakeHttp(address =>
            {
                if (address == sumsUrl) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(sums) };
                packageAttempts++;
                return packageAttempts == 1
                    ? new HttpResponseMessage(HttpStatusCode.GatewayTimeout)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            }));
            var release = new UpdateRelease(version,
                new UpdateAsset("AI-First-Tools-Setup-" + version + ".exe", packageUrl, payload.Length, digest),
                new UpdateAsset("AI-First-Tools-Portable-" + version + "-win-x64.zip", UpdateClient.Repository + "/releases/download/v" + version + "/AI-First-Tools-Portable-" + version + "-win-x64.zip", 1, digest),
                new UpdateAsset("SHA256SUMS.txt", sumsUrl, sums.Length, Hash(sums)));
            var destination = Path.Combine(Area("retry-download"), "setup.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            Wait(client.DownloadAsync(release, release.Installer, destination, null, CancellationToken.None));
            require(packageAttempts == 2 && File.ReadAllBytes(destination).AsSpan().SequenceEqual(payload));
        });
        check("Updater selects optional Core delta zip, applies unchanged-file overlay, and falls back when a non-core file differs", () =>
        {
            var ver = "0.4.16";
            var relNode = JsonSerializer.SerializeToNode(Release(ver))!;
            var coreName = "AI-First-Tools-Core-" + ver + "-win-x64.zip";
            relNode["assets"]!.AsArray().Add(JsonSerializer.SerializeToNode(new
            {
                name = coreName,
                state = "uploaded",
                browser_download_url = UpdateClient.Repository + "/releases/download/v" + ver + "/" + coreName,
                size = 123,
                digest = "sha256:" + digest
            }));
            var selected = UpdateClient.SelectRelease("[" + relNode.ToJsonString() + "]", "0.4.15");
            require(selected is not null && selected.Core?.Name == coreName && selected.Core.Size == 123);

            var work = Area("core-delta");
            var targetDir = Path.Combine(work, "target");
            var stagedDir = Path.Combine(work, "staged");
            var backupDir = Path.Combine(work, "backup");
            Directory.CreateDirectory(Path.Combine(targetDir, "tools", "auto-resume"));
            Directory.CreateDirectory(Path.Combine(targetDir, "assets"));

            var oldExe = Encoding.UTF8.GetBytes("exe-v0415");
            var newExe = Encoding.UTF8.GetBytes("exe-v0416");
            var runtimeBytes = Encoding.UTF8.GetBytes("unchanged-runtime-binary");
            var obsoleteBytes = Encoding.UTF8.GetBytes("obsolete-old-asset");
            File.WriteAllBytes(Path.Combine(targetDir, UpdatePackage.AppExecutable), oldExe);
            File.WriteAllBytes(Path.Combine(targetDir, "tools", "auto-resume", "helper.dll"), runtimeBytes);
            File.WriteAllBytes(Path.Combine(targetDir, "assets", "obsolete.txt"), obsoleteBytes);
            File.WriteAllText(Path.Combine(targetDir, "user-note.txt"), "keep-me");
            var prevManifest = new PackageManifest("0.4.15", new List<PackageFile>
            {
                new(UpdatePackage.AppExecutable, oldExe.Length, Hash(oldExe)),
                new("tools/auto-resume/helper.dll", runtimeBytes.Length, Hash(runtimeBytes)),
                new("assets/obsolete.txt", obsoleteBytes.Length, Hash(obsoleteBytes)),
            });
            File.WriteAllText(Path.Combine(targetDir, UpdatePackage.ManifestName), JsonSerializer.Serialize(prevManifest, UpdatePackage.Json));

            var nextManifest = new PackageManifest(ver, new List<PackageFile>
            {
                new(UpdatePackage.AppExecutable, newExe.Length, Hash(newExe)),
                new("tools/auto-resume/helper.dll", runtimeBytes.Length, Hash(runtimeBytes)),
            });
            var coreZip = Path.Combine(work, coreName);
            using (var zip = ZipFile.Open(coreZip, ZipArchiveMode.Create))
            {
                void WriteEntry(string entryPath, byte[] bytes)
                {
                    var entry = zip.CreateEntry("AI-First-Tools/" + entryPath);
                    using var s = entry.Open();
                    s.Write(bytes, 0, bytes.Length);
                }
                WriteEntry(UpdatePackage.AppExecutable, newExe);
                WriteEntry(UpdatePackage.ManifestName, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(nextManifest, UpdatePackage.Json)));
            }

            // Matching non-core file -> ExtractCore succeeds and Apply upgrades only changed files
            var extracted = UpdatePackage.ExtractCore(coreZip, stagedDir, targetDir, ver, CancellationToken.None);
            require(extracted is not null && extracted.Version == ver);
            var written = UpdatePackage.Apply(targetDir, stagedDir, backupDir, installed: true, coreOverlay: true);
            require(File.ReadAllBytes(Path.Combine(targetDir, UpdatePackage.AppExecutable)).SequenceEqual(newExe));
            require(File.ReadAllBytes(Path.Combine(targetDir, "tools", "auto-resume", "helper.dll")).SequenceEqual(runtimeBytes));
            require(!File.Exists(Path.Combine(targetDir, "assets", "obsolete.txt")));
            require(File.ReadAllText(Path.Combine(targetDir, "user-note.txt")) == "keep-me");
            require(written.Contains(UpdatePackage.AppExecutable) && !written.Contains("tools/auto-resume/helper.dll"));

            // Modified non-core file in target -> ExtractCore returns null (automatic full-package fallback)
            var mismatchStage = Path.Combine(work, "staged-mismatch");
            File.WriteAllBytes(Path.Combine(targetDir, "tools", "auto-resume", "helper.dll"), Encoding.UTF8.GetBytes("different-version-binary"));
            require(UpdatePackage.ExtractCore(coreZip, mismatchStage, targetDir, ver, CancellationToken.None) is null);
        });
        check("Universal ZIP-Range delta fetches only changed and self-healed files, rejects tampered entries, and falls back when Range is unavailable", () =>
        {
            var ver = "0.4.17";
            var relNode = JsonSerializer.SerializeToNode(Release(ver))!;
            var manifestName = "AI-First-Tools-Manifest-" + ver + ".json";
            relNode["assets"]!.AsArray().Add(JsonSerializer.SerializeToNode(new
            {
                name = manifestName,
                state = "uploaded",
                browser_download_url = UpdateClient.Repository + "/releases/download/v" + ver + "/" + manifestName,
                size = 88,
                digest = "sha256:" + digest
            }));
            var selected = UpdateClient.SelectRelease("[" + relNode.ToJsonString() + "]", "0.4.16");
            require(selected is not null && selected.Manifest?.Name == manifestName && selected.Manifest.Size == 88);

            var work = Area("range-delta");
            var targetDir = Path.Combine(work, "target");
            var jobDir = Path.Combine(work, "job");
            var stagedDir = Path.Combine(jobDir, "staged");
            var backupDir = Path.Combine(work, "backup");
            Directory.CreateDirectory(Path.Combine(targetDir, "tools", "dialog-mover-v0.4"));
            Directory.CreateDirectory(jobDir);

            // Build a ~512 KB incompressible unchanged binary so full ZIP >> changed delta bytes.
            var rng = new Random(42);
            var bigUnchanged = new byte[512 * 1024];
            rng.NextBytes(bigUnchanged);
            var oldExe = Encoding.UTF8.GetBytes("exe-v0416");
            var newExe = Encoding.UTF8.GetBytes("exe-v0417-fast");
            var newTool = Encoding.UTF8.GetBytes("fixed-dsh-tool-payload");
            var damagedOriginal = Encoding.UTF8.GetBytes("healthy-runtime-file");
            File.WriteAllBytes(Path.Combine(targetDir, UpdatePackage.AppExecutable), oldExe);
            File.WriteAllBytes(Path.Combine(targetDir, "tools", "dialog-mover-v0.4", "unchanged.bin"), bigUnchanged);
            File.WriteAllBytes(Path.Combine(targetDir, "tools", "dialog-mover-v0.4", "healed.dll"), Encoding.UTF8.GetBytes("corrupted-locally"));
            File.WriteAllText(Path.Combine(targetDir, "user-note.txt"), "keep-me");
            var prevManifest = new PackageManifest("0.4.16", new List<PackageFile>
            {
                new(UpdatePackage.AppExecutable, oldExe.Length, Hash(oldExe)),
                new("tools/dialog-mover-v0.4/unchanged.bin", bigUnchanged.Length, Hash(bigUnchanged)),
                new("tools/dialog-mover-v0.4/healed.dll", damagedOriginal.Length, Hash(damagedOriginal)),
            });
            File.WriteAllText(Path.Combine(targetDir, UpdatePackage.ManifestName), JsonSerializer.Serialize(prevManifest, UpdatePackage.Json));

            var nextManifest = new PackageManifest(ver, new List<PackageFile>
            {
                new(UpdatePackage.AppExecutable, newExe.Length, Hash(newExe)),
                new("tools/dialog-mover-v0.4/unchanged.bin", bigUnchanged.Length, Hash(bigUnchanged)),
                new("tools/dialog-mover-v0.4/healed.dll", damagedOriginal.Length, Hash(damagedOriginal)),
                new("tools/dialog-mover-v0.4/new-tool.bin", newTool.Length, Hash(newTool)),
            });
            var manifestBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(nextManifest, UpdatePackage.Json));

            var portablePath = Path.Combine(work, "portable.zip");
            using (var zip = ZipFile.Open(portablePath, ZipArchiveMode.Create))
            {
                void Add(string relPath, byte[] bytes)
                {
                    var e = zip.CreateEntry("AI-First-Tools/" + relPath, CompressionLevel.Optimal);
                    using var s = e.Open();
                    s.Write(bytes, 0, bytes.Length);
                }
                Add(UpdatePackage.AppExecutable, newExe);
                Add("tools/dialog-mover-v0.4/unchanged.bin", bigUnchanged);
                Add("tools/dialog-mover-v0.4/healed.dll", damagedOriginal);
                Add("tools/dialog-mover-v0.4/new-tool.bin", newTool);
                Add(UpdatePackage.ManifestName, manifestBytes);
            }
            var portableBytes = File.ReadAllBytes(portablePath);
            var portableFileName = "AI-First-Tools-Portable-" + ver + "-win-x64.zip";
            var setupFileName = "AI-First-Tools-Setup-" + ver + ".exe";
            var sumsBytes = Encoding.UTF8.GetBytes(
                Hash(portableBytes) + "  " + portableFileName + "\n" +
                Hash(manifestBytes) + "  " + manifestName + "\n" +
                digest + "  " + setupFileName + "\n");
            UpdateAsset MakeAsset(string name, byte[] bytes) => new(name, UpdateClient.Repository + "/releases/download/v" + ver + "/" + name, bytes.Length, Hash(bytes));
            var release = new UpdateRelease(
                ver,
                new UpdateAsset(setupFileName, UpdateClient.Repository + "/releases/download/v" + ver + "/" + setupFileName, 7, digest),
                MakeAsset(portableFileName, portableBytes),
                MakeAsset("SHA256SUMS.txt", sumsBytes),
                null,
                MakeAsset(manifestName, manifestBytes));

            long rangeBytesServed = 0;
            bool allowRange = true;
            using var rangeClient = new UpdateClient(new RangeFakeHttp(request =>
            {
                var uri = request.RequestUri!.AbsoluteUri;
                if (uri.EndsWith("SHA256SUMS.txt", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(sumsBytes) };
                if (uri.EndsWith(manifestName, StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(manifestBytes) };
                if (uri.EndsWith(portableFileName, StringComparison.Ordinal))
                {
                    var range = request.Headers.Range?.Ranges.FirstOrDefault();
                    if (allowRange && range is { From: long from, To: long to })
                    {
                        var len = (int)(to - from + 1);
                        var slice = new byte[len];
                        Buffer.BlockCopy(portableBytes, (int)from, slice, 0, len);
                        Interlocked.Add(ref rangeBytesServed, len);
                        var content = new ByteArrayContent(slice);
                        content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(from, to, portableBytes.Length);
                        return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(portableBytes) };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));

            var delta = Task.Run(() => RemoteZipDelta.TryPrepareAsync(rangeClient, release, targetDir, prevManifest, jobDir, stagedDir, null, CancellationToken.None)).GetAwaiter().GetResult();
            require(delta is not null && delta.Manifest.Version == ver);
            var deltaOk = delta!;
            require(deltaOk.ChangedPaths.Contains(UpdatePackage.AppExecutable) && deltaOk.ChangedPaths.Contains("tools/dialog-mover-v0.4/new-tool.bin") && deltaOk.ChangedPaths.Contains("tools/dialog-mover-v0.4/healed.dll"));
            require(!deltaOk.ChangedPaths.Contains("tools/dialog-mover-v0.4/unchanged.bin"));
            require(deltaOk.DownloadedBytes < 16 * 1024 && rangeBytesServed < portableBytes.Length / 2);

            var unchangedPath = Path.Combine(targetDir, "tools", "dialog-mover-v0.4", "unchanged.bin");
            File.SetLastWriteTimeUtc(unchangedPath, new DateTime(2020, 1, 1));
            var written = UpdatePackage.Apply(targetDir, stagedDir, backupDir, installed: true, coreOverlay: true);
            require(File.ReadAllBytes(Path.Combine(targetDir, UpdatePackage.AppExecutable)).SequenceEqual(newExe));
            require(File.ReadAllBytes(Path.Combine(targetDir, "tools", "dialog-mover-v0.4", "new-tool.bin")).SequenceEqual(newTool));
            require(File.ReadAllBytes(Path.Combine(targetDir, "tools", "dialog-mover-v0.4", "healed.dll")).SequenceEqual(damagedOriginal));
            require(File.GetLastWriteTimeUtc(unchangedPath) == new DateTime(2020, 1, 1));
            require(File.ReadAllText(Path.Combine(targetDir, "user-note.txt")) == "keep-me");
            require(!written.Contains("tools/dialog-mover-v0.4/unchanged.bin"));

            // Server without Range support -> returns null cleanly so UpdateRunner falls back.
            allowRange = false;
            var fallbackJob = Path.Combine(work, "job-fallback");
            Directory.CreateDirectory(fallbackJob);
            var noRange = Task.Run(() => RemoteZipDelta.TryPrepareAsync(rangeClient, release, targetDir, prevManifest, fallbackJob, Path.Combine(fallbackJob, "staged"), null, CancellationToken.None)).GetAwaiter().GetResult();
            require(noRange is null);

            // Tampered ZIP bytes for a changed entry -> SHA-256 verification rejects cleanly.
            allowRange = true;
            var tamperedPortable = Path.Combine(work, "portable-tampered.zip");
            using (var zip = ZipFile.Open(tamperedPortable, ZipArchiveMode.Create))
            {
                void AddT(string relPath, byte[] bytes)
                {
                    var e = zip.CreateEntry("AI-First-Tools/" + relPath, CompressionLevel.Optimal);
                    using var s = e.Open();
                    s.Write(bytes, 0, bytes.Length);
                }
                AddT(UpdatePackage.AppExecutable, Encoding.UTF8.GetBytes("TAMPERED-EVIL!"));
                AddT("tools/dialog-mover-v0.4/unchanged.bin", bigUnchanged);
                AddT("tools/dialog-mover-v0.4/healed.dll", damagedOriginal);
                AddT("tools/dialog-mover-v0.4/new-tool.bin", newTool);
                AddT(UpdatePackage.ManifestName, manifestBytes);
            }
            var tamperedBytes = File.ReadAllBytes(tamperedPortable);
            var tamperedSums = Encoding.UTF8.GetBytes(
                Hash(tamperedBytes) + "  " + portableFileName + "\n" +
                Hash(manifestBytes) + "  " + manifestName + "\n" +
                digest + "  " + setupFileName + "\n");
            var tamperedRelease = new UpdateRelease(
                ver,
                release.Installer,
                MakeAsset(portableFileName, tamperedBytes),
                MakeAsset("SHA256SUMS.txt", tamperedSums),
                null,
                MakeAsset(manifestName, manifestBytes));
            using var tamperedClient = new UpdateClient(new RangeFakeHttp(request =>
            {
                var uri = request.RequestUri!.AbsoluteUri;
                if (uri.EndsWith("SHA256SUMS.txt", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(tamperedSums) };
                if (uri.EndsWith(manifestName, StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(manifestBytes) };
                if (uri.EndsWith(portableFileName, StringComparison.Ordinal) && request.Headers.Range?.Ranges.FirstOrDefault() is { From: long from, To: long to })
                {
                    var len = (int)(to - from + 1);
                    var slice = new byte[len];
                    Buffer.BlockCopy(tamperedBytes, (int)from, slice, 0, len);
                    var content = new ByteArrayContent(slice);
                    content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(from, to, tamperedBytes.Length);
                    return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));
            var tamperedJob = Path.Combine(work, "job-tampered");
            Directory.CreateDirectory(tamperedJob);
            Reject(() => Task.Run(() => RemoteZipDelta.TryPrepareAsync(tamperedClient, tamperedRelease, targetDir, prevManifest, tamperedJob, Path.Combine(tamperedJob, "staged"), null, CancellationToken.None)).GetAwaiter().GetResult());
        });
        check("Updater runner hard-links unchanged runtime DLLs, copies mutated files, and deleting runner preserves target", () =>
        {
            var work = Area("runner-hardlink");
            var targetDir = Path.Combine(work, "target");
            var runnerDir = Path.Combine(work, "runner");
            var manifest = Fixture(targetDir, "0.4.16", ("System.Runtime.dll", "unchanged-runtime-bytes"), ("AI一手工具工作台.dll", "mutated-app-bytes"));
            var mutated = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { UpdatePackage.AppExecutable, "AI一手工具工作台.dll" };
            UpdateRunner.PrepareRunner(targetDir, runnerDir, manifest, mutated, verifySource: false, allowHardLinks: true, CancellationToken.None);
            var runnerDll = Path.Combine(runnerDir, "System.Runtime.dll");
            var runnerApp = Path.Combine(runnerDir, "AI一手工具工作台.dll");
            require(File.Exists(runnerDll) && File.ReadAllText(runnerDll) == "unchanged-runtime-bytes");
            require(File.Exists(runnerApp) && File.ReadAllText(runnerApp) == "mutated-app-bytes");
            UpdatePackage.EnsureNoLinks(runnerDll);
            Directory.Delete(runnerDir, true);
            require(File.ReadAllText(Path.Combine(targetDir, "System.Runtime.dll")) == "unchanged-runtime-bytes");
            require(File.ReadAllText(Path.Combine(targetDir, "AI一手工具工作台.dll")) == "mutated-app-bytes");
        });
    }

    private sealed class RangeFakeHttp : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> respond;
        internal RangeFakeHttp(Func<HttpRequestMessage, HttpResponseMessage> response) => respond = response;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request));
        }
    }

    private sealed class FakeHttp : HttpMessageHandler
    {
        private readonly Func<string, HttpResponseMessage> respond;
        internal FakeHttp(Func<string, HttpResponseMessage> response) => respond = response;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request.RequestUri!.AbsoluteUri));
        }
    }
}
