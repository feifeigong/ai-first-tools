using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace AIFirst.Workspace;

internal sealed record ResetCalendarEvent(string Id, DateTime Date, DateTimeOffset PublishedAt, string State,
    string Badge, string Heading, string Detail, string TimeText, string Note, string Url, string Original = "",
    string Channel = "codex", string SourceLabel = "Tibo · X")
{
    internal bool Completed => State == "completed";
    internal bool IsGemini => string.Equals(Channel, "gemini", StringComparison.OrdinalIgnoreCase);
}

internal static class ResetCalendarModel
{
    internal static DateTime BeijingDate(DateTimeOffset time) => time.ToOffset(TimeSpan.FromHours(8)).Date;

    internal static IReadOnlyList<ResetCalendarEvent> Events(IEnumerable<ResetNewsItem> items, DateTimeOffset now)
    {
        // A completion supersedes its preceding previews. A later forecast in that thread
        // must not erase the earlier completion or inherit its completed status.
        return items.GroupBy(item => string.IsNullOrEmpty(item.GroupId) ? item.Id : item.GroupId)
            .SelectMany(group =>
            {
                var ordered = group.OrderByDescending(item => item.PublishedAt).ThenByDescending(item => item.Kind == "announced").ToArray();
                var latest = ordered[0];
                var completion = latest.Kind == "upcoming" ? ordered.FirstOrDefault(item => item.Kind == "announced") : null;
                return completion is null ? new[] { latest } : new[] { latest, completion };
            })
            .Select(item => Event(item, now)).OrderByDescending(item => item.Date).ThenByDescending(item => item.Completed)
            .ThenByDescending(item => item.PublishedAt).ToArray();
    }

    private static ResetCalendarEvent Event(ResetNewsItem item, DateTimeOffset now)
    {
        var view = ResetNewsPresentation.From(item, now);
        var channel = item.IsGemini ? "gemini" : "codex";
        var sourceLabel = string.IsNullOrWhiteSpace(item.SourceLabel) ? (item.IsGemini ? "Varun · Gemini" : "Tibo · X") : item.SourceLabel;

        if (item.Kind == "banked")
            return new(item.Id, BeijingDate(item.PublishedAt), item.PublishedAt, "banked", "发放重置卡", view.Summary,
                view.Description, "公告发布于 " + ResetNewsPresentation.BeijingStamp(item.PublishedAt), "", item.Url, item.Text, channel, sourceLabel);
        if (item.Kind == "banked_pending")
            return new(item.Id, BeijingDate(item.PublishedAt), item.PublishedAt, "banked-pending", "重置卡待发放", view.Summary,
                view.Description, "公告发布于 " + ResetNewsPresentation.BeijingStamp(item.PublishedAt), "", item.Url, item.Text, channel, sourceLabel);
        if (item.Kind == "uncertain")
            return new(item.Id, BeijingDate(item.PublishedAt), item.PublishedAt, "uncertain", ResetNewsService.IncompleteOriginal(item.Text) ? "原文待补全" : "待核实", view.Summary,
                view.Description, "原帖发布于 " + ResetNewsPresentation.BeijingStamp(item.PublishedAt), "", item.Url, item.Text, channel, sourceLabel);
        if (item.Kind == "announced")
            return item.IsGemini
                ? new(item.Id, BeijingDate(item.PublishedAt), item.PublishedAt, "completed", "重置确认", view.Summary,
                    "按 Varun Mohan 的公开公告记录。这是发帖时间，具体到账以你的 Antigravity 配额为准。", "公告发布于 " + ResetNewsPresentation.BeijingStamp(item.PublishedAt), "", item.Url, item.Text, channel, sourceLabel)
                : new(item.Id, BeijingDate(item.PublishedAt), item.PublishedAt, "completed", "重置确认", "Tibo 已确认重置完成",
                    "按 Tibo 的确认帖记录。这是发帖时间，具体到账以你的 Codex 用量为准。", "确认帖发布于 " + ResetNewsPresentation.BeijingStamp(item.PublishedAt), "", item.Url, item.Text, channel, sourceLabel);
        var hasDate = view.ExpectedAt is { } target && (view.AlternativeAt is null || BeijingDate(target) == BeijingDate(view.AlternativeAt.Value));
        var targetApp = item.IsGemini ? "Antigravity 配额" : "Codex";
        var authorName = item.IsGemini ? "Varun" : "Tibo";
        if (!hasDate)
            return new(item.Id, BeijingDate(item.PublishedAt), item.PublishedAt, "undated", "等待重置", $"{authorName} 已发布重置预告",
                "日期按预告的北京时间记录，具体生效时间仍待后续消息。", view.ExpectedAt is null ? "具体时间尚未公布" : view.TimeText, view.TimeNote, item.Url, item.Text, channel, sourceLabel);
        var passed = view.ExpectedAt <= now && (view.AlternativeAt is null || view.AlternativeAt <= now);
        var note = view.TimeNote.Replace($" 原计划时间已过，实际额度以 {targetApp} 显示为准。", "", StringComparison.Ordinal)
            .Replace(" 原计划时间已过，实际额度以 Codex 显示为准。", "", StringComparison.Ordinal);
        return new(item.Id, BeijingDate(view.ExpectedAt!.Value), item.PublishedAt, passed ? "past-preview" : "upcoming",
            passed ? "预计已生效" : "等待重置", passed ? "已到原定重置时间" : $"{authorName} 发布了重置预告",
            passed ? $"仅按原预告时间推算；程序还未取得对应的确认帖，实际额度以 {targetApp} 显示为准。" : "这是预计安排，收到确认消息后会继续更新。",
            (passed ? "原计划 · " : "预计 · ") + view.TimeText.Replace("北京时间 ", "", StringComparison.Ordinal), note, item.Url, item.Text, channel, sourceLabel);
    }

    internal static IReadOnlyList<DateTime> MonthDays(DateTime month)
    {
        var first = new DateTime(month.Year, month.Month, 1);
        var start = first.AddDays(-(((int)first.DayOfWeek + 6) % 7));
        return Enumerable.Range(0, 42).Select(offset => start.AddDays(offset)).ToArray();
    }

    internal static string DayLabel(DateTime date, DateTime today) => date.ToString("M 月 d 日", CultureInfo.InvariantCulture)
        + (date == today ? " · 今天" : " · 周" + "日一二三四五六"[(int)date.DayOfWeek]);
}
