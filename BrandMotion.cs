using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;

namespace PlayDock {
// Only the two vector paths move. The caption and wordmark keep their layout slots.
internal sealed class BrandMotion {
    readonly Path face, trail;
    Vector lastSize, edge, resize, pending, stretch, speed, lag;
    bool tracking, animating;
    long previous;

    internal BrandMotion(Path face,Path trail) {
        this.face=face;
        this.trail=trail;
        Draw();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SizingRect { public int Left,Top,Right,Bottom; }

    internal IntPtr OnWindowMessage(IntPtr hwnd,int msg,IntPtr wParam,IntPtr lParam,ref bool handled) {
        const int WM_ENTERSIZEMOVE=0x231, WM_SIZING=0x214, WM_MOVING=0x216, WM_EXITSIZEMOVE=0x232, WM_CANCELMODE=0x1F;
        if(msg==WM_ENTERSIZEMOVE) {
            Stop();
            tracking=SystemParameters.ClientAreaAnimation;
            var window=Window.GetWindow(face);
            lastSize=new Vector(window.ActualWidth,window.ActualHeight);
            strokeStart=double.NegativeInfinity;
        } else if(tracking && (msg==WM_SIZING || msg==WM_MOVING) && lParam!=IntPtr.Zero) {
            var rect=(SizingRect)Marshal.PtrToStructure(lParam,typeof(SizingRect));
            var toDip=PresentationSource.FromVisual(face).CompositionTarget.TransformFromDevice;
            if(msg==WM_MOVING) {
                var position=toDip.Transform(new Vector(rect.Left,rect.Top));
                Move(position,Stopwatch.GetTimestamp()/(double)Stopwatch.Frequency);
            } else {
                var size=toDip.Transform(new Vector(rect.Right-rect.Left,rect.Bottom-rect.Top));
                var delta=size-lastSize;
                lastSize=size;
                if(delta.LengthSquared>0)Drag(wParam.ToInt32(),delta);
            }
        } else if(tracking && msg==WM_EXITSIZEMOVE) {
            Release();
        } else if(tracking && msg==WM_CANCELMODE) {
            Stop();
        } else if(msg==0x2E0) { // WM_DPICHANGED changes the coordinate system.
            strokeStart=double.NegativeInfinity;
        }
        return IntPtr.Zero;
    }

    void Start() {
        if(animating)return;
        previous=Stopwatch.GetTimestamp();
        CompositionTarget.Rendering+=Render;
        animating=true;
    }

    // A quick reversal, not the distance travelled, distinguishes a shake from
    // ordinary placement. Work in DIPs and measure displacement across events.
    Vector origin,peak;
    double strokeStart=double.NegativeInfinity;
    internal void Move(Vector position,double seconds) {
        if(seconds-strokeStart>.24) {
            origin=peak=position;
            strokeStart=seconds;
            return;
        }
        var travel=peak-origin;
        double length=travel.Length;
        double reversal=Vector.Multiply(peak-position,travel);
        if(length<24 || reversal<=0) {peak=position;return;}
        if(reversal<16*length)return;
        origin=peak;
        peak=position;
        strokeStart=seconds;
        // The soft mark carries on in the old direction as the window turns.
        edge=new Vector(1,1);
        pending=travel/length*22;
    }
    void Impulse(Vector velocity) {
        edge=new Vector(1,1);
        if(tracking){pending=velocity;return;}
        speed=velocity;
        Start();
    }
    internal void StatePulse(WindowState state) {
        if(!SystemParameters.ClientAreaAnimation || (tracking&&state==WindowState.Minimized))return;
        // Start the squeeze on press so minimizing never waits for an animation.
        if(state==WindowState.Minimized) {
            stretch=new Vector(.18,-.55);
            lag=new Vector();
            Impulse(new Vector(6,-14));
            Draw();
        } else {
            Impulse(state==WindowState.Maximized ? new Vector(22,20) : new Vector(-15,-19));
        }
    }
    static double Limit(double x) {return Math.Max(-1,Math.Min(1,x));}
    internal void Drag(int side,Vector delta) {
        // WMSZ_LEFT, RIGHT, TOP, TOPLEFT, TOPRIGHT, BOTTOM, BOTTOMLEFT, BOTTOMRIGHT.
        edge.X=side==1||side==4||side==7 ? -1 : side==2||side==5||side==8 ? 1 : 0;
        edge.Y=side<=2 ? 0 : side<=5 ? -1 : 1;
        // A native drag records input only. No path updates or frame callbacks.
        resize+=delta;
        pending=new Vector(edge.X==0?0:Limit(resize.X/78),edge.Y==0?0:Limit(resize.Y/78))*23;
    }
    internal void Release() {
        tracking=false;
        strokeStart=double.NegativeInfinity;
        resize=new Vector();
        var velocity=pending;
        pending=new Vector();
        if(velocity.LengthSquared<.04)return;
        speed=velocity;
        Start();
    }

    void Render(object sender,EventArgs e) {
        long now=Stopwatch.GetTimestamp();
        double seconds=(now-previous)/(double)Stopwatch.Frequency;
        previous=now;
        if(seconds>0)Step(seconds);
    }
    internal void Step(double seconds) {
        if(!animating)return;
        // Integrate in small steps even when the window is expensive to repaint.
        for(double left=Math.Min(.1,seconds);left>0;) {
            double dt=Math.Min(left,1.0/120);
            speed-=(stretch*300+speed*14)*dt;
            stretch+=speed*dt;
            lag+=(stretch-lag)*(dt*13);
            left-=dt;
        }
        if(stretch.LengthSquared+lag.LengthSquared+speed.LengthSquared/300<.00004)Stop();
        else Draw();
    }
    internal void Stop() {
        tracking=false;
        resize=pending=new Vector();
        strokeStart=double.NegativeInfinity;
        if(!animating)return;
        CompositionTarget.Rendering-=Render;
        animating=false;
        stretch=speed=lag=new Vector();
        Draw();
    }

    // Stretch along the active axes, squeeze across them, and bow the free tip.
    Point Bend(double x,double y) {
        double u=(x-16)/16, v=(y-15)/16;
        double sx=Limit(stretch.X), sy=Limit(stretch.Y);
        // Keep a clear gap to the P even when widening and shortening at once.
        double width=3.7*sx-1.55*sy;
        double shift=Math.Max(0,width+1.95*edge.X*sx-3.7);
        return new Point(x+u*width+edge.X*sx*(1.4-2.1*v)-shift,
                         y+v*(4.7*sy-1.8*sx)+edge.Y*sy*(2.15+1.25*u));
    }
    void Draw() {
        var body=new StreamGeometry {FillRule=FillRule.EvenOdd};
        var offset=new Vector(Limit((lag.X-stretch.X)*1.5)*edge.X,Limit((lag.Y-stretch.Y)*1.5)*edge.Y);
        using(var g=body.Open()) {
            g.BeginFigure(Bend(5,2),true,true);
            g.QuadraticBezierTo(Bend(14,2)+new Vector(0,offset.Y*2.5),Bend(23,2),true,false);
            g.BezierTo(Bend(30,2),Bend(34,6.5),Bend(32.5,13),true,true);
            g.QuadraticBezierTo(Bend(30.5,24),Bend(20,24),true,true);
            g.LineTo(Bend(11,24),true,false);
            g.LineTo(Bend(.4,31)+offset*3,true,false);
            g.QuadraticBezierTo(Bend(2.7,16.5)-offset*3,Bend(5,2),true,false);
            // The triangle lags behind the shell, the little dock trails further.
            g.BeginFigure(Bend(13.9,6.3)+offset,true,true);
            g.LineTo(Bend(11.7,19.7)+offset,true,false);
            g.LineTo(Bend(24.25,13)+offset,true,false);
        }
        body.Freeze();
        face.Data=body;
        var foot=new StreamGeometry();
        offset.X*=4;
        offset.Y*=1.5;
        using(var g=foot.Open()) {
            g.BeginFigure(Bend(12,27)+offset,true,true);
            g.LineTo(Bend(26,27)+offset,true,false);
            g.LineTo(Bend(21,30.5)+offset,true,false);
            g.LineTo(Bend(6.8,30.5)+offset,true,false);
        }
        foot.Freeze();
        trail.Data=foot;
    }
}
}
