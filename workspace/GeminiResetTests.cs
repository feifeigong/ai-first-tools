using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AIFirst.Workspace;

internal static class GeminiResetTests
{
    private sealed class DualHandler : HttpMessageHandler
    {
        internal readonly List<Uri> Requests = new();
        internal Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? Override;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Get || request.RequestUri is not { Scheme: "https" } uri)
                throw new InvalidOperationException("Unexpected HTTP request");
            Requests.Add(uri);
            if (Override is not null) return Override(request, cancellationToken);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static string MakeId(DateTimeOffset at, ulong seq = 1) =>
        (((ulong)(at.ToUnixTimeMilliseconds() - 1288834974657) << 22) + seq).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string EmbedJson(string handle, string id, string text) => JsonSerializer.Serialize(new
    {
        type = "rich",
        author_name = handle,
        author_url = "https://x.com/" + handle,
        url = $"https://x.com/{handle}/status/{id}",
        html = "<blockquote class=\"twitter-tweet\"><p lang=\"en\">" + WebUtility.HtmlEncode(text).Replace("\n", "<br>")
            + $"</p>&mdash; {handle} <a href=\"https://twitter.com/{handle}/status/{id}\">Nov 26, 2026</a></blockquote>"
    });

    internal static void Run(Action<string, Action> check, Action<bool> require)
    {
        check("Tibo upgraded classifier covers Banked reset is online, Business banked reset, and long-tweet apology rollout", () =>
        {
            require(ResetNewsService.Classify("Banked reset is online") == "banked");
            require(ResetNewsService.Classify("To all the ChatGPT Business teams out there. We have two small things for you, a banked reset and fast mode at no extra charge through Dec 31. Have fun!") == "banked");
            require(ResetNewsService.Classify("We made a billing mistake at launch of GPT-6.2. As a small token to apologize for the mistake, we’ll be adding one banked reset for everyone on Go, Plus, Pro, and Business.") == "banked_pending");
            require(ResetNewsService.Classify("I demand a banked reset") is null);
            require(ResetNewsService.Classify("Perhaps also a good time for a banked reset.") is null);
            require(ResetNewsService.Classify("Banked reset is not activated yet.") is null);
        });

        check("Varun Mohan Gemini classifier accepts all real Antigravity reset posts and rejects thank-you/unrelated posts", () =>
        {
            foreach (var pos in new[]
            {
                "Resetting Gemini quota for all Antigravity users for Thanksgiving!\n\nWe’re very thankful for all of our users ❤️",
                "Resetting Gemini quotas for everyone on Antigravity because we’re upgrading models across tiers!",
                "Reset everyone’s Gemini quota on Antigravity.\n\nThe caching improvements have increased the amount you can get done in quota by 22%.",
                "One more thing…\n\nIn honor of Antigravity turning 1, we’re resetting quota for everyone across all models!",
                "To mark a week of relentless shipping, we’re resetting everyone’s Gemini quota on Antigravity!"
            })
            {
                require(ResetNewsService.ClassifyGemini(pos) == "announced");
            }

            require(ResetNewsService.ClassifyGemini("Resetting Gemini quota tomorrow before 10am PT.") == "upcoming");

            foreach (var neg in new[]
            {
                "Seeing so many new users in Japan using Antigravity over the past week is amazing! Thank you!",
                "Are you resetting Gemini quota today?",
                "We are not resetting Gemini quota today.",
                "Password reset is required for enterprise SSO.",
                "Shipped a great new UI update for Antigravity!"
            })
            {
                require(ResetNewsService.ClassifyGemini(neg) is null);
            }
        });

        check("Extended mode completes truncated Tibo long tweets via fxtwitter cross-check and filters promo noise", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "ai-first-tibo-ext-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var now = new DateTimeOffset(2026, 11, 26, 8, 0, 0, TimeSpan.Zero);
                var longAt = now.AddHours(-2);
                var promoAt = now.AddHours(-1);
                var longId = MakeId(longAt, 1);
                var promoId = MakeId(promoAt, 2);
                var fullText = "We made a billing mistake at launch of GPT-6.2 that incorrectly discounted Astra and Sol usage.\n\nAs a small token to apologize for the mistake, we’ll be adding one banked reset for everyone on Go, Plus, Pro, and Business.";
                var truncated = "We made a billing mistake at launch of GPT-6.2 that incorrectly discounted Astra…";

                using var handler = new DualHandler
                {
                    Override = (req, _) =>
                    {
                        var uri = req.RequestUri!;
                        if (uri.Host == "codex-reset.com")
                        {
                            var feed = JsonSerializer.Serialize(new
                            {
                                version = 1,
                                fetched_at = now.ToString("O"),
                                source = "x-api",
                                source_scope = "timeline",
                                stale = false,
                                profile = new { handle = "thsottiaux" },
                                tweets = new object[]
                                {
                                    new { id = longId, text = fullText, at = longAt.ToString("O"), url = $"https://x.com/thsottiaux/status/{longId}", is_reply = false, tibo_lane = "reset_related" },
                                    new { id = promoId, text = "Sign up for ChatGPT Business: https://t.co/abc", at = promoAt.ToString("O"), url = $"https://x.com/thsottiaux/status/{promoId}", is_reply = false, tibo_lane = "reset_related" },
                                }
                            });
                            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(feed, Encoding.UTF8, "application/json") });
                        }
                        if (uri.Host == "publish.x.com")
                        {
                            var q = Uri.UnescapeDataString(uri.Query);
                            var body = q.Contains(longId) ? EmbedJson("thsottiaux", longId, truncated) : EmbedJson("thsottiaux", promoId, "Sign up for ChatGPT Business:");
                            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
                        }
                        if (uri.Host == "api.fxtwitter.com")
                        {
                            var fx = JsonSerializer.Serialize(new
                            {
                                code = 200,
                                tweet = new { id = longId, text = fullText, created_at = longAt.ToUniversalTime().ToString("ddd MMM dd HH:mm:ss '+0000' yyyy", CultureInfo.InvariantCulture), author = new { screen_name = "thsottiaux" } }
                            });
                            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(fx, Encoding.UTF8, "application/json") });
                        }
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                    }
                };
                using var client = new HttpClient(handler);
                using var service = new ResetNewsService(root, client, () => now, includeHistory: false, includeBootstrap: false, enableExtendedSources: true);
                service.RefreshAsync().GetAwaiter().GetResult();

                require(service.Snapshot.Fresh && service.Snapshot.CodexFresh);
                require(service.Snapshot.Items.Count == 1);
                require(service.Snapshot.Items[0].Id == longId && service.Snapshot.Items[0].Kind == "banked_pending");
                require(service.TryTakeAlert(out var alert) && alert?.Id == longId);
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        });

        check("Dual monitor discovers Varun Mohan resets, rejects fake author, preserves Gemini when Codex feed fails, and alerts independently", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "ai-first-gemini-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var now = new DateTimeOffset(2026, 11, 26, 8, 0, 0, TimeSpan.Zero);
                var g1At = now.AddMinutes(-30);
                var g2At = now.AddDays(-3);
                var fakeAt = now.AddMinutes(-10);
                var g1Id = MakeId(g1At, 11);
                var g2Id = MakeId(g2At, 12);
                var fakeId = MakeId(fakeAt, 13);

                using var handler = new DualHandler
                {
                    Override = (req, _) =>
                    {
                        var uri = req.RequestUri!;
                        // Simulate Codex feed temporarily returning 503 while Gemini sources succeed
                        if (uri.Host == "codex-reset.com")
                            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                        if (uri.Host == "geminireset.app" && uri.AbsolutePath == "/api/v1/latest")
                        {
                            var latest = JsonSerializer.Serialize(new { version = 1, latest = new { id = g1Id, source = $"https://x.com/_mohansolo/status/{g1Id}" } });
                            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(latest, Encoding.UTF8, "application/json") });
                        }
                        if (uri.Host == "geminireset.app" && uri.AbsolutePath == "/")
                        {
                            var html = $"<a href=\"https://x.com/_mohansolo/status/{g2Id}\">reset</a><a href=\"https://x.com/_mohansolo/status/{fakeId}\">fake</a>";
                            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") });
                        }
                        if (uri.Host == "publish.x.com")
                        {
                            var q = Uri.UnescapeDataString(uri.Query);
                            if (q.Contains(g1Id))
                                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(EmbedJson("_mohansolo", g1Id, "Resetting Gemini quota for all Antigravity users for Thanksgiving!"), Encoding.UTF8, "application/json") });
                            if (q.Contains(g2Id))
                                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(EmbedJson("_mohansolo", g2Id, "Resetting Gemini quotas for everyone on Antigravity because we’re upgrading models across tiers!"), Encoding.UTF8, "application/json") });
                            if (q.Contains(fakeId))
                                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(EmbedJson("impostor_account", fakeId, "Resetting Gemini quota for everyone!"), Encoding.UTF8, "application/json") });
                        }
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                    }
                };
                using var client = new HttpClient(handler);
                using var service = new ResetNewsService(root, client, () => now, includeHistory: false, includeBootstrap: false, enableExtendedSources: true);
                service.RefreshAsync().GetAwaiter().GetResult();

                require(service.Snapshot.Fresh && service.Snapshot.GeminiFresh && !service.Snapshot.CodexFresh);
                require(service.Snapshot.Items.Count == 2 && service.Snapshot.Items.All(i => i.IsGemini));
                require(service.Snapshot.Items.All(i => i.Id != fakeId));
                require(service.TryTakeAlert(out var alert) && alert?.Id == g1Id && alert.IsGemini);
                require(!service.TryTakeAlert(out _));

                var cal = ResetCalendarModel.Events(service.Snapshot.Items, now);
                require(cal.Count == 2 && cal.All(e => e.IsGemini && e.Completed && e.Heading.Contains("Varun")));
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        });

        check("Tibo casual English classifier covers Dec 1-3 real tweets, informal reset slang, and rejects non-reset chatter", () =>
        {
            var dec1Text = "Global reset tomorrow around 4pm PST. We're so back";
            var dec2Text = "Took a while longer to propagate, but all done. Tomorrow, we reset again. Will just say that it will by by EOD and not a specific time to give a little more flexibility.";
            var dec3Text = "My dot just confirmed that the reset is done";

            require(ResetNewsService.Classify(dec1Text) == "upcoming");
            require(ResetNewsService.Classify(dec2Text) == "upcoming");
            require(ResetNewsService.Classify(dec3Text) == "announced");

            var dec1View = ResetNewsPresentation.From(new ResetNewsItem("2127647342405054646", "", dec1Text, "upcoming",
                DateTimeOffset.Parse("2026-12-01T06:13:50Z"), "https://x.com/thsottiaux/status/2127647342405054646"));
            require(dec1View.TimeText == "北京时间 约 12 月 2 日 08:00");

            var dec2View = ResetNewsPresentation.From(new ResetNewsItem("2127987172976529572", "", dec2Text, "upcoming",
                DateTimeOffset.Parse("2026-12-02T04:44:12Z"), "https://x.com/thsottiaux/status/2127987172976529572"));
            require(dec2View.Description.Contains("已完成") && dec2View.Description.Contains("下一次") && dec2View.TimeNote.Contains("EOD"));

            foreach (var posUpcoming in new[]
            {
                "Another reset tomorrow!",
                "Reset incoming",
                "We're dropping a global reset tonight",
                "Global reset landing by EOD",
                "Tonight we're resetting again",
                "One more reset coming soon!"
            })
            {
                if (ResetNewsService.Classify(posUpcoming) != "upcoming")
                    throw new InvalidOperationException("Expected upcoming: " + posUpcoming);
            }

            foreach (var posAnnounced in new[]
            {
                "The reset is live",
                "Reset went through",
                "Reset just landed!",
                "Everyone's reset!",
                "We just reset everyone"
            })
            {
                if (ResetNewsService.Classify(posAnnounced) != "announced")
                    throw new InvalidOperationException("Expected announced: " + posAnnounced);
            }

            foreach (var neg in new[]
            {
                "Reset him please.",
                "What would you like with your side of reset?",
                "Reset is not done yet.",
                "Are we doing a global reset tonight?",
                "Password reset link failed",
                "My dot just confirmed the build is done",
                "If Codex limits reset tomorrow, I will try again."
            })
            {
                if (ResetNewsService.Classify(neg) is not null)
                    throw new InvalidOperationException("Expected null: " + neg);
            }
        });

        check("Dec 12 Reset-lands-by-8pm-PST tweet classifies as upcoming, parses Beijing deadline, drives ActiveForecasts, and preserves guards", () =>
        {
            var dec12Text = "Fun fact, 3X usage for GPT-6.3 Astra means that the resets hit 3X harder 👀 Another fun fact, today is OpenAI's 11th birthday. It's December 11. Tweet went out at 11:11. Two reasons to celebrate. Reset lands by 8pm PST. Enjoy.";
            var dec12At = DateTimeOffset.Parse("2026-12-11T21:00:18Z");
            var checkNow = DateTimeOffset.Parse("2026-12-11T22:08:00Z");

            require(ResetNewsService.Classify(dec12Text) == "upcoming");
            var dec12Item = new ResetNewsItem("2131494304573215049", "Tibo 发布了新的重置预告", dec12Text, "upcoming",
                dec12At, "https://x.com/thsottiaux/status/2131494304573215049");

            var view = ResetNewsPresentation.From(dec12Item, checkNow);
            require(view.TimeText == "北京时间 12 月 12 日 12:00 前");
            require(view.ExpectedAt == DateTimeOffset.Parse("2026-12-12T04:00:00Z"));
            require(view.AlternativeAt is null);

            var calEvent = ResetCalendarModel.Events(new[] { dec12Item }, checkNow).Single();
            require(calEvent.Date == new DateTime(2026, 12, 12));
            require(calEvent.State == "upcoming" && calEvent.Badge == "等待重置");
            require(calEvent.Heading == "Tibo 发布了重置预告");
            require(calEvent.TimeText == "预计 · 12 月 12 日 12:00 前");

            var active = ResetCalendarModel.ActiveForecasts(new[] { dec12Item }, checkNow);
            require(active.Count == 1);
            require(active[0].Headline == "等待额度重置生效");
            require(active[0].HeroTime == "预计 今天 12:00 前");
            require(active[0].CountdownText.Contains("5 小时 52 分", StringComparison.Ordinal));
            require(active[0].PillText == "Codex 重置预告 · 今天 12:00 前");

            // A later independent completion in the same channel clears ActiveForecasts.
            var laterDone = new ResetNewsItem("2131600000000000000", "Tibo 宣布已完成重置", "Codex quota has reset. Enjoy.", "announced",
                DateTimeOffset.Parse("2026-12-12T04:10:00Z"), "https://x.com/thsottiaux/status/2131600000000000000");
            require(ResetCalendarModel.ActiveForecasts(new[] { dec12Item, laterDone }, DateTimeOffset.Parse("2026-12-12T04:15:00Z")).Count == 0);

            // Standalone same-day deadline and additional casual upcoming variants
            var standalone = dec12Item with { Text = "Reset lands by 8pm PST. Enjoy." };
            require(ResetNewsService.Classify(standalone.Text) == "upcoming");
            require(ResetNewsPresentation.From(standalone, checkNow).TimeText == "北京时间 12 月 12 日 12:00 前");

            foreach (var pos in new[] { "Resets land by 8pm PST.", "Reset arrives before 10am PT.", "We're resetting by 8pm PST.", "Reset by midnight PST." })
                require(ResetNewsService.Classify(pos) == "upcoming");

            // Negative guards: negation, stale historical date in prior sentence, conflicting dates, past same-day clock
            require(ResetNewsService.Classify("Reset is not landing tonight.") is null);
            require(ResetNewsPresentation.From(dec12Item with { Text = "We launched on October 1. Reset at 10am PT." }, checkNow).TimeText == "具体时间待公布");
            require(ResetNewsPresentation.From(dec12Item with { Text = "Today is Dec 11. Tomorrow we ship v2. Reset at 8pm PST." }, checkNow).TimeText == "具体时间待公布");
            require(ResetNewsPresentation.From(dec12Item with { Text = "Reset lands by 8am PST." }, checkNow).TimeText == "具体时间待公布");

            // Uncertain copy distinguishes historical vs recent posts cleanly
            var recentUncertain = dec12Item with { Kind = "uncertain", Historical = false };
            var oldUncertain = dec12Item with { Kind = "uncertain", Historical = true };
            require(ResetNewsPresentation.From(recentUncertain, checkNow).Summary == "这条新动态暂待核实");
            require(!ResetNewsPresentation.From(recentUncertain, checkNow).Summary.Contains("历史消息", StringComparison.Ordinal));
            require(ResetNewsPresentation.From(oldUncertain, checkNow).Summary == "这条历史消息还待核实");
        });
    }
}
