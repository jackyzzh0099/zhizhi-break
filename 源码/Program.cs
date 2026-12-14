using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security;
using System.Threading;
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
            host = new TrayHost(app);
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
    private readonly DispatcherTimer heartbeat = new();
    private readonly Icon icon;
    private Preferences preferences = PreferenceFile.Read() with { StartWithWindows = StartupRegistration.Enabled() };
    private SettingsWindow? settings;
    private bool locked;
    private bool suspended;

    internal TrayHost(Application app)
    {
        this.app = app;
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
        menu.Items.Add("退出",null,(_, _) => app.Shutdown());
        tray = new Forms.NotifyIcon { Text = "吱吱小歇", Icon = icon, ContextMenuStrip = menu, Visible = true };
        tray.DoubleClick += (_, _) => OpenSettings();
        heartbeat.Interval = TimeSpan.FromMilliseconds(400);
        heartbeat.Tick += (_, _) => Maintain();
        heartbeat.Start();
        SystemEvents.SessionSwitch += SessionChanged;
        SystemEvents.PowerModeChanged += PowerChanged;
        SystemEvents.DisplaySettingsChanged += DisplayChanged;
    }

    internal void OpenSettings()
    {
        if (settings is null)
        {
            settings = new SettingsWindow(preferences,art,Save,Preview);
            settings.Closed += (_, _) => settings = null;
        }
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
        var now = DateTimeOffset.Now;
        if (!locked && !suspended && !scene.Active && schedule.Next(now) is { } due)
            scene.Start(due,preferences,false,preferences.RealCursor && rawMouseAvailable);
        RefreshStatus(now);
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
            schedule.Finish(kind,result == Outcome.Later ? preferences.SnoozeMinutes : preferences.Minutes(kind),
                DateTimeOffset.Now,decisionTime);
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
