using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Threading;

namespace AIFirst.Workspace;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<ToolDefinition> tools = new();
    private readonly Dictionary<string, ToolSession> sessions = new();
    private readonly HashSet<string> opening = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly DispatcherTimer monitor = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly string? healthReport;
    private ToolWindowHost? host;
    private ToolDefinition? selected;
    private bool released;
    private bool closing;
    private bool allowClose;
    private readonly UpdateClient updates;
    private readonly bool suppressUpdates;
    private readonly bool autoPrepareUpdates;
    private readonly string updateSettings;
    private readonly string? updateConfiguration;
    private readonly string? updateTool;
    private readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly UpdateCheckSchedule updateSchedule = new();
    private readonly Func<DateTimeOffset> updateClock;
    private bool updateFailureShown;
    private CancellationTokenSource? downloading;
    private CancellationTokenSource? backgroundPrepareCts;
    private Task<string>? backgroundPrepareTask;
    private string? backgroundPrepareVersion;
    private UpdateProgressReport? latestBackgroundProgress;
    private bool attachBannerToBackground;
    private UpdateRelease? availableUpdate;
    private string? preparedUpdate;
    private string? preparedVersion;
    private bool checkingUpdates;
    private bool restartingForUpdate;
    private AutoResumePage? autoResumePage;
    private PluginSyncPage? pluginSyncPage;
    private readonly ResetNewsService? resetNews;
    private readonly DispatcherTimer resetTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private bool startingResetMonitor;
    private DateTimeOffset lastResetStartAttempt;
    private bool resetWasEnabled;
    internal string? InitialToolId { get; set; }
    private readonly ReleaseHighlights? releaseHighlights;
    private readonly ReleaseHighlightsState releaseHighlightsState;
    private bool releaseNotesInterrupted;
    private bool releaseNotesOpen;

    public MainWindow(string configuration, string? toolOverride, string? report = null, bool developmentTools = false) : this(configuration, toolOverride, report, developmentTools, new UpdateClient()) { }

    internal MainWindow(string configuration, string? toolOverride, string? report, bool developmentTools, UpdateClient updateClient, Func<DateTimeOffset>? updateClock = null, bool allowSyntheticUpdates = false, bool? autoPrepareUpdates = null)
    {
        updates = updateClient;
        suppressUpdates = App.IsDevelopmentPreview && !allowSyntheticUpdates;
        this.autoPrepareUpdates = autoPrepareUpdates ?? !allowSyntheticUpdates;
        this.updateClock = updateClock ?? (() => DateTimeOffset.UtcNow);
        updateSettings = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configuration))!, "updates");
        updateConfiguration = developmentTools ? configuration : null;
        updateTool = toolOverride;
        InitializeComponent();
        releaseHighlights = ReleaseHighlights.Load(Path.Combine(AppContext.BaseDirectory, "assets", "whats-new.json"), UpdateClient.CurrentVersion);
        releaseHighlightsState = new ReleaseHighlightsState(Path.GetDirectoryName(Path.GetFullPath(configuration))!, UpdateClient.CurrentVersion);
        ReleaseNotesButton.IsEnabled = releaseHighlights is not null;
        PreviewMouseDown += (_, _) => releaseNotesInterrupted = true;
        PreviewKeyDown += (_, _) => releaseNotesInterrupted = true;
        if (toolOverride is null)
        {
            resetNews = new ResetNewsService();
            resetWasEnabled = resetNews.Snapshot.Enabled;
            resetNews.Changed += ResetNewsChanged;
            resetTimer.Tick += (_, _) =>
            {
                resetNews.ReadCached();
                UpdateResetForecastPill(resetNews.Snapshot);
                _ = EnsureResetMonitorAsync();
            };
        }
        VersionText.Text = "v" + UpdateClient.CurrentVersion + (App.IsDevelopmentPreview ? " · 本地预览" : "");
        Icon = BrandAssets.LoadWindowIcon();
        StateChanged += (_, _) => UpdateCaption();
        UpdateCaption();
        healthReport = report;
        Width = Math.Min(Width, SystemParameters.WorkArea.Width - 30);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height - 30);
        ShowLogo(new BrandAssets(configuration).Load());
        UpdateThemeGlyph();
        ThemeManager.Changed += ThemeChanged;
        if (resetNews is not null) UpdateResetForecastPill(resetNews.Snapshot);
        var packageVersion = typeof(App).Assembly.GetName().Version!.ToString(2);
        var bundled = toolOverride ?? Path.Combine(AppContext.BaseDirectory, "tools", "dialog-mover-v" + packageVersion, "对话搬家.exe");
        try
        {
            var available = LoadTools(configuration, developmentTools, toolOverride, bundled, packageVersion);
            foreach (var tool in available) tools.Add(tool);
        }
        catch (Exception exception) when (exception is IOException or System.Text.Json.JsonException or UnauthorizedAccessException or FileFormatException or NotSupportedException or ArgumentException)
        {
            App.Log(exception);
            ShowBlank("工具包暂时无法打开", "请使用完整的发布目录。" + Environment.NewLine + exception.Message, false);
        }
        ToolsList.ItemsSource = tools;
        Loaded += (_, _) =>
        {
            host = new ToolWindowHost();
            HostSlot.Children.Add(host);
            Dispatcher.BeginInvoke(() => ToolsList.SelectedIndex = Math.Max(0, tools.ToList().FindIndex(tool => tool.Id == InitialToolId)), DispatcherPriority.Loaded);
            monitor.Start();
            if (!developmentTools && !App.IsDevelopmentPreview) _ = ShowReleaseNotesAfterOpeningAsync();
            if (resetNews is not null)
            {
                if (!suppressUpdates && !App.IsDevelopmentPreview) ResetMonitorHost.SyncAutostart(resetNews.Snapshot.Enabled);
                resetTimer.Start();
                _ = EnsureResetMonitorAsync();
            }
            if (!suppressUpdates)
            {
                ReadUpdateReceipt();
                _ = CheckAfterOpeningAsync();
                updateTimer.Start();
            }
        };
        monitor.Tick += MonitorSessions;
        updateTimer.Tick += async (_, _) => await CheckUpdatesAsync(false);
        Activated += WakeUpdateCheck;
        Activated += async (_, _) =>
        {
            try
            {
                if (!released && !closing && autoResumePage?.IsVisible == true) await autoResumePage.RefreshAsync();
                if (!released && !closing && pluginSyncPage?.IsVisible == true) await pluginSyncPage.RefreshAsync(silent: true);
            }
            catch (OperationCanceledException) when (released || closing) { }
        };
        NetworkChange.NetworkAvailabilityChanged += NetworkUpdateCheck;
        Microsoft.Win32.SystemEvents.PowerModeChanged += PowerUpdateCheck;
    }

    /// <summary>
    /// 正式包用工具清单，开发预览允许在清单之外追加自定义工具，
    /// 但不能因此丢掉内置页面（续跑与重置）。
    /// </summary>
    private static List<ToolDefinition> LoadTools(string configuration, bool developmentTools, string? toolOverride, string bundled, string packageVersion)
    {
        if (toolOverride is not null) return new ToolRepository(configuration).Load(toolOverride);
        var available = ToolCatalog.Load(AppContext.BaseDirectory, packageVersion);
        if (!developmentTools || !File.Exists(configuration)) return available;
        foreach (var extra in new ToolRepository(configuration).Load(bundled))
        {
            if (available.Any(existing => existing.Id.Equals(extra.Id, StringComparison.OrdinalIgnoreCase))) continue;
            available.Add(extra);
        }
        return available;
    }

    private void ShowLogo(ImageSource? image)
    {
        BrandLogo.Source = image;
        BrandLogo.Visibility = image is null ? Visibility.Collapsed : Visibility.Visible;
        BrandText.Visibility = image is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task ShowReleaseNotesAfterOpeningAsync()
    {
        try { await Task.Delay(650, lifetime.Token); }
        catch (OperationCanceledException) { return; }
        // A single startup opportunity, never a delayed interruption while working.
        if (!closing && !released && IsActive && !releaseNotesInterrupted && downloading is null && releaseHighlightsState.ShouldShow) ShowReleaseNotes();
    }
    private void ReleaseNotesClick(object sender, RoutedEventArgs args) => ShowReleaseNotes();
    private void ShowReleaseNotes()
    {
        if (releaseHighlights is null || closing || released || releaseNotesOpen) return;
        releaseNotesOpen = true;
        try
        {
            var dialog = new WhatsNewWindow(releaseHighlights, () => releaseHighlightsState.Acknowledge()) { Owner = this };
            dialog.Width = Math.Min(536, Math.Max(360, ActualWidth - 24));
            dialog.ShowDialog(); ReleaseNotesButton.Focus();
        }
        finally { releaseNotesOpen = false; }
    }

    private void ResetNewsChanged(ResetNewsSnapshot value)
    {
        if (released || Dispatcher.HasShutdownStarted) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(new Action(() => ResetNewsChanged(value))); return; }
        UpdateResetForecastPill(value);
        if (value.Enabled && !resetWasEnabled) lastResetStartAttempt = default;
        resetWasEnabled = value.Enabled;
        if (!suppressUpdates && !App.IsDevelopmentPreview) ResetMonitorHost.SyncAutostart(value.Enabled);
        if (value.Enabled) _ = EnsureResetMonitorAsync();
        else if (resetNews is not null) _ = ResetMonitorHost.StopAsync(resetNews.DataDirectory);
    }

    private void UpdateResetForecastPill(ResetNewsSnapshot value)
    {
        if (ResetForecastPill is null || ResetForecastPillText is null) return;
        var active = value.Enabled ? ResetCalendarModel.ActiveForecasts(value.Items, DateTimeOffset.UtcNow) : Array.Empty<ActiveResetForecast>();
        if (active.Count == 0)
        {
            ResetForecastPill.Visibility = Visibility.Collapsed;
            return;
        }
        ResetForecastPillText.Text = active[0].PillText;
        ResetForecastPill.ToolTip = $"{active[0].Headline}（{active[0].CountdownText}）· 点击查看详情";
        ResetForecastPill.Visibility = Visibility.Visible;
    }

    private void ResetForecastPillClick(object sender, RoutedEventArgs args)
    {
        var target = tools.FirstOrDefault(tool => tool.NativePage == "auto-resume");
        if (target is null) return;
        ToolsList.SelectedItem = target;
        autoResumePage?.ScrollToTop();
    }

    private async Task EnsureResetMonitorAsync()
    {
        if (released || closing || resetNews is null || !resetNews.Snapshot.Enabled || startingResetMonitor ||
            DateTimeOffset.UtcNow - lastResetStartAttempt < TimeSpan.FromSeconds(30)) return;
        if (ResetMonitorHost.IsRunning(resetNews.DataDirectory)) return;
        startingResetMonitor = true;
        lastResetStartAttempt = DateTimeOffset.UtcNow;
        try { await ResetMonitorHost.EnsureStartedAsync(resetNews); }
        catch (Exception)
        {
            if (!released && !closing) ShowStatus("重置提醒暂时没有开启，稍后会重试。自动续跑仍可正常使用。");
        }
        finally { startingResetMonitor = false; }
    }

    private void ThemeClick(object sender, RoutedEventArgs args)
    {
        try { ThemeManager.Toggle(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            App.Log(exception);
            ShowStatus("外观设置暂未保存，本次仍可正常切换。");
        }
    }

    private void ThemeChanged(bool dark) => UpdateThemeGlyph();

    private void UpdateThemeGlyph()
    {
        if (ThemeMoonPath is null || ThemeSunPath is null) return;
        // 深色时露出太阳（点一下回到浅色），浅色时露出月亮
        ThemeSunPath.Visibility = ThemeManager.IsDark ? Visibility.Visible : Visibility.Collapsed;
        ThemeMoonPath.Visibility = ThemeManager.IsDark ? Visibility.Collapsed : Visibility.Visible;
        if (ThemeButton is null) return;
        var action = ThemeManager.IsDark ? "切换到浅色" : "切换到深色";
        ThemeButton.ToolTip = action;
        System.Windows.Automation.AutomationProperties.SetName(ThemeButton, action);
    }

    internal void ShowStatus(string text)
    {
        FooterStatus.Text = text;
        StatusBanner.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    protected override void OnSourceInitialized(EventArgs args)
    {
        base.OnSourceInitialized(args);
        HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WindowMessage);
    }

    private IntPtr WindowMessage(IntPtr window, int message, IntPtr first, IntPtr second, ref bool handled)
    {
        if (message != 0x0024 || second == IntPtr.Zero) return IntPtr.Zero;
        var monitor = NativeMethods.MonitorFromWindow(window, 2);
        var information = new NativeMethods.MonitorInfo { Size = Marshal.SizeOf<NativeMethods.MonitorInfo>() };
        if (monitor == IntPtr.Zero || !NativeMethods.GetMonitorInfo(monitor, ref information)) return IntPtr.Zero;
        var limits = Marshal.PtrToStructure<NativeMethods.MinMaxInfo>(second);
        NativeMethods.ApplyWorkArea(ref limits, information.Monitor, information.WorkArea);
        var scale = VisualTreeHelper.GetDpi(this);
        limits.MinTrackSize.X = Math.Max(limits.MinTrackSize.X, (int)Math.Ceiling(MinWidth * scale.DpiScaleX));
        limits.MinTrackSize.Y = Math.Max(limits.MinTrackSize.Y, (int)Math.Ceiling(MinHeight * scale.DpiScaleY));
        Marshal.StructureToPtr(limits, second, false);
        handled = true;
        return IntPtr.Zero;
    }

    private async void SelectedToolChanged(object sender, SelectionChangedEventArgs args)
    {
        if (ToolsList.SelectedItem is not ToolDefinition tool || host is null || released || closing) return;
        if (selected is not null && sessions.ContainsKey(selected.Id)) selected.Status = "已打开";
        selected = tool;
        ShowStatus("");
        NativeSlot.Visibility = Visibility.Collapsed;
        if (tool.NativePage is "auto-resume" or "plugin-sync")
        {
            host.Use(null);
            HostSlot.Visibility = BlankState.Visibility = LoadingView.Visibility = Visibility.Collapsed;
            if (tool.NativePage == "auto-resume")
            {
                if (pluginSyncPage is not null) pluginSyncPage.Visibility = Visibility.Collapsed;
                if (autoResumePage is null)
                {
                    autoResumePage = resetNews is null ? new AutoResumePage() : new AutoResumePage(resetNews);
                    NativeSlot.Children.Add(autoResumePage);
                }
                autoResumePage.Visibility = Visibility.Visible;
                NativeSlot.Visibility = Visibility.Visible;
                tool.Status = "使用中";
                await autoResumePage.RefreshAsync();
                return;
            }
            if (autoResumePage is not null) autoResumePage.Visibility = Visibility.Collapsed;
            if (pluginSyncPage is null)
            {
                pluginSyncPage = new PluginSyncPage();
                NativeSlot.Children.Add(pluginSyncPage);
            }
            pluginSyncPage.Visibility = Visibility.Visible;
            NativeSlot.Visibility = Visibility.Visible;
            tool.Status = "使用中";
            await pluginSyncPage.RefreshAsync();
            return;
        }
        BlankIcon.Source = tool.Icon;
        if (sessions.TryGetValue(tool.Id, out var existing) && !existing.Process.HasExited && existing.Window != IntPtr.Zero)
        {
            Present(tool, existing);
            return;
        }
        host.Use(null);
        ShowBlank(tool.Name, "正在准备，很快就好…", false);
        await OpenToolAsync(tool);
    }

    private void Present(ToolDefinition tool, ToolSession session)
    {
        NativeSlot.Visibility = Visibility.Collapsed;
        if (session.UseSeparateWindow)
        {
            host?.Use(null);
            session.OpenManagedWindow(new WindowInteropHelper(this).Handle);
            ShowBlank(tool.Name + "已打开", "直接使用弹出的窗口就好。下次点左边的名字，会回到这个窗口。", true);
            RetryButton.Content = "继续使用";
            tool.Status = "已打开";
            return;
        }
        try
        {
            HostSlot.Visibility = Visibility.Visible;
            host!.Use(session);
            BlankState.Visibility = Visibility.Collapsed;
            LoadingView.Visibility = Visibility.Collapsed;
            tool.Status = "使用中";
            ScheduleHealth(tool, session);
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            App.Log(exception);
            host?.Use(null);
            session.UseSeparateWindow = true;
            Present(tool, session);
        }
    }

    internal async Task OpenToolAsync(ToolDefinition tool, Action<Exception>? logFailure = null)
    {
        if (opening.Contains(tool.Id) || closing || released) return;
        opening.Add(tool.Id);
        try
        {
            if (!sessions.TryGetValue(tool.Id, out var session) || session.Process.HasExited)
            {
                if (session is not null) { sessions.Remove(tool.Id); session.Dispose(); }
                tool.Status = "正在打开…";
                session = new ToolSession(tool);
                sessions.Add(tool.Id, session);
            }
            if (session.Window == IntPtr.Zero) await session.FindWindowAsync(lifetime.Token);
            if (released) return;
            var keepForeground = IsActive || NativeMethods.GetForegroundWindow() == session.Window;
            session.ManageTaskbar(new WindowInteropHelper(this).Handle);
            tool.Status = "已打开";
            if (selected?.Id == tool.Id && !closing)
            {
                Present(tool, session);
                if (keepForeground && session.Attached) NativeMethods.SetForegroundWindow(new WindowInteropHelper(this).Handle);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is IOException or InvalidDataException or Win32Exception or InvalidOperationException
            or TimeoutException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            (logFailure ?? App.Log)(exception);
            WriteHealth(tool, null, exception.Message);
            tool.Status = "没打开";
            if (selected?.Id == tool.Id && !closing) ShowBlank(tool.Name + "还没打开", exception.Message, true);
        }
        finally { opening.Remove(tool.Id); }
    }

    private void ScheduleHealth(ToolDefinition tool, ToolSession session)
    {
        if (healthReport is null) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!released && !closing && selected?.Id == tool.Id && sessions.TryGetValue(tool.Id, out var active) && active == session) WriteHealth(tool, session, null);
        }, DispatcherPriority.ContextIdle);
    }

    private void WriteHealth(ToolDefinition tool, ToolSession? session, string? error)
    {
        if (healthReport is null || !tool.BuiltIn) return;
        try
        {
            var bounds = new NativeMethods.Rectangle();
            if (session is not null) NativeMethods.GetWindowRect(session.Window, out bounds);
            var parent = session is null ? IntPtr.Zero : NativeMethods.GetParent(session.Window);
            NativeMethods.GetWindowThreadProcessId(parent, out var parentProcess);
            var data = new { ready = error is null && session?.Attached == true && parentProcess == Environment.ProcessId, tool = tool.Id, executable = tool.Executable, attached = session?.Attached == true, startupWasHidden = session?.StartupWasHidden, hostProcess = Environment.ProcessId, toolProcess = session?.Process.Id, width = bounds.Right - bounds.Left, height = bounds.Bottom - bounds.Top, error };
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(healthReport))!);
            File.WriteAllText(healthReport, System.Text.Json.JsonSerializer.Serialize(data, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { App.Log(exception); }
    }

    private void ShowBlank(string title, string description, bool retry)
    {
        NativeSlot.Visibility = Visibility.Collapsed;
        HostSlot.Visibility = Visibility.Collapsed;
        BlankState.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
        LoadingView.Visibility = retry ? Visibility.Collapsed : Visibility.Visible;
        BlankTitle.Text = title;
        BlankDescription.Text = description;
        RetryButton.Content = "再试一次";
        RetryButton.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void RetryClick(object sender, RoutedEventArgs args)
    {
        if (selected is not null) await OpenToolAsync(selected);
    }

    private void MonitorSessions(object? sender, EventArgs args)
    {
        if (closing) return;
        foreach (var entry in sessions.ToList())
        {
            if (opening.Contains(entry.Key) || !entry.Value.Process.HasExited) continue;
            ForgetSession(entry.Key, entry.Value);
        }
    }

    private void ForgetSession(string id, ToolSession session)
    {
        if (host?.Session == session) host.Use(null);
        sessions.Remove(id);
        session.Definition.Status = "点击使用";
        session.Dispose();
        if (selected?.Id == id) ShowBlank(selected.Name + "已关闭", "想继续用，点下面的按钮就好。", true);
    }

    public void ReleaseTools()
    {
        if (released) return;
        released = true;
        autoResumePage?.Dispose();
        pluginSyncPage?.Dispose();
        resetTimer.Stop();
        if (resetNews is not null) { resetNews.Changed -= ResetNewsChanged; resetNews.Dispose(); }
        lifetime.Cancel();
        monitor.Stop();
        updateTimer.Stop();
        NetworkChange.NetworkAvailabilityChanged -= NetworkUpdateCheck;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= PowerUpdateCheck;
        downloading?.Cancel();
        backgroundPrepareCts?.Cancel();
        updates.Dispose();
        host?.Use(null);
        foreach (var session in sessions.Values)
        {
            try { session.Dispose(); }
            catch (Win32Exception exception) { App.Log(exception); }
        }
        sessions.Clear();
    }

    private async void OnClosing(object? sender, CancelEventArgs args)
    {
        if (allowClose) { ReleaseTools(); return; }
        args.Cancel = true;
        if (closing) return;
        closing = true;
        ToolsList.IsEnabled = false;
        // 先让窗口消失，收尾在后台完成；否则用户会盯着一个正在重绘的空窗口看几秒
        Hide();
        ShowStatus(restartingForUpdate ? "正在保存并关闭工具，随后自动更新…" : "正在关闭，请稍等…");
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            // 重启更新时并行停掉重置监控（事件信号唤醒约 25 ms），不和关闭子工具串行叠加耗时
            Task? parallelMonitorStop = null;
            if (resetNews is not null && (restartingForUpdate || !resetNews.Snapshot.Enabled))
                parallelMonitorStop = ResetMonitorHost.StopAsync(resetNews.DataDirectory);
            while (autoResumePage?.IsBusy == true) await Task.Delay(25);
            while (opening.Count > 0) await Task.Delay(25);
            foreach (var entry in sessions.ToList().OrderByDescending(item => item.Key == selected?.Id))
            {
                var session = entry.Value;
                if (session.Process.HasExited) { ForgetSession(entry.Key, session); continue; }
                selected = session.Definition;
                ToolsList.SelectedItem = selected;
                BlankIcon.Source = selected.Icon;
                if (session.Window != IntPtr.Zero) Present(selected, session);
                if (!await session.TryCloseAsync())
                {
                    // 工具还有活没干完，把窗口还原并说明原因
                    Show();
                    Present(selected, session);
                    ShowStatus(selected.Name + "还有事情没结束，完成后再点 × 关闭。");
                    if (restartingForUpdate)
                    {
                        restartingForUpdate = false;
                        RestoreUpdateEntry("暂不更新", "请先完成工具里的任务，再点顶栏的更新按钮。不会强制停止搬运。");
                    }
                    return;
                }
                ForgetSession(entry.Key, session);
            }
            if (restartingForUpdate && preparedUpdate is not null) await UpdateRunner.StartAsync(preparedUpdate);
            if (parallelMonitorStop is not null)
            {
                await parallelMonitorStop;
            }
            else if (resetNews is not null)
            {
                try
                {
                    if (!suppressUpdates && !App.IsDevelopmentPreview) ResetMonitorHost.SyncAutostart(true);
                    await ResetMonitorHost.EnsureStartedAsync(resetNews);
                }
                catch (Exception ex) { App.Log(ex); }
            }
            allowClose = true;
            Close();
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException or TimeoutException)
        {
            App.Log(exception);
            Show();
            ShowStatus("暂时没关好。先处理工具里的提示，再点 ×。");
            if (restartingForUpdate)
            {
                restartingForUpdate = false;
                RestoreUpdateEntry("更新没有启动", "当前版本可以继续使用，稍后再点一次顶栏的「↑ 更新」。");
            }
        }
        finally
        {
            closing = false;
            restartingForUpdate = false;
            if (!released) ToolsList.IsEnabled = true;
            // 万一走了没覆盖到的异常分支，别把窗口留在隐藏状态
            if (!allowClose && !IsVisible && !restartingForUpdate) Show();
        }
    }

    private async Task CheckAfterOpeningAsync()
    {
        try { await Task.Delay(3000, lifetime.Token); await CheckUpdatesAsync(false); }
        catch (OperationCanceledException) { }
        // Cache housekeeping must not delay or prevent the startup request.
        try { await Task.Run(UpdateRunner.CleanupCompletedJobs, lifetime.Token); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OperationCanceledException) { if (!released) App.Log(exception); }
    }

    private void WakeUpdateCheck(object? sender, EventArgs args)
    {
        if (IsLoaded && !released && updateSchedule.IsDue(updateClock(), wake: true)) _ = CheckUpdatesAsync(false, true);
    }

    private void NetworkUpdateCheck(object? sender, NetworkAvailabilityEventArgs args)
    {
        if (args.IsAvailable && !released) Dispatcher.BeginInvoke(() => WakeUpdateCheck(null, EventArgs.Empty));
    }

    private void PowerUpdateCheck(object sender, Microsoft.Win32.PowerModeChangedEventArgs args)
    {
        if (args.Mode == Microsoft.Win32.PowerModes.Resume && !released) Dispatcher.BeginInvoke(() => WakeUpdateCheck(null, EventArgs.Empty));
    }

    private async void CheckUpdateClick(object sender, RoutedEventArgs args)
    {
        if (downloading is not null) return;
        // 顶栏胶囊是唯一的更新入口：点一下直接开始下载，不再要求二次确认
        if (availableUpdate is not null) { await StartUpdateAsync(); return; }
        await CheckUpdatesAsync(true);
    }

    internal async Task CheckUpdatesAsync(bool manual, bool wake = false)
    {
        if (suppressUpdates)
        {
            if (manual) ShowStatus("这是本地开发预览，验收后再发布更新。");
            return;
        }
        if (released || closing || checkingUpdates || downloading is not null) return;
        if (!manual && !updateSchedule.IsDue(updateClock(), wake)) return;
        var timestamp = Path.Combine(updateSettings, "checked-at.txt");
        updateSchedule.Started(updateClock());
        checkingUpdates = true;
        CheckUpdateButton.IsEnabled = false;
        UpdatePillButton.IsEnabled = false;
        UpdatePillButton.ToolTip = "正在检查最新版本…";
        CheckUpdateButton.Content = "检查中…";
        try
        {
            availableUpdate = await updates.CheckAsync(lifetime.Token);
            updateSchedule.Succeeded(updateClock());
            if (availableUpdate?.Version != preparedVersion)
            {
                preparedUpdate = null;
                preparedVersion = null;
            }
            if (released || closing) return;
            CheckUpdateButton.ToolTip = "已自动检查 · " + DateTime.Now.ToString("HH:mm");
            if (updateFailureShown && UpdateTitle.Text == "暂时连不上更新服务") UpdateBanner.Visibility = Visibility.Collapsed;
            updateFailureShown = false;
            if (availableUpdate is null)
            {
                if (UpdateTitle.Text.StartsWith("发现新版本", StringComparison.Ordinal)) UpdateBanner.Visibility = Visibility.Collapsed;
                // 悄悄检查到「已经是最新」时不打扰；只有用户主动检查才回一句话
                if (manual) ShowUpdateMessage("已是最新版本 · v" + UpdateClient.CurrentVersion, "以后发布新工具或新版本，顶栏会自动静默准备并露出更新按钮。", "知道了");
            }
            else
            {
                if (preparedUpdate is null)
                {
                    var reused = UpdateRunner.TryReusePreparedJob(AppContext.BaseDirectory, availableUpdate.Version, updateConfiguration, updateTool);
                    if (reused is not null)
                    {
                        preparedUpdate = reused;
                        preparedVersion = availableUpdate.Version;
                    }
                    else if (autoPrepareUpdates)
                    {
                        StartBackgroundPrepare(availableUpdate);
                    }
                }
                // 和大厂 Agent 一致：自动检查不弹出底部横条打扰，悄悄在后台准备好，顶栏切换成「↻ 重启更新」。
                if (manual)
                {
                    var ready = preparedUpdate is not null && preparedVersion == availableUpdate.Version;
                    ShowUpdateMessage(
                        ready ? "新版本 v" + availableUpdate.Version + " 已就绪" : "发现新版本 v" + availableUpdate.Version,
                        ready ? "点顶栏的「↻ 重启更新」立即重启生效，原来的对话与设置保留。" : "正在后台静默准备，点顶栏的更新按钮即可立即升级。",
                        "知道了");
                }
            }
            try
            {
                Directory.CreateDirectory(updateSettings);
                File.WriteAllText(Path.Combine(updateSettings, "latest-release.json"), System.Text.Json.JsonSerializer.Serialize(availableUpdate, UpdatePackage.Json));
                File.WriteAllText(timestamp, DateTimeOffset.UtcNow.ToString("O"));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { App.Log(exception); }
        }
        catch (Exception exception)
        {
            var limited = exception is HttpRequestException http && (http.StatusCode == System.Net.HttpStatusCode.Forbidden || (int?)http.StatusCode == 429);
            updateSchedule.Failed(updateClock(), limited);
            if (!released && !lifetime.IsCancellationRequested)
            {
                CheckUpdateButton.ToolTip = "暂时连不上更新服务，将自动重试";
                if (manual || !updateFailureShown && availableUpdate is null)
                    ShowUpdateMessage("暂时连不上更新服务", limited ? "检查次数暂时达到上限，将在一小时后自动重试。" : "将自动重试，恢复连接后会主动提示新版本。可以继续使用。", "知道了");
                updateFailureShown = true;
            }
            if (!released && exception is not OperationCanceledException) App.Log(exception);
        }
        finally
        {
            checkingUpdates = false;
            if (!released)
            {
                CheckUpdateButton.IsEnabled = true;
                UpdatePillButton.IsEnabled = true;
                CheckUpdateButton.Visibility = Visibility.Collapsed;
                RefreshUpdatePill();
            }
        }
    }

    internal Task? BackgroundPrepareTask => backgroundPrepareTask;

    private void RefreshUpdatePill()
    {
        if (released) return;
        if (availableUpdate is null || downloading is not null || attachBannerToBackground)
        {
            UpdatePillButton.Visibility = Visibility.Collapsed;
            return;
        }
        var ready = preparedUpdate is not null && preparedVersion == availableUpdate.Version;
        if (ready)
        {
            UpdatePillText.Text = "↻ 重启更新";
            UpdatePillButton.ToolTip = "v" + availableUpdate.Version + " 已准备就绪 · 点一下立即重启生效";
        }
        else
        {
            UpdatePillText.Text = "↑ 更新";
            var preparing = backgroundPrepareTask is { IsCompleted: false } && backgroundPrepareVersion == availableUpdate.Version;
            UpdatePillButton.ToolTip = preparing
                ? "v" + availableUpdate.Version + " 正在后台准备 · 点一下查看进度"
                : "v" + availableUpdate.Version + " 可用 · 点一下自动下载并重新打开";
        }
        UpdatePillButton.Visibility = Visibility.Visible;
    }

    private void ApplyProgressToBanner(string version, UpdateProgressReport report)
    {
        UpdateProgress.IsIndeterminate = report.IsIndeterminate;
        if (!report.IsIndeterminate) UpdateProgress.Value = Math.Clamp(report.Percent, 0, 100);
        if (report.TotalBytes > 0)
        {
            var speedText = RemoteZipDelta.FormatSpeed(report.DownloadedBytes, report.TotalBytes, report.BytesPerSecond);
            UpdateTitle.Text = string.IsNullOrEmpty(speedText)
                ? $"正在下载 v{version} · {Math.Floor(report.Percent)}%"
                : $"正在下载 v{version} · {Math.Floor(report.Percent)}%（{speedText}）";
        }
        else if (!string.IsNullOrEmpty(report.Phase))
        {
            UpdateTitle.Text = report.Phase;
        }
        else
        {
            UpdateTitle.Text = $"正在准备 v{version} · {Math.Floor(report.Percent)}%";
        }
    }

    private void StartBackgroundPrepare(UpdateRelease release)
    {
        if (released || closing || !autoPrepareUpdates) return;
        if (preparedUpdate is not null && preparedVersion == release.Version) return;
        if (backgroundPrepareTask is { IsCompleted: false } && backgroundPrepareVersion == release.Version) return;

        backgroundPrepareCts?.Cancel();
        backgroundPrepareCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        backgroundPrepareCts = cts;
        backgroundPrepareVersion = release.Version;
        latestBackgroundProgress = new UpdateProgressReport(0, "正在后台准备 v" + release.Version + "…");

        var progress = new Progress<UpdateProgressReport>(report =>
        {
            if (released || cts.IsCancellationRequested || backgroundPrepareCts != cts) return;
            latestBackgroundProgress = report;
            if (attachBannerToBackground) ApplyProgressToBanner(release.Version, report);
        });

        var task = UpdateRunner.PrepareAsync(updates, release, progress, cts.Token, updateConfiguration, updateTool);
        backgroundPrepareTask = task;
        _ = ObserveBackgroundPrepareAsync(task, cts, release.Version);
    }

    private async Task ObserveBackgroundPrepareAsync(Task<string> task, CancellationTokenSource cts, string version)
    {
        try
        {
            var job = await task;
            if (released || cts.IsCancellationRequested || backgroundPrepareCts != cts) return;
            if (availableUpdate?.Version == version)
            {
                preparedUpdate = job;
                preparedVersion = version;
                RefreshUpdatePill();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            if (!released) App.Log(exception);
        }
        finally
        {
            if (backgroundPrepareCts == cts && !attachBannerToBackground)
            {
                backgroundPrepareTask = null;
                backgroundPrepareVersion = null;
                if (!released) RefreshUpdatePill();
            }
        }
    }

    private void ShowUpdateMessage(string title, string description, string dismiss)
    {
        UpdateTitle.Text = title;
        UpdateDescription.Text = description;
        UpdateProgress.Visibility = Visibility.Collapsed;
        UpdateActionButton.Content = dismiss;
        UpdateActionButton.IsEnabled = true;
        UpdateBanner.Visibility = Visibility.Visible;
    }

    private void UpdateActionClick(object sender, RoutedEventArgs args)
    {
        if (downloading is not null) { downloading.Cancel(); return; }
        UpdateBanner.Visibility = Visibility.Collapsed;
    }

    // 顶栏胶囊点下来后：若后台已静默准备好则 0 等待立即重启；若正在后台下载则无缝接管进度；否则立刻前台差量下载。
    internal async Task StartUpdateAsync()
    {
        var target = availableUpdate;
        if (target is null || downloading is not null || closing || released) return;
        if (preparedUpdate is not null && preparedVersion == target.Version)
        {
            restartingForUpdate = true;
            Close();
            return;
        }

        // 无缝接管正在进行的后台预下载，避免取消重下浪费流量与时间
        if (backgroundPrepareTask is { IsCompleted: false } inFlight && backgroundPrepareCts is { } bgCts && backgroundPrepareVersion == target.Version)
        {
            attachBannerToBackground = true;
            downloading = bgCts;
            CheckUpdateButton.IsEnabled = false;
            UpdatePillButton.IsEnabled = false;
            UpdatePillButton.Visibility = Visibility.Collapsed;
            UpdateDescription.Text = "差量下载完成后自动重启生效，原来的对话与设置保留。";
            UpdateActionButton.Content = "取消";
            UpdateActionButton.IsEnabled = true;
            UpdateProgress.Visibility = Visibility.Visible;
            ApplyProgressToBanner(target.Version, latestBackgroundProgress ?? new UpdateProgressReport(0, "正在准备 v" + target.Version + "…"));
            UpdateBanner.Visibility = Visibility.Visible;
            try
            {
                preparedUpdate = await inFlight;
                preparedVersion = target.Version;
                if (released || closing) return;
                bgCts.Token.ThrowIfCancellationRequested();
                UpdateActionButton.IsEnabled = false;
                restartingForUpdate = true;
                Close();
                return;
            }
            catch (OperationCanceledException) { if (!released) RestoreUpdateEntry("已取消下载", "当前版本可以继续使用。随时点顶栏的更新按钮重新开始。"); return; }
            catch (Exception exception)
            {
                App.Log(exception);
                if (!released) RestoreUpdateEntry("更新没有开始", exception is InvalidDataException ? exception.Message + " 当前版本可以继续使用。" : "请检查网络、磁盘空间和文件权限后，再点一次顶栏的更新按钮。当前版本仍可使用。");
                return;
            }
            finally
            {
                attachBannerToBackground = false;
                downloading = null;
                if (backgroundPrepareCts == bgCts)
                {
                    backgroundPrepareTask = null;
                    backgroundPrepareVersion = null;
                }
                if (!released)
                {
                    CheckUpdateButton.IsEnabled = true;
                    UpdatePillButton.IsEnabled = true;
                    RefreshUpdatePill();
                }
            }
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        downloading = cancellation;
        CheckUpdateButton.IsEnabled = false;
        UpdatePillButton.IsEnabled = false;
        // 胶囊让位给进度条：同一时刻只留一个更新相关的界面，避免两个入口同时出现
        UpdatePillButton.Visibility = Visibility.Collapsed;
        UpdateTitle.Text = "正在下载 v" + target.Version;
        UpdateDescription.Text = "下载时可以继续使用。装好会自动重新打开，原来的对话与设置保留。";
        UpdateActionButton.Content = "取消";
        UpdateActionButton.IsEnabled = true;
        UpdateProgress.Visibility = Visibility.Visible;
        UpdateProgress.IsIndeterminate = false;
        UpdateProgress.Value = 0;
        UpdateBanner.Visibility = Visibility.Visible;
        try
        {
            var progress = new Progress<UpdateProgressReport>(report =>
            {
                if (released || cancellation.IsCancellationRequested || downloading != cancellation) return;
                ApplyProgressToBanner(target.Version, report);
            });
            preparedUpdate = await UpdateRunner.PrepareAsync(updates, target, progress, cancellation.Token, updateConfiguration, updateTool);
            preparedVersion = target.Version;
            if (released) return;
            if (closing) return;
            cancellation.Token.ThrowIfCancellationRequested();
            UpdateActionButton.IsEnabled = false;
            restartingForUpdate = true;
            Close();
        }
        catch (OperationCanceledException) { if (!released) RestoreUpdateEntry("已取消下载", "当前版本可以继续使用。随时点顶栏的「↑ 更新」重新开始。"); }
        catch (Exception exception)
        {
            App.Log(exception);
            if (!released) RestoreUpdateEntry("更新没有开始", exception is InvalidDataException ? exception.Message + " 当前版本可以继续使用。" : "请检查网络、磁盘空间和文件权限后，再点一次顶栏的「↑ 更新」。当前版本仍可使用。");
        }
        finally
        {
            downloading = null;
            if (!released)
            {
                CheckUpdateButton.IsEnabled = true;
                UpdatePillButton.IsEnabled = true;
                RefreshUpdatePill();
            }
        }
    }

    // 下载没走完就把入口还给顶栏：底部只留一句说明，不再出现第二个「下载并更新」按钮
    private void RestoreUpdateEntry(string title, string description)
    {
        ShowUpdateMessage(title, description, "知道了");
        RefreshUpdatePill();
    }

    private void ReadUpdateReceipt()
    {
        var path = UpdateRunner.ReceiptPath(AppContext.BaseDirectory);
        if (!File.Exists(path)) return;
        try
        {
            using var receipt = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            if (receipt.RootElement.GetProperty("success").GetBoolean() && receipt.RootElement.GetProperty("version").GetString() == UpdateClient.CurrentVersion)
                ShowUpdateMessage("已更新到 v" + UpdateClient.CurrentVersion, "全部工具已就绪，原来的对话与设置保留。", "知道了");
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException) { App.Log(exception); }
    }

    private void UpdateCaption()
    {
        MaximizeGlyph.Data = WindowCaption.MaximizeGeometry(WindowState);
        var action = WindowCaption.MaximizeAction(WindowState);
        MaximizeButton.ToolTip = action;
        System.Windows.Automation.AutomationProperties.SetName(MaximizeButton, action);
    }

    private void MinimizeClick(object sender, RoutedEventArgs args) => WindowState = WindowState.Minimized;
    private void MaximizeClick(object sender, RoutedEventArgs args) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void WindowCloseClick(object sender, RoutedEventArgs args) => Close();
}
