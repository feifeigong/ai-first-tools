using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace AIFirst.Workspace;

internal sealed record ResetNewsItem(string Id, string Summary, string Text, string Kind, DateTimeOffset PublishedAt, string Url,
    string SourceLabel = "Tibo · X", string SourceUrl = "https://x.com/thsottiaux", string GroupId = "", bool Historical = false,
    string Channel = "codex")
{
    internal bool IsGemini => string.Equals(Channel, "gemini", StringComparison.OrdinalIgnoreCase)
        || string.Equals(SourceUrl, "https://x.com/_mohansolo", StringComparison.OrdinalIgnoreCase);
}

internal sealed record ResetNewsSnapshot(bool Enabled, string StatusText, string DetailText, DateTimeOffset? LastCheckedAt,
    IReadOnlyList<ResetNewsItem> Items, bool Fresh = false, DateTimeOffset? LastSuccess = null, DateTimeOffset? NextCheck = null, bool Partial = false,
    bool CodexFresh = false, bool GeminiFresh = false);

internal sealed partial class ResetNewsService : IDisposable
{
    internal const string FeedUrl = "https://codex-reset.com/api/feed";
    internal const string GeminiLatestUrl = "https://geminireset.app/api/v1/latest";
    internal const string GeminiAppUrl = "https://geminireset.app/";
    internal const string GeminiOrgUrl = "https://geminireset.org/";
    internal const string GeminiSyndicationUrl = "https://syndication.twitter.com/srv/timeline-profile/screen-name/_mohansolo";
    private const int MaxBytes = 1024 * 1024;
    private static readonly TimeSpan Freshness = TimeSpan.FromMinutes(15);
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, MaxDepth = 32 };
    private readonly HttpClient http;
    private readonly Func<DateTimeOffset> clock;
    private readonly bool ownsHttp;
    private readonly bool includeHistory;
    private readonly bool includeBootstrap;
    private readonly bool enableExtendedSources;
    private readonly TimeSpan autoInterval;
    private readonly TimeSpan manualInterval;
    private readonly int maxFailureBackoffMinutes;
    private readonly CancellationTokenSource lifetime = new();
    private string previousSnapshot = "";
    private bool disposed;

    private sealed class Saved
    {
        public Saved() { }
        public int Version { get; set; } = 1;
        public bool Enabled { get; set; } = true;
        public bool Initialized { get; set; }
        public DateTimeOffset? AlertSince { get; set; }
        public DateTimeOffset? LastCheckedAt { get; set; }
        public DateTimeOffset? LastSuccess { get; set; }
        public DateTimeOffset? FetchedAt { get; set; }
        public DateTimeOffset? NextCheck { get; set; }
        public bool Fresh { get; set; }
        public bool CodexFresh { get; set; }
        public bool GeminiFresh { get; set; }
        public DateTimeOffset? GeminiLastSuccess { get; set; }
        public DateTimeOffset? GeminiSyndicationCheckedAt { get; set; }
        public bool Partial { get; set; }
        public int Failures { get; set; }
        public List<ResetNewsItem> Items { get; set; } = new();
        public List<string> Pending { get; set; } = new();
        public Dictionary<string, DateTimeOffset> Seen { get; set; } = new();
        public Dictionary<string, DateTimeOffset> SeenStages { get; set; } = new();
        public List<Candidate> HistoryQueue { get; set; } = new();
        public Dictionary<string, DateTimeOffset> HistoryChecked { get; set; } = new();
        public int HistoryOffset { get; set; }
        public DateTimeOffset? HistoryNextPage { get; set; }
        public string? HistoryFrom { get; set; }
        public int DiscoveryRevision { get; set; }
        public Dictionary<string, DateTimeOffset> HistoryRetryAfter { get; set; } = new();
        public DateTimeOffset? HistoryHeadCheckedAt { get; set; }
        public bool HistorySourcePartial { get; set; }
    }

    private sealed record Candidate(string Id, string Text, DateTimeOffset At, string? Parent, bool Historical = false, bool RelatedHint = false, bool DiscoveryOnly = false);
    private sealed record Feed(DateTimeOffset FetchedAt, List<Candidate> Candidates, List<Candidate> History);
    private sealed record Verified(string Id, string Text, bool Complete = true);

    internal static string DefaultDirectory => Path.Combine(App.UserDataRoot,"reset-notices");
    internal string DataDirectory { get; }
    internal ResetNewsSnapshot Snapshot { get; private set; } = new(true, "正在查看重置消息", "只在发现明确的新消息时提醒。", null, Array.Empty<ResetNewsItem>());
    internal event Action<ResetNewsSnapshot>? Changed;

    internal ResetNewsService() : this(DefaultDirectory, CreateClient(), () => DateTimeOffset.UtcNow, true, true, true, true, TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(15), 10) { }
    internal ResetNewsService(string dataDirectory, HttpClient httpClient, Func<DateTimeOffset> clock, bool includeHistory = true, bool includeBootstrap = false)
        : this(dataDirectory, httpClient, clock, false, includeHistory, includeBootstrap, false, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(30), 60) { }
    internal ResetNewsService(string dataDirectory, HttpClient httpClient, Func<DateTimeOffset> clock, bool includeHistory, bool includeBootstrap, bool enableExtendedSources)
        : this(dataDirectory, httpClient, clock, false, includeHistory, includeBootstrap, enableExtendedSources, TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(15), 10) { }
    private ResetNewsService(string dataDirectory, HttpClient httpClient, Func<DateTimeOffset> clock, bool ownsHttp, bool includeHistory, bool includeBootstrap,
        bool enableExtendedSources, TimeSpan autoInterval, TimeSpan manualInterval, int maxFailureBackoffMinutes)
    {
        DataDirectory = Path.GetFullPath(dataDirectory);
        http = httpClient;
        this.clock = clock;
        this.ownsHttp = ownsHttp;
        this.includeHistory = includeHistory;
        this.includeBootstrap = includeBootstrap;
        this.enableExtendedSources = enableExtendedSources;
        this.autoInterval = autoInterval;
        this.manualInterval = manualInterval;
        this.maxFailureBackoffMinutes = maxFailureBackoffMinutes;
        ReadCached();
    }

    private static HttpClient CreateClient() => new(new HttpClientHandler
    {
        UseCookies = false, UseDefaultCredentials = false, Credentials = null, AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private string StateFile => Path.Combine(DataDirectory, "state.json");
    private static void Plain(string path)
    {
        if (File.Exists(path) || Directory.Exists(path))
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("提醒设置暂时无法读取。");
    }

    private FileStream? TryLock(string name)
    {
        Plain(DataDirectory);
        Directory.CreateDirectory(DataDirectory);
        var path = Path.Combine(DataDirectory, name);
        Plain(path);
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }

    private FileStream StateLock()
    {
        for (var attempt = 0; attempt < 80; attempt++)
        {
            var stream = TryLock("state.lock");
            if (stream is not null) return stream;
            Thread.Sleep(10);
        }
        throw new IOException("提醒设置正在更新，请稍后重试。");
    }

    private static bool IsZeroOrEmptyState(byte[] bytes)
    {
        for (var i = 0; i < bytes.Length; i++)
            if (bytes[i] != 0) return false;
        return true;
    }

    private Saved Load(bool quarantineNullFile = false)
    {
        Plain(DataDirectory);
        Plain(StateFile);
        if (!File.Exists(StateFile)) return Bootstrap(new Saved());
        if (new FileInfo(StateFile).Length > MaxBytes) throw new InvalidDataException();
        var raw = File.ReadAllBytes(StateFile);
        if (IsZeroOrEmptyState(raw))
        {
            if (quarantineNullFile)
            {
                var backup = Path.Combine(DataDirectory, "state.corrupt.bak");
                Plain(backup);
                File.Move(StateFile, backup, true);
            }
            return Bootstrap(new Saved());
        }
        var result = JsonSerializer.Deserialize<Saved>(raw, Json) ?? throw new InvalidDataException();
        if (result.Version != 1 || result.Items is null || result.Pending is null || result.Seen is null || result.SeenStages is null
            || result.Items.Count > 120 || result.Seen.Count > 4000 || result.SeenStages.Count > 4000
            || result.HistoryQueue is null || result.HistoryQueue.Count > 300 || result.HistoryChecked is null || result.HistoryChecked.Count > 600
            || result.DiscoveryRevision is < 0 or > DiscoveryRevision || result.HistoryRetryAfter is null || result.HistoryRetryAfter.Count > 600
            || result.HistoryOffset is < 0 or > 2000 || result.HistoryQueue.Any(item => !ValidCandidate(item))
            || result.Items.Any(item => !ValidItem(item))) throw new InvalidDataException();
        return Bootstrap(result);
    }

    // Both platforms ship the same previously verified PUBLIC posts. This is
    // historical context only: no freshness, alerts or account quota inference.
    private Saved Bootstrap(Saved value)
    {
        if (!includeBootstrap || !includeHistory) return value;
        using var stream = typeof(ResetNewsService).Assembly.GetManifestResourceStream("AIFirst.ResetHistory.json");
        if (stream is null || stream.Length > MaxBytes) throw new InvalidDataException();
        using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 32 });
        if (document.RootElement.GetProperty("version").GetInt32() != 1) throw new InvalidDataException();
        var verified = Time(document.RootElement.GetProperty("verifiedAt").GetString()!);
        var items = document.RootElement.GetProperty("items").Deserialize<List<ResetNewsItem>>(Json) ?? throw new InvalidDataException();
        if (items.Count > 120 || items.Any(item => !ValidItem(item) || !item.Historical || item.PublishedAt > verified)) throw new InvalidDataException();
        var now = clock();
        value.Items = value.Items.Concat(items.Where(item => item.PublishedAt <= now && now - item.PublishedAt < TimeSpan.FromDays(30)))
            .DistinctBy(item => item.Id).OrderByDescending(item => item.PublishedAt).Take(120).ToList();
        return value;
    }

    private void Save(Saved value)
    {
        var temporary = Path.Combine(DataDirectory, "state." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            Plain(StateFile);
            var encoded = JsonSerializer.SerializeToUtf8Bytes(value, Json);
            // Never write a cache that the bounded reader would be unable to open again.
            while (encoded.Length > MaxBytes && (value.HistoryQueue.Count > 0 || value.Items.Count > 1))
            {
                if (value.HistoryQueue.Count > 0) value.HistoryQueue.RemoveAt(value.HistoryQueue.Count - 1);
                else value.Items.RemoveAt(value.Items.Count - 1);
                encoded = JsonSerializer.SerializeToUtf8Bytes(value, Json);
            }
            if (encoded.Length > MaxBytes) throw new InvalidDataException();
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(encoded, 0, encoded.Length);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, StateFile, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private bool IsFresh(Saved value, DateTimeOffset now) => (value.Fresh && value.FetchedAt is { } fetched
        && value.LastSuccess is { } success && now - fetched <= Freshness && now - success <= Freshness
        && fetched <= now.AddMinutes(2) && success <= now.AddMinutes(2))
        || (enableExtendedSources && IsGeminiFresh(value, now));

    private bool IsCodexFresh(Saved value, DateTimeOffset now) => value.Fresh && value.FetchedAt is { } fetched
        && value.LastSuccess is { } success && now - fetched <= Freshness && now - success <= Freshness
        && fetched <= now.AddMinutes(2) && success <= now.AddMinutes(2);

    private bool IsGeminiFresh(Saved value, DateTimeOffset now) => value.GeminiFresh
        && value.GeminiLastSuccess is { } success && now - success <= Freshness && success <= now.AddMinutes(2);

    private void Publish(Saved value)
    {
        if (disposed) return;
        var now = clock();
        var codexFresh = IsCodexFresh(value, now);
        var geminiFresh = enableExtendedSources && IsGeminiFresh(value, now);
        var fresh = codexFresh || geminiFresh;
        var subjectLead = enableExtendedSources ? "Tibo（Codex）与 Varun（Gemini）的" : "Tibo 的";
        var title = !value.Enabled ? "重置消息提醒已关闭" : fresh ? value.Partial ? "消息已更新，部分内容正在重试" : $"正在留意 {subjectLead}重置消息" : value.LastCheckedAt is null ? "正在获取重置消息" : "暂时没取到最新消息，正在自动重试";
        var detail = !value.Enabled ? "旧消息仍可查看，重新开启后继续提醒。" : fresh
            ? value.Partial ? "已核实的消息会正常提醒；暂时无法核对的内容会继续自动检查。" : "发现新的重置预告或确认消息时提醒你；Codex 是否自动用卡由你决定。"
            : value.LastCheckedAt is null ? "有重置预告或完成消息时，会弹窗提醒。" : value.Items.Count > 0 ? "下方是上次保存的消息，发布时间已标出。" : "取到最新消息后会在这里显示，无需一直点刷新。";
        Snapshot = new(value.Enabled, title, detail, value.LastCheckedAt, value.Items.ToArray(), fresh, value.LastSuccess ?? value.GeminiLastSuccess, value.NextCheck, value.Partial, codexFresh, geminiFresh);
        var encoded = JsonSerializer.Serialize(Snapshot, Json);
        if (encoded == previousSnapshot) return;
        previousSnapshot = encoded;
        Changed?.Invoke(Snapshot);
    }

    internal void ReadCached()
    {
        if (disposed) return;
        try { Publish(Load()); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            Snapshot = Snapshot with { Fresh = false, StatusText = "消息暂时无法更新", DetailText = "已保存的设置未改动，请稍后重试。" };
            Changed?.Invoke(Snapshot);
        }
    }

    internal Task SetEnabledAsync(bool enabled)
    {
        if (disposed) return Task.CompletedTask;
        Saved saved;
        using (StateLock())
        {
            saved = Load(quarantineNullFile: true);
            saved.Enabled = enabled;
            if (!enabled) saved.Pending.Clear();
            Save(saved);
        }
        Publish(saved);
        return Task.CompletedTask;
    }

    internal Task RefreshAsync() => RefreshAsync(true);
    internal async Task RefreshAsync(bool manual)
    {
        if (disposed) return;
        using var networkLock = TryLock("request.lock");
        if (networkLock is null) { ReadCached(); return; }
        var now = clock();
        Saved starting;
        var skipped = false;
        using (StateLock())
        {
            var saved = starting = Load(quarantineNullFile: true);
            if (!saved.Enabled || (saved.LastCheckedAt is { } last && now - last < (manual ? manualInterval : autoInterval))
                || (!manual && saved.NextCheck is { } next && now < next)) skipped = true;
            else
            {
                saved.LastCheckedAt = now;
                saved.NextCheck = now + autoInterval;
                Save(saved);
            }
        }
        if (skipped) { Publish(starting); return; }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));

        List<ResetNewsItem> geminiItems = new();
        bool geminiOk = false;
        DateTimeOffset? geminiSyndCheckedAt = starting.GeminiSyndicationCheckedAt;
        Task<(List<ResetNewsItem> Items, bool Ok, DateTimeOffset? SyndChecked)>? geminiTask = enableExtendedSources
            ? ScanGeminiSafeAsync(starting, now, timeout.Token)
            : null;

        try
        {
            var feed = ParseFeed(await ReadJsonAsync(new Uri(FeedUrl), timeout.Token).ConfigureAwait(false), now);
            var scan = await ScanAsync(feed, starting, now, timeout.Token).ConfigureAwait(false);
            if (geminiTask is not null)
            {
                var g = await geminiTask.ConfigureAwait(false);
                geminiItems = g.Items;
                geminiOk = g.Ok;
                geminiSyndCheckedAt = g.SyndChecked;
            }
            var items = scan.Items.Concat(geminiItems).ToList();
            var partial = scan.Partial;
            if (scan.VerificationFailed && scan.Items.Count == 0 && !geminiOk) throw new InvalidDataException();
            if (disposed) return;
            Saved updated;
            using (StateLock())
            {
                var saved = updated = Load(quarantineNullFile: true); // Preserve preference/seen changes made while HTTP was in flight.
                var finished = clock();
                if (!saved.Initialized) { saved.Initialized = true; saved.AlertSince = finished.AddHours(-6); }
                saved.Items = items.GroupBy(item => item.Id).Select(group => group.First()).Concat(saved.Items.Where(old => items.All(item => item.Id != old.Id)))
                    .Where(item => finished - item.PublishedAt < TimeSpan.FromDays(30)).OrderByDescending(item => item.PublishedAt).Take(120).ToList();
                saved.HistoryQueue = scan.Queue;
                saved.HistoryChecked = scan.Checked;
                saved.HistoryOffset = scan.Offset;
                saved.HistoryFrom = scan.From;
                saved.HistoryNextPage = scan.NextPage;
                saved.DiscoveryRevision = DiscoveryRevision;
                saved.HistoryRetryAfter = scan.RetryAfter;
                saved.HistoryHeadCheckedAt = scan.HeadCheckedAt;
                saved.HistorySourcePartial = scan.SourcePartial;
                saved.LastSuccess = finished;
                saved.FetchedAt = feed.FetchedAt;
                saved.Fresh = finished - feed.FetchedAt <= Freshness;
                saved.CodexFresh = saved.Fresh;
                if (enableExtendedSources)
                {
                    saved.GeminiSyndicationCheckedAt = geminiSyndCheckedAt;
                    if (geminiOk)
                    {
                        saved.GeminiFresh = true;
                        saved.GeminiLastSuccess = finished;
                    }
                    else
                    {
                        saved.GeminiFresh = false;
                    }
                    saved.Fresh = saved.CodexFresh || saved.GeminiFresh;
                }
                saved.Partial = partial;
                saved.Pending = saved.Enabled && IsFresh(saved, finished)
                    ? saved.Pending.Concat(saved.Items.Where(item => Eligible(item, saved, finished)
                        && ((item.IsGemini && saved.GeminiFresh) || (!item.IsGemini && IsCodexFresh(saved, finished)))).Select(item => item.Id)).Distinct().ToList()
                    : new();
                saved.Failures = 0;
                saved.NextCheck = now + autoInterval;
                PruneSeen(saved, finished);
                Save(saved);
            }
            Publish(updated);
        }
        catch (Exception exception) when (VerificationFailure(exception))
        {
            if (disposed || lifetime.IsCancellationRequested) return;
            if (geminiTask is not null)
            {
                try
                {
                    var g = await geminiTask.ConfigureAwait(false);
                    geminiItems = g.Items;
                    geminiOk = g.Ok;
                    geminiSyndCheckedAt = g.SyndChecked;
                }
                catch { }
            }
            Scan? history = null;
            if (includeHistory && !timeout.IsCancellationRequested)
                try { history = await ScanAsync(new(now, new(), new()), starting, now, timeout.Token).ConfigureAwait(false); }
                catch (Exception historyFailure) when (VerificationFailure(historyFailure)) { }
            if (disposed || lifetime.IsCancellationRequested) return;
            Saved failed;
            using (StateLock())
            {
                var saved = failed = Load(quarantineNullFile: true);
                var combinedRecovered = (history?.Items ?? Enumerable.Empty<ResetNewsItem>()).Concat(geminiItems).ToList();
                if (combinedRecovered.Count > 0)
                {
                    saved.Items = combinedRecovered.Concat(saved.Items).DistinctBy(item => item.Id)
                        .Where(item => clock() - item.PublishedAt < TimeSpan.FromDays(30)).OrderByDescending(item => item.PublishedAt).Take(120).ToList();
                }
                if (history is not null)
                {
                    saved.HistoryQueue = history.Queue;
                    saved.HistoryChecked = history.Checked;
                    saved.HistoryOffset = history.Offset;
                    saved.HistoryFrom = history.From;
                    saved.HistoryNextPage = history.NextPage;
                    saved.DiscoveryRevision = DiscoveryRevision;
                    saved.HistoryRetryAfter = history.RetryAfter;
                    saved.HistoryHeadCheckedAt = history.HeadCheckedAt;
                    saved.HistorySourcePartial = history.SourcePartial;
                }
                var finished = clock();
                saved.CodexFresh = false;
                if (enableExtendedSources && geminiOk)
                {
                    if (!saved.Initialized) { saved.Initialized = true; saved.AlertSince = finished.AddHours(-6); }
                    saved.GeminiFresh = true;
                    saved.GeminiLastSuccess = finished;
                    saved.GeminiSyndicationCheckedAt = geminiSyndCheckedAt;
                    saved.Fresh = true;
                    saved.Partial = true;
                    saved.Pending = saved.Enabled
                        ? saved.Pending.Concat(saved.Items.Where(item => item.IsGemini && Eligible(item, saved, finished)).Select(item => item.Id)).Distinct().ToList()
                        : new();
                    saved.Failures = 0;
                    saved.NextCheck = finished + autoInterval;
                }
                else
                {
                    saved.Fresh = false;
                    saved.GeminiFresh = false;
                    saved.Partial = false;
                    saved.Pending.Clear();
                    saved.Failures = Math.Min(saved.Failures + 1, 4);
                    saved.NextCheck = finished.AddMinutes(Math.Min(autoInterval.TotalMinutes * Math.Pow(2, saved.Failures - 1), maxFailureBackoffMinutes));
                }
                Save(saved);
            }
            Publish(failed);
        }
    }

    private static string Group(ResetNewsItem item) => string.IsNullOrEmpty(item.GroupId) ? item.Id : item.GroupId;
    private static string Stage(ResetNewsItem item) => Group(item) + ":" + item.Kind;
    private static bool Eligible(ResetNewsItem item, Saved saved, DateTimeOffset now) => !item.Historical && item.Kind != "uncertain" && item.PublishedAt <= now.AddMinutes(2)
        && now - item.PublishedAt <= TimeSpan.FromHours(24) && item.PublishedAt >= saved.AlertSince
        && !ElapsedPreview(item, now)
        && !saved.HistoryRetryAfter.ContainsKey(item.Id)
        && !(item.Kind == "upcoming" && saved.Items.Any(newer => newer.Kind == "announced" && Group(newer) == Group(item) && newer.PublishedAt >= item.PublishedAt))
        && !saved.Seen.ContainsKey(item.Id) && !saved.SeenStages.ContainsKey(Stage(item));
    private static bool ElapsedPreview(ResetNewsItem item, DateTimeOffset now)
    {
        if (item.Kind != "upcoming") return false;
        var view = ResetNewsPresentation.From(item, now);
        return view.ExpectedAt is { } expected && expected <= now && (view.AlternativeAt is null || view.AlternativeAt <= now);
    }
    private static void PruneSeen(Saved saved, DateTimeOffset now)
    {
        saved.Seen = saved.Seen.Where(pair => now - pair.Value < TimeSpan.FromDays(90)).OrderByDescending(pair => pair.Value).Take(2000).ToDictionary(pair => pair.Key, pair => pair.Value);
        saved.SeenStages = saved.SeenStages.Where(pair => now - pair.Value < TimeSpan.FromDays(90)).OrderByDescending(pair => pair.Value).Take(2000).ToDictionary(pair => pair.Key, pair => pair.Value);
    }

    internal bool TryTakeAlert(out ResetNewsItem? item)
    {
        item = null;
        if (disposed) return false;
        try
        {
            Saved saved;
            using (StateLock())
            {
                saved = Load(quarantineNullFile: true);
                var now = clock();
                if (saved.Enabled && IsFresh(saved, now))
                {
                    item = saved.Items.Where(value => saved.Pending.Contains(value.Id) && Eligible(value, saved, now)).OrderByDescending(value => value.PublishedAt).FirstOrDefault();
                    if (item is not null)
                    {
                        var stage = Stage(item);
                        saved.Seen[item.Id] = now;
                        saved.SeenStages[stage] = now;
                        // Same phase in a reply chain is one announcement; edits never renew a seen post.
                        foreach (var related in saved.Items.Where(value => Stage(value) == stage)) saved.Seen[related.Id] = now;
                        saved.Pending.RemoveAll(id => saved.Seen.ContainsKey(id));
                        Save(saved);
                    }
                }
            }
            Publish(saved);
            return item is not null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { ReadCached(); item = null; return false; }
    }

    private async Task<string> ReadJsonAsync(Uri address, CancellationToken cancellation) =>
        await ReadTextAsync(address, "application/json", cancellation).ConfigureAwait(false);

    private async Task<string> ReadTextAsync(Uri address, string accept, CancellationToken cancellation)
    {
        // One unavailable source must not consume the entire refresh budget and
        // prevent the independent history source/other official posts being read.
        using var sourceTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        sourceTimeout.CancelAfter(TimeSpan.FromSeconds(8));
        cancellation = sourceTimeout.Token;
        if (address.Scheme != "https" || !address.IsDefaultPort || address.UserInfo.Length != 0 || !IsAllowedUri(address))
            throw new InvalidDataException();
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Accept.ParseAdd(accept);
        request.Headers.UserAgent.ParseAdd("AI-First-Tools/0.4.15");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
        if ((int)response.StatusCode is < 200 or >= 300 || response.Content.Headers.ContentLength > MaxBytes) throw new HttpRequestException();
        await using var source = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = await source.ReadAsync(buffer, cancellation).ConfigureAwait(false)) != 0)
        {
            if (output.Length + count > MaxBytes) throw new InvalidDataException();
            output.Write(buffer, 0, count);
        }
        return new UTF8Encoding(false, true).GetString(output.ToArray());
    }

    private bool IsAllowedUri(Uri address)
    {
        if ((address.Host == "codex-reset.com" && address.AbsolutePath == "/api/feed")
            || (address.Host == "www.codexreset-news.com" && address.AbsolutePath == "/api/v1/tibo/history")
            || (address.Host == "cdn.syndication.twimg.com" && address.AbsolutePath == "/tweet-result")
            || (address.Host == "publish.x.com" && address.AbsolutePath == "/oembed"))
        {
            return true;
        }
        if (!enableExtendedSources) return false;
        return (address.Host == "api.fxtwitter.com" && Regex.IsMatch(address.AbsolutePath, @"^/(?:thsottiaux|_mohansolo)/status/[1-9][0-9]{14,19}$", RegexOptions.CultureInvariant))
            || (address.Host == "geminireset.app" && address.AbsolutePath is "/api/v1/latest" or "/")
            || (address.Host == "geminireset.org" && address.AbsolutePath == "/")
            || (address.Host == "syndication.twitter.com" && address.AbsolutePath is "/srv/timeline-profile/screen-name/_mohansolo" or "/srv/timeline-profile/screen-name/thsottiaux");
    }

    private static string String(JsonElement value, string key) => value.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString()! : throw new InvalidDataException();
    private static DateTimeOffset Time(string value)
    {
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var stamp))
            return stamp.ToUniversalTime();
        if (DateTimeOffset.TryParseExact(value, "ddd MMM dd HH:mm:ss zzz yyyy", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out stamp))
            return stamp.ToUniversalTime();
        throw new InvalidDataException();
    }
    private static DateTimeOffset IdTime(string id)
    {
        if (!Regex.IsMatch(id, @"^[1-9][0-9]{14,19}$") || !ulong.TryParse(id, out var number)) throw new InvalidDataException();
        return DateTimeOffset.FromUnixTimeMilliseconds(checked((long)(number >> 22) + 1288834974657));
    }
    private static string PostUrl(string id, string handle = "thsottiaux") => "https://x.com/" + handle + "/status/" + id;
    private static bool PostAddress(string address, string id, string handle = "thsottiaux") => Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && uri.Host is "x.com" or "twitter.com" && string.Equals(uri.AbsolutePath.TrimEnd('/'), "/" + handle + "/status/" + id, StringComparison.OrdinalIgnoreCase);
    private static bool AuthorAddress(string address, string handle = "thsottiaux") => Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && uri.Host is "x.com" or "twitter.com" && string.Equals(uri.AbsolutePath.TrimEnd('/'), "/" + handle, StringComparison.OrdinalIgnoreCase);
    private static bool ValidItem(ResetNewsItem item)
    {
        if (item is null || item.Kind is not ("upcoming" or "announced" or "banked" or "banked_pending" or "uncertain")) return false;
        if (item.Id is null || !Regex.IsMatch(item.Id, @"^[1-9][0-9]{14,19}$")) return false;
        if (item.Text is not { Length: > 0 and < 30000 } || item.Summary is not { Length: > 0 and < 300 }) return false;
        if (item.SourceUrl == "https://x.com/thsottiaux") return PostAddress(item.Url, item.Id, "thsottiaux");
        if (item.SourceUrl == "https://x.com/_mohansolo") return PostAddress(item.Url, item.Id, "_mohansolo");
        return false;
    }

    private static Feed ParseFeed(string text, DateTimeOffset now)
    {
        using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 32 });
        var root = document.RootElement;
        if (root.GetProperty("version").GetInt32() != 1 || root.GetProperty("stale").ValueKind != JsonValueKind.False
            || String(root.GetProperty("profile"), "handle") != "thsottiaux" || String(root, "source") != "x-api" || String(root, "source_scope") != "timeline") throw new InvalidDataException();
        var fetched = Time(String(root, "fetched_at"));
        if (now - fetched > Freshness || fetched > now.AddMinutes(2)) throw new InvalidDataException();
        var rows = root.GetProperty("tweets");
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 200) throw new InvalidDataException();
        var result = new List<Candidate>();
        foreach (var row in rows.EnumerateArray())
        {
            var id = String(row, "id");
            var body = String(row, "text");
            var at = Time(String(row, "at"));
            if (!PostAddress(String(row, "url"), id) || body.Length > 12000 || at > now.AddMinutes(2) || Math.Abs((IdTime(id) - at).TotalMinutes) > 5) throw new InvalidDataException();
            string? parent = null;
            if (row.TryGetProperty("is_reply", out var reply) && reply.ValueKind == JsonValueKind.True)
            {
                parent = String(row, "in_reply_to_tweet_id");
                if (IdTime(parent) > at || parent == id) throw new InvalidDataException();
            }
            // Discovery hints may request context verification; they never prove a reset.
            var relatedHint = row.TryGetProperty("tibo_lane", out var lane) && lane.ValueKind == JsonValueKind.String && lane.GetString() == "reset_related"
                || row.TryGetProperty("reset_verification_candidate", out var hinted) && hinted.ValueKind == JsonValueKind.True;
            if (now - at <= TimeSpan.FromDays(30)) result.Add(new(id, body, at, parent, RelatedHint: relatedHint));
        }
        if (result.GroupBy(item => item.Id).Any(group => group.Select(item => item.Text).Distinct().Count() > 1)) throw new InvalidDataException();
        var history = new List<Candidate>();
        if (root.TryGetProperty("events", out var events) && events.ValueKind == JsonValueKind.Array && events.GetArrayLength() <= 300)
            foreach (var entry in events.EnumerateArray())
                try
                {
                    var id = String(entry, "id");
                    // Event summaries, completion labels and operator observation times are not original evidence.
                    var at = IdTime(id);
                    if (PostAddress(String(entry, "url"), id) && at <= now && now - at < TimeSpan.FromDays(30))
                        history.Add(new(id, "", at, null, true, true));
                }
                catch (Exception exception) when (VerificationFailure(exception)) { }
        return new(fetched, result.DistinctBy(item => item.Id).ToList(), history);
    }

    private static Verified ParseEmbed(string json, string id, string handle = "thsottiaux") => ParseEmbedCore(json, id, false, handle);
    private static Verified ParseEmbedCore(string json, string id, bool allowIncomplete, string handle = "thsottiaux")
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
        var root = document.RootElement;
        if (String(root, "type") != "rich" || !AuthorAddress(String(root, "author_url"), handle) || !PostAddress(String(root, "url"), id, handle)) throw new InvalidDataException();
        var html = String(root, "html");
        var quote = Regex.Match(html, @"<blockquote\b[^>]*>.*?</blockquote>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (!quote.Success) throw new InvalidDataException();
        var fragment = Regex.Replace(quote.Value, @"<br\s*/?>", "<br/>", RegexOptions.IgnoreCase);
        fragment = Regex.Replace(fragment, @"&[A-Za-z][A-Za-z0-9]+;", match => string.Concat(WebUtility.HtmlDecode(match.Value).Select(character => "&#" + (int)character + ";")));
        using var reader = XmlReader.Create(new StringReader(fragment), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var element = XElement.Load(reader);
        var paragraphs = element.Elements("p").ToArray();
        if (paragraphs.Length != 1) throw new InvalidDataException();
        var paragraph = paragraphs[0];
        if (!element.Elements("a").Any(anchor => PostAddress((string?)anchor.Attribute("href") ?? "", id, handle))) throw new InvalidDataException();
        foreach (var lineBreak in paragraph.Descendants("br").ToArray()) lineBreak.ReplaceWith(new XText("\n"));
        foreach (var anchor in paragraph.Descendants("a").ToArray())
        {
            var label = anchor.Value;
            if (Regex.IsMatch(label, @"^(?:https?://|pic\.twitter\.com/)", RegexOptions.IgnoreCase)) anchor.Remove();
        }
        var body = Regex.Replace(paragraph.Value, @"\s+", " ").Trim();
        var complete = !IncompleteOriginal(body);
        // A media-only or link-only reply has a valid embed and no text at all. That is
        // verified but says nothing, so it must not be reported as a broken read.
        if (body.Length == 0) return new(id, "", complete);
        if (body.Length > 12000 || (!complete && !allowIncomplete)) throw new InvalidDataException();
        return new(id, body, complete);
    }

    // X's oembed body drops the leading @mentions of a reply while the syndication
    // payload keeps them ("@user Savage, John"). Both are the same post, so the handles
    // are removed before comparing instead of failing every reply to another account.
    private static string Normalize(string value) => Regex.Replace(Regex.Replace(Regex.Replace(
        WebUtility.HtmlDecode(value), @"https?://\S+", "", RegexOptions.IgnoreCase),
        @"^(?:\s*@[A-Za-z0-9_]{1,15})+\s*", ""), @"\s+", " ").Trim();
    internal static bool IncompleteOriginal(string text) => text.Contains('\uFFFD')
        || text.TrimEnd().EndsWith("…", StringComparison.Ordinal) || text.TrimEnd().EndsWith("...", StringComparison.Ordinal);
    private static bool TimingReply(string value) => Regex.IsMatch(value, @"\b(?:lands?|landing|coming|tomorrow|tonight|before\s+\d|later\s+today|(?:by|before)\s+(?:midnight|noon))\b", RegexOptions.IgnoreCase);
    private static bool VerificationFailure(Exception exception) => exception is HttpRequestException or IOException or JsonException or InvalidDataException
        or OperationCanceledException or FormatException or OverflowException or XmlException or InvalidOperationException or KeyNotFoundException or ArgumentException;
    internal static string? Classify(string text)
    {
        var value = Normalize(text).ToLowerInvariant().Replace('’', '\'');
        if (Regex.IsMatch(value, @"\b(?:password|factory|device|router|database|server)\s+reset\b|\breset\s+(?:password|router|database|server)\b")) return null;
        // Tibo's numbered issuance posts are complete past-tense declarations:
        // "Banked 1/2", "Day 28/ Banked 2/2". Do not require a noun he omitted.
        var bankedPart = Regex.Match(value, @"^(?:day\s+\d{1,3}\s*/\s*)?banked\s+(?<part>\d{1,2})\s*/\s*(?<total>\d{1,2})[.!]?$", RegexOptions.CultureInvariant);
        if (bankedPart.Success && int.TryParse(bankedPart.Groups["part"].Value, out var part)
            && int.TryParse(bankedPart.Groups["total"].Value, out var total) && part >= 1 && part <= total && total <= 10) return "banked";
        // Banked credits are a different thing from a reset, and Tibo describes them in
        // two stages: "activated / switched on" (the cards exist but are still on their
        // way) and the cards actually showing up in an account. Keep both apart so a card
        // is never displayed as a quota reset.
        if (Regex.IsMatch(value, @"\bbanked\s+reset\b"))
        {
            if (value.Contains('?') || Regex.IsMatch(value, @"\b(?:not|no|never|if|wish|hope|hopefully|please|should|would|maybe|perhaps|demand)\b[^.!?]{0,60}\bbanked\s+reset\b")
                || Regex.IsMatch(value, @"\bbanked\s+reset\b[^.!?]{0,40}\b(?:not|never|isn't|aren't|won't|hasn't|haven't)\b")) return null;
            var landed = Regex.IsMatch(value, @"\b(?:in\s+your\s+account|credited|deposited|you\s+can\s+use|go\s+use|use\s+(?:it|them))\b");
            var activated = Regex.IsMatch(value, @"\b(?:activ\w*|enabl\w*|turn(?:s|ed)?\s+on|switch(?:es|ed)?\s+on|live|online|ready|available|ship(?:s|ped)?|grant(?:s|ed|ing)?|issu(?:es|ed|ing)?|load(?:s|ed|ing)?|add(?:s|ed|ing)?|giv(?:e|es|en|ing)?|roll(?:s|ed|ing)?\s+out)\b|\bhave\b.{0,55}\bbanked\s+reset\b");
            // "should land sometime soon" or "we'll be adding" means enabled/promised now, landing soon.
            var pending = Regex.IsMatch(value, @"\b(?:should|will|going\s+to|gonna|soon|sometime|shortly|rolling|rollout|roll\s+out|propagat\w*|land\w*|arriv\w*|coming|pending)\b|'\s*ll\b");
            if (landed && !pending) return "banked";
            if (!activated) return null;
            return pending ? "banked_pending" : "banked";
        }
        if (Regex.IsMatch(value, @"\b(?:please|wish|hope|hopefully|if|should|don't|won't|cannot|can't)\b.{0,90}\breset\w*\b|\breset\w*\b.{0,30}\bplease\b|\b(?:not|no|never)\s+(?:a\s+|yet\s+|any\s+)?reset\w*\b|\bnot\s+(?:done|complete|completed|live|online|propagated|resetting|landing|coming|happening)\b")) return null;
        if (Regex.IsMatch(value, @"\b(?:codex|quota|usage|limits?|reset\s+day|side\s+of\s+reset)\b|\bday\s+\d+\s*/")
            && Regex.IsMatch(value, @"\breset\b") && Regex.IsMatch(value, @"\bit'?s\s+done[.!]")) return "announced";
        if (value.Contains('?')) return null;

        // Upcoming resets — including Tibo's casual phrasing ("Tomorrow, we reset again",
        // "Global reset tomorrow around 4pm PST", "Reset incoming", "Will by by EOD") —
        // are evaluated BEFORE completed checks so dual tweets ("all done. Tomorrow, we reset again")
        // trigger an upcoming reset alert instead of getting swallowed as completed.
        if (Regex.IsMatch(value, @"\bglobal\s+reset\s+(?:landing\s+)?(?:by|before)\s+(?:eod|end\s+of\s+day)\b")) return "upcoming";
        if (Regex.IsMatch(value, @"\b(?:tomorrow|tonight|later\s+today|soon|this\s+weekend)\s*,?\s*(?:we(?:'ll|\s+will|\s+are|'re)?\s+)?(?:(?:going\s+to|gonna)\s+)?reset(?:ting)?(?:\s+again)?\b")) return "upcoming";
        if (Regex.IsMatch(value, @"\b(?:we(?:'ll|\s+will|\s+are|'re)?\s+)?(?:(?:going\s+to|gonna|plan(?:ning)?\s+to|about\s+to)\s+)?reset(?:ting)?\s+(?:everyone\s+|all\s+(?:users\s+|accounts\s+)?)?(?:again\s+)?(?:tomorrow|tonight|soon|later|by\s+(?:eod|end\s+of\s+day|midnight|noon|\d+(?::\d{2})?\w*)|before\s+(?:midnight|noon|\d+(?::\d{2})?\w*)|around\s+\d+(?::\d{2})?\w*|at\s+\d+(?::\d{2})?\w*|in\s+\d{1,3}\s*(?:hours?|hrs?|minutes?|mins?)|within\s+(?:the\s+next\s+)?\d{1,3}\s*(?:hours?|hrs?|minutes?|mins?))\b")) return "upcoming";
        if (Regex.IsMatch(value, @"\b(?:the\s+|a\s+|global\s+|full\s+|codex\s+|quota\s+|usage\s+|another\s+|extra\s+|bonus\s+|next\s+|one\s+more\s+)?resets?\s+(?:is\s+|are\s+|will\s+)?(?:incoming|coming\s+soon|on\s+(?:the|its|their)\s+way|(?:land(?:s|ing)?|arriv(?:e|es|ing)|drop(?:s|ping)?|roll(?:s|ing)?\s+out|scheduled|expected)\s+(?:for\s+)?(?:tomorrow|tonight|soon|today|shortly|by|before|around|at\s+\d|in\s+\d|within\s+)|(?:will|to)\s+(?:happen|land|arrive|drop|be)\b.{0,35}\b(?:tomorrow|tonight|today|soon|by|before|around|at\s+\d|in\s+\d|within\s+|eod|end\s+of\s+day|midnight|noon)|(?:is\s+|are\s+)?(?:tomorrow|tonight|by\s+(?:eod|end\s+of\s+day|midnight|noon|\d+(?::\d{2})?\w*)|before\s+(?:midnight|noon|\d+(?::\d{2})?\w*)|around\s+\d+(?::\d{2})?\w*|at\s+\d+(?::\d{2})?\w*|in\s+\d{1,3}\s*(?:hours?|hrs?|minutes?|mins?)|within\s+(?:the\s+next\s+)?\d{1,3}\s*(?:hours?|hrs?|minutes?|mins?)))\b")) return "upcoming";
        if (Regex.IsMatch(value, @"\b(?:another|extra|bonus|one\s+more)\s+(?:global\s+|full\s+|quota\s+|usage\s+|codex\s+)?reset\b")
            && !Regex.IsMatch(value, @"\b(?:reset\s+(?:is|has\s+been|was)\s+(?:done|complete|completed|live|online|propagated|processed)|we\s+just\s+reset)\b")) return "upcoming";
        if (Regex.IsMatch(value, @"\b(?:global|full)\s+reset\b")
            && Regex.IsMatch(value, @"\b(?:tomorrow|tonight|today|soon|later|eod|end\s+of\s+day|incoming|will|'ll|going\s+to|gonna|around|before|at\s+\d|in\s+\d+)\b")) return "upcoming";
        if (Regex.IsMatch(value, @"\b(?:we(?:'re|\s+are|\s+will|'ll)?\s+)?(?:doing|dropping|shipping|running|pushing|kicking\s+off|giving\s+everyone)\s+(?:a|another|one\s+more|the)\s+(?:global\s+|full\s+|quota\s+|usage\s+|codex\s+)?reset\b"))
            return Regex.IsMatch(value, @"\b(?:tomorrow|tonight|soon|later|will|'ll|going\s+to|gonna|by|before|around|at\s+\d|in\s+\d+|incoming|eod)\b") ? "upcoming" : "announced";

        // Completed resets — including casual phrasing without the word "codex/quota"
        // ("My dot just confirmed that the reset is done", "The reset is live", "Everyone's reset").
        if (Regex.IsMatch(value, @"\bresets?\s+(?:are\s+|have\s+been\s+)?(?:all\s+)?propagated\b|\bput\s+the\s+reset\s+in\s+the\s+bag[.!]\s*all\s+propagated\b|\breset\s+has\s+been\s+processed\b")
            && !Regex.IsMatch(value, @"\b(?:not|no|will|going\s+to|if|when|hope|please|wish|should)\b.{0,100}\b(?:propagated|processed)\b")) return "announced";
        if (Regex.IsMatch(value, @"\b(?:the\s+|global\s+|full\s+|codex\s+|quota\s+|usage\s+)?reset\s+(?:is\s+|has\s+been\s+|was\s+|just\s+)?(?:done|complete|completed|finished|live|online|out|landed|propagated|processed|rolled\s+out|went\s+through)\b")) return "announced";
        if (Regex.IsMatch(value, @"\b(?:everyone(?:'s|\s+has\s+been|\s+is)?|all\s+(?:users|accounts)(?:\s+have\s+been|\s+are)?)\s+(?:just\s+|now\s+)?reset\b|\b(?:we\s+)?just\s+(?:did\s+a\s+|hit\s+(?:the\s+)?)?reset(?:\s+everyone|\s+all\s+(?:users|accounts))\b")) return "announced";

        if (!Regex.IsMatch(value, @"\b(?:codex|quota|usage|limits?|reset\s+day|side\s+of\s+reset)\b") && !Regex.IsMatch(value, @"\bday\s+\d+\s*/")) return null;
        if (Regex.IsMatch(value, @"\breset\b") && Regex.IsMatch(value, @"\bit'?s\s+done[.!]")) return "announced";
        if (Regex.IsMatch(value, @"\b(?:today|tonight)\s+is\s+(?:a\s+)?reset\b|\bit'?s\s+(?:a\s+)?reset\s+today\b|\bday\s+\d+\s*/\s*rest\s+and\s+reset[.!\s]*$")) return "upcoming";
        if (Regex.IsMatch(value, @"\bthat'?s\s+a\s+reset[.!]"))
            return Regex.IsMatch(value, @"\b(?:tomorrow|tonight|soon|later|will|going\s+to)\b") ? "upcoming" : "announced";
        if (Regex.IsMatch(value, @"\bday\s+\d+\s*/\s*(?:le\s+limit\s+)?reset\b")) return "upcoming";
        if (Regex.IsMatch(value, @"\b(?:will|going\s+to|about\s+to|plan\s+to)\b.{0,90}\breset\b|\breset\b.{0,90}\b(?:tomorrow|tonight|soon|later|today)\b|\breset\s+day\b")) return "upcoming";
        if (Regex.IsMatch(value, @"\b(?:have|has|just|already)\s+(?:been\s+)?reset\b|\b(?:limits?|quota)\b.{0,50}\b(?:are|is|were|was|have\s+been|has\s+been)\s+reset\b|\breset\s+(?:is\s+)?(?:done|complete|completed|live|online)\b|\bresetting\b.{0,40}\b(?:codex|quotas?|usage|limits?)\b|\band\s+reset[.!]|\breset[.!]\s*(?:enjoy|done)\b")) return "announced";
        return null;
    }

    internal static string? ClassifyGemini(string text)
    {
        var value = Normalize(text).ToLowerInvariant().Replace('’', '\'');
        if (value.Length == 0 || value.Contains('?')) return null;
        if (Regex.IsMatch(value, @"\b(?:password|factory|device|router|database|server)\s+reset\b|\breset\s+(?:password|router|database|server)\b")) return null;
        if (Regex.IsMatch(value, @"\b(?:please|wish|hope|hopefully|if|should|would|don't|won't|cannot|can't)\b.{0,80}\breset\w*\b|\b(?:not|no|never)\s+(?:a\s+|yet\s+)?reset\w*\b|\bnot\s+(?:resetting|done|complete)\b")) return null;
        if (!Regex.IsMatch(value, @"\b(?:gemini|antigravity|quotas?|usage|limits?|credits?|all\s+models)\b")) return null;

        if (Regex.IsMatch(value, @"\b(?:will|going\s+to|gonna|plan(?:ning)?\s+to|about\s+to)\b.{0,60}\breset\w*\b|\breset(?:ting)?\b.{0,90}\b(?:tomorrow|tonight|soon|later|in\s+\d{1,3}\s*(?:hours?|hrs?|minutes?|mins?)|before\s+\d|by\s+(?:midnight|eod))\b|\b(?:tomorrow|tonight|soon)\s*,?\s*(?:we(?:'ll|\s+will|'re|\s+are)?\s+)?reset(?:ting)?(?:\s+again)?\b|\b(?:another|global)\s+(?:gemini\s+|antigravity\s+)?reset\b.{0,40}\b(?:tomorrow|tonight|soon|today|by|before|around)\b"))
            return "upcoming";

        if (Regex.IsMatch(value, @"\b(?:we(?:'re|\s+are)\s+)?resetting\s+(?:everyone'?s\s+|all\s+(?:antigravity\s+)?users?'?\s+)?(?:gemini\s+|antigravity\s+)?(?:quotas?|usage|limits?)\b")
            || Regex.IsMatch(value, @"\breset(?:ting)?\s+(?:everyone'?s|all(?:\s+antigravity)?\s+users?'?)\s+(?:gemini\s+)?(?:quotas?|usage|limits?)\b")
            || Regex.IsMatch(value, @"\b(?:just\s+)?reset(?:ting)?\s+(?:quotas?\s+for\s+|everyone\s+on\s+|all\s+(?:antigravity\s+)?users\s+on\s+)?(?:everyone|all|antigravity)\b")
            || Regex.IsMatch(value, @"\b(?:gemini|antigravity|everyone'?s)\s+(?:quotas?|usage|limits?)\s+(?:has|have|is|are|was|were)\s+(?:been\s+)?reset\b")
            || Regex.IsMatch(value, @"\b(?:quotas?|limits?|the\s+reset|reset)\s+(?:reset\s+)?(?:is\s+|has\s+been\s+)?(?:live|online|done|complete|completed|active)\b"))
            return "announced";

        return null;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lifetime.Cancel();
        lifetime.Dispose();
        if (ownsHttp) http.Dispose();
    }
}
