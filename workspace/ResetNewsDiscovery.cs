using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AIFirst.Workspace;

internal sealed partial class ResetNewsService
{
    private const int DiscoveryRevision = 8;
    private sealed record Scan(List<ResetNewsItem> Items, bool Partial, List<Candidate> Queue,
        Dictionary<string, DateTimeOffset> Checked, int Offset, string? From, DateTimeOffset? NextPage,
        Dictionary<string, DateTimeOffset> RetryAfter, DateTimeOffset? HeadCheckedAt, bool SourcePartial, bool VerificationFailed);
    private sealed record HistoryPage(List<Candidate> Items, int? Next, bool Partial);
    private sealed record Resolved(string Kind, string Text, string Group);
    private static bool ValidCandidate(Candidate item) => item is not null && item.Text is { Length: <= 12000 }
        && Regex.IsMatch(item.Id ?? "", @"^[1-9][0-9]{14,19}$")
        && (item.Parent is null || Regex.IsMatch(item.Parent, @"^[1-9][0-9]{14,19}$"));
    // A completion sentence still needs an officially verified reset context.
    // Other sentences (e.g. "Enjoy tomorrow") do not erase that first sentence.
    private static bool CompletionOnly(string text) => Regex.IsMatch(Normalize(text).Replace('’', '\''),
        @"^(?:and\s+)?(?:(?:it\s+is|it's)\s+)?(?:done(?:\s+and\s+dusted)?|all\s+propagated)(?:[.!](?:\s|$)|\s*$)", RegexOptions.IgnoreCase)
        && !Regex.IsMatch(Normalize(text), @"\b(?:not|never|isn't|isn’t)\b.{0,30}\b(?:done|complete|propagated)\b", RegexOptions.IgnoreCase);

    private static HistoryPage ParseHistory(string json, DateTimeOffset now, int offset)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        var root = document.RootElement;
        if (String(root, "api_version") != "v1" || String(root, "handle") != "thsottiaux"
            || root.GetProperty("available").ValueKind != JsonValueKind.True || root.GetProperty("offset").GetInt32() != offset)
            throw new System.IO.InvalidDataException();
        var rows = root.GetProperty("items");
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 100) throw new System.IO.InvalidDataException();
        var result = new List<Candidate>();
        var partial = false;
        foreach (var row in rows.EnumerateArray())
        {
            try
            {
                var id = String(row, "id");
                var text = String(row, "text");
                var at = Time(String(row, "published_at"));
                if (!PostAddress(String(row, "url"), id) || text.Length > 12000 || Math.Abs((IdTime(id) - at).TotalMinutes) > 5
                    || at > now.AddMinutes(2)) throw new System.IO.InvalidDataException();
                if (now - at < TimeSpan.FromDays(30))
                    result.Add(new(id, text, at, null, true, CompletionOnly(text), DiscoveryOnly: true));
            }
            catch (Exception exception) when (VerificationFailure(exception))
            {
                // Quarantine this row. Do not accept its ID, body or timestamp,
                // and do not discard independently valid rows on the same page.
                partial = true;
            }
        }
        int? next = null;
        if (root.TryGetProperty("next_offset", out var value) && value.ValueKind != JsonValueKind.Null)
        {
            next = value.GetInt32();
            if (next <= offset || next > 2000) throw new System.IO.InvalidDataException();
        }
        var conflicts = result.GroupBy(item => item.Id).Where(group => group.Select(item => item.Text).Distinct().Count() != 1).Select(group => group.Key).ToHashSet();
        return new(result.Where(item => !conflicts.Contains(item.Id)).DistinctBy(item => item.Id).ToList(), next, partial || conflicts.Count > 0);
    }

    private async Task<Scan> ScanAsync(Feed feed, Saved saved, DateTimeOffset now, CancellationToken cancellation)
    {
        var current = saved.DiscoveryRevision == DiscoveryRevision;
        var checkedAt = saved.HistoryChecked.Where(pair => current && now - pair.Value < TimeSpan.FromDays(30))
            .OrderByDescending(pair => pair.Value).Take(500).ToDictionary(pair => pair.Key, pair => pair.Value);
        var retryAfter = new ConcurrentDictionary<string, DateTimeOffset>(saved.HistoryRetryAfter
            .Where(pair => current && now - pair.Value < TimeSpan.FromDays(30)).Take(500));
        var headChecked = current ? saved.HistoryHeadCheckedAt : null;
        var sourcePartial = current && saved.HistorySourcePartial;
        var partial = 0;
        var recentFailed = 0;
        var queue = saved.HistoryQueue.Where(item => current && now - item.At < TimeSpan.FromDays(30)).ToDictionary(item => item.Id);
        void Add(Candidate item)
        {
            if (!queue.TryGetValue(item.Id, out var old) || old.DiscoveryOnly && !item.DiscoveryOnly
                || old.DiscoveryOnly == item.DiscoveryOnly && (item.Text.Length > old.Text.Length || item.Parent is not null))
                queue[item.Id] = item with { Historical = true, Parent = item.Parent ?? old?.Parent, RelatedHint = item.RelatedHint || (old?.RelatedHint ?? false) };
        }
        if (includeHistory) foreach (var candidate in feed.History.Concat(feed.Candidates)) Add(candidate);
        var offset = current ? saved.HistoryOffset : 0;
        var from = current ? saved.HistoryFrom : null;
        var nextPage = current ? saved.HistoryNextPage : null;
        // History snapshots may be stale: they only discover old IDs. They never authorize alerts.
        async Task DiscoverHistory()
        {
            if (!includeHistory) return;
            if (offset == 0 || from is null) from = now.AddDays(-30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            async Task<HistoryPage> Page(int at)
            {
                var address = new Uri("https://www.codexreset-news.com/api/v1/tibo/history?limit=100&offset="
                    + at.ToString(CultureInfo.InvariantCulture) + "&from=" + from);
                using var historyTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                historyTimeout.CancelAfter(TimeSpan.FromSeconds(8));
                return ParseHistory(await ReadJsonAsync(address, historyTimeout.Token).ConfigureAwait(false), now, at);
            }
            try
            {
                HistoryPage? head = null;
                // Always check new posts even while older pages are being filled.
                if (headChecked is null || now - headChecked >= TimeSpan.FromMinutes(5))
                {
                    head = await Page(0).ConfigureAwait(false);
                    foreach (var candidate in head.Items) Add(candidate);
                    headChecked = now;
                    sourcePartial = head.Partial;
                }
                if (nextPage is not null && now < nextPage) return;
                var page = offset == 0 && head is not null ? head : await Page(offset).ConfigureAwait(false);
                foreach (var candidate in page.Items) Add(candidate);
                sourcePartial |= page.Partial;
                offset = page.Next ?? 0;
                nextPage = page.Next is null ? now.AddHours(6) : now.AddMinutes(5);
            }
            catch (Exception exception) when (VerificationFailure(exception)) { sourcePartial = true; nextPage = now.AddMinutes(5); }
        }

        var candidates = queue.Values.Concat(feed.Candidates).GroupBy(item => item.Id)
            .ToDictionary(group => group.Key, group => group.OrderBy(item => item.Historical).ThenByDescending(item => item.Text.Length).First());
        var verified = new ConcurrentDictionary<string, Lazy<Task<Verified>>>();
        Task<Verified> Verify(string id) => VerifyForHandle(id, "thsottiaux", verified, candidates, cancellation);

        // Returns (quotedSomeoneElse, TiboParentId). Quoting another account is an ordinary
        // thing for Tibo to do; the caller decides whether that leaves the post unreadable.
        async Task<(bool Foreign, string? Parent)> OfficialContext(string id, Verified post)
        {
            var address = new Uri("https://cdn.syndication.twimg.com/tweet-result?id=" + id + "&lang=en&token=0");
            using var document = JsonDocument.Parse(await ReadJsonAsync(address, cancellation).ConfigureAwait(false));
            var root = document.RootElement;
            if (String(root, "id_str") != id || String(root.GetProperty("user"), "screen_name") != "thsottiaux"
                || Normalize(String(root, "text")) != Normalize(post.Text)
                || Math.Abs((Time(String(root, "created_at")) - IdTime(id)).TotalMinutes) > 5) throw new System.IO.InvalidDataException();
            var isQuote = root.TryGetProperty("quoted_tweet", out var quote) && quote.ValueKind != JsonValueKind.Null;
            if (!isQuote && (!root.TryGetProperty("parent", out quote) || quote.ValueKind == JsonValueKind.Null)) return (false, null);
            if (String(quote.GetProperty("user"), "screen_name") != "thsottiaux")
            {
                // A quoted id that also sits in Tibo's own timeline cannot belong to someone
                // else: that is a forged identity, not a normal quote of another account.
                if (candidates.ContainsKey(String(quote, "id_str"))) throw new System.IO.InvalidDataException();
                return (true, null);
            }
            var parent = String(quote, "id_str");
            if (IdTime(parent) >= IdTime(id)) throw new System.IO.InvalidDataException();
            if (!isQuote && String(root, "in_reply_to_status_id_str") != parent) throw new System.IO.InvalidDataException();
            if (Math.Abs((Time(String(quote, "created_at")) - IdTime(parent)).TotalMinutes) > 5) throw new System.IO.InvalidDataException();
            // A parent the platform no longer renders in full (or at all) only costs the
            // association. It must not fail the post itself, and it must never make the
            // whole refresh look unverified — that would silence real announcements.
            Verified context;
            try { context = await Verify(parent).ConfigureAwait(false); }
            catch (Exception exception) when (VerificationFailure(exception)) { return (false, null); }
            if (!context.Complete) return (false, null);
            var quoted = Normalize(String(quote, "text"));
            var actual = Normalize(context.Text);
            if (quoted != actual && !quoted.StartsWith(actual.TrimEnd('…', '.', ' '), StringComparison.Ordinal)
                && !actual.StartsWith(quoted.TrimEnd('…', '.', ' '), StringComparison.Ordinal)) throw new System.IO.InvalidDataException();
            return (false, parent);
        }

        async Task<Resolved?> Resolve(Candidate candidate, int depth = 0)
        {
            if (depth >= 4) throw new System.IO.InvalidDataException();
            var original = await Verify(candidate.Id).ConfigureAwait(false);
            if (!original.Complete)
            {
                // A truncated official paragraph is never accepted as a completed announcement.
                return candidate.Historical && candidate.RelatedHint ? new("uncertain", original.Text, candidate.Id) : throw new System.IO.InvalidDataException();
            }
            var kind = Classify(original.Text);
            var text = original.Text;
            var group = candidate.Id;
            var parent = candidate.Parent;
            var foreignContext = false;
            if (parent is not null || CompletionOnly(text) || kind is null && (TimingReply(text) || candidate.RelatedHint))
            {
                var context = await OfficialContext(candidate.Id, original).ConfigureAwait(false);
                foreignContext = context.Foreign;
                if (parent is not null && context.Parent is not null && parent != context.Parent) throw new System.IO.InvalidDataException();
                parent = context.Parent;
            }
            if (parent is not null)
            {
                if (IdTime(parent) >= candidate.At) throw new System.IO.InvalidDataException();
                var context = await Resolve(candidates.TryGetValue(parent, out var known) ? known : new(parent, "", IdTime(parent), null, candidate.Historical), depth + 1).ConfigureAwait(false);
                if (context is null || context.Kind == "uncertain") return null;
                var declaresOwnNewReset = kind == "upcoming" && Regex.IsMatch(text, @"\b(?:reset\w*\s+again|another\s+reset|one\s+more\s+reset|global\s+reset)\b", RegexOptions.IgnoreCase);
                group = declaresOwnNewReset ? candidate.Id : context.Group;
                if (CompletionOnly(text)) kind = context.Kind is "banked" or "banked_pending" ? "banked" : "announced";
                else if (kind is null && context.Kind is "upcoming" or "banked" or "banked_pending" or "announced" && (TimingReply(text)
                    || Regex.IsMatch(text, @"\b(?:global\s+)?reset\s+by\s+EOD\b", RegexOptions.IgnoreCase)))
                    kind = context.Kind == "announced" ? "upcoming" : context.Kind;
                if (!declaresOwnNewReset) text = context.Text + "\n\n" + text;
            }
            // An unfamiliar language or phrase remains unresolved even if a feed labels it
            // reset-related. Preserve the verified context without inventing a completion.
            // A reply to another account is ordinary conversation, not a reset claim: keep it
            // out of the pending list instead of retrying it forever.
            if (kind is null && candidate.RelatedHint && !foreignContext && !IsPromoOrNoise(text))
                return new("uncertain", text, candidate.Id);
            return kind is null ? null : new(kind, text, group);
        }

        bool Needs(Candidate candidate) => candidate.RelatedHint || candidate.Text.Length == 0
            || candidate.DiscoveryOnly && Regex.IsMatch(candidate.Text, @"\b(?:reset\w*|quota|limits?|propagat\w*)\b", RegexOptions.IgnoreCase)
            || Classify(candidate.Text) is not null || CompletionOnly(candidate.Text) || TimingReply(candidate.Text)
            || (candidate.Parent is { } parent && TimingReply(candidate.Text) && (!candidates.TryGetValue(parent, out var context) || Classify(context.Text) is not null));
        var items = new ConcurrentBag<ResetNewsItem>();
        var completed = new ConcurrentBag<string>();
        using var concurrency = new SemaphoreSlim(3);
        async Task Process(Candidate candidate)
        {
            await concurrency.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                var resolved = await Resolve(candidate).ConfigureAwait(false);
                if (resolved is not null)
                    items.Add(new(candidate.Id, resolved.Kind switch { "banked" => "Tibo 发放了重置卡（不是重置）", "banked_pending" => "Tibo 说重置卡已启用，正在到账", "announced" => "Tibo 宣布已完成重置", "uncertain" => candidate.Historical ? "这条历史消息还待核实" : "这条新动态暂待核实", _ => "Tibo 发布了新的重置预告" },
                        resolved.Text, resolved.Kind, IdTime(candidate.Id), PostUrl(candidate.Id), GroupId: resolved.Group, Historical: candidate.Historical));
                completed.Add(candidate.Id);
                retryAfter.TryRemove(candidate.Id, out _);
            }
            catch (Exception exception) when (VerificationFailure(exception))
            {
                Interlocked.Exchange(ref partial, 1);
                if (!candidate.Historical) Interlocked.Exchange(ref recentFailed, 1);
                if (!cancellation.IsCancellationRequested) retryAfter[candidate.Id] = now.AddMinutes(5);
            }
            finally { concurrency.Release(); }
        }
        // Recent official checks are first. Older records use a persistent, bounded work queue.
        var live = feed.Candidates.Where(item => (!includeHistory || now - item.At <= TimeSpan.FromHours(24)) && Needs(item)).OrderByDescending(item => item.At).Take(12).ToArray();
        await Task.WhenAll(live.Select(Process)).ConfigureAwait(false);
        if (includeHistory && !cancellation.IsCancellationRequested)
        {
            await DiscoverHistory().ConfigureAwait(false);
            foreach (var candidate in queue.Values)
                if (!candidates.ContainsKey(candidate.Id)) candidates[candidate.Id] = candidate;
            var liveIds = live.Select(item => item.Id).ToHashSet();
            var history = queue.Values.Where(item => !liveIds.Contains(item.Id) && Needs(item)
                && (!retryAfter.TryGetValue(item.Id, out var retry) || now >= retry)
                && (!checkedAt.TryGetValue(item.Id, out var stamp) || now - stamp >= TimeSpan.FromHours(24)))
                .OrderBy(item => checkedAt.ContainsKey(item.Id) ? 2 : retryAfter.ContainsKey(item.Id) ? 1 : 0).ThenByDescending(item => item.At).Take(24).ToArray();
            try { await Task.WhenAll(history.Select(candidate => Process(feed.Candidates.FirstOrDefault(liveCandidate => liveCandidate.Id == candidate.Id
                && now - liveCandidate.At <= TimeSpan.FromHours(24)) ?? candidate with { Historical = now - candidate.At > TimeSpan.FromHours(24) }))).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!lifetime.IsCancellationRequested) { }
        }
        // A retry marker only means something while its post can still be re-read. The work
        // queue forgets posts after 30 days, and a marker left behind by one of them can never
        // clear itself: nothing ever processes that id again, so the page would keep saying
        // "部分内容正在重试" until the marker itself aged out.
        foreach (var id in retryAfter.Keys.Where(id => !candidates.ContainsKey(id)).ToArray())
            retryAfter.TryRemove(id, out _);
        foreach (var id in completed) checkedAt[id] = now;
        return new(items.ToList(), partial != 0 || sourcePartial || retryAfter.Count > 0, queue.Values.OrderByDescending(item => item.At).Take(300).ToList(),
            checkedAt.OrderByDescending(pair => pair.Value).Take(500).ToDictionary(pair => pair.Key, pair => pair.Value), offset, from, nextPage,
            retryAfter.OrderByDescending(pair => pair.Value).Take(500).ToDictionary(pair => pair.Key, pair => pair.Value), headChecked, sourcePartial, recentFailed != 0);
    }

    private Task<Verified> VerifyForHandle(string id, string handle, ConcurrentDictionary<string, Lazy<Task<Verified>>> cache,
        IReadOnlyDictionary<string, Candidate>? candidates, CancellationToken cancellation) => cache.GetOrAdd(handle + ":" + id, _ => new Lazy<Task<Verified>>(async () =>
    {
        var uri = new Uri("https://publish.x.com/oembed?url=" + Uri.EscapeDataString(PostUrl(id, handle)) + "&omit_script=true&hide_thread=true");
        var result = ParseEmbedCore(await ReadJsonAsync(uri, cancellation).ConfigureAwait(false), id, true, handle);
        if (candidates is not null && candidates.TryGetValue(id, out var candidate) && !candidate.DiscoveryOnly && candidate.Text.Length > 0)
        {
            var official = Normalize(result.Text);
            var discovery = Normalize(candidate.Text);
            if (result.Complete ? official != discovery : !discovery.StartsWith(official.TrimEnd('…').TrimEnd(), StringComparison.Ordinal))
                throw new System.IO.InvalidDataException();
        }
        if (enableExtendedSources && !result.Complete && result.Text.Length > 0)
        {
            var full = await TryFetchFxTwitterFullTextAsync(id, handle, result.Text, cancellation).ConfigureAwait(false);
            if (full is not null) result = full;
        }
        return result;
    }, LazyThreadSafetyMode.ExecutionAndPublication)).Value;

    private async Task<Verified?> TryFetchFxTwitterFullTextAsync(string id, string handle, string oembedText, CancellationToken cancellation)
    {
        try
        {
            var uri = new Uri($"https://api.fxtwitter.com/{handle}/status/{id}");
            var raw = await ReadJsonAsync(uri, cancellation).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 24 });
            var root = doc.RootElement;
            if (!root.TryGetProperty("code", out var codeEl) || codeEl.GetInt32() != 200) return null;
            if (!root.TryGetProperty("tweet", out var tw) || tw.ValueKind != JsonValueKind.Object) return null;
            if (!string.Equals(String(tw, "id"), id, StringComparison.Ordinal)) return null;
            var screenName = String(tw.GetProperty("author"), "screen_name");
            if (!string.Equals(screenName, handle, StringComparison.OrdinalIgnoreCase)) return null;
            var at = Time(String(tw, "created_at"));
            if (Math.Abs((IdTime(id) - at).TotalMinutes) > 5) return null;
            var fullText = Regex.Replace(String(tw, "text").Replace("\r\n", "\n"), @"[ \t]+", " ").Trim();
            if (fullText.Length == 0 || fullText.Length > 12000) return null;

            var officialPrefix = Normalize(oembedText).TrimEnd('…', '.', ' ').Trim();
            var checkLen = Math.Min(30, officialPrefix.Length);
            if (checkLen >= 10 && !Normalize(fullText).StartsWith(officialPrefix[..checkLen], StringComparison.Ordinal))
                return null;

            return new Verified(id, fullText, Complete: !IncompleteOriginal(fullText));
        }
        catch (Exception ex) when (VerificationFailure(ex))
        {
            return null;
        }
    }

    private static bool IsPromoOrNoise(string text)
    {
        var norm = Normalize(text).Trim();
        if (norm.Length == 0) return true;
        return Regex.IsMatch(norm, @"^(?:sign\s+up\s+for|get\s+started|check\s+out)\b", RegexOptions.IgnoreCase)
            && !Regex.IsMatch(norm, @"\b(?:reset\w*|quota|limits?|banked|done|propagat\w*|fait)\b", RegexOptions.IgnoreCase);
    }

    private async Task<(List<ResetNewsItem> Items, bool Ok, DateTimeOffset? SyndChecked)> ScanGeminiSafeAsync(
        Saved saved, DateTimeOffset now, CancellationToken cancellation)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var discoveredAnySource = false;
        var syndChecked = saved.GeminiSyndicationCheckedAt;

        // 1. Primary public JSON endpoint (geminireset.app/api/v1/latest)
        try
        {
            var latestRaw = await ReadJsonAsync(new Uri(GeminiLatestUrl), cancellation).ConfigureAwait(false);
            discoveredAnySource = true;
            using var doc = JsonDocument.Parse(latestRaw, new JsonDocumentOptions { MaxDepth = 16 });
            if (doc.RootElement.TryGetProperty("latest", out var latest) && latest.ValueKind == JsonValueKind.Object)
            {
                var id = latest.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
                var src = latest.TryGetProperty("source", out var srcEl) && srcEl.ValueKind == JsonValueKind.String ? srcEl.GetString() : null;
                if (id is not null && Regex.IsMatch(id, @"^[1-9][0-9]{14,19}$") && (src is null || PostAddress(src, id, "_mohansolo")))
                    ids.Add(id);
            }
        }
        catch (Exception ex) when (VerificationFailure(ex)) { }

        // 2. Public HTML trackers (geminireset.app/ & geminireset.org/)
        foreach (var pageUrl in new[] { GeminiAppUrl, GeminiOrgUrl })
        {
            try
            {
                var html = await ReadTextAsync(new Uri(pageUrl), "text/html,application/xhtml+xml", cancellation).ConfigureAwait(false);
                discoveredAnySource = true;
                foreach (Match m in Regex.Matches(html, @"x\.com/_mohansolo/status/([1-9][0-9]{14,19})", RegexOptions.IgnoreCase))
                    ids.Add(m.Groups[1].Value);
            }
            catch (Exception ex) when (VerificationFailure(ex)) { }
        }

        // 3. Low-frequency direct X syndication timeline (at most once per 10 min; tolerates 429 silently)
        if (syndChecked is null || now - syndChecked >= TimeSpan.FromMinutes(10))
        {
            syndChecked = now;
            try
            {
                var html = await ReadTextAsync(new Uri(GeminiSyndicationUrl), "text/html,application/xhtml+xml", cancellation).ConfigureAwait(false);
                discoveredAnySource = true;
                foreach (Match m in Regex.Matches(html, @"""id_str""\s*:\s*""([1-9][0-9]{14,19})"""))
                    ids.Add(m.Groups[1].Value);
            }
            catch (Exception ex) when (VerificationFailure(ex)) { }
        }

        // Include any existing recent Gemini items to avoid dropping verified items on source rotation
        foreach (var existing in saved.Items.Where(i => i.IsGemini && now - i.PublishedAt <= TimeSpan.FromDays(30)))
            ids.Add(existing.Id);

        if (!discoveredAnySource) return (new List<ResetNewsItem>(), false, syndChecked);

        var recentIds = ids
            .Where(id => { try { var at = IdTime(id); return at <= now.AddMinutes(2) && now - at <= TimeSpan.FromDays(30); } catch { return false; } })
            .OrderByDescending(IdTime)
            .Take(15)
            .ToArray();

        var verified = new ConcurrentDictionary<string, Lazy<Task<Verified>>>();
        var results = new ConcurrentBag<ResetNewsItem>();
        using var gate = new SemaphoreSlim(3);
        await Task.WhenAll(recentIds.Select(async id =>
        {
            await gate.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                var post = await VerifyForHandle(id, "_mohansolo", verified, null, cancellation).ConfigureAwait(false);
                if (!post.Complete) return;
                var kind = ClassifyGemini(post.Text);
                if (kind is null) return;
                var at = IdTime(id);
                var summary = kind == "upcoming" ? "Varun 发布了 Gemini 配额重置预告" : "Varun 已宣布重置 Gemini 配额";
                results.Add(new ResetNewsItem(
                    id, summary, post.Text, kind, at, PostUrl(id, "_mohansolo"),
                    SourceLabel: "Varun · Gemini", SourceUrl: "https://x.com/_mohansolo",
                    GroupId: id, Historical: now - at > TimeSpan.FromHours(24), Channel: "gemini"));
            }
            catch (Exception ex) when (VerificationFailure(ex)) { }
            finally { gate.Release(); }
        })).ConfigureAwait(false);

        return (results.ToList(), true, syndChecked);
    }
}
