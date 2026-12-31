using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;

namespace PixelMouse;

internal static class Verification
{
    internal static void Run(Application app,string report)
    {
        try
        {
            TestUpdates();
            TestRules();
            TestHistory();
            TestLandings();
            TestRoute();
            TestLiftAndMask();
            var art = new Artwork();
            TestScene(art);
            TestOverlays(app,art,report+".corner.png");
            var settings = new SettingsWindow(new(),art,_ => { },(_, _) => { },() => { });
            settings.UpdateState("从 GitHub 下载正式版，退出时安装。",false,false);
            settings.Status("下次休息 19:20    ·    下次喝水 19:05");
            RenderSettings(settings,report + ".png");
            settings.Close();
            File.WriteAllText(report,"PASS: official stable release selection, package integrity, path checks, portable replacement and rollback, left-click escape (raw, window, polling), duplicate press suppression, real cursor mask release, native topmost/no-activate/pass-through styles and interactive restoration, single head-only peek and walk, 5s fullscreen confirmation, timeout snooze and mid-reminder transitions, cross-restart shuffle and damaged history, 24 tender replies, velocity and height thresholds, gentle landing and resume, local cursor mask bounds, tap and drag return to the suspended reminder, finished reminders depart, lifting counter-swing, momentum and stationary dropping, bounded landings, snooze and prior timer behavior, 19 varied lift/landing lines, artwork and settings render.");
            app.Shutdown(0);
        }
        catch (Exception error)
        {
            File.WriteAllText(report,error.ToString());
            app.Shutdown(1);
        }
    }

    private static void TestUpdates()
    {
        Require(JsonSerializer.Deserialize<Preferences>("{}")!.AutoUpdate &&
            !JsonSerializer.Deserialize<Preferences>("{\"AutoUpdate\":false}")!.AutoUpdate,"Auto-update preferences.");
        var current = new Version(3,2,1);
        byte[] bytes = [1,2,3];
        string digest = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes));
        GitHubRelease? Read(string number, bool draft = false, bool preview = false, string? url = null, string? hash = null)
        {
            string tag = "zhizhi-break-v" + number;
            string name = $"ZhizhiBreak-v{number}-win-x64.zip";
            return GitHubRelease.Parse(JsonSerializer.Serialize(new
            {
                tag_name = tag, draft, prerelease = preview,
                assets = new[] { new { name, size = bytes.Length, state = "uploaded", digest = hash ?? digest,
                    browser_download_url = url ?? $"https://github.com/jackyzzh0099/zhizhi-break/releases/download/{tag}/{name}" } }
            }),current);
        }
        static void Reject(Action attempt)
        {
            try { attempt(); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Unsafe update accepted.");
        }
        Require(Read("3.2.1") == null && Read("3.2") == null && Read("3.3",draft:true) == null &&
            Read("4.0",preview:true) == null && Read("3.10")?.Version == new Version(3,10,0),"Stable releases only.");
        Reject(() => Read("3.3.0-beta"));
        Reject(() => Read("3.3",url:"https://github.com/other/repo/releases/download/v3.3/file.zip"));
        Reject(() => Read("3.3",hash:""));
        Reject(() => GitHubRelease.AssetRedirect(new Uri("https://release-assets.githubusercontent.com.example.org/")));
        var release = Read("3.2.2")!;
        void CheckBytes(byte[] contents) => release.CopyVerified(new MemoryStream(contents),Stream.Null,
            new Progress<int>(),default).GetAwaiter().GetResult();
        CheckBytes(bytes);
        Reject(() => CheckBytes([1,2,4]));
        Reject(() => CheckBytes([1,2]));
        Reject(() => CheckBytes([1,2,3,4]));

        string root = Directory.CreateTempSubdirectory("PixelMouse-test-").FullName;
        try
        {
            using var zip = new MemoryStream();
            using (var archive = new ZipArchive(zip,ZipArchiveMode.Create,true)) archive.CreateEntry("runtime/../outside");
            Reject(() => PortableUpdate.Extract(zip,root,current));
            string incoming = Path.Combine(root,"incoming"), backup = Path.Combine(root,"backup");
            string[] files = [PortableUpdate.Exe,"PixelMouse.dll","PixelMouse.deps.json","PixelMouse.runtimeconfig.json",
                "使用说明.txt","runtime/test.dll"];
            foreach (string folder in new[] { root,incoming })
            {
                Directory.CreateDirectory(Path.Combine(folder,"runtime"));
                foreach (var name in files) File.WriteAllText(Path.Combine(folder,name),folder);
            }
            File.WriteAllText(Path.Combine(root,"mine.txt"),"keep");
            bool Matches(string value) => files.All(file => File.ReadAllText(Path.Combine(root,file)) == value);
            using (var locked = File.Open(Path.Combine(root,PortableUpdate.Exe),FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                try { PortableUpdate.Replace(root,incoming,backup,() => { }); }
                catch (IOException) { }
            }
            Require(Matches(root),"Locked executable must roll back the runtime and all files.");
            try { PortableUpdate.Replace(root,incoming,backup,() => throw new IOException()); }
            catch (IOException) { }
            Require(Matches(root),"Restore previous package on launch failure.");
            PortableUpdate.Replace(root,incoming,backup,() => { });
            Require(Matches(incoming) && File.ReadAllText(Path.Combine(root,"mine.txt")) == "keep","Portable update.");
        }
        finally { Directory.Delete(root,true); }
    }

    private static void TestScene(Artwork art)
    {
        Require(art.Get("attention_idle").Hits(77,70),"Front-facing attention frame (closed mouth).");
        Require(art.Get("attention_talk").Hits(77,70),"Front-facing attention frame (speaking).");
        Require(art.Get("lift_alert").Hits(77,65) && art.Get("lift_dizzy").Hits(77,65),"Lift and dizzy poses loaded.");
        Require(!art.Get("attention_idle").Hits(2,2),"Transparent corners do not capture clicks.");
        var frame = art.Get("attention_idle");
        var shadowPixels = new byte[frame.Bitmap.PixelWidth*frame.Bitmap.PixelHeight*4];
        frame.Shadow.CopyPixels(shadowPixels,frame.Bitmap.PixelWidth*4,0);
        Require(frame.Shadow.IsFrozen && frame.Alpha.SequenceEqual(
            shadowPixels.Where((_,index) => index%4==3)),"Shadow silhouette retains art alpha.");

        var desktop = System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Cursor.Position).WorkingArea;
        var origin = new Point(desktop.Left + desktop.Width/2,desktop.Top + desktop.Height/3);
        var pointer = origin;
        bool held = false;
        double current = 0;
        System.Windows.Forms.Screen? full = null;
        using var scene = new PetScene(art,key => key == 1 && held,() => current,render:false,pointerPosition:() => pointer,fullScreen:() => full);
        Outcome? completed = null;
        DateTimeOffset? decidedAt = null;
        scene.Finished += (_,result,_,time) => { completed = result; decidedAt = time; };
        void At(double seconds) { current = seconds; scene.Tick(); }
        void Is(PetScene.Phase phase,bool choices = false)
        {
            Require(scene.CurrentPhase == phase,
                $"At {current:F2}s expected {phase}, got {scene.CurrentPhase}.");
            Require(scene.HasChoices == choices,$"At {current:F2}s unexpected choice visibility in {phase}.");
        }
        void Begin()
        {
            current = full == null ? -Artwork.PeekDuration : 0;
            pointer = origin;
            held = false;
            completed = null;
            decidedAt = null;
            scene.Start(Reminder.Break,new(),true,false);
            if (full == null)
            {
                Is(PetScene.Phase.Peek);
                At(-0.6);
                At(0);
                Is(PetScene.Phase.Run);
            }
        }
        void ReachPrompt()
        {
            Begin();
            At(0.91); At(1.30);
            Is(PetScene.Phase.Prompt,true);
        }
        void ReachCarry()
        {
            ReachPrompt();
            At(7.29);
            Is(PetScene.Phase.Prompt,true);
            At(7.31); At(7.97);
            Is(PetScene.Phase.Carry);
        }
        void ReachFinalQuestion()
        {
            ReachCarry();
            At(17.96);
            Is(PetScene.Phase.Carry);
            At(17.99);
            Is(PetScene.Phase.AfterRelease);
            At(19.98);
            Is(PetScene.Phase.AfterRelease);
            At(20.01);
            Is(PetScene.Phase.Ask,true);
        }

        ReachFinalQuestion();
        At(26.00);
        Is(PetScene.Phase.Ask,true);
        At(26.03);
        Is(PetScene.Phase.Wave);
        At(27.71);
        Is(PetScene.Phase.Leave);
        At(45);
        Require(completed==Outcome.Later && decidedAt.HasValue,"No response uses the configured snooze path.");

        ReachFinalQuestion();
        scene.Choose(Outcome.Later);
        Is(PetScene.Phase.Wave);
        scene.Interrupt();
        Require(completed==Outcome.Later && decidedAt.HasValue,"Final postponement remains a snooze even if the animation is interrupted.");

        ReachCarry();
        for(int i=0; i<42 && scene.IsCarrying; i++)
        {
            current=8.10+i*0.007;
            scene.OnMouse(new Native.RawMouse { X = (i/6%2 == 0 ? 1 : -1)*175 });
        }
        Is(PetScene.Phase.Fall);
        double throwTime = current;
        At(throwTime+0.45);
        Is(PetScene.Phase.Fall);
        At(throwTime+1.92);
        Is(PetScene.Phase.Fall);
        At(throwTime+2.01);
        Is(PetScene.Phase.Recover);
        At(throwTime+2.53);
        Is(PetScene.Phase.Ask,true);
        var originalQuestion = scene.CurrentLine;
        scene.PetClicked();
        Require(scene.CurrentInteraction == PetScene.Interaction.Touch && !scene.HasChoices,"Tapping pauses the final question.");
        double clickTime = current;
        At(clickTime+4.29);
        Require(scene.CurrentInteraction == PetScene.Interaction.Touch,"Tap waits briefly.");
        At(clickTime+4.32);
        Is(PetScene.Phase.Ask,true);
        Require(scene.CurrentLine == originalQuestion,"Final question resumes with the same text.");

        Begin();
        scene.PetClicked();
        Require(scene.CurrentInteraction == PetScene.Interaction.Touch,"A running pet reacts to a tap.");
        At(4.32);
        Is(PetScene.Phase.Run);
        // Aim at the head, outside the arrow, on the first carry frame.
        double scale = Native.Scale(System.Windows.Forms.Screen.FromPoint(origin));
        var carry = art.At("carry_hop",0);
        var head = new Point(origin.X-(int)Math.Round(12*scale),
            origin.Y+(int)Math.Round((43+70-carry.AnchorY)*scale));
        ReachCarry();
        pointer = head;
        scene.OnMouse(new Native.RawMouse { Buttons = 4 });
        Require(scene.CurrentInteraction == PetScene.Interaction.Touch,"Right click on the carrying pet still pets it.");
        At(12.30);
        Is(PetScene.Phase.Carry);

        foreach (var source in new[] { "raw", "window", "poll" })
        {
            ReachCarry();
            pointer = head;
            held = true;
            if (source == "raw") scene.OnMouse(new Native.RawMouse { Buttons = 1 });
            else if (source == "window") scene.HandlePointerClick(true);
            else At(current+0.01);
            Is(PetScene.Phase.Fall);
            // Windows can also deliver the same press to the sprite window.
            scene.HandlePointerClick(true);
            At(current+0.25);
            held = false;
            scene.OnMouse(new Native.RawMouse { Buttons = 2 });
            Require(scene.CurrentInteraction == PetScene.Interaction.None,$"{source}: escape must not pet or lift.");
            At(current+2.0);
            Is(PetScene.Phase.Recover);
            At(current+0.51);
            Is(PetScene.Phase.Ask,true);
        }

        ReachCarry();
        pointer = head;
        scene.OnMouse(new Native.RawMouse { Buttons = 1 });
        scene.OnMouse(new Native.RawMouse { Buttons = 2 });
        held = true;
        scene.HandlePointerClick(true);
        At(current+0.20);
        Require(scene.CurrentInteraction==PetScene.Interaction.Lifted,"A new press can lift the falling pet immediately.");

        ReachPrompt();
        var originalPrompt = scene.CurrentLine;
        held = true;
        scene.BeginPetPress(pointer);
        At(1.34);
        held = false;
        scene.OnMouse(new Native.RawMouse { Buttons = 2 });
        Require(scene.CurrentInteraction == PetScene.Interaction.Touch,"A short press without travel is a tap.");
        At(5.65);
        Is(PetScene.Phase.Prompt,true);
        Require(scene.CurrentLine == originalPrompt,"Initial prompt text is kept after a tap.");

        void PickUpAndDrop(bool flick)
        {
            held = true;
            scene.BeginPetPress(pointer);
            for (int i=0;i<8;i++) At(current+0.035);
            Require(scene.CurrentInteraction == PetScene.Interaction.Lifted && !scene.HasChoices,"Holding lifts the pet and pauses the choices.");
            if (flick)
            {
                pointer.X += Math.Min(160,desktop.Width/6);
                At(current+0.025);
            }
            held = false;
            scene.OnMouse(new Native.RawMouse { Buttons = 2 });
            Require(scene.CurrentInteraction == PetScene.Interaction.Dropping,"Release begins the drop.");
            for (int i=0;i<120 && scene.CurrentInteraction == PetScene.Interaction.Dropping;i++) At(current+0.025);
            Require(scene.CurrentInteraction == PetScene.Interaction.Landed,"Drop settles on the desktop.");
            At(current+1.51);
            Require(scene.CurrentInteraction == PetScene.Interaction.Recovering,"Pet gets up after settling.");
            At(current+0.51);
        }
        PickUpAndDrop(true);
        Is(PetScene.Phase.Prompt,true);
        Require(scene.CurrentLine == originalPrompt,"Dragging resumes the same prompt.");

        pointer.Y = desktop.Bottom-18;
        held = true;
        scene.BeginPetPress(pointer);
        At(current+0.24);
        held = false;
        At(current+0.02);
        At(current+0.02);
        Require(scene.CurrentInteraction == PetScene.Interaction.Settling && !scene.HasChoices &&
            scene.CurrentLine != null,"Tender release thanks the user.");
        At(current+0.20);
        At(current+0.38);
        At(current+2.30);
        Is(PetScene.Phase.Prompt,true);
        Require(scene.CurrentLine == originalPrompt,"Soft landing restores original prompt.");
        pointer = origin;
        scene.Choose(Outcome.Later);
        Is(PetScene.Phase.Wave);
        PickUpAndDrop(false);
        Is(PetScene.Phase.Leave);
        At(current+25);
        Require(completed == Outcome.Later,"A finished reminder still leaves and preserves its snooze decision.");
        ReachCarry();
        full = System.Windows.Forms.Screen.FromPoint(origin);
        At(current+0.15);
        Is(PetScene.Phase.Corner);
        At(current+1.5);
        Require(scene.CurrentLine==null && !scene.HasChoices,"Walk in before caption.");
        At(current+0.36);
        At(current+4.99);
        Require(scene.Active && scene.CurrentLine!=null && scene.HasChoices,"Five full seconds after walking.");
        At(current+0.02);
        Require(scene.Active && scene.CurrentLine==null && !scene.HasChoices,"Walk out after caption.");
        At(current+1.11);
        Require(!scene.Active && completed==Outcome.Later && decidedAt.HasValue,"Corner snoozes from the end of the prompt.");
        Begin();
        Is(PetScene.Phase.Corner);
        At(1.86); At(6.87); At(8.0);
        Require(!scene.Active,"Full-screen start timed out.");

        void Grab()
        {
            held = true;
            scene.BeginPetPress(pointer);
            At(current+0.20);
            Require(scene.CurrentInteraction==PetScene.Interaction.Lifted && !scene.HasChoices,
                $"Can grab during {scene.CurrentPhase}.");
        }
        void Drop()
        {
            held = false;
            scene.OnMouse(new Native.RawMouse { Buttons = 2 });
            Require(scene.CurrentInteraction==PetScene.Interaction.Dropping,"Release after re-grab.");
        }
        Begin();
        At(1.86);
        string? cornerLine = scene.CurrentLine;
        At(3.86);
        scene.PetClicked();
        Grab(); Drop(); Grab(); Drop();
        for (int i=0;i<120 && scene.CurrentInteraction==PetScene.Interaction.Dropping;i++) At(current+0.025);
        Require(scene.CurrentInteraction==PetScene.Interaction.Landed,"Re-grab while lying down.");
        Grab(); Drop();
        for (int i=0;i<120 && scene.CurrentInteraction==PetScene.Interaction.Dropping;i++) At(current+0.025);
        At(current+1.51);
        Require(scene.CurrentInteraction==PetScene.Interaction.Recovering,"Re-grab while getting up.");
        Grab();
        pointer.Y = desktop.Bottom-18;
        for (int i=0;i<12;i++) At(current+0.05);
        Drop(); At(current+0.03);
        Require(scene.CurrentInteraction==PetScene.Interaction.Settling,"Re-grab while settling.");
        Grab(); Drop(); At(current+0.03); At(current+2.81);
        Is(PetScene.Phase.Corner,true);
        Require(scene.CurrentLine==cornerLine,"Nested re-grabs restore the exact original corner line.");
        At(current+2.99);
        Is(PetScene.Phase.Corner,true);
        At(current+0.02);
        Is(PetScene.Phase.Corner);
        Grab(); Drop(); At(current+0.03); At(current+2.81);
        Is(PetScene.Phase.Corner);
        At(current+30);
        Require(!scene.Active && completed==Outcome.Later,"Re-grabbing on departure cannot restart a reminder.");
        foreach (double at in new[]{0.35,1.2})
        {
            Begin(); At(at); PickUpAndDrop(false);
            Is(PetScene.Phase.Corner,true);
        }
        full = null;
        ReachCarry();
        scene.OnMouse(new Native.RawMouse { Buttons = 4 });
        At(current+0.85);
        Is(PetScene.Phase.Fall);
        PickUpAndDrop(false);
        Is(PetScene.Phase.Ask,true);
        scene.Choose(Outcome.Completed);
        Is(PetScene.Phase.Thanks);
        PickUpAndDrop(false);
        Is(PetScene.Phase.Leave);
        PickUpAndDrop(false);
        At(current+25);
        Require(completed==Outcome.Completed,"Dragging during thanks and departure preserves completion.");
        ReachPrompt();
        scene.Choose(Outcome.Later);
        full = System.Windows.Forms.Screen.FromPoint(origin);
        At(current+0.2);
        Require(!scene.Active && completed==Outcome.Later,"Entering fullscreen after a choice cannot ask again.");
        var sizes = Enumerable.Range(0,Artwork.PeekFrames).Select(i =>
        {
            var peek = art.Peek(i/24.0);
            Require(!peek.Alpha.Where((a,k) => k/148 < 29 || k/148 > 95).Any(a => a>0),
                "No separate paws above or below the head.");
            return peek.Alpha.Count(a => a>0);
        }).ToArray();
        Require(sizes[0]<sizes[8] && sizes[^1]<sizes[8] &&
            sizes.Take(9).SequenceEqual(sizes.Take(9).Order()) &&
            sizes.Skip(8).SequenceEqual(sizes.Skip(8).OrderDescending()),"One peek only.");
    }

    private static void TestOverlays(Application app,Artwork art,string previewPath)
    {
        double now = 0;
        var screen = System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Cursor.Position);
        System.Windows.Forms.Screen? full = screen;
        using var scene = new PetScene(art,_ => false,() => now,fullScreen:() => full);
        int[] Styles() => app.Windows.OfType<Overlay>().Where(w => w.IsVisible)
            .Select(w => Native.GetWindowLong(new System.Windows.Interop.WindowInteropHelper(w).Handle,-20)).ToArray();
        var config = new Preferences { SnoozeMinutes = 7 };
        var schedule = new ReminderSchedule();
        schedule.Apply(config,null,DateTimeOffset.Now);
        DateTimeOffset? decidedAt = null;
        scene.Finished += (kind,result,preview,at) =>
        {
            Require(!preview && at.HasValue,"Full-screen result has a decision time.");
            decidedAt = at;
            schedule.Finish(kind,result,config,DateTimeOffset.Now,at);
        };
        Button OnlyButton() => app.Windows.OfType<Overlay>().Where(w => w.IsVisible)
            .Select(w => w.Content).OfType<StackPanel>().Single().Children.OfType<Button>().Single();
        scene.Start(Reminder.Water,config,false,true);
        int moves=0, reorderings=0;
        nint Observe(nint hwnd,int message,nint wParam,nint lParam,ref bool handled)
        {
            if (message==0x0046) // WM_WINDOWPOSCHANGING
            {
                int flags = System.Runtime.InteropServices.Marshal.ReadInt32(lParam,2*IntPtr.Size+16);
                if ((flags & 2)==0) moves++;
                if ((flags & 4)==0) reorderings++;
            }
            return 0;
        }
        var layers = app.Windows.OfType<Overlay>().Where(w => w.IsVisible)
            .Select(w => (System.Windows.Interop.HwndSource)PresentationSource.FromVisual(w)!).ToArray();
        foreach (var layer in layers) layer.AddHook(Observe);
        for (int i=0;i<60;i++) { now=0.76+i*0.018; scene.Tick(); }
        foreach (var layer in layers) layer.RemoveHook(Observe);
        Require(layers.Length==2 && moves>=60 && reorderings==0,"Walking moves the pet and shadow without reordering them.");
        now=1.86; scene.Tick();
        var corner = Styles();
        const int topmostNoActivate = 0x08000008;
        Require(corner.Length==4 && corner.All(s => (s & topmostNoActivate)==topmostNoActivate) &&
            corner.Count(s => (s & 32)==0)==2,"Only the pet and corner button receive input without activation.");
        var button = OnlyButton();
        Require(Equals(button.Content,"我现在就喝"),"Single water confirmation.");
        RenderCorner(app,screen,previewPath);
        now += 2;
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(scene.Active && Styles().Length==2 && !scene.HasChoices,"Confirmation dismisses the prompt immediately.");
        now += 1.11; scene.Tick();
        Require(!scene.Active && decidedAt.HasValue && schedule.Due(Reminder.Water)==decidedAt.Value.AddMinutes(config.WaterMinutes),
            "Confirmation starts the normal water interval.");
        scene.Start(Reminder.Water,config,false,false);
        now += 1.86; scene.Tick();
        button = OnlyButton();
        now += 5;
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        scene.Tick();
        Require(scene.Active && Styles().Length==2,"A click at the deadline cannot revive the prompt.");
        now += 1.11; scene.Tick();
        Require(Styles().Length==0,"Corner windows hidden after timeout.");
        Require(decidedAt.HasValue && schedule.IsSnoozed(Reminder.Water) && !schedule.IsSnoozed(Reminder.Break) &&
            schedule.Due(Reminder.Water)==decidedAt.Value.AddMinutes(7),
            "Timeout uses the configured snooze interval.");
        scene.Start(Reminder.Break,config,false,false);
        now += 1.86; scene.Tick();
        Require(Equals(OnlyButton().Content,"我现在就休息"),"Single break confirmation.");
        scene.Stop();
        full = null;
        scene.Start(Reminder.Water,config,true,false,schedule.IsSnoozed(Reminder.Water));
        now += Artwork.PeekDuration+0.01; scene.Tick();
        now += 0.93;
        scene.Tick();
        now += 0.40;
        scene.Tick();
        var active = Styles();
        Require(scene.CurrentLine!.Contains("喝点水") && !scene.CurrentLine.Contains("45"),"No false elapsed time on a follow-up.");
        Require(active.Length==4 && active.All(s => (s & topmostNoActivate)==topmostNoActivate) &&
            active.Count(s => (s & 32)==0)==2,"Only pet and buttons receive pointer input in normal mode.");
        scene.Stop();

        // Enter real carry and escape before the first cursor movement.
        var center = new Point(screen.Bounds.Left+screen.Bounds.Width/2,screen.Bounds.Top+screen.Bounds.Height/2);
        using var real = new PetScene(art,_ => false,() => now,pointerPosition:() => center,fullScreen:() => null);
        real.Start(Reminder.Water,config,true,true);
        foreach (double step in new[] { Artwork.PeekDuration+0.01, 0.93, 0.40, 6.01, 0.65 })
        {
            now += step;
            real.Tick();
        }
        Require(real.IsCarrying && Styles().Length==4,"Real carry shows the local cursor mask.");
        real.OnMouse(new Native.RawMouse { Buttons = 1 });
        real.HandlePointerClick(true);
        real.OnMouse(new Native.RawMouse { Buttons = 2 });
        now += 0.36;
        real.Tick();
        Require(real.CurrentPhase==PetScene.Phase.Fall && real.CurrentInteraction==PetScene.Interaction.None &&
            Styles().Length==2,"Left click in real carry releases the cursor mask on landing.");
    }

    // Render only the app's own four layers, never the contents of the user's desktop.
    private static void RenderCorner(Application app,System.Windows.Forms.Screen screen,string path)
    {
        const int width=210, height=236;
        var image = new DrawingVisual();
        double scale = Native.Scale(screen);
        using (var painter = image.RenderOpen())
        {
            painter.DrawRectangle(Ui.Brush("#EAF0FF"),null,new Rect(0,0,width,height));
            foreach (var w in app.Windows.OfType<Overlay>().Where(w=>w.IsVisible))
            {
                w.UpdateLayout();
                var origin = w.PointToScreen(default);
                var box = new Rect(width+(origin.X-screen.Bounds.Right)/scale,height+(origin.Y-screen.Bounds.Bottom)/scale,w.ActualWidth,w.ActualHeight);
                var brush = new VisualBrush(w) { ViewboxUnits=BrushMappingMode.Absolute, Viewbox=new Rect(0,0,w.ActualWidth,w.ActualHeight) };
                painter.DrawRectangle(brush,null,box);
            }
        }
        var bitmap = new RenderTargetBitmap(width*2,height*2,192,192,PixelFormats.Pbgra32);
        bitmap.Render(image);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    private static void TestLandings()
    {
        var area = new Rectangle(-1920,-100,1920,1080);
        Require(Native.CoversScreen(area,area) && !Native.CoversScreen(new Rectangle(-1920,-100,1920,1032),area),
            "Full-screen coverage excludes ordinary maximized windows.");
        var work = new Rectangle(-1920,-100,1920,1032);
        bool Full(int style,int state,Rectangle w,int ex=0) =>
            Native.Immersive(area,area,w,style,ex,state,area);
        Require(!Full(0x01CF0000,2,area) && !Full(0x01000000,5,area),"Maximized and hidden taskbar.");
        Require(Full(0,5,work) && Full(0x01000000,5,work) && Full(0x01000000,2,area),"Browser and borderless fullscreen.");
        Require(!Full(0,2,work,0x80) && Full(0x00CF0000,3,work),"Overlay exclusion and exclusive D3D.");
        Require(!Native.Immersive(work,area,work,0,0,2,work),"Page video inside working area.");
        foreach (double dpi in new[] { 1.0,1.5,2.0 })
        {
            LiftMotion.Landing Release(int y,int dx,int dy)
            {
                var motion = new LiftMotion();
                motion.Begin(new Point(-900-dx,y-dy),area,dpi);
                motion.Follow(new Point(-900,y),0.025);
                motion.Release();
                return motion.Result;
            }
            Require(Release(709,0,0)==LiftMotion.Landing.Tumble,"High drop.");
            Require(Release(710,0,0)==LiftMotion.Landing.Tender,"Lower quarter includes boundary.");
            Require(Release(960,0,(int)(10*dpi))==LiftMotion.Landing.Soft,"Moderate set-down.");
            Require(Release(960,0,120)==LiftMotion.Landing.Tumble,"Downward throw at floor.");
            Require(Release(780,0,-100)==LiftMotion.Landing.Tumble,"Upward fling.");
            Require(Release(960,150,0)==LiftMotion.Landing.Tumble,"Sideways throw.");
        }
    }

    private static void TestHistory()
    {
        string path = Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".json");
        try
        {
            File.WriteAllText(path,"{broken");
            string[] thanks = new string[25];
            var first = new System.Collections.Generic.HashSet<string>();
            for (int i=0;i<thanks.Length;i++)
            {
                var dialogue = new Dialogue(path);
                thanks[i] = dialogue.GentleLine();
                if (i<17) Require(first.Add(dialogue.First(Reminder.Break,60)),"Repeat on restart.");
                dialogue.Flush();
            }
            Require(thanks.Take(24).Distinct().Count()==24 && thanks[23]!=thanks[24],"Tender shuffle boundary.");
        }
        finally { File.Delete(path); }
    }

    private static void TestLiftAndMask()
    {
        var screen = new Rectangle(-1472,0,1472,1050);
        var center = new Point(-730,350);
        var tiny = CursorVeil.Bounds(center,screen,1.5);
        Require(tiny.Width == 66 && tiny.Height == 66 && tiny.Contains(center), "Cursor mask only covers 44 DIPs.");
        var corner = new Point(screen.Left,screen.Top);
        var edge = CursorVeil.Bounds(corner,screen,2);
        Require(screen.Contains(edge) && edge.Contains(corner) && !edge.Contains(center), "Mask cannot cover the desktop interior from an edge.");

        var motion = new LiftMotion();
        motion.Begin(center,screen,1);
        motion.Follow(new Point(center.X+120,center.Y),0.03);
        Require(motion.Angle > 0,"Rightward pointer movement swings the body left.");
        motion.Follow(new Point(center.X-120,center.Y),0.045);
        Require(motion.Angle < 0,"Leftward pointer movement swings the body right.");
        double releasedX = motion.X;
        motion.Release();
        motion.Fall(0.03);
        Require(motion.X < releasedX,"Momentum carries the released pet in the prior direction.");
        bool landed = false;
        for (int i=0;i<120;i++)
        {
            landed = motion.Fall(0.025);
            Require(motion.X > screen.Left && motion.X < screen.Right && motion.Feet < screen.Bottom,
                "Flight and rebounds stay inside the original screen.");
            if (landed) break;
        }
        Require(landed,"A moving release lands.");
        motion.Begin(center,screen,1);
        motion.Release();
        for (int i=0;i<120;i++)
        {
            landed = motion.Fall(0.025);
            Require(motion.X == center.X,"A stationary release drops vertically.");
            if (landed) break;
        }
        Require(landed,"A stationary release lands.");
    }

    private static void TestRoute()
    {
        var route = new CarryRoute(new Random(7236));
        var screen = new System.Drawing.Rectangle(-1920,-72,1920,1080);
        var bounds = CarryRoute.SafeArea(screen,1.5,true);
        double centerX = (bounds.Left+bounds.Right)/2.0;
        double centerY = (bounds.Top+bounds.Bottom)/2.0;
        bool left = false, right = false, down = false;
        bool lastWasUp = false;
        for (int attempt=0; attempt<30; attempt++)
        {
            double startY = bounds.Bottom;
            route.Begin(centerX,startY,bounds,0);
            var (x,y) = route.Step(centerX,startY,0.05,0.05,96,bounds);
            bool up = y < startY-0.5;
            Require(!up || !lastWasUp,"Consecutive routes near the bottom alternate away from upward starts when feasible.");
            lastWasUp = up;
            left |= x<centerX-0.5;
            right |= x>centerX+0.5;
        }
        for (int attempt=0; attempt<24; attempt++)
        {
            route.Begin(centerX,centerY,bounds,0);
            var (x,y) = route.Step(centerX,centerY,0.05,0.05,96,bounds);
            down |= y>centerY+0.5;
            for(int tick=2; tick<230; tick++)
            {
                (x,y) = route.Step(x,y,0.05,tick*0.05,96,bounds,tick%17 - 8,8);
                Require(x>=bounds.Left && x<=bounds.Right && y>=bounds.Top && y<=bounds.Bottom,
                    "Carry position stays inside the active screen inset.");
            }
        }
        Require(left && right && down,"Left, right and downward carry starts are reachable.");
    }

    private static void TestRules()
    {
        var now = new DateTimeOffset(2026,12,7,10,0,0,TimeSpan.FromHours(8));
        var config = new Preferences { BreakMinutes = 60, WaterMinutes = 45 };
        var schedule = new ReminderSchedule();
        schedule.Apply(config,null,now);
        Require(schedule.Next(now.AddMinutes(44)) is null,"No premature reminders.");
        Require(schedule.Next(now.AddMinutes(45)) == Reminder.Water,"Independent water schedule.");
        schedule.Finish(Reminder.Water,Outcome.Later,config,now.AddMinutes(45).AddSeconds(8),now.AddMinutes(45));
        Require(schedule.Due(Reminder.Water) == now.AddMinutes(55),"Snooze starts when the choice is made, even if the exit animation finishes later.");
        Require(schedule.Next(now.AddMinutes(55))==Reminder.Water && schedule.IsSnoozed(Reminder.Water),"Snoozed reminder returns.");
        schedule.Finish(Reminder.Water,Outcome.Completed,config,now.AddMinutes(55));
        Require(!schedule.IsSnoozed(Reminder.Water) && schedule.Due(Reminder.Water)==now.AddMinutes(100),"Completion clears the follow-up.");
        schedule.Pause(now.AddMinutes(48));
        Require(schedule.Next(now.AddMinutes(70)) is null,"Paused alerts.");
        Require(StartupRegistration.ForExecutable(@"C:\Portable Apps\吱吱小歇.exe") ==
            "\"C:\\Portable Apps\\吱吱小歇.exe\" --tray","Quoted current-user startup command.");

        var shake = new StrongShake();
        for (int i=0; i<24; i++)
            Require(!shake.Add((i/6 % 2 == 0 ? 1 : -1)*19,0,i*0.01,1920),"Mild shaking keeps the carry active.");
        shake.Reset();
        bool released = false;
        for (int i=0; i<30; i++)
            released |= shake.Add(1,(i/6 % 2 == 0 ? 1 : -1)*30,i*0.01,1920);
        Require(released,"Forceful reversals release the pointer.");
        var dialogue = new Dialogue();
        var lines = Enumerable.Range(0,17).Select(_ => dialogue.First(Reminder.Break,60))
            .Concat(Enumerable.Range(0,17).Select(_ => dialogue.First(Reminder.Water,45)))
            .Concat(Enumerable.Range(0,16).Select(_ => dialogue.Urge(Reminder.Break)))
            .Concat(Enumerable.Range(0,16).Select(_ => dialogue.Question(Reminder.Water)))
            .Concat(Enumerable.Range(0,16).Select(_ => dialogue.Farewell(Reminder.Break)))
            .Concat(Enumerable.Range(0,18).Select(_ => dialogue.PettedLine())).ToArray();
        Require(lines.Distinct().Count() == 100 && dialogue.PettedLine() != lines[^1],
            "100 distinct lines; decks shuffle without repeats.");
        var liftLines = Enumerable.Range(0,7).Select(_ => dialogue.LiftLine(false))
            .Concat(Enumerable.Range(0,7).Select(_ => dialogue.LiftLine(true)))
            .Concat(Enumerable.Range(0,5).Select(_ => dialogue.LandedLine())).ToArray();
        Require(liftLines.Distinct().Count() == 19,"Lift, dizzy and landing lines vary without repeats.");
        foreach (Reminder kind in Enum.GetValues<Reminder>())
        {
            bool water = kind==Reminder.Water;
            var cornerLines = Enumerable.Range(0,8).Select(_=>dialogue.Corner(kind)).ToArray();
            Require(cornerLines.Distinct().Count()==8 && cornerLines.All(s=>s.Length<=8 && s.Contains('水')==water),
                "Every corner line is short and matches the action.");
            var replies = Enumerable.Range(0,16).SelectMany(_=>new[]{dialogue.Urge(kind),dialogue.Question(kind),dialogue.Farewell(kind)})
                .Concat(Enumerable.Range(0,3).SelectMany(_=>new[]{dialogue.NoResponse(kind),dialogue.FollowUp(kind)}));
            Require(replies.All(s=>s.Contains(water ? "喝点水" : "休息一下") &&
                !s.Contains("一下一下") && !s.Contains("你的指针")),"Replies match the current reminder in both pointer modes.");
        }
    }

    private static void RenderSettings(Window settings,string path)
    {
        var content = (FrameworkElement)settings.Content;
        var bounds = new System.Windows.Size(514,655);
        content.Measure(bounds);
        content.Arrange(new Rect(bounds));
        content.UpdateLayout();
        var image = new DrawingVisual();
        using (var painter = image.RenderOpen())
        {
            painter.DrawRectangle(settings.Background,null,new Rect(bounds));
            painter.DrawRectangle(new VisualBrush(content) { ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(bounds) },null,new Rect(bounds));
        }
        var bitmap = new RenderTargetBitmap((int)bounds.Width,(int)bounds.Height,96,96,PixelFormats.Pbgra32);
        bitmap.Render(image);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    private static void Require(bool value,string description)
    {
        if (!value) throw new InvalidOperationException(description);
    }
}
