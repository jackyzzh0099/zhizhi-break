using System;
using System.Drawing;
using System.Linq;

namespace PixelMouse;

internal sealed class CarryRoute(Random random)
{
    private readonly int[] compass = Enumerable.Range(0,8).ToArray();
    private int previous = -1;
    private double angle, turnAt;

    internal static RectangleF SafeArea(Rectangle screen,double scale,bool real)
    {
        float marginX = (float)Math.Min((real ? 58 : 54)*scale,screen.Width/3.0);
        float top = (float)Math.Min((real ? 65 : 105)*scale,screen.Height/3.0);
        float bottom = (float)Math.Min((real ? 52 : 12)*scale,screen.Height/3.0);
        return RectangleF.FromLTRB(screen.Left+marginX,screen.Top+top,screen.Right-marginX-1,screen.Bottom-bottom-1);
    }

    internal static (double X,double Y) Clamp(double x,double y,RectangleF bounds) =>
        (Math.Clamp(x,bounds.Left,bounds.Right),Math.Clamp(y,bounds.Top,bounds.Bottom));

    internal void Begin(double x,double y,RectangleF bounds,double now)
    {
        random.Shuffle(compass);
        double lookAhead = Math.Min(95,Math.Min(bounds.Width,bounds.Height)*0.16);
        var options = compass.Where(heading =>
        {
            var (dx,dy) = Vector(heading);
            return x+dx*lookAhead >= bounds.Left-0.01 && x+dx*lookAhead <= bounds.Right+0.01 &&
                y+dy*lookAhead >= bounds.Top-0.01 && y+dy*lookAhead <= bounds.Bottom+0.01;
        }).ToArray();

        // A cursor near the bottom can travel horizontally as well as upward.
        // Alternate out of the upward sector after an upward start when feasible.
        int heading = previous is >= 5 and <= 7
            ? options.FirstOrDefault(option => option < 5 && option != previous,-1)
            : -1;
        if (heading < 0) heading = options.FirstOrDefault(option => option != previous,-1);
        if (heading < 0) heading = options.Length > 0 ? options[0] : compass[0];
        previous = heading;
        angle = heading*Math.Tau/8;
        turnAt = now + 0.75 + random.NextDouble()*0.5;
    }

    internal (double X,double Y) Step(double x,double y,double dt,double now,double speed,RectangleF bounds,
        double manualX = 0,double manualY = 0)
    {
        if (now >= turnAt)
        {
            angle += (random.NextDouble()-0.5)*1.55;
            turnAt = now + 0.75 + random.NextDouble()*0.65;
        }

        double distance = speed*dt;
        double dx = Math.Cos(angle)*distance, dy = Math.Sin(angle)*distance;
        if (x+dx < bounds.Left-0.01 || x+dx > bounds.Right+0.01)
        {
            angle = Math.PI-angle;
            dx = -dx;
        }
        if (y+dy < bounds.Top-0.01 || y+dy > bounds.Bottom+0.01)
        {
            angle = -angle;
            dy = -dy;
        }
        return Clamp(x+dx+manualX,y+dy+manualY,bounds);
    }

    private static (double X,double Y) Vector(int heading)
    {
        double radians = heading*Math.Tau/8;
        return (Math.Cos(radians),Math.Sin(radians));
    }
}
