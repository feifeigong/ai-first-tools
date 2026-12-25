using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;

namespace AIFirst.Workspace;

// This host only observes public announcements. Resuming or spending a card is never a news action.
internal static class ResetMonitorHost
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };
    private sealed record Owner(int Pid, string Executable, string Token);
    private sealed record Stop(string Token, string Executable, string Reason);
    private static string Key(string directory) => "Local\\AI_FIRST_RESET_" + ToolRepository.ConfigurationKey(Path.Combine(directory, "monitor"));
    private static string WakeKey(string directory) => "Local\\AI_FIRST_RESET_WAKE_" + ToolRepository.ConfigurationKey(Path.Combine(directory, "monitor"));
    private static string Program => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "AI一手工具工作台.exe"));

    internal static bool IsRunning(string directory)
    {
        try { using var mutex = Mutex.OpenExisting(Key(directory)); return true; }
        catch (WaitHandleCannotBeOpenedException) { return false; }
    }

    internal static async Task EnsureStartedAsync(ResetNewsService service)
    {
        if (!service.Snapshot.Enabled || IsRunning(service.DataDirectory)) return;
        using var process = Process.Start(new ProcessStartInfo(Program, "--reset-monitor")
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = AppContext.BaseDirectory
        }) ?? throw new IOException("重置提醒暂时没有开启，请稍后重试。");
        for (var attempt = 0; attempt < 40; attempt++)
        {
            if (IsRunning(service.DataDirectory)) return;
            if (process.HasExited) break;
            await Task.Delay(100);
        }
        if (!IsRunning(service.DataDirectory)) throw new IOException("重置提醒暂时没有开启，请稍后重试。");
    }

    /// <summary>
    /// 工具箱退出时把监控子进程一起收掉：先写停止请求，等它自己收尾，超时就结束进程。
    /// 否则关掉窗口后任务管理器里会留一个同名进程。
    /// </summary>
    internal static async Task StopAsync(string directory)
    {
        try
        {
            var ownerPath = Path.Combine(directory, "monitor-owner.json");
            if (!File.Exists(ownerPath)) return;
            var owner = JsonSerializer.Deserialize<Owner>(File.ReadAllText(ownerPath), Json);
            if (owner is null) return;
            var stopPath = Path.Combine(directory, "monitor-stop.json");
            File.WriteAllText(stopPath, JsonSerializer.Serialize(new Stop(owner.Token, owner.Executable, "exit"), Json));
            SignalWake(directory);
            for (var attempt = 0; attempt < 120; attempt++)
            {
                if (!IsRunning(directory)) return;
                await Task.Delay(25);
            }
            try
            {
                using var process = Process.GetProcessById(owner.Pid);
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { App.Log(exception); }
    }

    private const string AutostartRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AutostartValueName = "AI First Reset Monitor";

    /// <summary>同步登录自启项，让重置监控在重启后也能继续驻留托盘。</summary>
    internal static void SyncAutostart(bool enabled)
    {
        if (App.IsDevelopmentPreview) return;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AutostartRunKey, writable: true)
                ?? (enabled ? Registry.CurrentUser.CreateSubKey(AutostartRunKey, writable: true) : null);
            if (key is null) return;
            if (enabled && File.Exists(Program))
                key.SetValue(AutostartValueName, $"\"{Program}\" --reset-monitor", RegistryValueKind.String);
            else
                key.DeleteValue(AutostartValueName, throwOnMissingValue: false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException)
        {
            App.Log(ex);
        }
    }

    internal static async Task<int> RunAsync(ResetNewsService service, IAutoResumeControl control,
        Action<ResetNewsItem, Func<Task<bool>>>? show = null, CancellationToken cancellation = default, bool enableTray = false)
    {
        // All awaits return to the WPF dispatcher, the thread that owns this mutex.
        using var mutex = new Mutex(true, Key(service.DataDirectory), out var created);
        if (!created) return 0;
        var owner = new Owner(Environment.ProcessId, Program, Guid.NewGuid().ToString("N"));
        var ownerPath = Path.Combine(service.DataDirectory, "monitor-owner.json");
        ResetNoticeWindow? notice = null;
        Task? refresh = null;
        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        using var wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeKey(service.DataDirectory));
        System.Windows.Forms.NotifyIcon? tray = null;
        System.Windows.Forms.ContextMenuStrip? menu = null;
        System.Drawing.Icon? customIcon = null;
        try
        {
            service.ReadCached();
            if (!service.Snapshot.Enabled) return 0;
            Directory.CreateDirectory(service.DataDirectory);
            WriteOwner(ownerPath, owner);
            if (enableTray && show is null)
            {
                menu = new System.Windows.Forms.ContextMenuStrip();
                menu.Items.Add("打开 AI一手工具箱", null, (_, _) => OpenMainWorkspace());
                menu.Items.Add("立即检查一次", null, (_, _) => _ = service.RefreshAsync(true));
                menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
                menu.Items.Add("暂停后台提醒（本次退出）", null, (_, _) => loopCts.Cancel());

                var iconPath = Path.Combine(AppContext.BaseDirectory, "assets", "ai-first-logo.ico");
                if (File.Exists(iconPath))
                {
                    try { customIcon = new System.Drawing.Icon(iconPath); }
                    catch (Exception ex) when (ex is IOException or ArgumentException or SystemException) { App.Log(ex); }
                }
                tray = new System.Windows.Forms.NotifyIcon
                {
                    Icon = customIcon ?? System.Drawing.SystemIcons.Application,
                    Text = "AI一手工具箱 · 监听 Codex / Gemini 重置",
                    ContextMenuStrip = menu,
                    Visible = true,
                };
                tray.MouseClick += (_, e) =>
                {
                    if (e.Button == System.Windows.Forms.MouseButtons.Left) OpenMainWorkspace();
                };
            }

            while (!loopCts.IsCancellationRequested && !StopRequested(service.DataDirectory, owner.Token, owner.Executable))
            {
                service.ReadCached();
                if (!service.Snapshot.Enabled) break;
                if (tray is not null)
                {
                    var activeForecast = ResetCalendarModel.ActiveForecasts(service.Snapshot.Items, DateTimeOffset.UtcNow).FirstOrDefault();
                    var trayLabel = activeForecast is not null
                        ? $"AI一手 · {activeForecast.PillText}"
                        : "AI一手工具箱 · 监听 Codex / Gemini 重置";
                    if (trayLabel.Length > 63) trayLabel = trayLabel[..63];
                    if (tray.Text != trayLabel) tray.Text = trayLabel;
                }
                if (refresh is null || refresh.IsCompleted)
                {
                    if (refresh is not null) await refresh;
                    refresh = service.RefreshAsync(false);
                }
                if (StopRequested(service.DataDirectory, owner.Token, owner.Executable) || loopCts.IsCancellationRequested) break;
                if (notice is null && service.TryTakeAlert(out var item) && item is not null)
                {
                    if (show is not null) show(item, () => PauseAsync(control));
                    else
                    {
                        try { ThemeManager.Initialize(Path.Combine(App.UserDataRoot, "tools.json")); }
                        catch (Exception themeEx) when (themeEx is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException) { App.Log(themeEx); }
                        notice = new ResetNoticeWindow(item, () => PauseAsync(control))
                        { ShowActivated = false, Topmost = true, WindowStartupLocation = WindowStartupLocation.CenterScreen };
                        notice.Closed += (_, _) => notice = null;
                        notice.Show();
                    }
                }
                await WaitWakeOrDelayAsync(wakeEvent, 2000, loopCts.Token);
            }
            return 0;
        }
        catch (OperationCanceledException) when (loopCts.IsCancellationRequested) { return 0; }
        finally
        {
            if (tray is not null) { tray.Visible = false; tray.Dispose(); }
            menu?.Dispose();
            customIcon?.Dispose();
            try
            {
                service.Dispose();
                if (refresh is not null)
                    try { await refresh; } catch (OperationCanceledException) { }
            }
            finally
            {
                try
                {
                    // An explicit stop operation must finish before its notification closes.
                    if (notice is not null)
                    {
                        while (notice.IsBusy) await Task.Delay(100);
                        notice.Close();
                    }
                }
                finally { DeleteOwner(ownerPath, owner.Token); mutex.ReleaseMutex(); }
            }
        }
    }

    private static long lastOpenTick;

    private static void OpenMainWorkspace()
    {
        var now = Environment.TickCount64;
        var prev = Interlocked.Read(ref lastOpenTick);
        if (now - prev < 1200 || Interlocked.CompareExchange(ref lastOpenTick, now, prev) != prev) return;
        try
        {
            if (!File.Exists(Program)) return;
            using var _ = Process.Start(new ProcessStartInfo(Program)
            {
                UseShellExecute = true,
                WorkingDirectory = AppContext.BaseDirectory,
            });
        }
        catch (Exception ex) { App.Log(ex); }
    }

    internal static async Task<bool> PauseAsync(IAutoResumeControl control)
    {
        var result = await control.ExecuteAsync("credit-off", CancellationToken.None);
        return !result.AutoRedeem && string.IsNullOrEmpty(result.Error);
    }

    internal static bool StopRequested(string directory, string token, string executable)
    {
        var path = Path.Combine(directory, "monitor-stop.json");
        if (!File.Exists(path)) return false;
        try
        {
            if (new FileInfo(path).Length > 4096) return false;
            var stop = JsonSerializer.Deserialize<Stop>(File.ReadAllText(path), Json);
            return stop is not null && stop.Token == token &&
                string.Equals(stop.Executable, executable, StringComparison.OrdinalIgnoreCase) &&
                stop.Reason is "exit" or "update" or "uninstall";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    private static void SignalWake(string directory)
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(WakeKey(directory), out var wake))
            {
                using (wake) wake.Set();
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ObjectDisposedException) { App.Log(ex); }
    }

    private static Task WaitWakeOrDelayAsync(EventWaitHandle wakeEvent, int timeoutMs, CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested) return Task.FromCanceled(cancellation);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        RegisteredWaitHandle? reg = null;
        CancellationTokenRegistration ctr = default;
        reg = ThreadPool.RegisterWaitForSingleObject(
            wakeEvent,
            (_, _) =>
            {
                ctr.Dispose();
                tcs.TrySetResult(true);
            },
            null,
            timeoutMs,
            executeOnlyOnce: true);
        ctr = cancellation.Register(() =>
        {
            reg?.Unregister(null);
            tcs.TrySetCanceled(cancellation);
        });
        return tcs.Task.ContinueWith(
            t => { reg?.Unregister(null); ctr.Dispose(); if (t.IsCanceled) throw new TaskCanceledException(t); },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void WriteOwner(string path, Owner value)
    {
        var temporary = path + "." + value.Token + ".tmp";
        try { File.WriteAllText(temporary, JsonSerializer.Serialize(value, Json)); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void DeleteOwner(string path, string token)
    {
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<Owner>(File.ReadAllText(path), Json)?.Token == token) File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { }
    }
}
