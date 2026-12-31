using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Forms = System.Windows.Forms;

namespace PixelMouse;

internal static class Ui
{
    internal static readonly Brush Ink = Brush("#1E2C4A");
    internal static readonly Brush Muted = Brush("#546583");
    internal static readonly Brush BorderInk = Brush("#D8E2F5");
    internal static readonly Brush Accent = Brush("#395CC2");
    internal static readonly Brush Soft = Brush("#EAF0FF");
    internal static readonly FontFamily Font = new("Microsoft YaHei UI, Segoe UI");

    internal static SolidColorBrush Brush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    internal static TextBlock Text(string text, double size, Brush? color = null, bool strong = false) => new()
    {
        Text = text, FontFamily = Font, FontSize = size, Foreground = color ?? Ink,
        FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal,
        TextWrapping = TextWrapping.Wrap
    };

    internal static Button Button(string caption, Action action, bool primary = false, double height = 38)
    {
        var button = new Button
        {
            Content = caption, FontFamily = Font, FontSize = 13, FontWeight = FontWeights.SemiBold,
            Foreground = primary ? Brushes.White : Ink, Background = primary ? Accent : Soft,
            Height = height, Padding = new Thickness(13, 0, 13, 0), Cursor = System.Windows.Input.Cursors.Hand,
            FocusVisualStyle = null
        };
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(9));
        border.SetBinding(Border.BackgroundProperty, new Binding(nameof(Control.Background)) { RelativeSource = RelativeSource.TemplatedParent });
        border.SetBinding(Border.PaddingProperty, new Binding(nameof(Control.Padding)) { RelativeSource = RelativeSource.TemplatedParent });
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Control.BackgroundProperty, Brush(primary ? "#2949AE" : "#DAE5FF")));
        var focus = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
        focus.Setters.Add(new Setter(Control.BackgroundProperty, Brush(primary ? "#2949AE" : "#DAE5FF")));
        template.Triggers.Add(hover);
        template.Triggers.Add(focus);
        button.Template = template;
        button.Click += (_, _) => action();
        return button;
    }

    internal static Border Card(UIElement content, Thickness padding) => new()
    {
        Background = Brushes.White, BorderBrush = BorderInk, BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(15), Padding = padding, Child = content
    };
}

internal sealed class Overlay : Window
{
    private nint handle;
    private readonly bool clickThrough;
    private long refreshAt;
    private readonly Action<bool>? click;
    private bool closed;
    private bool maskCursor;
    private int lastX, lastY, lastWidth, lastHeight;

    internal Overlay(double width, double height, UIElement content, bool clickThrough, Action<bool>? click = null)
    {
        this.clickThrough = clickThrough;
        this.click = click;
        Width = width;
        Height = height;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowActivated = false;
        ShowInTaskbar = false;
        Topmost = true;
        Content = content;
        Focusable = false;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        handle = new WindowInteropHelper(this).Handle;
        Native.StyleOverlay(handle, clickThrough);
        HwndSource.FromHwnd(handle).AddHook(HandleWindowMessage);
    }

    private nint HandleWindowMessage(nint hwnd,int message,nint wParam,nint lParam,ref bool handled)
    {
        if (message == 0x0021)
        {
            handled = true;
            return 3; // MA_NOACTIVATE
        }
        if (IsVisible)
        {
            if (maskCursor && message == 0x0020)
            {
                Native.HideCursor();
                handled = true;
                return 1;
            }
            if (!clickThrough && click is not null && message is (0x0201 or 0x0204 or 0x0207 or 0x020B))
            {
                handled = true;
                click(message == 0x0201);
                return 0;
            }
        }
        return 0;
    }

    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        base.OnClosed(e);
    }

    internal void Dismiss() { if (!closed && IsVisible) Hide(); }
    internal void Destroy() { if (!closed) Close(); }
    internal void HideSystemCursor()
    {
        maskCursor = true;
        Native.RefreshCursor(handle);
    }

    internal void SetCursorMask(bool hidden)
    {
        if (maskCursor == hidden) return;
        maskCursor = hidden;
        if (hidden && IsVisible && Native.WindowFromPoint(Forms.Cursor.Position) == handle)
            Native.RefreshCursor(handle);
    }

    internal void RestoreSystemCursor(nint previous)
    {
        maskCursor = false;
        Native.RestoreCursor(previous);
    }

    internal void Display(double x, double y, double scale)
    {
        if (handle == 0) new WindowInteropHelper(this).EnsureHandle();
        int pixelX = (int)Math.Round(x);
        int pixelY = (int)Math.Round(y);
        int width = (int)Math.Round(Width*scale), height = (int)Math.Round(Height*scale);
        // Moving the shadow to HWND_TOPMOST on every tick briefly put it over the sprite.
        // Keep the stack stable during movement and repair actual occlusion only.
        long now = Environment.TickCount64;
        bool show = !IsVisible, raise = show;
        if (show || now >= refreshAt)
        {
            raise = show || Native.NeedsRaise(handle);
            refreshAt = now+250;
        }
        bool resize = show || lastWidth != width || lastHeight != height;
        if (!raise && !resize && lastX == pixelX && lastY == pixelY) return;
        if (!Native.Place(handle,pixelX,pixelY,width,height,raise,resize)) { refreshAt = 0; return; }
        lastX = pixelX; lastY = pixelY; lastWidth = width; lastHeight = height;
        if (show) Show();
    }
}

internal sealed class CursorVeil : IDisposable
{
    private const int MaxSize = 44;
    private readonly Overlay window;
    private bool active;
    private nint previousCursor;

    internal CursorVeil(Action<bool> click)
    {
        // Layered windows hit-test non-zero-alpha pixels. One alpha step gives
        // the cursor a local target without drawing a visible control surface.
        var surface = new Border { Background = Ui.Brush("#01000000") };
        window = new Overlay(MaxSize,MaxSize,surface,false,click);
    }

    internal bool Active => active;

    internal static System.Drawing.Rectangle Bounds(System.Drawing.Point pointer,System.Drawing.Rectangle screen,double scale)
    {
        int size = Math.Min(Math.Max(1,(int)Math.Round(MaxSize*scale)),Math.Min(screen.Width,screen.Height));
        int x = Math.Clamp(pointer.X-size/2,screen.Left,screen.Right-size);
        int y = Math.Clamp(pointer.Y-size/2,screen.Top,screen.Bottom-size);
        return new(x,y,size,size);
    }

    internal void Cover(System.Drawing.Point pointer)
    {
        Forms.Screen screen = Forms.Screen.FromPoint(pointer);
        double scale = Native.Scale(screen);
        var bounds = Bounds(pointer,screen.Bounds,scale);
        if (!active)
        {
            previousCursor = Native.VisibleCursor();
            active = true;
        }
        window.SetCursorMask(true);
        window.Display(bounds.X,bounds.Y,scale);
        if (bounds.Contains(Forms.Cursor.Position) && !Native.CursorHidden)
            window.HideSystemCursor();
    }

    internal void Reveal()
    {
        if (!active) return;
        active = false;
        window.RestoreSystemCursor(previousCursor);
        window.Dismiss();
        previousCursor = 0;
    }

    public void Dispose()
    {
        Reveal();
        window.Destroy();
    }
}

internal sealed class DeskVisuals : IDisposable
{
    internal sealed record Speech(string? Text,(string Caption,Action Click)[] Buttons);
    private static readonly Thickness ButtonMargin = new(0,0,7,0);
    private static readonly Point GripOrigin = new(LiftMotion.GripX/148,LiftMotion.GripY/148);
    private readonly Image sprite = new() { Width = 148, Height = 148, RenderTransformOrigin = GripOrigin };
    private readonly Image shadowSprite = new()
    {
        Width = 148, Height = 148, RenderTransformOrigin = GripOrigin,
        Opacity = 0.22, Effect = new BlurEffect { Radius = 4, RenderingBias = RenderingBias.Performance }
    };
    private readonly ScaleTransform mirror = new(1,1);
    private readonly RotateTransform rotation = new();
    private readonly Grid petHost = new(), shadowHost = new();
    private readonly RectangleGeometry petClip = new(), shadowClip = new();
    private readonly Overlay shadow;
    private readonly Overlay pet;
    private readonly Overlay bubble;
    private readonly Overlay actions;
    private readonly TextBlock words = Ui.Text("",16);
    private readonly StackPanel choices = new() { Orientation = Orientation.Horizontal };
    private readonly bool render;
    private bool choicesShown;
    private Artwork.Frame? frameAtPointer;
    private double petLeft, petTop, petScale;
    internal Speech CurrentSpeech { get; private set; } = new(null,Array.Empty<(string,Action)>());

    internal DeskVisuals(Action<bool> petClick,bool render)
    {
        this.render = render;
        RenderOptions.SetBitmapScalingMode(sprite, BitmapScalingMode.NearestNeighbor);
        var transforms = new TransformGroup();
        transforms.Children.Add(mirror);
        transforms.Children.Add(rotation);
        sprite.RenderTransform = transforms;
        shadowSprite.RenderTransform = transforms;
        petHost.Children.Add(sprite);
        shadowHost.Children.Add(shadowSprite);
        petHost.Clip = petClip;
        shadowHost.Clip = shadowClip;
        shadow = new Overlay(148,148,shadowHost,true);
        pet = new Overlay(148,148,petHost,false,petClick);
        var textCard = Ui.Card(words,new Thickness(16,10,16,10));
        textCard.VerticalAlignment = VerticalAlignment.Bottom;
        textCard.Margin = new Thickness(5,4,5,6);
        textCard.Effect = new DropShadowEffect
        {
            Color = Color.FromRgb(35,49,77), Direction = 270,
            ShadowDepth = 2, BlurRadius = 8, Opacity = 0.20, RenderingBias = RenderingBias.Performance
        };
        bubble = new Overlay(304,115,textCard,true);
        actions = new Overlay(304,36,choices,false);
    }

    internal bool HasChoices => choicesShown;
    internal void SetCursorMask(bool hidden) => pet.SetCursorMask(hidden);

    internal bool HitsPet(System.Drawing.Point pointer,bool distinguishArrow)
    {
        if (frameAtPointer is not { } frame || petScale == 0 || (render && !pet.IsVisible)) return false;
        double x = (pointer.X-petLeft)/petScale, y = (pointer.Y-petTop)/petScale;
        var relative = new Point(x-LiftMotion.GripX,y-LiftMotion.GripY);
        if (sprite.RenderTransform.Inverse is { } mapping) relative = mapping.Transform(relative);
        x = relative.X+LiftMotion.GripX;
        y = relative.Y+LiftMotion.GripY;
        if (distinguishArrow && frame.GripTip is { } tip &&
            x >= tip.X-3 && x <= tip.X+28 && y >= tip.Y-3 && y <= tip.Y+30) return false;
        return frame.Hits(x,y);
    }

    internal void Caption(string? text, params (string Caption, Action Click)[] buttons)
    {
        bool compact = buttons.Length == 1;
        bubble.Width = actions.Width = compact ? 176 : 304;
        words.TextAlignment = compact ? TextAlignment.Center : TextAlignment.Left;
        choices.HorizontalAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        words.Text = text ?? "";
        CurrentSpeech = new(text,buttons);
        choices.Children.Clear();
        foreach (var (caption, click) in buttons)
        {
            var button = Ui.Button(caption, click, choices.Children.Count == 0, 34);
            if (!compact) button.Margin = ButtonMargin;
            choices.Children.Add(button);
        }
        choicesShown = buttons.Length > 0;
        if (text is null) bubble.Dismiss();
        if (!choicesShown) actions.Dismiss();
    }

    internal void Place(Artwork.Frame frame, double x, double y, double scale, System.Drawing.Rectangle area,bool leftFacing,double angle = 0)
    {
        frameAtPointer = frame;
        petLeft = Math.Round(x - Artwork.AnchorX * scale);
        petTop = Math.Round(y - frame.AnchorY * scale);
        petScale = scale;
        mirror.ScaleX = leftFacing ? -1 : 1;
        rotation.Angle = angle;
        if (!render) return;
        if (sprite.Source != frame.Bitmap)
        {
            sprite.Source = frame.Bitmap;
            shadowSprite.Source = frame.Shadow;
        }
        // Clip outside the current monitor even when another display touches this edge.
        var clip = new Rect((area.Left-petLeft)/scale,(area.Top-petTop)/scale,area.Width/scale,area.Height/scale);
        var local = new Rect(0,0,148,148);
        petClip.Rect=Rect.Intersect(local,clip);
        clip.Offset(-1.5,-2.5);
        shadowClip.Rect=Rect.Intersect(local,clip);
        shadow.Display(petLeft+1.5*scale,petTop+2.5*scale,scale);
        pet.Display(petLeft,petTop,scale);
        if (words.Text.Length == 0) return;

        double horizontal = Math.Clamp(x - (bubble.Width/2+3) * scale, area.Left + 5,
            Math.Max(area.Left + 5, area.Right - (bubble.Width+5) * scale));
        double spriteTop = y - 96 * scale;
        double below = y + 5 * scale;
        double bottom = spriteTop - (choicesShown ? 43 : 3) * scale;
        double top = bottom - 115 * scale;
        if (bottom < area.Top + 75 * scale)
            top = Math.Min(area.Bottom - (choicesShown ? 153 : 117) * scale, below - 66 * scale);
        bubble.Display(horizontal,top,scale);
        if (choicesShown) actions.Display(horizontal + (choices.Children.Count == 1 ? 0 : 4 * scale),top + 119 * scale,scale);
    }

    internal void Hide()
    {
        Caption(null);
        frameAtPointer = null;
        pet.Dismiss();
        shadow.Dismiss();
    }

    public void Dispose()
    {
        pet.Destroy();
        shadow.Destroy();
        bubble.Destroy();
        actions.Destroy();
    }
}

internal sealed class SettingsWindow : Window
{
    private readonly CheckBox breakEnabled = Toggle("起身休息");
    private readonly CheckBox waterEnabled = Toggle("喝水");
    private readonly CheckBox realCursor = Toggle("真抢鼠标");
    private readonly CheckBox startup = Toggle("开机自启动");
    private readonly CheckBox autoUpdate = Toggle("自动更新");
    private readonly TextBlock updateStatus = Ui.Text("",12,Ui.Muted);
    private readonly Button updateButton;
    private readonly TextBox breakMinutes = Number();
    private readonly TextBox waterMinutes = Number();
    private readonly TextBox snooze = Number();
    private readonly TextBlock feedback = Ui.Text("",12,Ui.Muted);
    private readonly TextBlock status = Ui.Text("",12,Ui.Muted);
    private readonly Action<Preferences> save;

    internal SettingsWindow(Preferences preferences, Artwork art, Action<Preferences> save, Action<Reminder,bool> preview, Action update)
    {
        this.save = save;
        Title = $"吱吱小歇 v{GitHubRelease.Current}";
        Width = 530; Height = Math.Min(696,SystemParameters.WorkArea.Height); MinWidth = 445; MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Ui.Brush("#F1F5FE");
        FontFamily = Ui.Font;

        breakEnabled.IsChecked = preferences.BreakEnabled;
        waterEnabled.IsChecked = preferences.WaterEnabled;
        realCursor.IsChecked = preferences.RealCursor;
        startup.IsChecked = preferences.StartWithWindows;
        autoUpdate.IsChecked = preferences.AutoUpdate;
        breakMinutes.Text = preferences.BreakMinutes.ToString(CultureInfo.InvariantCulture);
        waterMinutes.Text = preferences.WaterMinutes.ToString(CultureInfo.InvariantCulture);
        snooze.Text = preferences.SnoozeMinutes.ToString(CultureInfo.InvariantCulture);

        var panel = new StackPanel { Margin = new Thickness(22,14,22,20) };
        var heading = new DockPanel { LastChildFill = true, Margin = new Thickness(0,0,0,8) };
        var mouse = new Image { Source = art.Get("stand").Bitmap, Width = 94, Height = 94 };
        RenderOptions.SetBitmapScalingMode(mouse,BitmapScalingMode.NearestNeighbor);
        DockPanel.SetDock(mouse,Dock.Right);
        heading.Children.Add(mouse);
        var title = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(Ui.Text("吱吱小歇",28,strong:true));
        status.Margin = new Thickness(0,7,8,0);
        title.Children.Add(status);
        heading.Children.Add(title);
        panel.Children.Add(heading);

        var timing = new StackPanel();
        timing.Children.Add(Ui.Text("提醒",15,strong:true));
        timing.Children.Add(Row(breakEnabled,breakMinutes,"分钟"));
        timing.Children.Add(Row(waterEnabled,waterMinutes,"分钟"));
        timing.Children.Add(Row(Ui.Text("稍后提醒",13),snooze,"分钟"));
        AddCard(panel,timing);

        var cursor = new StackPanel();
        cursor.Children.Add(realCursor);
        var info = Ui.Text("吱吱抱住鼠标时，单击左键就能甩开它。也可以大幅来回甩、按 Esc，或等它 10 秒后松手。",12,Ui.Muted);
        info.Margin = new Thickness(0,8,0,10);
        cursor.Children.Add(info);
        cursor.Children.Add(Ui.Button("试一下真抢鼠标", () =>
        {
            if (realCursor.IsChecked != true) { Message("先勾选「真抢鼠标」。",true); return; }
            preview(Reminder.Break,true);
        }));
        AddCard(panel,cursor);
        var start = new StackPanel();
        start.Children.Add(startup);
        var startupHint = Ui.Text("登录 Windows 后自动缩到系统托盘。",12,Ui.Muted);
        startupHint.Margin = new Thickness(0,6,0,0);
        start.Children.Add(startupHint);
        AddCard(panel,start);

        var updates = new DockPanel();
        updateButton = Ui.Button("检查更新",update,height:34);
        updateButton.Margin = new Thickness(10,0,0,0);
        DockPanel.SetDock(updateButton,Dock.Right);
        updates.Children.Add(updateButton);
        var details = new StackPanel();
        details.Children.Add(autoUpdate);
        updateStatus.Margin = new Thickness(0,6,0,0);
        details.Children.Add(updateStatus);
        updates.Children.Add(details);
        AddCard(panel,updates);

        var buttons = new WrapPanel();
        var breakPreview = Ui.Button("预览休息", () => preview(Reminder.Break,false));
        breakPreview.Margin = new Thickness(0,0,7,4);
        var waterPreview = Ui.Button("预览喝水", () => preview(Reminder.Water,false));
        waterPreview.Margin = breakPreview.Margin;
        buttons.Children.Add(breakPreview);
        buttons.Children.Add(waterPreview);
        buttons.Children.Add(Ui.Button("保存设置",Save,true));
        panel.Children.Add(buttons);
        feedback.Margin = new Thickness(0,7,0,0);
        panel.Children.Add(feedback);
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    internal void Status(string text) => status.Text = text;
    internal void UpdateState(string text, bool busy, bool ready)
    {
        updateStatus.Text = text;
        updateButton.Content = ready ? "立即重启更新" : "检查更新";
        updateButton.IsEnabled = !busy;
        updateButton.Opacity = busy ? 0.55 : 1;
    }
    internal void Message(string text, bool error)
    {
        feedback.Foreground = error ? Ui.Brush("#A63138") : Ui.Muted;
        feedback.Text = text;
    }

    private void Save()
    {
        if (!int.TryParse(breakMinutes.Text, out int breaks) || !int.TryParse(waterMinutes.Text,out int water)
            || !int.TryParse(snooze.Text,out int snoozes))
        {
            Message("请用整数填写提醒时间。",true);
            return;
        }

        var preferences = new Preferences
        {
            BreakEnabled = breakEnabled.IsChecked == true, WaterEnabled = waterEnabled.IsChecked == true,
            BreakMinutes = breaks, WaterMinutes = water, SnoozeMinutes = snoozes,
            RealCursor = realCursor.IsChecked == true, StartWithWindows = startup.IsChecked == true,
            AutoUpdate = autoUpdate.IsChecked == true
        };
        if (!preferences.Valid) { Message("提醒 1–720 分钟，稍后提醒 1–120 分钟。",true); return; }
        save(preferences);
    }

    private static TextBox Number() => new()
    {
        Width = 58, Height = 29, TextAlignment = TextAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
        BorderBrush = Ui.BorderInk, Background = Ui.Brush("#F6F8FE"), Foreground = Ui.Ink,
        FontFamily = Ui.Font, FontSize = 13, MaxLength = 3
    };

    private static CheckBox Toggle(string caption) => new()
    {
        Content = caption, FontFamily = Ui.Font, FontSize = 13,
        Foreground = Ui.Ink, VerticalAlignment = VerticalAlignment.Center
    };

    private static FrameworkElement Row(FrameworkElement label, TextBox input, string unit)
    {
        var row = new DockPanel { Margin = new Thickness(0,6,0,0), LastChildFill = true };
        var suffix = Ui.Text(unit,12,Ui.Muted);
        suffix.Width = 36;
        suffix.Margin = new Thickness(6,0,0,0);
        suffix.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(suffix,Dock.Right);
        DockPanel.SetDock(input,Dock.Right);
        row.Children.Add(suffix);
        row.Children.Add(input);
        label.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(label);
        return row;
    }

    private static void AddCard(Panel panel, UIElement content)
    {
        var card = Ui.Card(content,new Thickness(15,11,15,13));
        card.Margin = new Thickness(0,0,0,10);
        panel.Children.Add(card);
    }
}
