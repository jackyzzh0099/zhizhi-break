using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace PixelMouse;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--apply-update", var pid, "restart" or "exit"])
            return PortableUpdate.Apply(pid,args[2] == "restart");
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (args is ["--self-test", var report])
        {
            app.Startup += (_, _) => Verification.Run(app,report);
            return app.Run();
        }
        using var singleton = new Mutex(true,@"Local\PixelMouse.Tray.1",out bool first);
        using var activateSignal = new EventWaitHandle(false,EventResetMode.AutoReset,@"Local\PixelMouse.Tray.Show.1");
        if (!first)
        {
            if (!args.Contains("--tray")) activateSignal.Set();
            return 0;
        }
        TrayHost? host = null;
        RegisteredWaitHandle? signalHandler = null;
        app.Startup += (_, _) =>
        {
            host = new TrayHost(app,args.Contains("--tray"));
            signalHandler = ThreadPool.RegisterWaitForSingleObject(activateSignal,
                (_, _) => app.Dispatcher.BeginInvoke(new Action(host.OpenSettings)),null,Timeout.Infinite,false);
            if (!args.Contains("--tray")) host.OpenSettings();
        };
        app.Exit += (_, _) =>
        {
            signalHandler?.Unregister(null);
            host?.Dispose();
        };
        return app.Run();
    }
}

internal sealed class TrayHost : IDisposable
{
    private readonly Application app;
    private readonly Artwork art = new();
    private readonly ReminderSchedule schedule = new();
    private readonly PetScene scene;
    private readonly HwndSource input;
    private readonly bool rawMouseAvailable;
    private readonly Forms.NotifyIcon tray;
    private readonly Forms.ToolStripMenuItem pause;
    private readonly Forms.ToolStripMenuItem updateItem = new("检查更新");
    private readonly DispatcherTimer heartbeat = new();
    private readonly Icon icon;
    private Preferences preferences = PreferenceFile.Read() with { StartWithWindows = StartupRegistration.Enabled() };
    private SettingsWindow? settings;
    private bool locked;
    private bool suspended;
    private readonly DateTimeOffset started = DateTimeOffset.UtcNow;
    private DateTimeOffset nextCheck = DateTimeOffset.UtcNow.AddSeconds(10);
    private bool quietStartup;
    private CancellationTokenSource? checking;
    private (FileStream Zip, Version Version)? package;
    private bool installing;
    private string updateText = "从 GitHub 下载正式版，退出时安装。";

    internal TrayHost(Application app, bool quietStartup)
    {
        this.app = app;
        this.quietStartup = quietStartup;
        scene = new PetScene(art,dialogue:new Dialogue(PreferenceFile.DialoguePath));
        scene.Finished += Finished;
        schedule.Apply(preferences,null,DateTimeOffset.Now);
        input = new HwndSource(new HwndSourceParameters("PixelMouse Input") { ParentWindow = new nint(-3) });
        input.AddHook(ReadInput);
        rawMouseAvailable = Native.EnableMouseInput(input.Handle);

        using var stream = Artwork.Resource("mouse.ico");
        using var embedded = new Icon(stream);
        icon = (Icon)embedded.Clone();
        var menu = new Forms.ContextMenuStrip { ShowImageMargin = false };
        menu.Items.Add("打开设置",null,(_, _) => OpenSettings());
        menu.Items.Add("预览休息提醒",null,(_, _) => Preview(Reminder.Break,false));
        menu.Items.Add("预览喝水提醒",null,(_, _) => Preview(Reminder.Water,false));
        menu.Items.Add(new Forms.ToolStripSeparator());
        pause = new Forms.ToolStripMenuItem("暂停 30 分钟",null,(_, _) => TogglePause());
        menu.Items.Add(pause);
        menu.Items.Add(new Forms.ToolStripSeparator());
        updateItem.Click += (_, _) => { OpenSettings(); UpdateAction(); };
        menu.Items.Add(updateItem);
        menu.Items.Add("退出",null,(_, _) => ExitOrInstall(false));
        tray = new Forms.NotifyIcon { Text = "吱吱小歇", Icon = icon, ContextMenuStrip = menu, Visible = true };
        tray.DoubleClick += (_, _) => OpenSettings();
        heartbeat.Interval = TimeSpan.FromMilliseconds(400);
        heartbeat.Tick += (_, _) => Maintain();
        heartbeat.Start();
        SystemEvents.SessionSwitch += SessionChanged;
        SystemEvents.PowerModeChanged += PowerChanged;
        SystemEvents.DisplaySettingsChanged += DisplayChanged;
        if (PortableUpdate.Supported && PortableUpdate.CleanPrevious())
        {
            nextCheck = DateTimeOffset.UtcNow.AddHours(12);
            updateText = "上次安装失败，请检查文件权限后重试。";
        }
        else if (!preferences.AutoUpdate) updateText = "自动更新已关闭，可手动检查。";
    }

    internal void OpenSettings()
    {
        if (installing) return;
        quietStartup = false;
        if (settings is null)
        {
            settings = new SettingsWindow(preferences,art,Save,Preview,UpdateAction);
            settings.Closed += (_, _) => settings = null;
        }
        UpdateStatus(updateText);
        RefreshStatus(DateTimeOffset.Now);
        if (!settings.IsVisible) settings.Show();
        if (settings.WindowState == WindowState.Minimized) settings.WindowState = WindowState.Normal;
        settings.Activate();
    }

    private void Save(Preferences updated)
    {
        try
        {
            PreferenceFile.Save(updated);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            settings?.Message("保存失败。请检查当前 Windows 用户是否可以写入本地配置目录。",true);
            return;
        }

        var previous = preferences;
        if (previous.RealCursor && !updated.RealCursor) scene.Interrupt();
        schedule.Apply(updated,previous,DateTimeOffset.Now);
        preferences = updated with { StartWithWindows = previous.StartWithWindows };
        if (previous.AutoUpdate != updated.AutoUpdate)
        {
            checking?.Cancel();
            package?.Zip.Dispose();
            package = null;
            nextCheck = DateTimeOffset.UtcNow;
            UpdateStatus(updated.AutoUpdate ? "即将检查 GitHub 正式版。" : "自动更新已关闭，可手动检查。");
        }
        try
        {
            if (updated.StartWithWindows || previous.StartWithWindows)
                StartupRegistration.Set(updated.StartWithWindows);
            preferences = updated;
            settings?.Message("设置已保存。",false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            settings?.Message("提醒设置已保存。开机自启动未能更新，请确认程序文件夹的路径长度及 Windows 权限。",true);
        }
        RefreshStatus(DateTimeOffset.Now);
    }

    private void Preview(Reminder kind, bool real)
    {
        if (locked || suspended)
        {
            settings?.Message("解锁或唤醒后即可预览。",true);
            return;
        }
        if (real && !rawMouseAvailable)
        {
            settings?.Message("当前设备的鼠标输入不可用，真抢预览已取消。",true);
            return;
        }
        if (scene.Active) scene.Interrupt();
        scene.Start(kind,preferences,true,real);
    }

    private void Maintain()
    {
        if (installing) return;
        var now = DateTimeOffset.Now;
        if (preferences.AutoUpdate && !locked && !suspended && now >= nextCheck && package is null && checking is null)
            _ = CheckForUpdate(false);
        if (!locked && !suspended && !scene.Active && schedule.Next(now) is { } due)
            scene.Start(due,preferences,false,preferences.RealCursor && rawMouseAvailable,schedule.IsSnoozed(due));
        RefreshStatus(now);
    }

    private void UpdateStatus(string text)
    {
        updateText = text;
        bool busy = checking != null || installing;
        updateItem.Text = package != null ? "重启更新" : "检查更新";
        updateItem.Enabled = !busy;
        settings?.UpdateState(text,busy,package != null);
    }

    private void UpdateAction()
    {
        if (checking != null || installing) return;
        if (package == null) _ = CheckForUpdate(true);
        else if (settings != null && MessageBox.Show(settings,"更新会重启吱吱，未保存的设置将丢失。现在继续吗？",
            "吱吱小歇",MessageBoxButton.OKCancel,MessageBoxImage.Question) == MessageBoxResult.OK)
            ExitOrInstall(true);
    }

    private async Task CheckForUpdate(bool manual)
    {
        using var request = new CancellationTokenSource();
        checking = request;
        nextCheck = DateTimeOffset.UtcNow.AddHours(12);
        UpdateStatus("正在检查 GitHub 正式版…");
        try
        {
            var release = await GitHubRelease.Check(request.Token);
            if (request.IsCancellationRequested) return;
            if (release == null) { UpdateStatus($"当前 v{GitHubRelease.Current}，暂无新版本。"); return; }
            if (!PortableUpdate.Supported) { UpdateStatus($"发现 v{release.Version}，请使用官方便携包更新。"); return; }
            var progress = new Progress<int>(percent =>
            {
                if (checking == request && !request.IsCancellationRequested)
                    UpdateStatus($"正在下载 v{release.Version} · {percent}%");
            });
            UpdateStatus($"正在下载 v{release.Version}…");
            var zip = await release.Fetch(progress,request.Token);
            if (request.IsCancellationRequested) { zip.Dispose(); return; }
            package = (zip,release.Version);
            UpdateStatus(preferences.AutoUpdate ? $"v{release.Version} 已就绪，退出时安装。" : $"v{release.Version} 已就绪，可重启安装。");
        }
        catch (GitHubLimit limit)
        {
            if (!request.IsCancellationRequested)
            {
                nextCheck = limit.RetryAt > DateTimeOffset.UtcNow ? limit.RetryAt : DateTimeOffset.UtcNow.AddMinutes(1);
                UpdateStatus(preferences.AutoUpdate ? $"GitHub 限流，{nextCheck.ToLocalTime():HH:mm} 自动重试。" : "GitHub 限流，请稍后重试。");
            }
        }
        catch (Exception error)
        {
            if (!request.IsCancellationRequested)
            {
                nextCheck = DateTimeOffset.UtcNow.AddHours(1);
                UpdateStatus(error switch
                {
                    InvalidDataException => error.Message,
                    UnauthorizedAccessException or IOException => "无法保存更新，请检查磁盘空间和权限。",
                    _ => "无法获取更新，请稍后重试。"
                });
            }
        }
        finally
        {
            checking = null;
            UpdateStatus(updateText);
        }
        if (!manual && package != null && quietStartup && !scene.Active && !locked && !suspended &&
            DateTimeOffset.Now >= schedule.PauseUntil &&
            DateTimeOffset.UtcNow - started < TimeSpan.FromMinutes(2) && Native.FullScreenMonitor() == null)
            ExitOrInstall(true);
    }

    private async void ExitOrInstall(bool restart)
    {
        if (installing) return;
        if (package is not { } pending || (!restart && !preferences.AutoUpdate)) { app.Shutdown(); return; }
        installing = true;
        scene.Interrupt();
        if (settings != null) settings.IsEnabled = false;
        tray.ContextMenuStrip!.Enabled = false;
        UpdateStatus("正在准备安装，请稍候…");
        try
        {
            await PortableUpdate.Prepare(pending.Zip,pending.Version,restart);
        }
        catch (Exception)
        {
            installing = false;
            pending.Zip.Dispose();
            package = null;
            tray.ContextMenuStrip!.Enabled = true;
            if (settings != null) settings.IsEnabled = true;
            UpdateStatus("未能安装，请检查目录权限和磁盘空间。");
            if (restart) return;
        }
        app.Shutdown();
    }

    private void RefreshStatus(DateTimeOffset now)
    {
        bool paused = now < schedule.PauseUntil;
        if (pause is not null) pause.Text = paused ? "恢复提醒" : "暂停 30 分钟";
        if (settings is null) return;
        if (paused)
        {
            settings.Status($"暂停至 {schedule.PauseUntil:HH:mm}");
            return;
        }
        string Count(Reminder kind) => schedule.Due(kind) is { } time ? time.ToString("HH:mm") : "已关闭";
        settings.Status($"下次休息 {Count(Reminder.Break)}    ·    下次喝水 {Count(Reminder.Water)}");
    }

    private void TogglePause()
    {
        var now = DateTimeOffset.Now;
        if (now < schedule.PauseUntil) schedule.Unpause(preferences,now);
        else
        {
            scene.Interrupt();
            schedule.Pause(now);
        }
        RefreshStatus(now);
    }

    private void Finished(Reminder kind, Outcome result, bool preview, DateTimeOffset? decisionTime)
    {
        if (!preview)
            schedule.Finish(kind,result,preferences,DateTimeOffset.Now,decisionTime);
    }

    private nint ReadInput(nint hwnd,int message,nint wParam,nint lParam,ref bool handled)
    {
        if (scene.Active && message == Native.InputMessage && Native.TryReadMouse(lParam,out var mouse))
            scene.OnMouse(mouse);
        return 0;
    }

    private void SessionChanged(object sender, SessionSwitchEventArgs args) => app.Dispatcher.InvokeAsync(() =>
    {
        if (args.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff)
        {
            locked = true;
            scene.Interrupt();
        }
        else if (args.Reason == SessionSwitchReason.SessionUnlock)
        {
            locked = false;
            schedule.ResumeDevice(preferences,DateTimeOffset.Now);
        }
    });

    private void PowerChanged(object sender, PowerModeChangedEventArgs args) => app.Dispatcher.InvokeAsync(() =>
    {
        if (args.Mode == PowerModes.Suspend) { suspended = true; scene.Interrupt(); }
        if (args.Mode == PowerModes.Resume) { suspended = false; scene.Interrupt(); schedule.ResumeDevice(preferences,DateTimeOffset.Now); }
    });

    private void DisplayChanged(object? sender,EventArgs args) =>
        app.Dispatcher.InvokeAsync(scene.Interrupt);

    public void Dispose()
    {
        heartbeat.Stop();
        checking?.Cancel();
        package?.Zip.Dispose();
        SystemEvents.SessionSwitch -= SessionChanged;
        SystemEvents.PowerModeChanged -= PowerChanged;
        SystemEvents.DisplaySettingsChanged -= DisplayChanged;
        tray.Visible = false;
        tray.ContextMenuStrip?.Dispose();
        tray.Dispose();
        icon.Dispose();
        input.RemoveHook(ReadInput);
        input.Dispose();
        scene.Dispose();
    }
}
