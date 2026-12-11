using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AIFirst.Workspace;

public partial class ResetNoticeWindow : Window
{
    private readonly Func<Task<bool>> pause;
    private readonly string originalUrl;
    private bool busy;
    internal bool IsBusy => busy;
    internal bool PauseSucceeded { get; private set; }

    internal ResetNoticeWindow(ResetNewsItem item, Func<Task<bool>> pause)
    {
        this.pause = pause;
        originalUrl = item.Url;
        InitializeComponent();
        NoticeLogo.Source = item.IsGemini ? CreateGeminiIcon() : AutoResumePage.CreateIcon();
        System.Windows.Automation.AutomationProperties.SetName(NoticeLogo, item.IsGemini ? "Gemini" : "Codex");
        if (item.IsGemini)
        {
            NoticeLogoFrame.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "SurfaceRaised");
            NoticeLogoFrame.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "Line");
            NoticeLogoFrame.BorderThickness = new Thickness(1);
        }
        Icon = NoticeLogo.Source;
        Title = item.IsGemini ? "Gemini / Antigravity 重置消息" : "Codex 重置消息";
        NoticeHeading.Text = item.IsGemini
            ? (item.Kind == "upcoming" ? "Gemini / Antigravity 有重置预告" : "Gemini / Antigravity 配额已重置")
            : (item.Kind == "upcoming" ? "Codex 有重置预告" : "Codex 有重置消息");
        NoticePublished.Text = $"{item.SourceLabel} · 发布于（北京）{ResetNewsPresentation.BeijingStamp(item.PublishedAt)}";
        var chinese = ResetNewsPresentation.From(item);
        NoticeSummary.Text = chinese.Summary;
        NoticeTime.Text = chinese.TimeText;
        NoticeTime.Visibility = chinese.TimeText.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (item.IsGemini)
        {
            NoticeGuidance.Text = "可在 Antigravity 中核对最新 Gemini 配额余额；这是公开公告发布时间，具体到账以你的账号显示为准。";
            PauseButton.Visibility = Visibility.Collapsed;
        }
        else if (item.Kind == "announced") NoticeGuidance.Text = "公告不代表你的额度已经到账。关闭自动用卡可以保留卡；自动续跑可以继续开启，等额度恢复后接着做。";
        else if (item.Kind is "banked" or "banked_pending")
        {
            NoticeHeading.Text = "Codex 有重置卡消息";
            NoticeGuidance.Text = item.Kind == "banked_pending"
                ? "卡已经启用、还在陆续到账，现在不用做什么；它不是当天的额度重置，到账后可在 Codex 里看到。"
                : "发卡不会直接恢复当前额度。你可以在 Codex 中查看是否收到，按需要再使用。";
            PauseButton.Visibility = Visibility.Collapsed;
        }
        NoticeExcerpt.Text = chinese.Description + (chinese.TimeNote.Length > 0 ? "\n" + chinese.TimeNote : "");
        MaxHeight = Math.Max(320, SystemParameters.WorkArea.Height - 48);
        Width = Math.Min(548, Math.Max(348, SystemParameters.WorkArea.Width - 32));
        Loaded += (_, _) => DismissButton.Focus();
    }

    private async void PauseClick(object sender, RoutedEventArgs args) => await PauseAsync();

    internal async Task PauseAsync()
    {
        if (busy || PauseSucceeded) return;
        busy = true;
        PauseButton.IsEnabled = DismissButton.IsEnabled = CloseButton.IsEnabled = false;
        PauseButton.Content = "正在关闭…";
        NoticeResultCard.Visibility = Visibility.Collapsed;
        try
        {
            PauseSucceeded = await pause();
            if (PauseSucceeded)
            {
                NoticeResultCard.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "BadgeOnBg");
                NoticeResultText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "BadgeOnInk");
                NoticeResultText.Text = "自动用卡已关闭。续跑和计时开关保持原样。";
                PauseButton.Content = "已关闭自动用卡";
                DismissButton.Content = "完成";
            }
            else ShowPauseFailure();
        }
        catch (Exception) { ShowPauseFailure(); }
        finally
        {
            busy = false;
            PauseButton.IsEnabled = !PauseSucceeded;
            DismissButton.IsEnabled = CloseButton.IsEnabled = true;
            NoticeResultCard.Visibility = Visibility.Visible;
        }
    }

    private void ShowPauseFailure()
    {
        NoticeResultCard.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "WarnSoft");
        NoticeResultText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "WarnInk");
        NoticeResultText.Text = "暂时没有关闭成功，请再试一次。";
        PauseButton.Content = "再试一次";
    }

    internal static ImageSource CreateGeminiIcon()
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            // Classic 4-point Gemini sparkle silhouette with cyan -> blue -> indigo gradient.
            var fig = new PathFigure { StartPoint = new Point(32, 6), IsClosed = true, IsFilled = true };
            fig.Segments.Add(new QuadraticBezierSegment(new Point(35.5, 28.5), new Point(58, 32), true));
            fig.Segments.Add(new QuadraticBezierSegment(new Point(35.5, 35.5), new Point(32, 58), true));
            fig.Segments.Add(new QuadraticBezierSegment(new Point(28.5, 35.5), new Point(6, 32), true));
            fig.Segments.Add(new QuadraticBezierSegment(new Point(28.5, 28.5), new Point(32, 6), true));
            var geo = new PathGeometry(new[] { fig });
            geo.Freeze();

            var brush = new LinearGradientBrush(new GradientStopCollection
            {
                new(Color.FromRgb(6, 182, 212), 0.0),
                new(Color.FromRgb(37, 99, 235), 0.55),
                new(Color.FromRgb(124, 58, 237), 1.0),
            }, new Point(0, 1), new Point(1, 0));
            brush.Freeze();
            dc.DrawGeometry(brush, null, geo);
        }
        var rtb = new RenderTargetBitmap(64, 64, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    private void DismissClick(object sender, RoutedEventArgs args) { if (!busy) Close(); }
    private void DialogKeyDown(object sender, KeyEventArgs args) { if (args.Key == Key.Escape && !busy) { args.Handled = true; Close(); } }
    private void HeaderMouseDown(object sender, MouseButtonEventArgs args) { if (args.ChangedButton == MouseButton.Left && args.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch (InvalidOperationException) { } } }
    private void OnClosing(object? sender, CancelEventArgs args) { if (busy) args.Cancel = true; }
    private void OpenOriginalClick(object sender, RoutedEventArgs args)
    {
        if (TryOpenPost(originalUrl)) return;
        NoticeResultText.Text = "暂时没能打开原帖，请稍后再试。";
        NoticeResultCard.Visibility = Visibility.Visible;
    }

    internal static bool TryOpenPost(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.Host is not ("x.com" or "www.x.com" or "twitter.com" or "www.twitter.com") ||
            !string.IsNullOrEmpty(uri.UserInfo)) return false;
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); return true; }
        catch (Exception) { return false; }
    }
}
