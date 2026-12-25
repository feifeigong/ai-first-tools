using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;

namespace AIFirst.Workspace;

internal sealed record UpdatePlan(string Target, int ParentId, long ParentStarted, string PreviousVersion, string Version, bool Installed, string PackageName, long PackageSize, string PackageHash, string? Configuration = null, string? Tool = null, bool StagedInstaller = false, bool CoreUpdate = false, bool DeltaUpdate = false);
internal sealed record PreparedJobPointer(string Target, string PreviousVersion, string Version, string Job);

internal static class UpdateRunner
{
    internal static string CacheRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AI一手工具工作台", "updates");
    internal static string InstalledRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "AI First Tools");
    internal const string RegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\AIFirstTools";
    internal static string GuardName(string target) => "Local\\AI_FIRST_TOOLS_UPDATING_" + ToolRepository.ConfigurationKey(Path.Combine(target, UpdatePackage.AppExecutable));
    internal static string ActivationKey(string target) => "UPDATE_" + ToolRepository.ConfigurationKey(Path.Combine(target, UpdatePackage.AppExecutable));
    internal static string ReceiptPath(string target) => Path.Combine(CacheRoot, "result-" + ToolRepository.ConfigurationKey(Path.Combine(target, UpdatePackage.AppExecutable)) + ".json");
    internal static string PreparedPointerPath(string target) => Path.Combine(CacheRoot, "prepared-" + ToolRepository.ConfigurationKey(Path.Combine(target, UpdatePackage.AppExecutable)) + ".json");

    internal static bool IsUpdating(string target)
    {
        if (!Mutex.TryOpenExisting(GuardName(target), out var guard)) return false;
        guard.Dispose();
        return true;
    }

    internal static bool IsInstalled(string target)
    {
        if (!SameDirectory(target, InstalledRoot)) return false;
        if (File.Exists(Path.Combine(target, "Uninstall.exe"))) return true;
        using var key = Registry.CurrentUser.OpenSubKey(RegistryKey);
        return key?.GetValue("InstallLocation") is string location && SameDirectory(target, location);
    }

    private static bool SameDirectory(string first, string second) => string.Equals(Path.GetFullPath(first).TrimEnd('\\'), Path.GetFullPath(second).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    internal static string? TryReusePreparedJob(string target, string expectedVersion, string? configuration = null, string? tool = null)
    {
        var pointerPath = PreparedPointerPath(target);
        if (!File.Exists(pointerPath)) return null;
        try
        {
            UpdatePackage.EnsureNoLinks(pointerPath);
            var pointer = JsonSerializer.Deserialize<PreparedJobPointer>(File.ReadAllText(pointerPath), UpdatePackage.Json);
            if (pointer is null || !SameDirectory(pointer.Target, target) || pointer.PreviousVersion != UpdateClient.CurrentVersion || pointer.Version != expectedVersion)
                return null;
            var job = pointer.Job;
            if (!Directory.Exists(job) || File.Exists(Path.Combine(job, "completed"))) return null;
            var planPath = Path.Combine(job, "plan.json");
            var runnerDir = Path.Combine(job, "runner");
            var stagedDir = Path.Combine(job, "staged");
            if (!File.Exists(planPath) || !File.Exists(Path.Combine(runnerDir, UpdatePackage.AppExecutable)) || !File.Exists(Path.Combine(stagedDir, UpdatePackage.ManifestName)))
                return null;
            var plan = ValidatePlan(planPath, runnerDir);
            if (!SameDirectory(plan.Target, target) || plan.Version != expectedVersion || plan.Configuration != configuration || plan.Tool != tool)
                return null;
            // Refresh parent process identity to the currently running workbench instance.
            using var currentProcess = Process.GetCurrentProcess();
            var refreshed = plan with { ParentId = currentProcess.Id, ParentStarted = currentProcess.StartTime.ToUniversalTime().Ticks };
            File.WriteAllText(planPath, JsonSerializer.Serialize(refreshed, UpdatePackage.Json));
            return job;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static void SavePreparedPointer(string target, string previousVersion, string version, string job)
    {
        try
        {
            var pointerPath = PreparedPointerPath(target);
            if (File.Exists(pointerPath))
            {
                try
                {
                    var old = JsonSerializer.Deserialize<PreparedJobPointer>(File.ReadAllText(pointerPath), UpdatePackage.Json);
                    if (old is not null && !string.Equals(old.Job, job, StringComparison.OrdinalIgnoreCase) && Directory.Exists(old.Job) && !File.Exists(Path.Combine(old.Job, "completed")))
                        try { DeleteCacheTree(old.Job); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { App.Log(ex); }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { App.Log(ex); }
            }
            var tmp = pointerPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new PreparedJobPointer(target, previousVersion, version, job), UpdatePackage.Json));
            File.Move(tmp, pointerPath, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { App.Log(ex); }
    }

    internal static void ClearPreparedPointer(string target)
    {
        try
        {
            var pointerPath = PreparedPointerPath(target);
            if (File.Exists(pointerPath)) File.Delete(pointerPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { App.Log(ex); }
    }

    internal static Task<string> PrepareAsync(UpdateClient client, UpdateRelease release, IProgress<double> progress, CancellationToken cancellation, string? configuration = null, string? tool = null) =>
        PrepareAsync(client, release, new Progress<UpdateProgressReport>(r => progress.Report(r.IsIndeterminate ? -1 : r.Percent)), cancellation, configuration, tool);

    internal static async Task<string> PrepareAsync(UpdateClient client, UpdateRelease release, IProgress<UpdateProgressReport> progress, CancellationToken cancellation, string? configuration = null, string? tool = null)
    {
        var target = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\');
        var existing = UpdatePackage.Read(target, UpdateClient.CurrentVersion);
        if (UpdateClient.ParseVersion(release.Version) <= UpdateClient.ParseVersion(existing.Version)) throw new InvalidDataException("当前已经是此版本或更新的版本。");
        var job = Path.Combine(CacheRoot, Guid.NewGuid().ToString("N"));
        UpdatePackage.EnsureNoLinks(job);
        Directory.CreateDirectory(job);
        var installed = IsInstalled(target);
        var useDelta = false;
        var useCore = false;
        UpdateAsset asset = installed ? release.Installer : release.Portable;
        var staged = Path.Combine(job, "staged");
        PackageManifest? nextManifest = null;
        HashSet<string>? changedPaths = null;

        try
        {
            // Strategy 1: Universal ZIP-Range Delta (fetches ONLY changed files from Portable.zip across 6 parallel streams).
            if (release.Manifest is { } manifestAsset)
            {
                try
                {
                    var delta = await RemoteZipDelta.TryPrepareAsync(client, release, target, existing, job, staged, progress, cancellation);
                    if (delta is not null)
                    {
                        useDelta = true;
                        asset = manifestAsset;
                        nextManifest = delta.Manifest;
                        changedPaths = delta.ChangedPaths;
                    }
                }
                catch (Exception exception) when (exception is InvalidDataException or IOException or HttpRequestException)
                {
                    useDelta = false;
                }
                if (!useDelta)
                {
                    if (Directory.Exists(staged)) Directory.Delete(staged, true);
                    var manifestCopy = Path.Combine(job, manifestAsset.Name);
                    if (File.Exists(manifestCopy)) File.Delete(manifestCopy);
                }
            }

            // Strategy 2: Core Delta ZIP fallback (1.75 MB for workspace-only releases or networks blocking HTTP Range).
            if (!useDelta && release.Core is { } coreAsset)
            {
                var corePackage = Path.Combine(job, coreAsset.Name);
                try
                {
                    await client.DownloadWithProgressAsync(release, coreAsset, corePackage, progress, cancellation);
                    progress.Report(new UpdateProgressReport(96, "正在核对增量更新包…", coreAsset.Size, coreAsset.Size, 0, false));
                    var matched = await Task.Run(() => UpdatePackage.ExtractCore(corePackage, staged, target, release.Version, cancellation), cancellation);
                    if (matched is not null)
                    {
                        useCore = true;
                        asset = coreAsset;
                        nextManifest = matched;
                        changedPaths = Directory.GetFiles(staged, "*", SearchOption.AllDirectories)
                            .Select(path => Path.GetRelativePath(staged, path).Replace('\\', '/'))
                            .Where(path => !path.Equals(UpdatePackage.ManifestName, StringComparison.OrdinalIgnoreCase))
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    }
                }
                catch (Exception exception) when (exception is InvalidDataException or IOException)
                {
                    useCore = false;
                }
                if (!useCore)
                {
                    if (Directory.Exists(staged)) Directory.Delete(staged, true);
                    if (File.Exists(corePackage)) File.Delete(corePackage);
                    progress.Report(new UpdateProgressReport(0, "正在下载完整更新包…", 0, 0, 0, false));
                }
            }

            // Strategy 3: Full package fallback (uses 4-stream parallel Range download when server supports Range).
            var package = Path.Combine(job, asset.Name);
            if (!useDelta && !useCore)
            {
                await client.DownloadWithProgressAsync(release, asset, package, progress, cancellation);
                progress.Report(new UpdateProgressReport(96, "正在准备新版文件…", asset.Size, asset.Size, 0, false));
                if (installed)
                {
                    nextManifest = await StageInstallerAsync(package, job, release.Version, cancellation);
                }
            }

            await Task.Run(() =>
            {
                cancellation.ThrowIfCancellationRequested();
                if (!useDelta && !useCore && !installed)
                    nextManifest = UpdatePackage.Extract(package, staged, release.Version, cancellation);
                nextManifest ??= UpdatePackage.Read(staged, release.Version);

                var mutated = ComputeMutatedPaths(existing, nextManifest, changedPaths);
                var runner = Path.Combine(job, "runner");
                PrepareRunner(target, runner, existing, mutated, verifySource: !useDelta && !useCore, allowHardLinks: useDelta || useCore, cancellation);

                using var parent = Process.GetCurrentProcess();
                var plan = new UpdatePlan(target, parent.Id, parent.StartTime.ToUniversalTime().Ticks, existing.Version, release.Version, installed, asset.Name, asset.Size, asset.Digest, configuration, tool, installed && !useCore && !useDelta, useCore, useDelta);
                File.WriteAllText(Path.Combine(job, "plan.json"), JsonSerializer.Serialize(plan, UpdatePackage.Json));
            }, cancellation);

            SavePreparedPointer(target, existing.Version, release.Version, job);
            progress.Report(new UpdateProgressReport(100, "已准备就绪", 0, 0, 0, false));
            return job;
        }
        catch
        {
            try { if (Directory.Exists(job)) DeleteCacheTree(job); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { App.Log(ex); }
            throw;
        }
    }

    internal static HashSet<string> ComputeMutatedPaths(PackageManifest existing, PackageManifest next, HashSet<string>? knownChanged = null)
    {
        var mutated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextByPath = next.Files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        var prevByPath = existing.Files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        if (knownChanged is not null)
        {
            foreach (var path in knownChanged) mutated.Add(path);
        }
        else
        {
            foreach (var file in next.Files)
            {
                if (!prevByPath.TryGetValue(file.Path, out var prev) ||
                    prev.Size != file.Size ||
                    !string.Equals(prev.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase))
                    mutated.Add(file.Path);
            }
        }
        foreach (var file in existing.Files)
        {
            if (!nextByPath.ContainsKey(file.Path)) mutated.Add(file.Path);
        }
        return mutated;
    }

    internal static void PrepareRunner(string target, string runner, PackageManifest existing, HashSet<string> mutatedPaths, bool verifySource, bool allowHardLinks, CancellationToken cancellation)
    {
        Directory.CreateDirectory(runner);
        var runnerFiles = existing.Files.Where(IsRunnerFile).ToArray();
        var verifiedDirs = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        // Pre-create subdirectories once so parallel hard-link/copy calls don't race.
        foreach (var dir in runnerFiles.Select(f => Path.GetDirectoryName(UpdatePackage.Resolve(runner, f.Path, verifiedDirs))).Where(d => !string.IsNullOrEmpty(d)).Distinct(StringComparer.OrdinalIgnoreCase))
            Directory.CreateDirectory(dir!);

        Parallel.ForEach(runnerFiles, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 4, 8), CancellationToken = cancellation }, file =>
        {
            var source = UpdatePackage.Resolve(target, file.Path, verifiedDirs);
            var destination = UpdatePackage.Resolve(runner, file.Path, verifiedDirs);
            var isMutated = mutatedPaths.Contains(file.Path);
            if (verifySource || isMutated) UpdatePackage.Verify(source, file.Size, file.Sha256, verifiedDirs);
            // Unchanged runtime DLLs are NTFS hard-linked in ~0.05 ms (0 bytes copied, zero Defender write scan).
            // Any runner file that WILL be replaced (or cross-volume portable installs) is copied normally.
            if (allowHardLinks && !isMutated && NativeMethods.CreateHardLink(destination, source, IntPtr.Zero))
                return;
            File.Copy(source, destination, overwrite: true);
        });
    }

    internal static bool IsRunnerFile(PackageFile file) => file.Path == UpdatePackage.AppExecutable || file.Path == "assets/ai-first-logo.ico" || file.Path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && !file.Path.StartsWith("tools/", StringComparison.OrdinalIgnoreCase) || file.Path.EndsWith(".runtimeconfig.json", StringComparison.Ordinal) || file.Path.EndsWith(".deps.json", StringComparison.Ordinal);

    internal static async Task<PackageManifest> StageInstallerAsync(string package, string job, string version, CancellationToken cancellation)
    {
        var staged = Path.Combine(job, "staged");
        UpdatePackage.EnsureNoLinks(staged);
        if (Directory.Exists(staged)) throw new InvalidDataException("更新暂存目录已存在。");
        var start = new ProcessStartInfo(package) { UseShellExecute = false, WorkingDirectory = job, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        start.ArgumentList.Add("/S");
        start.ArgumentList.Add("/AI-FIRST-STAGE");
        using var extractor = Process.Start(start) ?? throw new IOException("无法准备新版文件。");
        // Never kill a self-extractor part way through a write. Cancellation
        // stops the handoff; the current workbench stays available.
        await extractor.WaitForExitAsync();
        cancellation.ThrowIfCancellationRequested();
        if (extractor.ExitCode != 0) throw new IOException("新版文件没有准备完整，当前版本可以继续使用。");
        return await Task.Run(() =>
        {
            var manifest = UpdatePackage.Read(staged, version);
            Parallel.ForEach(manifest.Files, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 4, 8), CancellationToken = cancellation }, file =>
            {
                UpdatePackage.Verify(UpdatePackage.Resolve(staged, file.Path), file.Size, file.Sha256);
            });
            CheckExecutableVersion(staged, version);
            var uninstaller = UpdatePackage.Resolve(staged, "Uninstall.exe");
            using var stream = File.OpenRead(uninstaller);
            if (stream.Length is < 1 or > 16 * 1024 * 1024 || manifest.Files.Any(file => file.Path.Equals("Uninstall.exe", StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException("新版卸载程序不完整。");
            manifest.Files.Add(new PackageFile("Uninstall.exe", stream.Length, Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant()));
            File.WriteAllText(Path.Combine(staged, UpdatePackage.ManifestName), JsonSerializer.Serialize(manifest, UpdatePackage.Json));
            return manifest;
        }, cancellation);
    }

    internal static async Task StartAsync(string job)
    {
        var planPath = Path.Combine(job, "plan.json");
        var plan = ValidatePlan(planPath, Path.Combine(job, "runner"));
        if (IsUpdating(plan.Target)) throw new InvalidOperationException("已有更新正在准备，请稍等。");
        var ready = Path.Combine(job, "runner-ready");
        var cancelled = Path.Combine(job, "cancelled");
        if (File.Exists(ready)) File.Delete(ready);
        if (File.Exists(cancelled)) File.Delete(cancelled);
        var start = new ProcessStartInfo(UpdatePackage.Resolve(Path.Combine(job, "runner"), UpdatePackage.AppExecutable)) { UseShellExecute = false, WorkingDirectory = job, WindowStyle = ProcessWindowStyle.Hidden };
        start.ArgumentList.Add("--apply-update");
        start.ArgumentList.Add(Path.Combine(job, "plan.json"));
        using var runner = Process.Start(start) ?? throw new InvalidOperationException("没有启动更新，请再试一次。");
        for (var attempt = 0; attempt < 1200; attempt++)
        {
            if (runner.HasExited) throw new InvalidOperationException("更新未能启动，当前版本可以继续使用。");
            if (File.Exists(ready)) return;
            await Task.Delay(25);
        }
        File.WriteAllText(cancelled, "cancelled");
        throw new TimeoutException("准备更新用时较长，请等片刻再试。");
    }

    internal static UpdatePlan ValidatePlan(string planPath, string runnerDirectory)
    {
        var path = Path.GetFullPath(planPath);
        var job = Path.GetDirectoryName(path)!;
        if (!SameDirectory(Path.GetDirectoryName(job)!, CacheRoot) || !Regex.IsMatch(Path.GetFileName(job), "^[a-f0-9]{32}$") || Path.GetFileName(path) != "plan.json" || !SameDirectory(runnerDirectory, Path.Combine(job, "runner"))) throw new InvalidDataException("更新必须由工具箱发起。");
        UpdatePackage.EnsureNoLinks(path);
        if (new FileInfo(path).Length > 16384) throw new InvalidDataException("更新指令无效。");
        var plan = JsonSerializer.Deserialize<UpdatePlan>(File.ReadAllText(path), UpdatePackage.Json) ?? throw new InvalidDataException("更新指令无效。");
        if (!Path.IsPathFullyQualified(plan.Target) || plan.ParentId <= 0 || plan.ParentStarted <= 0 || plan.PreviousVersion != UpdateClient.CurrentVersion || UpdateClient.ParseVersion(plan.Version) <= UpdateClient.ParseVersion(plan.PreviousVersion)) throw new InvalidDataException("更新版本或目标无效。");
        UpdatePackage.EnsureNoLinks(plan.Target);
        UpdatePackage.Read(plan.Target, plan.PreviousVersion);
        CheckExecutableVersion(plan.Target, plan.PreviousVersion);
        if (!File.Exists(UpdatePackage.Resolve(plan.Target, UpdatePackage.AppExecutable)) || plan.Installed != IsInstalled(plan.Target)) throw new InvalidDataException("工具箱位置已改变，请重新下载更新。");
        if (plan.DeltaUpdate && plan.CoreUpdate) throw new InvalidDataException("更新安装方式不匹配。");
        if (plan.StagedInstaller && (!plan.Installed || plan.CoreUpdate || plan.DeltaUpdate)) throw new InvalidDataException("更新安装方式不匹配。");
        var name = plan.DeltaUpdate ? "AI-First-Tools-Manifest-" + plan.Version + ".json"
            : plan.CoreUpdate ? "AI-First-Tools-Core-" + plan.Version + "-win-x64.zip"
            : plan.Installed ? "AI-First-Tools-Setup-" + plan.Version + ".exe"
            : "AI-First-Tools-Portable-" + plan.Version + "-win-x64.zip";
        UpdateClient.ValidateAsset(new UpdateAsset(plan.PackageName, UpdateClient.Repository + "/releases/download/v" + plan.Version + "/" + plan.PackageName, plan.PackageSize, plan.PackageHash), plan.Version, name);
        UpdatePackage.Verify(UpdatePackage.Resolve(job, name), plan.PackageSize, plan.PackageHash);
        if (plan.DeltaUpdate)
            UpdatePackage.Verify(UpdatePackage.Resolve(Path.Combine(job, "staged"), UpdatePackage.ManifestName), plan.PackageSize, plan.PackageHash);
        if (plan.Configuration is not null && !Path.IsPathFullyQualified(plan.Configuration)) throw new InvalidDataException("开发配置位置无效。");
        if (plan.Tool is not null) ToolRepository.Validate(new ToolDefinition { Name = "更新后的工具", Executable = plan.Tool });
        return plan;
    }

    private static void CheckExecutableVersion(string target, string expected)
    {
        var information = FileVersionInfo.GetVersionInfo(UpdatePackage.Resolve(target, UpdatePackage.AppExecutable));
        if (new Version(information.FileMajorPart, information.FileMinorPart, information.FileBuildPart) != UpdateClient.ParseVersion(expected)) throw new InvalidDataException("程序版本没有完整更新。");
    }

    internal static async Task<int> RunAsync(string planPath)
    {
        UpdatePlan? plan = null;
        UpdateProgressWindow? progress = null;
        DispatcherTimer? delayedWindowTimer = null;
        InstanceActivation? activation = null;
        Mutex? guard = null;
        var parentExited = false;
        try
        {
            plan = ValidatePlan(planPath, AppContext.BaseDirectory);
            guard = new Mutex(false, GuardName(plan.Target), out var isNew);
            if (!isNew) throw new InvalidOperationException("已有更新正在进行。");
            using var parent = Process.GetProcessById(plan.ParentId);
            if (parent.StartTime.ToUniversalTime().Ticks != plan.ParentStarted || !SameDirectory(Path.GetDirectoryName(parent.MainModule!.FileName)!, plan.Target)) throw new InvalidDataException("发起更新的工具箱不匹配。");
            var job = Path.GetDirectoryName(planPath)!;
            File.WriteAllText(Path.Combine(job, "runner-ready"), "ready");
            var deadline = DateTime.UtcNow.AddMinutes(2);
            while (!parent.HasExited)
            {
                if (File.Exists(Path.Combine(job, "cancelled"))) return 2;
                if (DateTime.UtcNow >= deadline) throw new TimeoutException("工具箱尚未关闭，本次更新已停止。");
                await Task.Delay(25);
            }
            parentExited = true;

            var stageNum = 1;
            var stageLabel = "准备替换程序";
            var swapFinished = false;
            var clock = Stopwatch.StartNew();

            void WriteProgressJson(int number, string label)
            {
                try
                {
                    var path = Path.Combine(job, "progress.json");
                    UpdatePackage.EnsureNoLinks(path);
                    var temporary = path + ".tmp";
                    UpdatePackage.EnsureNoLinks(temporary);
                    File.WriteAllText(temporary, JsonSerializer.Serialize(new { step = number, phase = label, elapsedSeconds = (long)clock.Elapsed.TotalSeconds }, UpdatePackage.Json));
                    File.Move(temporary, path, true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { App.Log(ex); }
            }

            void EnsureProgressWindowVisible()
            {
                if (swapFinished) return;
                if (progress is null)
                {
                    progress = new UpdateProgressWindow(job);
                    progress.SetStage(stageNum, stageLabel);
                    progress.Show();
                }
                else progress.Activate();
            }

            // Delay creating/showing the progress window by 1.2s: fast delta swaps finish in
            // ~150-400 ms so the user gets a seamless, flash-free restart like Cursor / VS Code.
            delayedWindowTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
            delayedWindowTimer.Tick += (_, _) =>
            {
                delayedWindowTimer?.Stop();
                EnsureProgressWindowVisible();
            };
            delayedWindowTimer.Start();

            activation = new InstanceActivation(ActivationKey(plan.Target), () => Application.Current.Dispatcher.BeginInvoke(EnsureProgressWindowVisible));

            void Stage(int number, string label)
            {
                stageNum = number;
                stageLabel = label;
                if (progress is not null)
                    Application.Current.Dispatcher.Invoke(() => progress?.SetStage(number, label));
                else
                    WriteProgressJson(number, label);
            }

            await Task.Run(async () =>
            {
                var overlayMode = plan.CoreUpdate || plan.DeltaUpdate;
                HashSet<string>? mutatedPaths = null;
                if (overlayMode)
                {
                    var previousManifest = UpdatePackage.Read(plan.Target, plan.PreviousVersion);
                    var stagedDir = Path.Combine(job, "staged");
                    var nextManifest = UpdatePackage.Read(stagedDir, plan.Version);
                    var stagedFiles = Directory.GetFiles(stagedDir, "*", SearchOption.AllDirectories)
                        .Select(file => Path.GetRelativePath(stagedDir, file).Replace('\\', '/'))
                        .Where(file => !file.Equals(UpdatePackage.ManifestName, StringComparison.OrdinalIgnoreCase))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    mutatedPaths = ComputeMutatedPaths(previousManifest, nextManifest, stagedFiles);
                }

                var affectsAutoResume = !overlayMode || mutatedPaths!.Any(p =>
                    p.StartsWith("tools/auto-resume/", StringComparison.OrdinalIgnoreCase) ||
                    p.Equals("assets/auto-resume-bundled.ps1", StringComparison.OrdinalIgnoreCase) ||
                    p.Equals("assets/auto-resume-control.ps1", StringComparison.OrdinalIgnoreCase));

                if (affectsAutoResume && (!overlayMode || IsAutoResumeProcessRunning()))
                {
                    Stage(1, "暂停续跑后台");
                    await AutoResumeRuntime.PrepareAsync(plan.Target);
                }
                else
                {
                    // Stop any lingering reset monitor directly in C# (~25 ms) without spawning PowerShell.
                    await StopOwnedResetMonitorFastAsync(plan.Target);
                }

                Stage(2, "等待程序文件释放");
                await WaitForFilesAsync(plan.Target, overlayMode ? mutatedPaths : null);
                var backup = Path.Combine(job, "backup");
                if (plan.Installed && Mutex.TryOpenExisting("Local\\AI_FIRST_TOOLS_RUNNING", out var running))
                {
                    running.Dispose();
                    throw new InvalidOperationException("请先关闭其他工具箱窗口，再更新。");
                }
                if (plan.Installed && !plan.StagedInstaller && !overlayMode)
                {
                    var old = UpdatePackage.Read(plan.Target, plan.PreviousVersion);
                    Stage(3, "备份当前版本");
                    UpdatePackage.Backup(plan.Target, backup, old.Files.Select(file => file.Path).Append(UpdatePackage.ManifestName).Append("Uninstall.exe"));
                    try
                    {
                        Stage(4, "安装新版本");
                        var start = new ProcessStartInfo(UpdatePackage.Resolve(job, plan.PackageName)) { UseShellExecute = false, WorkingDirectory = job };
                        start.ArgumentList.Add("/S");
                        using var installer = Process.Start(start) ?? throw new InvalidOperationException("没有启动安装程序。");
                        await installer.WaitForExitAsync();
                        if (installer.ExitCode != 0) throw new InvalidOperationException("安装未完成，请关闭其他工具箱窗口后重试。");
                        Stage(5, "核对新版本文件");
                        var installedManifest = UpdatePackage.Read(plan.Target, plan.Version);
                        CheckExecutableVersion(plan.Target, plan.Version);
                        var newFiles = installedManifest.Files.Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                        foreach (var file in old.Files.Where(file => !newFiles.Contains(file.Path)))
                        {
                            var path = UpdatePackage.Resolve(plan.Target, file.Path);
                            if (!File.Exists(path)) continue;
                            try { UpdatePackage.Verify(path, file.Size, file.Sha256); }
                            catch (InvalidDataException) { continue; }
                            File.Delete(path);
                        }
                    }
                    catch
                    {
                        await AutoResumeRuntime.PrepareAsync(plan.Target);
                        var paths = old.Files.Select(file => file.Path).Append(UpdatePackage.ManifestName).Append("Uninstall.exe");
                        UpdatePackage.Restore(plan.Target, backup, paths);
                        using var key = Registry.CurrentUser.OpenSubKey(RegistryKey, true);
                        key?.SetValue("DisplayVersion", plan.PreviousVersion);
                        throw;
                    }
                }
                else
                {
                    var staged = Path.Combine(job, "staged");
                    Stage(3, "校验与备份程序");
                    UpdatePackage.Read(staged, plan.Version);
                    CheckExecutableVersion(staged, plan.Version);
                    var written = UpdatePackage.Apply(plan.Target, staged, backup, phase: label => Stage(label == "备份当前版本" ? 3 : 4, label), installed: plan.Installed, coreOverlay: overlayMode);
                    Stage(5, "核对新版本文件");
                    try
                    {
                        CheckExecutableVersion(plan.Target, plan.Version);
                        if (plan.Installed)
                        {
                            using var key = Registry.CurrentUser.OpenSubKey(RegistryKey, true) ?? throw new IOException("工具箱安装登记不存在。");
                            key.SetValue("DisplayVersion", plan.Version);
                        }
                    }
                    catch { UpdatePackage.Restore(plan.Target, backup, written); throw; }
                }
            });

            swapFinished = true;
            delayedWindowTimer?.Stop();
            Stage(6, "正在打开新版本");
            ClearPreparedPointer(plan.Target);
            File.WriteAllText(ReceiptPath(plan.Target), JsonSerializer.Serialize(new { version = plan.Version, success = true }, UpdatePackage.Json));
            // Reopening must not wait for deleting hundreds of megabytes of
            // backups. Existing background cache housekeeping removes old jobs.
            progress?.Dispose();
            progress = null;
            activation.Dispose();
            activation = null;
            guard.Dispose();
            guard = null;
            CompleteAndOpen(job, () => OpenWorkbench(plan, Path.Combine(job, "reopened.json")));
            return 0;
        }
        catch (Exception exception)
        {
            App.Log(exception);
            delayedWindowTimer?.Stop();
            guard?.Dispose();
            guard = null;
            MessageBox.Show("这次更新没有完成，未操作任何对话记录。\n" + exception.Message + "\n请重新打开工具箱后再试。", "AI一手 · 更新", MessageBoxButton.OK, MessageBoxImage.Information);
            if (plan is not null && parentExited)
            {
                try { CheckExecutableVersion(plan.Target, plan.PreviousVersion); OpenWorkbench(plan); }
                catch (Exception restartError) { App.Log(restartError); }
            }
            return 1;
        }
        finally
        {
            delayedWindowTimer?.Stop();
            guard?.Dispose();
            activation?.Dispose();
            progress?.Dispose();
        }
    }

    private static bool IsAutoResumeProcessRunning()
    {
        try
        {
            var procs = Process.GetProcessesByName("AI一手续跑后台");
            var running = procs.Length > 0;
            foreach (var p in procs) p.Dispose();
            return running;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { return true; }
    }

    private static async Task StopOwnedResetMonitorFastAsync(string target)
    {
        try
        {
            var userRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AI一手工具工作台");
            var noticeDir = Path.Combine(userRoot, "reset-notices");
            var ownerPath = Path.Combine(noticeDir, "monitor-owner.json");
            if (!File.Exists(ownerPath)) return;
            var text = File.ReadAllText(ownerPath);
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("executable", out var execProp) &&
                string.Equals(execProp.GetString(), Path.Combine(target, UpdatePackage.AppExecutable), StringComparison.OrdinalIgnoreCase))
            {
                await ResetMonitorHost.StopAsync(noticeDir);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { App.Log(ex); }
    }

    internal static void CompleteAndOpen(string job, Action open)
    {
        File.WriteAllText(Path.Combine(job, "completed"), DateTimeOffset.UtcNow.ToString("O"));
        open();
    }

    private static void OpenWorkbench(UpdatePlan plan, string? fixtureHealth = null)
    {
        var start = new ProcessStartInfo(UpdatePackage.Resolve(plan.Target, UpdatePackage.AppExecutable)) { UseShellExecute = false, WorkingDirectory = plan.Target };
        if (plan.Configuration is not null) { start.ArgumentList.Add("--config"); start.ArgumentList.Add(plan.Configuration); }
        if (plan.Tool is not null) { start.ArgumentList.Add("--tool"); start.ArgumentList.Add(plan.Tool); }
        // The full-payload integration fixture must prove the new tool is
        // actually attached, not merely that Process.Start returned a PID.
        if (fixtureHealth is not null && plan.Configuration is not null && !plan.Installed &&
            UpdatePackage.Read(plan.Target).Files.Any(file => file.Path.EndsWith("/WorkspaceWindowFixture.dll", StringComparison.Ordinal)))
        { start.ArgumentList.Add("--health-report"); start.ArgumentList.Add(fixtureHealth); }
        Process.Start(start);
    }

    private static async Task WaitForFilesAsync(string target, HashSet<string>? onlyPaths = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        var files = UpdatePackage.Read(target).Files
            .Where(file => file.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || file.Path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Where(file => onlyPaths is null || onlyPaths.Contains(file.Path))
            .ToArray();
        var delayMs = onlyPaths is not null ? 25 : 50;
        while (true)
        {
            try
            {
                foreach (var file in files)
                {
                    var path = UpdatePackage.Resolve(target, file.Path);
                    if (!File.Exists(path)) continue;
                    using var unlocked = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                }
                return;
            }
            catch (IOException) when (DateTime.UtcNow < deadline) { await Task.Delay(delayMs); }
        }
    }

    internal static void CleanupCompletedJobs()
    {
        if (!Directory.Exists(CacheRoot)) return;
        try
        {
            UpdatePackage.EnsureNoLinks(CacheRoot);
            foreach (var job in Directory.GetDirectories(CacheRoot))
            {
                if (!Regex.IsMatch(Path.GetFileName(job), "^[a-f0-9]{32}$")) continue;
                var completed = Path.Combine(job, "completed");
                if (!File.Exists(completed) || DateTime.UtcNow - File.GetLastWriteTimeUtc(completed) < TimeSpan.FromMinutes(5)) continue;
                try { DeleteCacheTree(job); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { App.Log(exception); }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { App.Log(exception); }
    }

    private static void DeleteCacheTree(string directory)
    {
        var path = Path.GetFullPath(directory);
        if (!path.StartsWith(Path.GetFullPath(CacheRoot).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("更新清理超出了缓存目录。");
        UpdatePackage.EnsureNoLinks(path);
        foreach (var child in Directory.GetDirectories(path)) DeleteCacheTree(child);
        foreach (var file in Directory.GetFiles(path)) { UpdatePackage.EnsureNoLinks(file); File.Delete(file); }
        Directory.Delete(path);
    }
}
