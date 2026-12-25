using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Forms = System.Windows.Forms;
using Window = System.Windows.Window;

namespace PixelMouse;

internal static class Native
{
    private const int ExtendedStyle = -20;
    private const int NoActivate = 0x08000000;
    private const int ToolWindow = 0x80;
    private const int Transparent = 0x20;
    private const uint NoSize = 0x1, NoZOrder = 0x4, NoActivatePosition = 0x10;
    internal const int InputMessage = 0x00FF;
    private static readonly Lazy<nint> BlankCursor = new(CreateBlankCursor);

    internal static void StyleOverlay(nint window, bool clickThrough)
    {
        int style = GetWindowLong(window, ExtendedStyle) & ~Transparent;
        SetWindowLong(window, ExtendedStyle, style | NoActivate | ToolWindow | (clickThrough ? Transparent : 0));
    }

    internal static bool NeedsRaise(nint handle)
    {
        if ((GetWindowLong(handle,ExtendedStyle) & 8) == 0) return true;
        nint foreground = GetForegroundWindow();
        if (foreground == 0 || foreground == handle || !GetWindowRect(handle,out var bounds) ||
            !GetWindowRect(foreground,out var front) || bounds.Right <= front.Left || bounds.Left >= front.Right ||
            bounds.Bottom <= front.Top || bounds.Top >= front.Bottom) return false;
        // An immersive foreground window can itself be topmost. Ignore our own sibling overlays.
        const uint previous = 3;
        nint above = handle;
        for (int i=0; i<64 && (above=GetWindow(above,previous)) != 0; i++)
            if (above == foreground) return true;
        return false;
    }

    internal static bool Place(nint handle,int x,int y,int width,int height,bool raise,bool resize) =>
        SetWindowPos(handle,new nint(-1),x,y,width,height,
            NoActivatePosition | (raise ? 0 : NoZOrder) | (resize ? 0 : NoSize));

    internal static double Scale(Forms.Screen screen)
    {
        nint monitor = MonitorFromPoint(new Point(screen.Bounds.Left + 1, screen.Bounds.Top + 1), 2);
        return GetDpiForMonitor(monitor, 0, out uint x, out _) == 0 ? x / 96.0 : 1;
    }

    internal static Forms.Screen? FullScreenMonitor()
    {
        nint window = GetForegroundWindow();
        if (window == 0 || window == GetDesktopWindow() || window == GetShellWindow() ||
            IsIconic(window) || !IsWindowVisible(window)) return null;
        GetWindowThreadProcessId(window, out uint process);
        if (process == Environment.ProcessId) return null;
        var name = new System.Text.StringBuilder(128);
        GetClassName(window,name,name.Capacity);
        if (name.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return null;
        int ex = GetWindowLong(window, ExtendedStyle);
        if ((ex & (Transparent|ToolWindow|NoActivate)) != 0 ||
            (DwmGetWindowAttribute(window,14,out int cloaked,sizeof(int)) == 0 && cloaked != 0)) return null;
        var monitor = Forms.Screen.FromHandle(window);
        if (!GetWindowRect(window,out Rect raw) || !GetClientRect(window,out Rect client)) return null;
        Point origin = new(0,0);
        if (!ClientToScreen(window,ref origin)) return null;
        var content = new Rectangle(origin.X,origin.Y,client.Right,client.Bottom);
        if (!CoversScreen(content,monitor.Bounds)) return null;
        int style = GetWindowLong(window,-16);
        // Shell state is session-wide. Only use it to support a matching foreground window.
        int state = 0;
        if ((style & (FrameBits|Maximized)) != 0 || (ex & WindowEdge) != 0)
        {
            long now = Environment.TickCount64;
            if (shellWindow != window || now >= shellExpires)
            {
                shellWindow = window;
                shellExpires = now + 250;
                shellState = SHQueryUserNotificationState(out int value) == 0 ? value : 0;
            }
            state = shellState;
        }
        return Immersive(content,monitor.Bounds,monitor.WorkingArea,style,ex,state,
            Rectangle.FromLTRB(raw.Left,raw.Top,raw.Right,raw.Bottom)) ? monitor : null;
    }

    private const int FrameBits = 0x00400000 | 0x00040000, Maximized = 0x01000000, WindowEdge = 0x100;
    private static long shellExpires;
    private static int shellState;
    private static nint shellWindow;
    internal static bool Immersive(Rectangle client,Rectangle screen,Rectangle work,int style,int ex,int state,Rectangle outer)
    {
        if (!CoversScreen(client,screen) || (ex & (Transparent|ToolWindow|NoActivate)) != 0) return false;
        if (state == 3) return true; // exclusive Direct3D
        if ((style & FrameBits) != 0 || (ex & WindowEdge) != 0) return false;
        if ((style & Maximized) != 0 && CoversScreen(work,screen))
            return state == 2 && client == screen && outer == screen;
        return true;
    }

    internal static bool CoversScreen(Rectangle bounds,Rectangle screen) =>
        Math.Abs(bounds.Left-screen.Left)<=1 && Math.Abs(bounds.Top-screen.Top)<=1 &&
        Math.Abs(bounds.Right-screen.Right)<=1 && Math.Abs(bounds.Bottom-screen.Bottom)<=1;

    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd,out Rect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd,ref Point origin);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd,int attribute,out int value,int size);

    internal static bool EnableMouseInput(nint handle)
    {
        var device = new RawDevice { UsagePage = 1, Usage = 2, Flags = 0x100, Target = handle };
        return RegisterRawInputDevices(new[] { device }, 1, (uint)Marshal.SizeOf<RawDevice>());
    }

    internal static bool TryReadMouse(nint handle, out RawMouse mouse)
    {
        uint size = (uint)Marshal.SizeOf<RawInput>();
        uint result = GetRawInputData(handle, 0x10000003, out RawInput input, ref size, (uint)Marshal.SizeOf<RawHeader>());
        mouse = input.Mouse;
        return result != uint.MaxValue && result >= Marshal.SizeOf<RawInput>() && input.Header.Type == 0;
    }

    internal static bool Pressed(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    internal static nint VisibleCursor()
    {
        var info = new CursorInfo { Size = (uint)Marshal.SizeOf<CursorInfo>() };
        return GetCursorInfo(ref info) && (info.Flags & 1) != 0 ? info.Handle : 0;
    }

    internal static bool CursorHidden
    {
        get
        {
            nint cursor = VisibleCursor();
            return cursor == 0 || cursor == BlankCursor.Value;
        }
    }

    internal static void HideCursor() => SetCursor(BlankCursor.Value);
    internal static void RestoreCursor(nint previous) => SetCursor(previous != 0 ? previous : LoadCursor(0,32512));
    internal static bool CursorShapeRestored()
    {
        nint cursor = GetCursor();
        return cursor != 0 && cursor != BlankCursor.Value;
    }
    [DllImport("user32.dll")] internal static extern nint WindowFromPoint(Point point);
    internal static void RefreshCursor(nint window) => SendMessage(window,0x0020,window,0x02000001);

    private static nint CreateBlankCursor()
    {
        const int size = 32;
        var alphaMask = new byte[size * size / 8];
        Array.Fill(alphaMask,byte.MaxValue);
        return CreateCursor(0,0,0,size,size,alphaMask,new byte[alphaMask.Length]);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawDevice { public ushort UsagePage, Usage; public uint Flags; public nint Target; }
    [StructLayout(LayoutKind.Sequential)]
    private struct RawHeader { public uint Type, Size; public nint Device, Parameter; }
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    internal struct RawMouse
    {
        [FieldOffset(0)] internal ushort Flags;
        [FieldOffset(4)] internal ushort Buttons;
        [FieldOffset(12)] internal int X;
        [FieldOffset(16)] internal int Y;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct RawInput { public RawHeader Header; public RawMouse Mouse; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo { public uint Size, Flags; public nint Handle; public Point Position; }

    [DllImport("user32.dll")] internal static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(nint hwnd, int index, int value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(Point point, int flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern int GetClassName(nint hwnd,System.Text.StringBuilder name,int length);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd,int attribute,out Rect bounds,int size);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd,uint command);
    [DllImport("user32.dll")] private static extern nint GetDesktopWindow();
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint process);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Rect bounds);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", SetLastError = true)] internal static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterRawInputDevices(RawDevice[] devices, uint count, uint size);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint GetRawInputData(nint handle, uint command, out RawInput data, ref uint size, uint headerSize);
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CursorInfo info);
    [DllImport("user32.dll")] private static extern nint SetCursor(nint cursor);
    [DllImport("user32.dll")] private static extern nint GetCursor();
    [DllImport("user32.dll")] private static extern nint CreateCursor(nint instance,int hotspotX,int hotspotY,int width,int height,byte[] andMask,byte[] xorMask);
    [DllImport("user32.dll")] private static extern nint SendMessage(nint window,uint message,nint wParam,nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint LoadCursor(nint instance,nint name);
}

internal sealed class StrongShake
{
    private readonly Axis horizontal = new();
    private readonly Axis vertical = new();

    internal void Reset()
    {
        horizontal.Reset();
        vertical.Reset();
    }

    internal bool Add(int dx, int dy, double now, int screenWidth)
    {
        int width = Math.Min(screenWidth, 3200);
        double minimumStroke = Math.Max(95, width * 0.055);
        double minimumTravel = Math.Max(590, width * 0.42);
        return horizontal.Add(dx,now,minimumStroke,minimumTravel) |
            vertical.Add(dy,now,minimumStroke,minimumTravel);
    }

    private sealed class Axis
    {
        private readonly Queue<(double Started,double Distance)> strokes = new();
        private int direction;
        private double started, distance, opposingStarted, opposing;
        private double lastPacket = double.NegativeInfinity;

        internal void Reset()
        {
            strokes.Clear();
            direction = 0;
            distance = opposing = 0;
            lastPacket = double.NegativeInfinity;
        }

        internal bool Add(int delta,double now,double minimumStroke,double minimumTravel)
        {
            if (delta == 0) return false;
            if (now - lastPacket > 0.14) Reset();
            lastPacket = now;
            int sign = Math.Sign(delta);
            double amount = Math.Abs((double)delta);
            if (direction == 0)
            {
                direction = sign;
                started = now;
            }
            if (sign == direction)
            {
                distance = Math.Max(0,distance - opposing) + amount;
                opposing = 0;
            }
            else
            {
                if (opposing == 0) opposingStarted = now;
                opposing += amount;
                if (opposing < minimumStroke * 0.32) return false;
                if (distance >= minimumStroke) strokes.Enqueue((started,distance));
                else strokes.Clear();
                direction = sign;
                started = opposingStarted;
                distance = opposing;
                opposing = 0;
            }

            while (strokes.TryPeek(out var stroke) && now - stroke.Started > 0.62)
                strokes.Dequeue();
            // Four completed, substantial alternating strokes and a substantial fifth.
            // Do not let an old continuous movement contribute as an in-progress stroke.
            return strokes.Count >= 4 && now - started <= 0.62 && distance >= minimumStroke &&
                strokes.Sum(stroke => stroke.Distance) + distance >= minimumTravel;
        }
    }
}
