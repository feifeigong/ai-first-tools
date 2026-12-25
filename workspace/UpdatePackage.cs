using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.ExceptionServices;

namespace AIFirst.Workspace;

internal sealed record PackageFile(string Path, long Size, string Sha256);
internal sealed record PackageManifest(string Version, List<PackageFile> Files);

internal static class UpdatePackage
{
    internal const string AppExecutable = "AI一手工具工作台.exe";
    internal const string ManifestName = "update-manifest.json";
    internal static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, WriteIndented = true };

    internal static string Resolve(string root, string relative) => Resolve(root, relative, null);

    internal static string Resolve(string root, string relative, ConcurrentDictionary<string, bool>? verifiedDirs)
    {
        if (string.IsNullOrEmpty(relative) || relative.Contains('\\') || relative.Split('/').Any(part => part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Regex.IsMatch(part, @"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])(\.|$)", RegexOptions.IgnoreCase))) throw new InvalidDataException("更新包含不安全的文件名。");
        var absoluteRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var target = Path.GetFullPath(Path.Combine(absoluteRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!target.StartsWith(absoluteRoot, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("更新文件超出程序目录。");
        EnsureNoLinks(target, verifiedDirs);
        return target;
    }

    internal static void EnsureNoLinks(string path) => EnsureNoLinks(path, null);

    internal static void EnsureNoLinks(string path, ConcurrentDictionary<string, bool>? verifiedDirs)
    {
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\", StringComparison.Ordinal)) throw new InvalidDataException("请把工具箱放在本机磁盘后更新。");
        var isLeaf = true;
        var current = full;
        while (!string.IsNullOrEmpty(current))
        {
            if (!isLeaf && verifiedDirs is not null && verifiedDirs.ContainsKey(current)) break;
            if (TryGetAttributes(current, out var attrs))
            {
                if ((attrs & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("更新目录包含链接，为保护文件已停止更新。");
                if (!isLeaf && verifiedDirs is not null && (attrs & FileAttributes.Directory) != 0)
                    verifiedDirs.TryAdd(current, true);
            }
            isLeaf = false;
            current = Path.GetDirectoryName(current);
        }
    }

    private static bool TryGetAttributes(string path, out FileAttributes attributes)
    {
        try
        {
            attributes = File.GetAttributes(path);
            return true;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            attributes = default;
            return false;
        }
    }

    internal static PackageManifest Read(string root, string? expected = null)
    {
        var path = Resolve(root, ManifestName);
        if (new FileInfo(path).Length > 8 * 1024 * 1024) throw new InvalidDataException("程序清单过大。");
        var manifest = JsonSerializer.Deserialize<PackageManifest>(File.ReadAllText(path), Json) ?? throw new InvalidDataException("程序清单无效。");
        Validate(root, manifest, expected);
        return manifest;
    }

    internal static void Validate(string root, PackageManifest manifest, string? expected = null)
    {
        UpdateClient.ParseVersion(manifest.Version);
        if (expected is not null && manifest.Version != expected || manifest.Files is null || manifest.Files.Count is < 1 or > 30000) throw new InvalidDataException("更新版本或程序清单不匹配。");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var verifiedDirs = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var file in manifest.Files)
        {
            Resolve(root, file.Path, verifiedDirs);
            if (!paths.Add(file.Path) || file.Path.Equals(ManifestName, StringComparison.OrdinalIgnoreCase) || file.Size < 0 || file.Size > 1024L * 1024 * 1024 || !Regex.IsMatch(file.Sha256 ?? "", "^[a-fA-F0-9]{64}$")) throw new InvalidDataException("程序清单包含无效或重复文件。");
            total += file.Size;
        }
        if (total > 4L * 1024 * 1024 * 1024 || !paths.Contains(AppExecutable)) throw new InvalidDataException("程序包不完整或过大。");
    }

    internal static void Verify(string path, long size, string digest, ConcurrentDictionary<string, bool>? verifiedDirs = null)
    {
        EnsureNoLinks(path, verifiedDirs);
        if (new FileInfo(path).Length != size) throw new InvalidDataException("更新文件大小不匹配。");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(stream)), digest, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("更新文件校验未通过。");
    }

    internal static PackageManifest Extract(string archive, string destination, string version, CancellationToken cancellation)
    {
        EnsureNoLinks(destination);
        if (Directory.Exists(destination)) throw new InvalidDataException("更新暂存目录已存在。");
        using var zip = ZipFile.OpenRead(archive);
        if (zip.Entries.Count > 60000) throw new InvalidDataException("更新压缩包过大。");
        const string prefix = "AI-First-Tools/";
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName == prefix) continue;
            if (!entry.FullName.StartsWith(prefix, StringComparison.Ordinal) || ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000) throw new InvalidDataException("更新压缩包包含外部文件或链接。");
            var relative = entry.FullName[prefix.Length..].TrimEnd('/');
            Resolve(destination, relative);
            if (!paths.Add(relative) || entry.Length > 1024L * 1024 * 1024 || (total += entry.Length) > 4L * 1024 * 1024 * 1024) throw new InvalidDataException("更新压缩包包含重复文件或过大文件。");
        }
        Directory.CreateDirectory(destination);
        foreach (var entry in zip.Entries.Where(entry => entry.FullName != prefix && !entry.FullName.EndsWith('/')))
        {
            cancellation.ThrowIfCancellationRequested();
            var path = Resolve(destination, entry.FullName[prefix.Length..]);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            entry.ExtractToFile(path);
        }
        var manifest = Read(destination, version);
        var files = manifest.Files.Select(file => file.Path).Append(ManifestName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!files.SetEquals(zip.Entries.Where(entry => !entry.FullName.EndsWith('/')).Select(entry => entry.FullName[prefix.Length..]))) throw new InvalidDataException("更新包与程序清单不一致。");
        var verifyParallelism = Math.Clamp(Environment.ProcessorCount, 4, 8);
        Parallel.ForEach(manifest.Files, new ParallelOptions { MaxDegreeOfParallelism = verifyParallelism, CancellationToken = cancellation }, file =>
        {
            Verify(Resolve(destination, file.Path), file.Size, file.Sha256);
        });
        return manifest;
    }

    internal static PackageManifest? ExtractCore(string archive, string destination, string target, string version, CancellationToken cancellation)
    {
        EnsureNoLinks(destination);
        if (Directory.Exists(destination)) throw new InvalidDataException("更新暂存目录已存在。");
        using var zip = ZipFile.OpenRead(archive);
        if (zip.Entries.Count > 10000) throw new InvalidDataException("增量更新包过大。");
        const string prefix = "AI-First-Tools/";
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var extractedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName == prefix) continue;
            if (!entry.FullName.StartsWith(prefix, StringComparison.Ordinal) || ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000) throw new InvalidDataException("增量更新包包含外部文件或链接。");
            var relative = entry.FullName[prefix.Length..].TrimEnd('/');
            Resolve(destination, relative);
            if (!paths.Add(relative) || entry.Length > 256L * 1024 * 1024 || (total += entry.Length) > 512L * 1024 * 1024) throw new InvalidDataException("增量更新包包含重复文件或过大文件。");
        }
        Directory.CreateDirectory(destination);
        foreach (var entry in zip.Entries.Where(entry => entry.FullName != prefix && !entry.FullName.EndsWith('/')))
        {
            cancellation.ThrowIfCancellationRequested();
            var relative = entry.FullName[prefix.Length..];
            var path = Resolve(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            entry.ExtractToFile(path);
            if (!relative.Equals(ManifestName, StringComparison.OrdinalIgnoreCase)) extractedFiles.Add(relative);
        }
        var manifest = Read(destination, version);
        var manifestByPath = manifest.Files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        if (!extractedFiles.Contains(AppExecutable) || extractedFiles.Any(path => !manifestByPath.ContainsKey(path)))
            throw new InvalidDataException("增量更新包与程序清单不一致。");
        var verifiedDirs = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var relative in extractedFiles)
        {
            cancellation.ThrowIfCancellationRequested();
            var file = manifestByPath[relative];
            Verify(Resolve(destination, relative, verifiedDirs), file.Size, file.Sha256, verifiedDirs);
        }
        // Fast pre-check against local manifest + file sizes (~5 ms) before hashing unchanged files.
        Dictionary<string, PackageFile>? existingByPath = null;
        try { existingByPath = Read(target).Files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase); }
        catch (Exception exception) when (exception is InvalidDataException or IOException or JsonException) { }
        var toVerify = new List<(PackageFile File, string Current)>();
        foreach (var file in manifest.Files)
        {
            cancellation.ThrowIfCancellationRequested();
            if (extractedFiles.Contains(file.Path)) continue;
            if (existingByPath is not null &&
                (!existingByPath.TryGetValue(file.Path, out var oldFile) || oldFile.Size != file.Size || !string.Equals(oldFile.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase)))
                return null;
            var current = Resolve(target, file.Path, verifiedDirs);
            if (!File.Exists(current) || new FileInfo(current).Length != file.Size) return null;
            toVerify.Add((file, current));
        }
        var mismatch = 0;
        using var verifyCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        try
        {
            Parallel.ForEach(toVerify, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 4, 8), CancellationToken = verifyCts.Token }, item =>
            {
                try { Verify(item.Current, item.File.Size, item.File.Sha256, verifiedDirs); }
                catch (Exception exception) when (exception is InvalidDataException or IOException)
                {
                    if (Interlocked.Exchange(ref mismatch, 1) == 0) verifyCts.Cancel();
                }
            });
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && Volatile.Read(ref mismatch) == 1)
        {
            return null;
        }
        return Volatile.Read(ref mismatch) == 1 ? null : manifest;
    }

    internal static List<string> Apply(string target, string staged, string backup, Action<int>? checkpoint = null, Action<string>? phase = null, bool installed = false, bool coreOverlay = false)
    {
        var previous = Read(target);
        var next = Read(staged);
        if (UpdateClient.ParseVersion(next.Version) <= UpdateClient.ParseVersion(previous.Version)) throw new InvalidDataException("不能降级或重复更新。");
        var previousByPath = previous.Files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        var oldPaths = previous.Files.Select(file => file.Path).Append(ManifestName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (installed && !coreOverlay) oldPaths.Add("Uninstall.exe");
        var unchanged = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var adopted = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var verifiedDirs = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var errors = new ConcurrentQueue<Exception>();
        Parallel.ForEach(next.Files, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 4, 8) }, file =>
        {
            try
            {
                var stagedPath = Resolve(staged, file.Path, verifiedDirs);
                if (coreOverlay && !File.Exists(stagedPath))
                {
                    var currentUnchanged = Resolve(target, file.Path, verifiedDirs);
                    if (!File.Exists(currentUnchanged)) throw new InvalidDataException("增量更新缺少未改动文件，请重新检查更新。");
                    // In delta/core overlay mode, unchanged files were already SHA-256 verified during
                    // background staging. Fast-path verifies manifest match + exact byte size (~15 ms
                    // total) instead of re-hashing 230 MB on the restart hot path.
                    if (previousByPath.TryGetValue(file.Path, out var prev) &&
                        prev.Size == file.Size &&
                        string.Equals(prev.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase) &&
                        new FileInfo(currentUnchanged).Length == file.Size)
                    {
                        unchanged.TryAdd(file.Path, true);
                        return;
                    }
                    Verify(currentUnchanged, file.Size, file.Sha256, verifiedDirs);
                    unchanged.TryAdd(file.Path, true);
                    return;
                }
                Verify(stagedPath, file.Size, file.Sha256, verifiedDirs);
                // Compare actual bytes, not just two manifests: repair locally
                // damaged files and retain rollback for every file we do replace.
                var current = Resolve(target, file.Path, verifiedDirs);
                if (!File.Exists(current)) return;
                if (!oldPaths.Contains(file.Path))
                {
                    try { Verify(current, file.Size, file.Sha256, verifiedDirs); unchanged.TryAdd(file.Path, true); }
                    catch (InvalidDataException)
                    {
                        // 上一版清单漏记的程序文件（许可证、工具运行库）和新版重名时可以替换并备份。
                        // 安装目录根上用户自己放的文件仍然整次停止，避免被新文件盖掉。
                        if (!IsPublisherPath(file.Path)) throw new InvalidDataException("新版文件与您额外放入的文件重名，为保护文件已停止更新。");
                        adopted.TryAdd(file.Path, true);
                    }
                    return;
                }
                try { Verify(current, file.Size, file.Sha256, verifiedDirs); unchanged.TryAdd(file.Path, true); }
                catch (InvalidDataException) { }
            }
            catch (Exception error) { errors.Enqueue(error); }
        });
        if (errors.TryDequeue(out var failure)) ExceptionDispatchInfo.Capture(failure).Throw();
        foreach (var path in adopted.Keys) oldPaths.Add(path);
        phase?.Invoke("备份当前版本");
        Backup(target, backup, oldPaths.Where(path => !unchanged.ContainsKey(path)));
        var written = new List<string>();
        try
        {
            phase?.Invoke("写入新版本文件");
            foreach (var relative in next.Files.Select(file => file.Path).Where(path => !unchanged.ContainsKey(path)).Append(ManifestName))
            {
                var destination = Resolve(target, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                written.Add(relative);
                File.Copy(Resolve(staged, relative), destination, true);
                checkpoint?.Invoke(written.Count);
            }
            var newPaths = next.Files.Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var file in previous.Files.Where(file => !newPaths.Contains(file.Path)))
            {
                var path = Resolve(target, file.Path);
                if (!File.Exists(path)) continue;
                try { Verify(path, file.Size, file.Sha256); }
                catch (InvalidDataException) { continue; }
                written.Add(file.Path);
                File.Delete(path);
            }
            return written;
        }
        catch
        {
            Restore(target, backup, written);
            throw;
        }
    }

    private static bool IsPublisherPath(string path) =>
        path.StartsWith("tools/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("THIRD-PARTY-LICENSES/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("assets/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("docs/", StringComparison.OrdinalIgnoreCase);

    internal static void Backup(string target, string backup, IEnumerable<string> paths)
    {
        if (Directory.Exists(backup)) throw new InvalidDataException("更新备份目录已存在。");
        Directory.CreateDirectory(backup);
        foreach (var relative in paths)
        {
            var source = Resolve(target, relative);
            if (!File.Exists(source)) continue;
            var destination = Resolve(backup, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination);
        }
    }

    internal static void Restore(string target, string backup, IEnumerable<string> changed)
    {
        var errors = new List<Exception>();
        foreach (var relative in changed.Reverse().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var destination = Resolve(target, relative);
                var source = Resolve(backup, relative);
                if (File.Exists(source)) { Directory.CreateDirectory(Path.GetDirectoryName(destination)!); File.Copy(source, destination, true); }
                else if (File.Exists(destination)) File.Delete(destination);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { errors.Add(exception); }
        }
        if (errors.Count > 0) throw new AggregateException("部分程序文件暂时被占用。更新备份已保留，请关闭其他工具箱后恢复或重新安装。", errors);
    }
}
