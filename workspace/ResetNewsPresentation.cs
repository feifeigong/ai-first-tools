using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace AIFirst.Workspace;

internal sealed record ResetNewsPresentation(string Summary, string Description, string TimeText, string TimeNote,
    DateTimeOffset? ExpectedAt = null, DateTimeOffset? AlternativeAt = null)
{
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
    private static readonly Regex Clock = new(@"\b(?:(?<h>\d{1,2})(?::(?<m>\d{2}))?\s*(?<ap>a\.?m\.?|p\.?m\.?)?|(?<named>midnight|noon))\s*(?<zone>PST|PDT|PT|Pacific\s+Time|EST|EDT|ET|Eastern\s+Time|UTC|GMT)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string BeijingStamp(DateTimeOffset value) => value.ToOffset(Beijing).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
    private static string Display(DateTimeOffset value) => value.ToOffset(Beijing).ToString("M 月 d 日 HH:mm", CultureInfo.InvariantCulture);

    internal static ResetNewsPresentation From(ResetNewsItem item, DateTimeOffset? now = null)
    {
        if (item.IsGemini) return FromGemini(item, now);
        if (item.Kind == "announced") return new("Tibo 已确认重置完成", "依据 Tibo 的确认帖；具体到账以你的 Codex 用量为准。", "", "");
        if (item.Kind == "banked")
        {
            var part = Regex.Match(item.Text, @"\bbanked\s+(?<part>\d{1,2})\s*/\s*(?<total>\d{1,2})\b", RegexOptions.IgnoreCase);
            var series = part.Success ? "原帖标记为「重置卡 " + part.Groups["part"].Value + "/" + part.Groups["total"].Value + "」。" : "";
            return new("Tibo 发放了重置卡（不是重置）", series + "重置卡可以留着以后自己用，不等于当前额度已经恢复。到账张数以你的 Codex 显示为准。", "", "");
        }
        if (item.Kind == "banked_pending")
            return new("重置卡已启用，正在到账（不是重置）", "原帖说重置卡已经打开、会在稍后发到每个账号，现在还没到账。它是能留到以后用的一张卡，不是今天多一次额度重置；到账后 Codex 里会显示可用张数。", "", "");
        if (item.Kind == "uncertain") return ResetNewsService.IncompleteOriginal(item.Text)
            ? new("原帖内容尚未取完整", "平台返回的原文不完整，程序正在补查。先保留这条记录，不把截断内容当作完成公告，也不需要你手动确认。", "", "")
            : item.Historical
                ? new("这条历史消息还待核实", "原帖与上下文暂不足以确定它对应哪次重置，程序会继续补查。暂不计为已完成，也不会据此提醒。", "", "")
                : new("这条新动态暂待核实", "原帖措辞暂未匹配到明确的重置预告或完成表述，程序会继续留意后续确认帖；暂不会据此弹窗提醒。", "", "");
        var text = item.Text;
        var hasPriorDone = Regex.IsMatch(text, @"\b(?:all\s+done|propagated)\b", RegexOptions.IgnoreCase)
            && Regex.IsMatch(text, @"\b(?:reset\w*\s+again|another\s+reset|one\s+more\s+reset)\b", RegexOptions.IgnoreCase);
        var hasEod = Regex.IsMatch(text, @"\b(?:by\s+(?:by\s+)?eod|end\s+of\s+day)\b", RegexOptions.IgnoreCase);
        var desc = hasPriorDone ? "原帖同时确认上一次重置已完成，并预告下一次额度重置。" : "Tibo 预告将进行一次额度重置。";
        var defaultTimeNote = hasEod ? "原帖预告当天结束前（EOD）完成，未指定具体时刻，会继续留意后续消息。" : "原帖尚未给出可明确换算的时间，会继续留意后续消息。";
        var result = new ResetNewsPresentation("Codex 额度重置预告", desc, "具体时间待公布", defaultTimeNote);
        // Only interpret bounded, explicit time statements. The source text remains in the local cache.
        if (text.Length > 30000) return result;
        var matches = Clock.Matches(text).Cast<Match>().ToArray();
        if (matches.Length == 0)
        {
            var durations = Regex.Matches(text, @"\b(?<bound>in|within(?:\s+the\s+next)?)\s+(?<count>\d{1,3})\s*(?<unit>hours?|hrs?|minutes?|mins?)\b", RegexOptions.IgnoreCase);
            if (durations.Count != 1 || !int.TryParse(durations[0].Groups["count"].Value, out var count) || count == 0 || count > 168) return result;
            var duration = durations[0];
            var targetDuration = duration.Groups["unit"].Value.StartsWith("h", StringComparison.OrdinalIgnoreCase)
                ? item.PublishedAt.AddHours(count) : item.PublishedAt.AddMinutes(count);
            var durationNote = "根据原帖发布时间换算，为预计时间。";
            if (targetDuration < (now ?? DateTimeOffset.UtcNow)) durationNote += " 原计划时间已过，实际额度以 Codex 显示为准。";
            var within = duration.Groups["bound"].Value.StartsWith("within", StringComparison.OrdinalIgnoreCase);
            return result with { TimeText = (within ? "北京时间 " : "北京时间约 ") + Display(targetDuration) + (within ? " 前" : ""), TimeNote = durationNote, ExpectedAt = targetDuration };
        }
        if (matches.Length != 1) return result;
        var match = matches[0];
        if (Regex.IsMatch(text[(match.Index + match.Length)..], @"^\s*[+-]\s*\d")) return result;
        var start = text.LastIndexOfAny(new[] { '\n', '!', '?' }, Math.Max(0, match.Index - 1));
        var sentenceBreak = text.LastIndexOf(". ", match.Index, StringComparison.Ordinal);
        start = Math.Max(start, sentenceBreak < 0 ? -1 : sentenceBreak + 1);
        var end = text.IndexOfAny(new[] { '\n', '!', '?' }, match.Index + match.Length);
        var sentence = text[(start + 1)..(end < 0 ? text.Length : end)];
        var rangeText = Regex.Replace(sentence, @"\b\d{4}-\d{2}-\d{2}\b", "");
        if (Regex.IsMatch(rangeText, @"\b(?:between|until|not\s+before|webinar|meeting|sale|promo|livestream)\b|\bfrom\b.{0,50}\bto\b|\b\d{1,2}(?::\d{2})?\s*(?:am|pm)?\s*[-–]\s*\d", RegexOptions.IgnoreCase)) return result;
        var named = match.Groups["named"].Value.ToLowerInvariant();
        var hour = named.Length > 0 ? named == "midnight" ? 0 : 12 : int.Parse(match.Groups["h"].Value, CultureInfo.InvariantCulture);
        var minute = match.Groups["m"].Success ? int.Parse(match.Groups["m"].Value, CultureInfo.InvariantCulture) : 0;
        var ampm = match.Groups["ap"].Value.Replace(".", "").ToLowerInvariant();
        if (minute > 59 || (ampm.Length > 0 ? hour is < 1 or > 12 : hour > 23)) return result;
        if (ampm.Length > 0) hour = hour % 12 + (ampm == "pm" ? 12 : 0);
        var zone = match.Groups["zone"].Value.ToUpperInvariant();
        var pacific = zone is "PST" or "PDT" or "PT" or "PACIFIC TIME";
        var eastern = zone is "EST" or "EDT" or "ET" or "EASTERN TIME";
        TimeZoneInfo? regional = null;
        try
        {
            if (pacific || eastern) regional = TimeZoneInfo.FindSystemTimeZoneById(pacific ? "Pacific Standard Time" : "Eastern Standard Time");
        }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException) { return result; }
        TimeSpan? explicitOffset = zone switch
        {
            "PST" => TimeSpan.FromHours(-8), "PDT" => TimeSpan.FromHours(-7),
            "EST" => TimeSpan.FromHours(-5), "EDT" => TimeSpan.FromHours(-4),
            "UTC" or "GMT" => TimeSpan.Zero, _ => null
        };
        var postedLocal = explicitOffset is { } fixedOffset ? item.PublishedAt.ToOffset(fixedOffset)
            : TimeZoneInfo.ConvertTime(item.PublishedAt, regional!);
        var prefix = text[..match.Index];
        prefix = prefix[Math.Max(0, prefix.Length - 45)..];
        var before = Regex.IsMatch(prefix, @"\b(?:before|by|no\s+later\s+than)\s*$", RegexOptions.IgnoreCase);
        var after = Regex.IsMatch(prefix, @"\bafter\s*$", RegexOptions.IgnoreCase);
        var approximate = Regex.IsMatch(prefix, @"\b(?:around|about|approximately)\s*$", RegexOptions.IgnoreCase);
        DateTime date;
        if (!TryDate(sentence, postedLocal.Date, out date))
        {
            var resolved = false;
            if (TryConsistentTextDate(text, postedLocal.Date, out var wholeTextDate))
            {
                var candidateLocal = DateTime.SpecifyKind(wholeTextDate.AddHours(hour).AddMinutes(minute), DateTimeKind.Unspecified);
                if (explicitOffset is null && (regional!.IsInvalidTime(candidateLocal) || regional.IsAmbiguousTime(candidateLocal)))
                {
                    date = wholeTextDate;
                    resolved = true;
                }
                else
                {
                    var candidateTarget = new DateTimeOffset(candidateLocal, explicitOffset ?? regional!.GetUtcOffset(candidateLocal));
                    if (candidateTarget >= item.PublishedAt)
                    {
                        date = wholeTextDate;
                        resolved = true;
                    }
                }
            }
            if (!resolved)
            {
                // "By midnight" means the end of the posting local day, not
                // 00:00 at its beginning. Same-day explicit deadlines (e.g. "by 8pm PST")
                // resolve to the posting day if the clock is still ahead of publication.
                if (named == "midnight" && Regex.IsMatch(sentence, @"\b(?:by|before)\s+midnight\b", RegexOptions.IgnoreCase))
                {
                    date = postedLocal.Date.AddDays(1);
                }
                else if (before && named != "midnight" && postedLocal.Date.AddHours(hour).AddMinutes(minute) > postedLocal.DateTime)
                {
                    date = postedLocal.Date;
                }
                else return result;
            }
        }
        var local = DateTime.SpecifyKind(date.AddHours(hour).AddMinutes(minute), DateTimeKind.Unspecified);
        if (explicitOffset is null && (regional!.IsInvalidTime(local) || regional.IsAmbiguousTime(local)))
            return result with { TimeNote = "原帖时刻恰逢夏令时切换，暂时无法确定唯一的北京时间。" };
        var offset = explicitOffset ?? regional!.GetUtcOffset(local);
        var target = new DateTimeOffset(local, offset);
        var suffix = before ? " 前" : after ? " 后" : "";
        var label = "北京时间 " + (approximate ? "约 " : "") + Display(target) + suffix;
        var note = "按原帖时间换算；这是预计安排，并不代表你的额度已经到账。";
        DateTimeOffset? alternativeAt = null;
        if (regional is not null && explicitOffset is not null && !regional.IsInvalidTime(local) && !regional.IsAmbiguousTime(local)
            && regional.GetUtcOffset(local) != offset)
        {
            var alternative = new DateTimeOffset(local, regional.GetUtcOffset(local));
            alternativeAt = alternative;
            note = $"按原帖 {zone} 换算；若他泛指当时的美{(pacific ? "西" : "东")}时间，则是北京时间 {Display(alternative)}{suffix}。";
        }
        if (target < (now ?? DateTimeOffset.UtcNow)) note += " 原计划时间已过，实际额度以 Codex 显示为准。";
        return result with { TimeText = label, TimeNote = note, ExpectedAt = target, AlternativeAt = alternativeAt };
    }

    private static bool TryDate(string text, DateTime postedDate, out DateTime date)
    {
        date = default;
        var iso = Regex.Match(text, @"\b\d{4}-\d{2}-\d{2}\b");
        if (iso.Success) return DateTime.TryParseExact(iso.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
        var absolute = Regex.Match(text, @"\b(?<month>Jan(?:uary)?|Feb(?:ruary)?|Mar(?:ch)?|Apr(?:il)?|May|Jun(?:e)?|Jul(?:y)?|Aug(?:ust)?|Sep(?:tember)?|Oct(?:ober)?|Nov(?:ember)?|Dec(?:ember)?)\s+(?<day>\d{1,2})(?:st|nd|rd|th)?(?:,?\s+(?<year>20\d{2}))?\b", RegexOptions.IgnoreCase);
        if (absolute.Success)
        {
            var month = DateTime.ParseExact(absolute.Groups["month"].Value[..3], "MMM", CultureInfo.InvariantCulture).Month;
            var year = absolute.Groups["year"].Success ? int.Parse(absolute.Groups["year"].Value, CultureInfo.InvariantCulture) : postedDate.Year;
            var day = int.Parse(absolute.Groups["day"].Value, CultureInfo.InvariantCulture);
            if (day < 1 || day > DateTime.DaysInMonth(year, month)) return false;
            date = new DateTime(year, month, day);
            return true;
        }
        var days = Regex.Matches(text, @"\b(?:today|tomorrow|tonight)\b", RegexOptions.IgnoreCase).Cast<Match>().Select(match => match.Value.ToLowerInvariant()).Distinct().ToArray();
        if (days.Length != 1) return false;
        date = postedDate.AddDays(days[0] == "tomorrow" ? 1 : 0);
        return true;
    }

    private static bool TryConsistentTextDate(string text, DateTime postedDate, out DateTime date)
    {
        date = default;
        var found = new HashSet<DateTime>();
        foreach (Match iso in Regex.Matches(text, @"\b\d{4}-\d{2}-\d{2}\b"))
        {
            if (DateTime.TryParseExact(iso.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                found.Add(parsed);
        }
        foreach (Match abs in Regex.Matches(text, @"\b(?<month>Jan(?:uary)?|Feb(?:ruary)?|Mar(?:ch)?|Apr(?:il)?|May|Jun(?:e)?|Jul(?:y)?|Aug(?:ust)?|Sep(?:tember)?|Oct(?:ober)?|Nov(?:ember)?|Dec(?:ember)?)\s+(?<day>\d{1,2})(?:st|nd|rd|th)?(?:,?\s+(?<year>20\d{2}))?\b", RegexOptions.IgnoreCase))
        {
            var month = DateTime.ParseExact(abs.Groups["month"].Value[..3], "MMM", CultureInfo.InvariantCulture).Month;
            var year = abs.Groups["year"].Success ? int.Parse(abs.Groups["year"].Value, CultureInfo.InvariantCulture) : postedDate.Year;
            var day = int.Parse(abs.Groups["day"].Value, CultureInfo.InvariantCulture);
            if (day >= 1 && day <= DateTime.DaysInMonth(year, month))
                found.Add(new DateTime(year, month, day));
        }
        foreach (Match rel in Regex.Matches(text, @"\b(?:today|tomorrow|tonight)\b", RegexOptions.IgnoreCase))
        {
            found.Add(postedDate.AddDays(rel.Value.Equals("tomorrow", StringComparison.OrdinalIgnoreCase) ? 1 : 0));
        }
        if (found.Count != 1) return false;
        date = found.First();
        return true;
    }

    private static ResetNewsPresentation FromGemini(ResetNewsItem item, DateTimeOffset? now)
    {
        var text = item.Text ?? "";
        var lower = text.ToLowerInvariant();
        var tag = lower.Contains("thanksgiving") ? "（感恩节全员重置）"
            : lower.Contains("all models") ? "（全模型配额重置）"
            : lower.Contains("upgrading models") ? "（模型升级全员重置）"
            : lower.Contains("caching") ? "（缓存优化全员重置）"
            : "";

        if (item.Kind == "announced")
        {
            return new(
                "Varun 已宣布重置 Gemini 配额" + tag,
                "依据 Varun Mohan (@_mohansolo) 的公开公告；这是公告发布时间，具体到账以你的 Antigravity 配额显示为准。",
                "", "");
        }
        var codexView = From(item with { Channel = "codex", SourceUrl = "https://x.com/thsottiaux" }, now);
        var timeNote = codexView.TimeNote.Replace("Codex 显示为准", "Antigravity 显示为准", StringComparison.Ordinal);
        return new(
            "Gemini / Antigravity 配额重置预告" + tag,
            "Varun Mohan 预告将重置 Antigravity 的 Gemini 配额。",
            codexView.TimeText,
            timeNote,
            codexView.ExpectedAt,
            codexView.AlternativeAt);
    }
}
