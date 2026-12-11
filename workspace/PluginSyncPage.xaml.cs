using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace AIFirst.Workspace;

public partial class PluginSyncPage : UserControl, IDisposable
{
    private readonly PluginSyncEngine engine;
    private readonly CancellationTokenSource lifetime = new();
    private PluginSyncSnapshot? snapshot;
    private string listFilter = "all";
    private DateTimeOffset lastScanAt;
    private CancellationTokenSource? activeActionCts;
    private string? activeLoginPluginId;
    private string? activeAuthUrl;
    private bool busy;
    private bool backgroundRefreshing;
    private bool disposed;

    public PluginSyncPage() : this(new PluginSyncEngine()) { }

    internal PluginSyncPage(PluginSyncEngine engine)
    {
        this.engine = engine;
        InitializeComponent();
        HeaderIcon.Source = CreateIcon();
        ThemeManager.Changed += OnThemeChanged;
    }

    internal static ImageSource CreateIcon()
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var pen = new Pen(new SolidColorBrush(Color.FromRgb(124, 58, 237)), 2.2)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round,
            };
            pen.Freeze();
            // Two interlocked rounded link arcs representing plugin bridge
            dc.DrawRoundedRectangle(null, pen, new Rect(5, 11, 13, 10), 5, 5);
            dc.DrawRoundedRectangle(null, pen, new Rect(14, 11, 13, 10), 5, 5);
            dc.DrawLine(pen, new Point(16, 6), new Point(16, 10));
            dc.DrawLine(pen, new Point(16, 22), new Point(16, 26));
        }
        var rtb = new RenderTargetBitmap(32, 32, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    public Task RefreshAsync() => RefreshAsync(silent: false, force: false, userInitiated: false);

    public Task RefreshAsync(bool silent) => RefreshAsync(silent, force: false, userInitiated: false);

    private async Task RefreshAsync(bool silent, bool force, bool userInitiated = false)
    {
        if (disposed || busy || backgroundRefreshing) return;
        if (silent && !force && snapshot is not null && DateTimeOffset.UtcNow - lastScanAt < TimeSpan.FromSeconds(15))
            return;

        if (silent && snapshot is not null)
        {
            backgroundRefreshing = true;
            try
            {
                var fresh = await engine.ScanAsync(lifetime.Token);
                if (!disposed && !busy)
                {
                    PreserveUserSelections(snapshot, fresh);
                    snapshot = fresh;
                    lastScanAt = DateTimeOffset.UtcNow;
                    LastScanText.Text = "上次核对 " + DateTime.Now.ToString("HH:mm");
                    RenderSnapshot();
                }
            }
            catch (OperationCanceledException) when (disposed || lifetime.IsCancellationRequested) { }
            catch (Exception ex)
            {
                App.Log(ex);
            }
            finally
            {
                backgroundRefreshing = false;
            }
            return;
        }

        var previous = snapshot;
        string? completedNotice = null;
        var completedWarn = false;
        SetBusy(true, userInitiated ? "正在扫描 WorkBuddy 已装插件与目标软件同步状态…" : null, isScanning: !silent);
        try
        {
            var fresh = await engine.ScanAsync(lifetime.Token);
            if (previous is not null)
            {
                PreserveUserSelections(previous, fresh);
            }
            snapshot = fresh;
            lastScanAt = DateTimeOffset.UtcNow;
            if (!disposed)
            {
                var scanNow = DateTime.Now;
                LastScanText.Text = "上次核对 " + scanNow.ToString(userInitiated ? "HH:mm:ss" : "HH:mm");
                RenderSnapshot();
                if (userInitiated)
                {
                    completedNotice = FormatManualScanNotice(previous, fresh, scanNow);
                    completedWarn = !fresh.WorkBuddyDetected;
                }
            }
        }
        catch (OperationCanceledException) when (disposed || lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            App.Log(ex);
            if (!disposed) ShowNotice("扫描插件时遇到异常：" + ex.Message, isWarn: true);
        }
        finally
        {
            if (!disposed) SetBusy(false, null, isScanning: false);
        }
        if (completedNotice is not null && !disposed)
        {
            ShowNotice(completedNotice, isWarn: completedWarn);
        }
    }

    private static void PreserveUserSelections(PluginSyncSnapshot previous, PluginSyncSnapshot fresh)
    {
        var targetChoices = previous.Targets.ToDictionary(t => t.Id, t => t.Selected, StringComparer.OrdinalIgnoreCase);
        foreach (var t in fresh.Targets)
        {
            if (targetChoices.TryGetValue(t.Id, out var selected)) t.Selected = selected;
        }
        var pluginChoices = previous.Plugins.ToDictionary(p => p.Id, p => p.IsSelected, StringComparer.OrdinalIgnoreCase);
        foreach (var p in fresh.Plugins)
        {
            if (p.CanSync && pluginChoices.TryGetValue(p.Id, out var selected)) p.IsSelected = selected;
        }
    }

    internal void RenderSyntheticSnapshot(PluginSyncSnapshot synthetic)
    {
        snapshot = synthetic;
        lastScanAt = DateTimeOffset.UtcNow;
        LastScanText.Text = "预览样例";
        RenderSnapshot();
    }

    private void OnThemeChanged(bool _)
    {
        if (!disposed && snapshot is not null && Dispatcher.CheckAccess())
        {
            RenderSnapshot();
        }
    }

    private void SetBusy(bool isBusy, string? message, bool isScanning = false)
    {
        busy = isBusy;
        RefreshButton.IsEnabled = !isBusy;
        RefreshButton.Content = isScanning ? "扫描中…" : "刷新扫描";
        RestoreButton.IsEnabled = !isBusy && snapshot?.HasBackup == true;
        RestoreSelectAllButton.IsEnabled = !isBusy;
        CancelActionButton.Visibility = activeActionCts is not null && !activeActionCts.IsCancellationRequested
            ? Visibility.Visible : Visibility.Collapsed;
        OpenAuthUrlButton.Visibility = !string.IsNullOrEmpty(activeAuthUrl) && activeActionCts is not null
            ? Visibility.Visible : Visibility.Collapsed;
        if (snapshot is null)
        {
            SyncButton.IsEnabled = false;
        }
        else
        {
            RenderSnapshot();
        }
        if (!string.IsNullOrEmpty(message))
        {
            ShowNotice(message, isWarn: false);
        }
    }

    private void ShowNotice(string message, bool isWarn)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            NoticeBanner.Visibility = Visibility.Collapsed;
            OpenAuthUrlButton.Visibility = Visibility.Collapsed;
            CancelActionButton.Visibility = Visibility.Collapsed;
            return;
        }
        NoticeBanner.Visibility = Visibility.Visible;
        NoticeBanner.SetResourceReference(Border.BackgroundProperty, isWarn ? "WarnSoft" : "InfoSoft");
        NoticeBanner.SetResourceReference(Border.BorderBrushProperty, isWarn ? "WarnLine" : "InfoLine");
        NoticeText.SetResourceReference(TextBlock.ForegroundProperty, isWarn ? "WarnInk" : "InfoInk");
        NoticeText.Text = message;
        OpenAuthUrlButton.Visibility = !string.IsNullOrEmpty(activeAuthUrl) && activeActionCts is not null
            ? Visibility.Visible : Visibility.Collapsed;
        CancelActionButton.Visibility = activeActionCts is not null && !activeActionCts.IsCancellationRequested
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DismissNoticeClick(object sender, RoutedEventArgs args)
    {
        NoticeBanner.Visibility = Visibility.Collapsed;
    }

    private void FilterAllClick(object sender, RoutedEventArgs args) { listFilter = "all"; RenderSnapshot(); }
    private void FilterAttentionClick(object sender, RoutedEventArgs args) { listFilter = "attention"; RenderSnapshot(); }
    private void FilterReadyClick(object sender, RoutedEventArgs args) { listFilter = "ready"; RenderSnapshot(); }

    private static bool IsSyncedToTarget(DiscoveredPlugin plugin, string targetId) => targetId switch
    {
        "codex" => plugin.SyncedToCodex,
        "antigravity" => plugin.SyncedToAntigravity,
        "claude" => plugin.SyncedToClaude,
        _ => false,
    };

    private static bool SupportsTarget(DiscoveredPlugin plugin, string targetId) =>
        targetId != "antigravity" || plugin.SupportsAntigravity;

    private List<TargetHostStatus> MissingTargetsFor(DiscoveredPlugin plugin)
    {
        if (snapshot is null || !plugin.IsSelected) return new();
        return snapshot.Targets.Where(t => t.Selected && SupportsTarget(plugin, t.Id) && !IsSyncedToTarget(plugin, t.Id)).ToList();
    }

    private bool NeedsAttention(DiscoveredPlugin plugin)
    {
        return MissingTargetsFor(plugin).Count > 0
            || plugin.AuthState is PluginAuthState.NeedsLogin or PluginAuthState.NeedsConfig;
    }

    private void RenderSnapshot()
    {
        if (snapshot is null) return;

        // 1. Target host checkboxes with live coverage badge
        TargetsPanel.Children.Clear();
        foreach (var target in snapshot.Targets)
        {
            TargetsPanel.Children.Add(BuildTargetChip(target));
        }

        if (!snapshot.NodeDetected && snapshot.Targets.Any(t => t.Id == "antigravity" && t.Selected) &&
            snapshot.Plugins.Any(p => p.CanSync && p.Kind == PluginKind.McpOAuth && p.SupportsAntigravity))
        {
            RuntimeHintText.Text = "提示：本机未检测到 Node.js，腾讯文档等网页授权插件同步到 Antigravity 需有 Node.js（Codex 不需要）。";
            RuntimeHintText.Visibility = Visibility.Visible;
        }
        else
        {
            RuntimeHintText.Visibility = Visibility.Collapsed;
        }

        // 2. Compute delta & order plugins by action priority
        var syncable = snapshot.Plugins.Where(p => p.CanSync).ToList();
        var blocked = snapshot.Plugins.Where(p => !p.CanSync).ToList();

        var ordered = syncable
            .OrderByDescending(p => MissingTargetsFor(p).Count > 0)
            .ThenByDescending(p => p.AuthState is PluginAuthState.NeedsLogin or PluginAuthState.NeedsConfig)
            .ThenBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        var attentionList = ordered.Where(NeedsAttention).ToList();
        var readyList = ordered.Where(p => !NeedsAttention(p)).ToList();

        // Filter pill labels & active visual
        FilterAllButton.Content = $"全部 ({ordered.Count})";
        FilterAttentionButton.Content = $"待处理 ({attentionList.Count})";
        FilterReadyButton.Content = $"已就绪 ({readyList.Count})";
        PaintFilterPill(FilterAllButton, listFilter == "all");
        PaintFilterPill(FilterAttentionButton, listFilter == "attention");
        PaintFilterPill(FilterReadyButton, listFilter == "ready");

        var visiblePlugins = listFilter switch
        {
            "attention" => attentionList,
            "ready" => readyList,
            _ => ordered,
        };

        SyncableListPanel.Children.Clear();
        if (syncable.Count == 0)
        {
            EmptyStateCard.Visibility = Visibility.Visible;
            EmptyStateTitle.Text = snapshot.WorkBuddyDetected ? "暂未发现可互通的插件" : "还没有检测到 WorkBuddy";
            EmptyStateDetail.Text = snapshot.WorkBuddyDetected
                ? "在 WorkBuddy 里安装插件（如钉钉、腾讯会议、QQ 邮箱、腾讯文档）后，点击右上角「刷新扫描」即可看到。"
                : "请先安装并打开一次 WorkBuddy，在里面装好您常用的插件后，回到这里点击「刷新扫描」。";
        }
        else if (visiblePlugins.Count == 0)
        {
            EmptyStateCard.Visibility = Visibility.Visible;
            EmptyStateTitle.Text = listFilter == "attention" ? "所有插件都已经配置好了" : "还没有已就绪的插件";
            EmptyStateDetail.Text = listFilter == "attention"
                ? "目前勾选的目标软件和登录状态都已到位，可以直接去对话里调用；切换到「全部」可查看完整清单。"
                : "请先勾选并同步插件，或点击插件右侧按钮完成授权。";
        }
        else
        {
            EmptyStateCard.Visibility = Visibility.Collapsed;
            foreach (var plugin in visiblePlugins)
            {
                SyncableListPanel.Children.Add(BuildPluginCard(plugin));
            }
        }

        // 3. Blocked / host-bound list
        BlockedListPanel.Children.Clear();
        if (blocked.Count > 0)
        {
            BlockedSection.Visibility = Visibility.Visible;
            foreach (var plugin in blocked)
            {
                BlockedListPanel.Children.Add(BuildBlockedCard(plugin));
            }
        }
        else
        {
            BlockedSection.Visibility = Visibility.Collapsed;
        }

        RestoreButton.IsEnabled = !busy && snapshot.HasBackup;
        RestoreButton.ToolTip = snapshot.HasBackup
            ? $"撤销上次同步并恢复至备份（{snapshot.LatestBackupLabel}），不会删除你原本自装的其他插件"
            : "还没有可还原的备份（首次点击「一键同步」前会自动创建备份）";
        RestoreSelectAllButton.Visibility = syncable.Any(p => !p.IsSelected) ? Visibility.Visible : Visibility.Collapsed;
        RestoreSelectAllButton.IsEnabled = !busy;
        UpdateSyncControls();
    }

    private static void PaintFilterPill(Button btn, bool active)
    {
        if (active)
        {
            btn.SetResourceReference(Control.BackgroundProperty, "AccentSoft");
            btn.SetResourceReference(Control.ForegroundProperty, "Accent");
            btn.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            btn.Background = Brushes.Transparent;
            btn.SetResourceReference(Control.ForegroundProperty, "InkMuted");
            btn.FontWeight = FontWeights.Normal;
        }
    }

    private Border BuildTargetChip(TargetHostStatus target)
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(13, 9, 15, 9),
            Margin = new Thickness(0, 0, 10, 8),
            Cursor = Cursors.Hand,
        };
        border.SetResourceReference(Border.BackgroundProperty, "SurfaceCard");
        border.SetResourceReference(Border.BorderBrushProperty, target.Selected ? "Accent" : "LineStrong");

        var stack = new StackPanel { Orientation = Orientation.Horizontal };
        var box = new CheckBox
        {
            IsChecked = target.Selected,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 9, 0),
        };
        box.Checked += (_, _) => { target.Selected = true; RenderSnapshot(); };
        box.Unchecked += (_, _) => { target.Selected = false; RenderSnapshot(); };

        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        var nameBlock = new TextBlock
        {
            Text = target.DisplayName,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        nameBlock.SetResourceReference(TextBlock.ForegroundProperty, "InkPrimary");
        titleRow.Children.Add(nameBlock);

        var syncable = snapshot?.Plugins.Where(p => p.CanSync).ToList() ?? new List<DiscoveredPlugin>();
        var eligible = syncable.Where(p => SupportsTarget(p, target.Id)).ToList();
        var syncedCount = eligible.Count(p => IsSyncedToTarget(p, target.Id));
        var totalSyncable = eligible.Count;
        var allCovered = totalSyncable > 0 && syncedCount >= totalSyncable;
        var statusText = !target.Detected
            ? "未检测到"
            : totalSyncable == 0
                ? "已检测到"
                : allCovered ? $"已同步 {syncedCount}/{totalSyncable}" : syncedCount > 0 ? $"已同步 {syncedCount}/{totalSyncable}" : "尚未同步";
        var (bgKey, inkKey) = !target.Detected
            ? ("BadgeNeutralBg", "BadgeNeutralInk")
            : allCovered ? ("BadgeOnBg", "BadgeOnInk")
            : syncedCount > 0 ? ("BadgeBusyBg", "BadgeBusyInk")
            : ("BadgeNeutralBg", "BadgeNeutralInk");

        titleRow.Children.Add(BuildBadge(statusText, bgKey, inkKey, new Thickness(8, 0, 0, 0)));

        textStack.Children.Add(titleRow);

        var detailBlock = new TextBlock
        {
            Text = target.Detail,
            FontSize = 11,
            Margin = new Thickness(0, 3, 0, 0),
        };
        detailBlock.SetResourceReference(TextBlock.ForegroundProperty, "InkMuted");
        textStack.Children.Add(detailBlock);

        stack.Children.Add(box);
        stack.Children.Add(textStack);
        border.Child = stack;
        border.MouseLeftButtonUp += (_, e) =>
        {
            if (e.OriginalSource is CheckBox) return;
            box.IsChecked = !(box.IsChecked == true);
        };
        return border;
    }

    private Border BuildPluginCard(DiscoveredPlugin plugin)
    {
        var missingTargets = MissingTargetsFor(plugin);
        var needsAuth = plugin.AuthState is PluginAuthState.NeedsLogin or PluginAuthState.NeedsConfig;

        var card = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(15, 13, 15, 13),
            Margin = new Thickness(0, 0, 0, 10),
        };
        card.SetResourceReference(Border.BackgroundProperty, "SurfaceCard");
        card.SetResourceReference(Border.BorderBrushProperty, missingTargets.Count > 0 ? "InfoLine" : "Line");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var check = new CheckBox
        {
            IsChecked = plugin.IsSelected,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 3, 12, 0),
        };
        check.Checked += (_, _) => { plugin.IsSelected = true; RenderSnapshot(); };
        check.Unchecked += (_, _) => { plugin.IsSelected = false; RenderSnapshot(); };
        Grid.SetColumn(check, 0);
        grid.Children.Add(check);

        var center = new StackPanel { Margin = new Thickness(0, 0, 14, 0) };
        var topRow = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };

        var title = new TextBlock
        {
            Text = plugin.DisplayName,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "InkPrimary");
        topRow.Children.Add(title);

        topRow.Children.Add(BuildBadge(plugin.KindLabel, "BadgeNeutralBg", "BadgeNeutralInk", new Thickness(8, 0, 0, 0)));

        var syncedNames = new List<string>();
        if (plugin.SyncedToCodex) syncedNames.Add("Codex");
        if (plugin.SyncedToAntigravity) syncedNames.Add("Antigravity");
        if (plugin.SyncedToClaude) syncedNames.Add("Claude");

        if (missingTargets.Count > 0)
        {
            topRow.Children.Add(BuildBadge(
                "待同步到 " + string.Join(" / ", missingTargets.Select(t => t.DisplayName)),
                "AccentSoft",
                "Accent",
                new Thickness(6, 0, 0, 0)));
        }
        else if (syncedNames.Count > 0)
        {
            topRow.Children.Add(BuildBadge(
                "已同步 · " + string.Join(" / ", syncedNames),
                "BadgeBusyBg",
                "BadgeBusyInk",
                new Thickness(6, 0, 0, 0)));
        }
        else
        {
            topRow.Children.Add(BuildBadge("尚未同步", "BadgeNeutralBg", "BadgeNeutralInk", new Thickness(6, 0, 0, 0)));
        }

        var (authText, authBg, authInk) = plugin.AuthState switch
        {
            PluginAuthState.Ready => ("已就绪", "BadgeOnBg", "BadgeOnInk"),
            PluginAuthState.NeedsConfig => ("待填配置", "WarnSoft", "WarnInk"),
            PluginAuthState.NeedsLogin => ("待完成授权", "WarnSoft", "WarnInk"),
            _ => ("可用", "BadgeNeutralBg", "BadgeNeutralInk"),
        };
        topRow.Children.Add(BuildBadge(authText, authBg, authInk, new Thickness(6, 0, 0, 0)));

        center.Children.Add(topRow);

        if (!string.IsNullOrWhiteSpace(plugin.Description))
        {
            var desc = new TextBlock
            {
                Text = plugin.Description,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 18,
                Margin = new Thickness(0, 5, 0, 0),
                MaxHeight = 38,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            desc.SetResourceReference(TextBlock.ForegroundProperty, "InkSecondary");
            center.Children.Add(desc);
        }

        var statusLine = new TextBlock
        {
            Text = plugin.AuthSummary + (plugin.SkillEntries.Count > 0 ? $" · 包含 {plugin.SkillEntries.Count} 项技能说明" : ""),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0),
        };
        statusLine.SetResourceReference(TextBlock.ForegroundProperty, needsAuth ? "WarnInk" : "InkMuted");
        center.Children.Add(statusLine);

        Grid.SetColumn(center, 1);
        grid.Children.Add(center);

        var rightPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var actionBtn = BuildActionButton(plugin);
        if (actionBtn is not null) rightPanel.Children.Add(actionBtn);
        Grid.SetColumn(rightPanel, 2);
        grid.Children.Add(rightPanel);

        card.Child = grid;
        return card;
    }

    private Button? BuildActionButton(DiscoveredPlugin plugin)
    {
        var needsAuth = plugin.AuthState is PluginAuthState.NeedsLogin or PluginAuthState.NeedsConfig;
        var styleKey = needsAuth ? "PrimarySoftButton" : "QuietButton";
        var isLoggingInThis = string.Equals(activeLoginPluginId, plugin.Id, StringComparison.OrdinalIgnoreCase);

        if (plugin.Kind == PluginKind.McpLocalByo)
        {
            var isReady = plugin.AuthState == PluginAuthState.Ready;
            var btn = new Button
            {
                Content = plugin.HasHttpBearerBridge
                    ? (isReady ? "修改法宝 Token" : "填写法宝 Token")
                    : (isReady ? "修改邮箱" : "填写邮箱/授权码"),
                ToolTip = plugin.HasHttpBearerBridge
                    ? (isReady ? "已配置 1 年期官方 Token，所有软件共用；仅在更换或续期时点击。" : "按 3 步指引从 mcp.pkulaw.com 免费获取 Token 后粘贴即可使用")
                    : (isReady ? "当前邮箱配置已就绪，可直接对话使用；仅在需要更换邮箱或授权码时点击。" : "填入个人邮箱地址和 IMAP/SMTP 授权码后即可使用"),
                Style = (Style)Resources[styleKey],
                IsEnabled = !busy,
            };
            btn.Click += async (_, _) => await OpenByoDialogAsync(plugin);
            return btn;
        }

        if (plugin.Kind == PluginKind.CliSkill && !string.IsNullOrEmpty(plugin.CliLoginCmd))
        {
            var isReady = plugin.AuthState == PluginAuthState.Ready;
            var btn = new Button
            {
                Content = isLoggingInThis ? "登录中…" : isReady ? "切换账号" : "去登录",
                ToolTip = isLoggingInThis ? "正在等待浏览器完成登录，可在顶部栏点击「取消」" : isReady ? "当前已登录，可直接对话使用；仅在需要更换账号或过期续期时点击。" : "点此扫码或网页登录，完成后 Codex 与 Antigravity 可共用登录态",
                Style = (Style)Resources[styleKey],
                IsEnabled = !busy,
            };
            btn.Click += async (_, _) => await RunPluginLoginAsync(plugin);
            return btn;
        }

        if (plugin.Kind == PluginKind.McpOAuth)
        {
            if (plugin.UsesSharedOAuth)
            {
                var isSyncedAny = plugin.SyncedToAntigravity || plugin.SyncedToCodex || plugin.SyncedToClaude;
                if (!isSyncedAny || plugin.AntigravityLoggedIn) return null;

                var sharedBtn = new Button
                {
                    Content = isLoggingInThis ? "授权中…" : "去授权",
                    ToolTip = isLoggingInThis
                        ? "正在等待浏览器确认授权，可在顶部栏重新打开链接或点「取消」"
                        : "点此在浏览器完成一次授权，Antigravity 与 Codex 共用凭证，无需重复登录",
                    Style = (Style)Resources["PrimarySoftButton"],
                    IsEnabled = !busy,
                };
                sharedBtn.Click += async (_, _) => await RunPluginLoginAsync(plugin);
                return sharedBtn;
            }

            var needAgy = plugin.SupportsAntigravity && plugin.SyncedToAntigravity && !plugin.AntigravityLoggedIn;
            var needCodex = plugin.SyncedToCodex && !plugin.CodexLoggedIn;
            if (!needAgy && !needCodex) return null;

            var label = isLoggingInThis
                ? "授权中…"
                : (needAgy && needCodex) ? "去授权"
                : needAgy ? "Antigravity 去授权"
                : "Codex 去授权";
            var tip = isLoggingInThis
                ? "正在等待浏览器确认授权，可在顶部栏重新打开链接或点「取消」"
                : needCodex && !needAgy ? "点此在浏览器完成 Codex 授权"
                : "点此在浏览器完成网页授权，完成后所有已选软件可直接使用";

            var btn = new Button
            {
                Content = label,
                ToolTip = tip,
                Style = (Style)Resources["PrimarySoftButton"],
                IsEnabled = !busy,
            };
            btn.Click += async (_, _) => await RunPluginLoginAsync(plugin);
            return btn;
        }

        return null;
    }

    private Border BuildBlockedCard(DiscoveredPlugin plugin)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 0, 0, 8),
            Opacity = 0.85,
        };
        card.SetResourceReference(Border.BackgroundProperty, "SurfaceSunken");
        card.SetResourceReference(Border.BorderBrushProperty, "Line");

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var name = new TextBlock
        {
            Text = plugin.DisplayName,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
        };
        name.SetResourceReference(TextBlock.ForegroundProperty, "InkSecondary");
        Grid.SetColumn(name, 0);
        row.Children.Add(name);

        var reason = new TextBlock
        {
            Text = plugin.BlockedReason,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        reason.SetResourceReference(TextBlock.ForegroundProperty, "InkMuted");
        Grid.SetColumn(reason, 1);
        row.Children.Add(reason);

        var badge = BuildBadge("仅限 WorkBuddy", "BadgeNeutralBg", "BadgeNeutralInk", new Thickness(10, 0, 0, 0));
        Grid.SetColumn(badge, 2);
        row.Children.Add(badge);

        card.Child = row;
        return card;
    }

    private static Border BuildBadge(string text, string bgKey, string inkKey, Thickness margin)
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7, 2, 7, 2),
            Margin = margin,
            VerticalAlignment = VerticalAlignment.Center,
        };
        border.SetResourceReference(Border.BackgroundProperty, bgKey);
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, inkKey);
        border.Child = tb;
        return border;
    }

    private void UpdateSyncControls()
    {
        if (snapshot is null)
        {
            SyncButton.Content = "一键同步";
            SyncButton.Style = (Style)Resources["QuietButton"];
            SyncButton.IsEnabled = false;
            return;
        }

        var syncable = snapshot.Plugins.Where(p => p.CanSync).ToList();
        var selectedPlugins = syncable.Where(p => p.IsSelected).ToList();
        var selectedTargets = snapshot.Targets.Where(t => t.Selected).ToList();
        var pendingPlugins = selectedPlugins.Where(p => MissingTargetsFor(p).Count > 0).ToList();
        var pendingTargets = pendingPlugins.SelectMany(MissingTargetsFor).Select(t => t.DisplayName).Distinct().ToList();

        var readyCount = syncable.Count(p => p.AuthState == PluginAuthState.Ready && MissingTargetsFor(p).Count == 0);
        var needsAuthCount = syncable.Count(p => p.AuthState is PluginAuthState.NeedsLogin or PluginAuthState.NeedsConfig);

        // Summary strip
        ReadySummaryHeadline.Text = $"{readyCount} 个已就绪";
        ReadySummaryHeadline.SetResourceReference(TextBlock.ForegroundProperty, readyCount > 0 ? "BadgeOnInk" : "InkPrimary");

        AuthSummaryHeadline.Text = $"{needsAuthCount} 个待处理";
        AuthSummaryHeadline.SetResourceReference(TextBlock.ForegroundProperty, needsAuthCount > 0 ? "WarnInk" : "InkPrimary");
        AuthSummarySubtext.Text = needsAuthCount > 0
            ? "点击下方高亮按钮完成一次授权或填密钥即可"
            : "所选插件授权均已到位，可直接使用";

        if (selectedTargets.Count == 0 || selectedPlugins.Count == 0)
        {
            SyncStateHeadline.Text = "未选择范围";
            SyncStateHeadline.SetResourceReference(TextBlock.ForegroundProperty, "InkSecondary");
            SyncStateSubtext.Text = "请至少勾选 1 个目标软件和 1 个插件";
            SyncButton.Style = (Style)Resources["QuietButton"];
            SyncButton.Content = "请选择目标与插件";
            SyncButton.ToolTip = null;
            SyncButton.IsEnabled = false;
            return;
        }

        if (pendingPlugins.Count > 0)
        {
            SyncStateHeadline.Text = $"待同步 {pendingPlugins.Count} 个";
            SyncStateHeadline.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
            SyncStateSubtext.Text = $"将补充写入 {string.Join(" / ", pendingTargets)}，修改前自动备份";

            SyncButton.Style = (Style)Resources["AccentButton"];
            SyncButton.Content = pendingTargets.Count == 1
                ? $"同步到 {pendingTargets[0]} ({pendingPlugins.Count} 个)"
                : $"一键同步变更 ({pendingPlugins.Count} 个插件)";
            SyncButton.ToolTip = "仅将尚未写入所选目标软件的插件配置补充写入，并提前自动备份";
            SyncButton.IsEnabled = !busy;
        }
        else
        {
            SyncStateHeadline.Text = "配置已同步 ✓";
            SyncStateHeadline.SetResourceReference(TextBlock.ForegroundProperty, "BadgeOnInk");
            SyncStateSubtext.Text = $"{string.Join("、", selectedTargets.Select(t => t.DisplayName))} 均已包含所选插件，无需重复操作";

            SyncButton.Style = (Style)Resources["QuietButton"];
            SyncButton.Content = "已同步 ✓（无需操作）";
            SyncButton.ToolTip = "当前勾选的软件已包含全部插件，无需再点；若 WorkBuddy 刚升级了插件，可点此重新覆盖同步。";
            SyncButton.IsEnabled = !busy;
        }
    }

    private static string FormatPluginNames(IReadOnlyList<DiscoveredPlugin> list)
    {
        if (list.Count == 0) return "";
        var shown = list.Take(3).Select(p => string.IsNullOrWhiteSpace(p.DisplayName) ? p.Id : p.DisplayName);
        return list.Count > 3
            ? $"{string.Join("、", shown)} 等 {list.Count} 个"
            : string.Join("、", shown);
    }

    internal static string FormatManualScanNotice(PluginSyncSnapshot? previous, PluginSyncSnapshot fresh, DateTime now)
    {
        var ts = now.ToString("HH:mm:ss");
        if (!fresh.WorkBuddyDetected)
        {
            return $"扫描完成（{ts}）：暂未检测到 WorkBuddy，安装并打开 WorkBuddy 后再试。";
        }

        var syncable = fresh.Plugins.Where(p => p.CanSync).ToList();
        if (syncable.Count == 0)
        {
            return $"扫描完成（{ts}）：暂未发现可互通插件，请先在 WorkBuddy 中安装插件后再刷新。";
        }

        var selectedTargets = fresh.Targets.Where(t => t.Selected).ToList();
        var pending = syncable
            .Where(p => p.IsSelected && selectedTargets.Any(t => SupportsTarget(p, t.Id) && !IsSyncedToTarget(p, t.Id)))
            .ToList();

        var prevIds = previous?.Plugins.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var newlyAdded = previous is null
            ? new List<DiscoveredPlugin>()
            : syncable.Where(p => !prevIds.Contains(p.Id)).ToList();

        if (pending.Count > 0 && newlyAdded.Count > 0)
        {
            return $"扫描完成（{ts}）：新发现 {newlyAdded.Count} 个插件（{FormatPluginNames(newlyAdded)}），当前共 {pending.Count} 个待同步，点击下方「一键同步变更」即可写入。";
        }
        if (pending.Count > 0)
        {
            return $"扫描完成（{ts}）：发现 {pending.Count} 个待同步插件（{FormatPluginNames(pending)}），点击下方「一键同步变更」即可写入。";
        }
        if (newlyAdded.Count > 0)
        {
            return $"扫描完成（{ts}）：新发现 {newlyAdded.Count} 个插件（{FormatPluginNames(newlyAdded)}），当前均已同步到位。";
        }
        return $"扫描完成（{ts}）：已核对 {syncable.Count} 个可互通插件，当前均已同步到已选软件，无需重复同步。";
    }

    private async void RefreshClick(object sender, RoutedEventArgs args) =>
        await RefreshAsync(silent: false, force: true, userInitiated: true);

    private void SelectAllClick(object sender, RoutedEventArgs args)
    {
        if (snapshot is null || busy) return;
        foreach (var p in snapshot.Plugins.Where(p => p.CanSync)) p.IsSelected = true;
        RenderSnapshot();
    }

    private void OpenAuthUrlClick(object sender, RoutedEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(activeAuthUrl)) return;
        try { Process.Start(new ProcessStartInfo(activeAuthUrl) { UseShellExecute = true }); }
        catch (Exception ex) { ShowNotice("没能拉起浏览器：" + ex.Message, isWarn: true); }
    }

    private void CancelActionClick(object sender, RoutedEventArgs args)
    {
        CancelActionButton.IsEnabled = false;
        CancelActionButton.Content = "取消中…";
        try { activeActionCts?.Cancel(); } catch { }
    }

    private async void SyncClick(object sender, RoutedEventArgs args)
    {
        if (snapshot is null || busy || disposed) return;
        SetBusy(true, "正在备份原配置并同步选中插件…");
        try
        {
            var res = await engine.SyncAsync(snapshot, lifetime.Token);
            snapshot = await engine.ScanAsync(lifetime.Token);
            lastScanAt = DateTimeOffset.UtcNow;
            if (!disposed)
            {
                LastScanText.Text = "刚刚已同步 " + DateTime.Now.ToString("HH:mm");
                RenderSnapshot();
                var text = res.Summary;
                if (res.Warnings.Count > 0) text += Environment.NewLine + string.Join(Environment.NewLine, res.Warnings);
                ShowNotice(text, isWarn: !res.Success || res.Warnings.Count > 0);
            }
        }
        catch (Exception ex)
        {
            App.Log(ex);
            if (!disposed) ShowNotice("同步失败：" + ex.Message, isWarn: true);
        }
        finally
        {
            if (!disposed) SetBusy(false, null);
        }
    }

    private async void RestoreClick(object sender, RoutedEventArgs args)
    {
        if (busy || disposed) return;
        SetBusy(true, "正在还原上一次备份…");
        try
        {
            var (ok, msg) = await engine.RestoreLatestBackupAsync(lifetime.Token);
            snapshot = await engine.ScanAsync(lifetime.Token);
            lastScanAt = DateTimeOffset.UtcNow;
            if (!disposed)
            {
                LastScanText.Text = "刚刚已还原 " + DateTime.Now.ToString("HH:mm");
                RenderSnapshot();
                ShowNotice(msg, isWarn: !ok);
            }
        }
        catch (Exception ex)
        {
            App.Log(ex);
            if (!disposed) ShowNotice("还原备份失败：" + ex.Message, isWarn: true);
        }
        finally
        {
            if (!disposed) SetBusy(false, null);
        }
    }

    private async Task FocusBrowserAfterAuthUrlAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(350, token);
            if (disposed || token.IsCancellationRequested) return;
            var owner = Window.GetWindow(this);
            if (!BrowserFocusHelper.BringBrowserToForegroundIfOwnerActive(owner))
            {
                await Task.Delay(650, token);
                if (!disposed && !token.IsCancellationRequested)
                {
                    BrowserFocusHelper.BringBrowserToForegroundIfOwnerActive(Window.GetWindow(this));
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task RunPluginLoginAsync(DiscoveredPlugin plugin)
    {
        if (busy || disposed) return;
        activeActionCts?.Dispose();
        activeActionCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        activeLoginPluginId = plugin.Id;
        activeAuthUrl = null;
        CancelActionButton.Content = "取消";
        CancelActionButton.IsEnabled = true;
        SetBusy(true, $"正在准备 {plugin.DisplayName} 授权…");
        BrowserFocusHelper.AllowAnyForegroundTransfer();
        var shouldBackgroundRefresh = false;
        try
        {
            var token = activeActionCts.Token;
            var (ok, msg) = await engine.RunInteractiveLoginAsync(
                plugin,
                status => Dispatcher.BeginInvoke(() => { if (!disposed) ShowNotice(status, isWarn: false); }),
                url => Dispatcher.BeginInvoke(() =>
                {
                    if (disposed) return;
                    activeAuthUrl = url;
                    BrowserFocusHelper.AllowAnyForegroundTransfer();
                    if (activeActionCts is not null && !activeActionCts.IsCancellationRequested)
                    {
                        OpenAuthUrlButton.Visibility = Visibility.Visible;
                        _ = FocusBrowserAfterAuthUrlAsync(token);
                    }
                }),
                token);
            activeLoginPluginId = null;
            activeAuthUrl = null;
            activeActionCts.Dispose();
            activeActionCts = null;
            snapshot = await engine.ScanAsync(lifetime.Token);
            lastScanAt = DateTimeOffset.UtcNow;
            if (!disposed)
            {
                RenderSnapshot();
                ShowNotice(msg, isWarn: !ok);
            }
        }
        catch (OperationCanceledException) when (!disposed && !lifetime.IsCancellationRequested)
        {
            activeLoginPluginId = null;
            activeAuthUrl = null;
            activeActionCts?.Dispose();
            activeActionCts = null;
            shouldBackgroundRefresh = true;
            if (!disposed) ShowNotice($"已取消「{plugin.DisplayName}」授权，随时可重新点击。", isWarn: false);
        }
        catch (Exception ex)
        {
            App.Log(ex);
            activeLoginPluginId = null;
            activeAuthUrl = null;
            activeActionCts?.Dispose();
            activeActionCts = null;
            if (!disposed) ShowNotice("登录过程遇到异常：" + ex.Message, isWarn: true);
        }
        finally
        {
            activeLoginPluginId = null;
            activeAuthUrl = null;
            if (activeActionCts is not null)
            {
                activeActionCts.Dispose();
                activeActionCts = null;
            }
            CancelActionButton.Content = "取消";
            CancelActionButton.IsEnabled = true;
            if (!disposed) SetBusy(false, null);
        }
        if (shouldBackgroundRefresh && !disposed)
        {
            _ = RefreshAsync(silent: true, force: true);
        }
    }

    internal static string FormatByoSavedNotice(DiscoveredPlugin plugin, PluginSyncSnapshot? snap, bool launcherUpgraded)
    {
        var syncedNames = new List<string>();
        var unsyncedNames = new List<string>();
        if (snap is not null)
        {
            foreach (var target in snap.Targets)
            {
                if (!target.Detected || !target.Selected) continue;
                if (target.Id == "antigravity" && !plugin.SupportsAntigravity) continue;
                var synced = target.Id switch
                {
                    "codex" => plugin.SyncedToCodex,
                    "antigravity" => plugin.SyncedToAntigravity,
                    "claude" => plugin.SyncedToClaude,
                    _ => false,
                };
                if (synced) syncedNames.Add(target.DisplayName);
                else unsyncedNames.Add(target.DisplayName);
            }
        }

        if (unsyncedNames.Count > 0)
        {
            return $"已保存「{plugin.DisplayName}」配置。{string.Join(" / ", unsyncedNames)} 尚未同步此插件，请点击「一键同步」。";
        }
        if (syncedNames.Count > 0)
        {
            return launcherUpgraded
                ? $"已保存「{plugin.DisplayName}」配置并升级热重载启动器。本次请重启或开关一次插件完成升级，之后改配置将自动生效，无需再同步或重启。"
                : $"已保存「{plugin.DisplayName}」配置，已在 {string.Join(" / ", syncedNames)} 自动生效，无需重新同步或重启。";
        }
        return $"已保存「{plugin.DisplayName}」本地配置。勾选目标软件并点击「一键同步」即可使用。";
    }

    private async Task OpenByoDialogAsync(DiscoveredPlugin plugin)
    {
        if (busy || disposed) return;
        var current = engine.ReadByoEnv();
        var dialog = new PluginTokenDialog(plugin, current) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return;

        engine.SaveByoEnv(dialog.ResultValues);
        var launcherUpgraded = engine.RefreshLocalPythonAdapterIfInstalled(plugin);
        await RefreshAsync(silent: true, force: true);
        if (!disposed)
        {
            var updated = snapshot?.Plugins.FirstOrDefault(p => p.Id == plugin.Id) ?? plugin;
            ShowNotice(FormatByoSavedNotice(updated, snapshot, launcherUpgraded), isWarn: false);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ThemeManager.Changed -= OnThemeChanged;
        lifetime.Cancel();
        lifetime.Dispose();
    }
}

internal sealed class PluginTokenDialog : Window
{
    private readonly Dictionary<string, Func<string>> getters = new();
    public Dictionary<string, string> ResultValues { get; } = new();

    internal static string DescribeMailProviderHint(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return "";
        var at = email.Trim().LastIndexOf('@');
        if (at < 0 || at == email.Trim().Length - 1) return "";
        var domain = email.Trim()[(at + 1)..].ToLowerInvariant();
        return domain switch
        {
            "qq.com" or "foxmail.com" => "已识别 @qq.com / @foxmail.com：网页版设置 → 账号与安全 → 开启 IMAP/SMTP 服务 → 生成授权码（下方服务器栏留空即可）",
            "163.com" or "126.com" => "已识别网易邮箱：网页端设置 → POP3/SMTP/IMAP → 开启服务 → 新增授权密码（下方服务器栏留空即可）",
            "88.com" or "111.com" or "email.cn" => "已识别完美邮箱：设置 → 客户端设置 → 启用 IMAP/SMTP → 新建专用密码（下方服务器栏留空即可）",
            "aliyun.com" => "已识别阿里云邮箱：网页端设置 → 账户安全 → 开启 IMAP/SMTP 服务 → 生成授权码（下方服务器栏留空即可）",
            "139.com" => "已识别 139 邮箱：网页端设置 → 开启 IMAP/SMTP 服务 → 生成授权码（下方服务器栏留空即可）",
            "icloud.com" or "me.com" => "已识别 iCloud 邮箱：Apple ID 开启双重认证 → 生成「App 专用密码」（下方服务器栏留空即可）",
            "gmail.com" => "已识别 Gmail：Google 账号开启两步验证 → 生成应用专用密码（国内直连可能受网络环境影响）",
            _ when domain.Contains('.') => $"检测到自定义域名 @{domain}：请向邮箱管理员确认并在下方同时填写 IMAP 与 SMTP 服务器",
            _ => "",
        };
    }

    internal static string DescribePkulawTokenHint(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var extracted = PluginSyncEngine.ExtractBearerToken(raw);
        if (string.IsNullOrWhiteSpace(extracted) || extracted.Length < 8)
        {
            return "提示：内容过短，请粘贴法宝控制台复制的 Token（如 bccf...）或整段 mcp.json";
        }
        return extracted.Length < raw.Trim().Length
            ? $"已自动提取有效 Token（{extracted.Length} 位），点「保存配置」即热重载生效"
            : $"已识别法宝 Token（{extracted.Length} 位），点「保存配置」后 Antigravity 与 Codex 自动生效";
    }

    public PluginTokenDialog(DiscoveredPlugin plugin, IReadOnlyDictionary<string, string> currentValues)
    {
        Title = string.IsNullOrEmpty(plugin.ByoTitle) ? plugin.DisplayName + " 配置" : plugin.ByoTitle;
        Width = 520;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        FontSize = 13;
        SetResourceReference(BackgroundProperty, "SurfaceCard");
        SetResourceReference(ForegroundProperty, "InkPrimary");
        NativeMethods.ApplyThemeTitleBar(this);

        var root = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };

        var title = new TextBlock { Text = Title, FontSize = 16, FontWeight = FontWeights.SemiBold };
        title.SetResourceReference(TextBlock.ForegroundProperty, "InkPrimary");
        root.Children.Add(title);

        if (!string.IsNullOrWhiteSpace(plugin.ByoDescription))
        {
            var desc = new TextBlock
            {
                Text = plugin.ByoDescription,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 19,
                Margin = new Thickness(0, 6, 0, 10),
            };
            desc.SetResourceReference(TextBlock.ForegroundProperty, "InkMuted");
            root.Children.Add(desc);
        }

        var isMailGuide = plugin.Id.Equals("mail-assistant", StringComparison.OrdinalIgnoreCase)
            || plugin.ByoDocUrl.Contains("service.mail.qq.com", StringComparison.OrdinalIgnoreCase);
        var isTokenGuide = plugin.HasHttpBearerBridge
            || plugin.Id.Equals("pkulaw", StringComparison.OrdinalIgnoreCase);

        if (isMailGuide)
        {
            var guideCard = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 10),
                Visibility = Visibility.Collapsed,
            };
            guideCard.SetResourceReference(Border.BackgroundProperty, "SurfaceRaised");
            guideCard.SetResourceReference(Border.BorderBrushProperty, "Line");
            var guideText = new TextBlock
            {
                Text =
                    "• QQ / Foxmail：网页版 QQ 邮箱 → 设置 → 账号与安全 → 开启 IMAP/SMTP → 生成 16 位授权码\n" +
                    "• 163 / 126：网页端设置 → POP3/SMTP/IMAP → 开启服务 → 新增授权密码\n" +
                    "• 88 / 111 / email.cn：设置 → 客户端设置 → 启用 IMAP/SMTP → 新建专用密码\n" +
                    "• 阿里云 / 139：网页端设置 → 账户安全 / 开启服务 → 生成授权码\n" +
                    "• iCloud / Gmail：账号开启两步验证 → 生成应用专用密码\n" +
                    "• 其他域名 / 企业邮箱：在下方同时填写自定义 IMAP 与 SMTP 服务器",
                FontSize = 11.5,
                LineHeight = 19,
                TextWrapping = TextWrapping.Wrap,
            };
            guideText.SetResourceReference(TextBlock.ForegroundProperty, "InkSecondary");
            guideCard.Child = guideText;

            var toggleBtn = new Button
            {
                Content = "查看各家邮箱授权码获取步骤 ▾",
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 8),
                Padding = new Thickness(4, 3, 4, 3),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
            };
            toggleBtn.SetResourceReference(Control.ForegroundProperty, "Accent");
            toggleBtn.Click += (_, _) =>
            {
                var expanded = guideCard.Visibility == Visibility.Visible;
                guideCard.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
                toggleBtn.Content = expanded ? "查看各家邮箱授权码获取步骤 ▾" : "收起各家邮箱授权码获取步骤 ▴";
            };
            root.Children.Add(toggleBtn);
            root.Children.Add(guideCard);
        }
        else if (isTokenGuide)
        {
            var consoleUrl = string.IsNullOrWhiteSpace(plugin.ByoDocUrl) ? "https://mcp.pkulaw.com" : plugin.ByoDocUrl;
            var openBtn = new Button
            {
                Content = "1. 打开法宝 MCP 控制台免费获取 Token ↗",
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 8),
                Padding = new Thickness(12, 6, 12, 6),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
            };
            openBtn.SetResourceReference(Control.BackgroundProperty, "AccentSoft");
            openBtn.SetResourceReference(Control.BorderBrushProperty, "InfoLine");
            openBtn.SetResourceReference(Control.ForegroundProperty, "Accent");
            openBtn.Click += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo(consoleUrl) { UseShellExecute = true }); } catch { }
            };
            root.Children.Add(openBtn);

            var guideCard = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 10),
            };
            guideCard.SetResourceReference(Border.BackgroundProperty, "SurfaceRaised");
            guideCard.SetResourceReference(Border.BorderBrushProperty, "Line");
            var guideText = new TextBlock
            {
                Text =
                    "操作只要 20 秒（新账号默认赠送免费积分，1 年有效）：\n" +
                    "① 点上方按钮进入 mcp.pkulaw.com，用微信或手机号快捷登录；\n" +
                    "② 点页面右上角「控制台」→ 确认右侧「MCP 服务」开关已开启；\n" +
                    "③ 点左侧「获取 Token」复制（不管带不带 Bearer，甚至整段 mcp.json），直接粘到下面输入框点「保存配置」即可。",
                FontSize = 11.5,
                LineHeight = 19,
                TextWrapping = TextWrapping.Wrap,
            };
            guideText.SetResourceReference(TextBlock.ForegroundProperty, "InkSecondary");
            guideCard.Child = guideText;
            root.Children.Add(guideCard);
        }
        else if (!string.IsNullOrEmpty(plugin.ByoDocUrl))
        {
            var helpBtn = new Button
            {
                Content = "查看获取教程 ↗",
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 12),
                Padding = new Thickness(8, 4, 8, 4),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                FontSize = 12,
            };
            helpBtn.SetResourceReference(Control.ForegroundProperty, "Accent");
            helpBtn.Click += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo(plugin.ByoDocUrl) { UseShellExecute = true }); } catch { }
            };
            root.Children.Add(helpBtn);
        }

        foreach (var field in plugin.TokenFields)
        {
            var label = new TextBlock
            {
                Text = field.Label + (field.Required ? " *" : ""),
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 6, 0, 4),
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "InkPrimary");
            root.Children.Add(label);

            TextBox? textBox = null;
            PasswordBox? pwdBox = null;
            currentValues.TryGetValue(field.Key, out var existing);
            if (field.Secret)
            {
                pwdBox = new PasswordBox
                {
                    Password = existing ?? "",
                    Padding = new Thickness(8, 6, 8, 6),
                    BorderThickness = new Thickness(1),
                };
                pwdBox.SetResourceReference(Control.BackgroundProperty, "SurfaceRaised");
                pwdBox.SetResourceReference(Control.ForegroundProperty, "InkPrimary");
                pwdBox.SetResourceReference(Control.BorderBrushProperty, "LineStrong");
                root.Children.Add(pwdBox);
                getters[field.Key] = () => pwdBox.Password;
            }
            else
            {
                textBox = new TextBox
                {
                    Text = existing ?? "",
                    Padding = new Thickness(8, 6, 8, 6),
                    BorderThickness = new Thickness(1),
                    ToolTip = field.Placeholder,
                };
                textBox.SetResourceReference(Control.BackgroundProperty, "SurfaceRaised");
                textBox.SetResourceReference(Control.ForegroundProperty, "InkPrimary");
                textBox.SetResourceReference(Control.BorderBrushProperty, "LineStrong");
                root.Children.Add(textBox);
                getters[field.Key] = () => textBox.Text;
            }

            var isAddressField = isMailGuide && field.Key.Contains("ADDRESS", StringComparison.OrdinalIgnoreCase);
            var isTokenField = isTokenGuide && field.Key.Contains("TOKEN", StringComparison.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(field.Placeholder) || isAddressField || isTokenField)
            {
                var hint = new TextBlock
                {
                    Text = field.Placeholder,
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 3, 0, 4),
                };
                hint.SetResourceReference(TextBlock.ForegroundProperty, "InkFaint");
                if (isAddressField && textBox is not null)
                {
                    void SyncAddressHint()
                    {
                        var live = DescribeMailProviderHint(textBox.Text);
                        if (!string.IsNullOrEmpty(live))
                        {
                            hint.Text = live;
                            hint.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
                        }
                        else
                        {
                            hint.Text = field.Placeholder;
                            hint.SetResourceReference(TextBlock.ForegroundProperty, "InkFaint");
                        }
                    }
                    SyncAddressHint();
                    textBox.TextChanged += (_, _) => SyncAddressHint();
                }
                else if (isTokenField && pwdBox is not null)
                {
                    void SyncTokenHint()
                    {
                        var live = DescribePkulawTokenHint(pwdBox.Password);
                        if (!string.IsNullOrEmpty(live))
                        {
                            hint.Text = live;
                            hint.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
                        }
                        else
                        {
                            hint.Text = field.Placeholder;
                            hint.SetResourceReference(TextBlock.ForegroundProperty, "InkFaint");
                        }
                    }
                    SyncTokenHint();
                    pwdBox.PasswordChanged += (_, _) => SyncTokenHint();
                }
                root.Children.Add(hint);
            }
        }

        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };
        var cancelBtn = new Button
        {
            Content = "取消",
            Padding = new Thickness(16, 7, 16, 7),
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true,
            Cursor = Cursors.Hand,
        };
        cancelBtn.Click += (_, _) => DialogResult = false;

        var saveBtn = new Button
        {
            Content = "保存配置",
            Padding = new Thickness(18, 7, 18, 7),
            FontWeight = FontWeights.SemiBold,
            IsDefault = true,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
        };
        saveBtn.SetResourceReference(Control.BackgroundProperty, "Accent");
        saveBtn.SetResourceReference(Control.ForegroundProperty, "AccentInk");
        saveBtn.Click += (_, _) =>
        {
            foreach (var kv in getters) ResultValues[kv.Key] = kv.Value();
            DialogResult = true;
        };

        btnRow.Children.Add(cancelBtn);
        btnRow.Children.Add(saveBtn);
        root.Children.Add(btnRow);
        Content = root;

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) DialogResult = false;
        };
    }
}

internal static class BrowserFocusHelper
{
    private const uint ASFW_ANY = unchecked((uint)-1);
    private const int SW_RESTORE = 9;

    private static readonly string[] KnownBrowsers =
    {
        "chrome",
        "msedge",
        "firefox",
        "brave",
        "arc",
        "vivaldi",
        "opera",
        "360chrome",
        "qqbrowser",
    };

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    internal static void AllowAnyForegroundTransfer()
    {
        try { AllowSetForegroundWindow(ASFW_ANY); }
        catch { }
    }

    internal static string ResolveDefaultBrowserProcessName()
    {
        try
        {
            using var choiceKey = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
            var progId = choiceKey?.GetValue("ProgId") as string;
            if (string.IsNullOrWhiteSpace(progId)) return "";

            using var cmdKey = Registry.ClassesRoot.OpenSubKey($@"{progId}\shell\open\command");
            var cmd = (cmdKey?.GetValue(null) as string)?.Trim();
            if (string.IsNullOrWhiteSpace(cmd)) return "";

            string exePath;
            if (cmd.StartsWith('"'))
            {
                var endQuote = cmd.IndexOf('"', 1);
                if (endQuote <= 1) return "";
                exePath = cmd[1..endQuote];
            }
            else
            {
                var space = cmd.IndexOf(' ');
                exePath = space > 0 ? cmd[..space] : cmd;
            }
            return Path.GetFileNameWithoutExtension(exePath).Trim().ToLowerInvariant();
        }
        catch
        {
            return "";
        }
    }

    internal static bool BringBrowserToForegroundIfOwnerActive(Window? ownerWindow)
    {
        if (ownerWindow is null) return false;
        var ownerHwnd = new WindowInteropHelper(ownerWindow).Handle;
        if (ownerHwnd == IntPtr.Zero || GetForegroundWindow() != ownerHwnd) return false;

        var preferred = ResolveDefaultBrowserProcessName();
        var fallbackSet = new HashSet<string>(KnownBrowsers, StringComparer.OrdinalIgnoreCase);
        var pidCache = new Dictionary<uint, string>();
        IntPtr preferredHwnd = IntPtr.Zero;
        IntPtr fallbackHwnd = IntPtr.Zero;

        EnumWindows((hWnd, lParam) =>
        {
            if (hWnd == ownerHwnd || !IsWindowVisible(hWnd) || GetWindowTextLength(hWnd) <= 0)
                return true;

            _ = GetWindowThreadProcessId(hWnd, out var pid);
            if (pid == 0) return true;

            if (!pidCache.TryGetValue(pid, out var procName))
            {
                try
                {
                    using var proc = Process.GetProcessById((int)pid);
                    procName = proc.ProcessName.ToLowerInvariant();
                }
                catch
                {
                    procName = "";
                }
                pidCache[pid] = procName;
            }
            if (string.IsNullOrEmpty(procName)) return true;

            if (!string.IsNullOrEmpty(preferred) &&
                procName.Equals(preferred, StringComparison.OrdinalIgnoreCase))
            {
                preferredHwnd = hWnd;
                return false;
            }
            if (fallbackHwnd == IntPtr.Zero && fallbackSet.Contains(procName))
            {
                fallbackHwnd = hWnd;
            }
            return true;
        }, IntPtr.Zero);

        var target = preferredHwnd != IntPtr.Zero ? preferredHwnd : fallbackHwnd;
        if (target == IntPtr.Zero) return false;
        if (IsIconic(target)) ShowWindow(target, SW_RESTORE);
        return SetForegroundWindow(target);
    }
}
