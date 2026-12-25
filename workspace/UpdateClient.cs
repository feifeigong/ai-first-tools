using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AIFirst.Workspace;

internal sealed record UpdateAsset(string Name, string Url, long Size, string Digest);
internal sealed record UpdateRelease(string Version, UpdateAsset Installer, UpdateAsset Portable, UpdateAsset Checksums, UpdateAsset? Core = null, UpdateAsset? Manifest = null);

internal sealed class UpdateClient : IDisposable
{
    internal const string Repository = "https://github.com/feifeigong/ai-first-tools";
    internal const string ReleasesApi = "https://api.github.com/repos/feifeigong/ai-first-tools/releases?per_page=100";
    internal static string CurrentVersion => typeof(App).Assembly.GetName().Version!.ToString(3);
    private readonly HttpClient client;

    internal UpdateClient(HttpMessageHandler? handler = null)
    {
        client = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false });
        client.Timeout = Timeout.InfiniteTimeSpan;
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AI-First-Tools/" + CurrentVersion);
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
    }

    internal static Version ParseVersion(string text)
    {
        if (!Regex.IsMatch(text, @"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$")) throw new InvalidDataException("版本信息无效。");
        return Version.Parse(text);
    }

    internal static void ValidateAsset(UpdateAsset asset, string version, string name)
    {
        if (asset.Name != name || asset.Size <= 0 || asset.Size > 1024L * 1024 * 1024 || !Regex.IsMatch(asset.Digest, "^[a-fA-F0-9]{64}$") ||
            asset.Url != Repository + "/releases/download/v" + version + "/" + name)
            throw new InvalidDataException("更新包信息不完整或来源不匹配。");
    }

    internal static UpdateRelease? SelectRelease(string json, string current)
    {
        var currentVersion = ParseVersion(current);
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("更新列表无效。");
        UpdateRelease? latest = null;
        foreach (var release in document.RootElement.EnumerateArray())
        {
            try
            {
                if (release.GetProperty("draft").GetBoolean() || release.GetProperty("published_at").ValueKind != JsonValueKind.String) continue;
                var tag = release.GetProperty("tag_name").GetString() ?? "";
                if (!tag.StartsWith('v')) continue;
                var version = tag[1..];
                var parsed = ParseVersion(version);
                if (parsed <= currentVersion || latest is not null && parsed <= ParseVersion(latest.Version)) continue;
                UpdateAsset Asset(string name)
                {
                    var matches = release.GetProperty("assets").EnumerateArray().Where(asset => asset.GetProperty("name").GetString() == name).ToArray();
                    if (matches.Length != 1) throw new InvalidDataException("更新包缺失或重复。");
                    var data = matches[0];
                    if (data.GetProperty("state").GetString() != "uploaded") throw new InvalidDataException("更新尚未上传完成。");
                    var digest = data.GetProperty("digest").GetString() ?? "";
                    if (!digest.StartsWith("sha256:", StringComparison.Ordinal)) throw new InvalidDataException("更新缺少校验值。");
                    var asset = new UpdateAsset(name, data.GetProperty("browser_download_url").GetString() ?? "", data.GetProperty("size").GetInt64(), digest[7..]);
                    ValidateAsset(asset, version, name);
                    return asset;
                }
                UpdateAsset? OptionalAsset(string name)
                {
                    var matches = release.GetProperty("assets").EnumerateArray().Where(asset => asset.GetProperty("name").GetString() == name).ToArray();
                    if (matches.Length == 0) return null;
                    if (matches.Length != 1) throw new InvalidDataException("更新包缺失或重复。");
                    var data = matches[0];
                    if (data.GetProperty("state").GetString() != "uploaded") throw new InvalidDataException("更新尚未上传完成。");
                    var digest = data.GetProperty("digest").GetString() ?? "";
                    if (!digest.StartsWith("sha256:", StringComparison.Ordinal)) throw new InvalidDataException("更新缺少校验值。");
                    var asset = new UpdateAsset(name, data.GetProperty("browser_download_url").GetString() ?? "", data.GetProperty("size").GetInt64(), digest[7..]);
                    ValidateAsset(asset, version, name);
                    return asset;
                }
                latest = new UpdateRelease(
                    version,
                    Asset("AI-First-Tools-Setup-" + version + ".exe"),
                    Asset("AI-First-Tools-Portable-" + version + "-win-x64.zip"),
                    Asset("SHA256SUMS.txt"),
                    OptionalAsset("AI-First-Tools-Core-" + version + "-win-x64.zip"),
                    OptionalAsset("AI-First-Tools-Manifest-" + version + ".json"));
            }
            catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException or FormatException or ArgumentException or KeyNotFoundException or OverflowException) { }
        }
        return latest;
    }

    internal async Task<UpdateRelease?> CheckAsync(CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await GetAsync(new Uri(ReleasesApi), false, deadline.Token);
        if (response.StatusCode == System.Net.HttpStatusCode.Forbidden || (int)response.StatusCode == 429) throw new HttpRequestException("检查更新太频繁，请稍后再试。", null, response.StatusCode);
        response.EnsureSuccessStatusCode();
        var bytes = await ReadLimitedAsync(response, 4 * 1024 * 1024, deadline.Token);
        return SelectRelease(Encoding.UTF8.GetString(bytes), CurrentVersion);
    }

    private async Task<HttpResponseMessage> GetReliableAsync(Uri address, bool asset, CancellationToken cancellation)
    {
        for (var attempt = 1; ; attempt++)
        {
            HttpResponseMessage response;
            try { response = await GetAsync(address, asset, cancellation); }
            catch (HttpRequestException) when (attempt < 3)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(400 * attempt), cancellation);
                continue;
            }
            if (attempt < 3 && response.StatusCode is System.Net.HttpStatusCode.BadGateway or System.Net.HttpStatusCode.ServiceUnavailable or System.Net.HttpStatusCode.GatewayTimeout)
            {
                response.Dispose();
                await Task.Delay(TimeSpan.FromMilliseconds(400 * attempt), cancellation);
                continue;
            }
            return response;
        }
    }

    private async Task<(HttpResponseMessage Response, Uri ResolvedUri)> GetWithResolvedUriAsync(Uri address, bool asset, long? rangeStart, long? rangeEnd, CancellationToken cancellation)
    {
        for (var redirects = 0; redirects <= 5; redirects++)
        {
            if (!AllowedAddress(address, asset)) throw new InvalidDataException("更新下载地址不安全。");
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            if (rangeStart.HasValue && rangeEnd.HasValue)
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(rangeStart.Value, rangeEnd.Value);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return (response, address);
            var location = response.Headers.Location;
            response.Dispose();
            if (location is null) throw new InvalidDataException("更新下载跳转无效。");
            address = location.IsAbsoluteUri ? location : new Uri(address, location);
        }
        throw new InvalidDataException("更新下载跳转过多。");
    }

    private async Task<HttpResponseMessage> GetAsync(Uri address, bool asset, CancellationToken cancellation)
    {
        var (response, _) = await GetWithResolvedUriAsync(address, asset, null, null, cancellation);
        return response;
    }

    internal async Task<(byte[] Data, Uri ResolvedUri)?> TryGetRangeAsync(Uri address, long start, long end, long expectedTotalSize, CancellationToken cancellation)
    {
        if (start < 0 || end < start || end >= expectedTotalSize) throw new InvalidDataException("更新分片范围无效。");
        var expectedLength = end - start + 1;
        if (expectedLength > 16 * 1024 * 1024) throw new InvalidDataException("更新分片过大。");
        for (var attempt = 1; ; attempt++)
        {
            HttpResponseMessage response;
            Uri resolved;
            try { (response, resolved) = await GetWithResolvedUriAsync(address, true, start, end, cancellation); }
            catch (HttpRequestException) when (attempt < 3)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(350 * attempt), cancellation);
                continue;
            }
            using (response)
            {
                if (attempt < 3 && response.StatusCode is System.Net.HttpStatusCode.BadGateway or System.Net.HttpStatusCode.ServiceUnavailable or System.Net.HttpStatusCode.GatewayTimeout)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(350 * attempt), cancellation);
                    continue;
                }
                if (response.StatusCode != System.Net.HttpStatusCode.PartialContent) return null;
                var contentRange = response.Content.Headers.ContentRange;
                if (contentRange is null || !contentRange.HasRange || contentRange.From != start || contentRange.To != end || (contentRange.HasLength && contentRange.Length != expectedTotalSize))
                    return null;
                var bytes = await ReadLimitedAsync(response, (int)expectedLength, cancellation);
                if (bytes.Length != expectedLength) return null;
                return (bytes, resolved);
            }
        }
    }

    internal async Task<string> FetchVerifiedChecksumsAsync(UpdateRelease release, CancellationToken cancellation)
    {
        ValidateAsset(release.Checksums, release.Version, "SHA256SUMS.txt");
        if (release.Checksums.Size > 65536) throw new InvalidDataException("校验文件过大。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        using var checksumResponse = await GetReliableAsync(new Uri(release.Checksums.Url), true, deadline.Token);
        checksumResponse.EnsureSuccessStatusCode();
        var checksums = await ReadLimitedAsync(checksumResponse, 65536, deadline.Token);
        if (checksums.Length != release.Checksums.Size || !string.Equals(Convert.ToHexString(SHA256.HashData(checksums)), release.Checksums.Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("校验文件下载不完整。");
        return Encoding.UTF8.GetString(checksums);
    }

    internal async Task<byte[]> DownloadBytesVerifiedAsync(UpdateAsset asset, string version, string expectedName, CancellationToken cancellation)
    {
        ValidateAsset(asset, version, expectedName);
        if (asset.Size > 16 * 1024 * 1024) throw new InvalidDataException("清单文件过大。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        using var response = await GetReliableAsync(new Uri(asset.Url), true, deadline.Token);
        response.EnsureSuccessStatusCode();
        var bytes = await ReadLimitedAsync(response, (int)asset.Size, deadline.Token);
        if (bytes.Length != asset.Size || !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), asset.Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("清单文件校验未通过。");
        return bytes;
    }

    internal static bool AllowedAddress(Uri address, bool asset) => address.Scheme == "https" && address.IsDefaultPort && string.IsNullOrEmpty(address.UserInfo) &&
        (asset ? address.Host == "github.com" && address.AbsolutePath.StartsWith("/feifeigong/ai-first-tools/releases/download/", StringComparison.Ordinal) || address.Host == "release-assets.githubusercontent.com" || address.Host == "objects.githubusercontent.com" : address.AbsoluteUri == ReleasesApi);

    private static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, int limit, CancellationToken cancellation)
    {
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("更新信息过大。");
        using var input = await response.Content.ReadAsStreamAsync(cancellation);
        using var output = new MemoryStream();
        var buffer = new byte[16384];
        int count;
        while ((count = await input.ReadAsync(buffer, cancellation)) > 0)
        {
            if (output.Length + count > limit) throw new InvalidDataException("更新信息过大。");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    internal static void ValidateChecksums(string text, UpdateAsset asset)
    {
        var matches = text.Split('\n').Select(line => Regex.Match(line.TrimEnd('\r'), @"^([a-fA-F0-9]{64})  (.+)$")).Where(match => match.Success && match.Groups[2].Value == asset.Name).ToArray();
        if (matches.Length != 1 || !string.Equals(matches[0].Groups[1].Value, asset.Digest, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("更新校验文件与发布包不匹配。");
    }

    internal Task DownloadAsync(UpdateRelease release, UpdateAsset asset, string destination, IProgress<double>? progress, CancellationToken cancellation) =>
        DownloadWithProgressAsync(release, asset, destination, progress is null ? null : new Progress<UpdateProgressReport>(r => progress.Report(r.IsIndeterminate ? -1 : r.Percent)), cancellation);

    internal async Task DownloadWithProgressAsync(UpdateRelease release, UpdateAsset asset, string destination, IProgress<UpdateProgressReport>? progress, CancellationToken cancellation)
    {
        var expectedName = asset == release.Installer ? "AI-First-Tools-Setup-" + release.Version + ".exe"
            : asset == release.Core ? "AI-First-Tools-Core-" + release.Version + "-win-x64.zip"
            : asset == release.Manifest ? "AI-First-Tools-Manifest-" + release.Version + ".json"
            : "AI-First-Tools-Portable-" + release.Version + "-win-x64.zip";
        ValidateAsset(asset, release.Version, expectedName);
        var checksumText = await FetchVerifiedChecksumsAsync(release, cancellation);
        ValidateChecksums(checksumText, asset);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var partial = destination + ".partial";
        try
        {
            if (asset.Size >= 4 * 1024 * 1024 && await TryDownloadParallelAsync(asset, partial, progress, deadline.Token))
            {
                File.Move(partial, destination);
                return;
            }
            if (File.Exists(partial)) File.Delete(partial);
            using var response = await GetReliableAsync(new Uri(asset.Url), true, deadline.Token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length && length != asset.Size) throw new InvalidDataException("更新包大小不匹配。");
            using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            long lastReportMs = 0;
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[65536];
                long received = 0;
                int count;
                while ((count = await input.ReadAsync(buffer, deadline.Token)) > 0)
                {
                    received += count;
                    if (received > asset.Size) throw new InvalidDataException("更新包大小不匹配。");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), deadline.Token);
                    var nowMs = clock.ElapsedMilliseconds;
                    if (received == asset.Size || nowMs - lastReportMs >= 80)
                    {
                        lastReportMs = nowMs;
                        var speed = clock.Elapsed.TotalSeconds > 0.05 ? received / clock.Elapsed.TotalSeconds : 0;
                        progress?.Report(new UpdateProgressReport(received * 100.0 / asset.Size, "正在下载更新…", received, asset.Size, speed, false));
                    }
                }
                if (received != asset.Size || !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), asset.Digest, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("更新包校验未通过，请重新下载。");
            }
            File.Move(partial, destination);
        }
        finally { if (File.Exists(partial)) File.Delete(partial); }
    }

    private async Task<bool> TryDownloadParallelAsync(UpdateAsset asset, string partial, IProgress<UpdateProgressReport>? progress, CancellationToken cancellation)
    {
        // Probe 1 byte to verify Range support and capture resolved CDN URL.
        var probe = await TryGetRangeAsync(new Uri(asset.Url), 0, 0, asset.Size, cancellation);
        if (probe is null) return false;
        var resolvedUrl = probe.Value.ResolvedUri;
        var urlLock = new object();
        Uri GetUrl() { lock (urlLock) return resolvedUrl; }
        void SetUrl(Uri u) { lock (urlLock) resolvedUrl = u; }

        const int workers = 4;
        const long chunkSize = 2 * 1024 * 1024;
        var ranges = new List<(long Start, long End)>();
        for (long pos = 0; pos < asset.Size; pos += chunkSize)
            ranges.Add((pos, Math.Min(asset.Size - 1, pos + chunkSize - 1)));

        long received = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long lastReportMs = 0;
        using var gate = new SemaphoreSlim(workers);

        using (var handle = File.OpenHandle(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, FileOptions.Asynchronous, preallocationSize: asset.Size))
        {
            RandomAccess.SetLength(handle, asset.Size);
            var tasks = ranges.Select(async range =>
            {
                await gate.WaitAsync(cancellation);
                try
                {
                    var fetched = await TryGetRangeAsync(GetUrl(), range.Start, range.End, asset.Size, cancellation);
                    if (fetched is null)
                    {
                        fetched = await TryGetRangeAsync(new Uri(asset.Url), range.Start, range.End, asset.Size, cancellation);
                        if (fetched is null) throw new HttpRequestException("并发分片不可用");
                        SetUrl(fetched.Value.ResolvedUri);
                    }
                    await RandomAccess.WriteAsync(handle, fetched.Value.Data, range.Start, cancellation);
                    var nowBytes = Interlocked.Add(ref received, fetched.Value.Data.Length);
                    var nowMs = clock.ElapsedMilliseconds;
                    var prevMs = Interlocked.Read(ref lastReportMs);
                    if (nowBytes >= asset.Size || nowMs - prevMs >= 80 && Interlocked.CompareExchange(ref lastReportMs, nowMs, prevMs) == prevMs)
                    {
                        var speed = clock.Elapsed.TotalSeconds > 0.05 ? nowBytes / clock.Elapsed.TotalSeconds : 0;
                        progress?.Report(new UpdateProgressReport(nowBytes * 100.0 / asset.Size, "正在加速下载更新…", nowBytes, asset.Size, speed, false));
                    }
                }
                finally { gate.Release(); }
            }).ToArray();

            try { await Task.WhenAll(tasks); }
            catch (HttpRequestException) { return false; }
        }

        if (received != asset.Size) return false;
        progress?.Report(new UpdateProgressReport(99, "正在核对安装包完整性…", asset.Size, asset.Size, 0, false));
        using var stream = new FileStream(partial, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(stream)), asset.Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("更新包校验未通过，请重新下载。");
        return true;
    }

    public void Dispose() => client.Dispose();
}
