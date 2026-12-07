using System;
using System.Drawing;

namespace PixelMouse;

internal sealed class LiftMotion
{
    internal const double GripX = 77;
    internal const double GripY = 31;
    internal const double FootOffset = 93;
    private double left, right, top, floor, scale, velocityX, velocityY;
    private Point lastPointer;

    internal double X { get; private set; }
    internal double Grip { get; private set; }
    internal double Feet => Grip+FootOffset*scale;
    internal double Angle { get; private set; }
    internal double Speed => Math.Sqrt(velocityX*velocityX+velocityY*velocityY)/scale;

    internal void Begin(Point pointer, Rectangle area,double dpiScale)
    {
        scale = dpiScale;
        double padding = Math.Min(96*scale,area.Width/3.0);
        left = area.Left+padding;
        right = area.Right-padding;
        top = area.Top+12*scale;
        floor = Math.Max(top,area.Bottom-(FootOffset+13)*scale);
        lastPointer = pointer;
        velocityX = velocityY = Angle = 0;
        X = Math.Clamp(pointer.X,left,right);
        Grip = Math.Clamp(pointer.Y+4*scale,top,floor);
    }

    internal void Follow(Point pointer,double dt)
    {
        if (dt > 0)
        {
            double blend = 1-Math.Exp(-dt*18);
            double vx = Math.Clamp((pointer.X-lastPointer.X)/dt,-1800*scale,1800*scale);
            double vy = Math.Clamp((pointer.Y-lastPointer.Y)/dt,-1400*scale,1400*scale);
            velocityX += (vx-velocityX)*blend;
            velocityY += (vy-velocityY)*blend;
            // With a pivot near the head, clockwise rotation sends the body to the left.
            Angle += (Math.Clamp(velocityX/(24*scale),-34,34)-Angle)*blend;
        }
        X = Math.Clamp(pointer.X,left,right);
        Grip = Math.Clamp(pointer.Y+4*scale,top,floor);
        lastPointer = pointer;
    }

    internal void Release()
    {
        if (Speed < 95)
        {
            velocityX = velocityY = 0;
            return;
        }
        velocityX = Math.Clamp(velocityX*0.74,-940*scale,940*scale);
        velocityY = Math.Clamp(velocityY*0.64,-650*scale,540*scale);
    }

    internal bool Fall(double dt)
    {
        velocityY += 1370*scale*dt;
        velocityX *= Math.Exp(-1.0*dt);
        double nextX = X+velocityX*dt;
        double nextGrip = Grip+velocityY*dt;
        if (nextX < left || nextX > right)
            velocityX *= -0.44;
        if (nextGrip < top)
            velocityY = Math.Abs(velocityY)*0.3;
        X = Math.Clamp(nextX,left,right);
        Grip = Math.Clamp(nextGrip,top,floor);
        Angle += (Math.Clamp(velocityX/(26*scale),-27,27)-Angle)*(1-Math.Exp(-dt*13));
        if (nextGrip < floor || velocityY < 0) return false;
        Angle = 0;
        return true;
    }
}
