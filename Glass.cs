using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PlayDock {
// A continuous light field, composited over the blurred game artwork. Its
// geometry is independent of the window size. Build once, then let WPF scale
// the frozen brushes, including on high DPI displays.
internal static class Glass {
    internal static readonly BitmapSource Window=Lighting(864,540,false);
    internal static readonly BitmapSource Shelf=Lighting(224,512,true);

    static double Falloff(double x){
        return 1.0/(1+x*x);
    }
    static double Lens(double u,double v){
        // Soften the rim as the two lobes turn away from the viewer. Offset
        // the reflected light from the wider band where the glass refracts.
        double bend=u+.12*Math.Sin(v*3.1+u*1.6);
        double d=v+.55*bend+.18*u*u-.91-.21*Math.Sin(6.7*bend-.65);
        double light=.48*Falloff((d+.39)*1.8)+.38*Falloff((d+.14)*5)
                 +.53*Falloff((d+.034)*26)+.21*Falloff((d-.018)*49);
        return light*Falloff((u-.58)*1.2)*Falloff((v-.23)*1.28);
    }
    static byte Level(double value){return (byte)Math.Min(255,Math.Max(0,value));}
    static BitmapSource Lighting(int width,int height,bool sidebar){
        byte[] data=new byte[width*height*4];
        for(int y=0;y<height;y++){
            double v=(double)y/height;
            for(int x=0;x<width;x++){
                double u=(double)x/width;
                double blue,sky,amber,rose;
                if(sidebar){
                    blue=Lens(v*2.85,u*1.35)*.39;
                    sky=Lens(1.45-u,3.2*(1-v))*.76;
                    amber=Lens(u*.85,(1-v)*3.1)*.19;
                    rose=Lens(2.4*(1-v),u*1.25)*.52;
                }else{
                    blue=Lens(u*3.6,v*5.5);
                    sky=1.08*Lens((.76-u)*4.3,v*9.4+.21);
                    amber=Lens((1-u)*2.15,(1-v)*4.1+.05);
                    rose=.78*Lens(v*4.2,(1-u)*6.4)+.9*Lens(u*2.95,(1-v)*6.5);
                }
                int i=4*(y*width+x);
                // Premultiplied translucency lets the selected cover tint the
                // lights as well as the gaps between them.
                data[i]=Level(158*blue+169*sky+41*amber+113*rose);
                data[i+1]=Level(86*blue+121*sky+78*amber+37*rose);
                data[i+2]=Level(31*blue+43*sky+188*amber+115*rose);
                data[i+3]=Level(187*blue+169*sky+188*amber+139*rose);
            }
        }
        var result=BitmapSource.Create(width,height,96,96,PixelFormats.Pbgra32,null,data,width*4);
        result.Freeze();
        return result;
    }
}
}
