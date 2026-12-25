using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AIFirst.Workspace;

internal sealed record UpdateProgressReport(double Percent, string Phase, long DownloadedBytes = 0, long TotalBytes = 0, double BytesPerSecond = 0, bool IsIndeterminate = false);

internal static class RemoteZipDelta
{
    private const string Prefix = "AI-First-Tools/";
    private const int TailFetchBytes = 262144; // 256 KB covers EOCD + full Central Directory in 1 request
    private const long MaxCoalesceGap = 65536; // 64 KB gap threshold to merge nearby entries
    private const long MaxCoalescedChunk = 4 * 1024 * 1024; // 4 MB max per parallel Range chunk
    private const int MaxParallelRangeWorkers = 6;
    private const double FullFallbackThreshold = 0.78;

    internal sealed record ZipEntryInfo(string Path, ushort Method, long CompressedSize, long UncompressedSize, long LocalHeaderOffset, long SpanEnd);
    internal sealed record RangeChunk(long Start, long End, List<(PackageFile File, ZipEntryInfo Entry)> Entries)
    {
        internal long Length => End - Start + 1;
    }
    internal sealed record DeltaResult(PackageManifest Manifest, HashSet<string> ChangedPaths, long DownloadedBytes);

    internal static async Task<DeltaResult?> TryPrepareAsync(
        UpdateClient client,
        UpdateRelease release,
        string target,
        PackageManifest existing,
        string job,
        string staged,
        IProgress<UpdateProgressReport>? progress,
        CancellationToken cancellation)
    {
        if (release.Manifest is not { } manifestAsset) return null;
        UpdatePackage.EnsureNoLinks(staged);
        if (Directory.Exists(staged)) throw new InvalidDataException("更新暂存目录已存在。");

        progress?.Report(new UpdateProgressReport(0, "核对新版文件清单…", 0, 0, 0, false));
        var checksums = await client.FetchVerifiedChecksumsAsync(release, cancellation);
        UpdateClient.ValidateChecksums(checksums, manifestAsset);
        UpdateClient.ValidateChecksums(checksums, release.Portable);

        var manifestPath = UpdatePackage.Resolve(job, manifestAsset.Name);
        var manifestBytes = await client.DownloadBytesVerifiedAsync(manifestAsset, release.Version, manifestAsset.Name, cancellation);
        File.WriteAllBytes(manifestPath, manifestBytes);

        var next = System.Text.Json.JsonSerializer.Deserialize<PackageManifest>(manifestBytes, UpdatePackage.Json)
            ?? throw new InvalidDataException("程序清单无效。");
        UpdatePackage.Validate(staged, next, release.Version);
        if (UpdateClient.ParseVersion(next.Version) <= UpdateClient.ParseVersion(existing.Version))
            throw new InvalidDataException("不能降级或重复更新。");

        // Compute exact changed + locally damaged files in parallel.
        var existingByPath = existing.Files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        var verifiedDirs = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var needed = new ConcurrentBag<PackageFile>();
        var checkedCount = 0;
        var totalCheck = next.Files.Count;
        var verifyParallelism = Math.Clamp(Environment.ProcessorCount, 4, 8);
        await Task.Run(() =>
        {
            Parallel.ForEach(next.Files, new ParallelOptions { MaxDegreeOfParallelism = verifyParallelism, CancellationToken = cancellation }, file =>
            {
                var matchesLocal = false;
                if (existingByPath.TryGetValue(file.Path, out var prev) &&
                    prev.Size == file.Size &&
                    string.Equals(prev.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    var current = UpdatePackage.Resolve(target, file.Path, verifiedDirs);
                    if (File.Exists(current))
                    {
                        try
                        {
                            UpdatePackage.Verify(current, file.Size, file.Sha256, verifiedDirs);
                            matchesLocal = true;
                        }
                        catch (Exception exception) when (exception is InvalidDataException or IOException)
                        {
                            matchesLocal = false;
                        }
                    }
                }
                if (!matchesLocal) needed.Add(file);
                var done = Interlocked.Increment(ref checkedCount);
                if (done % 128 == 0 || done == totalCheck)
                    progress?.Report(new UpdateProgressReport(done * 5.0 / Math.Max(1, totalCheck), "核对本地文件差异…", 0, 0, 0, false));
            });
        }, cancellation);

        var neededList = needed.ToList();
        var changedPaths = new HashSet<string>(neededList.Select(file => file.Path), StringComparer.OrdinalIgnoreCase);

        if (neededList.Count == 0)
        {
            Directory.CreateDirectory(staged);
            File.WriteAllBytes(UpdatePackage.Resolve(staged, UpdatePackage.ManifestName), manifestBytes);
            progress?.Report(new UpdateProgressReport(100, "准备完成", 0, 0, 0, false));
            return new DeltaResult(next, changedPaths, 0);
        }

        // Fetch ZIP tail (EOCD + Central Directory) via HTTP Range from Portable.zip.
        var portable = release.Portable;
        var tailLen = (int)Math.Min(TailFetchBytes, portable.Size);
        if (tailLen < 22) return null;
        var tailStart = portable.Size - tailLen;

        Uri? resolvedUrl = null;
        byte[]? tailBytes;
        try
        {
            var tailFetch = await client.TryGetRangeAsync(new Uri(portable.Url), tailStart, portable.Size - 1, portable.Size, cancellation);
            if (tailFetch is null) return null;
            tailBytes = tailFetch.Value.Data;
            resolvedUrl = tailFetch.Value.ResolvedUri;
        }
        catch (HttpRequestException) { return null; }

        if (!TryLocateCentralDirectory(tailBytes, tailStart, portable.Size, out var cdOffset, out var cdSize))
            return null;

        byte[] cdBytes;
        if (cdOffset >= tailStart && (cdOffset - tailStart) + cdSize <= tailBytes.Length)
        {
            cdBytes = new byte[cdSize];
            Buffer.BlockCopy(tailBytes, (int)(cdOffset - tailStart), cdBytes, 0, (int)cdSize);
        }
        else
        {
            var cdFetch = await FetchRangeWithRedirectFallbackAsync(client, portable.Url, () => resolvedUrl, uri => resolvedUrl = uri, cdOffset, cdOffset + cdSize - 1, portable.Size, cancellation);
            if (cdFetch is null) return null;
            cdBytes = cdFetch;
        }

        var entries = ParseCentralDirectory(cdBytes, cdOffset);
        if (entries is null) return null;

        var selectedEntries = new List<(PackageFile File, ZipEntryInfo Entry)>(neededList.Count);
        foreach (var file in neededList)
        {
            if (!entries.TryGetValue(file.Path, out var entry)) return null;
            if (entry.UncompressedSize != file.Size || entry.Method is not (0 or 8)) return null;
            selectedEntries.Add((file, entry));
        }

        var chunks = CoalesceRanges(selectedEntries);
        var totalRangeBytes = chunks.Sum(chunk => chunk.Length);
        if (totalRangeBytes > portable.Size * FullFallbackThreshold) return null;

        Directory.CreateDirectory(staged);
        long receivedBytes = 0;
        var clock = Stopwatch.StartNew();
        long lastReportMs = 0;
        using var gate = new SemaphoreSlim(MaxParallelRangeWorkers);
        var urlLock = new object();

        Uri? GetCachedUrl() { lock (urlLock) return resolvedUrl; }
        void SetCachedUrl(Uri uri) { lock (urlLock) resolvedUrl = uri; }

        var tasks = chunks.Select(async chunk =>
        {
            await gate.WaitAsync(cancellation);
            try
            {
                var data = await FetchRangeWithRedirectFallbackAsync(client, portable.Url, GetCachedUrl, SetCachedUrl, chunk.Start, chunk.End, portable.Size, cancellation)
                    ?? throw new InvalidDataException("差量分片下载失败。");
                var totalNow = Interlocked.Add(ref receivedBytes, data.Length);
                var nowMs = clock.ElapsedMilliseconds;
                var prevMs = Interlocked.Read(ref lastReportMs);
                if (totalNow >= totalRangeBytes || nowMs - prevMs >= 80 && Interlocked.CompareExchange(ref lastReportMs, nowMs, prevMs) == prevMs)
                {
                    var speed = clock.Elapsed.TotalSeconds > 0.05 ? totalNow / clock.Elapsed.TotalSeconds : 0;
                    var pct = 5.0 + totalNow * 93.0 / Math.Max(1, totalRangeBytes);
                    progress?.Report(new UpdateProgressReport(Math.Min(98.0, pct), "正在差量下载更新…", totalNow, totalRangeBytes, speed, false));
                }

                await Task.Run(() => ExtractAndVerifyChunk(chunk, data, staged, cancellation), cancellation);
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();

        await Task.WhenAll(tasks);

        File.WriteAllBytes(UpdatePackage.Resolve(staged, UpdatePackage.ManifestName), manifestBytes);
        progress?.Report(new UpdateProgressReport(100, "准备完成", totalRangeBytes, totalRangeBytes, clock.Elapsed.TotalSeconds > 0.05 ? totalRangeBytes / clock.Elapsed.TotalSeconds : 0, false));
        return new DeltaResult(next, changedPaths, totalRangeBytes);
    }

    private static async Task<byte[]?> FetchRangeWithRedirectFallbackAsync(
        UpdateClient client,
        string originalUrl,
        Func<Uri?> getCachedUrl,
        Action<Uri> setCachedUrl,
        long start,
        long end,
        long expectedTotalSize,
        CancellationToken cancellation)
    {
        var cached = getCachedUrl();
        if (cached is not null)
        {
            var direct = await client.TryGetRangeAsync(cached, start, end, expectedTotalSize, cancellation);
            if (direct is not null) return direct.Value.Data;
        }
        var fresh = await client.TryGetRangeAsync(new Uri(originalUrl), start, end, expectedTotalSize, cancellation);
        if (fresh is null) return null;
        setCachedUrl(fresh.Value.ResolvedUri);
        return fresh.Value.Data;
    }

    internal static bool TryLocateCentralDirectory(byte[] tail, long tailStart, long totalSize, out long cdOffset, out long cdSize)
    {
        cdOffset = 0;
        cdSize = 0;
        if (tail.Length < 22) return false;
        for (var i = tail.Length - 22; i >= 0; i--)
        {
            if (tail[i] != 0x50 || tail[i + 1] != 0x4B || tail[i + 2] != 0x05 || tail[i + 3] != 0x06) continue;
            var commentLen = BitConverter.ToUInt16(tail, i + 20);
            if (i + 22 + commentLen != tail.Length) continue;
            var diskNo = BitConverter.ToUInt16(tail, i + 4);
            var cdDiskNo = BitConverter.ToUInt16(tail, i + 6);
            var size = BitConverter.ToUInt32(tail, i + 12);
            var offset = BitConverter.ToUInt32(tail, i + 16);
            if (diskNo != 0 || cdDiskNo != 0 || size == 0xFFFFFFFF || offset == 0xFFFFFFFF) return false;
            if (size == 0 || (long)offset + size > totalSize || (long)offset + size > tailStart + i) return false;
            cdOffset = offset;
            cdSize = size;
            return true;
        }
        return false;
    }

    internal static Dictionary<string, ZipEntryInfo>? ParseCentralDirectory(byte[] cdBytes, long cdOffset)
    {
        var raw = new List<(string Name, ushort Method, long CompressedSize, long UncompressedSize, long LocalOffset)>();
        var pos = 0;
        while (pos + 46 <= cdBytes.Length)
        {
            if (cdBytes[pos] != 0x50 || cdBytes[pos + 1] != 0x4B || cdBytes[pos + 2] != 0x01 || cdBytes[pos + 3] != 0x02)
                return null;
            var flags = BitConverter.ToUInt16(cdBytes, pos + 8);
            var method = BitConverter.ToUInt16(cdBytes, pos + 10);
            var csize = BitConverter.ToUInt32(cdBytes, pos + 20);
            var usize = BitConverter.ToUInt32(cdBytes, pos + 24);
            var nameLen = BitConverter.ToUInt16(cdBytes, pos + 28);
            var extraLen = BitConverter.ToUInt16(cdBytes, pos + 30);
            var commentLen = BitConverter.ToUInt16(cdBytes, pos + 32);
            var extAttr = BitConverter.ToUInt32(cdBytes, pos + 38);
            var localOffset = BitConverter.ToUInt32(cdBytes, pos + 42);
            var nextPos = pos + 46 + nameLen + extraLen + commentLen;
            if (nextPos > cdBytes.Length) return null;
            if (csize == 0xFFFFFFFF || usize == 0xFFFFFFFF || localOffset == 0xFFFFFFFF) return null;
            if (((extAttr >> 16) & 0xF000) == 0xA000) throw new InvalidDataException("更新压缩包包含符号链接。");
            var name = ((flags & 0x0800) != 0 ? Encoding.UTF8 : Encoding.UTF8).GetString(cdBytes, pos + 46, nameLen);
            raw.Add((name, method, csize, usize, localOffset));
            pos = nextPos;
        }
        if (pos != cdBytes.Length || raw.Count == 0 || raw.Count > 60000) return null;

        raw.Sort((a, b) => a.LocalOffset.CompareTo(b.LocalOffset));
        var map = new Dictionary<string, ZipEntryInfo>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < raw.Count; i++)
        {
            var cur = raw[i];
            var spanEnd = i + 1 < raw.Count ? raw[i + 1].LocalOffset - 1 : cdOffset - 1;
            if (spanEnd < cur.LocalOffset) return null;
            if (cur.Name == Prefix || cur.Name.EndsWith('/')) continue;
            if (!cur.Name.StartsWith(Prefix, StringComparison.Ordinal)) return null;
            var relative = cur.Name[Prefix.Length..];
            if (!map.TryAdd(relative, new ZipEntryInfo(relative, cur.Method, cur.CompressedSize, cur.UncompressedSize, cur.LocalOffset, spanEnd)))
                throw new InvalidDataException("更新压缩包包含重复文件。");
        }
        return map;
    }

    internal static List<RangeChunk> CoalesceRanges(List<(PackageFile File, ZipEntryInfo Entry)> items)
    {
        var ordered = items.OrderBy(item => item.Entry.LocalHeaderOffset).ToList();
        var chunks = new List<RangeChunk>();
        foreach (var item in ordered)
        {
            if (chunks.Count > 0)
            {
                var last = chunks[^1];
                var gap = item.Entry.LocalHeaderOffset - (last.End + 1);
                var mergedLen = item.Entry.SpanEnd - last.Start + 1;
                if (gap <= MaxCoalesceGap && mergedLen <= MaxCoalescedChunk)
                {
                    last.Entries.Add(item);
                    chunks[^1] = last with { End = Math.Max(last.End, item.Entry.SpanEnd) };
                    continue;
                }
            }
            chunks.Add(new RangeChunk(item.Entry.LocalHeaderOffset, item.Entry.SpanEnd, new List<(PackageFile, ZipEntryInfo)> { item }));
        }
        return chunks;
    }

    internal static void ExtractAndVerifyChunk(RangeChunk chunk, byte[] chunkBytes, string staged, CancellationToken cancellation)
    {
        foreach (var (file, entry) in chunk.Entries)
        {
            cancellation.ThrowIfCancellationRequested();
            var relOffset = checked((int)(entry.LocalHeaderOffset - chunk.Start));
            if (relOffset < 0 || relOffset + 30 > chunkBytes.Length)
                throw new InvalidDataException("差量分片偏移无效。");
            if (chunkBytes[relOffset] != 0x50 || chunkBytes[relOffset + 1] != 0x4B || chunkBytes[relOffset + 2] != 0x03 || chunkBytes[relOffset + 3] != 0x04)
                throw new InvalidDataException("差量分片文件头无效。");
            var localNameLen = BitConverter.ToUInt16(chunkBytes, relOffset + 26);
            var localExtraLen = BitConverter.ToUInt16(chunkBytes, relOffset + 28);
            var dataStart = relOffset + 30 + localNameLen + localExtraLen;
            var compressedLen = checked((int)entry.CompressedSize);
            if (dataStart < 0 || dataStart + compressedLen > chunkBytes.Length)
                throw new InvalidDataException("差量分片数据截断。");

            var destination = UpdatePackage.Resolve(staged, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long written = 0;

            using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            {
                if (entry.Method == 0)
                {
                    if (compressedLen != file.Size) throw new InvalidDataException("差量文件大小不匹配。");
                    if (compressedLen > 0)
                    {
                        hash.AppendData(chunkBytes, dataStart, compressedLen);
                        output.Write(chunkBytes, dataStart, compressedLen);
                        written = compressedLen;
                    }
                }
                else if (entry.Method == 8)
                {
                    using var compressed = new MemoryStream(chunkBytes, dataStart, compressedLen, writable: false);
                    using var deflate = new DeflateStream(compressed, CompressionMode.Decompress);
                    var buffer = new byte[65536];
                    int read;
                    while ((read = deflate.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        written += read;
                        if (written > file.Size) throw new InvalidDataException("差量解压超出预期大小。");
                        hash.AppendData(buffer, 0, read);
                        output.Write(buffer, 0, read);
                    }
                }
                else
                {
                    throw new InvalidDataException("不支持的压缩方式。");
                }
            }

            if (written != file.Size || !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(destination)) File.Delete(destination);
                throw new InvalidDataException("差量文件校验未通过：" + file.Path);
            }
        }
    }

    internal static string FormatSpeed(long downloadedBytes, long totalBytes, double bytesPerSecond)
    {
        if (totalBytes <= 0) return "";
        var dlMb = downloadedBytes / (1024.0 * 1024.0);
        var totalMb = totalBytes / (1024.0 * 1024.0);
        var sizePart = totalMb >= 1.0
            ? $"{dlMb:0.0} / {totalMb:0.0} MB"
            : $"{downloadedBytes / 1024.0:0} / {totalBytes / 1024.0:0} KB";
        if (bytesPerSecond >= 1024 * 1024)
            return $"{sizePart} · {bytesPerSecond / (1024.0 * 1024.0):0.1} MB/s";
        if (bytesPerSecond >= 1024)
            return $"{sizePart} · {bytesPerSecond / 1024.0:0} KB/s";
        return sizePart;
    }
}
