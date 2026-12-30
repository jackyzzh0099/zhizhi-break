using System;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace PixelMouse;

internal enum Outcome { Completed, Later, Interrupted }

internal sealed class PetScene : IDisposable
{
    internal enum Phase { Peek, Corner, Run, Brake, Prompt, Reach, Carry, Fall, Recover, AfterRelease, Ask, Wave, Leave, Thanks }
    internal enum Interaction { None, Pressed, Touch, Lifted, Dropping, Settling, Landed, Recovering }
    private const double PeekSeconds = Artwork.PeekDuration, WalkSeconds = 1.1, CornerSeconds = 5;
    private double? cornerLeaveAt;
    private const double ResponseWindow = 6;
    private const double CarrySeconds = 10;
    private const double LandingAt = 0.35;
    private const double RestOnGround = 1.5;
    private const double QuietAfterCarry = 2;
    private readonly DispatcherTimer timer = new(DispatcherPriority.Input);
    private readonly Stopwatch clock = new();
    private readonly StrongShake shake = new();
    private readonly CarryRoute route = new(Random.Shared);
    private readonly LiftMotion lift = new();
    private readonly Artwork art;
    private readonly DeskVisuals visual;
    private readonly CursorVeil cursorVeil;
    private readonly Dialogue dialogue;
    private readonly Func<Forms.Screen?> fullScreen;
    private Rectangle monitor;
    private double nextScreenCheck;
    private readonly Func<int,bool> keyPressed;
    private readonly Func<double> time;
    private readonly Func<Point> pointerPosition;
    private Rectangle area;
    private RectangleF carryBounds;
    private Reminder kind;
    private Preferences settings = new();
    private Phase phase;
    private Interaction interaction;
    private DeskVisuals.Speech? pausedSpeech;
    private Point pressPoint;
    private double pausedAt, interactionAt, lastLiftLine;
    private (Outcome Choice,DateTimeOffset At)? decision;
    private double scale, x, y, entered, last, fromX, fromY, targetX, targetY;
    private double cursorX, cursorY;
    private double lastClick;
    private bool escapePressHeld;
    private int exitDirection;
    private Point lastCursor;
    private bool preview, wantsReal, movingCursor, previousEscape, previousClick, followUp;
    internal event Action<Reminder,Outcome,bool,DateTimeOffset?>? Finished;
    internal bool Active => timer.IsEnabled;
    internal bool IsCarrying => Active && phase == Phase.Carry && interaction == Interaction.None;
    internal Phase CurrentPhase => phase;
    internal Interaction CurrentInteraction => interaction;
    internal bool HasChoices => visual.HasChoices;
    internal string? CurrentLine => visual.CurrentSpeech.Text;

    internal PetScene(Artwork art,Func<int,bool>? keyPressed = null,Func<double>? elapsedSeconds = null,bool render = true,
        Func<Point>? pointerPosition = null,Func<Forms.Screen?>? fullScreen = null,Dialogue? dialogue = null)
    {
        this.art = art;
        this.dialogue = dialogue ?? new Dialogue();
        this.fullScreen = fullScreen ?? Native.FullScreenMonitor;
        this.keyPressed = keyPressed ?? Native.Pressed;
        time = elapsedSeconds ?? (() => clock.Elapsed.TotalSeconds);
        this.pointerPosition = pointerPosition ?? (() => Forms.Cursor.Position);
        visual = new DeskVisuals(HandlePointerClick,render);
        cursorVeil = new CursorVeil(HandlePointerClick);
        timer.Interval = TimeSpan.FromMilliseconds(13);
        timer.Tick += (_, _) => Tick();
    }

    internal void Start(Reminder kind, Preferences preferences, bool preview, bool real, bool followUp = false)
    {
        Stop();
        this.kind = kind;
        this.settings = preferences;
        this.preview = preview;
        this.followUp = followUp;
        wantsReal = real;
        decision = null;
        Point pointer = pointerPosition();
        Forms.Screen screen = Forms.Screen.FromPoint(pointer);
        scale = Native.Scale(screen);
        area = screen.WorkingArea;
        monitor = screen.Bounds;
        targetX = Math.Clamp(pointer.X - 47 * scale, area.Left + 50 * scale, Math.Max(area.Left + 50 * scale, area.Right - 55 * scale));
        targetY = LimitY(pointer.Y + 58 * scale);
        x = fromX = area.Left - 76 * scale;
        y = targetY;
        fromY = y;
        lastClick = double.NegativeInfinity;
        clock.Restart();
        last = time();
        nextScreenCheck = last+0.10;
        if (fullScreen() is { } full) StartCorner(full);
        else Enter(Phase.Peek);
        timer.Start();
    }

    private void StartCorner(Forms.Screen screen)
    {
        ReleasePointer();
        interaction = Interaction.None;
        pausedSpeech = null;
        monitor = area = screen.Bounds;
        scale = Native.Scale(screen);
        x = area.Right-27*scale;
        y = area.Bottom-24*scale;
        cornerLeaveAt = null;
        Enter(Phase.Corner);
        DrawCorner(entered);
    }

    private void DrawCorner(double now)
    {
        double elapsed = now-entered;
        if (cornerLeaveAt is null)
        {
            if (elapsed < PeekSeconds)
            {
                visual.Place(art.Peek(elapsed),x,y,scale,area,true);
                return;
            }
            double walk = elapsed-PeekSeconds;
            x = Mix(area.Right+18*scale,area.Right-76*scale,Math.Min(1,walk/WalkSeconds));
            if (walk < WalkSeconds)
            {
                visual.Place(art.At("walk",walk),x,y,scale,area,true);
                return;
            }
            ShowCornerPrompt(now);
        }
        double leave = now-cornerLeaveAt.Value;
        if (leave < 0)
        {
            visual.Place(art.At("talk",leave+CornerSeconds),x,y,scale,area,true);
            return;
        }
        if (!decision.HasValue)
        {
            decision = (Outcome.Later,DateTimeOffset.Now);
            visual.Caption(null);
        }
        bool left = x < area.Left + area.Width/2.0;
        double edge = left ? area.Left-60*scale : area.Right+60*scale;
        double duration = Math.Max(WalkSeconds,Math.Abs(edge-x)/(230*scale));
        if (leave >= duration) { Finish(Outcome.Later); return; }
        visual.Place(art.At("walk",leave),Mix(x,edge,leave/duration),y,scale,area,left);
    }

    [System.Diagnostics.CodeAnalysis.MemberNotNull(nameof(cornerLeaveAt))]
    private void ShowCornerPrompt(double now)
    {
        string confirm = kind == Reminder.Water ? "我现在就喝" : "我现在就休息";
        visual.Caption(dialogue.Corner(kind),(confirm,ConfirmCorner));
        cornerLeaveAt = now+CornerSeconds;
    }

    private void ConfirmCorner()
    {
        double now = time();
        if (!Active || phase != Phase.Corner || interaction != Interaction.None ||
            decision.HasValue || cornerLeaveAt is not double deadline || now >= deadline) return;
        decision = (Outcome.Completed,DateTimeOffset.Now);
        cornerLeaveAt = now;
        visual.Caption(null);
    }

    internal void OnMouse(Native.RawMouse mouse)
    {
        if ((mouse.Buttons & 0x0002) != 0) escapePressHeld = false;
        if ((mouse.Buttons & 0x0002) != 0 && interaction is (Interaction.Pressed or Interaction.Lifted))
        {
            ReleasePetPress();
            return;
        }
        if (!IsCarrying) return;
        if ((mouse.Buttons & 0x155) != 0)
        {
            HandlePointerClick((mouse.Buttons & 1) != 0);
            return;
        }
        if ((mouse.Flags & 1) == 0 && shake.Add(mouse.X,mouse.Y,time(),area.Width))
            EscapeCarry();
    }

    internal void Stop()
    {
        timer.Stop();
        escapePressHeld = false;
        interaction = Interaction.None;
        pausedSpeech = null;
        ReleasePointer();
        visual.Hide();
    }

    internal void Interrupt()
    {
        if (Active) Finish(phase == Phase.Corner ? Outcome.Later : Outcome.Interrupted);
    }

    internal void Tick()
    {
        if (!Active) return;
        if (escapePressHeld && !keyPressed(0x01)) escapePressHeld = false;
        double now = time();
        double elapsed = now - entered;
        double dt = Math.Min(0.055, now - last);
        last = now;
        if (interaction != Interaction.None)
        {
            TickInteraction(now,dt);
            return;
        }
        if (phase == Phase.Corner)
        {
            DrawCorner(now);
            return;
        }
        if (movingCursor || cursorVeil.Active || (phase == Phase.Reach && elapsed >= 0.64) || now >= nextScreenCheck)
        {
            nextScreenCheck = now+0.10;
            if (fullScreen() is { } full)
            {
                if (decision.HasValue) Finish(Outcome.Interrupted);
                else StartCorner(full);
                return;
            }
        }
        switch (phase)
        {
            case Phase.Peek:
                x = area.Left+27*scale;
                if (elapsed < PeekSeconds)
                {
                    visual.Place(art.Peek(elapsed),x,y,scale,area,false);
                    return;
                }
                x = fromX = area.Left-18*scale;
                Enter(Phase.Run);
                break;
            case Phase.Run:
                Slide(elapsed / 0.9);
                if (elapsed >= 0.9) Enter(Phase.Brake);
                break;
            case Phase.Brake:
                if (elapsed >= 0.38) Enter(Phase.Prompt);
                break;
            case Phase.Prompt:
                if (elapsed >= ResponseWindow) Enter(Phase.Reach);
                break;
            case Phase.Reach:
                Slide(elapsed / 0.64);
                if (elapsed >= 0.64) Enter(Phase.Carry);
                break;
            case Phase.Carry:
                UpdateCarry(now,elapsed,dt);
                break;
            case Phase.Fall:
                x = Mix(fromX, targetX, Math.Min(1,elapsed / 0.55));
                if (elapsed >= LandingAt) RevealCursor();
                else if (cursorVeil.Active) cursorVeil.Cover(pointerPosition());
                if (elapsed >= 0.49+RestOnGround) Enter(Phase.Recover);
                break;
            case Phase.Recover:
                if (elapsed >= 0.5) Enter(Phase.Ask);
                break;
            case Phase.AfterRelease:
                if (elapsed >= QuietAfterCarry) Enter(Phase.Ask);
                break;
            case Phase.Ask:
                if (elapsed >= ResponseWindow)
                {
                    decision = (Outcome.Later,DateTimeOffset.Now);
                    Enter(Phase.Wave,unanswered:true);
                }
                break;
            case Phase.Wave:
                if (elapsed >= 1.65) Enter(Phase.Leave);
                break;
            case Phase.Thanks:
                if (elapsed >= 1.25) Enter(Phase.Leave);
                break;
            case Phase.Leave:
                x = fromX + exitDirection * elapsed * Math.Max(75 * scale, area.Width * 0.095);
                if (x > area.Right + 78 * scale || x < area.Left - 78 * scale)
                {
                    Finish(Outcome.Later);
                    return;
                }
                break;
        }

        string clip = phase switch
        {
            Phase.Run => "run", Phase.Brake => "brake", Phase.Prompt => "talk", Phase.Reach => "grab",
            Phase.Carry => "carry_hop", Phase.Ask => "plead",
            Phase.AfterRelease => "idle",
            Phase.Wave => "farewell", Phase.Thanks => "agree", _ => "walk"
        };
        double phaseTime = now-entered;
        var frame = phase switch
        {
            Phase.Fall => art.At("fall",Math.Min(phaseTime,0.90)),
            Phase.Recover => art.Get("sit_up"),
            _ => art.At(clip,phaseTime)
        };
        if (movingCursor && frame.GripTip is { } tip)
        {
            x = cursorX + (Artwork.AnchorX - tip.X) * scale;
            y = cursorY + (frame.AnchorY - tip.Y) * scale;
        }
        visual.Place(frame,x,y,scale,area,phase == Phase.Leave && exitDirection < 0);
    }

    private void Enter(Phase next,bool unanswered = false)
    {
        phase = next;
        entered = time();
        string confirm = kind == Reminder.Break ? "好，这就去休息" : "好，这就去喝水";
        switch (phase)
        {
            case Phase.Prompt:
                visual.Caption(followUp ? dialogue.FollowUp(kind) : dialogue.First(kind,settings.Minutes(kind)),(confirm,() => Choose(Outcome.Completed)),
                    ("稍后提醒",() => Choose(Outcome.Later)));
                break;
            case Phase.Reach:
                Point pointer = pointerPosition();
                fromX = x; fromY = y;
                targetX = Math.Clamp(pointer.X - 12 * scale, area.Left + 40 * scale, Math.Max(area.Left + 40 * scale,area.Right - 50 * scale));
                targetY = LimitY(pointer.Y + 43 * scale);
                visual.Caption(null);
                break;
            case Phase.Carry:
                shake.Reset();
                previousEscape = keyPressed(0x1B);
                previousClick = MouseDown();
                lastCursor = pointerPosition();
                movingCursor = wantsReal && !previousClick && !previousEscape &&
                    area.Contains(lastCursor) && Math.Abs(lastCursor.X - (x + 12 * scale)) < 100 * scale &&
                    Math.Abs(lastCursor.Y - (y - 43 * scale)) < 95 * scale;
                carryBounds = CarryRoute.SafeArea(area,scale,movingCursor);
                if (movingCursor)
                {
                    (cursorX,cursorY) = CarryRoute.Clamp(lastCursor.X,lastCursor.Y,carryBounds);
                    route.Begin(cursorX,cursorY,carryBounds,entered);
                    cursorVeil.Cover(lastCursor);
                    visual.SetCursorMask(true);
                }
                else
                {
                    (x,y) = CarryRoute.Clamp(x,y,carryBounds);
                    route.Begin(x,y,carryBounds,entered);
                }
                visual.Caption(dialogue.Urge(kind));
                break;
            case Phase.Fall:
                fromX = x;
                targetX = Math.Clamp(x - 47 * scale,area.Left + 50 * scale,Math.Max(area.Left + 50 * scale,area.Right - 55 * scale));
                visual.Caption(null);
                break;
            case Phase.Ask:
                RevealCursor();
                visual.Caption(dialogue.Question(kind),(confirm,() => Choose(Outcome.Completed)),
                    ("真的，再忙一会儿",() => Choose(Outcome.Later)));
                break;
            case Phase.Wave:
                visual.Caption(unanswered ? dialogue.NoResponse(kind) : dialogue.Farewell(kind));
                break;
            case Phase.Thanks:
                visual.Caption(dialogue.Accepted(kind));
                break;
            case Phase.Leave:
                fromX = x;
                exitDirection = x < area.Left + area.Width / 2.0 ? -1 : 1;
                visual.Caption(null);
                break;
            default:
                visual.Caption(null);
                break;
        }
    }

    private void UpdateCarry(double now, double elapsed, double dt)
    {
        bool escape = keyPressed(0x1B), click = MouseDown();
        if (escape && !previousEscape)
        {
            EscapeCarry();
            return;
        }
        if (click && !previousClick)
        {
            HandlePointerClick(keyPressed(0x01));
            if (!IsCarrying) return;
        }
        previousEscape = escape;
        previousClick = click;
        if (elapsed >= CarrySeconds)
        {
            ReleasePointer();
            Enter(Phase.AfterRelease);
            return;
        }
        double speed = area.Width / 20.0;
        if (movingCursor)
        {
            Point actual = pointerPosition();
            // The OS has already applied its mouse speed settings. Preserve a small fraction
            // of that movement while the pet carries the pointer under its own momentum.
            double manualCap = Math.Max(speed*dt*2.5,0.55*scale);
            double manualX = Math.Clamp((actual.X-lastCursor.X)*0.14,-manualCap,manualCap);
            double manualY = Math.Clamp((actual.Y-lastCursor.Y)*0.14,-manualCap,manualCap);
            (cursorX,cursorY) = route.Step(cursorX,cursorY,dt,now,speed,carryBounds,manualX,manualY);
            var target = new Point((int)Math.Round(cursorX),(int)Math.Round(cursorY));
            cursorVeil.Cover(target);
            if (target != actual && !Native.SetCursorPos(target.X,target.Y))
            {
                ReleasePointer();
                Choose(Outcome.Later);
                return;
            }
            lastCursor = target;
        }
        else
        {
            (x,y) = route.Step(x,y,dt,now,speed,carryBounds);
        }
    }

    internal void HandlePointerClick(bool leftButton)
    {
        if (!Active || interaction is Interaction.Pressed or Interaction.Lifted || (!leftButton && time()-lastClick < 0.14)) return;
        // Raw input, the overlay and polling can all report the same press.
        // Consume it until release so the falling pet isn't immediately picked up.
        if (leftButton && escapePressHeld) return;
        lastClick = time();
        if (leftButton && IsCarrying)
        {
            escapePressHeld = true;
            EscapeCarry();
            return;
        }
        Point pointer = pointerPosition();
        if (visual.HitsPet(pointer,IsCarrying))
        {
            if (leftButton) BeginPetPress(pointer);
            else PetClicked();
        }
        else if (IsCarrying) EscapeCarry();
    }

    internal void PetClicked()
    {
        if (!Active || interaction is Interaction.Pressed or Interaction.Lifted) return;
        SuspendForInteraction();
        StartTouch();
    }

    internal void BeginPetPress(Point pointer)
    {
        if (!Active || interaction is Interaction.Pressed or Interaction.Lifted) return;
        SuspendForInteraction();
        pressPoint = pointer;
        SetInteraction(Interaction.Pressed);
        visual.Caption(null);
    }

    private void SuspendForInteraction()
    {
        // Re-grabbing a falling or resting pet must keep the original reminder and clock.
        if (interaction != Interaction.None) return;
        if (phase == Phase.Peek) Enter(Phase.Run);
        if (movingCursor)
        {
            ReleasePointer();
            Enter(Phase.AfterRelease);
        }
        else RevealCursor();
        pausedAt = time();
        pausedSpeech = visual.CurrentSpeech;
    }

    private void StartTouch()
    {
        SetInteraction(Interaction.Touch);
        x = Math.Clamp(x,area.Left+55*scale,Math.Max(area.Left+55*scale,area.Right-55*scale));
        y = LimitY(y);
        visual.Caption(dialogue.PettedLine());
    }

    private void ReleasePetPress(double? frameTime = null)
    {
        if (interaction == Interaction.Pressed)
        {
            Point pointer = pointerPosition();
            if (Math.Abs(pointer.X-pressPoint.X)+Math.Abs(pointer.Y-pressPoint.Y) < 8*scale)
            {
                StartTouch();
                return;
            }
            lift.Begin(pressPoint,area,scale,monitor);
            lift.Follow(pointer,Math.Clamp(time()-interactionAt,0.008,0.075));
        }
        else if (interaction == Interaction.Lifted)
            lift.Follow(pointerPosition(),Math.Clamp(frameTime ?? (time()-last),0.008,0.055));
        else return;
        lift.Release();
        SetInteraction(Interaction.Dropping);
        visual.Caption(null);
    }

    private void SetInteraction(Interaction next)
    {
        interaction = next;
        interactionAt = time();
    }

    private void TickInteraction(double now,double dt)
    {
        double elapsed = now-interactionAt;
        Artwork.Frame? frame = null;
        double angle = 0;
        switch (interaction)
        {
            case Interaction.Pressed:
                if (!keyPressed(0x01) && elapsed >= 0.035)
                {
                    ReleasePetPress();
                    return;
                }
                Point pointer = pointerPosition();
                if (elapsed < 0.18 && Math.Abs(pointer.X-pressPoint.X)+Math.Abs(pointer.Y-pressPoint.Y) < 8*scale) return;
                lift.Begin(pressPoint,area,scale,monitor);
                lift.Follow(pointer,Math.Clamp(elapsed,0.008,0.055));
                SetInteraction(Interaction.Lifted);
                lastLiftLine = now;
                visual.Caption(dialogue.LiftLine(false));
                break;
            case Interaction.Touch:
                if (elapsed >= 4.3) { ResumeAfterInteraction(false); return; }
                frame = elapsed >= 2.8 ? art.Get("attention_idle") : art.At("attention",elapsed);
                break;
            case Interaction.Lifted:
                if (!keyPressed(0x01)) { ReleasePetPress(dt); return; }
                lift.Follow(pointerPosition(),dt);
                if (now-lastLiftLine >= (lift.Speed > 510 ? 1.6 : 3.8))
                {
                    lastLiftLine = now;
                    visual.Caption(dialogue.LiftLine(lift.Speed > 510));
                }
                break;
            case Interaction.Dropping:
                if (lift.Fall(dt))
                {
                    if (lift.Result == LiftMotion.Landing.Tumble)
                    {
                        SetInteraction(Interaction.Landed);
                        visual.Caption(dialogue.LandedLine());
                    }
                    else
                    {
                        SetInteraction(Interaction.Settling);
                        if (lift.Result == LiftMotion.Landing.Tender) visual.Caption(dialogue.GentleLine());
                        frame = art.Get("brake_01");
                    }
                }
                break;
            case Interaction.Settling:
                bool tender = lift.Result == LiftMotion.Landing.Tender;
                if (elapsed >= (tender ? 2.8 : 0.82)) { ResumeAfterInteraction(true); return; }
                // Bend the knees, spring up slightly, then plant both feet and nod.
                frame = elapsed < 0.09 ? art.Get("brake_01") : elapsed < 0.19 ? art.Get("brake_02") :
                    elapsed < 0.40 ? art.Get("stand") : tender ? art.At("attention",elapsed-0.40) : art.At("idle",elapsed-0.40);
                break;
            case Interaction.Landed:
                if (elapsed >= RestOnGround)
                {
                    SetInteraction(Interaction.Recovering);
                    visual.Caption(null);
                }
                else frame = art.Get("fallen");
                break;
            case Interaction.Recovering:
                if (elapsed >= 0.5) { ResumeAfterInteraction(true); return; }
                frame = art.Get("sit_up");
                break;
        }

        if (interaction is Interaction.Lifted or Interaction.Dropping or Interaction.Landed or Interaction.Settling)
        {
            x = lift.X;
            y = lift.Feet;
            if (interaction == Interaction.Settling)
            {
                double t = Math.Clamp((now-interactionAt-0.12)/0.26,0,1);
                y -= scale*5*4*t*(1-t);
            }
            angle = lift.Angle;
            frame ??= interaction == Interaction.Landed ? art.Get("fallen") :
                art.Get(lift.Speed > 455 ? (now%0.52 < 0.26 ? "lift_dizzy" : "lift_wink") :
                    (now%1.3 < 0.65 ? "lift_alert" : "lift_pout"));
        }
        if (frame is not null) visual.Place(frame,x,y,scale,area,false,angle);
    }

    private void ResumeAfterInteraction(bool landed)
    {
        interaction = Interaction.None;
        if (phase == Phase.Corner)
        {
            double now = time();
            if (decision.HasValue)
            {
                visual.Caption(null);
                cornerLeaveAt = now;
            }
            else if (cornerLeaveAt is null) ShowCornerPrompt(now);
            else
            {
                cornerLeaveAt += now-pausedAt;
                if (pausedSpeech is { } corner) visual.Caption(corner.Text,corner.Buttons);
            }
            DrawCorner(now);
        }
        else if (decision.HasValue || phase == Phase.Leave)
        {
            Enter(Phase.Leave);
        }
        else if (landed && phase is (Phase.Fall or Phase.Recover))
        {
            Enter(Phase.Ask);
        }
        else if (phase is Phase.Run or Phase.Reach)
        {
            fromX = x;
            fromY = y;
            Enter(phase);
        }
        else
        {
            entered += time()-pausedAt;
            if (phase == Phase.Carry)
            {
                (x,y) = CarryRoute.Clamp(x,y,carryBounds);
                route.Begin(x,y,carryBounds,time());
                shake.Reset();
            }
            else if (phase == Phase.Fall)
            {
                fromX = targetX = x;
            }
            if (pausedSpeech is { } speech) visual.Caption(speech.Text,speech.Buttons);
        }
        pausedSpeech = null;
    }

    private void EscapeCarry()
    {
        if (!IsCarrying) return;
        movingCursor = false;
        Enter(Phase.Fall);
    }

    private void ReleasePointer()
    {
        movingCursor = false;
        RevealCursor();
    }

    private void RevealCursor()
    {
        visual.SetCursorMask(false);
        cursorVeil.Reveal();
    }

    private bool MouseDown() =>
        keyPressed(0x01) || keyPressed(0x02) || keyPressed(0x04) || keyPressed(0x05) || keyPressed(0x06);

    private double LimitY(double value) => Math.Clamp(value,area.Top+105*scale,Math.Max(area.Top+105*scale,area.Bottom-9*scale));
    private static double Mix(double a,double b,double t) => a + (b - a) * t;

    private void Slide(double fraction)
    {
        double remaining = 1 - Math.Clamp(fraction,0,1);
        double progress = 1 - remaining * remaining;
        x = Mix(fromX,targetX,progress);
        y = Mix(fromY,targetY,progress);
    }

    internal void Choose(Outcome choice)
    {
        if (!Active || interaction != Interaction.None || phase is not (Phase.Prompt or Phase.Ask)) return;
        decision = (choice,DateTimeOffset.Now);
        Enter(choice == Outcome.Completed ? Phase.Thanks : Phase.Wave);
    }

    private void Finish(Outcome outcome)
    {
        Stop();
        Finished?.Invoke(kind,decision?.Choice ?? outcome,preview,decision?.At);
    }

    public void Dispose()
    {
        Stop();
        dialogue.Flush();
        visual.Dispose();
        cursorVeil.Dispose();
    }
}
